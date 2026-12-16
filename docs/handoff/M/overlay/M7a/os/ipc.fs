[<AutoOpen>]
module Ipc

// ============================================================================
// Ring buffer (physical memory, lock-free SPSC)
// ============================================================================

let ringSerialMagic = (0x5E41 <<< 16) ||| 0x1A15

// ipc.fs's part of the rt proc block (bytes 0..63 of procBlockOf pid): the
// proc's spawn serial (its identity for rings and bufs: serials never repeat,
// pids do) and its capability counters. Spawn sets it (ipcSetProcSerial)
// before the proc first runs; SerialOk = ringSerialMagic marks it set, so
// the kernel and AP scheduler contexts (never spawned) read serial 0.
[<Struct; RawOverlay>]
type IpcProc =
    { mutable Serial: int64
      mutable SerialOk: int64
      mutable Pid: int64
      mutable CapStrict: int64      // 1 = follows the capability rules, 2 = enforced self-test
      mutable CapImplicit: int64    // violations carried out implicitly (audit)
      mutable CapDenied: int64 }    // violations denied

let ipcProcOf (pid: int) : KPtr = procBlockOf (pid * 1<pid>)
let ipcSelf () : KPtr = procBlockOf (selfPid ())
let ipcProcOk (b: KPtr) : bool =
    not (kIsNull b) && (overlay<IpcProc> b).SerialOk = int64 ringSerialMagic

// Spawn: a new proc in slot pid, serial ser (fields reset for the slot's new proc).
let ipcSetProcSerial (pid: int) (ser: int) =
    let b = ipcProcOf pid
    if not (kIsNull b) then
        let mutable r = overlay<IpcProc> b
        r.Serial <- int64 ser
        r.Pid <- int64 pid
        r.CapStrict <- 0L
        r.CapImplicit <- 0L
        r.CapDenied <- 0L
        r.SerialOk <- int64 ringSerialMagic

// Exit/reap: the slot no longer names a live serial.
let ipcClearProc (pid: int) =
    let b = ipcProcOf pid
    if not (kIsNull b) then
        let mutable r = overlay<IpcProc> b
        r.SerialOk <- 0L

let ipcSerialOfPid (pid: int) : int =
    let b = ipcProcOf pid
    if ipcProcOk b then int (overlay<IpcProc> b).Serial else 0
let ipcCapStrictOf (pid: int) : int =
    let b = ipcProcOf pid
    if ipcProcOk b then int (overlay<IpcProc> b).CapStrict else 0
let ipcCapImplicitOf (pid: int) : int =
    let b = ipcProcOf pid
    if ipcProcOk b then int (overlay<IpcProc> b).CapImplicit else 0
let ipcCapDeniedOf (pid: int) : int =
    let b = ipcProcOf pid
    if ipcProcOk b then int (overlay<IpcProc> b).CapDenied else 0

// Plain-word view of a kernel pointer for the two legacy int-address forms
// left (msgPayload, bufAddr): callers not yet on the KPtr twins (msgPayloadK,
// bufAddrPtr) still take an int. Goes away with the last of them.
let ipcLegacyAddr (k: KPtr) : int = int (int64 k)

// Ring handles (track M, M7a): ringCreate returns a handle, never an address;
// procs pass handles (in msgs, in other rings) and only ipc.fs/proc.fs turn
// one into memory (ringMem). Table entry, 16 bytes: [ring memory: KPtr][gen].
// Handle = (gen <<< 16) ||| idx, gen 1..0x7FFF: never 0, always >= 0x10000.
// Ring memory: a RingHdr, then cap x 32-bit slots, then the creator's spawn
// serial (a spare word) and the reader's serial + 1 (0 = none).
[<Struct; RawOverlay>]
type RingHdr =
    { mutable Head: int
      mutable Tail: int
      mutable Cap: int
      mutable Waiter: int }
let ringHdrBytes = 16<bytes>
let ringSlotBytes = 4<bytes>
let ringSlotsEnd (cap: int) : int<bytes> = ringHdrBytes + cap * ringSlotBytes
let ringSpareOff (cap: int) = ringSlotsEnd cap
let ringOwnerSerialOff (cap: int) = ringSlotsEnd cap + 8<bytes>
let ringReaderOff (cap: int) = ringSlotsEnd cap + 16<bytes>
let ringTailBytes = 24<bytes>

let ringTabCap = 4096
let ringTabEntry = 16<bytes>
let ringEntGen = 8<bytes>
let mutable ringTab = kptrNull
let mutable ringTabNext = 0
let mutable ringTabLock = kptrNull
let mutable ringBadCount = 0

let ringHIdx (h: int) = h &&& 0xFFFF
let ringHGen (h: int) = (h >>> 16) &&& 0x7FFF
let ringEnt (idx: int) : KPtr = kAdd ringTab (idx * ringTabEntry)

let ringTabInit () =
    if int64 ringTab = 0L then
        let t = pageAllocContiguousK (ringTabCap * ringTabEntry / pageBytes)
        let l = pageAllocK ()
        if int64 t <> 0L && int64 l <> 0L then
            kZero t (ringTabCap * ringTabEntry)
            kZero l pageBytes
            ringTabLock <- l
            ringTab <- t

// Ring memory of a live handle, kptrNull = bad handle. Lock-free.
let ringMem (rb: int) : KPtr =
    let idx = ringHIdx rb
    if rb <= 0 || int64 ringTab = 0L || idx >= ringTabNext then kptrNull
    else
        let e = ringEnt idx
        if kRd32 e ringEntGen = ringHGen rb then kRdPtr e 0<bytes> else kptrNull

let ringBad (rb: int) =
    ringBadCount <- ringBadCount + 1
    if ringBadCount <= 16 then
        putS "[RINGCAP] bad ring handle h="
        putd rb
        putS "\n"

let ringHdr (m: KPtr) : RingHdr = overlay<RingHdr> m
let ringCapOf (m: KPtr) = (ringHdr m).Cap

// Spawn serial of the running proc: its identity for buf ownership (0 =
// kernel / AP scheduler context; serials never repeat, pids do).
let bufMe () : int =
    let b = ipcSelf ()
    if ipcProcOk b then int (overlay<IpcProc> b).Serial else 0

let ringTabAdd (m: KPtr) : int =
    spinLockK ringTabLock
    let idx = ringTabNext
    let h =
        if idx < ringTabCap then
            ringTabNext <- idx + 1
            let e = ringEnt idx
            kWrPtr e 0<bytes> m
            kWr32 e ringEntGen 1
            (1 <<< 16) ||| idx
        else 0
    spinUnlockK ringTabLock
    h

let ringCreate (cap: int) : int =
    ringTabInit ()
    if cap > 1 && (cap &&& (cap - 1)) = 0 && int64 ringTab <> 0L then
        let pages = (ringSlotsEnd cap + ringTailBytes + pageBytes - 1<bytes>) / pageBytes
        let m = pageAllocContiguousK pages
        if int64 m = 0L then 0
        else
            let mutable r = ringHdr m
            r.Head <- 0
            r.Tail <- 0
            r.Cap <- cap
            r.Waiter <- 0
            kWr64 m (ringSpareOff cap) 0L
            kWr64 m (ringOwnerSerialOff cap) (int64 (bufMe ()))
            kWr64 m (ringReaderOff cap) 0L
            let h = ringTabAdd m
            if h = 0 then pageFreeK m
            h
    else 0

let ringOwnerSerial (rb: int) : int =
    let m = ringMem rb
    if int64 m = 0L then 0 else int (kRd64 m (ringOwnerSerialOff (ringCapOf m)))

// The reader of a ring registers itself (once, before data flows); bufs sent
// with ringSendBuf are then given to it. -1 = no reader registered.
let ringSetReader (rb: int) =
    let m = ringMem rb
    if int64 m = 0L then ringBad rb
    else kWr64 m (ringReaderOff (ringCapOf m)) (int64 (bufMe () + 1))
let ringReaderSerial (rb: int) : int =
    let m = ringMem rb
    if int64 m = 0L then -1 else int (kRd64 m (ringReaderOff (ringCapOf m))) - 1

// Waiter word (pid + 1 of a proc blocked on this ring; proc.fs).
let ringWaiter (rb: int) : int =
    let m = ringMem rb
    if int64 m = 0L then 0 else (ringHdr m).Waiter
let ringSetWaiterWord (rb: int) (v: int) =
    let m = ringMem rb
    if int64 m <> 0L then
        let mutable r = ringHdr m
        r.Waiter <- v

let ringSlotWrite (m: KPtr) (i: int) (v: int) = kWr32 m (ringHdrBytes + i * ringSlotBytes) v
let ringSlotRead (m: KPtr) (i: int) : int = kRd32 m (ringHdrBytes + i * ringSlotBytes)

let ringTryWriteMem (m: KPtr) (value: int) : int =
    let mutable r = ringHdr m
    let head = r.Head
    let nextHead = (head + 1) &&& (r.Cap - 1)
    if nextHead = r.Tail then 0
    else
        ringSlotWrite m head value
        r.Head <- nextHead
        1

let ringTryWrite (rb: int) (value: int) : int =
    let m = ringMem rb
    if int64 m = 0L then
        ringBad rb
        0
    else ringTryWriteMem m value

let ringTryReadMem (m: KPtr) : int =
    let mutable r = ringHdr m
    let tail = r.Tail
    if r.Head = tail then -1
    else
        let value = ringSlotRead m tail
        r.Tail <- (tail + 1) &&& (r.Cap - 1)
        value

let ringTryRead (rb: int) : int =
    let m = ringMem rb
    if int64 m = 0L then
        ringBad rb
        -1
    else ringTryReadMem m

// Capacity in slots and slots in use (producer backpressure), 0 for a bad handle.
let ringCapacity (rb: int) : int =
    let m = ringMem rb
    if int64 m = 0L then 0 else (ringHdr m).Cap
let ringUsed (rb: int) : int =
    let m = ringMem rb
    if int64 m = 0L then 0
    else
        let r = ringHdr m
        (r.Head - r.Tail) &&& (r.Cap - 1)

// Several slots in one go (multi-word records, e.g. input events): all
// four or nothing. 1 = written.
let ringTryWrite4 (rb: int) (a: int) (b: int) (c: int) (d: int) : int =
    let m = ringMem rb
    if int64 m = 0L then 0
    else
        let mutable r = ringHdr m
        let head = r.Head
        let mask = r.Cap - 1
        let used = (head - r.Tail) &&& mask
        if used + 4 > mask then 0
        else
            ringSlotWrite m head a
            ringSlotWrite m ((head + 1) &&& mask) b
            ringSlotWrite m ((head + 2) &&& mask) c
            ringSlotWrite m ((head + 3) &&& mask) d
            r.Head <- (head + 4) &&& mask
            1

// ============================================================================
// Ref-counted message buffers (slab allocator)
// ============================================================================
// Block layout: [refcount:i32][size:i32][payload...] (msgHdrBytes = 8).
// Small messages (<= 1 KiB total) use an arena + free lists (the link is a
// 64-bit word at +0 of a free block); larger ones get dedicated page(s).
let msgHdrBytes = 8<bytes>
let msgSmallMax = 1024<bytes>

// The arena: small blocks are cut from [msgArenaNext, msgArenaEnd); kernel
// init reserves a first run (msgArenaReserve) so early messages do not hit
// the page allocator. The lock word is set by proc.fs perCpuInit.
let mutable msgArenaNext = kptrNull
let mutable msgArenaEnd = kptrNull
let mutable msgAllocLock = 0  // SMP lock for msgAlloc/msgRelease (0 = no-op before init)

// Msg handles (track M, M6a; KPtr port M7a): msgAlloc returns a handle, never
// an address. Rings and other procs only ever see handles; msgPayloadK/msgAt
// resolve one in the caller. Table: msgTabCap entries of 16 bytes
// [block: KPtr][gen:4][next free idx + 1:4], out of every GC heap.
// Handle = (gen <<< 16) ||| idx, gen 1..0x7FFF: never 0, never negative,
// always >= 0x10000 (callers tell msgs from small status values with
// `m > 0x10000`, e.g. acpi_svc). Only msgHIdx/msgHGen know the split.
// The small-block free-list heads live in the msgMeta page (128 x 8 bytes).
let msgTabCap = 32768
let msgTabEntry = 16<bytes>
let msgEntGen = 8<bytes>
let msgEntNext = 12<bytes>
let msgMetaSlot (idx: int) : int<bytes> = idx * 8<bytes>
let mutable msgTab = kptrNull
let mutable msgMeta = kptrNull
let mutable msgSink = kptrNull   // stand-in block for bad handles (audit mode)
let mutable msgTabNext = 0       // next never-used index
let mutable msgTabFree = 0       // free index + 1 (0 = none)
let mutable msgTabLive = 0
let mutable msgTabFull = 0
let mutable msgBadCount = 0

let msgHIdx (h: int) = h &&& 0xFFFF
let msgHGen (h: int) = (h >>> 16) &&& 0x7FFF
let msgEnt (idx: int) : KPtr = kAdd msgTab (idx * msgTabEntry)

// under msgAllocLock (or single-threaded boot)
let msgTabInit () =
    if kIsNull msgTab then
        let m = pageAllocK ()
        let sk = pageAllocK ()
        let t = pageAllocContiguousK (msgTabCap * msgTabEntry / pageBytes)
        if not (kIsNull m) && not (kIsNull sk) && not (kIsNull t) then
            kZero m pageBytes
            kZero sk pageBytes
            kZero t (msgTabCap * msgTabEntry)
            msgMeta <- m
            msgSink <- sk
            msgTab <- t

let msgFreeHead (idx: int) : KPtr = kRdPtr msgMeta (msgMetaSlot idx)
let msgSetFreeHead (idx: int) (v: KPtr) = kWrPtr msgMeta (msgMetaSlot idx) v

let msgTabTakeNew () : int =
    if msgTabNext < msgTabCap then
        let idx = msgTabNext
        msgTabNext <- idx + 1
        idx
    else -1

let msgTabTake () : int =
    if msgTabFree <> 0 then
        let idx = msgTabFree - 1
        msgTabFree <- kRd32 (msgEnt idx) msgEntNext
        idx
    else msgTabTakeNew ()

// under msgAllocLock: a handle for block b (0 = table full)
let msgTabGet (b: KPtr) : int =
    let idx = msgTabTake ()
    if idx < 0 then
        msgTabFull <- msgTabFull + 1
        0
    else
        let e = msgEnt idx
        let g0 = kRd32 e msgEntGen
        let g = if g0 = 0 then 1 else g0
        kWr32 e msgEntGen g
        kWr32 e msgEntNext 0
        kWrPtr e 0<bytes> b
        msgTabLive <- msgTabLive + 1
        (g <<< 16) ||| idx

// under msgAllocLock: retire a handle (its gen moves on: stale copies fail)
let msgTabPut (idx: int) =
    let e = msgEnt idx
    kWrPtr e 0<bytes> kptrNull
    let g = (kRd32 e msgEntGen + 1) &&& 0x7FFF
    kWr32 e msgEntGen (if g = 0 then 1 else g)
    kWr32 e msgEntNext msgTabFree
    msgTabFree <- idx + 1
    msgTabLive <- msgTabLive - 1

// Table entry for a handle, kptrNull = out of range (gen not checked).
let msgEntOf (h: int) : KPtr =
    let idx = msgHIdx h
    if h > 0 && not (kIsNull msgTab) && idx < msgTabNext then msgEnt idx else kptrNull

// Block of a live handle, kptrNull = stale or bad. Lock-free.
let msgBlk (h: int) : KPtr =
    let e = msgEntOf h
    if not (kIsNull e) && kRd32 e msgEntGen = msgHGen h then kRdPtr e 0<bytes> else kptrNull

let msgBad (op: int) (h: int) =
    msgBadCount <- msgBadCount + 1
    if msgBadCount <= 16 then
        putS "[MSGCAP] bad handle op="
        putd op
        putS " h="
        putd h
        putS " serial="
        putd (bufMe ())
        putS "\n"

// Block of a handle; a bad one is logged and gets the zeroed sink block
// (reads 0, writes go nowhere that matters) instead of a wild address.
let msgBlkChecked (op: int) (h: int) : KPtr =
    let b = msgBlk h
    if not (kIsNull b) then b
    else
        msgBad op h
        msgSink

let msgAlign8 (n: int<bytes>) : int<bytes> = (int n + 7 &&& ~~~7) * 1<bytes>
let msgRefs (b: KPtr) = kRd32 b 0<bytes>
let msgSetRefs (b: KPtr) (n: int) = kWr32 b 0<bytes> n
let msgBlkSize (b: KPtr) = kRd32 b 4<bytes>

let mutable msgPagePool = kptrNull
let mutable msgPagePoolN = 0
let mutable msgPagePoolHits = 0

let msgBlkInit (b: KPtr) (payloadSize: int) : KPtr =
    if not (kIsNull b) then
        msgSetRefs b 1
        kWr32 b 4<bytes> payloadSize
    b

// under msgAllocLock
let msgArenaTake (totalSize: int<bytes>) (payloadSize: int) : KPtr =
    if kIsNull msgArenaNext || kDiff msgArenaEnd msgArenaNext < bytesI64 totalSize then
        let page = pageAllocK ()
        if kIsNull page then kptrNull
        else
            msgArenaNext <- kAdd page totalSize
            msgArenaEnd <- kAdd page pageBytes
            msgBlkInit page payloadSize
    else
        let b = msgArenaNext
        msgArenaNext <- kAdd b totalSize
        msgBlkInit b payloadSize

// Kernel init: a first arena run of `pages` pages.
let msgArenaReserve (pages: int) =
    let k = pageAllocContiguousK pages
    if not (kIsNull k) then
        msgArenaNext <- k
        msgArenaEnd <- kAdd k (pages * pageBytes)

// Free-list slot of a small block size class.
let msgClass (totalSize: int<bytes>) : int = totalSize / 8<bytes> - 1

// under msgAllocLock
let msgAllocSmall (totalSize: int<bytes>) (payloadSize: int) : KPtr =
    let idx = msgClass totalSize
    let head = msgFreeHead idx
    if not (kIsNull head) then
        msgSetFreeHead idx (kRdPtr head 0<bytes>)
        msgBlkInit head payloadSize
    else msgArenaTake totalSize payloadSize

let msgPagesFor (totalSize: int<bytes>) : int = (totalSize + pageBytes - 1<bytes>) / pageBytes

// under msgAllocLock
let msgAllocLarge (totalSize: int<bytes>) (payloadSize: int) : KPtr =
    let pages = msgPagesFor totalSize
    // one-page messages (packets): recycled through a small pool
    // instead of a page alloc + free per packet (track M)
    let pooled = if pages = 1 then msgPagePool else kptrNull
    if not (kIsNull pooled) then
        msgPagePool <- kRdPtr pooled 0<bytes>
        msgPagePoolN <- msgPagePoolN - 1
        msgPagePoolHits <- msgPagePoolHits + 1
    let b = if not (kIsNull pooled) then pooled else pageAllocContiguousK pages
    msgBlkInit b payloadSize

// Messages over 1 KB come straight from the page allocator (see msgAlloc):
// give their pages back. (They used to leak: one page per received packet.)
let msgFreeLarge (b: KPtr) (totalSize: int<bytes>) =
    let pages = msgPagesFor totalSize
    if pages = 1 && msgPagePoolN < 64 then
        kWrPtr b 0<bytes> msgPagePool
        msgPagePool <- b
        msgPagePoolN <- msgPagePoolN + 1
    else
        let mutable i = 0
        while i < pages do
            pageFreeK (kAdd b (i * pageBytes))
            i <- i + 1

let msgReleaseSmall (b: KPtr) (totalSize: int<bytes>) =
    let idx = msgClass totalSize
    kWrPtr b 0<bytes> (msgFreeHead idx)
    msgSetFreeHead idx b

let msgTotalFor (payloadSize: int) : int<bytes> = msgAlign8 (msgHdrBytes + payloadSize * 1<bytes>)

// under msgAllocLock: give a block back
let msgFreeBlk (b: KPtr) =
    let totalSize = msgTotalFor (msgBlkSize b)
    if totalSize <= msgSmallMax then msgReleaseSmall b totalSize
    else msgFreeLarge b totalSize

// under msgAllocLock: block + handle (0 = out of memory or handles)
let msgAllocLocked (payloadSize: int) : int =
    msgTabInit ()
    if kIsNull msgTab then 0
    else
        let totalSize = msgTotalFor payloadSize
        let b = if totalSize <= msgSmallMax then msgAllocSmall totalSize payloadSize else msgAllocLarge totalSize payloadSize
        if kIsNull b then 0
        else
            let h = msgTabGet b
            if h = 0 then msgFreeBlk b
            h

// Returns a msg handle (> 0x10000), 0 on failure.
let msgAlloc (payloadSize: int) : int =
    spinLock msgAllocLock
    let h = msgAllocLocked payloadSize
    spinUnlock msgAllocLock
    h

// Payload of a msg (unchecked range; hot paths).
let msgPayloadK (msg: int) : KPtr = kAdd (msgBlkChecked 1 msg) msgHdrBytes
// int32-port: returns int until acpi_client acpi_svc ahci bdev blk ec fat32 jfs kernel mbench net nvme storage tcp udp vfs port (twin: msgPayloadK)
let msgPayload (msg: int) = ipcLegacyAddr (msgPayloadK msg)
let msgSize (msg: int) = msgBlkSize (msgBlkChecked 2 msg)
let msgRefCount (msg: int) = msgRefs (msgBlkChecked 3 msg)
// 1 = a live msg handle
let msgValid (msg: int) = if kIsNull (msgBlk msg) then 0 else 1

// Payload bytes [off, off+n) of a live msg, kptrNull = bad handle or range.
let msgAtK (msg: int) (off: int) (n: int) : KPtr =
    let b = msgBlk msg
    if not (kIsNull b) && off >= 0 && n >= 0 && off + n <= msgBlkSize b then kAdd b (msgHdrBytes + off * 1<bytes>)
    else
        msgBad 4 msg
        kptrNull

let msgAddRef (msg: int) =
    spinLock msgAllocLock
    let b = msgBlk msg
    if not (kIsNull b) then msgSetRefs b (msgRefs b + 1)
    spinUnlock msgAllocLock
    if kIsNull b then msgBad 5 msg

// under msgAllocLock: 1 = released, 0 = bad handle
let msgReleaseLocked (msg: int) : int =
    let b = msgBlk msg
    if kIsNull b then 0
    else
        let rc = msgRefs b - 1
        if rc <= 0 then
            msgFreeBlk b
            msgTabPut (msgHIdx msg)
        else msgSetRefs b rc
        1

let msgRelease (msg: int) =
    spinLock msgAllocLock
    let ok = msgReleaseLocked msg
    spinUnlock msgAllocLock
    if ok = 0 then msgBad 6 msg

// Payload field at byte offset off (unchecked range, like msgPayload).
let msgField (off: int) : int<bytes> = msgHdrBytes + off * 1<bytes>

let msgWriteI32 (msg: int) (off: int) (v: int) =
    kWr32 (msgBlkChecked 7 msg) (msgField off) v

let msgReadI32 (msg: int) (off: int) =
    kRd32 (msgBlkChecked 8 msg) (msgField off)

let msgWriteI64 (msg: int) (off: int) (v: int) =
    kWr64 (msgBlkChecked 9 msg) (msgField off) (int64 v)

let msgReadI64 (msg: int) (off: int) =
    int (kRd64 (msgBlkChecked 10 msg) (msgField off))

// ============================================================================
// CML event type (uses raw memory ring buffers)
// ============================================================================

type Event =
    | Recv of int              // receive from ring buffer (raw address)
    | Send of int * int        // send value to ring buffer (raw address, value)
    | Always of int            // always succeeds with value
    | Never                    // never succeeds
    | Choose of Event * Event  // try first, fallback to second
    | Wrap of Event * (int -> int)  // transform result with function
    | WaitFlag of int          // check+clear a flag word at addr; [addr+4]=waiter state addr

let NOT_READY = -1

let rec trySync (evt: Event) : int =
    match evt with
    | Always v -> v
    | Never -> NOT_READY
    | Recv rb ->
        ringTryRead rb
    | Send(rb, v) ->
        if ringTryWrite rb v = 1 then v
        else NOT_READY
    | Choose(a, b) ->
        let r = trySync a
        if r <> NOT_READY then r
        else trySync b
    | Wrap(inner, f) ->
        let r = trySync inner
        if r <> NOT_READY then f r
        else NOT_READY
    | WaitFlag addr ->
        let v = ptrRead32 addr
        if v <> 0 then
            ptrWrite32 addr 0
            v
        else NOT_READY

// ============================================================================
// Bufs: page-granular, ref-counted, out-of-heap bulk data (track M)
// ============================================================================
// Bulk data (pixels, disk blocks, file contents, packets) never lives in a GC
// heap. A buf is a run of 2^k physical pages owned by a global table and named
// by a handle = (gen << 12) | index (gen: 19 random bits, never the slot's
// previous one): an int that can go through rings, be checked (stale/forged
// handles fail), and be mapped into a ring-3 page table. Every reference has
// an owning proc (capabilities, below): only holders may use a buf.
//   bufAlloc bytes -> handle (refcount 1; 0 = out of memory)
//   bufRetain h / bufRelease h         refcount; 0 -> pages back to the pool
//   bufAddr h  (trusted native code / DMA), bufLen, bufCap, bufSetLen
//   bufRd8/32/64, bufWr8/32/64         bounds-checked accessors
//   bufCopy dst doff src soff n        counted (bufCopiedBytes) bulk copy
//   bufMetaGet h k / bufMetaSet h k v  two metadata words (k = 0..1)
//   bufHold h -> BufRef                GC'd owner: a cleaner releases h when
//                                      the BufRef dies or its proc exits
// Passing a buf to another proc is explicit: bufGive / bufShare + bufTake
// on the other side (ringSendBuf for a ring with a registered reader). The pool keeps freed runs per size class so hot paths do not hit
// the page allocator.

[<Literal>]
let bufMax = 4096
[<Literal>]
let bufEntry = 64
[<Literal>]
let bufOrders = 13          // 1 .. 4096 pages (16 MiB: a 2560x1600 XRGB frame)

// One buf table entry (bufEntry = 64 bytes).
[<Struct; RawOverlay>]
type BufEnt =
    { mutable Mem: KPtr         // run base, or the chunk-list page of a scatter buf
      mutable Order: int        // run order (contiguous) / bufSgOrder (scatter)
      mutable Refs: int         // reference count (0 = free entry)
      mutable Len: int          // bytes in use (bufSetLen)
      mutable Gen: int          // handle generation
      mutable NextFree: int     // free-entry list (index + 1)
      mutable Pad0: int
      mutable Meta0: int64      // bufMetaGet/Set k = 0
      mutable Meta1: int64      //                k = 1
      mutable Holders: int      // holder list head (index + 1)
      mutable Pad1: int
      mutable SgN: int          // chunk count (0 = contiguous)
      mutable CapPages: int }   // capacity in pages

let mutable bufTable = kptrNull
let mutable bufLock = 0
let mutable bufFreeIdx = 0     // free-entry list head (index + 1; 0 = empty)
let mutable bufNextIdx = 1     // never-used entries start here (0 is invalid)
let mutable bufPool = kptrNull // bufOrders heads (+o*8), then counts (+128+o*8)
let mutable bufLive = 0
let mutable bufPeak = 0
let mutable bufPagesLive = 0
let mutable bufAllocs = 0
let mutable bufPoolHits = 0
let mutable bufPageAllocs = 0
let mutable bufBadHandle = 0
let mutable bufOob = 0
let mutable bufCopiedBytes = 0
let mutable bufCopies = 0
let mutable bufPoolKeep = 64   // max cached runs per order

let bufEntBytes = 64<bytes>
let bufE (idx: int) : KPtr = kAdd bufTable (idx * bufEntBytes)
let bufEnt (e: KPtr) : BufEnt = overlay<BufEnt> e
let bufIdxOf (e: KPtr) : int = int (kDiff e bufTable / bytesI64 bufEntBytes)

// --- Capabilities: who holds a reference --------------------------------------
// Every reference has an owner: a holder record (buf, proc serial, held,
// pending) on the buf's list. A proc may only use, retain, release or pass on
// a buf it holds (or was given). Passing is explicit:
//   bufGiveTo h ser   my reference -> a pending grant for proc `ser`
//   bufShareTo h ser  an extra reference for `ser` (I keep mine)
//   bufTake h         turn a grant to me into a held reference (1 = ok)
// (bufGive / bufShare h pid in proc.fs; ringSendBuf gives to a ring's reader).
// A use without a reference is a capability violation: counted per proc and
// globally, the first bufCapLogMax logged as [BUFCAP] lines. bufCapMode:
//   1 = audit: the violation is carried out as the implicit transfer the old
//       model meant (books stay balanced: the reference moves from a holder)
//   2 = enforce: denied (returns 0 / does nothing), never dereferenced.
// A proc that has converted calls bufCapStrict (): its own violations are
// denied even in audit mode and logged as STRICT (the gate fails on those).
// Identity is the spawn serial (bufMe), so a reused pid never inherits refs.
[<Literal>]
let bufHMax = 16384
[<Literal>]
let bufHEnt = 32

// One holder record (bufHEnt = 32 bytes).
[<Struct; RawOverlay>]
type BufHolder =
    { mutable Next: int         // next record of the buf (index + 1)
      mutable BufIdx: int
      mutable Serial: int64     // owning proc's spawn serial (bufBearer = anyone)
      mutable Held: int
      mutable Pend: int         // grants not yet taken
      mutable Strict: int       // owner had converted (bufCapStrict)
      mutable Pid: int }        // for logs

let mutable bufHTab = kptrNull
let mutable bufHFree = 0       // free record list (index + 1)
let mutable bufHNext = 1       // never-used records start here
let mutable bufHLive = 0
let mutable bufHFails = 0      // holder pool exhausted
let mutable bufCapMode = 1
let mutable bufCapImplicit = 0
let mutable bufCapDenied = 0
let mutable bufCapStrictEv = 0
let mutable bufCapLogged = 0
let mutable bufCapBearer = 0   // bufs sent on rings with no registered reader
let mutable bufCapLogMax = 64
let mutable bufGenSeed = 0
let bufBearer = -1             // pending grant anyone may take (ring w/o reader)

let bufHEntBytes = 32<bytes>
let bufHR (i: int) : KPtr = kAdd bufHTab (i * bufHEntBytes)
let bufHRec (a: KPtr) : BufHolder = overlay<BufHolder> a
let bufHIdxOf (a: KPtr) : int = int (kDiff a bufHTab / bytesI64 bufHEntBytes)
let bufHeld (a: KPtr) = (bufHRec a).Held
let bufPend (a: KPtr) = (bufHRec a).Pend
let bufHSetHeld (a: KPtr) (v: int) =
    let mutable r = bufHRec a
    r.Held <- v
let bufHSetPend (a: KPtr) (v: int) =
    let mutable r = bufHRec a
    r.Pend <- v
let bufHNextOf (a: KPtr) = (bufHRec a).Next
let bufHSetNext (a: KPtr) (v: int) =
    let mutable r = bufHRec a
    r.Next <- v
let bufHSerial (a: KPtr) : int = int (bufHRec a).Serial
let bufEHolders (e: KPtr) = (bufEnt e).Holders
let bufESetHolders (e: KPtr) (v: int) =
    let mutable b = bufEnt e
    b.Holders <- v

// The running proc's capability fields (IpcProc; kernel: none).
let bufMeStrict () : int =
    let b = ipcSelf ()
    if ipcProcOk b then int (overlay<IpcProc> b).CapStrict else 0
let bufMePid () : int =
    let b = ipcSelf ()
    if ipcProcOk b then int (overlay<IpcProc> b).Pid else 0
let bufMeSetStrict (v: int64) =
    let b = ipcSelf ()
    if ipcProcOk b then
        let mutable r = overlay<IpcProc> b
        r.CapStrict <- v
let bufMeImplicit () =
    let b = ipcSelf ()
    if ipcProcOk b then
        let mutable r = overlay<IpcProc> b
        r.CapImplicit <- r.CapImplicit + 1L
let bufMeDenied () =
    let b = ipcSelf ()
    if ipcProcOk b then
        let mutable r = overlay<IpcProc> b
        r.CapDenied <- r.CapDenied + 1L

// This proc follows the capability rules: enforce them for it.
let bufCapStrict () = bufMeSetStrict 1L

// Self-tests that provoke violations on purpose: enforced, not STRICT.
let bufCapEnforceTest () = bufMeSetStrict 2L

let bufHStamp (a: KPtr) =
    let mutable r = bufHRec a
    r.Strict <- bufMeStrict ()
    r.Pid <- bufMePid ()

let bufHFind (e: KPtr) (ser: int) : KPtr =
    let mutable i = bufEHolders e
    let mutable r = kptrNull
    while i <> 0 && kIsNull r do
        let a = bufHR (i - 1)
        if bufHSerial a = ser then r <- a
        else i <- bufHNextOf a
    r

let bufHNewIdx () : int =
    if bufHFree <> 0 then
        let f = bufHFree - 1
        bufHFree <- bufHNextOf (bufHR f)
        f
    elif bufHNext < bufHMax then
        let f = bufHNext
        bufHNext <- f + 1
        f
    else -1

let bufHAdd (e: KPtr) (ser: int) : KPtr =
    let i = bufHNewIdx ()
    if i < 0 then
        bufHFails <- bufHFails + 1
        kptrNull
    else
        let a = bufHR i
        let mutable r = bufHRec a
        r.Next <- bufEHolders e
        r.BufIdx <- bufIdxOf e
        r.Serial <- int64 ser
        r.Held <- 0
        r.Pend <- 0
        r.Strict <- 0
        r.Pid <- 0
        bufESetHolders e (i + 1)
        bufHLive <- bufHLive + 1
        a

let bufHGet (e: KPtr) (ser: int) : KPtr =
    let a = bufHFind e ser
    if not (kIsNull a) then a else bufHAdd e ser

let bufHFreeRec (a: KPtr) =
    bufHSetNext a bufHFree
    bufHFree <- bufHIdxOf a + 1
    bufHLive <- bufHLive - 1

// Unlink + free a record that holds nothing any more.
let bufHDrop (e: KPtr) (a: KPtr) =
    if not (kIsNull a) && bufHeld a = 0 && bufPend a = 0 then
        let ai = bufHIdxOf a + 1
        if bufEHolders e = ai then bufESetHolders e (bufHNextOf a)
        else
            let mutable p = bufHR (bufEHolders e - 1)
            while bufHNextOf p <> ai && bufHNextOf p <> 0 do
                p <- bufHR (bufHNextOf p - 1)
            if bufHNextOf p = ai then bufHSetNext p (bufHNextOf a)
        bufHFreeRec a

// All records of a buf being freed
let bufHFreeAll (e: KPtr) =
    let mutable i = bufEHolders e
    while i <> 0 do
        let a = bufHR (i - 1)
        i <- bufHNextOf a
        bufHFreeRec a
    bufESetHolders e 0

// Implicit-transfer donor: another holder, a pending grant first.
let bufHScore (a: KPtr) (me: int) : int =
    if bufHSerial a = me then 0
    elif bufPend a > 0 then 2
    elif bufHeld a > 0 then 1
    else 0

let bufHDonor (e: KPtr) (me: int) : KPtr =
    let mutable i = bufEHolders e
    let mutable best = kptrNull
    let mutable bs = 0
    while i <> 0 do
        let a = bufHR (i - 1)
        let sc = bufHScore a me
        if sc > bs then
            best <- a
            bs <- sc
        i <- bufHNextOf a
    best

// Take one reference away from a donor (pending first). 1 = done.
let bufHDonorDec (e: KPtr) (me: int) : int =
    let d = bufHDonor e me
    if kIsNull d then 0
    else
        if bufPend d > 0 then bufHSetPend d (bufPend d - 1)
        else bufHSetHeld d (bufHeld d - 1)
        bufHDrop e d
        1

let bufOpName (op: int) =
    if op = 1 then "use"
    elif op = 2 then "retain"
    elif op = 3 then "release"
    elif op = 4 then "give"
    elif op = 5 then "share"
    elif op = 6 then "take"
    else "send"

let bufCapLog (kind: string) (op: int) (h: int) (e: KPtr) =
    if bufCapLogged < bufCapLogMax then
        bufCapLogged <- bufCapLogged + 1
        let d = if not (kIsNull e) then bufHDonor e (bufMe ()) else kptrNull
        putS "[BUFCAP] "
        putS kind
        putS " op="
        putS (bufOpName op)
        putS " h="
        putx h
        putS " pid="
        putd (bufMePid ())
        putS " serial="
        putd (bufMe ())
        putS " holder-serial="
        putd (if not (kIsNull d) then bufHSerial d else -2)
        putS " holder-pid="
        putd (if not (kIsNull d) then (bufHRec d).Pid else -1)
        nl ()

// A use without a reference. 1 = carry out as an implicit transfer (audit),
// 0 = denied. take: a converted receiver of an unconverted sender's buf is
// not its fault, so a strict proc's take falls back to the implicit
// transfer. Strict level 2 (bufCapEnforceTest, self-tests) denies
// everything and logs "denied (test)" rather than STRICT.
let bufCapViolation (op: int) (h: int) (e: KPtr) : int =
    let lvl = bufMeStrict ()
    let strict = if op = 6 && lvl = 1 then 0 else lvl
    if bufCapMode = 2 || strict >= 1 then
        bufCapDenied <- bufCapDenied + 1
        bufMeDenied ()
        if strict = 1 then
            bufCapStrictEv <- bufCapStrictEv + 1
            bufCapLog "STRICT denied" op h e
        elif strict = 2 then bufCapLog "denied (test)" op h e
        else bufCapLog "denied" op h e
        0
    else
        bufCapImplicit <- bufCapImplicit + 1
        bufMeImplicit ()
        bufCapLog "implicit" op h e
        1

// May the running proc touch buf entry e? (holds it or was given it)
let bufCanUse (e: KPtr) (h: int) : int =
    let a = bufHFind e (bufMe ())
    if not (kIsNull a) && (bufHeld a > 0 || bufPend a > 0) then 1
    else bufCapViolation 1 h e

let bufGenNext (old: int) : int =
    if bufGenSeed = 0 then bufGenSeed <- int (int64 (cycles ())) ||| 1
    let mutable x = bufGenSeed
    x <- x ^^^ (x <<< 13)
    x <- x ^^^ (x >>> 7)
    x <- x ^^^ (x <<< 17)
    bufGenSeed <- x
    let g = (x >>> 23) &&& 0x7FFFF
    if g = 0 || g = old then ((old + 1) &&& 0x7FFFF) ||| 1 else g


// SMP: one-time setup of shared runtime state (buf table, cleaner-cell stub,
// GC shim, RFLAGS stub, spawn lock) runs under ipcInitLock and re-checks its
// guard inside, so two CPUs can't both initialise (the second would replace
// a live table). The locks live in the per-CPU lock page (perCpuInit); before
// that, spinLock on 0 is a no-op and boot is single-threaded.
let mutable ipcInitLock = 0
let mutable gcCopyLock = 0     // spawn-copy scratch (gcCopyTable/Count/ChildCtx)

let bufInit () =
    spinLock ipcInitLock
    if kIsNull bufTable then
        let t = pageAllocContiguousK (bufMax * bufEntry / 4096)
        let pl = pageAllocContiguousK 1
        let ht = pageAllocContiguousK (bufHMax * bufHEnt / 4096)
        if not (kIsNull t) && not (kIsNull pl) && not (kIsNull ht) then
            kZero t (bufMax * bufEntBytes)
            kZero pl pageBytes
            bufLock <- ipcLegacyAddr (kAdd pl 2048<bytes>)
            bufPool <- pl
            bufHTab <- ht
            bufTable <- t
    spinUnlock ipcInitLock

let bufOrderOf (pages: int) =
    let mutable o = 0
    while (1 <<< o) < pages do o <- o + 1
    o

let bufPoolHeadOff (o: int) : int<bytes> = o * 8<bytes>
let bufPoolCountOff (o: int) : int<bytes> = 128<bytes> + o * 8<bytes>
let bufPoolHead (o: int) : KPtr = kRdPtr bufPool (bufPoolHeadOff o)
let bufPoolSetHead (o: int) (k: KPtr) = kWrPtr bufPool (bufPoolHeadOff o) k
let bufPoolCount (o: int) : int = int (kRd64 bufPool (bufPoolCountOff o))
let bufPoolSetCount (o: int) (n: int) = kWr64 bufPool (bufPoolCountOff o) (int64 n)

// Pages for one run of order o: pool first, page allocator otherwise.
let bufRunGet (o: int) : KPtr =
    let head = bufPoolHead o
    if not (kIsNull head) then
        bufPoolSetHead o (kRdPtr head 0<bytes>)
        bufPoolSetCount o (bufPoolCount o - 1)
        bufPoolHits <- bufPoolHits + 1
        head
    else
        bufPageAllocs <- bufPageAllocs + 1
        pageAllocContiguousK (1 <<< o)

// Runs cached per order: bufPoolKeep for small runs, fewer for big ones
// (at most ~8 MiB cached per order above 128 KiB).
let bufKeepFor (o: int) =
    if o <= 5 then bufPoolKeep
    else
        let k = 2048 >>> o
        if k < 1 then 1 else k

let bufPagesFree (run: KPtr) (pages: int) =
    let mutable i = 0
    while i < pages do
        pageFreeK (kAdd run (i * pageBytes))
        i <- i + 1

let bufRunPut (o: int) (run: KPtr) =
    let n = bufPoolCount o
    if n < bufKeepFor o then
        kWrPtr run 0<bytes> (bufPoolHead o)
        bufPoolSetHead o run
        bufPoolSetCount o (n + 1)
    else bufPagesFree run (1 <<< o)

let bufEntryGet () : int =
    if bufFreeIdx <> 0 then
        let i = bufFreeIdx - 1
        bufFreeIdx <- (bufEnt (bufE i)).NextFree
        i
    elif bufNextIdx < bufMax then
        let i = bufNextIdx
        bufNextIdx <- i + 1
        i
    else 0

// --- Large bufs ---------------------------------------------------------------
// One handle for any size up to bufMaxBytes. Up to 16 MiB a buf is one
// physically contiguous run when the page allocator has one; otherwise (or
// above 16 MiB) it is a scatter list of 2 MiB contiguous chunks (the last
// one smaller) behind the same handle. Entry: Mem = chunk-list page (8-byte
// words: chunk address | order), SgN = chunk count, CapPages = capacity.
// Contiguous: SgN = 0. Accessors work on both; bufAddr is only for
// contiguous bufs (0 for a scatter buf): DMA / GPU code walks the chunks
// (bufChunks / bufChunkAddr / bufChunkBytes) or pages (bufPageAddr).
[<Literal>]
let bufSgOrder = 9             // 2 MiB chunks
[<Literal>]
let bufSgMax = 512             // chunks per buf: 1 GiB
let bufMaxBytes = bufSgMax * (4096 <<< bufSgOrder)
let mutable bufSgAllocs = 0
let mutable bufSgAddrDenied = 0

let bufIsSg (e: KPtr) = if (bufEnt e).SgN <> 0 then 1 else 0
let bufCapPagesE (e: KPtr) =
    let b = bufEnt e
    if b.SgN <> 0 then b.CapPages else 1 <<< b.Order
let bufMemOf (e: KPtr) : KPtr = (bufEnt e).Mem

// Chunk list words: chunk address | order (chunks are page aligned).
let bufSgWord (lst: KPtr) (i: int) : KPtr = kRdPtr lst (i * 8<bytes>)
let bufSgChunkOrder (v: KPtr) : int = int (int64 v &&& 0xFFFL)
let bufSgChunk (v: KPtr) : KPtr = kAdd v (-(bufSgChunkOrder v) * 1<bytes>)

// Free the chunks of a scatter list (count n) and the list page.
let bufSgFree (lst: KPtr) (n: int) =
    let mutable i = 0
    while i < n do
        let v = bufSgWord lst i
        bufRunPut (bufSgChunkOrder v) (bufSgChunk v)
        i <- i + 1
    pageFreeK lst

// Build a scatter list for `pages` pages: list page or kptrNull (nothing kept).
let bufSgBuild (pages: int) : KPtr =
    let per = 1 <<< bufSgOrder
    let n = (pages + per - 1) / per
    if n > bufSgMax then kptrNull
    else
        let lst = pageAllocK ()
        if kIsNull lst then kptrNull
        else
            let mutable i = 0
            let mutable ok = 1
            while i < n && ok = 1 do
                let left = pages - i * per
                let o = if left >= per then bufSgOrder else bufOrderOf left
                let a = bufRunGet o
                if kIsNull a then ok <- 0
                else
                    kWrPtr lst (i * 8<bytes>) (kAdd a (o * 1<bytes>))
                    i <- i + 1
            if ok = 1 then lst
            else
                bufSgFree lst i
                kptrNull

// Fill a fresh entry (owner: the caller); returns the handle.
let bufEntrySet (idx: int) (mem: KPtr) (o: int) (sgN: int) (pages: int) (bytes: int) : int =
    let e = bufE idx
    let mutable b = bufEnt e
    let gen = bufGenNext b.Gen
    b.Holders <- 0
    let hr = bufHAdd e (bufMe ())
    if not (kIsNull hr) then
        bufHSetHeld hr 1
        bufHStamp hr
    b.Mem <- mem
    b.Order <- o
    b.Refs <- 1
    b.Len <- bytes
    b.Gen <- gen
    b.Meta0 <- 0L
    b.Meta1 <- 0L
    b.SgN <- sgN
    b.CapPages <- pages
    bufLive <- bufLive + 1
    if bufLive > bufPeak then bufPeak <- bufLive
    bufPagesLive <- bufPagesLive + pages
    bufAllocs <- bufAllocs + 1
    (gen <<< 12) ||| idx

let bufEntryPut (idx: int) =
    let mutable b = bufEnt (bufE idx)
    b.NextFree <- bufFreeIdx
    bufFreeIdx <- idx + 1

let bufAllocSg (idx: int) (pages: int) (bytes: int) : int =
    let lst = bufSgBuild pages
    if kIsNull lst then
        bufEntryPut idx
        0
    else
        bufSgAllocs <- bufSgAllocs + 1
        let per = 1 <<< bufSgOrder
        bufEntrySet idx lst bufSgOrder ((pages + per - 1) / per) pages bytes

let bufAllocLocked (bytes: int) : int =
    let pages0 = (bytes + 4095) / 4096
    let pages = if pages0 < 1 then 1 else pages0
    let o = bufOrderOf pages
    if bytes > bufMaxBytes then 0
    else
        let idx = bufEntryGet ()
        if idx = 0 then 0
        else
            // contiguous first (up to 16 MiB), else 2 MiB chunks
            let run = if o < bufOrders then bufRunGet o else kptrNull
            if not (kIsNull run) then bufEntrySet idx run o 0 (1 <<< o) bytes
            elif o <= bufSgOrder then
                bufEntryPut idx
                0
            else bufAllocSg idx pages bytes

// Buf memory pressure -> GC. A BufRef that dies only gives its pages back
// when its proc next collects; a small heap that allocates little may not
// collect for a long time (the classic finalizer problem). So:
//  * every proc counts the bytes of bufs it put under cleaners since its
//    last collection (ctx gstBufPress, see bufHold) and collects at its next
//    safe point once that reaches bufPressBytes;
//  * when free pages fall below bufLowWaterPages (or an allocation fails),
//    bufGcEpoch is bumped: every proc collects at its next safe point;
//  * a failing bufAlloc in a GC'd proc collects right away (bufGcNow) and
//    retries once.
// The normal path should still release explicitly (hand-off / bufRelease);
// cleaners are the safety net for error paths and proc death.
let mutable bufPressBytes = 1048576
let mutable bufLowWaterPages = 2048     // 8 MiB
let mutable bufGcEpoch = 0
let mutable bufGcNow : unit -> int = fun () -> 0   // set by gcHeapInit
let mutable bufPressGcs = 0

let bufAllocTry (bytes: int) : int =
    if kIsNull bufTable then bufInit ()
    spinLock bufLock
    let h = bufAllocLocked bytes
    spinUnlock bufLock
    if h = 0 || freePages < bufLowWaterPages then bufGcEpoch <- bufGcEpoch + 1
    h

let bufAlloc (bytes: int) : int =
    let h = bufAllocTry bytes
    if h <> 0 then h
    elif bufGcNow () = 1 then bufAllocTry bytes
    else 0

// Entry for a live handle, kptrNull for a stale/forged one.
let bufCheck (h: int) : KPtr =
    let idx = h &&& 0xFFF
    let gen = (h >>> 12) &&& 0x7FFFF
    if h <= 0 || idx = 0 || idx >= bufMax || kIsNull bufTable then kptrNull
    else
        let e = bufE idx
        let b = bufEnt e
        if b.Gen = gen && b.Refs > 0 then e else kptrNull

let bufValid (h: int) = if kIsNull (bufCheck h) then 0 else 1

let bufRcAdd (e: KPtr) (d: int) =
    let mutable b = bufEnt e
    b.Refs <- b.Refs + d

// One more reference for the caller (a holder, or one given it).
let bufRetainLocked (h: int) (e: KPtr) =
    let me = bufMe ()
    let a = bufHFind e me
    if not (kIsNull a) && (bufHeld a > 0 || bufPend a > 0) then
        bufHSetHeld a (bufHeld a + 1)
        bufRcAdd e 1
    elif bufCapViolation 2 h e = 1 then
        let r = bufHGet e me
        if not (kIsNull r) then
            bufHSetHeld r (bufHeld r + 1)
            bufHStamp r
        bufRcAdd e 1

let bufRetain (h: int) =
    spinLock bufLock
    let e = bufCheck h
    if not (kIsNull e) then bufRetainLocked h e
    else bufBadHandle <- bufBadHandle + 1
    spinUnlock bufLock

let bufFreeLocked (e: KPtr) =
    let mutable b = bufEnt e
    let pages = bufCapPagesE e
    if b.SgN <> 0 then bufSgFree (bufMemOf e) b.SgN
    else bufRunPut b.Order (bufMemOf e)
    b.Mem <- kptrNull
    b.Refs <- 0
    b.SgN <- 0
    bufHFreeAll e
    bufLive <- bufLive - 1
    bufPagesLive <- bufPagesLive - pages
    b.NextFree <- bufFreeIdx
    bufFreeIdx <- bufIdxOf e + 1

// Two 64-bit metadata words per buf (k = 0..1), e.g. GPU tiling/stride/
// format. Any proc can read them for a live handle; zero on allocation.
// Generation-checked: stale handle -> get returns 0, set does nothing.
let bufMetaGet (h: int) (k: int) : int =
    let e = bufCheck h
    if kIsNull e || k < 0 || k > 1 then 0
    else int (if k = 0 then (bufEnt e).Meta0 else (bufEnt e).Meta1)

let bufMetaSet (h: int) (k: int) (v: int) =
    let e = bufCheck h
    if not (kIsNull e) && k >= 0 && k <= 1 then
        if bufCanUse e h = 1 then
            let mutable b = bufEnt e
            if k = 0 then b.Meta0 <- int64 v else b.Meta1 <- int64 v

// Drop one reference count; free at zero.
let bufRcDec (e: KPtr) =
    let mutable b = bufEnt e
    let rc = b.Refs - 1
    if rc <= 0 then bufFreeLocked e
    else b.Refs <- rc

// Release one of the caller's references (held first, else decline a grant).
let bufReleaseLocked (h: int) (e: KPtr) =
    let a = bufHFind e (bufMe ())
    if not (kIsNull a) && bufHeld a > 0 then
        bufHSetHeld a (bufHeld a - 1)
        bufHDrop e a
        bufRcDec e
    elif not (kIsNull a) && bufPend a > 0 then
        bufHSetPend a (bufPend a - 1)
        bufHDrop e a
        bufRcDec e
    elif bufCapViolation 3 h e = 1 then
        let _ = bufHDonorDec e (bufMe ())
        bufRcDec e

let bufRelease (h: int) =
    spinLock bufLock
    let e = bufCheck h
    if kIsNull e then bufBadHandle <- bufBadHandle + 1
    else bufReleaseLocked h e
    spinUnlock bufLock

// One of my references (held, or a grant I have not taken) -> gone. 1 = ok.
let bufMineDec (e: KPtr) (h: int) (op: int) : int =
    let a = bufHFind e (bufMe ())
    if not (kIsNull a) && bufHeld a > 0 then
        bufHSetHeld a (bufHeld a - 1)
        bufHDrop e a
        1
    elif not (kIsNull a) && bufPend a > 0 then
        bufHSetPend a (bufPend a - 1)
        bufHDrop e a
        1
    elif bufCapViolation op h e = 1 then
        let _ = bufHDonorDec e (bufMe ())
        1
    else 0

let bufGrant (e: KPtr) (ser: int) : int =
    let g = bufHGet e ser
    if kIsNull g then 0
    else
        bufHSetPend g (bufPend g + 1)
        1

let bufMineHeld (e: KPtr) : int =
    let a = bufHFind e (bufMe ())
    if not (kIsNull a) && (bufHeld a > 0 || bufPend a > 0) then 1 else 0

// Move my reference to proc `ser` (it must bufTake it). 1 = given.
let bufGiveTo (h: int) (ser: int) : int =
    spinLock bufLock
    let e = bufCheck h
    let r =
        if kIsNull e || ser < bufBearer then
            bufBadHandle <- bufBadHandle + 1
            0
        elif bufMineDec e h 4 = 0 then 0
        elif bufGrant e ser = 1 then 1
        else
            // holder pool exhausted: keep the reference rather than lose it
            let a = bufHGet e (bufMe ())
            if not (kIsNull a) then bufHSetHeld a (bufHeld a + 1)
            0
    spinUnlock bufLock
    r

// An extra reference for proc `ser`; I keep mine. 1 = shared.
let bufShareTo (h: int) (ser: int) : int =
    spinLock bufLock
    let e = bufCheck h
    let r =
        if kIsNull e || ser < bufBearer then
            bufBadHandle <- bufBadHandle + 1
            0
        elif bufMineHeld e = 0 && bufCapViolation 5 h e = 0 then 0
        elif bufGrant e ser = 1 then
            bufRcAdd e 1
            1
        else 0
    spinUnlock bufLock
    r

let bufHeldInc (e: KPtr) (ser: int) =
    let r = bufHGet e ser
    if not (kIsNull r) then
        bufHSetHeld r (bufHeld r + 1)
        bufHStamp r

// Accept a grant (to me, else a bearer grant). 1 = I now hold it.
let bufTakeLocked (h: int) (e: KPtr) : int =
    let me = bufMe ()
    let a = bufHFind e me
    let b = bufHFind e bufBearer
    if not (kIsNull a) && bufPend a > 0 then
        bufHSetPend a (bufPend a - 1)
        bufHSetHeld a (bufHeld a + 1)
        bufHStamp a
        1
    elif not (kIsNull a) && bufHeld a > 0 then 1
    elif not (kIsNull b) && bufPend b > 0 then
        bufHSetPend b (bufPend b - 1)
        bufHDrop e b
        bufHeldInc e me
        1
    elif bufCapViolation 6 h e = 1 then
        let _ = bufHDonorDec e me
        bufHeldInc e me
        1
    else 0

let bufTake (h: int) : int =
    spinLock bufLock
    let e = bufCheck h
    let r =
        if kIsNull e then
            bufBadHandle <- bufBadHandle + 1
            0
        else bufTakeLocked h e
    spinUnlock bufLock
    r

// Undo a grant to `ser` that was never delivered (ring full): back to me.
let bufReclaim (h: int) (ser: int) =
    spinLock bufLock
    let e = bufCheck h
    if not (kIsNull e) then
        let g = bufHFind e ser
        if not (kIsNull g) && bufPend g > 0 then
            bufHSetPend g (bufPend g - 1)
            bufHDrop e g
            bufHeldInc e (bufMe ())
    spinUnlock bufLock

// Proc `ser` is gone (procReapSlot): its grants are dropped, and its held
// references released when it had converted (strict) or in enforce mode.
// (In audit mode an unconverted proc's held count may stand for references
// it passed on implicitly: releasing those could free a buf still in use.)
let bufCapSweepOne (e: KPtr) (ser: int) : int =
    let a = bufHFind e ser
    if kIsNull a then 0
    else
        let n0 = bufPend a
        let n1 = if bufCapMode = 2 || (bufHRec a).Strict = 1 then bufHeld a else 0
        bufHSetPend a 0
        bufHSetHeld a (bufHeld a - n1)
        bufHDrop e a
        let mutable k = 0
        while k < n0 + n1 do
            if (bufEnt e).Refs > 0 then bufRcDec e
            k <- k + 1
        n0 + n1

let mutable bufCapSwept = 0
let bufCapSweep (ser: int) =
    if not (kIsNull bufTable) && ser > 0 then
        spinLock bufLock
        let mutable i = 1
        while i < bufNextIdx do
            let e = bufE i
            if (bufEnt e).Refs > 0 then
                bufCapSwept <- bufCapSwept + bufCapSweepOne e ser
            i <- i + 1
        spinUnlock bufLock

// Spawn adoption: a copied BufRef in the child (serial ser) owns its own
// reference, created from the spawner's.
let bufAdoptFor (h: int) (ser: int) =
    spinLock bufLock
    let e = bufCheck h
    if not (kIsNull e) then
        if bufMineHeld e = 1 || bufCapViolation 5 h e = 1 then
            let g = bufHGet e ser
            if not (kIsNull g) then bufHSetHeld g (bufHeld g + 1)
            bufRcAdd e 1
    spinUnlock bufLock


// Base of a contiguous buf (DMA, trusted native code). A scatter buf has
// none: kptrNull (counted) -- use bufChunk* / bufPageAddr.
let bufAddrPtr (h: int) : KPtr =
    let e = bufCheck h
    if kIsNull e then kptrNull
    elif bufCanUse e h = 0 then kptrNull
    elif bufIsSg e = 1 then
        bufSgAddrDenied <- bufSgAddrDenied + 1
        kptrNull
    else bufMemOf e
// int32-port: returns int until bdev crypto gfx gpu_bo gpu_drv gt_intel gt_test igc jfs mbench port (twin: bufAddrPtr)
let bufAddr (h: int) : int = ipcLegacyAddr (bufAddrPtr h)
let bufCap (h: int) =
    let e = bufCheck h
    if kIsNull e then 0 else bufCapPagesE e * 4096
let bufLen (h: int) =
    let e = bufCheck h
    if kIsNull e then 0 else (bufEnt e).Len
let bufRefs (h: int) =
    let e = bufCheck h
    if kIsNull e then 0 else (bufEnt e).Refs
let bufSetLen (h: int) (n: int) =
    let e = bufCheck h
    if not (kIsNull e) && bufCanUse e h = 1 then
        let cap = bufCapPagesE e * 4096
        let mutable b = bufEnt e
        b.Len <- (if n < 0 then 0 elif n > cap then cap else n)

// [off, off+n) in a scatter buf: kptrNull if it crosses a chunk end
// (counted as oob; bulk ops go through bufSpan pieces instead).
let mutable bufSgCross = 0
let bufSgAt (e: KPtr) (off: int) (n: int) : KPtr =
    let cs = 4096 <<< bufSgOrder
    let ci = off / cs
    let v = if ci < (bufEnt e).SgN then bufSgWord (bufMemOf e) ci else kptrNull
    let within = off - ci * cs
    if kIsNull v then kptrNull
    elif within + n > (4096 <<< bufSgChunkOrder v) then
        bufSgCross <- bufSgCross + 1
        kptrNull
    else kAdd (bufSgChunk v) (within * 1<bytes>)

// [off, off+n) inside the buf, kptrNull when out of bounds.
let bufAtPtr (h: int) (off: int) (n: int) : KPtr =
    let e = bufCheck h
    if kIsNull e then
        bufBadHandle <- bufBadHandle + 1
        kptrNull
    elif off < 0 || n < 0 || off + n > bufCapPagesE e * 4096 then
        bufOob <- bufOob + 1
        kptrNull
    elif bufCanUse e h = 0 then kptrNull
    elif bufIsSg e = 0 then kAdd (bufMemOf e) (off * 1<bytes>)
    else bufSgAt e off n

// Contiguous bytes available at off (to the end of its chunk / the buf).
let bufSpan (h: int) (off: int) : int =
    let e = bufCheck h
    if kIsNull e || off < 0 then 0
    else
        let cap = bufCapPagesE e * 4096
        if off >= cap then 0
        elif bufIsSg e = 0 then cap - off
        else
            let cs = 4096 <<< bufSgOrder
            let ci = off / cs
            let v = bufSgWord (bufMemOf e) ci
            let clen = 4096 <<< bufSgChunkOrder v
            clen - (off - ci * cs)

// Chunks of a buf (1 for a contiguous buf), their addresses and sizes, and
// the physical page holding byte off (GPU / IOMMU mapping, ring-3 maps).
let bufChunks (h: int) : int =
    let e = bufCheck h
    if kIsNull e then 0
    elif bufIsSg e = 1 then (bufEnt e).SgN
    else 1
let bufChunkPtr (h: int) (i: int) : KPtr =
    let e = bufCheck h
    if kIsNull e || bufCanUse e h = 0 then kptrNull
    elif bufIsSg e = 0 then (if i = 0 then bufMemOf e else kptrNull)
    elif i < 0 || i >= (bufEnt e).SgN then kptrNull
    else bufSgChunk (bufSgWord (bufMemOf e) i)
let bufChunkBytes (h: int) (i: int) : int =
    let e = bufCheck h
    if kIsNull e then 0
    elif bufIsSg e = 0 then (if i = 0 then bufCapPagesE e * 4096 else 0)
    elif i < 0 || i >= (bufEnt e).SgN then 0
    else 4096 <<< bufSgChunkOrder (bufSgWord (bufMemOf e) i)
let bufIsContig (h: int) : int =
    let e = bufCheck h
    if kIsNull e then 0 else 1 - bufIsSg e
let bufPagePtr (h: int) (off: int) : KPtr = bufAtPtr h ((off / 4096) * 4096) 4096

let bufRd8 (h: int) (off: int) =
    let a = bufAtPtr h off 1
    if kIsNull a then 0 else kRd8 a 0<bytes>
let bufRd32 (h: int) (off: int) =
    let a = bufAtPtr h off 4
    if kIsNull a then 0 else kRd32 a 0<bytes>
let bufRd64 (h: int) (off: int) =
    let a = bufAtPtr h off 8
    if kIsNull a then 0 else int (kRd64 a 0<bytes>)
let bufWr8 (h: int) (off: int) (v: int) =
    let a = bufAtPtr h off 1
    if not (kIsNull a) then kWr8 a 0<bytes> v
let bufWr32 (h: int) (off: int) (v: int) =
    let a = bufAtPtr h off 4
    if not (kIsNull a) then kWr32 a 0<bytes> v
let bufWr64 (h: int) (off: int) (v: int) =
    let a = bufAtPtr h off 8
    if not (kIsNull a) then kWr64 a 0<bytes> (int64 v)

// Copy n bytes buf -> buf, piece by piece across chunk ends. Returns n,
// or 0 (nothing copied) when either range is out of bounds / not allowed.
let bufCopy (dst: int) (doff: int) (src: int) (soff: int) (n: int) : int =
    let d0 = bufAtPtr dst doff 0
    let s0 = bufAtPtr src soff 0
    if n <= 0 || kIsNull d0 || kIsNull s0 || doff + n > bufCap dst || soff + n > bufCap src then 0
    else
        let mutable done_ = 0
        while done_ < n do
            let ds = bufSpan dst (doff + done_)
            let ss = bufSpan src (soff + done_)
            let k0 = if ds < ss then ds else ss
            let k = if k0 < n - done_ then k0 else n - done_
            kCopy (bufAtPtr dst (doff + done_) k) (bufAtPtr src (soff + done_) k) (k * 1<bytes>)
            done_ <- done_ + k
        bufCopiedBytes <- bufCopiedBytes + n
        bufCopies <- bufCopies + 1
        n

let bufFillRaw (a: KPtr) (n: int) (byteVal: int) =
    if not (kIsNull a) then
        let b = int64 (byteVal &&& 0xFF)
        let w2 = b ||| (b <<< 8)
        let w4 = w2 ||| (w2 <<< 16)
        let w = w4 ||| (w4 <<< 32)
        let n8 = n &&& ~~~7
        let mutable i = 0
        while i < n8 do
            kWr64 a (i * 1<bytes>) w
            i <- i + 8
        while i < n do
            kWr8 a (i * 1<bytes>) (byteVal &&& 0xFF)
            i <- i + 1

let bufFill (h: int) (off: int) (n: int) (byteVal: int) =
    if n > 0 && off >= 0 && off + n <= bufCap h && not (kIsNull (bufAtPtr h off 0)) then
        let mutable done_ = 0
        while done_ < n do
            let sp = bufSpan h (off + done_)
            let k = if sp < n - done_ then sp else n - done_
            bufFillRaw (bufAtPtr h (off + done_) k) k byteVal
            done_ <- done_ + k

// --- GC'd owners -------------------------------------------------------------
// A BufRef is a tiny heap object owning one reference, through an rt cleaner
// (kind bufKind, token = the handle): when the BufRef dies or its proc exits,
// rt runs bufRelease at the proc's next safe point. Spawn's graph copy adopts
// a copied BufRef: bufKind's adopt gives the child its own reference.

[<NoEquality; NoComparison>]
type BufRef = { BufH: int }

let bufRefMake (h: int) : BufRef = { BufH = h }

// Per-proc ipc state in the rt proc block (offsets 0..63 are ipc.fs's, RB7):
// the spawn serial, written by spawn for the pid's new proc. (The running
// proc's own serial is still read from its ctx page, bufMe: one load.)
let bufKind =
    cleanerKindWithAdopt (fun t -> bufRelease (int t)) (fun t child -> bufAdoptFor (int t) (ipcSerialOfPid (int child)))

let mutable bufHoldFails = 0

// Take ownership of one reference of h. If the proc's cleaner table is full
// the reference cannot be tracked: count it (bufHoldFails) so leaks show.
let bufHold (h: int) : BufRef =
    let r = bufRefMake h
    if not (cleanerAdd r bufKind (int64 h)) then
        bufHoldFails <- bufHoldFails + 1
    else
        gcPressureAdd (int64 (bufCap h) * 1L<bytes>)
    r

let bufOwn (bytes: int) : BufRef =
    let h = bufAlloc bytes
    bufHold h

// Return every pooled run to the page allocator (leak checks, low memory).
let bufPoolDrain () =
    spinLock bufLock
    let mutable o = 0
    while o < bufOrders do
        let mutable head = bufPoolHead o
        while not (kIsNull head) do
            let nx = kRdPtr head 0<bytes>
            bufPagesFree head (1 <<< o)
            head <- nx
        bufPoolSetHead o kptrNull
        bufPoolSetCount o 0
        o <- o + 1
    spinUnlock bufLock

let bufStatsPrint () =
    putS "[BUF] live="
    putd bufLive
    putS " pages="
    putd bufPagesLive
    putS " peak="
    putd bufPeak
    putS " allocs="
    putd bufAllocs
    putS " pool-hits="
    putd bufPoolHits
    putS " page-allocs="
    putd bufPageAllocs
    putS " cells="
    putd (gcCleanersLiveAll ())
    putS " copied="
    putd bufCopiedBytes
    putS " bad="
    putd bufBadHandle
    putS " oob="
    putd bufOob
    putS " holdfail="
    putd bufHoldFails
    nl ()
    putS "[BUFCAP] mode="
    putS (if bufCapMode = 2 then "enforce" else "audit")
    putS " implicit="
    putd bufCapImplicit
    putS " denied="
    putd bufCapDenied
    putS " strict="
    putd bufCapStrictEv
    putS " bearer="
    putd bufCapBearer
    putS " sg-bufs="
    putd bufSgAllocs
    putS " sg-cross="
    putd bufSgCross
    putS " swept="
    putd bufCapSwept
    putS " holders="
    putd bufHLive
    putS " holder-fails="
    putd bufHFails
    nl ()

// --- ring-3 mapping ------------------------------------------------------------
// Map a buf's pages into a user PML4 at va (4 KiB aligned) with U/S=1 and
// R/W per `writable`; intermediate tables are allocated (P|RW|US). The page
// count is the buf's capacity. Returns pages mapped (0 = bad handle).
// The buf must stay referenced while mapped (hold one ref for the mapping;
// bufUnmapUser clears the PTEs, then release).

// A user page-table entry: present | writable | user, table memory zeroed.
let bufPtUser = 7L

let bufPtEnsure (entry: KPtr) : KPtr =
    let e = kRd64 entry 0<bytes>
    if e &&& 1L = 1L then kvaOfPaddr ((((e &&& ((1L <<< 52) - 1L)) >>> 12) <<< 12) * 1L<paddr>)
    else
        let p = pageAllocK ()
        if not (kIsNull p) then
            kZero p pageBytes
            kWr64 entry 0<bytes> (int64 (paddrOfKva p) ||| bufPtUser)
        p

let bufPtSlot (table: KPtr) (va: int64) (shift: int) : KPtr =
    kAdd table (int ((va >>> shift) &&& 0x1FFL) * 8<bytes>)

let bufPtePtr (pml4: KPtr) (va: int64) : KPtr =
    let pdpt = bufPtEnsure (bufPtSlot pml4 va 39)
    if kIsNull pdpt then kptrNull
    else
        let pd = bufPtEnsure (bufPtSlot pdpt va 30)
        if kIsNull pd then kptrNull
        else
            let pt = bufPtEnsure (bufPtSlot pd va 21)
            if kIsNull pt then kptrNull else bufPtSlot pt va 12

let bufMapUser (root: KPtr) (h: int) (va: int64) (writable: int) : int =
    let a = bufPagePtr h 0
    if kIsNull a || kIsNull root then 0
    else
        let pages = bufCap h / 4096
        let flags = if writable = 1 then 7L else 5L
        let mutable i = 0
        while i < pages do
            let pte = bufPtePtr root (va + int64 (i * 4096))
            if not (kIsNull pte) then kWr64 pte 0<bytes> (int64 (paddrOfKva (bufPagePtr h (i * 4096))) ||| flags)
            i <- i + 1
        pages

let bufUnmapUser (root: KPtr) (va: int64) (pages: int) =
    let mutable i = 0
    while i < pages do
        let pte = bufPtePtr root (va + int64 (i * 4096))
        if not (kIsNull pte) then kWr64 pte 0<bytes> 0L
        i <- i + 1
    pageTlbFlushAll ()

// (The per-process GC heap policy and the spawn-time closure-graph copy
// moved verbatim to os/rt_heap.fs: runtime-aware code, owned by RB3/RB7.)
