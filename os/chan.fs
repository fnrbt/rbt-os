module OsChan

// ============================================================================
// Unified bidirectional channel & signaling (os/chan.fs).
//
// Covers all 4 endpoint privilege combinations:
//   - Ring0 <-> Ring0 (managed process <-> managed process)
//   - Ring0 <-> Ring3 (managed process <-> user process)
//   - Ring3 <-> Ring0 (user process <-> managed process)
//   - Ring3 <-> Ring3 (user process <-> user process)
//
// Components:
//   1. Signal / WaitCell with armed wake flags (spinlock-safe, no lost wakeups).
//   2. Power-of-two ByteRing supporting streaming bytes AND CHN1 multi-frame
//      chunked messages (lifting the 3900-byte MemPipe cap arbitrarily).
//   3. Kernel sidecar cap-attach queue (lives strictly in ring-0 memory;
//      never written into untrusted ring-3 shared pages).
//   4. Channel handle table for RBT_SYS_CHAN_{CREATE,SEND,RECV,POLL} syscalls.
//
// Pure F# subset compatible with rbt-compiler; compiles under dotnet fsi with
// -d:HOST_TEST for host unit verification.
// ============================================================================

#if !HOST_TEST
open Units
open Addr
open Base
open Page
open Proc
#endif

[<Literal>]
let FrameMagic = 0x314E4843u // "CHN1"

[<Literal>]
let FrameHeaderBytes = 16

[<Literal>]
let FlagMore = 1u

[<Literal>]
let FlagFirst = 2u

[<Literal>]
let FlagLast = 4u

[<Literal>]
let FlagHasCap = 8u

[<Literal>]
let FlagClose = 16u

[<Literal>]
let DefaultRingBytes = 65536

[<Literal>]
let MinRingBytes = 4096

[<Literal>]
let MaxRingBytes = 16777216 // 16 MiB

[<Literal>]
let DefaultFrameChunk = 4096

[<Literal>]
let DefaultMaxMessageBytes = 16777216 // 16 MiB

[<Literal>]
let DefaultCapQueueSlots = 64

// Poll readiness bitmask (matches RBT_SYS_CHAN_POLL ABI).
[<Literal>]
let PollReadable = 1

[<Literal>]
let PollWritable = 2

[<Literal>]
let PollClosed = 4

[<Literal>]
let PollCapPending = 8

// Endpoint privilege domains.
[<Literal>]
let EndRing0 = 0

[<Literal>]
let EndRing3 = 3

// ============================================================================
// 1. Signal / WaitCell — armed wake flags (spinlock-safe, zero lost wakeups)
// ============================================================================

type WaitCell = {
    mutable Armed: bool
    mutable Signaled: bool
    mutable WaiterPid: int
    mutable Generation: int64
    mutable WakeCount: int64
#if HOST_TEST
    LockObj: obj
    mutable WakeHook: int -> unit
#else
    LockPage: KPtr
#endif
}

let private lockCell (cell: WaitCell) : unit =
#if HOST_TEST
    System.Threading.Monitor.Enter cell.LockObj
#else
    spinLockK cell.LockPage
#endif

let private unlockCell (cell: WaitCell) : unit =
#if HOST_TEST
    System.Threading.Monitor.Exit cell.LockObj
#else
    spinUnlockK cell.LockPage
#endif

#if !HOST_TEST
let private createWaitCellWithLock (lp: KPtr) : WaitCell =
    { Armed = false
      Signaled = false
      WaiterPid = 0
      Generation = 0L
      WakeCount = 0L
      LockPage = lp }
#endif

let createWaitCell () : WaitCell =
#if HOST_TEST
    { Armed = false
      Signaled = false
      WaiterPid = 0
      Generation = 0L
      WakeCount = 0L
      LockObj = obj ()
      WakeHook = fun _ -> () }
#else
    let lp = pageAllocK ()
    if kIsNull lp then failwith "channel: no wait-cell lock"
    kZero lp pageBytes
    createWaitCellWithLock lp
#endif

let freeWaitCell (cell: WaitCell) : unit =
#if HOST_TEST
    ()
#else
    pageFreeK cell.LockPage
#endif

/// Arm a waiter on the cell.
/// Returns false (without arming) if a signal is already pending so callers
/// never sleep past an already-published event (no lost wakeups).
let waitCellArm (cell: WaitCell) (waiterPid: int) : bool =
    lockCell cell
    let armed =
        if cell.Signaled then
            false
        else
            cell.Armed <- true
            cell.WaiterPid <- waiterPid
            true
    unlockCell cell
    armed

/// Disarm a waiter without consuming any pending signal.
let waitCellDisarm (cell: WaitCell) : unit =
    lockCell cell
    cell.Armed <- false
    cell.WaiterPid <- 0
    unlockCell cell

/// Atomically consume and return the pending signal flag, clearing Armed.
let waitCellConsume (cell: WaitCell) : bool =
    lockCell cell
    let was = cell.Signaled
    cell.Signaled <- false
    cell.Armed <- false
    cell.WaiterPid <- 0
    unlockCell cell
    was

/// Publish a signal. If a waiter is armed, wakes it and disarms; always sets
/// Signaled = true so a racing arm() between check and sleep observes it.
let waitCellSignal (cell: WaitCell) : bool =
    lockCell cell
    cell.Signaled <- true
    cell.Generation <- cell.Generation + 1L
    let shouldWake = cell.Armed
    let pid = cell.WaiterPid
    if shouldWake then
        cell.Armed <- false
        cell.WaiterPid <- 0
        cell.WakeCount <- cell.WakeCount + 1L
#if HOST_TEST
    System.Threading.Monitor.PulseAll cell.LockObj
#endif
    unlockCell cell
    if shouldWake && pid > 0 then
#if HOST_TEST
        cell.WakeHook pid
#else
        rtSignalWaiter pid
#endif
    shouldWake

let waitCellPeek (cell: WaitCell) : bool =
    lockCell cell
    let s = cell.Signaled
    unlockCell cell
    s

let waitCellIsArmed (cell: WaitCell) : bool =
    lockCell cell
    let a = cell.Armed
    unlockCell cell
    a

let waitCellGeneration (cell: WaitCell) : int64 =
    lockCell cell
    let g = cell.Generation
    unlockCell cell
    g

/// Signal handle wrapping a WaitCell.
type Signal = WaitCell

let createSignal () : Signal = createWaitCell ()
let signalRaise (s: Signal) : bool = waitCellSignal s
let signalTryWait (s: Signal) : bool = waitCellConsume s
let signalArm (s: Signal) (waiterPid: int) : bool = waitCellArm s waiterPid
let signalDisarm (s: Signal) : unit = waitCellDisarm s
let signalPeek (s: Signal) : bool = waitCellPeek s

// A signal is sticky until consumed, including between a failed transfer
// and registration. One reader and one writer own distinct cells per end.
#if HOST_TEST
let private channelDeadline (us: int) =
    if us < 0 then System.Int64.MaxValue
    else System.Environment.TickCount64 + (int64 us + 999L) / 1000L

let private awaitSignal (cell: WaitCell) (deadline: int64) =
    lockCell cell
    try
        let mutable waiting = true
        while waiting && not cell.Signaled do
            let remaining = deadline - System.Environment.TickCount64
            waiting <- remaining > 0L && System.Threading.Monitor.Wait(cell.LockObj, int (min 2147483647L remaining))
        let ready = cell.Signaled
        cell.Signaled <- false
        ready
    finally
        unlockCell cell
#else
let private channelDeadline (us: int) =
    if us < 0 then deadlineNever else deadlineInUs (int64 us * 1L<us>)

let private awaitSignal (cell: WaitCell) deadline =
    if waitCellArm cell (getMyPid ()) then
        Proc.waitUntil (fun () -> waitCellPeek cell) deadline |> ignore
    waitCellConsume cell
#endif

// ============================================================================
// 2. Power-of-two ByteRing (streaming bytes + lock safety)
// ============================================================================

let private nextPow2 (n: int) : int =
    let mutable p = 1
    while p < n && p < 0x40000000 do
        p <- p <<< 1
    p

let private clampRingSize (bytes: int) : int =
    let raw =
        if bytes <= 0 then DefaultRingBytes
        elif bytes < MinRingBytes then MinRingBytes
        elif bytes > MaxRingBytes then MaxRingBytes
        else bytes
    nextPow2 raw

type ByteRing = {
    Data: byte[]
    Mask: int
    mutable Head: int // total bytes written (wraps mod 2^32 via subtraction)
    mutable Tail: int // total bytes read
#if HOST_TEST
    LockObj: obj
#else
    LockPage: KPtr
#endif
}

#if !HOST_TEST
let private createByteRingWithLock (capacityBytes: int) (lp: KPtr) : ByteRing =
    let cap = clampRingSize capacityBytes
    { Data = Array.zeroCreate<byte> cap
      Mask = cap - 1
      Head = 0
      Tail = 0
      LockPage = lp }
#endif

let createByteRing (capacityBytes: int) : ByteRing =
    let cap = clampRingSize capacityBytes
#if HOST_TEST
    { Data = Array.zeroCreate<byte> cap
      Mask = cap - 1
      Head = 0
      Tail = 0
      LockObj = obj () }
#else
    let lp = pageAllocK ()
    if not (kIsNull lp) then kZero lp pageBytes
    createByteRingWithLock cap lp
#endif

let private lockRing (r: ByteRing) : unit =
#if HOST_TEST
    System.Threading.Monitor.Enter r.LockObj
#else
    if not (kIsNull r.LockPage) then spinLockK r.LockPage
#endif

let private unlockRing (r: ByteRing) : unit =
#if HOST_TEST
    System.Threading.Monitor.Exit r.LockObj
#else
    if not (kIsNull r.LockPage) then spinUnlockK r.LockPage
#endif

let ringCapacity (r: ByteRing) : int = r.Data.Length

let ringUsed (r: ByteRing) : int =
    lockRing r
    let u = r.Head - r.Tail
    unlockRing r
    u

let ringFree (r: ByteRing) : int =
    lockRing r
    let f = r.Data.Length - (r.Head - r.Tail)
    unlockRing r
    f

/// Write up to `count` bytes from `src[srcOff..]`. Returns bytes written.
let ringWrite (r: ByteRing) (src: byte[]) (srcOff: int) (count: int) : int =
    if count <= 0 || srcOff < 0 || srcOff > src.Length - count then 0
    else
        lockRing r
        let cap = r.Data.Length
        let avail = cap - (r.Head - r.Tail)
        let n = if count < avail then count else avail
        if n > 0 then
            let idx = r.Head &&& r.Mask
            let first = cap - idx
            if n <= first then
                Array.blit src srcOff r.Data idx n
            else
                Array.blit src srcOff r.Data idx first
                Array.blit src (srcOff + first) r.Data 0 (n - first)
            r.Head <- r.Head + n
        unlockRing r
        n

/// Write all `count` bytes atomically, or 0 if insufficient free space.
let ringWriteAll (r: ByteRing) (src: byte[]) (srcOff: int) (count: int) : bool =
    if count = 0 then true
    elif count < 0 || srcOff < 0 || srcOff > src.Length - count then false
    else
        lockRing r
        let cap = r.Data.Length
        let avail = cap - (r.Head - r.Tail)
        let ok =
            if count > avail then false
            else
                let idx = r.Head &&& r.Mask
                let first = cap - idx
                if count <= first then
                    Array.blit src srcOff r.Data idx count
                else
                    Array.blit src srcOff r.Data idx first
                    Array.blit src (srcOff + first) r.Data 0 (count - first)
                r.Head <- r.Head + count
                true
        unlockRing r
        ok

/// Read up to `count` bytes into `dst[dstOff..]`. Returns bytes read.
let ringRead (r: ByteRing) (dst: byte[]) (dstOff: int) (count: int) : int =
    if count <= 0 || dstOff < 0 || dstOff > dst.Length - count then 0
    else
        lockRing r
        let cap = r.Data.Length
        let avail = r.Head - r.Tail
        let n = if count < avail then count else avail
        if n > 0 then
            let idx = r.Tail &&& r.Mask
            let first = cap - idx
            if n <= first then
                Array.blit r.Data idx dst dstOff n
            else
                Array.blit r.Data idx dst dstOff first
                Array.blit r.Data 0 dst (dstOff + first) (n - first)
            r.Tail <- r.Tail + n
        unlockRing r
        n

/// Peek up to `count` bytes into `dst[dstOff..]` without advancing Tail.
let ringPeek (r: ByteRing) (dst: byte[]) (dstOff: int) (count: int) : int =
    if count <= 0 || dstOff < 0 || dstOff > dst.Length - count then 0
    else
        lockRing r
        let cap = r.Data.Length
        let avail = r.Head - r.Tail
        let n = if count < avail then count else avail
        if n > 0 then
            let idx = r.Tail &&& r.Mask
            let first = cap - idx
            if n <= first then
                Array.blit r.Data idx dst dstOff n
            else
                Array.blit r.Data idx dst dstOff first
                Array.blit r.Data 0 dst (dstOff + first) (n - first)
        unlockRing r
        n

let private wrRingU32LE (data: byte[]) (mask: int) (head: int) (v: uint32) : unit =
    data.[head &&& mask] <- byte (v &&& 0xFFu)
    data.[(head + 1) &&& mask] <- byte ((v >>> 8) &&& 0xFFu)
    data.[(head + 2) &&& mask] <- byte ((v >>> 16) &&& 0xFFu)
    data.[(head + 3) &&& mask] <- byte ((v >>> 24) &&& 0xFFu)

let private rdRingU32LE (data: byte[]) (mask: int) (tail: int) : uint32 =
    uint32 data.[tail &&& mask]
    ||| (uint32 data.[(tail + 1) &&& mask] <<< 8)
    ||| (uint32 data.[(tail + 2) &&& mask] <<< 16)
    ||| (uint32 data.[(tail + 3) &&& mask] <<< 24)

/// Write a 16-byte CHN1 header + optional prefix header + payload slice directly
/// into `r.Data` under one lock. Zero temporary concatenation allocations or extra blits.
let private ringWriteFrameParts
    (r: ByteRing)
    (tag: uint32)
    (flags: uint32)
    (hdr: byte[])
    (hdrLen: int)
    (src: byte[])
    (srcOff: int)
    (chunkLen: int)
    : bool =
    if hdrLen < 0 || (hdrLen > 0 && hdrLen > hdr.Length) ||
       chunkLen < 0 || (chunkLen > 0 && (srcOff < 0 || srcOff > src.Length - chunkLen)) then false
    else
        let payloadLen = hdrLen + chunkLen
        let needed = FrameHeaderBytes + payloadLen
        lockRing r
        let cap = r.Data.Length
        let avail = cap - (r.Head - r.Tail)
        let ok =
            if needed > avail then false
            else
                let h = r.Head
                let mask = r.Mask
                wrRingU32LE r.Data mask h FrameMagic
                wrRingU32LE r.Data mask (h + 4) tag
                wrRingU32LE r.Data mask (h + 8) (uint32 payloadLen)
                wrRingU32LE r.Data mask (h + 12) flags
                let mutable wPos = h + FrameHeaderBytes
                if hdrLen > 0 then
                    let pIdx = wPos &&& mask
                    let first = cap - pIdx
                    if hdrLen <= first then
                        Array.blit hdr 0 r.Data pIdx hdrLen
                    else
                        Array.blit hdr 0 r.Data pIdx first
                        Array.blit hdr first r.Data 0 (hdrLen - first)
                    wPos <- wPos + hdrLen
                if chunkLen > 0 then
                    let pIdx = wPos &&& mask
                    let first = cap - pIdx
                    if chunkLen <= first then
                        Array.blit src srcOff r.Data pIdx chunkLen
                    else
                        Array.blit src srcOff r.Data pIdx first
                        Array.blit src (srcOff + first) r.Data 0 (chunkLen - first)
                r.Head <- h + needed
                true
        unlockRing r
        ok

/// Write a 16-byte CHN1 header + payload directly into `r.Data` under one lock.
/// Zero temporary `hdr` or `combined` allocations; ONE payload blit total.
let private ringWriteFrame (r: ByteRing) (tag: uint32) (flags: uint32) (src: byte[]) (srcOff: int) (chunkLen: int) : bool =
    ringWriteFrameParts r tag flags [||] 0 src srcOff chunkLen

/// Atomically peek, validate, and pop one CHN1 frame directly from `r.Data` under one lock.
/// Zero temporary `hdr` allocation; ONE payload blit directly into the final chunk array.
/// Returns: Ok None (incomplete), Ok (Some (tag, flags, data)), or Error msg.
let private ringTryReadFrame (r: ByteRing) : Result<(uint32 * uint32 * byte[]) option, string> =
    lockRing r
    let cap = r.Data.Length
    let avail = r.Head - r.Tail
    let res =
        if avail < FrameHeaderBytes then
            Ok None
        else
            let t = r.Tail
            let mask = r.Mask
            let magic = rdRingU32LE r.Data mask t
            let tag = rdRingU32LE r.Data mask (t + 4)
            let chunkLenU = rdRingU32LE r.Data mask (t + 8)
            let flags = rdRingU32LE r.Data mask (t + 12)
            if magic <> FrameMagic then
                Error "CHN1 bad frame magic"
            elif int chunkLenU < 0 || chunkLenU > uint32 cap then
                Error "CHN1 invalid chunk length"
            else
                let chunkLen = int chunkLenU
                let needed = FrameHeaderBytes + chunkLen
                if avail < needed then
                    Ok None
                else
                    let data = if chunkLen > 0 then Array.zeroCreate<byte> chunkLen else [||]
                    if chunkLen > 0 then
                        let pIdx = (t + FrameHeaderBytes) &&& mask
                        let first = cap - pIdx
                        if chunkLen <= first then
                            Array.blit r.Data pIdx data 0 chunkLen
                        else
                            Array.blit r.Data pIdx data 0 first
                            Array.blit r.Data 0 data first (chunkLen - first)
                    r.Tail <- t + needed
                    Ok (Some (tag, flags, data))
    unlockRing r
    res

let private wrU32LE (buf: byte[]) (off: int) (v: uint32) : unit =
    buf.[off]     <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private rdU32LE (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

// ============================================================================
// 3. Kernel sidecar capability-attach queue (strictly ring-0 memory)
// ============================================================================

#if HOST_TEST
type SidecarCap =
    | NoCap
    | TokenCap of int * int64
    | ChanHandleCap of int64
    | ShmCap of Shm.ShmCap
#else
type SidecarCap =
    | NoCap
    | RpcValueCap of CapRpc.Value
    | FrozenBufCap of FrozenBuf
    | ChanHandleCap of int64
    | ShmCap of Shm.ShmCap
#endif

let private releaseSidecarCap (cap: SidecarCap) : unit =
    match cap with
    | ShmCap sc -> Shm.release sc
#if !HOST_TEST
    | FrozenBufCap fb when fb <> noFrozenBuf -> bufFrozenRelease fb
#endif
    | _ -> ()

type CapQueue = {
    Slots: SidecarCap[]
    mutable Head: int
    mutable Tail: int
#if HOST_TEST
    LockObj: obj
#else
    LockPage: KPtr
#endif
}

#if !HOST_TEST
let private createCapQueueWithLock (capacity: int) (lp: KPtr) : CapQueue =
    let cap = nextPow2 (if capacity < 4 then 4 else capacity)
    { Slots = Array.create cap NoCap
      Head = 0
      Tail = 0
      LockPage = lp }
#endif

let createCapQueue (capacity: int) : CapQueue =
    let cap = nextPow2 (if capacity < 4 then 4 else capacity)
#if HOST_TEST
    { Slots = Array.create cap NoCap
      Head = 0
      Tail = 0
      LockObj = obj () }
#else
    let lp = pageAllocK ()
    if not (kIsNull lp) then kZero lp pageBytes
    createCapQueueWithLock cap lp
#endif

let private lockCapQ (q: CapQueue) : unit =
#if HOST_TEST
    System.Threading.Monitor.Enter q.LockObj
#else
    if not (kIsNull q.LockPage) then spinLockK q.LockPage
#endif

let private unlockCapQ (q: CapQueue) : unit =
#if HOST_TEST
    System.Threading.Monitor.Exit q.LockObj
#else
    if not (kIsNull q.LockPage) then spinUnlockK q.LockPage
#endif

let capQueueCount (q: CapQueue) : int =
    lockCapQ q
    let c = q.Head - q.Tail
    unlockCapQ q
    c

let capQueueTryPush (q: CapQueue) (cap: SidecarCap) : bool =
    lockCapQ q
    let len = q.Slots.Length
    let ok =
        if q.Head - q.Tail >= len then false
        else
            let mask = len - 1
            q.Slots.[q.Head &&& mask] <- cap
            q.Head <- q.Head + 1
            true
    unlockCapQ q
    ok

let capQueueTryRollback (q: CapQueue) : bool =
    lockCapQ q
    let ok =
        if q.Head = q.Tail then false
        else
            let mask = q.Slots.Length - 1
            q.Head <- q.Head - 1
            q.Slots.[q.Head &&& mask] <- NoCap
            true
    unlockCapQ q
    ok

let capQueueTryPop (q: CapQueue) : SidecarCap option =
    lockCapQ q
    let res =
        if q.Head = q.Tail then None
        else
            let mask = q.Slots.Length - 1
            let idx = q.Tail &&& mask
            let item = q.Slots.[idx]
            q.Slots.[idx] <- NoCap
            q.Tail <- q.Tail + 1
            Some item
    unlockCapQ q
    res

let capQueueDrain (q: CapQueue) : unit =
    let mutable more = true
    while more do
        match capQueueTryPop q with
        | None -> more <- false
        | Some item -> releaseSidecarCap item

// ============================================================================
// 4. Unified Bidirectional Channel (0<->0, 0<->3, 3<->0, 3<->3)
// ============================================================================

type FrameAssembler = {
    mutable Active: bool
    mutable Tag: uint32
    mutable HasCap: bool
    mutable TotalBytes: int
    Chunks: ResizeArray<byte[]>
    MaxMessageBytes: int
}

let createAssembler (maxMessageBytes: int) : FrameAssembler =
    { Active = false
      Tag = 0u
      HasCap = false
      TotalBytes = 0
      Chunks = ResizeArray<byte[]>()
      MaxMessageBytes = if maxMessageBytes > 0 then maxMessageBytes else DefaultMaxMessageBytes }

let private resetAssembler (a: FrameAssembler) : unit =
    a.Active <- false
    a.Tag <- 0u
    a.HasCap <- false
    a.TotalBytes <- 0
    a.Chunks.Clear()

/// Single 4 KiB lock page per channel pair (8 cache-line-isolated spinlocks at
/// 64-byte strides: 32 KiB -> 4 KiB per pair!), freed at most once.
type ChanLocks = {
    mutable Disposed: bool
#if !HOST_TEST
    LockPage: KPtr
#endif
}

let private disposeLocks (locks: ChanLocks) : unit =
    if not locks.Disposed then
        locks.Disposed <- true
#if !HOST_TEST
        if not (kIsNull locks.LockPage) then pageFreeK locks.LockPage
#endif

type ChanCore = {
    Locks: ChanLocks
    Id: int64
    KindA: int
    KindB: int
    AtoB: ByteRing
    BtoA: ByteRing
    CapsAtoB: CapQueue
    CapsBtoA: CapQueue
    SigForB: WaitCell // raised when A writes or closes; B waits here
    SigForA: WaitCell // raised when B writes or closes; A waits here
    SigSpaceForA: WaitCell // raised when B reads; A waits here
    SigSpaceForB: WaitCell // raised when A reads; B waits here
    mutable ClosedA: bool
    mutable ClosedB: bool
    MaxMessageBytes: int
    FrameChunkBytes: int
}

type ChanEnd = {
    Core: ChanCore
    IsB: bool
    Kind: int
    EndId: int64
    mutable Closed: bool
    Asm: FrameAssembler
    mutable ReadyFrames: ResizeArray<uint32 * byte[] * SidecarCap>
#if HOST_TEST
    SendLockObj: obj
    RecvLockObj: obj
#else
    SendLockPage: KPtr
    RecvLockPage: KPtr
    /// Optional RingLink host end backing this channel for zero-syscall Ring-3 IPC.
    /// Small messages (<= RingLink.maxData, no ShmCap) flow straight through the
    /// 35-page SPSC shared ring with zero kernel-channel syscalls.
    mutable RingEnd: RingLink.End option
#endif
}

let private acquireEndSend (ch: ChanEnd) : unit =
#if HOST_TEST
    System.Threading.Monitor.Enter ch.SendLockObj
#else
    if not (kIsNull ch.SendLockPage) then
        while kXchg64 ch.SendLockPage 0<bytes> 1L <> 0L do yield_ ()
#endif

let private releaseEndSend (ch: ChanEnd) : unit =
#if HOST_TEST
    System.Threading.Monitor.Exit ch.SendLockObj
#else
    if not (kIsNull ch.SendLockPage) then kXchg64 ch.SendLockPage 0<bytes> 0L |> ignore
#endif

let private acquireEndRecv (ch: ChanEnd) : unit =
#if HOST_TEST
    System.Threading.Monitor.Enter ch.RecvLockObj
#else
    if not (kIsNull ch.RecvLockPage) then
        while kXchg64 ch.RecvLockPage 0<bytes> 1L <> 0L do yield_ ()
#endif

let private releaseEndRecv (ch: ChanEnd) : unit =
#if HOST_TEST
    System.Threading.Monitor.Exit ch.RecvLockObj
#else
    if not (kIsNull ch.RecvLockPage) then kXchg64 ch.RecvLockPage 0<bytes> 0L |> ignore
#endif

let mutable private nextChanId = 1L

let createPair (kindA: int) (kindB: int) (ringBytes: int) (capSlots: int) : ChanEnd * ChanEnd =
    let cid = nextChanId
    nextChanId <- nextChanId + 1L
    let actualRing = clampRingSize ringBytes
    let maxChunk =
        let quarter = actualRing / 4
        if quarter < DefaultFrameChunk then
            let half = actualRing - FrameHeaderBytes
            if half < 64 then 64 else min half DefaultFrameChunk
        else
            DefaultFrameChunk
#if HOST_TEST
    let aToB = createByteRing actualRing
    let bToA = createByteRing actualRing
    let capsAtoB = createCapQueue capSlots
    let capsBtoA = createCapQueue capSlots
    let sigForB = createWaitCell ()
    let sigForA = createWaitCell ()
    let sigSpaceForA = createWaitCell ()
    let sigSpaceForB = createWaitCell ()
    let locks : ChanLocks = { Disposed = false }
#else
    // Pack all 12 spinlocks onto 12 distinct 64-byte cache lines inside ONE 4 KiB page.
    let lp = pageAllocK ()
    if kIsNull lp then failwith "channel: no pair lock page"
    kZero lp pageBytes
    let aToB = createByteRingWithLock actualRing lp
    let bToA = createByteRingWithLock actualRing (kAdd lp 64<bytes>)
    let capsAtoB = createCapQueueWithLock capSlots (kAdd lp 128<bytes>)
    let capsBtoA = createCapQueueWithLock capSlots (kAdd lp 192<bytes>)
    let sigForB = createWaitCellWithLock (kAdd lp 256<bytes>)
    let sigForA = createWaitCellWithLock (kAdd lp 320<bytes>)
    let sigSpaceForA = createWaitCellWithLock (kAdd lp 384<bytes>)
    let sigSpaceForB = createWaitCellWithLock (kAdd lp 448<bytes>)
    let sendLockA = kAdd lp 512<bytes>
    let recvLockA = kAdd lp 576<bytes>
    let sendLockB = kAdd lp 640<bytes>
    let recvLockB = kAdd lp 704<bytes>
    let locks : ChanLocks = { Disposed = false; LockPage = lp }
#endif
    let core =
        { Locks = locks
          Id = cid
          KindA = kindA
          KindB = kindB
          AtoB = aToB
          BtoA = bToA
          CapsAtoB = capsAtoB
          CapsBtoA = capsBtoA
          SigForB = sigForB
          SigForA = sigForA
          SigSpaceForA = sigSpaceForA
          SigSpaceForB = sigSpaceForB
          ClosedA = false
          ClosedB = false
          MaxMessageBytes = DefaultMaxMessageBytes
          FrameChunkBytes = maxChunk }
    let endA =
        { Core = core
          IsB = false
          Kind = kindA
          EndId = cid * 2L
          Closed = false
          Asm = createAssembler DefaultMaxMessageBytes
          ReadyFrames = ResizeArray<uint32 * byte[] * SidecarCap>()
#if HOST_TEST
          SendLockObj = obj ()
          RecvLockObj = obj ()
#else
          SendLockPage = sendLockA
          RecvLockPage = recvLockA
          RingEnd = None
#endif
        }
    let endB =
        { Core = core
          IsB = true
          Kind = kindB
          EndId = cid * 2L + 1L
          Closed = false
          Asm = createAssembler DefaultMaxMessageBytes
          ReadyFrames = ResizeArray<uint32 * byte[] * SidecarCap>()
#if HOST_TEST
          SendLockObj = obj ()
          RecvLockObj = obj ()
#else
          SendLockPage = sendLockB
          RecvLockPage = recvLockB
          RingEnd = None
#endif
        }
    (endA, endB)

#if !HOST_TEST
/// Attach a host-side RingLink.End so messages <= RingLink.maxData flow directly
/// over the 35-page zero-syscall SPSC ring instead of trapping per-call via ByteRing.
let attachRing (ch: ChanEnd) (ring: RingLink.End) : unit =
    ch.RingEnd <- Some ring

/// Detach any RingLink.End from `ch` without closing it (caller owns RingLink.close).
let detachRing (ch: ChanEnd) : unit =
    ch.RingEnd <- None

let tryRingEnd (ch: ChanEnd) : RingLink.End option =
    ch.RingEnd

let hasRing (ch: ChanEnd) : bool =
    ch.RingEnd.IsSome
#endif

let private txRing (ch: ChanEnd) : ByteRing = if ch.IsB then ch.Core.BtoA else ch.Core.AtoB
let private rxRing (ch: ChanEnd) : ByteRing = if ch.IsB then ch.Core.AtoB else ch.Core.BtoA
let private txCaps (ch: ChanEnd) : CapQueue = if ch.IsB then ch.Core.CapsBtoA else ch.Core.CapsAtoB
let private rxCaps (ch: ChanEnd) : CapQueue = if ch.IsB then ch.Core.CapsAtoB else ch.Core.CapsBtoA
let private peerRxSig (ch: ChanEnd) : WaitCell = if ch.IsB then ch.Core.SigForA else ch.Core.SigForB
let private myRxSig (ch: ChanEnd) : WaitCell = if ch.IsB then ch.Core.SigForB else ch.Core.SigForA
let private peerSpaceSig (ch: ChanEnd) : WaitCell = if ch.IsB then ch.Core.SigSpaceForA else ch.Core.SigSpaceForB
let private mySpaceSig (ch: ChanEnd) : WaitCell = if ch.IsB then ch.Core.SigSpaceForB else ch.Core.SigSpaceForA
let private isPeerClosed (ch: ChanEnd) : bool = if ch.IsB then ch.Core.ClosedA else ch.Core.ClosedB

let private discardReadyFrames (ch: ChanEnd) : unit =
    let mutable i = 0
    while i < ch.ReadyFrames.Count do
        let (_, _, cap) = ch.ReadyFrames.[i]
        releaseSidecarCap cap
        i <- i + 1
    ch.ReadyFrames.Clear()

/// Release everything queued toward `ch`, which must never receive again.
let private discardInbound (ch: ChanEnd) : unit =
    if not ch.Core.Locks.Disposed then
        discardReadyFrames ch
        resetAssembler ch.Asm
        capQueueDrain (rxCaps ch)

let closeEnd (ch: ChanEnd) : unit =
    if not ch.Closed then
        ch.Closed <- true
        if ch.IsB then ch.Core.ClosedB <- true else ch.Core.ClosedA <- true
        discardReadyFrames ch
        waitCellSignal (myRxSig ch) |> ignore
        waitCellSignal (mySpaceSig ch) |> ignore
        waitCellSignal (peerRxSig ch) |> ignore
        waitCellSignal (peerSpaceSig ch) |> ignore
        if ch.Core.ClosedA && ch.Core.ClosedB then
            capQueueDrain ch.Core.CapsAtoB
            capQueueDrain ch.Core.CapsBtoA

/// Final cleanup of an exclusively owned pair: close both ends, discard queued
/// sidecars and free the raw lock pages. Idempotent, and valid on closed ends.
/// The caller guarantees quiescence: no thread is in, or waiting on, either end.
/// Ends of different pairs are only closed, since their peers may be in use.
let disposePair (a: ChanEnd) (b: ChanEnd) : unit =
    closeEnd a
    closeEnd b
    if a.Core.Id = b.Core.Id && a.IsB <> b.IsB then
        discardInbound a
        discardInbound b
        disposeLocks a.Core.Locks

// --- Streaming byte transport ---

let writeStream (ch: ChanEnd) (src: byte[]) (srcOff: int) (count: int) : Result<int, string> =
    if ch.Closed || isPeerClosed ch then Error "channel closed"
    else
        let n = ringWrite (txRing ch) src srcOff count
        if n > 0 then waitCellSignal (peerRxSig ch) |> ignore
        Ok n

let readStream (ch: ChanEnd) (dst: byte[]) (dstOff: int) (count: int) : Result<int, string> =
    if ch.Core.Locks.Disposed then Error "channel closed"
    else
        let n = ringRead (rxRing ch) dst dstOff count
        if n > 0 then
            waitCellSignal (peerSpaceSig ch) |> ignore
            Ok n
        elif isPeerClosed ch then Error "channel closed"
        else Ok 0

// --- Multi-frame chunked transport (arbitrary message sizes) ---

let private writeOneFrame (ch: ChanEnd) (tag: uint32) (flags: uint32) (src: byte[]) (srcOff: int) (chunkLen: int) : Result<bool, string> =
    let r = txRing ch
    let needed = FrameHeaderBytes + chunkLen
    if needed > ringCapacity r then Error "frame exceeds ring capacity"
    else
        if ringWriteFrame r tag flags src srcOff chunkLen then
            waitCellSignal (peerRxSig ch) |> ignore
            Ok true
        else
            Ok false

let private writeOneFrameParts (ch: ChanEnd) (tag: uint32) (flags: uint32) (hdr: byte[]) (hdrLen: int) (src: byte[]) (srcOff: int) (chunkLen: int) : Result<bool, string> =
    let r = txRing ch
    let needed = FrameHeaderBytes + hdrLen + chunkLen
    if needed > ringCapacity r then Error "frame exceeds ring capacity"
    else
        if ringWriteFrameParts r tag flags hdr hdrLen src srcOff chunkLen then
            waitCellSignal (peerRxSig ch) |> ignore
            Ok true
        else
            Ok false

/// Send a message of arbitrary length (chunked into CHN1 frames automatically)
/// with an optional capability pushed strictly into the kernel sidecar queue.
/// When a RingLink is attached and the frame fits in a single SPSC slot (<= 4080 B)
/// with no sidecar cap, sends directly over RingLink (zero ByteRing copy, zero guest syscall).
let sendFramedWithCap (ch: ChanEnd) (tag: uint32) (payload: byte[]) (cap: SidecarCap) : Result<int, string> =
    if ch.Closed || isPeerClosed ch then Error "channel closed"
    elif payload.Length > ch.Core.MaxMessageBytes then Error "message exceeds MaxMessageBytes"
    else
        acquireEndSend ch
        let res =
            if ch.Closed || isPeerClosed ch then Error "channel closed"
            else
                let hasCap = match cap with NoCap -> false | _ -> true
#if !HOST_TEST
                let mutable ringHandled = false
                let mutable ringRes : Result<int, string> = Ok 0
                match ch.RingEnd with
                | Some ring when not hasCap && payload.Length <= RingLink.maxData ->
                    let sent = RingLink.trySend ring tag payload
                    if sent >= 0 then
                        ringHandled <- true
                        ringRes <- Ok payload.Length
                    elif sent = -32 then
                        ringHandled <- true
                        ringRes <- Error "channel closed"
                    elif sent = -71 then
                        ringHandled <- true
                        ringRes <- Error "ring link protocol error"
                    // On -11 (ring temporarily full), fall through to ByteRing so a single-thread host never stalls.
                | _ -> ()
                if ringHandled then ringRes
                else
#endif
                if hasCap && not (capQueueTryPush (txCaps ch) cap) then
                    Error "sidecar cap queue full"
                else
                    let total = payload.Length
                    let maxChunk = ch.Core.FrameChunkBytes
                    let mutable off = 0
                    let mutable first = true
                    let mutable err = ""
                    let mutable stop = false
                    while not stop && err = "" do
                        let rem = total - off
                        let chunkLen = if rem < maxChunk then rem else maxChunk
                        let isLast = off + chunkLen >= total
                        let mutable flags = 0u
                        if first then flags <- flags ||| FlagFirst
                        if isLast then flags <- flags ||| FlagLast else flags <- flags ||| FlagMore
                        if first && hasCap then flags <- flags ||| FlagHasCap
                        let mutable pushed = false
                        let deadline = channelDeadline 30000000
                        while not pushed && err = "" do
                            if ch.Closed || isPeerClosed ch then
                                err <- "channel closed"
                            else
                                match writeOneFrame ch tag flags payload off chunkLen with
                                | Error e -> err <- e
                                | Ok true -> pushed <- true
                                | Ok false ->
                                    if not (awaitSignal (mySpaceSig ch) deadline) then
                                        err <- "channel send backpressure timeout"
                        if err = "" then
                            off <- off + chunkLen
                            first <- false
                            if isLast then stop <- true
                    if err <> "" then
                        if hasCap && off = 0 then
                            capQueueTryRollback (txCaps ch) |> ignore
                        Error err
                    else
                        Ok total
        releaseEndSend ch
        res

/// Send a framed message composed of a prefix header `hdr.[0..hdrLen-1]` and body
/// `body.[bodyOff..bodyOff+bodyLen-1]` directly into the ring without allocating
/// or blitting an intermediate combined byte[].
let sendFramedWithHeader
    (ch: ChanEnd)
    (tag: uint32)
    (hdr: byte[])
    (hdrLen: int)
    (body: byte[])
    (bodyOff: int)
    (bodyLen: int)
    (cap: SidecarCap)
    : Result<int, string> =
    let total = hdrLen + bodyLen
    if hdrLen < 0 || bodyLen < 0 || hdrLen > hdr.Length || bodyOff < 0 || bodyOff > body.Length - bodyLen then
        Error "invalid header/body slice"
    elif ch.Closed || isPeerClosed ch then Error "channel closed"
    elif total > ch.Core.MaxMessageBytes then Error "message exceeds MaxMessageBytes"
    elif total <= ch.Core.FrameChunkBytes then
        acquireEndSend ch
        let res =
            if ch.Closed || isPeerClosed ch then Error "channel closed"
            else
                let hasCap = match cap with NoCap -> false | _ -> true
                if hasCap && not (capQueueTryPush (txCaps ch) cap) then
                    Error "sidecar cap queue full"
                else
                    let flags = FlagFirst ||| FlagLast ||| (if hasCap then FlagHasCap else 0u)
                    let mutable pushed = false
                    let mutable err = ""
                    let deadline = channelDeadline 30000000
                    while not pushed && err = "" do
                        if ch.Closed || isPeerClosed ch then
                            err <- "channel closed"
                        else
                            match writeOneFrameParts ch tag flags hdr hdrLen body bodyOff bodyLen with
                            | Error e -> err <- e
                            | Ok true -> pushed <- true
                            | Ok false ->
                                if not (awaitSignal (mySpaceSig ch) deadline) then
                                    err <- "channel send backpressure timeout"
                    if err <> "" then
                        if hasCap then capQueueTryRollback (txCaps ch) |> ignore
                        Error err
                    else
                        Ok total
        releaseEndSend ch
        res
    else
        // Multi-frame fallback: coalesce only when exceeding a single CHN1 chunk.
        let combined = Array.zeroCreate<byte> total
        if hdrLen > 0 then Array.blit hdr 0 combined 0 hdrLen
        if bodyLen > 0 then Array.blit body bodyOff combined hdrLen bodyLen
        sendFramedWithCap ch tag combined cap

let sendFramed (ch: ChanEnd) (tag: uint32) (payload: byte[]) : Result<int, string> =
    sendFramedWithCap ch tag payload NoCap

let private assembleChunks (chunks: ResizeArray<byte[]>) (total: int) : byte[] =
    if total <= 0 then [||]
    elif chunks.Count = 1 && chunks.[0].Length = total then chunks.[0]
    else
        let out = Array.zeroCreate<byte> total
        let mutable off = 0
        let mutable i = 0
        while i < chunks.Count do
            let c = chunks.[i]
            Array.blit c 0 out off c.Length
            off <- off + c.Length
            i <- i + 1
        out

/// Drain one or more complete CHN1 frames from the receive ring into ReadyFrames.
let private pumpRecvFrames (ch: ChanEnd) : Result<unit, string> =
    let r = rxRing ch
    let mutable err = if ch.Core.Locks.Disposed then "channel closed" else ""
    let mutable keepGoing = true
    while keepGoing && err = "" do
        match ringTryReadFrame r with
        | Error e -> err <- e
        | Ok None -> keepGoing <- false
        | Ok (Some (tag, flags, data)) ->
            waitCellSignal (peerSpaceSig ch) |> ignore
            let chunkLen = data.Length
            let isFirst = (flags &&& FlagFirst) <> 0u
            let isLast = (flags &&& FlagLast) <> 0u
            let hasCap = (flags &&& FlagHasCap) <> 0u
            if isFirst && isLast then
                if ch.Asm.Active then
                    err <- "CHN1 unexpected FlagFirst mid-message"
                elif chunkLen > ch.Asm.MaxMessageBytes then
                    err <- "CHN1 message exceeds MaxMessageBytes"
                else
                    // Single-chunk fast path: deliver `data` directly with ZERO reassembly copy!
                    let cap =
                        if hasCap then
                            match capQueueTryPop (rxCaps ch) with
                            | Some c -> c
                            | None -> NoCap
                        else NoCap
                    ch.ReadyFrames.Add (tag, data, cap)
            else
                if isFirst then
                    if ch.Asm.Active then
                        err <- "CHN1 unexpected FlagFirst mid-message"
                    else
                        ch.Asm.Active <- true
                        ch.Asm.Tag <- tag
                        ch.Asm.HasCap <- hasCap
                        ch.Asm.TotalBytes <- 0
                        ch.Asm.Chunks.Clear()
                elif not ch.Asm.Active then
                    err <- "CHN1 continuation without FlagFirst"
                elif tag <> ch.Asm.Tag then
                    err <- "CHN1 tag mismatch across continuation"
                if err = "" then
                    let newTotal = int64 ch.Asm.TotalBytes + int64 chunkLen
                    if newTotal > int64 ch.Asm.MaxMessageBytes then
                        resetAssembler ch.Asm
                        err <- "CHN1 message exceeds MaxMessageBytes"
                    else
                        if chunkLen > 0 then ch.Asm.Chunks.Add data
                        ch.Asm.TotalBytes <- int newTotal
                        if isLast then
                            let full = assembleChunks ch.Asm.Chunks ch.Asm.TotalBytes
                            let fTag = ch.Asm.Tag
                            let cap =
                                if ch.Asm.HasCap then
                                    match capQueueTryPop (rxCaps ch) with
                                    | Some c -> c
                                    | None -> NoCap
                                else NoCap
                            resetAssembler ch.Asm
                            ch.ReadyFrames.Add (fTag, full, cap)
    if err <> "" then Error err else Ok ()

/// Non-blocking receive of a complete reassembled message + optional sidecar cap.
let tryRecvFramedWithCap (ch: ChanEnd) : Result<(uint32 * byte[] * SidecarCap) option, string> =
    acquireEndRecv ch
    let res =
#if !HOST_TEST
        let mutable ringGot : Result<(uint32 * byte[] * SidecarCap) option, string> option = None
        match ch.RingEnd with
        | Some ring ->
            match RingLink.tryRecv ring with
            | Ok (Some (tag, payload)) ->
                ringGot <- Some (Ok (Some (tag, payload, NoCap)))
            | Ok None -> ()
            | Error _ -> () // drain any queued ByteRing frames before reporting closed
        | None -> ()
        match ringGot with
        | Some hit -> hit
        | None ->
#endif
        if ch.ReadyFrames.Count > 0 then
            let item = ch.ReadyFrames.[0]
            ch.ReadyFrames.RemoveAt 0
            Ok (Some item)
        else
            match pumpRecvFrames ch with
            | Error e -> Error e
            | Ok () ->
                if ch.ReadyFrames.Count > 0 then
                    let item = ch.ReadyFrames.[0]
                    ch.ReadyFrames.RemoveAt 0
                    Ok (Some item)
                elif ch.Closed || (isPeerClosed ch && ringUsed (rxRing ch) = 0) then
                    Error "channel closed"
                else
                    Ok None
    releaseEndRecv ch
    res

let tryRecvFramed (ch: ChanEnd) : Result<(uint32 * byte[]) option, string> =
    match tryRecvFramedWithCap ch with
    | Error e -> Error e
    | Ok None -> Ok None
    | Ok (Some (tag, data, cap)) ->
        releaseSidecarCap cap
        Ok (Some (tag, data))

/// Peek the next ready frame without dequeuing it (useful for short-buffer retry).
let tryPeekFramedLen (ch: ChanEnd) : Result<(uint32 * int) option, string> =
    if ch.ReadyFrames.Count > 0 then
        let (tag, data, _) = ch.ReadyFrames.[0]
        Ok (Some (tag, data.Length))
    else
        match pumpRecvFrames ch with
        | Error e -> Error e
        | Ok () ->
            if ch.ReadyFrames.Count > 0 then
                let (tag, data, _) = ch.ReadyFrames.[0]
                Ok (Some (tag, data.Length))
            else Ok None

let recvFramedWithCap (ch: ChanEnd) (timeoutUs: int) : Result<(uint32 * byte[] * SidecarCap) option, string> =
    let deadline = channelDeadline (if timeoutUs = 0 then 200000 else timeoutUs)
    let mutable result : Result<(uint32 * byte[] * SidecarCap) option, string> = Ok None
    let mutable doneLoop = false
    while not doneLoop do
        match tryRecvFramedWithCap ch with
        | Error e ->
            result <- Error e
            doneLoop <- true
        | Ok (Some item) ->
            result <- Ok (Some item)
            doneLoop <- true
        | Ok None ->
            doneLoop <- not (awaitSignal (myRxSig ch) deadline)
    result

let poll (ch: ChanEnd) : int =
    if ch.Core.Locks.Disposed then PollClosed
    else
        let mutable mask = 0
#if !HOST_TEST
        match ch.RingEnd with
        | Some ring ->
            let rr = RingLink.ready ring 3
            if rr > 0 then
                if (rr &&& 1) <> 0 then mask <- mask ||| PollReadable
                if (rr &&& 2) <> 0 then mask <- mask ||| PollWritable
            elif rr = -32 then
                mask <- mask ||| PollClosed
        | None -> ()
#endif
        if ch.ReadyFrames.Count > 0 || ringUsed (rxRing ch) >= FrameHeaderBytes then
            mask <- mask ||| PollReadable
        if ringFree (txRing ch) >= FrameHeaderBytes + 64 then
            mask <- mask ||| PollWritable
        if ch.Closed || isPeerClosed ch then
            mask <- mask ||| PollClosed
        if capQueueCount (rxCaps ch) > 0 then
            mask <- mask ||| PollCapPending
        mask

// ============================================================================
// 5. Kernel handle table for RBT_SYS_CHAN_{CREATE,SEND,RECV,POLL}
// ============================================================================

type private HandleEntry = {
    mutable End: ChanEnd option
    mutable OwnerId: int64
    /// Set only when this owner was given both ends (createHandlePair). Outlives
    /// closeHandle so owner teardown can still free the pages.
    mutable PairLocks: ChanLocks option
}

let private handleTable = ResizeArray<HandleEntry>()

let private addEntry (ownerId: int64) (ch: ChanEnd) (pairLocks: ChanLocks option) : int64 =
    handleTable.Add { End = Some ch; OwnerId = ownerId; PairLocks = pairLocks }
    int64 handleTable.Count

let registerHandle (ownerId: int64) (ch: ChanEnd) : int64 =
    addEntry ownerId ch None

let private findEntry (handle: int64) : HandleEntry option =
    // Bound the full int64 before narrowing: high bits must not alias an entry.
    if handle <= 0L || handle > int64 handleTable.Count then None
    else Some handleTable.[int (handle - 1L)]

let createHandlePair (ownerId: int64) (kindA: int) (kindB: int) (ringBytes: int) : struct (int64 * int64) =
    let (endA, endB) = createPair kindA kindB ringBytes DefaultCapQueueSlots
    let ha = addEntry ownerId endA (Some endA.Core.Locks)
    let hb = addEntry ownerId endB (Some endB.Core.Locks)
    struct (ha, hb)

let lookupHandle (ownerId: int64) (handle: int64) : ChanEnd option =
    match findEntry handle with
    | Some e when e.OwnerId = ownerId -> e.End
    | _ -> None

let closeHandle (ownerId: int64) (handle: int64) : bool =
    match findEntry handle with
    | Some e when e.OwnerId = ownerId ->
        match e.End with
        | Some ch ->
            closeEnd ch
            e.End <- None
            true
        | None -> false
    | _ -> false

/// Close every handle of `ownerId`, discard grants queued toward them, and free
/// the lock pages of pairs from createHandlePair, even if already closed.
/// Call only once the owner is quiescent (no running or waiting threads).
/// Ends added with registerHandle are closed but their pages are kept, because
/// the peer may still be in use elsewhere.
let closeAllForOwner (ownerId: int64) : unit =
    let mutable i = 0
    while i < handleTable.Count do
        let e = handleTable.[i]
        if e.OwnerId = ownerId then
            match e.End with
            | Some ch ->
                e.End <- None
                closeEnd ch
                discardInbound ch
            | None -> ()
        i <- i + 1
    // Free only after every end is closed: closing one end signals its peer.
    i <- 0
    while i < handleTable.Count do
        let e = handleTable.[i]
        if e.OwnerId = ownerId then
            match e.PairLocks with
            | Some locks ->
                e.PairLocks <- None
                disposeLocks locks
            | None -> ()
        i <- i + 1

// ============================================================================
// 6. CapRpc transport adapter (available in kernel build after os/cap_rpc.fs)
// ============================================================================

#if !HOST_TEST
let capRpcTransport (ch: ChanEnd) : CapRpc.ChanTransport =
    let txCaps = ResizeArray<SidecarCap>()
    let rxCaps = ResizeArray<SidecarCap>()
    let clearIn () =
        for i = 0 to rxCaps.Count - 1 do releaseSidecarCap rxCaps.[i]
        rxCaps.Clear()
    { SendFrame = fun tag payload ->
          let cap =
              if txCaps.Count > 0 then
                  let c = txCaps.[0]
                  txCaps.RemoveAt 0
                  c
              else NoCap
          match sendFramedWithCap ch (uint32 tag) payload cap with
          | Ok _ -> true
          | Error _ ->
              releaseSidecarCap cap
              false
      RecvFrame = fun () ->
          // Drop any unconsumed inbound capability from the previous frame.
          clearIn ()
          match recvFramedWithCap ch (-1) with
          | Ok (Some (tag, payload, cap)) ->
              match cap with
              | NoCap -> ()
              | _ -> rxCaps.Add cap
              Some (int tag, payload)
          | _ -> None
      SendCap = fun _tag value ->
          match value with
          | CapRpc.Bytes fb ->
              if fb <> noFrozenBuf && bufFrozenRetain fb then
                  txCaps.Add (FrozenBufCap fb)
                  true
              else false
          | _ ->
              txCaps.Add (RpcValueCap value)
              true
      RecvCap = fun _tag ->
          if rxCaps.Count = 0 then None
          else
              let cap = rxCaps.[0]
              rxCaps.RemoveAt 0
              match cap with
              | FrozenBufCap fb -> Some (CapRpc.Bytes fb)
              | RpcValueCap v -> Some v
              | other ->
                  releaseSidecarCap other
                  None
      Close = fun () ->
          for i = 0 to txCaps.Count - 1 do releaseSidecarCap txCaps.[i]
          txCaps.Clear()
          clearIn ()
          closeEnd ch }

let serveCapRpc (ch: ChanEnd) (bootstrap: CapRpc.Value) : unit =
    CapRpc.serveChan (capRpcTransport ch) bootstrap

let remoteCapRpc (ch: ChanEnd) : CapRpc.Value =
    CapRpc.remoteChan (capRpcTransport ch)
#endif
