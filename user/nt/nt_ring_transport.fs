module NtRingTransport

// ============================================================================
// Pure-F# 35-Page Ring-3 <-> Ring-3 SPSC Zero-Syscall Transport (rbt_ring ABI)
//
// Exact wire and memory layout match with `user/dotnet-pal/rbt_ring.h` and
// `os/ring_link.fs`:
//   page  0       own control   RW  (u32 head @ 0, tail @ 64, waiting @ 128)
//   page  1       peer control  RO
//   page  2       kernel status RO  (u32 disconnected @ 0, trusted lane @ 4)
//   pages 3..18   own tx slots  RW  (16 x 4096-byte slots)
//   pages 19..34  peer tx slots RO  (our rx: 16 x 4096-byte slots)
//
// Slot layout (4096 bytes):
//   +0   u32 tag
//   +4   u32 len      (0..4080)
//   +8   u32 ticket   (0 = inline; >0 = kernel bulk grant sidecar ticket)
//   +12  u32 reserved (must be 0)
//   +16  4080 bytes payload
//
// Zero-syscall invariant:
//   - While the peer is active (`peer.waiting == 0`), enqueue/dequeue execute
//     with ZERO syscalls (0 x 0x67, 0 x 0x1006c, 0 x 0x70, 0 x 0x10B0).
//   - Syscall `0x10B0` (`OP_NOTIFY` / `OP_WAIT`) is invoked ONLY when the peer
//     explicitly advertises a nonzero `waiting` mask or when parking on an
//     empty/full ring.
//
// Compiles cleanly under both `rbtc` (#if !HOST_TEST) and `dotnet fsi`
// (`--define:HOST_TEST`).
// ============================================================================

#if !HOST_TEST
open Units
open Addr
open Page
#endif

// ---- Layout constants (exact match with user/dotnet-pal/rbt_ring.h) ---------

[<Literal>]
let PageSize = 4096

[<Literal>]
let PageCount = 35

[<Literal>]
let TotalBytes = 143360 // 35 * 4096

[<Literal>]
let SlotCount = 16

[<Literal>]
let SlotMask = 15

[<Literal>]
let MaxData = 4080

[<Literal>]
let MaxUserGrant = 4194304 // 4 MiB

[<Literal>]
let MaxRecvGrant = 16777216 // 16 MiB

/// Fixed guest VA base of the primary 35-page ring (RBT_RING_WORKER_BASE).
[<Literal>]
let WorkerBaseVa = 0x803e000000L

/// Stride between capability-lane rings mapped into a direct NT Ring-3 process.
[<Literal>]
let LaneStrideVa = 0x40000L

[<Literal>]
let PageOwn = 0

[<Literal>]
let PagePeer = 1

[<Literal>]
let PageStatus = 2

[<Literal>]
let PageTx = 3

[<Literal>]
let PageRx = 19

[<Literal>]
let OffHead = 0

[<Literal>]
let OffTail = 64

[<Literal>]
let OffWaiting = 128

[<Literal>]
let OffStatus = 0

[<Literal>]
let OffLane = 4

[<Literal>]
let SlotTag = 0

[<Literal>]
let SlotLen = 4

[<Literal>]
let SlotTicket = 8

[<Literal>]
let SlotReserved = 12

[<Literal>]
let SlotData = 16

[<Literal>]
let EventRead = 1

[<Literal>]
let EventWrite = 2

// Doorbell slow-path syscall (0x10B0) ops (exact match with rbt_ring.h / RingLink).
[<Literal>]
let SyscallDoorbell = 0x10B0L

[<Literal>]
let OpWait = 1L

[<Literal>]
let OpNotify = 2L

[<Literal>]
let OpClose = 3L

[<Literal>]
let OpGrant = 4L

[<Literal>]
let OpConsume = 5L

[<Literal>]
let OpPeek = 6L

[<Literal>]
let OpCancel = 7L

// Negated errno values matching rbt_ring.h.
[<Literal>]
let ErrAgain = -11

[<Literal>]
let ErrNoMem = -12

[<Literal>]
let ErrInval = -22

[<Literal>]
let ErrPipe = -32

[<Literal>]
let ErrProto = -71

[<Literal>]
let ErrMsgSize = -90

[<Literal>]
let ErrHasCap = -95

// ---- NT / CSR / Resource / Window wire tags ---------------------------------

[<Literal>]
let TagNtSessionReq = 0x4E540001u

[<Literal>]
let TagNtSessionResp = 0x4E540002u

[<Literal>]
let TagNtCsrOpen = 0x43530000u

[<Literal>]
let TagNtCsrCall = 0x43530001u

[<Literal>]
let TagNtCsrClose = 0x43530002u

[<Literal>]
let TagNtCsrResp = 0x43530003u

[<Literal>]
let TagNtResourceReq = 0x52530001u

[<Literal>]
let TagNtResourceResp = 0x52530002u

[<Literal>]
let TagNtWindowReq = 0x574E0001u

[<Literal>]
let TagNtWindowResp = 0x574E0002u

[<Literal>]
let TagNtPersonalityCtrl = 0x4E500001u

// ---- Capability lane numbers (1-based; lane 0 = multiplexed) ----------------

[<Literal>]
let LaneNtSession = 1

[<Literal>]
let LanePrismSurface = 2

[<Literal>]
let LaneVfs = 3

[<Literal>]
let LaneNet = 4

[<Literal>]
let LaneAudio = 5

[<Literal>]
let LaneGpu = 6

[<Literal>]
let LaneResources = 7

let laneBaseVa (lane: int) : int64 =
    WorkerBaseVa + int64 (lane - 1) * LaneStrideVa

// ---- Telemetry counters -----------------------------------------------------

type RingStats = {
    mutable SendCount: int64
    mutable RecvCount: int64
    mutable ZeroSyscallOps: int64
    mutable DoorbellNotifyCount: int64
    mutable DoorbellWaitCount: int64
    mutable GrantSendCount: int64
    mutable GrantRecvCount: int64
    mutable Legacy0x67Count: int64
    mutable Legacy0x1006cCount: int64
    mutable Legacy0x70Count: int64
    mutable Legacy0x71000004Count: int64
}

let createStats () : RingStats =
    { SendCount = 0L
      RecvCount = 0L
      ZeroSyscallOps = 0L
      DoorbellNotifyCount = 0L
      DoorbellWaitCount = 0L
      GrantSendCount = 0L
      GrantRecvCount = 0L
      Legacy0x67Count = 0L
      Legacy0x1006cCount = 0L
      Legacy0x70Count = 0L
      Legacy0x71000004Count = 0L }

// ---- Little-endian framing helpers ------------------------------------------

let readU32LE (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let writeU32LE (buf: byte[]) (off: int) (v: uint32) : unit =
    buf.[off] <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let readI64LE (buf: byte[]) (off: int) : int64 =
    let lo = uint64 (readU32LE buf off)
    let hi = uint64 (readU32LE buf (off + 4))
    int64 (lo ||| (hi <<< 32))

let writeI64LE (buf: byte[]) (off: int) (v: int64) : unit =
    let uv = uint64 v
    writeU32LE buf off (uint32 (uv &&& 0xFFFFFFFFUL))
    writeU32LE buf (off + 4) (uint32 ((uv >>> 32) &&& 0xFFFFFFFFUL))

// ---- Page index mapping (exact mirror of os/ring_link.fs frameIndex) --------

let frameIndex (side: int) (page: int) : int =
    if page = 2 then 2
    elif page < 2 then page ^^^ side
    elif side = 0 then page
    elif page < 3 + SlotCount then page + SlotCount
    else page - SlotCount

// ---- 35-page shared backing -------------------------------------------------

#if HOST_TEST
type GrantStore = {
    LockObj: obj
    mutable NextTicket: uint32
    Side0: System.Collections.Generic.Dictionary<uint32, byte[]>
    Side1: System.Collections.Generic.Dictionary<uint32, byte[]>
}

type RingBacking = {
    Pages: byte[][]
    WaitLock: obj
    Grants: GrantStore
}

let private createBacking (lane: int) : RingBacking =
    let pages = Array.init PageCount (fun _ -> Array.zeroCreate<byte> PageSize)
    if lane > 0 then writeU32LE pages.[2] OffLane (uint32 lane)
    { Pages = pages
      WaitLock = obj ()
      Grants =
        { LockObj = obj ()
          NextTicket = 1u
          Side0 = System.Collections.Generic.Dictionary<uint32, byte[]>()
          Side1 = System.Collections.Generic.Dictionary<uint32, byte[]>() } }

let private ringFence () : unit =
    System.Threading.Thread.MemoryBarrier()

let private loadWord (b: RingBacking) (side: int) (page: int) (off: int) : uint32 =
    System.Threading.Thread.MemoryBarrier()
    readU32LE b.Pages.[frameIndex side page] off

let private storeWord (b: RingBacking) (side: int) (page: int) (off: int) (v: uint32) : unit =
    writeU32LE b.Pages.[frameIndex side page] off v
    System.Threading.Thread.MemoryBarrier()

let private copyToSlot (b: RingBacking) (side: int) (page: int) (src: byte[]) (srcOff: int) (len: int) : unit =
    if len > 0 then
        System.Array.Copy(src, srcOff, b.Pages.[frameIndex side page], SlotData, len)

let private copyFromSlot (b: RingBacking) (side: int) (page: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    if len > 0 then
        System.Array.Copy(b.Pages.[frameIndex side page], SlotData, dst, dstOff, len)

let private markDisconnected (b: RingBacking) : unit =
    writeU32LE b.Pages.[2] OffStatus 1u
    System.Threading.Thread.MemoryBarrier()
    lock b.WaitLock (fun () -> System.Threading.Monitor.PulseAll b.WaitLock)
#else
type RingBacking = {
    Frames: KPtr[]
    OwnsFrames: bool
    mutable Freed: bool
}

let private createBacking (lane: int) : RingBacking option =
    let frames = Array.create PageCount kptrNull
    let mutable ok = true
    let mutable i = 0
    while ok && i < PageCount do
        let p = pageAllocK ()
        if kIsNull p then ok <- false
        else
            kZero p pageBytes
            frames.[i] <- p
            i <- i + 1
    if not ok then
        for j = 0 to i - 1 do
            if not (kIsNull frames.[j]) then pageFreeK frames.[j]
        None
    else
        if lane > 0 then kWr32 frames.[2] (OffLane * 1<bytes>) lane
        Some { Frames = frames; OwnsFrames = true; Freed = false }

let private ringFence () : unit =
    cpuMfence ()

let private loadWord (b: RingBacking) (side: int) (page: int) (off: int) : uint32 =
    let v = uint32 (kRd32 b.Frames.[frameIndex side page] (off * 1<bytes>))
    cpuMfence ()
    v

let private storeWord (b: RingBacking) (side: int) (page: int) (off: int) (v: uint32) : unit =
    cpuMfence ()
    kWr32 b.Frames.[frameIndex side page] (off * 1<bytes>) (int v)

let private copyToSlot (b: RingBacking) (side: int) (page: int) (src: byte[]) (srcOff: int) (len: int) : unit =
    if len > 0 then
        kCopyArrayBytes (kAdd b.Frames.[frameIndex side page] (SlotData * 1<bytes>)) src srcOff len

let private copyFromSlot (b: RingBacking) (side: int) (page: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    if len > 0 then
        let slot = kAdd b.Frames.[frameIndex side page] (SlotData * 1<bytes>)
        for i = 0 to len - 1 do
            dst.[dstOff + i] <- byte (kRd8 slot (i * 1<bytes>))

let private markDisconnected (b: RingBacking) : unit =
    kWr32 b.Frames.[2] (OffStatus * 1<bytes>) 1
    cpuMfence ()
#endif

// ---- Endpoint state (mirrors struct rbt_ring in rbt_ring.h) -----------------

type Endpoint = {
    Backing: RingBacking
    Side: int
    mutable TxHead: uint32
    mutable TxTail: uint32
    mutable RxTail: uint32
    mutable RxHead: uint32
    mutable Error: int
    mutable Closed: bool
    Doorbell: int64 -> int64 -> int64 -> int64
    Stats: RingStats
}

let isDisconnected (r: Endpoint) : bool =
    loadWord r.Backing r.Side PageStatus OffStatus <> 0u

let laneId (r: Endpoint) : uint32 =
    loadWord r.Backing r.Side PageStatus OffLane

let private usable (r: Endpoint) : int =
    if r.Closed then ErrPipe
    else r.Error

let private fatal (r: Endpoint) : int =
    r.Error <- ErrProto
    ErrProto

let private refreshRx (r: Endpoint) : int =
    let head = loadWord r.Backing r.Side PagePeer OffHead
    let avail = head - r.RxTail
    if avail > uint32 SlotCount || avail < (r.RxHead - r.RxTail) then fatal r
    else
        r.RxHead <- head
        0

let private refreshTx (r: Endpoint) : int =
    let tail = loadWord r.Backing r.Side PagePeer OffTail
    if (r.TxHead - tail) > (r.TxHead - r.TxTail) then fatal r
    else
        r.TxTail <- tail
        0

/// Publish own cursor, barrier, then fire 0x10B0 OP_NOTIFY ONLY if peer is
/// explicitly parked (`peer.waiting != 0`). Otherwise ZERO syscalls!
let private publish (r: Endpoint) (off: int) (cursor: uint32) : unit =
    storeWord r.Backing r.Side PageOwn off cursor
    ringFence ()
    let peerWaiting = loadWord r.Backing r.Side PagePeer OffWaiting
    if peerWaiting <> 0u then
        r.Stats.DoorbellNotifyCount <- r.Stats.DoorbellNotifyCount + 1L
        let rc = r.Doorbell OpNotify 0L 0L
        if rc < 0L && rc <> int64 ErrPipe then r.Error <- int rc
    else
        r.Stats.ZeroSyscallOps <- r.Stats.ZeroSyscallOps + 1L

let private txReady (r: Endpoint) : int =
    if isDisconnected r then ErrPipe
    elif (r.TxHead - r.TxTail) >= uint32 SlotCount then
        let rc = refreshTx r
        if rc < 0 then rc
        elif (r.TxHead - r.TxTail) >= uint32 SlotCount then ErrAgain
        else 0
    else 0

let private txCommit (r: Endpoint) (tag: uint32) (data: byte[]) (offset: int) (len: int) (ticket: uint32) : unit =
    let page = PageTx + int (r.TxHead &&& uint32 SlotMask)
    storeWord r.Backing r.Side page SlotTag tag
    storeWord r.Backing r.Side page SlotLen (uint32 len)
    storeWord r.Backing r.Side page SlotTicket ticket
    storeWord r.Backing r.Side page SlotReserved 0u
    if len > 0 then copyToSlot r.Backing r.Side page data offset len
    r.TxHead <- r.TxHead + 1u
    r.Stats.SendCount <- r.Stats.SendCount + 1L
    publish r OffHead r.TxHead

/// Poll ready events (EventRead | EventWrite) without any syscall.
let pollEvents (r: Endpoint) (events: int) : int =
    let status = usable r
    if status < 0 then status
    else
        let gone = isDisconnected r
        let mutable ready = 0
        let mutable err = 0
        if (events &&& EventRead) <> 0 then
            if r.RxHead = r.RxTail then
                let rc = refreshRx r
                if rc < 0 then err <- rc
            if err = 0 && r.RxHead <> r.RxTail then
                ready <- ready ||| EventRead
        if err = 0 && (events &&& EventWrite) <> 0 && not gone then
            if (r.TxHead - r.TxTail) >= uint32 SlotCount then
                let rc = refreshTx r
                if rc < 0 then err <- rc
            if err = 0 && (r.TxHead - r.TxTail) < uint32 SlotCount then
                ready <- ready ||| EventWrite
        if err < 0 then err
        elif ready <> 0 then ready
        elif gone then ErrPipe
        else 0

/// Queue one inline message (0..4080 bytes). Zero syscalls while peer is active!
let trySendSlice (r: Endpoint) (tag: uint32) (data: byte[]) (offset: int) (len: int) : int =
    let status = usable r
    if status < 0 then status
    elif len < 0 || len > MaxData then ErrMsgSize
    elif len > 0 && (isNull data || offset < 0 || offset > data.Length - len) then ErrInval
    else
        let ready = txReady r
        if ready < 0 then ready
        else
            txCommit r tag data offset len 0u
            len

let trySend (r: Endpoint) (tag: uint32) (data: byte[]) : int =
    if isNull data then trySendSlice r tag [||] 0 0
    else trySendSlice r tag data 0 data.Length

/// Receive one inline message. Returns struct (statusOrLen, tag, ticket, payload).
/// Zero syscalls while peer is active!
let tryRecvWithTicket (r: Endpoint) : struct (int * uint32 * uint32 * byte[]) =
    let status = usable r
    if status < 0 then struct (status, 0u, 0u, [||])
    else
        let mutable err = 0
        if r.RxHead = r.RxTail then
            let gone = isDisconnected r
            let rc = refreshRx r
            if rc < 0 then err <- rc
            elif r.RxHead = r.RxTail then err <- if gone then ErrPipe else ErrAgain
        if err < 0 then struct (err, 0u, 0u, [||])
        else
            let page = PageRx + int (r.RxTail &&& uint32 SlotMask)
            let tag = loadWord r.Backing r.Side page SlotTag
            let lenU = loadWord r.Backing r.Side page SlotLen
            let ticket = loadWord r.Backing r.Side page SlotTicket
            let reserved = loadWord r.Backing r.Side page SlotReserved
            if lenU > uint32 MaxData || reserved <> 0u then
                struct (fatal r, 0u, 0u, [||])
            else
                let len = int lenU
                let payload = if len > 0 then Array.zeroCreate<byte> len else [||]
                if len > 0 then copyFromSlot r.Backing r.Side page payload 0 len
                r.RxTail <- r.RxTail + 1u
                r.Stats.RecvCount <- r.Stats.RecvCount + 1L
                publish r OffTail r.RxTail
                struct (len, tag, ticket, payload)

let tryRecv (r: Endpoint) : struct (int * uint32 * byte[]) =
    let struct (rc, tag, ticket, payload) = tryRecvWithTicket r
    if rc < 0 then struct (rc, 0u, [||])
    elif ticket <> 0u then struct (ErrHasCap, tag, [||])
    else struct (rc, tag, payload)

/// Park until one of `events` becomes ready. Sets own `waiting` mask, fences,
/// rechecks, and invokes `0x10B0` OP_WAIT ONLY if still empty/full!
let parkWait (r: Endpoint) (events: int) : int =
    let status = usable r
    if status < 0 then status
    elif events = 0 || (events &&& ~~~(EventRead ||| EventWrite)) <> 0 then ErrInval
    else
        let mutable rc = pollEvents r events
        while rc = 0 do
            storeWord r.Backing r.Side PageOwn OffWaiting (uint32 events)
            ringFence ()
            rc <- pollEvents r events
            let mutable sys = 0L
            if rc = 0 then
                r.Stats.DoorbellWaitCount <- r.Stats.DoorbellWaitCount + 1L
                sys <- r.Doorbell OpWait (int64 events) 0L
            storeWord r.Backing r.Side PageOwn OffWaiting 0u
            if rc = 0 then rc <- pollEvents r events
            if rc = 0 && sys < 0L then rc <- int sys
        rc

/// Send with a kernel-held bulk grant snapshot (> 4080 B up to 4 MiB).
#if HOST_TEST
let trySendGrant (r: Endpoint) (tag: uint32) (data: byte[]) (grant: byte[]) : int =
    let status = usable r
    if status < 0 then status
    elif isNull grant || grant.Length = 0 || grant.Length > MaxUserGrant then ErrMsgSize
    elif (not (isNull data)) && data.Length > MaxData then ErrMsgSize
    else
        let ready = txReady r
        if ready < 0 then ready
        else
            let copy = Array.copy grant
            let ticket =
                lock r.Backing.Grants.LockObj (fun () ->
                    let t = r.Backing.Grants.NextTicket
                    r.Backing.Grants.NextTicket <- t + 1u
                    let table = if r.Side = 0 then r.Backing.Grants.Side0 else r.Backing.Grants.Side1
                    table.[t] <- copy
                    t)
            let inlineBytes = if isNull data then [||] else data
            txCommit r tag inlineBytes 0 inlineBytes.Length ticket
            r.Stats.GrantSendCount <- r.Stats.GrantSendCount + 1L
            inlineBytes.Length

let tryRecvGrant (r: Endpoint) : struct (int * uint32 * byte[] * byte[]) =
    let struct (rc, tag, ticket, payload) = tryRecvWithTicket r
    if rc < 0 then struct (rc, 0u, [||], [||])
    elif ticket = 0u then struct (rc, tag, payload, [||])
    else
        let grantOpt =
            lock r.Backing.Grants.LockObj (fun () ->
                let table = if r.Side = 0 then r.Backing.Grants.Side1 else r.Backing.Grants.Side0
                match table.TryGetValue(ticket) with
                | true, buf ->
                    table.Remove(ticket) |> ignore
                    Some buf
                | _ -> None)
        match grantOpt with
        | Some buf ->
            r.Stats.GrantRecvCount <- r.Stats.GrantRecvCount + 1L
            struct (rc, tag, payload, buf)
        | None -> struct (fatal r, 0u, [||], [||])
#endif

let disconnect (r: Endpoint) : unit =
    markDisconnected r.Backing

let close (r: Endpoint) : int =
    if r.Closed then 0
    else
        r.Closed <- true
        markDisconnected r.Backing
        let rc = r.Doorbell OpClose 0L 0L
        if rc < 0L then int rc else 0

let private initEndpoint (backing: RingBacking) (side: int) (doorbell: int64 -> int64 -> int64 -> int64) : Endpoint =
    let txHead = loadWord backing side PageOwn OffHead
    let rxTail = loadWord backing side PageOwn OffTail
    storeWord backing side PageOwn OffWaiting 0u
    let r =
        { Backing = backing
          Side = side
          TxHead = txHead
          TxTail = txHead - uint32 SlotCount
          RxTail = rxTail
          RxHead = rxTail
          Error = 0
          Closed = false
          Doorbell = doorbell
          Stats = createStats () }
    if refreshTx r = 0 then refreshRx r |> ignore
    r

/// Create a connected zero-syscall 35-page SPSC ring pair (side 0 = client/NT,
/// side 1 = server/service). Under HOST_TEST, parks/wakes use Monitor on WaitLock;
/// under RBT-OS kernel, supply custom doorbell callbacks (e.g. RingLink.call).
#if HOST_TEST
let createPairWithLane (lane: int) : Endpoint * Endpoint =
    let backing = createBacking lane
    let doorbell (op: int64) (_a1: int64) (_a2: int64) : int64 =
        match op with
        | 1L -> // OP_WAIT
            lock backing.WaitLock (fun () ->
                System.Threading.Monitor.Wait(backing.WaitLock, 2) |> ignore)
            0L
        | 2L -> // OP_NOTIFY
            lock backing.WaitLock (fun () ->
                System.Threading.Monitor.PulseAll backing.WaitLock)
            0L
        | 3L -> // OP_CLOSE
            markDisconnected backing
            0L
        | _ -> 0L
    let side0 = initEndpoint backing 0 doorbell
    let side1 = initEndpoint backing 1 doorbell
    (side0, side1)

let createPair () : Endpoint * Endpoint = createPairWithLane 0
#else
let createPairWithDoorbell (lane: int) (doorbell0: int64 -> int64 -> int64 -> int64) (doorbell1: int64 -> int64 -> int64 -> int64) : (Endpoint * Endpoint) option =
    match createBacking lane with
    | None -> None
    | Some backing ->
        let side0 = initEndpoint backing 0 doorbell0
        let side1 = initEndpoint backing 1 doorbell1
        Some (side0, side1)

let createPairWithLane (lane: int) : (Endpoint * Endpoint) option =
    let noop (_: int64) (_: int64) (_: int64) = 0L
    createPairWithDoorbell lane noop noop

let createPair () : (Endpoint * Endpoint) option = createPairWithLane 0

let freeBacking (r: Endpoint) : unit =
    if r.Backing.OwnsFrames && not r.Backing.Freed then
        r.Backing.Freed <- true
        for i = 0 to PageCount - 1 do
            let p = r.Backing.Frames.[i]
            if not (kIsNull p) then
                r.Backing.Frames.[i] <- kptrNull
                pageFreeK p
#endif

// ---- Synchronous RPC helper (0 syscalls while peer is active) ---------------

/// Send a request and wait for the matching response on an active ring.
/// Spins up to `spinLimit` iterations before invoking `0x10B0` OP_WAIT so
/// back-to-back calls with an active peer complete with ZERO syscalls.
let transact
    (client: Endpoint)
    (reqTag: uint32)
    (reqData: byte[])
    (reqOff: int)
    (reqLen: int)
    (expectedRespTag: uint32)
    (spinLimit: int)
    : struct (int * byte[]) =
    let mutable sent = trySendSlice client reqTag reqData reqOff reqLen
    let mutable spins = 0
    while sent = ErrAgain do
        if spins < spinLimit then
            spins <- spins + 1
            sent <- trySendSlice client reqTag reqData reqOff reqLen
        else
            let wr = parkWait client EventWrite
            if wr < 0 then sent <- wr
            else sent <- trySendSlice client reqTag reqData reqOff reqLen
    if sent < 0 then struct (sent, [||])
    else
        let mutable doneRecv = false
        let mutable resultCode = ErrPipe
        let mutable resultBuf = [||]
        spins <- 0
        while not doneRecv do
            let struct (rc, tag, payload) = tryRecv client
            if rc >= 0 then
                if tag = expectedRespTag then
                    resultCode <- rc
                    resultBuf <- payload
                    doneRecv <- true
                else
                    resultCode <- ErrProto
                    doneRecv <- true
            elif rc = ErrAgain then
                if spins < spinLimit then
                    spins <- spins + 1
                else
                    let wr = parkWait client EventRead
                    if wr < 0 then
                        resultCode <- wr
                        doneRecv <- true
            else
                resultCode <- rc
                doneRecv <- true
        struct (resultCode, resultBuf)
