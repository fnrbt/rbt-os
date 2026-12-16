[<AutoOpen>]
module Ipc

// ============================================================================
// Ring buffer (physical memory, lock-free SPSC)
// ============================================================================

let ringSerialMagic = (0x5E41 <<< 16) ||| 0x1A15

// Layout: head@0 tail@4 cap@8 waiter@12, cap x 32-bit entries @16, then
// the creator's identity @16+cap*4: ctx page, spawn serial (ctx+2048+544),
// then @32+cap*4 the reader's serial + 1 (0 = not set; ringSetReader): the
// proc that bufs sent with ringSendBuf are given to.
// ringOwnerAlive (proc.fs) uses it so a server can tell whether the proc
// that created a reply ring is still alive before writing to it.
let ringCreate (cap: int) =
    let mutable result = 0
    if cap > 1 && (cap &&& (cap - 1)) = 0 then
        let pages = ((40 + cap * 4) + 4095) / 4096
        let addr = pageAllocContiguous pages
        if addr <> 0 then
            ptrWrite32 addr 0
            ptrWrite32Off addr 4 0
            ptrWrite32Off addr 8 cap
            ptrWrite32Off addr 12 0
            let ctx = ctxSelfAddr ()
            ptrWrite64 (addr + 16 + cap * 4) ctx
            // serial only from a spawned proc's ctx (magic set by spawn);
            // kernel/AP ctx pages may hold anything there -> 0 = kernel
            let ser = if ptrRead64 (ctx + 2600) = ringSerialMagic then ptrRead64 (ctx + 2592) else 0
            ptrWrite64 (addr + 24 + cap * 4) ser
            ptrWrite64 (addr + 32 + cap * 4) 0
            result <- addr
    result

let ringOwnerCtx (rb: int) : int = ptrRead64 (rb + 16 + ptrRead32Off rb 8 * 4)
let ringOwnerSerial (rb: int) : int = ptrRead64 (rb + 24 + ptrRead32Off rb 8 * 4)

// Spawn serial of the running proc: its identity for buf ownership (0 =
// kernel / AP scheduler context; serials never repeat, pids do).
let bufMe () : int =
    let ctx = ctxSelfAddr ()
    if ptrRead64 (ctx + 2600) = ringSerialMagic then ptrRead64 (ctx + 2592) else 0

// The reader of a ring registers itself (once, before data flows); bufs sent
// with ringSendBuf are then given to it. -1 = no reader registered.
let ringSetReader (rb: int) =
    ptrWrite64 (rb + 32 + ptrRead32Off rb 8 * 4) (bufMe () + 1)
let ringReaderSerial (rb: int) : int = ptrRead64 (rb + 32 + ptrRead32Off rb 8 * 4) - 1

let ringTryWrite (rb: int) (value: int) =
    let head = ptrRead32 rb
    let tail = ptrRead32Off rb 4
    let cap = ptrRead32Off rb 8
    let mask = cap - 1
    let nextHead = (head + 1) &&& mask
    if nextHead = tail then 0
    else
        ptrWrite32Idx rb 16 head 4 value
        ptrWrite32 rb nextHead
        1

let ringTryRead (rb: int) =
    let head = ptrRead32 rb
    let tail = ptrRead32Off rb 4
    if head = tail then -1
    else
        let cap = ptrRead32Off rb 8
        let mask = cap - 1
        let value = ptrRead32Idx rb 16 tail 4
        ptrWrite32Off rb 4 ((tail + 1) &&& mask)
        value

// ============================================================================
// Ref-counted message buffers (slab allocator)
// ============================================================================
// Layout: [refcount:i32][size:i32][payload...]
// Small messages (<= 256 bytes total) use arena + free lists.
// Large messages get dedicated page(s).

let mutable msgArenaBase = 0
let mutable msgArenaOff = 0
let mutable msgArenaEnd = 0
let mutable msgAllocLock = 0  // SMP lock for msgAlloc/msgRelease (0 = no-op before init)

// Msg handles (track M, M6a): msgAlloc returns a handle, never an address.
// Rings and other procs only ever see handles; msgPayload/msgAt resolve
// one to the block in the caller. Table: msgTabCap entries of 16 bytes
// [block addr:8][gen:4][next free idx + 1:4], out of every GC heap.
// Handle = (gen <<< 16) ||| idx, gen 1..0x7FFF: never 0, never negative,
// always >= 0x10000 (callers tell msgs from small status values with
// `m > 0x10000`, e.g. acpi_svc). Only msgHIdx/msgHGen know the split.
// The small-block free-list heads live in the msgMeta page (128 x 8 bytes),
// not in a GC array.
let msgTabCap = 32768
let mutable msgTab = 0
let mutable msgMeta = 0
let mutable msgSink = 0        // stand-in block for bad handles (audit mode)
let mutable msgTabNext = 0     // next never-used index
let mutable msgTabFree = 0     // free index + 1 (0 = none)
let mutable msgTabLive = 0
let mutable msgTabFull = 0
let mutable msgBadCount = 0

let msgHIdx (h: int) = h &&& 0xFFFF
let msgHGen (h: int) = (h >>> 16) &&& 0x7FFF
let msgEnt (idx: int) = msgTab + idx * 16

// under msgAllocLock (or single-threaded boot)
let msgTabInit () =
    if msgTab = 0 then
        let m = pageAllocContiguous 1
        let sk = pageAllocContiguous 1
        let t = pageAllocContiguous (msgTabCap * 16 / 4096)
        if m <> 0 && sk <> 0 && t <> 0 then
            memzero m 4096
            memzero sk 4096
            memzero t (msgTabCap * 16)
            msgMeta <- m
            msgSink <- sk
            msgTab <- t

let msgFreeHead (idx: int) = ptrRead64 (msgMeta + idx * 8)
let msgSetFreeHead (idx: int) (v: int) = ptrWrite64 (msgMeta + idx * 8) v

let msgTabTakeNew () : int =
    if msgTabNext < msgTabCap then
        let idx = msgTabNext
        msgTabNext <- idx + 1
        idx
    else -1

let msgTabTake () : int =
    if msgTabFree <> 0 then
        let idx = msgTabFree - 1
        msgTabFree <- ptrRead32Off (msgEnt idx) 12
        idx
    else msgTabTakeNew ()

// under msgAllocLock: a handle for block b (0 = table full)
let msgTabGet (b: int) : int =
    let idx = msgTabTake ()
    if idx < 0 then
        msgTabFull <- msgTabFull + 1
        0
    else
        let e = msgEnt idx
        let g0 = ptrRead32Off e 8
        let g = if g0 = 0 then 1 else g0
        ptrWrite32Off e 8 g
        ptrWrite32Off e 12 0
        ptrWrite64 e b
        msgTabLive <- msgTabLive + 1
        (g <<< 16) ||| idx

// under msgAllocLock: retire a handle (its gen moves on: stale copies fail)
let msgTabPut (idx: int) =
    let e = msgEnt idx
    ptrWrite64 e 0
    let g = (ptrRead32Off e 8 + 1) &&& 0x7FFF
    ptrWrite32Off e 8 (if g = 0 then 1 else g)
    ptrWrite32Off e 12 msgTabFree
    msgTabFree <- idx + 1
    msgTabLive <- msgTabLive - 1

// Table entry for a handle, 0 = out of range (gen not checked).
let msgEntOf (h: int) : int =
    let idx = msgHIdx h
    if h > 0 && msgTab <> 0 && idx < msgTabNext then msgEnt idx else 0

// Block address of a live handle, 0 = stale or bad. Lock-free.
let msgBlk (h: int) : int =
    let e = msgEntOf h
    if e <> 0 && ptrRead32Off e 8 = msgHGen h then ptrRead64 e else 0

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
let msgBlkChecked (op: int) (h: int) : int =
    let b = msgBlk h
    if b <> 0 then b
    else
        msgBad op h
        msgSink

let msgAlign8 (n: int) = (n + 7) &&& ~~~7

let mutable msgPagePool = 0
let mutable msgPagePoolN = 0
let mutable msgPagePoolHits = 0

let msgBlkInit (addr: int) (payloadSize: int) : int =
    if addr <> 0 then
        ptrWrite32 addr 1
        ptrWrite32Off addr 4 payloadSize
    addr

// under msgAllocLock
let msgAllocSmall (totalSize: int) (payloadSize: int) : int =
    let idx = totalSize / 8 - 1
    let head = msgFreeHead idx
    if head <> 0 then
        msgSetFreeHead idx (ptrRead32 head)
        msgBlkInit head payloadSize
    else
        if msgArenaOff + totalSize > msgArenaEnd then
            let page = pageAlloc ()
            if page = 0 then 0
            else
                msgArenaBase <- page
                msgArenaOff <- page + totalSize
                msgArenaEnd <- page + 4096
                msgBlkInit page payloadSize
        else
            let addr = msgArenaOff
            msgArenaOff <- addr + totalSize
            msgBlkInit addr payloadSize

// under msgAllocLock
let msgAllocLarge (totalSize: int) (payloadSize: int) : int =
    let pages = (totalSize + 4095) / 4096
    // one-page messages (packets): recycled through a small pool
    // instead of a page alloc + free per packet (track M)
    let pooled = if pages = 1 then msgPagePool else 0
    if pooled <> 0 then
        msgPagePool <- ptrRead64 pooled
        msgPagePoolN <- msgPagePoolN - 1
        msgPagePoolHits <- msgPagePoolHits + 1
    let addr = if pooled <> 0 then pooled else pageAllocContiguous pages
    msgBlkInit addr payloadSize

// Messages over 1 KB come straight from pageAllocContiguous (see msgAlloc):
// give their pages back. (They used to leak: one page per received packet.)
let msgFreeLarge (msg: int) (totalSize: int) =
    let pages = (totalSize + 4095) / 4096
    if pages = 1 && msgPagePoolN < 64 then
        ptrWrite64 msg msgPagePool
        msgPagePool <- msg
        msgPagePoolN <- msgPagePoolN + 1
    else
        let mutable i = 0
        while i < pages do
            pageFree (msg + i * 4096)
            i <- i + 1

let msgReleaseSmall (msg: int) (totalSize: int) =
    let idx = totalSize / 8 - 1
    ptrWrite32 msg (msgFreeHead idx)
    msgSetFreeHead idx msg

// under msgAllocLock: give a block back
let msgFreeBlk (b: int) =
    let totalSize = msgAlign8 (8 + ptrRead32Off b 4)
    if totalSize <= 1024 then msgReleaseSmall b totalSize
    else msgFreeLarge b totalSize

// under msgAllocLock: block + handle (0 = out of memory or handles)
let msgAllocLocked (payloadSize: int) : int =
    msgTabInit ()
    if msgTab = 0 then 0
    else
        let totalSize = msgAlign8 (8 + payloadSize)
        let b = if totalSize <= 1024 then msgAllocSmall totalSize payloadSize else msgAllocLarge totalSize payloadSize
        if b = 0 then 0
        else
            let h = msgTabGet b
            if h = 0 then msgFreeBlk b
            h

// Returns a msg handle (> 0), 0 on failure.
let msgAlloc (payloadSize: int) : int =
    spinLock msgAllocLock
    let h = msgAllocLocked payloadSize
    spinUnlock msgAllocLock
    h

let msgPayload (msg: int) = msgBlkChecked 1 msg + 8
let msgSize (msg: int) = ptrRead32Off (msgBlkChecked 2 msg) 4
let msgRefCount (msg: int) = ptrRead32 (msgBlkChecked 3 msg)
// 1 = a live msg handle
let msgValid (msg: int) = if msgBlk msg <> 0 then 1 else 0

// Payload address of [off, off+n) of a live msg, 0 = bad handle or range.
let msgAt (msg: int) (off: int) (n: int) : int =
    let b = msgBlk msg
    if b <> 0 && off >= 0 && n >= 0 && off + n <= ptrRead32Off b 4 then b + 8 + off
    else
        msgBad 4 msg
        0

let msgAddRef (msg: int) =
    spinLock msgAllocLock
    let b = msgBlk msg
    if b <> 0 then ptrWrite32 b (ptrRead32 b + 1)
    spinUnlock msgAllocLock
    if b = 0 then msgBad 5 msg

// under msgAllocLock: 1 = released, 0 = bad handle
let msgReleaseLocked (msg: int) : int =
    let b = msgBlk msg
    if b = 0 then 0
    else
        let rc = ptrRead32 b - 1
        if rc <= 0 then
            msgFreeBlk b
            msgTabPut (msgHIdx msg)
        else ptrWrite32 b rc
        1

let msgRelease (msg: int) =
    spinLock msgAllocLock
    let ok = msgReleaseLocked msg
    spinUnlock msgAllocLock
    if ok = 0 then msgBad 6 msg

let msgWriteI32 (msg: int) (off: int) (v: int) =
    ptrWrite32Idx (msgBlkChecked 7 msg) 8 off 1 v

let msgReadI32 (msg: int) (off: int) =
    ptrRead32Idx (msgBlkChecked 8 msg) 8 off 1

let msgWriteI64 (msg: int) (off: int) (v: int) =
    ptrWrite64 (msgBlkChecked 9 msg + 8 + off) v

let msgReadI64 (msg: int) (off: int) =
    ptrRead64 (msgBlkChecked 10 msg + 8 + off)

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
let bufEntry = 64           // +32/+40: two metadata words (bufMetaGet/Set), +48 holder list
[<Literal>]
let bufOrders = 13          // 1 .. 4096 pages (16 MiB: a 2560x1600 XRGB frame)
let mutable bufTable = 0
let mutable bufLock = 0
let mutable bufFreeIdx = 0     // free-entry list head (index + 1; 0 = empty)
let mutable bufNextIdx = 1     // never-used entries start here (0 is invalid)
let mutable bufPool = 0        // bufOrders heads, then bufOrders counts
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

let bufE (idx: int) = bufTable + idx * bufEntry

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
let mutable bufHTab = 0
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

// record: +0 next (index+1) +4 buf index +8 serial +16 held +20 pending
//         +24 strict (owner had converted) +28 pid (for logs)
let bufHR (i: int) = bufHTab + i * bufHEnt
let bufHeld (a: int) = ptrRead32 (a + 16)
let bufPend (a: int) = ptrRead32 (a + 20)
let bufHSetHeld (a: int) (v: int) = ptrWrite32 (a + 16) v
let bufHSetPend (a: int) (v: int) = ptrWrite32 (a + 20) v

// ctx fields (ctx+2048+584.. = gstCapStrict / gstCapImplicit / gstCapDenied)
let bufCtxOk (ctx: int) = if ptrRead64 (ctx + 2600) = ringSerialMagic then 1 else 0
let bufMeStrict () : int =
    let ctx = ctxSelfAddr ()
    if bufCtxOk ctx = 1 then ptrRead64 (ctx + 2632) else 0
let bufMePid () : int =
    let ctx = ctxSelfAddr ()
    if bufCtxOk ctx = 1 then ptrRead64 (ctx + 2048 + 104) else 0

// This proc follows the capability rules: enforce them for it.
let bufCapStrict () =
    let ctx = ctxSelfAddr ()
    if bufCtxOk ctx = 1 then ptrWrite64 (ctx + 2632) 1

// Self-tests that provoke violations on purpose: enforced, not STRICT.
let bufCapEnforceTest () =
    let ctx = ctxSelfAddr ()
    if bufCtxOk ctx = 1 then ptrWrite64 (ctx + 2632) 2

let bufHStamp (a: int) =
    ptrWrite32 (a + 24) (bufMeStrict ())
    ptrWrite32 (a + 28) (bufMePid ())

let bufHFind (e: int) (ser: int) : int =
    let mutable i = ptrRead32 (e + 48)
    let mutable r = 0
    while i <> 0 && r = 0 do
        let a = bufHR (i - 1)
        if ptrRead64 (a + 8) = ser then r <- a
        else i <- ptrRead32 a
    r

let bufHNewIdx () : int =
    if bufHFree <> 0 then
        let f = bufHFree - 1
        bufHFree <- ptrRead32 (bufHR f)
        f
    elif bufHNext < bufHMax then
        let f = bufHNext
        bufHNext <- f + 1
        f
    else -1

let bufHAdd (e: int) (ser: int) : int =
    let i = bufHNewIdx ()
    if i < 0 then
        bufHFails <- bufHFails + 1
        0
    else
        let a = bufHR i
        ptrWrite32 a (ptrRead32 (e + 48))
        ptrWrite32 (a + 4) ((e - bufTable) / bufEntry)
        ptrWrite64 (a + 8) ser
        ptrWrite64 (a + 16) 0
        ptrWrite64 (a + 24) 0
        ptrWrite32 (e + 48) (i + 1)
        bufHLive <- bufHLive + 1
        a

let bufHGet (e: int) (ser: int) : int =
    let a = bufHFind e ser
    if a <> 0 then a else bufHAdd e ser

let bufHFreeRec (a: int) =
    ptrWrite32 a bufHFree
    bufHFree <- (a - bufHTab) / bufHEnt + 1
    bufHLive <- bufHLive - 1

// Unlink + free a record that holds nothing any more.
let bufHDrop (e: int) (a: int) =
    if a <> 0 && bufHeld a = 0 && bufPend a = 0 then
        let ai = (a - bufHTab) / bufHEnt + 1
        if ptrRead32 (e + 48) = ai then ptrWrite32 (e + 48) (ptrRead32 a)
        else
            let mutable p = bufHR (ptrRead32 (e + 48) - 1)
            while ptrRead32 p <> ai && ptrRead32 p <> 0 do
                p <- bufHR (ptrRead32 p - 1)
            if ptrRead32 p = ai then ptrWrite32 p (ptrRead32 a)
        bufHFreeRec a

// All records of a buf being freed
let bufHFreeAll (e: int) =
    let mutable i = ptrRead32 (e + 48)
    while i <> 0 do
        let a = bufHR (i - 1)
        i <- ptrRead32 a
        bufHFreeRec a
    ptrWrite32 (e + 48) 0

// Implicit-transfer donor: another holder, a pending grant first.
let bufHScore (a: int) (me: int) : int =
    if ptrRead64 (a + 8) = me then 0
    elif bufPend a > 0 then 2
    elif bufHeld a > 0 then 1
    else 0

let bufHDonor (e: int) (me: int) : int =
    let mutable i = ptrRead32 (e + 48)
    let mutable best = 0
    let mutable bs = 0
    while i <> 0 do
        let a = bufHR (i - 1)
        let sc = bufHScore a me
        if sc > bs then
            best <- a
            bs <- sc
        i <- ptrRead32 a
    best

// Take one reference away from a donor (pending first). 1 = done.
let bufHDonorDec (e: int) (me: int) : int =
    let d = bufHDonor e me
    if d = 0 then 0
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

let bufCapLog (kind: string) (op: int) (h: int) (e: int) =
    if bufCapLogged < bufCapLogMax then
        bufCapLogged <- bufCapLogged + 1
        let d = if e <> 0 then bufHDonor e (bufMe ()) else 0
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
        putd (if d <> 0 then ptrRead64 (d + 8) else -2)
        putS " holder-pid="
        putd (if d <> 0 then ptrRead32 (d + 28) else -1)
        nl ()

// A use without a reference. 1 = carry out as an implicit transfer (audit),
// 0 = denied. take: a converted receiver of an unconverted sender's buf is
// not its fault, so a strict proc's take falls back to the implicit
// transfer. Strict level 2 (bufCapEnforceTest, self-tests) denies
// everything and logs "denied (test)" rather than STRICT.
let bufCapViolation (op: int) (h: int) (e: int) : int =
    let ctx = ctxSelfAddr ()
    let ok = bufCtxOk ctx
    let lvl = bufMeStrict ()
    let strict = if op = 6 && lvl = 1 then 0 else lvl
    if bufCapMode = 2 || strict >= 1 then
        bufCapDenied <- bufCapDenied + 1
        if ok = 1 then ptrWrite64 (ctx + 2648) (ptrRead64 (ctx + 2648) + 1)
        if strict = 1 then
            bufCapStrictEv <- bufCapStrictEv + 1
            bufCapLog "STRICT denied" op h e
        elif strict = 2 then bufCapLog "denied (test)" op h e
        else bufCapLog "denied" op h e
        0
    else
        bufCapImplicit <- bufCapImplicit + 1
        if ok = 1 then ptrWrite64 (ctx + 2640) (ptrRead64 (ctx + 2640) + 1)
        bufCapLog "implicit" op h e
        1

// May the running proc touch buf entry e? (holds it or was given it)
let bufCanUse (e: int) (h: int) : int =
    let a = bufHFind e (bufMe ())
    if a <> 0 && (bufHeld a > 0 || bufPend a > 0) then 1
    else bufCapViolation 1 h e

let bufGenNext (old: int) : int =
    if bufGenSeed = 0 then bufGenSeed <- cpuRdtsc () ||| 1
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
    if bufTable = 0 then
        let t = pageAllocContiguous (bufMax * bufEntry / 4096)
        let pl = pageAllocContiguous 1
        let ht = pageAllocContiguous (bufHMax * bufHEnt / 4096)
        if t <> 0 && pl <> 0 && ht <> 0 then
            memzero t (bufMax * bufEntry)
            memzero pl 4096
            bufLock <- pl + 2048
            bufPool <- pl
            bufHTab <- ht
            bufTable <- t
    spinUnlock ipcInitLock

let bufOrderOf (pages: int) =
    let mutable o = 0
    while (1 <<< o) < pages do o <- o + 1
    o

// Pages for one run of order o: pool first, page allocator otherwise.
let bufRunGet (o: int) : int =
    let head = ptrRead64 (bufPool + o * 8)
    if head <> 0 then
        ptrWrite64 (bufPool + o * 8) (ptrRead64 head)
        ptrWrite64 (bufPool + 128 + o * 8) (ptrRead64 (bufPool + 128 + o * 8) - 1)
        bufPoolHits <- bufPoolHits + 1
        head
    else
        bufPageAllocs <- bufPageAllocs + 1
        pageAllocContiguous (1 <<< o)

// Runs cached per order: bufPoolKeep for small runs, fewer for big ones
// (at most ~8 MiB cached per order above 128 KiB).
let bufKeepFor (o: int) =
    if o <= 5 then bufPoolKeep
    else
        let k = 2048 >>> o
        if k < 1 then 1 else k

let bufRunPut (o: int) (addr: int) =
    let n = ptrRead64 (bufPool + 128 + o * 8)
    if n < bufKeepFor o then
        ptrWrite64 addr (ptrRead64 (bufPool + o * 8))
        ptrWrite64 (bufPool + o * 8) addr
        ptrWrite64 (bufPool + 128 + o * 8) (n + 1)
    else
        let mutable i = 0
        while i < (1 <<< o) do
            pageFree (addr + i * 4096)
            i <- i + 1

let bufEntryGet () : int =
    if bufFreeIdx <> 0 then
        let i = bufFreeIdx - 1
        bufFreeIdx <- ptrRead32 (bufE i + 24)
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
// one smaller) behind the same handle. Entry: +0 chunk-list page (8-byte
// entries: chunk address | order), +56 chunk count, +60 capacity in pages.
// Contiguous: +56 = 0. Accessors work on both; bufAddr is only for
// contiguous bufs (0 for a scatter buf): DMA / GPU code walks the chunks
// (bufChunks / bufChunkAddr / bufChunkBytes) or pages (bufPageAddr).
[<Literal>]
let bufSgOrder = 9             // 2 MiB chunks
[<Literal>]
let bufSgMax = 512             // chunks per buf: 1 GiB
let bufMaxBytes = bufSgMax * (4096 <<< bufSgOrder)
let mutable bufSgAllocs = 0
let mutable bufSgAddrDenied = 0

let bufIsSg (e: int) = if ptrRead32 (e + 56) <> 0 then 1 else 0
let bufCapPagesE (e: int) =
    if bufIsSg e = 1 then ptrRead32 (e + 60) else 1 <<< ptrRead32 (e + 8)

// Free the chunks of a scatter list (count n) and the list page.
let bufSgFree (lst: int) (n: int) =
    let mutable i = 0
    while i < n do
        let v = ptrRead64 (lst + i * 8)
        bufRunPut (v &&& 0xFFF) (v &&& ~~~0xFFF)
        i <- i + 1
    pageFree lst

// Build a scatter list for `pages` pages: list page or 0 (nothing kept).
let bufSgBuild (pages: int) : int =
    let per = 1 <<< bufSgOrder
    let n = (pages + per - 1) / per
    if n > bufSgMax then 0
    else
        let lst = pageAlloc ()
        if lst = 0 then 0
        else
            let mutable i = 0
            let mutable ok = 1
            while i < n && ok = 1 do
                let left = pages - i * per
                let o = if left >= per then bufSgOrder else bufOrderOf left
                let a = bufRunGet o
                if a = 0 then ok <- 0
                else
                    ptrWrite64 (lst + i * 8) (a ||| o)
                    i <- i + 1
            if ok = 1 then lst
            else
                bufSgFree lst i
                0

// Fill a fresh entry (owner: the caller); returns the handle.
let bufEntrySet (idx: int) (addr: int) (o: int) (sgN: int) (pages: int) (bytes: int) : int =
    let e = bufE idx
    let gen = bufGenNext (ptrRead32 (e + 20))
    ptrWrite32 (e + 48) 0
    let hr = bufHAdd e (bufMe ())
    if hr <> 0 then
        bufHSetHeld hr 1
        bufHStamp hr
    ptrWrite64 e addr
    ptrWrite32 (e + 8) o
    ptrWrite32 (e + 12) 1
    ptrWrite32 (e + 16) bytes
    ptrWrite32 (e + 20) gen
    ptrWrite64 (e + 32) 0
    ptrWrite64 (e + 40) 0
    ptrWrite32 (e + 56) sgN
    ptrWrite32 (e + 60) pages
    bufLive <- bufLive + 1
    if bufLive > bufPeak then bufPeak <- bufLive
    bufPagesLive <- bufPagesLive + pages
    bufAllocs <- bufAllocs + 1
    (gen <<< 12) ||| idx

let bufEntryPut (idx: int) =
    ptrWrite32 (bufE idx + 24) bufFreeIdx
    bufFreeIdx <- idx + 1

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
            let addr = if o < bufOrders then bufRunGet o else 0
            if addr <> 0 then bufEntrySet idx addr o 0 (1 <<< o) bytes
            elif o <= bufSgOrder then
                bufEntryPut idx
                0
            else
                let lst = bufSgBuild pages
                if lst = 0 then
                    bufEntryPut idx
                    0
                else
                    bufSgAllocs <- bufSgAllocs + 1
                    let per = 1 <<< bufSgOrder
                    bufEntrySet idx lst bufSgOrder ((pages + per - 1) / per) pages bytes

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
    if bufTable = 0 then bufInit ()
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

// Entry address for a live handle, 0 for a stale/forged one.
let bufCheck (h: int) : int =
    let idx = h &&& 0xFFF
    let gen = (h >>> 12) &&& 0x7FFFF
    if h <= 0 || idx = 0 || idx >= bufMax || bufTable = 0 then 0
    else
        let e = bufE idx
        if ptrRead32 (e + 20) = gen && ptrRead32 (e + 12) > 0 then e else 0

let bufValid (h: int) = if bufCheck h <> 0 then 1 else 0

let bufRcAdd (e: int) (d: int) = ptrWrite32 (e + 12) (ptrRead32 (e + 12) + d)

// One more reference for the caller (a holder, or one given it).
let bufRetainLocked (h: int) (e: int) =
    let me = bufMe ()
    let a = bufHFind e me
    if a <> 0 && (bufHeld a > 0 || bufPend a > 0) then
        bufHSetHeld a (bufHeld a + 1)
        bufRcAdd e 1
    elif bufCapViolation 2 h e = 1 then
        let r = bufHGet e me
        if r <> 0 then
            bufHSetHeld r (bufHeld r + 1)
            bufHStamp r
        bufRcAdd e 1

let bufRetain (h: int) =
    spinLock bufLock
    let e = bufCheck h
    if e <> 0 then bufRetainLocked h e
    else bufBadHandle <- bufBadHandle + 1
    spinUnlock bufLock

let bufFreeLocked (e: int) =
    let o = ptrRead32 (e + 8)
    let pages = bufCapPagesE e
    if bufIsSg e = 1 then bufSgFree (ptrRead64 e) (ptrRead32 (e + 56))
    else bufRunPut o (ptrRead64 e)
    ptrWrite64 e 0
    ptrWrite32 (e + 12) 0
    ptrWrite32 (e + 56) 0
    bufHFreeAll e
    bufLive <- bufLive - 1
    bufPagesLive <- bufPagesLive - pages
    ptrWrite32 (e + 24) bufFreeIdx
    bufFreeIdx <- (e - bufTable) / bufEntry + 1

// Two 64-bit metadata words per buf (k = 0..1), e.g. GPU tiling/stride/
// format. Any proc can read them for a live handle; zero on allocation.
// Generation-checked: stale handle -> get returns 0, set does nothing.
let bufMetaGet (h: int) (k: int) : int =
    let e = bufCheck h
    if e = 0 || k < 0 || k > 1 then 0 else ptrRead64 (e + 32 + k * 8)

let bufMetaSet (h: int) (k: int) (v: int) =
    let e = bufCheck h
    if e <> 0 && k >= 0 && k <= 1 then
        if bufCanUse e h = 1 then ptrWrite64 (e + 32 + k * 8) v

// Drop one reference count; free at zero.
let bufRcDec (e: int) =
    let rc = ptrRead32 (e + 12) - 1
    if rc <= 0 then bufFreeLocked e
    else ptrWrite32 (e + 12) rc

// Release one of the caller's references (held first, else decline a grant).
let bufReleaseLocked (h: int) (e: int) =
    let a = bufHFind e (bufMe ())
    if a <> 0 && bufHeld a > 0 then
        bufHSetHeld a (bufHeld a - 1)
        bufHDrop e a
        bufRcDec e
    elif a <> 0 && bufPend a > 0 then
        bufHSetPend a (bufPend a - 1)
        bufHDrop e a
        bufRcDec e
    elif bufCapViolation 3 h e = 1 then
        let _ = bufHDonorDec e (bufMe ())
        bufRcDec e

let bufRelease (h: int) =
    spinLock bufLock
    let e = bufCheck h
    if e = 0 then bufBadHandle <- bufBadHandle + 1
    else bufReleaseLocked h e
    spinUnlock bufLock

// One of my references (held, or a grant I have not taken) -> gone. 1 = ok.
let bufMineDec (e: int) (h: int) (op: int) : int =
    let a = bufHFind e (bufMe ())
    if a <> 0 && bufHeld a > 0 then
        bufHSetHeld a (bufHeld a - 1)
        bufHDrop e a
        1
    elif a <> 0 && bufPend a > 0 then
        bufHSetPend a (bufPend a - 1)
        bufHDrop e a
        1
    elif bufCapViolation op h e = 1 then
        let _ = bufHDonorDec e (bufMe ())
        1
    else 0

let bufGrant (e: int) (ser: int) : int =
    let g = bufHGet e ser
    if g <> 0 then bufHSetPend g (bufPend g + 1)
    if g <> 0 then 1 else 0

// Move my reference to proc `ser` (it must bufTake it). 1 = given.
let bufGiveTo (h: int) (ser: int) : int =
    spinLock bufLock
    let e = bufCheck h
    let r =
        if e = 0 || ser < bufBearer then
            bufBadHandle <- bufBadHandle + 1
            0
        elif bufMineDec e h 4 = 0 then 0
        elif bufGrant e ser = 1 then 1
        else
            // holder pool exhausted: keep the reference rather than lose it
            let a = bufHGet e (bufMe ())
            if a <> 0 then bufHSetHeld a (bufHeld a + 1)
            0
    spinUnlock bufLock
    r

// An extra reference for proc `ser`; I keep mine. 1 = shared.
let bufShareTo (h: int) (ser: int) : int =
    spinLock bufLock
    let e = bufCheck h
    let r =
        if e = 0 || ser < bufBearer then
            bufBadHandle <- bufBadHandle + 1
            0
        else
            let a = bufHFind e (bufMe ())
            let mine = if a <> 0 && (bufHeld a > 0 || bufPend a > 0) then 1 else 0
            if mine = 0 && bufCapViolation 5 h e = 0 then 0
            elif bufGrant e ser = 1 then
                bufRcAdd e 1
                1
            else 0
    spinUnlock bufLock
    r

// Accept a grant (to me, else a bearer grant). 1 = I now hold it.
let bufTakeLocked (h: int) (e: int) : int =
    let me = bufMe ()
    let a = bufHFind e me
    let b = bufHFind e bufBearer
    if a <> 0 && bufPend a > 0 then
        bufHSetPend a (bufPend a - 1)
        bufHSetHeld a (bufHeld a + 1)
        bufHStamp a
        1
    elif a <> 0 && bufHeld a > 0 then 1
    elif b <> 0 && bufPend b > 0 then
        bufHSetPend b (bufPend b - 1)
        bufHDrop e b
        let r = bufHGet e me
        if r <> 0 then
            bufHSetHeld r (bufHeld r + 1)
            bufHStamp r
        1
    elif bufCapViolation 6 h e = 1 then
        let _ = bufHDonorDec e me
        let r = bufHGet e me
        if r <> 0 then
            bufHSetHeld r (bufHeld r + 1)
            bufHStamp r
        1
    else 0

let bufTake (h: int) : int =
    spinLock bufLock
    let e = bufCheck h
    let r =
        if e = 0 then
            bufBadHandle <- bufBadHandle + 1
            0
        else bufTakeLocked h e
    spinUnlock bufLock
    r

// Undo a grant to `ser` that was never delivered (ring full): back to me.
let bufReclaim (h: int) (ser: int) =
    spinLock bufLock
    let e = bufCheck h
    if e <> 0 then
        let g = bufHFind e ser
        if g <> 0 && bufPend g > 0 then
            bufHSetPend g (bufPend g - 1)
            bufHDrop e g
            let a = bufHGet e (bufMe ())
            if a <> 0 then
                bufHSetHeld a (bufHeld a + 1)
                bufHStamp a
    spinUnlock bufLock

// Proc `ser` is gone (procReapSlot): its grants are dropped, and its held
// references released when it had converted (strict) or in enforce mode.
// (In audit mode an unconverted proc's held count may stand for references
// it passed on implicitly: releasing those could free a buf still in use.)
let bufCapSweepOne (e: int) (ser: int) : int =
    let a = bufHFind e ser
    if a = 0 then 0
    else
        let n0 = bufPend a
        let n1 = if bufCapMode = 2 || ptrRead32 (a + 24) = 1 then bufHeld a else 0
        bufHSetPend a 0
        bufHSetHeld a (bufHeld a - n1)
        bufHDrop e a
        let mutable k = 0
        while k < n0 + n1 do
            if ptrRead32 (e + 12) > 0 then bufRcDec e
            k <- k + 1
        n0 + n1

let mutable bufCapSwept = 0
let bufCapSweep (ser: int) =
    if bufTable <> 0 && ser > 0 then
        spinLock bufLock
        let mutable i = 1
        while i < bufNextIdx do
            let e = bufE i
            if ptrRead32 (e + 12) > 0 then
                bufCapSwept <- bufCapSwept + bufCapSweepOne e ser
            i <- i + 1
        spinUnlock bufLock

// Spawn adoption: a copied BufRef in the child (serial ser) owns its own
// reference, created from the spawner's.
let bufAdoptFor (h: int) (ser: int) =
    spinLock bufLock
    let e = bufCheck h
    if e <> 0 then
        let a = bufHFind e (bufMe ())
        let mine = if a <> 0 && (bufHeld a > 0 || bufPend a > 0) then 1 else 0
        if mine = 1 || bufCapViolation 5 h e = 1 then
            let g = bufHGet e ser
            if g <> 0 then bufHSetHeld g (bufHeld g + 1)
            bufRcAdd e 1
    spinUnlock bufLock


// Base address of a contiguous buf (DMA, trusted native code). A scatter
// buf has none: 0 (counted) -- use bufChunk* / bufPageAddr.
let bufAddr (h: int) =
    let e = bufCheck h
    if e = 0 then 0
    elif bufCanUse e h = 0 then 0
    elif bufIsSg e = 1 then
        bufSgAddrDenied <- bufSgAddrDenied + 1
        0
    else ptrRead64 e
let bufCap (h: int) =
    let e = bufCheck h
    if e = 0 then 0 else bufCapPagesE e * 4096
let bufLen (h: int) =
    let e = bufCheck h
    if e = 0 then 0 else ptrRead32 (e + 16)
let bufRefs (h: int) =
    let e = bufCheck h
    if e = 0 then 0 else ptrRead32 (e + 12)
let bufSetLen (h: int) (n: int) =
    let e = bufCheck h
    if e <> 0 && bufCanUse e h = 1 then
        let cap = bufCapPagesE e * 4096
        ptrWrite32 (e + 16) (if n < 0 then 0 elif n > cap then cap else n)

// Address of [off, off+n) in a scatter buf: 0 if it crosses a chunk end
// (counted as oob; bulk ops go through bufSpan pieces instead).
let mutable bufSgCross = 0
let bufSgAt (e: int) (off: int) (n: int) : int =
    let cs = 4096 <<< bufSgOrder
    let ci = off / cs
    let v = if ci < ptrRead32 (e + 56) then ptrRead64 (ptrRead64 e + ci * 8) else 0
    let within = off - ci * cs
    if v = 0 then 0
    elif within + n > (4096 <<< (v &&& 0xFFF)) then
        bufSgCross <- bufSgCross + 1
        0
    else (v &&& ~~~0xFFF) + within

// Address of [off, off+n) inside the buf, 0 when out of bounds.
let bufAt (h: int) (off: int) (n: int) : int =
    let e = bufCheck h
    if e = 0 then
        bufBadHandle <- bufBadHandle + 1
        0
    elif off < 0 || n < 0 || off + n > bufCapPagesE e * 4096 then
        bufOob <- bufOob + 1
        0
    elif bufCanUse e h = 0 then 0
    elif bufIsSg e = 0 then ptrRead64 e + off
    else bufSgAt e off n

// Contiguous bytes available at off (to the end of its chunk / the buf).
let bufSpan (h: int) (off: int) : int =
    let e = bufCheck h
    if e = 0 || off < 0 then 0
    else
        let cap = bufCapPagesE e * 4096
        if off >= cap then 0
        elif bufIsSg e = 0 then cap - off
        else
            let cs = 4096 <<< bufSgOrder
            let ci = off / cs
            let v = ptrRead64 (ptrRead64 e + ci * 8)
            let clen = 4096 <<< (v &&& 0xFFF)
            clen - (off - ci * cs)

// Chunks of a buf (1 for a contiguous buf), their addresses and sizes, and
// the physical page holding byte off (GPU / IOMMU mapping, ring-3 maps).
let bufChunks (h: int) : int =
    let e = bufCheck h
    if e = 0 then 0
    elif bufIsSg e = 1 then ptrRead32 (e + 56)
    else 1
let bufChunkAddr (h: int) (i: int) : int =
    let e = bufCheck h
    if e = 0 || bufCanUse e h = 0 then 0
    elif bufIsSg e = 0 then (if i = 0 then ptrRead64 e else 0)
    elif i < 0 || i >= ptrRead32 (e + 56) then 0
    else ptrRead64 (ptrRead64 e + i * 8) &&& ~~~0xFFF
let bufChunkBytes (h: int) (i: int) : int =
    let e = bufCheck h
    if e = 0 then 0
    elif bufIsSg e = 0 then (if i = 0 then bufCapPagesE e * 4096 else 0)
    elif i < 0 || i >= ptrRead32 (e + 56) then 0
    else 4096 <<< (ptrRead64 (ptrRead64 e + i * 8) &&& 0xFFF)
let bufIsContig (h: int) : int =
    let e = bufCheck h
    if e = 0 then 0 else 1 - bufIsSg e
let bufPageAddr (h: int) (off: int) : int =
    let a = bufAt h ((off / 4096) * 4096) 4096
    a

let bufRd8 (h: int) (off: int) =
    let a = bufAt h off 1
    if a = 0 then 0 else ptrRead8 a
let bufRd32 (h: int) (off: int) =
    let a = bufAt h off 4
    if a = 0 then 0 else ptrRead32 a
let bufRd64 (h: int) (off: int) =
    let a = bufAt h off 8
    if a = 0 then 0 else ptrRead64 a
let bufWr8 (h: int) (off: int) (v: int) =
    let a = bufAt h off 1
    if a <> 0 then ptrWrite8 a v
let bufWr32 (h: int) (off: int) (v: int) =
    let a = bufAt h off 4
    if a <> 0 then ptrWrite32 a v
let bufWr64 (h: int) (off: int) (v: int) =
    let a = bufAt h off 8
    if a <> 0 then ptrWrite64 a v

// Raw copy (8 bytes at a time, byte tail). Counted: zero-copy paths prove
// themselves by leaving bufCopiedBytes alone.
let memCopy (dst: int) (src: int) (n: int) =
    let n8 = n &&& ~~~7
    let mutable i = 0
    while i < n8 do
        ptrWrite64 (dst + i) (ptrRead64 (src + i))
        i <- i + 8
    while i < n do
        ptrWrite8 (dst + i) (ptrRead8 (src + i))
        i <- i + 1

// Copy n bytes buf -> buf, piece by piece across chunk ends. Returns n,
// or 0 (nothing copied) when either range is out of bounds / not allowed.
let bufCopy (dst: int) (doff: int) (src: int) (soff: int) (n: int) : int =
    let d0 = bufAt dst doff 0
    let s0 = bufAt src soff 0
    if n <= 0 || d0 = 0 || s0 = 0 || doff + n > bufCap dst || soff + n > bufCap src then 0
    else
        let mutable done_ = 0
        while done_ < n do
            let ds = bufSpan dst (doff + done_)
            let ss = bufSpan src (soff + done_)
            let k0 = if ds < ss then ds else ss
            let k = if k0 < n - done_ then k0 else n - done_
            memCopy (bufAt dst (doff + done_) k) (bufAt src (soff + done_) k) k
            done_ <- done_ + k
        bufCopiedBytes <- bufCopiedBytes + n
        bufCopies <- bufCopies + 1
        n

let bufFillRaw (a: int) (n: int) (byteVal: int) =
    if a <> 0 then
        let b = byteVal &&& 0xFF
        let w2 = b ||| (b <<< 8)
        let w4 = w2 ||| (w2 <<< 16)
        let w = w4 ||| (w4 <<< 32)
        let n8 = n &&& ~~~7
        let mutable i = 0
        while i < n8 do
            ptrWrite64 (a + i) w
            i <- i + 8
        while i < n do
            ptrWrite8 (a + i) b
            i <- i + 1

let bufFill (h: int) (off: int) (n: int) (byteVal: int) =
    if n > 0 && off >= 0 && off + n <= bufCap h && bufAt h off 0 <> 0 then
        let mutable done_ = 0
        while done_ < n do
            let sp = bufSpan h (off + done_)
            let k = if sp < n - done_ then sp else n - done_
            bufFillRaw (bufAt h (off + done_) k) k byteVal
            done_ <- done_ + k

// --- GC'd owners -------------------------------------------------------------
// A BufRef is a tiny heap object owning one reference. Its cleaner callback
// is a raw 32-byte cell outside every heap, shaped like a closure:
// [0][stub][next][handle]. The stub is raw code (the collector calls it from
// inside the allocation slow path, where F# must not run): it only links the
// cell onto the proc's pending-release list (ctx+bufPendOff). F# drains the
// list at safe points (bufDrainReleases: sync, yield, exit), releasing the
// handles. Registering allocates nothing on the GC heap, so it can be done
// for a child's heap at spawn time too.

[<NoEquality; NoComparison>]
type BufRef = { BufH: int }

[<Literal>]
let bufPendOff = 2384        // ctx+2048+336: pending-release list head
let mutable bufCellCode = 0  // stub address
let mutable bufCellFree = 0
let mutable bufCellsLive = 0
let mutable bufRefTypeId = -1
let mutable bufDrained = 0

// stub: mov rax,[r14+bufPendOff]; mov [rdi+16],rax; mov [r14+bufPendOff],rdi;
//       xor eax,eax; ret
// The one BufRef construction site. The compiler can give the same record
// type different type ids at different construction sites (seen: 1402 in
// bufHold vs 1404 in bufCellInit), and gcCopyOne recognises BufRefs by type
// id to adopt them into a spawned child: with a mismatch no child ever took
// its own reference, and the buf died with the parent's BufRef.
let bufRefMake (h: int) : BufRef = { BufH = h }
let mutable bufRefTypeIdFixups = 0

let bufCellInit () =
    spinLock ipcInitLock
    if bufCellCode = 0 then
        let pg = pageAlloc ()
        if pg <> 0 then
            let code = [| 0x49; 0x8B; 0x86; 0x50; 0x09; 0x00; 0x00;
                          0x48; 0x89; 0x47; 0x10;
                          0x49; 0x89; 0xBE; 0x50; 0x09; 0x00; 0x00;
                          0x31; 0xC0; 0xC3 |]
            let mutable i = 0
            while i < Array.length code do
                ptrWrite8 (pg + i) code.[i]
                i <- i + 1
            let r = bufRefMake 0
            bufRefTypeId <- ptrRead16 (objAddr r + 5)
            bufCellCode <- pg
    spinUnlock ipcInitLock

// Release every handle whose BufRef died (or whose proc is exiting).
let bufDrainReleases () =
    let ctx = ctxSelfAddr ()
    let mutable c = ptrRead64 (ctx + bufPendOff)
    ptrWrite64 (ctx + bufPendOff) 0
    while c <> 0 do
        let nx = ptrRead64 (c + 16)
        bufRelease (ptrRead64 (c + 24))
        spinLock bufLock
        ptrWrite64 c bufCellFree
        bufCellFree <- c
        bufCellsLive <- bufCellsLive - 1
        spinUnlock bufLock
        bufDrained <- bufDrained + 1
        c <- nx

let bufCellGet (h: int) : int =
    spinLock bufLock
    if bufCellFree = 0 then
        let pg = pageAlloc ()
        if pg <> 0 then
            let mutable i = 0
            while i < 4096 do
                ptrWrite64 (pg + i) bufCellFree
                bufCellFree <- pg + i
                i <- i + 32
    let c = bufCellFree
    if c <> 0 then
        bufCellFree <- ptrRead64 c
        ptrWrite64 c 0
        ptrWrite64 (c + 8) bufCellCode
        ptrWrite64 (c + 16) 0
        ptrWrite64 (c + 24) h
        bufCellsLive <- bufCellsLive + 1
    spinUnlock bufLock
    c

// Append (obj, cell) to the cleaner table of the proc whose ctx is `ctx`.
let bufCleanerAdd (ctx: int) (obj: int) (h: int) : int =
    let tb = ptrRead64 (ctx + ctxCleanerTableBase)
    let n = ptrRead64 (ctx + ctxCleanerTableCount)
    if tb = 0 || n >= ptrRead64 (ctx + ctxCleanerTableCap) || bufCellCode = 0 then 0
    else
        let c = bufCellGet h
        if c = 0 then 0
        else
            ptrWrite64 (tb + n * 16) obj
            ptrWrite64 (tb + n * 16 + 8) c
            ptrWrite64 (ctx + ctxCleanerTableCount) (n + 1)
            1

let mutable bufHoldFails = 0

// Take ownership of one reference of h. If the proc's cleaner table is full
// the reference cannot be tracked: count it (bufHoldFails) so leaks show.
let bufHold (h: int) : BufRef =
    if bufCellCode = 0 then bufCellInit ()
    let r = bufRefMake h
    // belt and braces: adopt this site's type id if it differs (counted)
    let tid = ptrRead16 (objAddr r + 5)
    if tid <> bufRefTypeId then
        bufRefTypeIdFixups <- bufRefTypeIdFixups + 1
        bufRefTypeId <- tid
    let ctx = ctxSelfAddr ()
    if bufCleanerAdd ctx (objAddr r) h = 0 then
        bufHoldFails <- bufHoldFails + 1
    else
        // GC pressure from cleaner-tracked buf bytes (ctx+2048+480 = gstBufPress)
        ptrWrite64 (ctx + 2528) (ptrRead64 (ctx + 2528) + bufCap h)
    r

let bufOwn (bytes: int) : BufRef =
    let h = bufAlloc bytes
    bufHold h

// Return every pooled run to the page allocator (leak checks, low memory).
let bufPoolDrain () =
    spinLock bufLock
    let mutable o = 0
    while o < bufOrders do
        let mutable head = ptrRead64 (bufPool + o * 8)
        while head <> 0 do
            let nx = ptrRead64 head
            let mutable i = 0
            while i < (1 <<< o) do
                pageFree (head + i * 4096)
                i <- i + 1
            head <- nx
        ptrWrite64 (bufPool + o * 8) 0
        ptrWrite64 (bufPool + 128 + o * 8) 0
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
    putd bufCellsLive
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

let bufPtEnsure (entryAddr: int) : int =
    let e = ptrRead64 entryAddr
    if e &&& 1 = 1 then ((e &&& ((1 <<< 52) - 1)) >>> 12) <<< 12
    else
        let p = pageAllocContiguous 1
        if p <> 0 then
            memzero p 4096
            ptrWrite64 entryAddr (p ||| 7)
        p

let bufPteAddr (pml4: int) (va: int) : int =
    let pdpt = bufPtEnsure (pml4 + ((va >>> 39) &&& 0x1FF) * 8)
    if pdpt = 0 then 0
    else
        let pd = bufPtEnsure (pdpt + ((va >>> 30) &&& 0x1FF) * 8)
        if pd = 0 then 0
        else
            let pt = bufPtEnsure (pd + ((va >>> 21) &&& 0x1FF) * 8)
            if pt = 0 then 0 else pt + ((va >>> 12) &&& 0x1FF) * 8

let bufMapUser (pml4: int) (h: int) (va: int) (writable: int) : int =
    let a = bufPageAddr h 0
    if a = 0 || pml4 = 0 then 0
    else
        let pages = bufCap h / 4096
        let flags = if writable = 1 then 7 else 5
        let mutable i = 0
        while i < pages do
            let pte = bufPteAddr pml4 (va + i * 4096)
            if pte <> 0 then ptrWrite64 pte (bufPageAddr h (i * 4096) ||| flags)
            i <- i + 1
        pages

let bufUnmapUser (pml4: int) (va: int) (pages: int) =
    let mutable i = 0
    while i < pages do
        let pte = bufPteAddr pml4 (va + i * 4096)
        if pte <> 0 then ptrWrite64 pte 0
        i <- i + 1
    cpuWriteCr3 (cpuReadCr3 ())


// ============================================================================
// Per-process GC heaps: sizing, growth, pause stats (track M)
// ============================================================================
// A spawned proc's ctx page (4 KiB) only uses its first 224 bytes for the
// compiler's runtime context; bytes 2048.. hold this section's per-process
// state and 3072..4095 a ring of the last 128 collections.
//
// The proc's GC trampoline (ctx+72) is gcShimCode (raw x86, no F#, no heap):
// it times the real collector with RDTSC and records each collection as one
// 64-bit sample  idle<<63 | live<<32 | ticks  in the ring. Everything else
// (stats, budgets, growth decisions, freeing retired semispaces) runs in F#
// at safe points: when the proc blocks (sync) or yields (gcSafePoint).
//
// Growth: the policy keeps live <= 1/2 of a semispace by preparing a bigger
// pair (gcGrowPrep: the next collection copies into a 2x to-space, the shim
// then swaps in a matching 2x to-space). For bursts between safe points it
// also keeps a reserve pair (2x): if an allocation still does not fit right
// after a collection (no progress), the shim switches to the reserve on its
// own and collects again. No reserve (cap reached / no memory) = trap with
// ctx GC-active set: the panic screen says "GC heap exhausted".
//
// The collector traps when *everything* in from-space survives (it cannot
// tell a full to-space from a grown one), so the shim first bumps the alloc
// pointer over a 16-byte dead gap (allocEnd is kept 16 bytes short).
//
// Rule: GC heaps hold structure (records, DUs, lists, closures, small
// strings). Bulk data lives in bufs (below). gcBigLimit flags violations:
// survivors larger than the limit are counted per proc (gstBigCount/Max).

[<Literal>]
let gstBase = 2048
[<Literal>]
let gstCount = 0
[<Literal>]
let gstTotal = 8
[<Literal>]
let gstMax = 16
[<Literal>]
let gstLastLive = 24
[<Literal>]
let gstMaxLive = 32
[<Literal>]
let gstGrows = 40
[<Literal>]
let gstSmId = 48
[<Literal>]
let gstRbp = 56
[<Literal>]
let gstPostAp = 64
[<Literal>]
let gstLastPause = 72
[<Literal>]
let gstMaxSize = 80
[<Literal>]
let gstAllocTotal = 88
[<Literal>]
let gstIdle = 96
[<Literal>]
let gstPid = 104
[<Literal>]
let gstShrinks = 112
[<Literal>]
let gstHookOn = 120
[<Literal>]
let gstPendA = 128
[<Literal>]
let gstPendB = 136
[<Literal>]
let gstOldSize = 144
[<Literal>]
let gstHotCount = 152
[<Literal>]
let gstHotMax = 160
[<Literal>]
let gstBigCount = 168
[<Literal>]
let gstBigMax = 176
[<Literal>]
let gstBigKind = 184
[<Literal>]
let gstStartSize = 192
[<Literal>]
let gstHotTotal = 200
[<Literal>]
let gstBudget = 208      // pause budget in TSC ticks (0 = none)
[<Literal>]
let gstOver = 216        // collections that exceeded the budget
[<Literal>]
let gstLiveSum = 224     // sum of live bytes over all collections
[<Literal>]
let gstLiveWarn = 232    // live set exceeded what the budget allows (count)
[<Literal>]
let gstIdleDiv = 240     // idle-collect threshold: heap occupancy in percent (name kept)
[<Literal>]
let gstStackPages = 248  // (proc.fs)
[<Literal>]
let gstAcct = 256        // samples accounted so far
[<Literal>]
let gstIdleF = 264       // shim: 1 = idle entry
[<Literal>]
let gstRaw = 272         // shim: collections recorded
[<Literal>]
let gstRet1 = 280        // shim: retired from-space (gstOldSize bytes)
[<Literal>]
let gstRet2 = 288        // shim: retired to-space (gstOldSize bytes)
[<Literal>]
let gstResA = 296        // reserve pair for no-progress growth
[<Literal>]
let gstResB = 304
[<Literal>]
let gstResSize = 312
[<Literal>]
let gstNoProg = 320      // shim: reserve used (no-progress growth)
[<Literal>]
let gstPauseTotalAll = 328
[<Literal>]
let gstRetN = 392        // shim: retired regions queued (addr, bytes) x 4 at gstRetQ
[<Literal>]
let gstRetQ = 400
[<Literal>]
let gstIdleFreed = 464   // bytes freed by idle collections (sum)
[<Literal>]
let gstIdleSkip = 472    // safe points that did not collect (below threshold)
[<Literal>]
let gstBufPress = 480    // cleaner-tracked buf bytes since the last collection
[<Literal>]
let gstGcEpoch = 488     // bufGcEpoch seen at the last collection
[<Literal>]
let gstPressGcs = 496    // collections forced by buf pressure
[<Literal>]
let gstBoundGcs = 504    // collections at gcBoundary hints
[<Literal>]
let gstBoundLive = 512   // sum of live bytes found at boundary collections
[<Literal>]
let gstBoundSkip = 520   // boundary hints that did not collect
[<Literal>]
let gstBoundPct = 528    // boundary threshold: heap occupancy in percent
[<Literal>]
let gstSerial = 544      // spawn serial of this proc (0 = kernel); ringCreate reads ctx+2592
// buf capabilities (literal offsets in the buf code, which precedes these)
[<Literal>]
let gstCapStrict = 584   // 1 = this proc follows the capability rules (bufCapStrict)
[<Literal>]
let gstCapImplicit = 592 // capability violations carried out implicitly (audit)
[<Literal>]
let gstCapDenied = 600   // capability violations denied
[<Literal>]
let gstSamples = 1024    // 128 x 8 bytes
[<Literal>]
let gcGap = 16
[<Literal>]
let gcShimEntryB = 16

// Default semispace for spawn (0 = this). 256 KiB until the compiler stops
// scanning stale caller-frame slots (K); then 16 KiB (small heaps grow on
// demand: see gcPolicy). spawnWith takes an explicit size.
let mutable gcMinHeapBytes = 16384          // default semispace for spawn (grows on demand)
let mutable gcMaxHeapBytes = 16 * 1048576   // growth cap per semispace
let mutable gcReserveMax = 1048576          // keep a reserve pair up to this semispace size
let mutable gcBigLimit = 4096               // "bulk data in a GC heap" detector (0 = off)
let mutable gcShimPage = 0
let mutable gcCheneyAddr = 0
// Track M demo/benchmark entry hook (the kernel calls it once after spawning
// the drivers; no-op unless something sets it).
let mutable mprocHook : unit -> unit = fun () -> ()
// Track M demo/benchmark entry (os/mbench.fs sets it when linked; the kernel
// calls it once after spawning the drivers).

let gcShimCode = [| 0x49; 0xC7; 0x86; 0x08; 0x09; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0xE9; 0x1E; 0x00; 0x00; 0x00; 0x49; 0xC7; 0x86; 0x08; 0x09; 0x00; 0x00; 0x01; 0x00; 0x00; 0x00; 0x48; 0xC7; 0xC7; 0xFF; 0xFF; 0xFF; 0xFF; 0x49; 0x8B; 0xB6; 0x38; 0x08; 0x00; 0x00; 0xE9; 0x00; 0x00; 0x00; 0x00; 0x53; 0x41; 0x55; 0x41; 0x57; 0x48; 0x89; 0xFB; 0x49; 0x89; 0xF5; 0x49; 0x83; 0xBE; 0x08; 0x09; 0x00; 0x00; 0x00; 0x0F; 0x85; 0xD1; 0x00; 0x00; 0x00; 0x49; 0x83; 0xBE; 0x10; 0x09; 0x00; 0x00; 0x00; 0x0F; 0x84; 0xC3; 0x00; 0x00; 0x00; 0x49; 0x8B; 0x86; 0x00; 0x00; 0x00; 0x00; 0x49; 0x3B; 0x86; 0x40; 0x08; 0x00; 0x00; 0x0F; 0x85; 0xAF; 0x00; 0x00; 0x00; 0x49; 0x83; 0xBE; 0x80; 0x08; 0x00; 0x00; 0x00; 0x0F; 0x85; 0xA1; 0x00; 0x00; 0x00; 0x49; 0x83; 0xBE; 0x28; 0x09; 0x00; 0x00; 0x00; 0x0F; 0x84; 0x9C; 0x01; 0x00; 0x00; 0x49; 0x83; 0xBE; 0x88; 0x09; 0x00; 0x00; 0x02; 0x0F; 0x8F; 0x8E; 0x01; 0x00; 0x00; 0x49; 0x8B; 0x8E; 0x18; 0x00; 0x00; 0x00; 0x49; 0x8B; 0x86; 0x20; 0x00; 0x00; 0x00; 0x49; 0x89; 0x86; 0x90; 0x08; 0x00; 0x00; 0x49; 0x8B; 0x96; 0x88; 0x09; 0x00; 0x00; 0x48; 0xC1; 0xE2; 0x04; 0x49; 0x89; 0x8C; 0x16; 0x90; 0x09; 0x00; 0x00; 0x49; 0x89; 0x84; 0x16; 0x98; 0x09; 0x00; 0x00; 0x49; 0xFF; 0x86; 0x88; 0x09; 0x00; 0x00; 0x49; 0x8B; 0x86; 0x28; 0x09; 0x00; 0x00; 0x49; 0x89; 0x86; 0x18; 0x00; 0x00; 0x00; 0x49; 0x89; 0x86; 0x80; 0x08; 0x00; 0x00; 0x49; 0x8B; 0x8E; 0x30; 0x09; 0x00; 0x00; 0x49; 0x89; 0x8E; 0x88; 0x08; 0x00; 0x00; 0x49; 0x8B; 0x8E; 0x38; 0x09; 0x00; 0x00; 0x49; 0x89; 0x8E; 0x20; 0x00; 0x00; 0x00; 0x49; 0xC7; 0x86; 0x28; 0x09; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x49; 0xC7; 0x86; 0x30; 0x09; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x49; 0xFF; 0x86; 0x40; 0x09; 0x00; 0x00; 0x49; 0x83; 0x06; 0x10; 0x0F; 0x31; 0x48; 0xC1; 0xE2; 0x20; 0x48; 0x09; 0xD0; 0x49; 0x89; 0xC7; 0x48; 0x89; 0xDF; 0x4C; 0x89; 0xEE; 0x48; 0xB8; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0xFF; 0xD0; 0x48; 0x89; 0xC3; 0x0F; 0x31; 0x48; 0xC1; 0xE2; 0x20; 0x48; 0x09; 0xD0; 0x4C; 0x29; 0xF8; 0x49; 0x89; 0xC7; 0x49; 0x8B; 0x86; 0x80; 0x08; 0x00; 0x00; 0x48; 0x85; 0xC0; 0x0F; 0x84; 0x5E; 0x00; 0x00; 0x00; 0x49; 0x3B; 0x46; 0x10; 0x0F; 0x85; 0x54; 0x00; 0x00; 0x00; 0x49; 0x8B; 0x8E; 0x18; 0x00; 0x00; 0x00; 0x49; 0x8B; 0x86; 0x90; 0x08; 0x00; 0x00; 0x49; 0x8B; 0x96; 0x88; 0x09; 0x00; 0x00; 0x48; 0xC1; 0xE2; 0x04; 0x49; 0x89; 0x8C; 0x16; 0x90; 0x09; 0x00; 0x00; 0x49; 0x89; 0x84; 0x16; 0x98; 0x09; 0x00; 0x00; 0x49; 0xFF; 0x86; 0x88; 0x09; 0x00; 0x00; 0x49; 0x8B; 0x8E; 0x88; 0x08; 0x00; 0x00; 0x49; 0x89; 0x8E; 0x18; 0x00; 0x00; 0x00; 0x49; 0xC7; 0x86; 0x80; 0x08; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x49; 0xC7; 0x86; 0x88; 0x08; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x49; 0x8B; 0x86; 0x10; 0x00; 0x00; 0x00; 0x49; 0x03; 0x46; 0x20; 0x48; 0x83; 0xE8; 0x10; 0x49; 0x89; 0x86; 0x08; 0x00; 0x00; 0x00; 0x49; 0x8B; 0x86; 0x00; 0x00; 0x00; 0x00; 0x49; 0x89; 0x86; 0x40; 0x08; 0x00; 0x00; 0x44; 0x89; 0xF8; 0x48; 0x89; 0xD9; 0x48; 0xC1; 0xE1; 0x20; 0x48; 0x09; 0xC8; 0x49; 0x8B; 0x8E; 0x08; 0x09; 0x00; 0x00; 0x48; 0xC1; 0xE1; 0x3F; 0x48; 0x09; 0xC8; 0x49; 0x8B; 0x96; 0x10; 0x09; 0x00; 0x00; 0x48; 0x89; 0xD1; 0x81; 0xE1; 0x7F; 0x00; 0x00; 0x00; 0x49; 0x89; 0x84; 0xCE; 0x00; 0x0C; 0x00; 0x00; 0x48; 0xFF; 0xC2; 0x49; 0x89; 0x96; 0x10; 0x09; 0x00; 0x00; 0x41; 0x5F; 0x41; 0x5D; 0x5B; 0xC3; 0x49; 0xC7; 0x86; 0xA0; 0x00; 0x00; 0x00; 0x01; 0x00; 0x00; 0x00; 0x0F; 0x0B |]

let gcStatAt (ctx: int) (off: int) = ptrRead64 (ctx + gstBase + off)
let gcStatSetAt (ctx: int) (off: int) (v: int) = ptrWrite64 (ctx + gstBase + off) v
let gcStatAddAt (ctx: int) (off: int) (v: int) = gcStatSetAt ctx off (gcStatAt ctx off + v)

let gcFreeRegion (addr: int) (bytes: int) =
    if addr <> 0 then
        let mutable i = 0
        while i < bytes do
            pageFree (addr + i)
            i <- i + 4096

// The real collector: gcRealCollector (base.fs; set by panicInit before the
// kernel's own ctx+72 becomes a UD2 stub: PID 0 never collects). Falls back
// to ctx+72 for images that still have the collector there.
// Shim page: +0 code (entry A = slow path, +16 entry B = idle), +1024 fake
// closure [0][entry B] for callRaw0, +1056 fake closure [0][rbp stub],
// +1088 rbp stub (mov rax, rbp; ret).
let gcHeapInit () =
    spinLock ipcInitLock
    gcCheneyAddr <- if gcRealCollector <> 0 then gcRealCollector else ctxRead64 ctxGcTrampoline
    if gcCheneyAddr <> 0 && gcShimPage = 0 then
        let pg = pageAllocContiguous 1
        if pg <> 0 then
            memzero pg 4096
            let code = gcShimCode
            let mutable i = 0
            while i < Array.length code do
                ptrWrite8 (pg + i) code.[i]
                i <- i + 1
            ptrWrite64 (pg + 304) gcCheneyAddr      // movabs rax, collector
            ptrWrite64 (pg + 1032) (pg + gcShimEntryB)
            ptrWrite64 (pg + 1064) (pg + 1088)
            ptrWrite8 (pg + 1088) 0x48
            ptrWrite8 (pg + 1089) 0x89
            ptrWrite8 (pg + 1090) 0xE8
            ptrWrite8 (pg + 1091) 0xC3
            gcShimPage <- pg
    spinUnlock ipcInitLock

// --- accounting (F#, at safe points) ----------------------------------------

// Cost model for pause budgets: collection cycles per live byte, x256,
// measured from every collection with a non-trivial live set.
let mutable gcCostTsc = 0
let mutable gcCostLive = 0
let gcCyclesPerLiveByteX256 () =
    if gcCostLive > 0 then (gcCostTsc * 256) / gcCostLive else 0
// Largest live set (bytes) whose collection fits `budget` TSC ticks.
let gcMaxLiveFor (budget: int) =
    let c = gcCyclesPerLiveByteX256 ()
    if c > 0 then (budget * 256) / c else 0

let gcAccountOne (ctx: int) (smp: int) =
    let dt = smp &&& ((1 <<< 32) - 1)
    let live = (smp >>> 32) &&& 0x7FFFFFFF
    let idle = (smp >>> 63) &&& 1
    gcStatAddAt ctx gstCount 1
    gcStatAddAt ctx gstTotal dt
    gcStatSetAt ctx gstLastPause dt
    gcStatSetAt ctx gstLastLive live
    gcStatAddAt ctx gstLiveSum live
    if dt > gcStatAt ctx gstMax then gcStatSetAt ctx gstMax dt
    if live > gcStatAt ctx gstMaxLive then gcStatSetAt ctx gstMaxLive live
    if idle = 1 then gcStatAddAt ctx gstIdle 1
    else
        gcStatAddAt ctx gstHotCount 1
        gcStatAddAt ctx gstHotTotal dt
        if dt > gcStatAt ctx gstHotMax then gcStatSetAt ctx gstHotMax dt
    if live >= 1024 then
        gcCostTsc <- gcCostTsc + dt
        gcCostLive <- gcCostLive + live
    let b = gcStatAt ctx gstBudget
    if b > 0 then
        if dt > b then gcStatAddAt ctx gstOver 1
        let m = gcMaxLiveFor b
        if m > 0 && live > m then gcStatAddAt ctx gstLiveWarn 1

let gcAccount (ctx: int) =
    let raw = gcStatAt ctx gstRaw
    let mutable a = gcStatAt ctx gstAcct
    if raw - a > 128 then a <- raw - 128
    while a < raw do
        gcAccountOne ctx (ptrRead64 (ctx + gstBase + gstSamples + (a &&& 127) * 8))
        a <- a + 1
    gcStatSetAt ctx gstAcct raw

// --- bulk-data detector: walk survivors [from, allocPtr) ---------------------

// Same rules as the runtime's objectSizeAt (slot count 0xFFFF = big
// array/string: the real count is in slot 0).
let gcObjSize (a: int) =
    let kind = ptrRead8 a
    let slots0 = ptrRead16 (a + 2)
    let slots =
        if slots0 <> 0xFFFF then slots0
        elif kind = 3 then 1 + ptrRead64 (a + 8)
        elif kind = 4 then ptrRead64 (a + 8)
        else slots0
    if kind = 4 then 16 + ((slots + 8) &&& ~~~7)
    else
        let raw = 8 + slots * 8
        if raw < 16 then 16 else raw

let gcBigScan (ctx: int) =
    let lim = gcBigLimit
    if lim > 0 then
        let mutable p = ptrRead64 (ctx + ctxYoungFromBase)
        let e = gcStatAt ctx gstPostAp
        while p < e do
            let sz = gcObjSize p
            if sz > lim then
                gcStatAddAt ctx gstBigCount 1
                if sz > gcStatAt ctx gstBigMax then
                    gcStatSetAt ctx gstBigMax sz
                    gcStatSetAt ctx gstBigKind (ptrRead8 p)
            p <- p + sz

// --- growth policy (F#, between collections) ------------------------------------

let gcFreeRetired (ctx: int) =
    let n = gcStatAt ctx gstRetN
    let mutable i = 0
    while i < n do
        gcFreeRegion (gcStatAt ctx (gstRetQ + i * 16)) (gcStatAt ctx (gstRetQ + i * 16 + 8))
        i <- i + 1
    gcStatSetAt ctx gstRetN 0

let gcAllocPair (ctx: int) (size: int) : int =
    let a = pageAllocContiguous (size / 4096)
    if a = 0 then 0
    else
        let b = pageAllocContiguous (size / 4096)
        if b = 0 then
            gcFreeRegion a size
            0
        else
            gcStatSetAt ctx gstResA a
            gcStatSetAt ctx gstResB b
            gcStatSetAt ctx gstResSize size
            1

let gcDropReserve (ctx: int) =
    let sz = gcStatAt ctx gstResSize
    gcFreeRegion (gcStatAt ctx gstResA) sz
    gcFreeRegion (gcStatAt ctx gstResB) sz
    gcStatSetAt ctx gstResA 0
    gcStatSetAt ctx gstResB 0
    gcStatSetAt ctx gstResSize 0

// Keep a reserve pair of twice the current semispace (small heaps only).
let gcEnsureReserve (ctx: int) =
    let size = ptrRead64 (ctx + ctxYoungSize)
    let want = size * 2
    if gcStatAt ctx gstResA <> 0 && gcStatAt ctx gstResSize <> want then gcDropReserve ctx
    if gcStatAt ctx gstResA = 0 && want <= gcMaxHeapBytes && size <= gcReserveMax then
        let _ = gcAllocPair ctx want
        ()

// Make the next collection copy into a fresh semispace of newSize (grow or
// shrink): pair A/B allocated, current to-space freed (unused between
// collections), to-space := A. The shim swaps in B after that collection.
let gcResizePrep (ctx: int) (newSize: int) : int =
    if gcStatAt ctx gstPendA <> 0 then 0
    else
        let a = pageAllocContiguous (newSize / 4096)
        if a = 0 then 0
        else
            let b = pageAllocContiguous (newSize / 4096)
            if b = 0 then
                gcFreeRegion a newSize
                0
            else
                let oldSize = ptrRead64 (ctx + ctxYoungSize)
                gcFreeRegion (ptrRead64 (ctx + ctxYoungToBase)) oldSize
                gcStatSetAt ctx gstOldSize oldSize
                ptrWrite64 (ctx + ctxYoungToBase) a
                ptrWrite64 (ctx + ctxYoungSize) newSize
                gcStatSetAt ctx gstPendB b
                gcStatSetAt ctx gstPendA a
                1

// Size of the current from-space. While a resize is pending (gstPendA set)
// ctxYoungSize already holds the NEW size (to-space), but from-space is still
// the old one (gstOldSize): ranges over from-space must use this.
let gcFromSize (ctx: int) : int =
    if gcStatAt ctx gstPendA <> 0 then gcStatAt ctx gstOldSize else ptrRead64 (ctx + ctxYoungSize)

let gcPolicy (ctx: int) =
    gcAccount ctx
    gcFreeRetired ctx
    let size = ptrRead64 (ctx + ctxYoungSize)
    if size > gcStatAt ctx gstMaxSize then gcStatSetAt ctx gstMaxSize size
    if gcStatAt ctx gstPendA = 0 && gcStatAt ctx gstLastLive * 2 > size && size * 2 <= gcMaxHeapBytes then
        if gcResizePrep ctx (size * 2) = 1 then gcStatAddAt ctx gstGrows 1
    gcEnsureReserve ctx

// --- idle collection -------------------------------------------------------------
// Called by a proc about to block (sync): collects through the shim's idle
// entry. The collector scans the callers' frames (rbp of this frame, no
// stack map of its own: this frame holds no heap references). Shrinks a
// heap whose live set has fallen below 1/8 (only when what is allocated
// now surely fits the smaller to-space).

let gcIdleShrink (ctx: int) =
    let size = ptrRead64 (ctx + ctxYoungSize)
    let half = size / 2
    let used = ptrRead64 (ctx + ctxAllocPtr) - ptrRead64 (ctx + ctxYoungFromBase)
    if half >= gcStatAt ctx gstStartSize && gcStatAt ctx gstLastLive * 8 < size && used + 2 * gcGap < half then
        if gcResizePrep ctx half = 1 then gcStatAddAt ctx gstShrinks 1

let mutable gcDebugPid = -1
let gcDebugLine (ctx: int) (tag: int) =
    putc tag
    putS " from="
    putx (ptrRead64 (ctx + ctxYoungFromBase))
    putS " to="
    putx (ptrRead64 (ctx + ctxYoungToBase))
    putS " size="
    putd (ptrRead64 (ctx + ctxYoungSize))
    putS " ap="
    putx (ptrRead64 (ctx + ctxAllocPtr))
    putS " end="
    putx (ptrRead64 (ctx + ctxAllocEnd))
    putS " post="
    putx (gcStatAt ctx gstPostAp)
    putS " pend="
    putx (gcStatAt ctx gstPendA)
    putS " raw="
    putd (gcStatAt ctx gstRaw)
    nl ()

let gcIdleCollect () =
    let ctx = ctxSelfAddr ()
    let rbp = callRaw0 (gcShimPage + 1056)
    gcStatSetAt ctx gstRbp rbp
    gcIdleShrink ctx
    if gcStatAt ctx gstPid = gcDebugPid then gcDebugLine ctx 71
    let before = ptrRead64 (ctx + ctxAllocPtr) - ptrRead64 (ctx + ctxYoungFromBase)
    let _ = callRaw0 (gcShimPage + 1024)
    bufDrainReleases ()
    gcPolicy ctx
    let freed = before - gcStatAt ctx gstLastLive
    if freed > 0 then gcStatAddAt ctx gstIdleFreed freed
    gcStatSetAt ctx gstBufPress 0
    gcStatSetAt ctx gstGcEpoch bufGcEpoch
    gcBigScan ctx

// Percent of the free room left after the last collection (semispace minus
// survivors) that has been allocated since. Thresholds use this, not raw
// occupancy: with a live set above the threshold, raw occupancy would ask
// for a collection at every safe point and each would free almost nothing.
let gcAllocPct (ctx: int) : int =
    let size = gcFromSize ctx
    let ap = ptrRead64 (ctx + ctxAllocPtr)
    let from = ptrRead64 (ctx + ctxYoungFromBase)
    let post0 = gcStatAt ctx gstPostAp
    let post = if post0 >= from && post0 <= ap then post0 else from
    let room = size - (post - from)
    if room <= 0 then 100 else ((ap - post) * 100) / room

// Safe point (sync, yield): account, run the growth policy, and collect now
// only when it is worth it: at least gstIdleDiv percent of the room left
// after the last collection has been allocated since (gcAllocPct). Then the next
// burst of work starts with an empty nursery; below the threshold a block
// or wake costs no collection (a proc with a tiny live set and a little
// allocation per wake used to collect on almost every block).
let gcSafePoint (idleOk: int) =
    if gcShimPage <> 0 then
        let ctx = ctxSelfAddr ()
        if gcStatAt ctx gstHookOn = 1 then
            bufDrainReleases ()
            gcPolicy ctx
            if idleOk = 1 then
                let press = gcStatAt ctx gstBufPress
                let bufWants = if press > 0 && (press >= bufPressBytes || gcStatAt ctx gstGcEpoch <> bufGcEpoch) then 1 else 0
                if bufWants = 1 then
                    gcStatAddAt ctx gstPressGcs 1
                    bufPressGcs <- bufPressGcs + 1
                    gcIdleCollect ()
                elif gcAllocPct ctx >= gcStatAt ctx gstIdleDiv then gcIdleCollect ()
                else gcStatAddAt ctx gstIdleSkip 1

let gcIdleMaybe () = gcSafePoint 1

// bufAlloc failed: collect now if this is a GC'd proc (its dead BufRefs
// give their pages back), so bufAlloc can retry. 1 = collected.
// Boundary hint. A pipeline stage calls gcBoundary () at its natural
// quiescent point: after finishing a request/packet, before blocking for the
// next one. Its live set is smallest there (only persistent state), so a
// copying collection is nearly free and dropped BufRefs are released
// promptly. A hint, not a forced collection: it collects when >= gstBoundPct
// percent of the free room has been allocated (default 25, vs 50 at ordinary safe
// points), or when buf pressure asks for a collection. Boundaries then absorb
// most collections; allocation-triggered ones mid-request become rare.
let gcBoundaryWants (ctx: int) : int =
    let press = gcStatAt ctx gstBufPress
    let full = if gcAllocPct ctx >= gcStatAt ctx gstBoundPct then 1 else 0
    let pr = if press > 0 && (press >= bufPressBytes || gcStatAt ctx gstGcEpoch <> bufGcEpoch) then 1 else 0
    full ||| pr

let gcBoundary () =
    if gcShimPage <> 0 then
        let ctx = ctxSelfAddr ()
        if gcStatAt ctx gstHookOn = 1 then
            bufDrainReleases ()
            gcPolicy ctx
            if gcBoundaryWants ctx = 1 then
                gcIdleCollect ()
                gcStatAddAt ctx gstBoundGcs 1
                gcStatAddAt ctx gstBoundLive (gcStatAt ctx gstLastLive)
            else gcStatAddAt ctx gstBoundSkip 1

// Extra [HEAP] fields: idle-GC usefulness and boundary-vs-other live bytes.
//   idle=<n> idlefreed=<avg bytes freed per idle GC> idleskip=<safe points
//   that did not collect> press=<buf-pressure GCs> bnd=<boundary GCs>/<skips>
//   bndlive=<avg live at boundary GCs> otherlive=<avg live at other GCs>
let gcHeapLineExtra (ctx: int) =
    let idle = gcStatAt ctx gstIdle
    let bn = gcStatAt ctx gstBoundGcs
    let other = gcStatAt ctx gstCount - bn
    putS " idlefreed="
    putd (if idle > 0 then gcStatAt ctx gstIdleFreed / idle else 0)
    putS " idleskip="
    putd (gcStatAt ctx gstIdleSkip)
    putS " press="
    putd (gcStatAt ctx gstPressGcs)
    putS " bnd="
    putd bn
    putS "/"
    putd (gcStatAt ctx gstBoundSkip)
    putS " bndlive="
    putd (if bn > 0 then gcStatAt ctx gstBoundLive / bn else 0)
    putS " otherlive="
    putd (if other > 0 then (gcStatAt ctx gstLiveSum - gcStatAt ctx gstBoundLive) / other else 0)
    putS " gctime="
    putd (gcStatAt ctx gstTotal)

let bufGcNowImpl () : int =
    if gcShimPage = 0 then 0
    else
        let ctx = ctxSelfAddr ()
        if gcStatAt ctx gstHookOn <> 1 then 0
        else
            gcStatAddAt ctx gstPressGcs 1
            bufPressGcs <- bufPressGcs + 1
            gcIdleCollect ()
            1

bufGcNow <- fun () -> bufGcNowImpl ()

// Called by spawn for a fresh ctx page (zeroed, heap fields set).
let gcHeapSetup (ctx: int) (pid: int) (fromBase: int) (size: int) =
    if gcRealCollector <> 0 then ptrWrite64 (ctx + ctxGcTrampoline) gcRealCollector
    ptrWrite64 (ctx + gstBase + gstIdleDiv) 50   // idle-collect at >= 50% full
    ptrWrite64 (ctx + gstBase + gstBoundPct) 25  // gcBoundary at >= 25% full
    ptrWrite64 (ctx + gstBase + gstPid) pid
    ptrWrite64 (ctx + gstBase + gstMaxSize) size
    ptrWrite64 (ctx + gstBase + gstStartSize) size
    ptrWrite64 (ctx + gstBase + gstPostAp) fromBase
    if gcShimPage <> 0 then
        ptrWrite64 (ctx + ctxGcTrampoline) gcShimPage
        ptrWrite64 (ctx + ctxAllocEnd) (fromBase + size - gcGap)
        ptrWrite64 (ctx + gstBase + gstHookOn) 1
        gcEnsureReserve ctx

// Free a dead proc's heap regions (current pair, pending, reserve, retired).
let gcHeapFree (ctx: int) =
    let size = ptrRead64 (ctx + ctxYoungSize)
    let pa = gcStatAt ctx gstPendA
    // a pending resize: to-space (= PendA) and PendB have the new size, the
    // current from-space still has the old one
    let fromSize = if pa <> 0 then gcStatAt ctx gstOldSize else size
    gcFreeRegion (ptrRead64 (ctx + ctxYoungFromBase)) fromSize
    gcFreeRegion (ptrRead64 (ctx + ctxYoungToBase)) size
    if pa <> 0 then gcFreeRegion (gcStatAt ctx gstPendB) size
    gcStatSetAt ctx gstPendA 0
    gcFreeRetired ctx
    gcDropReserve ctx

// Pause budget for a proc (microseconds; 0 = none). Latency-critical procs
// idle-collect earlier (>= 25% full), leaving 3/4 of the semispace for the
// work between two blocks, so collections rarely land on their hot path.
let gcSetBudgetUs (ctx: int) (us: int) (tscPerUs: int) =
    let t = if tscPerUs > 0 then tscPerUs else 1000
    ptrWrite64 (ctx + gstBase + gstBudget) (us * t)
    if us > 0 then ptrWrite64 (ctx + gstBase + gstIdleDiv) 25
    if us > 0 then ptrWrite64 (ctx + gstBase + gstBoundPct) 10

// Percentile (0..100) of a proc's recorded pauses (last <= 128), by counting.
let gcSampleDt (ctx: int) (i: int) = ptrRead64 (ctx + gstBase + gstSamples + i * 8) &&& ((1 <<< 32) - 1)
let gcPausePct (ctx: int) (pct: int) : int =
    let n0 = gcStatAt ctx gstRaw
    let n = if n0 > 128 then 128 else n0
    if n = 0 then 0
    else
        let rank = (n * pct + 99) / 100
        let want = if rank < 1 then 1 else rank
        let mutable best = 0
        let mutable i = 0
        while i < n do
            let v = gcSampleDt ctx i
            let mutable below = 0
            let mutable j = 0
            while j < n do
                if gcSampleDt ctx j <= v then below <- below + 1
                j <- j + 1
            if below >= want then
                if best = 0 || v < best then best <- v
            i <- i + 1
        best

// ============================================================================
// Closure-graph copy into a child heap (spawn from a process)
// ============================================================================
// A closure made by a *process* lives in that process's heap, which its own
// collector moves and reuses. A child must not run off it: spawn copies the
// object graph reachable from the closure (pointer slots that point into the
// parent's semispace) into the child's from-space. Objects outside the
// parent's heap (kernel heap, statics) are shared as before. Message-passing
// semantics: captured mutable boxes are copied too, so parent and child do
// not share heap state. Forwarding uses a side table (the parent's objects
// are not touched), at most gcCopyMax objects.

[<Literal>]
let gcCopyMax = 1024
let mutable gcCopyTable = 0     // 2 pages: (old, new) pairs
let mutable gcCopyCount = 0

let gcCopyLookup (old: int) : int =
    let mutable i = 0
    let mutable r = 0
    while i < gcCopyCount && r = 0 do
        if ptrRead64 (gcCopyTable + i * 16) = old then r <- ptrRead64 (gcCopyTable + i * 16 + 8)
        i <- i + 1
    r

let gcCopyBytes (dst: int) (src: int) (n: int) =
    let mutable i = 0
    while i < n do
        ptrWrite64 (dst + i) (ptrRead64 (src + i))
        i <- i + 8

// A copied BufRef owns its own reference: retain it and register a cleaner
// in the child (gcCopyChildCtx).
let mutable gcCopyChildCtx = 0
let gcCopyAdoptBuf (obj: int) =
    let h = ptrRead64 (obj + 8)
    if bufValid h = 1 then
        // the child's own reference (its identity: the serial spawn wrote)
        bufAdoptFor h (ptrRead64 (gcCopyChildCtx + 2592))
        if bufCleanerAdd gcCopyChildCtx obj h = 0 then bufHoldFails <- bufHoldFails + 1

// Returns the copy's address, or 0 when out of room / table full.
let gcCopyOne (old: int) (freeAddr: int) (limit: int) : int =
    let known = gcCopyLookup old
    if known <> 0 then known
    else
        let sz = gcObjSize old
        let fp = ptrRead64 freeAddr
        if fp + sz > limit || gcCopyCount >= gcCopyMax then 0
        else
            gcCopyBytes fp old sz
            ptrWrite8 (fp + 4) 0
            if ptrRead16 (fp + 5) = bufRefTypeId then gcCopyAdoptBuf fp
            ptrWrite64 (gcCopyTable + gcCopyCount * 16) old
            ptrWrite64 (gcCopyTable + gcCopyCount * 16 + 8) fp
            gcCopyCount <- gcCopyCount + 1
            ptrWrite64 freeAddr (fp + sz)
            fp

// Same slot rules as the collector's gcScanObject.
let gcCopyScanSlots (obj: int) (lo: int) (hi: int) (freeAddr: int) (limit: int) : int =
    let kind = ptrRead8 obj
    let slots = ptrRead16 (obj + 2)
    let tdb = ctxRead64 ctxTypeDescTable
    let bitmask = if tdb <> 0 then ptrRead64 (tdb + ptrRead16 (obj + 5) * 8) else 0
    let start = if kind = 2 || kind = 3 then 1 else 0
    let count = if kind = 4 then 0 elif start = 1 then (if slots > 1 then slots - 1 else 0) else slots
    let mutable ok = 1
    let mutable si = start
    while si < start + count do
        let scan = if bitmask = 0 then 1 else (bitmask >>> si) &&& 1
        if scan = 1 then
            let a = obj + 8 + si * 8
            let v = ptrRead64 a
            if v >= lo && v < hi then
                let nv = gcCopyOne v freeAddr limit
                if nv = 0 then ok <- 0 else ptrWrite64 a nv
        si <- si + 1
    ok

// Copy the graph rooted at `root` (inside [lo, hi)) to [dst, dstEnd).
// Returns the new root (0 = failed); *freeAddr = end of the copied data.
let gcCopyGraph (root: int) (lo: int) (hi: int) (dst: int) (dstEnd: int) (freeAddr: int) : int =
    if gcCopyTable = 0 then gcCopyTable <- pageAllocContiguous 4
    gcCopyCount <- 0
    ptrWrite64 freeAddr dst
    let r = if gcCopyTable = 0 then 0 else gcCopyOne root freeAddr dstEnd
    let mutable ok = if r = 0 then 0 else 1
    let mutable scan = dst
    while ok = 1 && scan < ptrRead64 freeAddr do
        ok <- gcCopyScanSlots scan lo hi freeAddr dstEnd
        scan <- scan + gcObjSize scan
    if ok = 1 then r else 0

// Run every cleaner of the current proc (it is exiting): releases the bufs
// it still holds, then empties the table.
// --- Pinned closures: GC-safe handler tables --------------------------------
// The collector's only roots are the stack and the cleaner table, so a
// closure stored in a module-level table (kernel boot heap, or raw memory)
// is invisible to its proc's collector and dangles after the next
// collection. gcPin registers the closure as a cleaner-table entry whose
// object is outside every heap (never dies): the collector keeps it alive
// and updates the entry when it moves it. Pins sit in a prefix of the
// table (inserted in front of buf cells): compaction is stable and pins
// never die, so a pin's index never changes. Tables store (pid, index).
// Calls must run in the pinning proc (same ctx).
[<Literal>]
let gstPins = 336 + 16   // pin count (ctx+2048+352)
let gcPinMark = 8        // out-of-heap "object" for pins (never a heap address)

let gcPinRaw (cl: int) : int =
    let ctx = ctxSelfAddr ()
    let tb = ptrRead64 (ctx + ctxCleanerTableBase)
    let n = ptrRead64 (ctx + ctxCleanerTableCount)
    let np = gcStatAt ctx gstPins
    if tb = 0 then -1
    else
        // reuse a free pin slot
        let mutable idx = -1
        let mutable i = 0
        while i < np do
            if idx < 0 && ptrRead64 (tb + i * 16 + 8) = 0 then idx <- i
            i <- i + 1
        if idx >= 0 then
            ptrWrite64 (tb + idx * 16 + 8) cl
            idx
        elif n >= ptrRead64 (ctx + ctxCleanerTableCap) then -1
        else
            // shift entries [np, n) up one slot, put the pin at np
            let mutable j = n
            while j > np do
                ptrWrite64 (tb + j * 16) (ptrRead64 (tb + (j - 1) * 16))
                ptrWrite64 (tb + j * 16 + 8) (ptrRead64 (tb + (j - 1) * 16 + 8))
                j <- j - 1
            ptrWrite64 (tb + np * 16) gcPinMark
            ptrWrite64 (tb + np * 16 + 8) cl
            ptrWrite64 (ctx + ctxCleanerTableCount) (n + 1)
            gcStatSetAt ctx gstPins (np + 1)
            np

let gcPin1 (f: int -> unit) : int = gcPinRaw (objAddr f)
let gcPin0 (f: unit -> unit) : int = gcPinRaw (objAddr f)
let gcPinned (idx: int) : int =
    if idx < 0 then 0 else ptrRead64 (ctxRead64 ctxCleanerTableBase + idx * 16 + 8)
let gcPinCall1 (idx: int) (arg: int) =
    let c = gcPinned idx
    if c <> 0 then
        let _ = callClosure1 c arg
        ()
let gcPinCall0 (idx: int) =
    let c = gcPinned idx
    if c <> 0 then
        let _ = callClosure0 c
        ()
let gcUnpin (idx: int) =
    if idx >= 0 then ptrWrite64 (ctxRead64 ctxCleanerTableBase + idx * 16 + 8) 0

let gcRunAllCleaners () =
    let tb = ctxRead64 ctxCleanerTableBase
    let n = ctxRead64 ctxCleanerTableCount
    if tb <> 0 then
        let mutable i = 0
        while i < n do
            let cb = ptrRead64 (tb + i * 16 + 8)
            if cb <> 0 && ptrRead64 (tb + i * 16) <> gcPinMark then
                let _ = callClosure0 cb
                ()
            i <- i + 1
        ctxWrite64 ctxCleanerTableCount 0
    bufDrainReleases ()
