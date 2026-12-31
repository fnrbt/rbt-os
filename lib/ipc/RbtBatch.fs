namespace Rbt.Batch

// =============================================================================
// Rbt.Batch — Typed Async Ring Batching (SubmitRing<'Op> / CompleteRing<'Res>)
// =============================================================================
// Freestanding 100% pure F# implementation targeting BOTH:
//   - rbtc --kernel / rbtc --run (freestanding, zero BCL deps, zero undefs)
//   - .NET 10 (dotnet fsi / dotnet build)
//
// Core invariants:
//   1. Single-doorbell flush: enqueue up to MaxOpsPerBatch ops into fixed
//      power-of-2 shared rings, then publish head once with release semantics
//      and ring the doorbell ONCE.
//   2. Zero heap allocations on the steady-state enqueue/flush/drain hot path:
//      all descriptors, results, errors, and slots are [<Struct>] value types
//      in pre-allocated fixed arrays.
//   3. Adversarial-hardened untrusted shared-memory SPSC rings:
//      - Producer owns private LocalHead + LastPeerTail (never trusts shared head).
//      - Consumer owns private LocalTail + LastPeerHead (never trusts shared tail).
//      - Every peer-written index is loaded once with acquire semantics and
//        validated via modular unsigned delta <= valid bound before any use.
//      - Regressing, leaping, or wrap-spoofing indices immediately trip sticky
//        Broken state and return BatchError.CorruptIndex.
//   4. Generation-tagged RequestId ((gen <<< 16) ||| slot) prevents stale-gen
//      CQE replay and double-complete attacks even across ring wraps and
//      out-of-order completions.
//   5. Linked dependent chains (FlagLink fail-fast Skipped cascade + FlagHardLink
//      guaranteed cleanup + unconditional temp-slot leak guard + per-step
//      Launch.Root revocation check + FlagSensitive zero-on-release).
// =============================================================================

// -----------------------------------------------------------------------------
// 1. Platform Memory Barriers & Bulk Memory Primitives
// -----------------------------------------------------------------------------

module internal BatchMem =
#if RBT
    type private CompilerIntrinsicAttribute(name: string) =
        inherit System.Attribute()

    [<CompilerIntrinsic("cpu_mfence")>]
    let private intrinsicMfence () : unit = ()

#if !ARM64
    [<CompilerIntrinsic("cpu_sfence")>]
    let private intrinsicSfence () : unit = ()
#else
    let inline private intrinsicSfence () : unit = intrinsicMfence ()
#endif

    [<CompilerIntrinsic("cpu_pause")>]
    let private intrinsicPause () : unit = ()

    let inline loadAcquireU32 (arr: uint32[]) (idx: int) : uint32 =
#if ARM64
        let v = arr.[idx]
        intrinsicMfence ()
        v
#else
        // x86-64 TSO guarantees load-acquire ordering for aligned 32-bit loads.
        arr.[idx]
#endif

    let inline storeReleaseU32 (arr: uint32[]) (idx: int) (v: uint32) : unit =
        intrinsicSfence ()
        arr.[idx] <- v

    let inline fullFence () : unit =
        intrinsicMfence ()

    let inline spinPause () : unit =
        intrinsicPause ()

    let copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
        if len > 0 then
            let mutable i = 0
            let limit8 = len - 7
            while i < limit8 do
                dst.[dstOff + i]     <- src.[srcOff + i]
                dst.[dstOff + i + 1] <- src.[srcOff + i + 1]
                dst.[dstOff + i + 2] <- src.[srcOff + i + 2]
                dst.[dstOff + i + 3] <- src.[srcOff + i + 3]
                dst.[dstOff + i + 4] <- src.[srcOff + i + 4]
                dst.[dstOff + i + 5] <- src.[srcOff + i + 5]
                dst.[dstOff + i + 6] <- src.[srcOff + i + 6]
                dst.[dstOff + i + 7] <- src.[srcOff + i + 7]
                i <- i + 8
            while i < len do
                dst.[dstOff + i] <- src.[srcOff + i]
                i <- i + 1

    let zeroBytes (buf: byte[]) (off: int) (len: int) : unit =
        if len > 0 then
            let mutable i = 0
            let limit8 = len - 7
            while i < limit8 do
                buf.[off + i]     <- 0uy
                buf.[off + i + 1] <- 0uy
                buf.[off + i + 2] <- 0uy
                buf.[off + i + 3] <- 0uy
                buf.[off + i + 4] <- 0uy
                buf.[off + i + 5] <- 0uy
                buf.[off + i + 6] <- 0uy
                buf.[off + i + 7] <- 0uy
                i <- i + 8
            while i < len do
                buf.[off + i] <- 0uy
                i <- i + 1
#else
    let inline loadAcquireU32 (arr: uint32[]) (idx: int) : uint32 =
        let v = System.Threading.Volatile.Read(&arr.[idx])
        v

    let inline storeReleaseU32 (arr: uint32[]) (idx: int) (v: uint32) : unit =
        System.Threading.Volatile.Write(&arr.[idx], v)

    let inline fullFence () : unit =
        System.Threading.Thread.MemoryBarrier()

    let inline spinPause () : unit =
        System.Threading.Thread.SpinWait(1)

    let copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
        if len > 0 then
            System.Buffer.BlockCopy(src, srcOff, dst, dstOff, len)

    let zeroBytes (buf: byte[]) (off: int) (len: int) : unit =
        if len > 0 then
            System.Array.Clear(buf, off, len)
#endif

// -----------------------------------------------------------------------------
// 2. ABI Constants & Bitflags
// -----------------------------------------------------------------------------

module BatchConst =
    [<Literal>]
    let MaxOpsPerBatch = 64

    [<Literal>]
    let MaxResultSlots = 64

    [<Literal>]
    let DefaultRingDepth = 128

    [<Literal>]
    let MinRingDepth = 2

    [<Literal>]
    let MaxRingDepth = 4096

    [<Literal>]
    let DefaultArenaBytes = 16384

    [<Literal>]
    let MaxBufGrants = 128

    // SQE flags
    [<Literal>]
    let FlagNone = 0us

    /// Next SQE depends on this SQE; fail-fast skips linked tail on error.
    [<Literal>]
    let FlagLink = 1us

    /// Cleanup step: executes even when an earlier linked SQE failed (e.g. Close/Release).
    [<Literal>]
    let FlagHardLink = 2us

    /// Ordering barrier: wait for earlier ops in this batch before running this SQE.
    [<Literal>]
    let FlagDrain = 4us

    /// Zero associated buffer grant bytes on completion, error, or revocation.
    [<Literal>]
    let FlagSensitive = 8us

    /// Omit CQE when op succeeds (errors and fence terminators always emit CQEs).
    [<Literal>]
    let FlagSuppressOkCqe = 16us

    // CQE flags
    [<Literal>]
    let CqeFlagNone = 0

    [<Literal>]
    let CqeFlagMore = 1

    [<Literal>]
    let CqeFlagTruncated = 2

    [<Literal>]
    let CqeFlagFromCache = 4

    [<Literal>]
    let CqeFlagChainAborted = 8

    [<Literal>]
    let CqeFlagFenceEnd = 16

    // Shared control header layout (cache-line separated indices: 16 uint32s = 64 B stride)
    [<Literal>]
    let SharedHeadIndex = 0

    [<Literal>]
    let SharedTailIndex = 16

    [<Literal>]
    let SharedCtrlWords = 32

    let isPowerOfTwo (n: int) : bool =
        n >= MinRingDepth && n <= MaxRingDepth && (n &&& (n - 1)) = 0

// -----------------------------------------------------------------------------
// 3. Zero-Alloc Core Value Types ([<Struct>])
// -----------------------------------------------------------------------------

/// Typed batch error codes (zero exceptions; freestanding rbtc safe; zero-alloc [<Struct>]).
[<Struct>]
type BatchError =
    | Ok
    | Skipped
    | InvalidOp
    | InvalidSlot
    | Bounds
    | QuotaExceeded
    | RingFull
    | CapRevoked
    | NotFound
    | Denied
    | Timeout
    | CorruptIndex
    | StaleGeneration
    | DuplicateCompletion
    | IoError of code: int

/// Zero-alloc value-type Result for hot-path operations.
[<Struct>]
type BatchResult<'T> =
    | BatchOk of value: 'T
    | BatchErr of error: BatchError

module BatchResult =
    let inline isOk (r: BatchResult<'T>) : bool =
        match r with
        | BatchOk _ -> true
        | BatchErr _ -> false

    let toResult (r: BatchResult<'T>) : Result<'T, BatchError> =
        match r with
        | BatchOk v -> Result.Ok v
        | BatchErr e -> Result.Error e

/// Reference to a ring-local handle/result slot produced by an earlier SQE (0..63).
[<Struct>]
type ResultSlot = ResultSlot of index: int16

/// Opaque monotonic completion fence issued by flush / submitBatch.
[<Struct>]
type Fence = Fence of seq: uint64

/// Generation-tagged request ID: (gen <<< 16) ||| (slot &&& 0xFFFF).
/// Prevents stale-generation replay and double-complete across ring wraps.
[<Struct>]
type RequestId = RequestId of packed: uint64

module RequestId =
    let inline pack (gen: uint64) (slot: int) : RequestId =
        RequestId ((gen <<< 16) ||| (uint64 slot &&& 0xFFFFUL))

    let inline generation (RequestId p) : uint64 =
        p >>> 16

    let inline slot (RequestId p) : int =
        int (p &&& 0xFFFFUL)

    let empty : RequestId = RequestId 0UL

/// Fixed 64-byte logical wire SQE (zero-alloc, zero raw pointers).
[<Struct>]
type Sqe =
    { UserTag: uint64
      ReqId: RequestId
      OpCode: uint16
      Flags: uint16
      SrcSlot: int16
      DstSlot: int16
      BufGrant: int
      BufOff: int
      BufLen: int
      Arg0: int
      Arg1: int64
      Arg2: int64
      Arg3: int64
      InlineId: uint64 }

module Sqe =
    let empty : Sqe =
        { UserTag = 0UL
          ReqId = RequestId.empty
          OpCode = 0us
          Flags = 0us
          SrcSlot = -1s
          DstSlot = -1s
          BufGrant = -1
          BufOff = 0
          BufLen = 0
          Arg0 = 0
          Arg1 = 0L
          Arg2 = 0L
          Arg3 = 0L
          InlineId = 0UL }

/// Fixed 32-byte logical wire CQE (zero-alloc).
[<Struct>]
type Cqe =
    { UserTag: uint64
      ReqId: RequestId
      Status: BatchError
      Flags: int
      Result0: int64
      Result1: int64 }

module Cqe =
    let empty : Cqe =
        { UserTag = 0UL
          ReqId = RequestId.empty
          Status = BatchError.Ok
          Flags = 0
          Result0 = 0L
          Result1 = 0L }

/// Typed submission slot stored in SubmitRing<'Op>.
[<Struct>]
type SubmitEntry<'Op> =
    { ReqId: RequestId
      UserTag: uint64
      Flags: uint16
      SrcSlot: int16
      DstSlot: int16
      BufGrant: int
      BufOff: int
      BufLen: int
      ByteCharge: int
      Op: 'Op }

/// Typed completion slot stored in CompleteRing<'Res>.
[<Struct>]
type CompleteEntry<'Res> =
    { ReqId: RequestId
      UserTag: uint64
      Status: BatchError
      Flags: int
      Result0: int64
      Result1: int64
      Value: 'Res }

/// Caller-facing typed step descriptor (matches DESIGN_TYPED_BATCHING.md).
[<Struct>]
type BatchStep<'Op> =
    { Op: 'Op
      Flags: uint16
      SrcSlot: int16
      DstSlot: int16
      BufGrant: int
      BufOff: int
      BufLen: int
      ByteCharge: int
      UserTag: uint64 }

/// Per-Launch.Root resource & security limits enforced on every ring and submit.
[<Struct>]
type BatchQuota =
    { MaxInFlightBatches: int
      MaxInFlightBytes: int64
      MaxTempSlots: int
      MaxOpsPerSubmit: int }

module BatchQuota =
    let defaultQuota : BatchQuota =
        { MaxInFlightBatches = 64
          MaxInFlightBytes = 16L * 1024L * 1024L
          MaxTempSlots = BatchConst.MaxResultSlots
          MaxOpsPerSubmit = BatchConst.MaxOpsPerBatch }

/// Read-only acceptance and security telemetry snapshot.
[<Struct>]
type RingTelemetry =
    { Doorbells: int64
      SqesSubmitted: int64
      SqesCompleted: int64
      ChainsExecuted: int64
      ChainAborts: int64
      FenceWaits: int64
      QuotaDenials: int64
      Revocations: int64
      SensitiveBytesWiped: int64
      ProtocolFaults: int64
      StaleCompletionsRejected: int64
      DoubleCompletionsRejected: int64
      ActiveTempSlots: int }

/// Pre-registered buffer grant slot (zero raw pointers across trust boundaries).
[<Struct>]
type BufGrantEntry =
    { Active: bool
      PendingUnregister: bool
      Sensitive: bool
      GrantHandle: int
      Data: byte[]
      BaseOffset: int
      ByteLen: int
      RefCount: int }

/// Codec implemented per service boundary when wire SQE encoding is desired.
type BatchCodec<'Op> =
    { ServiceName: string
      Encode: 'Op -> Sqe -> BatchResult<Sqe>
      MaxOps: int
      MaxArenaBytes: int }

// -----------------------------------------------------------------------------
// 4. Adversarial-Hardened Shared-Memory SPSC Ring Primitives
// -----------------------------------------------------------------------------

/// Shared-memory SPSC control header (cache-line separated Head & Tail).
/// Exposed so adversarial tests and cross-domain shmem mappings can inspect or
/// tamper with the untrusted shared indices directly.
type SharedRingControl =
    { /// Index 0 = producer Head, Index 16 = consumer Tail (64-byte stride).
      Words: uint32[]
      Capacity: int
      Mask: int }

module SharedRingControl =
    let create (capacity: int) : SharedRingControl =
        let cap =
            if BatchConst.isPowerOfTwo capacity then capacity
            else BatchConst.DefaultRingDepth
        { Words = Array.zeroCreate<uint32> BatchConst.SharedCtrlWords
          Capacity = cap
          Mask = cap - 1 }

    let inline readSharedHead (ctrl: SharedRingControl) : uint32 =
        BatchMem.loadAcquireU32 ctrl.Words BatchConst.SharedHeadIndex

    let inline writeSharedHead (ctrl: SharedRingControl) (v: uint32) : unit =
        BatchMem.storeReleaseU32 ctrl.Words BatchConst.SharedHeadIndex v

    let inline readSharedTail (ctrl: SharedRingControl) : uint32 =
        BatchMem.loadAcquireU32 ctrl.Words BatchConst.SharedTailIndex

    let inline writeSharedTail (ctrl: SharedRingControl) (v: uint32) : unit =
        BatchMem.storeReleaseU32 ctrl.Words BatchConst.SharedTailIndex v

/// Typed SPSC Submission Ring (`SubmitRing<'Op>`) over shared memory.
/// Producer stages entries into fixed slots using private LocalHead, then
/// publishes SharedHead ONCE on flush with a release store + single doorbell.
/// Consumer validates SharedHead against private LastPeerHead + LocalTail,
/// rejecting any out-of-range / regressed / wrap-spoofed peer index.
type SubmitRing<'Op> =
    { Ctrl: SharedRingControl
      Slots: SubmitEntry<'Op>[]
      Sqes: Sqe[]
      Arena: byte[]
      mutable ArenaUsed: int
      // Producer-private trusted cursors (NEVER read back from shared memory)
      mutable ProdLocalHead: uint32
      mutable ProdStagedHead: uint32
      mutable ProdLastPeerTail: uint32
      // Consumer-private trusted cursors (NEVER read back from shared memory)
      mutable ConsLocalTail: uint32
      mutable ConsLastPeerHead: uint32
      // Sticky protocol-violation flags
      mutable ProdBroken: bool
      mutable ConsBroken: bool
      mutable DoorbellCount: int64
      mutable ProtocolFaults: int64
      Doorbell: unit -> unit }

module SubmitRing =
    let create (capacity: int) (arenaBytes: int) (doorbell: unit -> unit) : SubmitRing<'Op> =
        let ctrl = SharedRingControl.create capacity
        let aLen = if arenaBytes > 0 then arenaBytes else BatchConst.DefaultArenaBytes
        { Ctrl = ctrl
          Slots = Array.zeroCreate<SubmitEntry<'Op>> ctrl.Capacity
          Sqes = Array.zeroCreate<Sqe> ctrl.Capacity
          Arena = Array.zeroCreate<byte> aLen
          ArenaUsed = 0
          ProdLocalHead = 0u
          ProdStagedHead = 0u
          ProdLastPeerTail = 0u
          ConsLocalTail = 0u
          ConsLastPeerHead = 0u
          ProdBroken = false
          ConsBroken = false
          DoorbellCount = 0L
          ProtocolFaults = 0L
          Doorbell = doorbell }

    /// Producer validates peer-written shared tail against trusted local cursors.
    /// Rejects any backward regression, leap past ProdLocalHead, or wrap spoof.
    let validatePeerTail (ring: SubmitRing<'Op>) : BatchError =
        if ring.ProdBroken then
            BatchError.CorruptIndex
        else
            let peerTail = SharedRingControl.readSharedTail ring.Ctrl
            let advance = peerTail - ring.ProdLastPeerTail
            let inFlight = ring.ProdLocalHead - ring.ProdLastPeerTail
            if advance > inFlight then
                ring.ProdBroken <- true
                ring.ProtocolFaults <- ring.ProtocolFaults + 1L
                BatchError.CorruptIndex
            else
                ring.ProdLastPeerTail <- peerTail
                BatchError.Ok

    /// Available free slots for staging new entries (returns -1 on CorruptIndex).
    let freeSlots (ring: SubmitRing<'Op>) : int =
        if validatePeerTail ring <> BatchError.Ok then -1
        else
            let used = ring.ProdStagedHead - ring.ProdLastPeerTail
            let cap = uint32 ring.Ctrl.Capacity
            if used >= cap then 0
            else int (cap - used)

    /// Number of staged (not-yet-flushed) entries.
    let inline stagedCount (ring: SubmitRing<'Op>) : int =
        int (ring.ProdStagedHead - ring.ProdLocalHead)

    /// Stage one entry without ringing the doorbell (zero heap alloc, zero barrier on fast path).
    /// Only refreshes & validates SharedTail when cached ProdLastPeerTail indicates ring is full.
    let stage (ring: SubmitRing<'Op>) (entry: SubmitEntry<'Op>) : BatchError =
        if ring.ProdBroken then
            BatchError.CorruptIndex
        else
            let cap = uint32 ring.Ctrl.Capacity
            let mutable used = ring.ProdStagedHead - ring.ProdLastPeerTail
            if used >= cap then
                let err = validatePeerTail ring
                if err <> BatchError.Ok then err
                else
                    used <- ring.ProdStagedHead - ring.ProdLastPeerTail
                    if used >= cap then BatchError.RingFull
                    else
                        let idx = int (ring.ProdStagedHead &&& uint32 ring.Ctrl.Mask)
                        ring.Slots.[idx] <- entry
                        ring.ProdStagedHead <- ring.ProdStagedHead + 1u
                        BatchError.Ok
            else
                let idx = int (ring.ProdStagedHead &&& uint32 ring.Ctrl.Mask)
                ring.Slots.[idx] <- entry
                ring.ProdStagedHead <- ring.ProdStagedHead + 1u
                BatchError.Ok

    /// Roll back all staged (unflushed) entries (e.g., if a mid-batch validation failed).
    let rollbackStaged (ring: SubmitRing<'Op>) : unit =
        ring.ProdStagedHead <- ring.ProdLocalHead

    /// Publish all staged entries with ONE peer-tail check, ONE release store, and ONE doorbell ring.
    /// Returns number of published entries (0 if nothing staged).
    let flush (ring: SubmitRing<'Op>) : BatchResult<int> =
        let err = validatePeerTail ring
        if err <> BatchError.Ok then
            BatchErr err
        else
            let count = int (ring.ProdStagedHead - ring.ProdLocalHead)
            if count <= 0 then
                BatchOk 0
            else
                ring.ProdLocalHead <- ring.ProdStagedHead
                SharedRingControl.writeSharedHead ring.Ctrl ring.ProdLocalHead
                ring.DoorbellCount <- ring.DoorbellCount + 1L
                ring.Doorbell ()
                BatchOk count

    /// Consumer validates peer-written shared head against trusted local cursors.
    /// Rejects backward regression, overflow beyond capacity, or wrap spoofing.
    let validatePeerHead (ring: SubmitRing<'Op>) : BatchError =
        if ring.ConsBroken then
            BatchError.CorruptIndex
        else
            let peerHead = SharedRingControl.readSharedHead ring.Ctrl
            let advance = peerHead - ring.ConsLastPeerHead
            let currentUnread = ring.ConsLastPeerHead - ring.ConsLocalTail
            let maxAdvance = uint32 ring.Ctrl.Capacity - currentUnread
            if advance > maxAdvance then
                ring.ConsBroken <- true
                ring.ProtocolFaults <- ring.ProtocolFaults + 1L
                BatchError.CorruptIndex
            else
                ring.ConsLastPeerHead <- peerHead
                BatchError.Ok

    /// Number of validated readable entries for consumer (-1 on CorruptIndex).
    let available (ring: SubmitRing<'Op>) : int =
        if validatePeerHead ring <> BatchError.Ok then -1
        else int (ring.ConsLastPeerHead - ring.ConsLocalTail)

    /// Consumer drains up to `maxCount` entries into `outBuf` and commits tail ONCE.
    let drainInto (ring: SubmitRing<'Op>) (outBuf: SubmitEntry<'Op>[]) (maxCount: int) : BatchResult<int> =
        let err = validatePeerHead ring
        if err <> BatchError.Ok then
            BatchErr err
        else
            let avail = int (ring.ConsLastPeerHead - ring.ConsLocalTail)
            let limit =
                let m = if maxCount < outBuf.Length then maxCount else outBuf.Length
                if avail < m then avail else m
            let mutable i = 0
            let mask = uint32 ring.Ctrl.Mask
            let mutable tail = ring.ConsLocalTail
            while i < limit do
                let idx = int (tail &&& mask)
                outBuf.[i] <- ring.Slots.[idx]
                tail <- tail + 1u
                i <- i + 1
            if limit > 0 then
                ring.ConsLocalTail <- tail
                SharedRingControl.writeSharedTail ring.Ctrl tail
            BatchOk limit

    /// Allocate a slice in the ring's fixed side-arena (zero heap alloc).
    let arenaWriteBytes (ring: SubmitRing<'Op>) (src: byte[]) (srcOff: int) (len: int) : BatchResult<int> =
        if len < 0 || srcOff < 0 || srcOff > src.Length || len > src.Length - srcOff then
            BatchErr BatchError.Bounds
        elif len > ring.Arena.Length - ring.ArenaUsed then
            BatchErr BatchError.Bounds
        else
            let off = ring.ArenaUsed
            BatchMem.copyBytes src srcOff ring.Arena off len
            ring.ArenaUsed <- off + len
            BatchOk off

    /// Reset arena cursor once no SQEs reference prior arena slices.
    let arenaReset (ring: SubmitRing<'Op>) : unit =
        ring.ArenaUsed <- 0

/// Typed SPSC Completion Ring (`CompleteRing<'Res>`) over shared memory.
/// Server (producer) stages completions and publishes SharedHead ONCE per batch.
/// Client (consumer) validates SharedHead against private cursors and drains.
type CompleteRing<'Res> =
    { Ctrl: SharedRingControl
      Slots: CompleteEntry<'Res>[]
      // Producer (server) private cursors
      mutable ProdLocalHead: uint32
      mutable ProdStagedHead: uint32
      mutable ProdLastPeerTail: uint32
      // Consumer (client) private cursors
      mutable ConsLocalTail: uint32
      mutable ConsLastPeerHead: uint32
      mutable ProdBroken: bool
      mutable ConsBroken: bool
      mutable WakeCount: int64
      mutable ProtocolFaults: int64
      OnWake: unit -> unit }

module CompleteRing =
    let create (capacity: int) (onWake: unit -> unit) : CompleteRing<'Res> =
        let ctrl = SharedRingControl.create capacity
        { Ctrl = ctrl
          Slots = Array.zeroCreate<CompleteEntry<'Res>> ctrl.Capacity
          ProdLocalHead = 0u
          ProdStagedHead = 0u
          ProdLastPeerTail = 0u
          ConsLocalTail = 0u
          ConsLastPeerHead = 0u
          ProdBroken = false
          ConsBroken = false
          WakeCount = 0L
          ProtocolFaults = 0L
          OnWake = onWake }

    let validatePeerTail (ring: CompleteRing<'Res>) : BatchError =
        if ring.ProdBroken then
            BatchError.CorruptIndex
        else
            let peerTail = SharedRingControl.readSharedTail ring.Ctrl
            let advance = peerTail - ring.ProdLastPeerTail
            let inFlight = ring.ProdLocalHead - ring.ProdLastPeerTail
            if advance > inFlight then
                ring.ProdBroken <- true
                ring.ProtocolFaults <- ring.ProtocolFaults + 1L
                BatchError.CorruptIndex
            else
                ring.ProdLastPeerTail <- peerTail
                BatchError.Ok

    let freeSlots (ring: CompleteRing<'Res>) : int =
        if validatePeerTail ring <> BatchError.Ok then -1
        else
            let used = ring.ProdStagedHead - ring.ProdLastPeerTail
            let cap = uint32 ring.Ctrl.Capacity
            if used >= cap then 0
            else int (cap - used)

    let stage (ring: CompleteRing<'Res>) (entry: CompleteEntry<'Res>) : BatchError =
        if ring.ProdBroken then
            BatchError.CorruptIndex
        else
            let cap = uint32 ring.Ctrl.Capacity
            let mutable used = ring.ProdStagedHead - ring.ProdLastPeerTail
            if used >= cap then
                let err = validatePeerTail ring
                if err <> BatchError.Ok then err
                else
                    used <- ring.ProdStagedHead - ring.ProdLastPeerTail
                    if used >= cap then BatchError.RingFull
                    else
                        let idx = int (ring.ProdStagedHead &&& uint32 ring.Ctrl.Mask)
                        ring.Slots.[idx] <- entry
                        ring.ProdStagedHead <- ring.ProdStagedHead + 1u
                        BatchError.Ok
            else
                let idx = int (ring.ProdStagedHead &&& uint32 ring.Ctrl.Mask)
                ring.Slots.[idx] <- entry
                ring.ProdStagedHead <- ring.ProdStagedHead + 1u
                BatchError.Ok

    let flush (ring: CompleteRing<'Res>) : BatchResult<int> =
        let err = validatePeerTail ring
        if err <> BatchError.Ok then
            BatchErr err
        else
            let count = int (ring.ProdStagedHead - ring.ProdLocalHead)
            if count <= 0 then
                BatchOk 0
            else
                ring.ProdLocalHead <- ring.ProdStagedHead
                SharedRingControl.writeSharedHead ring.Ctrl ring.ProdLocalHead
                ring.WakeCount <- ring.WakeCount + 1L
                ring.OnWake ()
                BatchOk count

    let validatePeerHead (ring: CompleteRing<'Res>) : BatchError =
        if ring.ConsBroken then
            BatchError.CorruptIndex
        else
            let peerHead = SharedRingControl.readSharedHead ring.Ctrl
            let advance = peerHead - ring.ConsLastPeerHead
            let currentUnread = ring.ConsLastPeerHead - ring.ConsLocalTail
            let maxAdvance = uint32 ring.Ctrl.Capacity - currentUnread
            if advance > maxAdvance then
                ring.ConsBroken <- true
                ring.ProtocolFaults <- ring.ProtocolFaults + 1L
                BatchError.CorruptIndex
            else
                ring.ConsLastPeerHead <- peerHead
                BatchError.Ok

    let available (ring: CompleteRing<'Res>) : int =
        if validatePeerHead ring <> BatchError.Ok then -1
        else int (ring.ConsLastPeerHead - ring.ConsLocalTail)

    let drainRaw (ring: CompleteRing<'Res>) (outBuf: CompleteEntry<'Res>[]) (maxCount: int) : BatchResult<int> =
        let err = validatePeerHead ring
        if err <> BatchError.Ok then
            BatchErr err
        else
            let avail = int (ring.ConsLastPeerHead - ring.ConsLocalTail)
            let limit =
                let m = if maxCount < outBuf.Length then maxCount else outBuf.Length
                if avail < m then avail else m
            let mutable i = 0
            let mask = uint32 ring.Ctrl.Mask
            let mutable tail = ring.ConsLocalTail
            while i < limit do
                let idx = int (tail &&& mask)
                outBuf.[i] <- ring.Slots.[idx]
                tail <- tail + 1u
                i <- i + 1
            if limit > 0 then
                ring.ConsLocalTail <- tail
                SharedRingControl.writeSharedTail ring.Ctrl tail
            BatchOk limit

// -----------------------------------------------------------------------------
// 5. Paired Capability-Scoped Batch Channel (SubmitRing + CompleteRing + Tracking)
// -----------------------------------------------------------------------------

/// Paired SubmitRing<'Op> + CompleteRing<'Res> with generation-tagged RequestId
/// tracking, out-of-order completion retirement, buffer grant table, Launch.Root
/// revocation hooks, and quota enforcement.
type BatchRing<'Op, 'Res> =
    { Submit: SubmitRing<'Op>
      Complete: CompleteRing<'Res>
      Quota: BatchQuota
      // Generation-tagged in-flight slot tracking (sized to Submit.Ctrl.Capacity)
      InFlightGen: uint64[]
      InFlightActive: byte[]
      InFlightBatchEnd: byte[]
      InFlightFlags: uint16[]
      InFlightBufSlot: int[]
      InFlightBytes: int[]
      // Staged batch accounting (committed on flush, rolled back on error)
      mutable StagedOps: int
      mutable StagedBytes: int64
      mutable NextGen: uint64
      mutable SubmittedSeq: uint64
      mutable RetiredPrefixSeq: uint64
      mutable ActiveInFlightOps: int
      mutable ActiveInFlightBatches: int
      mutable ActiveInFlightBytes: int64
      // Pre-registered zero-copy buffer grant table
      BufGrants: BufGrantEntry[]
      // Capability revocation
      mutable Revoked: bool
      IsLeaseRevoked: unit -> bool
      // Optional pump callback for in-process/single-thread waitFence/awaitAll
      mutable Pump: unit -> unit
      // Telemetry counters
      mutable SqesSubmitted: int64
      mutable SqesCompleted: int64
      mutable ChainsExecuted: int64
      mutable ChainAborts: int64
      mutable FenceWaits: int64
      mutable QuotaDenials: int64
      mutable Revocations: int64
      mutable SensitiveBytesWiped: int64
      mutable StaleCompletionsRejected: int64
      mutable DoubleCompletionsRejected: int64
      mutable ActiveTempSlots: int }

module Batch =
    /// Construct a ring-local ResultSlot index (0..63).
    let inline slot (index: int) : ResultSlot =
        ResultSlot (int16 index)

    /// Create a standalone parallelizable step.
    let inline op (tag: uint64) (payload: 'Op) : BatchStep<'Op> =
        { Op = payload
          Flags = BatchConst.FlagNone
          SrcSlot = -1s
          DstSlot = -1s
          BufGrant = -1
          BufOff = 0
          BufLen = 0
          ByteCharge = 0
          UserTag = tag }

    /// Create a standalone step bound to a registered buffer grant.
    let inline opWithBuf (tag: uint64) (bufGrant: int) (bufOff: int) (bufLen: int) (flags: uint16) (payload: 'Op) : BatchStep<'Op> =
        { Op = payload
          Flags = flags
          SrcSlot = -1s
          DstSlot = -1s
          BufGrant = bufGrant
          BufOff = bufOff
          BufLen = bufLen
          ByteCharge = if bufLen > 0 then bufLen else 0
          UserTag = tag }

    /// Store this op's produced handle/scalar into `dst` and link to the next step.
    let inline linkInto (ResultSlot dst) (tag: uint64) (payload: 'Op) : BatchStep<'Op> =
        { Op = payload
          Flags = BatchConst.FlagLink
          SrcSlot = -1s
          DstSlot = dst
          BufGrant = -1
          BufOff = 0
          BufLen = 0
          ByteCharge = 0
          UserTag = tag }

    /// Consume `src` from an earlier linked op (fail-fast skipped on upstream failure).
    let inline linkFrom (ResultSlot src) (tag: uint64) (payload: 'Op) : BatchStep<'Op> =
        { Op = payload
          Flags = BatchConst.FlagLink
          SrcSlot = src
          DstSlot = -1s
          BufGrant = -1
          BufOff = 0
          BufLen = 0
          ByteCharge = 0
          UserTag = tag }

    /// Consume `src` with a registered buffer grant and extra flags (e.g. FlagSensitive).
    let inline linkFromBuf (ResultSlot src) (tag: uint64) (bufGrant: int) (bufOff: int) (bufLen: int) (extraFlags: uint16) (payload: 'Op) : BatchStep<'Op> =
        { Op = payload
          Flags = BatchConst.FlagLink ||| extraFlags
          SrcSlot = src
          DstSlot = -1s
          BufGrant = bufGrant
          BufOff = bufOff
          BufLen = bufLen
          ByteCharge = if bufLen > 0 then bufLen else 0
          UserTag = tag }

    /// Chain middle step: consume `src`, publish `dst`, fail-fast to next step.
    let inline linkStep (ResultSlot src) (ResultSlot dst) (tag: uint64) (payload: 'Op) : BatchStep<'Op> =
        { Op = payload
          Flags = BatchConst.FlagLink
          SrcSlot = src
          DstSlot = dst
          BufGrant = -1
          BufOff = 0
          BufLen = 0
          ByteCharge = 0
          UserTag = tag }

    /// Cleanup step (FlagHardLink): runs even if earlier linked steps failed (e.g. Close/Release).
    let inline finally_ (ResultSlot src) (tag: uint64) (payload: 'Op) : BatchStep<'Op> =
        { Op = payload
          Flags = BatchConst.FlagHardLink
          SrcSlot = src
          DstSlot = -1s
          BufGrant = -1
          BufOff = 0
          BufLen = 0
          ByteCharge = 0
          UserTag = tag }

    /// Create a capability-scoped paired BatchRing<'Op, 'Res>.
    let create
        (capacity: int)
        (quota: BatchQuota)
        (doorbell: unit -> unit)
        (isLeaseRevoked: unit -> bool)
        : BatchRing<'Op, 'Res> =
        let cap =
            if BatchConst.isPowerOfTwo capacity then capacity
            else BatchConst.DefaultRingDepth
        let submit = SubmitRing.create cap BatchConst.DefaultArenaBytes doorbell
        let complete = CompleteRing.create cap (fun () -> ())
        let clampedQuota =
            { MaxInFlightBatches = if quota.MaxInFlightBatches > 0 then quota.MaxInFlightBatches else 1
              MaxInFlightBytes = if quota.MaxInFlightBytes > 0L then quota.MaxInFlightBytes else 65536L
              MaxTempSlots =
                if quota.MaxTempSlots > 0 && quota.MaxTempSlots <= BatchConst.MaxResultSlots then quota.MaxTempSlots
                else BatchConst.MaxResultSlots
              MaxOpsPerSubmit =
                if quota.MaxOpsPerSubmit > 0 && quota.MaxOpsPerSubmit <= BatchConst.MaxOpsPerBatch then quota.MaxOpsPerSubmit
                else BatchConst.MaxOpsPerBatch }
        { Submit = submit
          Complete = complete
          Quota = clampedQuota
          InFlightGen = Array.zeroCreate<uint64> cap
          InFlightActive = Array.zeroCreate<byte> cap
          InFlightBatchEnd = Array.zeroCreate<byte> cap
          InFlightFlags = Array.zeroCreate<uint16> cap
          InFlightBufSlot = Array.create cap -1
          InFlightBytes = Array.zeroCreate<int> cap
          StagedOps = 0
          StagedBytes = 0L
          NextGen = 1UL
          SubmittedSeq = 0UL
          RetiredPrefixSeq = 0UL
          ActiveInFlightOps = 0
          ActiveInFlightBatches = 0
          ActiveInFlightBytes = 0L
          BufGrants = Array.zeroCreate<BufGrantEntry> BatchConst.MaxBufGrants
          Revoked = false
          IsLeaseRevoked = isLeaseRevoked
          Pump = (fun () -> ())
          SqesSubmitted = 0L
          SqesCompleted = 0L
          ChainsExecuted = 0L
          ChainAborts = 0L
          FenceWaits = 0L
          QuotaDenials = 0L
          Revocations = 0L
          SensitiveBytesWiped = 0L
          StaleCompletionsRejected = 0L
          DoubleCompletionsRejected = 0L
          ActiveTempSlots = 0 }

    /// Attach a pump callback (used by waitFence/awaitAll in single-threaded or kernel-loop environments).
    let setPump (ring: BatchRing<'Op, 'Res>) (pump: unit -> unit) : unit =
        ring.Pump <- pump

    /// Register a pre-pinned byte[] / SHM / FrozenBuf backing slot (zero raw pointers).
    let registerBuf
        (ring: BatchRing<'Op, 'Res>)
        (grantHandle: int)
        (data: byte[])
        (baseOffset: int)
        (byteLen: int)
        (sensitive: bool)
        : BatchResult<int> =
        if ring.Revoked || ring.IsLeaseRevoked () then
            BatchErr BatchError.CapRevoked
        elif baseOffset < 0 || byteLen < 0 || baseOffset > data.Length || byteLen > data.Length - baseOffset then
            BatchErr BatchError.Bounds
        else
            let mutable slotIdx = -1
            let mutable i = 0
            while slotIdx < 0 && i < ring.BufGrants.Length do
                if not ring.BufGrants.[i].Active then
                    slotIdx <- i
                i <- i + 1
            if slotIdx < 0 then
                ring.QuotaDenials <- ring.QuotaDenials + 1L
                BatchErr BatchError.QuotaExceeded
            else
                ring.BufGrants.[slotIdx] <-
                    { Active = true
                      PendingUnregister = false
                      Sensitive = sensitive
                      GrantHandle = grantHandle
                      Data = data
                      BaseOffset = baseOffset
                      ByteLen = byteLen
                      RefCount = 0 }
                BatchOk slotIdx

    let private wipeGrantIfSensitive (ring: BatchRing<'Op, 'Res>) (bufSlot: int) (forceSensitive: bool) : unit =
        if bufSlot >= 0 && bufSlot < ring.BufGrants.Length then
            let g = ring.BufGrants.[bufSlot]
            if g.Active && (g.Sensitive || forceSensitive) && g.ByteLen > 0 then
                BatchMem.zeroBytes g.Data g.BaseOffset g.ByteLen
                ring.SensitiveBytesWiped <- ring.SensitiveBytesWiped + int64 g.ByteLen

    let private releaseBufRef (ring: BatchRing<'Op, 'Res>) (bufSlot: int) (sqeFlags: uint16) : unit =
        if bufSlot >= 0 && bufSlot < ring.BufGrants.Length then
            let g = ring.BufGrants.[bufSlot]
            if g.Active then
                let nextRef = if g.RefCount > 0 then g.RefCount - 1 else 0
                let forceSensitive = (sqeFlags &&& BatchConst.FlagSensitive) <> 0us
                if nextRef = 0 && (g.Sensitive || forceSensitive) then
                    wipeGrantIfSensitive ring bufSlot forceSensitive
                if nextRef = 0 && g.PendingUnregister then
                    ring.BufGrants.[bufSlot] <-
                        { Active = false
                          PendingUnregister = false
                          Sensitive = false
                          GrantHandle = 0
                          Data = [||]
                          BaseOffset = 0
                          ByteLen = 0
                          RefCount = 0 }
                else
                    ring.BufGrants.[bufSlot] <- { g with RefCount = nextRef }

    /// Unregister a buffer slot (deferred safely until all referencing in-flight ops retire).
    let unregisterBuf (ring: BatchRing<'Op, 'Res>) (bufSlot: int) : unit =
        if bufSlot >= 0 && bufSlot < ring.BufGrants.Length then
            let g = ring.BufGrants.[bufSlot]
            if g.Active then
                if g.RefCount <= 0 then
                    wipeGrantIfSensitive ring bufSlot false
                    ring.BufGrants.[bufSlot] <-
                        { Active = false
                          PendingUnregister = false
                          Sensitive = false
                          GrantHandle = 0
                          Data = [||]
                          BaseOffset = 0
                          ByteLen = 0
                          RefCount = 0 }
                else
                    ring.BufGrants.[bufSlot] <- { g with PendingUnregister = true }

    /// Validate a buffer grant reference with int64 overflow guards.
    let validateBufSlice (ring: BatchRing<'Op, 'Res>) (bufSlot: int) (off: int) (len: int) : BatchError =
        if bufSlot < 0 then
            BatchError.Ok
        elif bufSlot >= ring.BufGrants.Length then
            BatchError.Bounds
        else
            let g = ring.BufGrants.[bufSlot]
            if not g.Active || g.PendingUnregister then
                BatchError.Bounds
            elif off < 0 || len < 0 || off > g.ByteLen || len > g.ByteLen - off then
                BatchError.Bounds
            else
                BatchError.Ok

    let private checkSlotRange (ring: BatchRing<'Op, 'Res>) (idx: int16) : bool =
        idx = -1s || (int idx >= 0 && int idx < ring.Quota.MaxTempSlots)

    /// Enqueue a single typed step into the staged submission batch (ZERO heap alloc, NO doorbell yet).
    let enqueueStep (ring: BatchRing<'Op, 'Res>) (step: BatchStep<'Op>) : BatchError =
        if ring.Revoked || ring.IsLeaseRevoked () then
            BatchError.CapRevoked
        elif ring.Submit.ProdBroken then
            BatchError.CorruptIndex
        elif not (checkSlotRange ring step.SrcSlot) || not (checkSlotRange ring step.DstSlot) then
            BatchError.InvalidSlot
        elif ring.StagedOps >= ring.Quota.MaxOpsPerSubmit then
            ring.QuotaDenials <- ring.QuotaDenials + 1L
            BatchError.QuotaExceeded
        elif ring.StagedOps = 0 && ring.ActiveInFlightBatches >= ring.Quota.MaxInFlightBatches then
            ring.QuotaDenials <- ring.QuotaDenials + 1L
            BatchError.QuotaExceeded
        else
            let charge = if step.ByteCharge > 0 then int64 step.ByteCharge else 0L
            if ring.ActiveInFlightBytes + ring.StagedBytes + charge > ring.Quota.MaxInFlightBytes then
                ring.QuotaDenials <- ring.QuotaDenials + 1L
                BatchError.QuotaExceeded
            else
                let bufErr = validateBufSlice ring step.BufGrant step.BufOff step.BufLen
                if bufErr <> BatchError.Ok then
                    bufErr
                else
                    // Ensure ring slot is free BOTH in SPSC head/tail AND in out-of-order retirement table
                    let cap = ring.Submit.Ctrl.Capacity
                    let pendingTotal = int (ring.SubmittedSeq - ring.RetiredPrefixSeq) + ring.StagedOps
                    if pendingTotal >= cap then
                        BatchError.RingFull
                    else
                        let seq = ring.SubmittedSeq + uint64 ring.StagedOps
                        let slotIdx = int (seq &&& uint64 ring.Submit.Ctrl.Mask)
                        if ring.InFlightActive.[slotIdx] <> 0uy then
                            BatchError.RingFull
                        else
                            let gen = ring.NextGen
                            let nextGen = if gen + 1UL = 0UL then 1UL else gen + 1UL
                            let reqId = RequestId.pack gen slotIdx
                            let entry : SubmitEntry<'Op> =
                                { ReqId = reqId
                                  UserTag = step.UserTag
                                  Flags = step.Flags
                                  SrcSlot = step.SrcSlot
                                  DstSlot = step.DstSlot
                                  BufGrant = step.BufGrant
                                  BufOff = step.BufOff
                                  BufLen = step.BufLen
                                  ByteCharge = int charge
                                  Op = step.Op }
                            let stErr = SubmitRing.stage ring.Submit entry
                            if stErr <> BatchError.Ok then
                                stErr
                            else
                                ring.NextGen <- nextGen
                                ring.InFlightGen.[slotIdx] <- gen
                                ring.InFlightActive.[slotIdx] <- 1uy
                                ring.InFlightBatchEnd.[slotIdx] <- 0uy
                                ring.InFlightFlags.[slotIdx] <- step.Flags
                                ring.InFlightBufSlot.[slotIdx] <- step.BufGrant
                                ring.InFlightBytes.[slotIdx] <- int charge
                                if step.BufGrant >= 0 then
                                    let g = ring.BufGrants.[step.BufGrant]
                                    ring.BufGrants.[step.BufGrant] <- { g with RefCount = g.RefCount + 1 }
                                ring.StagedOps <- ring.StagedOps + 1
                                ring.StagedBytes <- ring.StagedBytes + charge
                                BatchError.Ok

    /// Convenience: enqueue a single standalone op (zero heap alloc, no doorbell yet).
    let inline enqueue (ring: BatchRing<'Op, 'Res>) (tag: uint64) (payload: 'Op) : BatchError =
        enqueueStep ring (op tag payload)

    /// Roll back all staged (unflushed) ops cleanly, releasing slot/buffer reservations.
    let rollbackStaged (ring: BatchRing<'Op, 'Res>) : unit =
        let mask = uint64 ring.Submit.Ctrl.Mask
        let mutable i = 0
        while i < ring.StagedOps do
            let seq = ring.SubmittedSeq + uint64 i
            let slotIdx = int (seq &&& mask)
            let bufSlot = ring.InFlightBufSlot.[slotIdx]
            let fl = ring.InFlightFlags.[slotIdx]
            ring.InFlightActive.[slotIdx] <- 0uy
            ring.InFlightBatchEnd.[slotIdx] <- 0uy
            ring.InFlightBufSlot.[slotIdx] <- -1
            ring.InFlightBytes.[slotIdx] <- 0
            if bufSlot >= 0 then
                releaseBufRef ring bufSlot fl
            i <- i + 1
        SubmitRing.rollbackStaged ring.Submit
        ring.StagedOps <- 0
        ring.StagedBytes <- 0L

    /// Publish all staged ops with ONE release barrier and ONE doorbell ring!
    /// Returns Fence covering every op in this flushed batch. Zero heap alloc.
    let flush (ring: BatchRing<'Op, 'Res>) : BatchResult<Fence> =
        if ring.Revoked || ring.IsLeaseRevoked () then
            rollbackStaged ring
            BatchErr BatchError.CapRevoked
        elif ring.StagedOps <= 0 then
            BatchOk (Fence ring.SubmittedSeq)
        else
            match SubmitRing.flush ring.Submit with
            | BatchErr e ->
                rollbackStaged ring
                BatchErr e
            | BatchOk n ->
                let lastSlot = int ((ring.SubmittedSeq + uint64 (n - 1)) &&& uint64 ring.Submit.Ctrl.Mask)
                ring.InFlightBatchEnd.[lastSlot] <- 1uy
                ring.SubmittedSeq <- ring.SubmittedSeq + uint64 n
                ring.ActiveInFlightOps <- ring.ActiveInFlightOps + n
                ring.ActiveInFlightBatches <- ring.ActiveInFlightBatches + 1
                ring.ActiveInFlightBytes <- ring.ActiveInFlightBytes + ring.StagedBytes
                ring.SqesSubmitted <- ring.SqesSubmitted + int64 n
                ring.StagedOps <- 0
                ring.StagedBytes <- 0L
                BatchOk (Fence ring.SubmittedSeq)

    /// Atomically stage `steps.[0..count-1]` and ring the doorbell ONCE.
    /// If any step fails validation or hits RingFull/QuotaExceeded, rolls back cleanly.
    let submitBatch (ring: BatchRing<'Op, 'Res>) (steps: BatchStep<'Op>[]) (count: int) : BatchResult<Fence> =
        if count <= 0 || count > steps.Length then
            BatchErr BatchError.Bounds
        elif count > ring.Quota.MaxOpsPerSubmit then
            ring.QuotaDenials <- ring.QuotaDenials + 1L
            BatchErr BatchError.QuotaExceeded
        elif ring.StagedOps > 0 then
            // Must not mix with half-staged batch unless caller flushed first
            BatchErr BatchError.InvalidOp
        else
            let mutable i = 0
            let mutable err = BatchError.Ok
            while i < count && err = BatchError.Ok do
                err <- enqueueStep ring steps.[i]
                i <- i + 1
            if err <> BatchError.Ok then
                rollbackStaged ring
                BatchErr err
            else
                flush ring

    /// Advance contiguous RetiredPrefixSeq across completed in-flight slots.
    let private advanceRetiredPrefix (ring: BatchRing<'Op, 'Res>) : unit =
        let mask = uint64 ring.Submit.Ctrl.Mask
        let mutable cont = true
        while cont && ring.RetiredPrefixSeq < ring.SubmittedSeq do
            let idx = int (ring.RetiredPrefixSeq &&& mask)
            if ring.InFlightActive.[idx] = 0uy then
                ring.RetiredPrefixSeq <- ring.RetiredPrefixSeq + 1UL
            else
                cont <- false

    /// Drain and validate ready completions from CompleteRing<'Res> into `outEntries`
    /// starting at `offset` (zero heap allocations even across partial drains).
    let drainCompletionsAt
        (ring: BatchRing<'Op, 'Res>)
        (outEntries: CompleteEntry<'Res>[])
        (offset: int)
        : BatchResult<int> =
        if offset < 0 || offset > outEntries.Length then
            BatchErr BatchError.Bounds
        else
            let err = CompleteRing.validatePeerHead ring.Complete
            if err <> BatchError.Ok then
                BatchErr err
            else
                let avail = int (ring.Complete.ConsLastPeerHead - ring.Complete.ConsLocalTail)
                let remOut = outEntries.Length - offset
                let limit = if avail < remOut then avail else remOut
                let cqMask = uint32 ring.Complete.Ctrl.Mask
                let sqCap = ring.Submit.Ctrl.Capacity
                let mutable tail = ring.Complete.ConsLocalTail
                let mutable i = 0
                let mutable outCount = 0
                let mutable fault = BatchError.Ok
                while i < limit && fault = BatchError.Ok do
                    let cIdx = int (tail &&& cqMask)
                    let entry = ring.Complete.Slots.[cIdx]
                    let slotIdx = RequestId.slot entry.ReqId
                    let gen = RequestId.generation entry.ReqId
                    if slotIdx < 0 || slotIdx >= sqCap || gen = 0UL then
                        ring.Complete.ConsBroken <- true
                        ring.Complete.ProtocolFaults <- ring.Complete.ProtocolFaults + 1L
                        fault <- BatchError.CorruptIndex
                    elif ring.InFlightActive.[slotIdx] = 0uy then
                        if ring.InFlightGen.[slotIdx] = gen then
                            ring.DoubleCompletionsRejected <- ring.DoubleCompletionsRejected + 1L
                            fault <- BatchError.DuplicateCompletion
                        else
                            ring.StaleCompletionsRejected <- ring.StaleCompletionsRejected + 1L
                            fault <- BatchError.StaleGeneration
                    elif ring.InFlightGen.[slotIdx] <> gen then
                        ring.StaleCompletionsRejected <- ring.StaleCompletionsRejected + 1L
                        fault <- BatchError.StaleGeneration
                    else
                        // Validated match! Retire in-flight slot (preserving InFlightGen for replay detection).
                        ring.InFlightActive.[slotIdx] <- 0uy
                        if ring.InFlightBatchEnd.[slotIdx] <> 0uy then
                            ring.InFlightBatchEnd.[slotIdx] <- 0uy
                            if ring.ActiveInFlightBatches > 0 then
                                ring.ActiveInFlightBatches <- ring.ActiveInFlightBatches - 1
                        let bSlot = ring.InFlightBufSlot.[slotIdx]
                        let fl = ring.InFlightFlags.[slotIdx]
                        let bytes = ring.InFlightBytes.[slotIdx]
                        ring.InFlightBufSlot.[slotIdx] <- -1
                        ring.InFlightBytes.[slotIdx] <- 0
                        if bSlot >= 0 then
                            releaseBufRef ring bSlot fl
                        if ring.ActiveInFlightOps > 0 then
                            ring.ActiveInFlightOps <- ring.ActiveInFlightOps - 1
                        ring.ActiveInFlightBytes <-
                            let rem = ring.ActiveInFlightBytes - int64 bytes
                            if rem > 0L then rem else 0L
                        ring.SqesCompleted <- ring.SqesCompleted + 1L
                        outEntries.[offset + outCount] <- entry
                        outCount <- outCount + 1
                        tail <- tail + 1u
                        i <- i + 1
                if outCount > 0 then
                    ring.Complete.ConsLocalTail <- tail
                    SharedRingControl.writeSharedTail ring.Complete.Ctrl tail
                    advanceRetiredPrefix ring
                    if ring.ActiveInFlightOps = 0 then
                        ring.ActiveInFlightBatches <- 0
                if fault <> BatchError.Ok then
                    BatchErr fault
                else
                    BatchOk outCount

    /// Drain and validate ready completions from CompleteRing<'Res> into `outEntries` (zero alloc).
    let inline drainCompletions (ring: BatchRing<'Op, 'Res>) (outEntries: CompleteEntry<'Res>[]) : BatchResult<int> =
        drainCompletionsAt ring outEntries 0

    /// Non-blocking poll draining into `Cqe[]` (matches DESIGN_TYPED_BATCHING.md).
    let pollCompletions (ring: BatchRing<'Op, 'Res>) (scratch: CompleteEntry<'Res>[]) (outCqes: Cqe[]) : BatchResult<int> =
        match drainCompletions ring scratch with
        | BatchErr e -> BatchErr e
        | BatchOk n ->
            let limit = if n < outCqes.Length then n else outCqes.Length
            let mutable i = 0
            while i < limit do
                let e = scratch.[i]
                outCqes.[i] <-
                    { UserTag = e.UserTag
                      ReqId = e.ReqId
                      Status = e.Status
                      Flags = e.Flags
                      Result0 = e.Result0
                      Result1 = e.Result1 }
                i <- i + 1
            BatchOk limit

    /// Wait until at least `minComplete` completions arrive (or timeout/revocation). Zero heap alloc!
    let waitAny
        (ring: BatchRing<'Op, 'Res>)
        (minComplete: int)
        (maxSpins: int)
        (outEntries: CompleteEntry<'Res>[])
        : BatchResult<int> =
        ring.FenceWaits <- ring.FenceWaits + 1L
        let target = if minComplete <= 0 then 1 else minComplete
        let mutable total = 0
        let mutable spins = 0
        let mutable err = BatchError.Ok
        let capOut = outEntries.Length
        while total < target && total < capOut && err = BatchError.Ok do
            if ring.Revoked then
                err <- BatchError.CapRevoked
            else
                match drainCompletionsAt ring outEntries total with
                | BatchErr e -> err <- e
                | BatchOk got ->
                    if got > 0 then total <- total + got
                    else
                        if spins >= maxSpins then err <- BatchError.Timeout
                        else
                            spins <- spins + 1
                            ring.Pump ()
                            BatchMem.spinPause ()
        if err <> BatchError.Ok then BatchErr err
        else BatchOk total

    /// Wait ONLY until `Fence target` (and all ops <= target) have retired. Zero heap alloc!
    let waitFence
        (ring: BatchRing<'Op, 'Res>)
        (Fence target)
        (maxSpins: int)
        (outEntries: CompleteEntry<'Res>[])
        : BatchResult<int> =
        ring.FenceWaits <- ring.FenceWaits + 1L
        let mutable total = 0
        let mutable spins = 0
        let mutable err = BatchError.Ok
        while ring.RetiredPrefixSeq < target && err = BatchError.Ok do
            if ring.Revoked then
                err <- BatchError.CapRevoked
            elif total >= outEntries.Length then
                err <- BatchError.Bounds
            else
                match drainCompletionsAt ring outEntries total with
                | BatchErr e -> err <- e
                | BatchOk got ->
                    if got > 0 then total <- total + got
                    elif ring.RetiredPrefixSeq < target then
                        if spins >= maxSpins then err <- BatchError.Timeout
                        else
                            spins <- spins + 1
                            ring.Pump ()
                            BatchMem.spinPause ()
        if err <> BatchError.Ok then BatchErr err
        else BatchOk total

    /// Wait until all currently submitted ops have completed.
    let inline awaitAll
        (ring: BatchRing<'Op, 'Res>)
        (maxSpins: int)
        (outEntries: CompleteEntry<'Res>[])
        : BatchResult<int> =
        waitFence ring (Fence ring.SubmittedSeq) maxSpins outEntries

    /// Atomic capability revocation:
    ///   1. Marks ring Revoked & increments Revocations counter.
    ///   2. Rolls back any staged ops.
    ///   3. Wipes all FlagSensitive buffers and clears all buffer grants.
    ///   4. Resets in-flight accounting cleanly.
    let revoke (ring: BatchRing<'Op, 'Res>) : unit =
        if not ring.Revoked then
            ring.Revoked <- true
            ring.Revocations <- ring.Revocations + 1L
            rollbackStaged ring
            // Wipe sensitive buffers referenced by any in-flight op OR marked sensitive on grant
            let mutable i = 0
            while i < ring.InFlightActive.Length do
                if ring.InFlightActive.[i] <> 0uy then
                    let bSlot = ring.InFlightBufSlot.[i]
                    let fl = ring.InFlightFlags.[i]
                    if bSlot >= 0 then
                        wipeGrantIfSensitive ring bSlot ((fl &&& BatchConst.FlagSensitive) <> 0us)
                    ring.InFlightActive.[i] <- 0uy
                    ring.InFlightBufSlot.[i] <- -1
                    ring.InFlightBytes.[i] <- 0
                i <- i + 1
            let mutable g = 0
            while g < ring.BufGrants.Length do
                if ring.BufGrants.[g].Active then
                    wipeGrantIfSensitive ring g false
                    ring.BufGrants.[g] <-
                        { Active = false
                          PendingUnregister = false
                          Sensitive = false
                          GrantHandle = 0
                          Data = [||]
                          BaseOffset = 0
                          ByteLen = 0
                          RefCount = 0 }
                g <- g + 1
            ring.ActiveInFlightOps <- 0
            ring.ActiveInFlightBatches <- 0
            ring.ActiveInFlightBytes <- 0L
            ring.ActiveTempSlots <- 0

    /// Read-only telemetry snapshot for acceptance testing & observability.
    let telemetry (ring: BatchRing<'Op, 'Res>) : RingTelemetry =
        { Doorbells = ring.Submit.DoorbellCount
          SqesSubmitted = ring.SqesSubmitted
          SqesCompleted = ring.SqesCompleted
          ChainsExecuted = ring.ChainsExecuted
          ChainAborts = ring.ChainAborts
          FenceWaits = ring.FenceWaits
          QuotaDenials = ring.QuotaDenials
          Revocations = ring.Revocations
          SensitiveBytesWiped = ring.SensitiveBytesWiped
          ProtocolFaults = ring.Submit.ProtocolFaults + ring.Complete.ProtocolFaults
          StaleCompletionsRejected = ring.StaleCompletionsRejected
          DoubleCompletionsRejected = ring.DoubleCompletionsRejected
          ActiveTempSlots = ring.ActiveTempSlots }

// -----------------------------------------------------------------------------
// 6. Server-Side Linked-Chain Executor (Fail-Fast + HardLink + Leak Guard)
// -----------------------------------------------------------------------------

/// Per-execution outcome returned by a service handler for one SQE.
[<Struct>]
type ExecOutcome<'Res> =
    { Status: BatchError
      Flags: int
      Result0: int64
      Result1: int64
      /// Value stored into DstSlot (if DstSlot >= 0 and Status = Ok).
      ProducedSlotValue: int64
      Value: 'Res }

module ExecOutcome =
    let inline ok (r0: int64) (r1: int64) (slotVal: int64) (value: 'Res) : ExecOutcome<'Res> =
        { Status = BatchError.Ok
          Flags = 0
          Result0 = r0
          Result1 = r1
          ProducedSlotValue = slotVal
          Value = value }

    let inline fail (err: BatchError) (emptyRes: 'Res) : ExecOutcome<'Res> =
        { Status = err
          Flags = 0
          Result0 = 0L
          Result1 = 0L
          ProducedSlotValue = 0L
          Value = emptyRes }

/// Pre-allocated server-side execution context (zero heap alloc on steady-state dispatch).
type BatchServerState<'Op> =
    { DrainBuf: SubmitEntry<'Op>[]
      TempSlotValues: int64[]
      TempSlotPopulated: byte[]
      mutable AnyTempPopulated: bool
      mutable MaxTempSlotUsed: int }

/// Pre-bound service dispatch handler (allocated ONCE at service startup -> 0 B/batch alloc!).
type BatchHandler<'Op, 'Res> =
    { EmptyRes: 'Res
      Execute: SubmitEntry<'Op> -> int64 -> bool -> ExecOutcome<'Res>
      DropTempSlot: int64 -> unit }

module BatchServer =
    let createState<'Op> (maxBatch: int) : BatchServerState<'Op> =
        let n = if maxBatch > 0 then maxBatch else BatchConst.MaxOpsPerBatch
        { DrainBuf = Array.zeroCreate<SubmitEntry<'Op>> n
          TempSlotValues = Array.zeroCreate<int64> BatchConst.MaxResultSlots
          TempSlotPopulated = Array.zeroCreate<byte> BatchConst.MaxResultSlots
          AnyTempPopulated = false
          MaxTempSlotUsed = -1 }

    /// Zero-allocation, zero-copy in-place server-side batch execution using a pre-bound `BatchHandler`.
    /// Validates peer SQ head once, reads SQEs directly from SubmitRing.Slots, commits SQ tail & CQ head ONCE.
    let processWith
        (ring: BatchRing<'Op, 'Res>)
        (state: BatchServerState<'Op>)
        (handler: BatchHandler<'Op, 'Res>)
        : BatchResult<int> =
        let cqFree = CompleteRing.freeSlots ring.Complete
        if cqFree < 0 then
            BatchErr BatchError.CorruptIndex
        elif cqFree = 0 then
            BatchOk 0
        else
        let sqErr = SubmitRing.validatePeerHead ring.Submit
        if sqErr <> BatchError.Ok then
            BatchErr sqErr
        else
        let avail = int (ring.Submit.ConsLastPeerHead - ring.Submit.ConsLocalTail)
        if avail <= 0 then
            BatchOk 0
        else
            let maxDrain = if cqFree < state.DrainBuf.Length then cqFree else state.DrainBuf.Length
            let count = if avail < maxDrain then avail else maxDrain
            let sqMask = uint32 ring.Submit.Ctrl.Mask
            let sqTailBase = ring.Submit.ConsLocalTail

            // O(1) when no temp slots were used by the previous batch
            if state.AnyTempPopulated then
                let mutable s = 0
                let lim = state.MaxTempSlotUsed
                while s <= lim do
                    state.TempSlotPopulated.[s] <- 0uy
                    state.TempSlotValues.[s] <- 0L
                    s <- s + 1
                state.AnyTempPopulated <- false
                state.MaxTempSlotUsed <- -1

            let emptyRes = handler.EmptyRes
            let execFn = handler.Execute
            let mutable inChain = false
            let mutable chainFailed = false
            let mutable completed = 0
            let mutable i = 0
            while i < count do
                let sqIdx = int ((sqTailBase + uint32 i) &&& sqMask)
                let sqe = ring.Submit.Slots.[sqIdx]
                let isLink = (sqe.Flags &&& BatchConst.FlagLink) <> 0us
                let isHardLink = (sqe.Flags &&& BatchConst.FlagHardLink) <> 0us
                let isRevoked = ring.Revoked || ring.IsLeaseRevoked ()

                if isLink && not inChain then
                    inChain <- true
                    chainFailed <- false
                    ring.ChainsExecuted <- ring.ChainsExecuted + 1L

                let srcIdx = int sqe.SrcSlot
                let dstIdx = int sqe.DstSlot
                let srcValid = srcIdx = -1 || (srcIdx >= 0 && srcIdx < ring.Quota.MaxTempSlots)
                let dstValid = dstIdx = -1 || (dstIdx >= 0 && dstIdx < ring.Quota.MaxTempSlots)
                let hasSrcVal = srcIdx >= 0 && srcValid && state.TempSlotPopulated.[srcIdx] <> 0uy
                let srcVal = if hasSrcVal then state.TempSlotValues.[srcIdx] else 0L

                let outcome : ExecOutcome<'Res> =
                    if isRevoked then
                        if not chainFailed && inChain then
                            chainFailed <- true
                            ring.ChainAborts <- ring.ChainAborts + 1L
                        { Status = BatchError.CapRevoked
                          Flags = BatchConst.CqeFlagChainAborted
                          Result0 = 0L
                          Result1 = 0L
                          ProducedSlotValue = 0L
                          Value = emptyRes }
                    elif not srcValid || not dstValid then
                        if not chainFailed && inChain then
                            chainFailed <- true
                            ring.ChainAborts <- ring.ChainAborts + 1L
                        ExecOutcome.fail BatchError.InvalidSlot emptyRes
                    elif isHardLink then
                        if srcIdx >= 0 && not hasSrcVal then
                            { Status = BatchError.Skipped
                              Flags = BatchConst.CqeFlagChainAborted
                              Result0 = 0L
                              Result1 = 0L
                              ProducedSlotValue = 0L
                              Value = emptyRes }
                        else
                            let r = execFn sqe srcVal hasSrcVal
                            if srcIdx >= 0 && r.Status = BatchError.Ok then
                                state.TempSlotPopulated.[srcIdx] <- 0uy
                                state.TempSlotValues.[srcIdx] <- 0L
                            r
                    elif chainFailed then
                        { Status = BatchError.Skipped
                          Flags = BatchConst.CqeFlagChainAborted
                          Result0 = 0L
                          Result1 = 0L
                          ProducedSlotValue = 0L
                          Value = emptyRes }
                    elif srcIdx >= 0 && not hasSrcVal then
                        if inChain then
                            chainFailed <- true
                            ring.ChainAborts <- ring.ChainAborts + 1L
                        ExecOutcome.fail BatchError.InvalidSlot emptyRes
                    else
                        let r = execFn sqe srcVal hasSrcVal
                        if r.Status = BatchError.Ok then
                            if dstIdx >= 0 then
                                state.TempSlotPopulated.[dstIdx] <- 1uy
                                state.TempSlotValues.[dstIdx] <- r.ProducedSlotValue
                                state.AnyTempPopulated <- true
                                if dstIdx > state.MaxTempSlotUsed then
                                    state.MaxTempSlotUsed <- dstIdx
                        else
                            if inChain && not chainFailed then
                                chainFailed <- true
                                ring.ChainAborts <- ring.ChainAborts + 1L
                        r

                let cqeEntry : CompleteEntry<'Res> =
                    { ReqId = sqe.ReqId
                      UserTag = sqe.UserTag
                      Status = outcome.Status
                      Flags = outcome.Flags ||| (if i = count - 1 then BatchConst.CqeFlagFenceEnd else 0)
                      Result0 = outcome.Result0
                      Result1 = outcome.Result1
                      Value = outcome.Value }

                let _ = CompleteRing.stage ring.Complete cqeEntry
                completed <- completed + 1

                let nextIsHardLink =
                    if isHardLink && (i + 1 < count) then
                        let nextIdx = int ((sqTailBase + uint32 (i + 1)) &&& sqMask)
                        (ring.Submit.Slots.[nextIdx].Flags &&& BatchConst.FlagHardLink) <> 0us
                    else false
                if not isLink && not nextIsHardLink then
                    inChain <- false
                    chainFailed <- false

                i <- i + 1

            // Commit SQ tail ONCE after reading all SQEs in place
            let newTail = sqTailBase + uint32 count
            ring.Submit.ConsLocalTail <- newTail
            SharedRingControl.writeSharedTail ring.Submit.Ctrl newTail

            // Unconditional leak guard: drop any temp slots still populated at batch end
            if state.AnyTempPopulated then
                let dropFn = handler.DropTempSlot
                let mutable k = 0
                let lim = state.MaxTempSlotUsed
                while k <= lim do
                    if state.TempSlotPopulated.[k] <> 0uy then
                        let v = state.TempSlotValues.[k]
                        state.TempSlotPopulated.[k] <- 0uy
                        state.TempSlotValues.[k] <- 0L
                        dropFn v
                    k <- k + 1
                state.AnyTempPopulated <- false
                state.MaxTempSlotUsed <- -1
            ring.ActiveTempSlots <- 0

            match CompleteRing.flush ring.Complete with
            | BatchErr e -> BatchErr e
            | BatchOk _ -> BatchOk completed

    /// Convenience wrapper accepting inline callbacks.
    let processAvailable
        (ring: BatchRing<'Op, 'Res>)
        (state: BatchServerState<'Op>)
        (emptyRes: 'Res)
        (executeOp: SubmitEntry<'Op> -> int64 -> bool -> ExecOutcome<'Res>)
        (dropTempSlot: int64 -> unit)
        : BatchResult<int> =
        let handler : BatchHandler<'Op, 'Res> =
            { EmptyRes = emptyRes
              Execute = executeOp
              DropTempSlot = dropTempSlot }
        processWith ring state handler

// -----------------------------------------------------------------------------
// 7. Ergonomic Pipeline Helpers & Freestanding `batch { ... }` CE
// -----------------------------------------------------------------------------

/// Zero-alloc pipeline handle threading staged status through `|> BatchPipe.*` chains.
[<Struct>]
type StagedBatch<'Op, 'Res> =
    { Ring: BatchRing<'Op, 'Res>
      Error: BatchError }

module BatchPipe =
    let inline start (ring: BatchRing<'Op, 'Res>) : StagedBatch<'Op, 'Res> =
        { Ring = ring; Error = BatchError.Ok }

    let inline addStep (step: BatchStep<'Op>) (sb: StagedBatch<'Op, 'Res>) : StagedBatch<'Op, 'Res> =
        if sb.Error <> BatchError.Ok then sb
        else
            let err = Batch.enqueueStep sb.Ring step
            { Ring = sb.Ring; Error = err }

    let inline addOp (tag: uint64) (payload: 'Op) (sb: StagedBatch<'Op, 'Res>) : StagedBatch<'Op, 'Res> =
        addStep (Batch.op tag payload) sb

    let inline linkInto (dst: ResultSlot) (tag: uint64) (payload: 'Op) (sb: StagedBatch<'Op, 'Res>) : StagedBatch<'Op, 'Res> =
        addStep (Batch.linkInto dst tag payload) sb

    let inline linkFrom (src: ResultSlot) (tag: uint64) (payload: 'Op) (sb: StagedBatch<'Op, 'Res>) : StagedBatch<'Op, 'Res> =
        addStep (Batch.linkFrom src tag payload) sb

    let inline finally_ (src: ResultSlot) (tag: uint64) (payload: 'Op) (sb: StagedBatch<'Op, 'Res>) : StagedBatch<'Op, 'Res> =
        addStep (Batch.finally_ src tag payload) sb

    let flush (sb: StagedBatch<'Op, 'Res>) : BatchResult<Fence> =
        if sb.Error <> BatchError.Ok then
            Batch.rollbackStaged sb.Ring
            BatchErr sb.Error
        else
            Batch.flush sb.Ring

/// Freestanding `batch { ... }` Computation Expression builder for typed step lists.
/// Stages steps directly into a caller's BatchRing and flushes ONCE at Run!
type BatchBuilder<'Op, 'Res>(ring: BatchRing<'Op, 'Res>) =
    member _.Yield(step: BatchStep<'Op>) : BatchError =
        Batch.enqueueStep ring step

    member _.Zero() : BatchError =
        BatchError.Ok

    member _.Combine(first: BatchError, rest: unit -> BatchError) : BatchError =
        if first <> BatchError.Ok then first
        else rest ()

    member _.Delay(f: unit -> BatchError) : unit -> BatchError =
        f

    member _.For(count: int, body: int -> BatchError) : BatchError =
        let mutable i = 0
        let mutable err = BatchError.Ok
        while i < count && err = BatchError.Ok do
            err <- body i
            i <- i + 1
        err

    member _.Run(f: unit -> BatchError) : BatchResult<Fence> =
        let err = f ()
        if err <> BatchError.Ok then
            Batch.rollbackStaged ring
            BatchErr err
        else
            Batch.flush ring

[<AutoOpen>]
module BatchCe =
    /// Create a freestanding `batchOf ring { yield ... }` computation expression.
    let inline batchOf (ring: BatchRing<'Op, 'Res>) : BatchBuilder<'Op, 'Res> =
        BatchBuilder<'Op, 'Res>(ring)
