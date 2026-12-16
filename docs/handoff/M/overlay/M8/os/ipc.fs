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

// (The per-process GC heap policy and the spawn-time closure-graph copy
// moved verbatim to os/rt_heap.fs: runtime-aware code, owned by RB3/RB7.)
