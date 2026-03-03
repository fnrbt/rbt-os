[<AutoOpen>]
module Ipc

// ============================================================================
// Ring buffer (physical memory, lock-free SPSC)
// ============================================================================

let ringCreate (cap: int) =
    let pages = ((16 + cap * 4) + 4095) / 4096
    let addr = pageAllocContiguous pages
    if addr <> 0 then
        ptrWrite32 addr 0
        ptrWrite32 (addr + 4) 0
        ptrWrite32 (addr + 8) cap
        ptrWrite32 (addr + 12) 0
        let mutable off = 0
        while off < cap * 4 do
            ptrWrite32 (addr + 16 + off) 0
            off <- off + 4
    addr

let ringTryWrite (rb: int) (value: int) =
    let head = ptrRead32 rb
    let tail = ptrRead32 (rb + 4)
    let cap = ptrRead32 (rb + 8)
    let mask = cap - 1
    let nextHead = (head + 1) &&& mask
    if nextHead = tail then 0
    else
        ptrWrite32 (rb + 16 + head * 4) value
        ptrWrite32 rb nextHead
        1

let ringTryRead (rb: int) =
    let head = ptrRead32 rb
    let tail = ptrRead32 (rb + 4)
    if head = tail then -1
    else
        let cap = ptrRead32 (rb + 8)
        let mask = cap - 1
        let value = ptrRead32 (rb + 16 + tail * 4)
        ptrWrite32 (rb + 4) ((tail + 1) &&& mask)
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

// Free lists for small allocations, indexed by (totalSize / 8 - 1).
// 32 entries covers sizes 8..256 bytes in 8-byte steps.
let msgFreeLists : int[] = Array.zeroCreate 128

let msgAlign8 (n: int) = (n + 7) &&& ~~~7

let msgAlloc (payloadSize: int) : int =
    spinLock msgAllocLock
    let totalSize = msgAlign8 (8 + payloadSize)
    let result =
        if totalSize <= 1024 then
            let idx = totalSize / 8 - 1
            let head = msgFreeLists.[idx]
            if head <> 0 then
                msgFreeLists.[idx] <- ptrRead32 head
                ptrWrite32 head 1
                ptrWrite32 (head + 4) payloadSize
                head
            else
                if msgArenaOff + totalSize > msgArenaEnd then
                    let page = pageAlloc ()
                    if page = 0 then 0
                    else
                        msgArenaBase <- page
                        msgArenaOff <- page
                        msgArenaEnd <- page + 4096
                        let addr = msgArenaOff
                        msgArenaOff <- addr + totalSize
                        ptrWrite32 addr 1
                        ptrWrite32 (addr + 4) payloadSize
                        addr
                else
                    let addr = msgArenaOff
                    msgArenaOff <- addr + totalSize
                    ptrWrite32 addr 1
                    ptrWrite32 (addr + 4) payloadSize
                    addr
        else
            let pages = (totalSize + 4095) / 4096
            let addr = pageAllocContiguous pages
            if addr <> 0 then
                ptrWrite32 addr 1
                ptrWrite32 (addr + 4) payloadSize
            addr
    spinUnlock msgAllocLock
    if result > 0 then
        let verify = ptrRead32 result
        if verify <> 1 then
            putS "[MA! rc="
            putd verify
            putS " a="
            putd result
            putS "]\n"
    result

let msgPayload (msg: int) = msg + 8
let msgSize (msg: int) = ptrRead32 (msg + 4)
let msgRefCount (msg: int) = ptrRead32 msg

let msgAddRef (msg: int) =
    spinLock msgAllocLock
    ptrWrite32 msg (ptrRead32 msg + 1)
    spinUnlock msgAllocLock

let msgRelease (msg: int) =
    spinLock msgAllocLock
    let rc = ptrRead32 msg - 1
    if rc <= 0 then
        let totalSize = msgAlign8 (8 + ptrRead32 (msg + 4))
        if totalSize <= 1024 then
            let idx = totalSize / 8 - 1
            ptrWrite32 msg msgFreeLists.[idx]
            msgFreeLists.[idx] <- msg
    else
        ptrWrite32 msg rc
    spinUnlock msgAllocLock

let msgWriteI32 (msg: int) (off: int) (v: int) =
    ptrWrite32 (msg + 8 + off) v

let msgReadI32 (msg: int) (off: int) =
    ptrRead32 (msg + 8 + off)

let msgWriteI64 (msg: int) (off: int) (v: int) =
    ptrWrite64 (msg + 8 + off) v

let msgReadI64 (msg: int) (off: int) =
    ptrRead64 (msg + 8 + off)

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
