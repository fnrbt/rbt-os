module StaggeredHeap

// ============================================================================
// No-MMU Staggered 1-Free-Half Pool (K active from-spaces + 1 shared to-space)
//
// Pure freestanding F# module (zero #if, zero Raw, zero System.* runtime deps).
// Compiles identically under both .NET (dotnet fsi / fsc) and freestanding rbtc.
//
// Memory layout on a no-MMU / MPU / PMP target (Cortex-M, RISC-V PMP, watch):
//   - K isolated processes/actors each own 1 active semispace bank (from-space).
//   - 1 single global free-half bank is shared across all K processes as a
//     transient to-space during stop-and-copy Cheney GC (and rt_copy_graph).
//   - Total heap RAM = (K + 1) * H instead of 2 * K * H (saving (K - 1) * H,
//     e.g. 43.75% RAM saved for K = 8 processes!).
//   - Optional shared read-only ArenaBase (e.g. XIP Flash literal base below
//     SRAM) so every physical bank in SRAM sits at a positive 32-bit offset
//     from ArenaBase and read-only literals consume 0 bytes of SRAM.
//   - Abstract MPU/PMP region callbacks (OnMapBank / OnUnmapBank) enforce
//     hardware isolation: each process can only access its own active bank,
//     temporarily gaining RW access to the borrowed free half during GC, and
//     losing access to its old from-space immediately after word-by-word
//     zero-scrubbing so zero cross-process data can ever leak.
// ============================================================================

/// Local marker recognized by rbt-compiler's [<NoAlloc>] verifier by short name
/// ("NoAllocAttribute") while remaining 100% compatible with .NET / dotnet fsi.
type private NoAllocAttribute() =
    inherit System.Attribute()

// ----------------------------------------------------------------------------
// RuntimeContext & NativeHost layout constants (matching NativeHostLayout.fs)
// ----------------------------------------------------------------------------

[<Literal>]
let ContextSize : int64 = 1584L

[<Literal>]
let NativeHostSize : int64 = 256L

[<Literal>]
let PermanentAreaOffset : int64 = 8L

[<Literal>]
let CtxAllocPtr : int64 = 0L

[<Literal>]
let CtxAllocEnd : int64 = 8L

[<Literal>]
let CtxHeapBase : int64 = 48L

[<Literal>]
let CtxYoungFromBase : int64 = 64L

[<Literal>]
let CtxYoungToBase : int64 = 72L

[<Literal>]
let CtxYoungSize : int64 = 80L

[<Literal>]
let CtxYoungLimit : int64 = 384L

[<Literal>]
let HostMagic : int64 = -8L

[<Literal>]
let HostMagicValue : int64 = 0x3130424854425252L // "RBTNHB01"

[<Literal>]
let HostGcActive : int64 = -16L

[<Literal>]
let HostGcCount : int64 = -24L

[<Literal>]
let HostLiveBytes : int64 = -32L

[<Literal>]
let HostCleanerBase : int64 = -40L

[<Literal>]
let HostCleanerCount : int64 = -48L

[<Literal>]
let HostCleanerCap : int64 = -56L

[<Literal>]
let HostFiredBase : int64 = -64L

[<Literal>]
let HostFiredCount : int64 = -72L

[<Literal>]
let HostRootBase : int64 = -80L

[<Literal>]
let HostRootCount : int64 = -88L

[<Literal>]
let HostPermStart : int64 = -96L

[<Literal>]
let HostPermEnd : int64 = -104L

[<Literal>]
let HostGcAcquireHook : int64 = -232L

[<Literal>]
let HostGcReleaseHook : int64 = -240L

/// Maximum positive 32-bit aligned heap reference offset (4 GiB - 8).
[<Literal>]
let MaxCompressedOffset : int64 = 0xFFFF_FFF8L

/// Platform memory & MPU/PMP callbacks for host/kernel integration.
/// Zero virtual dispatch on x86_64/ARM64 MMU hot paths (MMU hosts leave
/// GcAcquireToSpaceHook = 0 and GcReleaseFromSpaceHook = 0 and never call this).
type StaggeredOps =
    { Read64: int64 -> int64
      Write64: int64 -> int64 -> unit
      /// Zero `byteCount` bytes at `addr` (8-byte aligned) for cross-process scrub.
      ZeroBytes: int64 -> int64 -> unit
      /// Hardware MPU / RISC-V PMP region map hook: (procId, bankBase, bankBytes) -> unit.
      OnMapBank: int -> int64 -> int64 -> unit
      /// Hardware MPU / RISC-V PMP region unmap hook: (procId, bankBase, bankBytes) -> unit.
      OnUnmapBank: int -> int64 -> int64 -> unit }

/// Fixed-capacity pool state managing K isolated process heaps over (K + 1) physical banks.
/// All arrays are pre-allocated once at pool creation; every GC-path state transition is [<NoAlloc>].
type StaggeredPoolState =
    { ProcCount: int
      BankBytes: int64
      ArenaBase: int64
      PermStart: int64
      PermEnd: int64
      /// Length = ProcCount + 1: physical addresses of the (K + 1) fixed-size banks.
      BankAddrs: int64[]
      /// Length = ProcCount: RuntimeContext address registered for each process (0L = unused).
      ProcCtx: int64[]
      /// Length = ProcCount: bank index (0..K) currently owned as from-space by process i.
      ProcActiveBank: int[]
      /// Length = ProcCount: bank index (0..K) temporarily borrowed as to-space during GC, or -1.
      ProcBorrowedBank: int[]
      /// Index (0..K) of the single global free-half bank, or -1 while locked by an active GC.
      mutable FreeBankIndex: int
      /// Exclusive GC lock owner: -1 when free, else procId currently collecting.
      mutable GcLockOwner: int
      mutable AcquireCount: int64
      mutable ReleaseCount: int64
      mutable ScrubbedBytes: int64
      mutable MapEvents: int64
      mutable UnmapEvents: int64
      mutable ContentionRejects: int64 }

/// Verify that [bankBase, bankBase + bankBytes) sits at a valid, non-null, positive
/// 32-bit compressed offset from `arenaBase` (e.g. XIP Flash literal base below SRAM).
[<NoAlloc>]
let validateOffset32 (arenaBase: int64) (bankBase: int64) (bankBytes: int64) : bool =
    if bankBytes <= 0L || (bankBytes &&& 7L) <> 0L then false
    elif (bankBase &&& 7L) <> 0L then false
    else
        let startOff = bankBase - arenaBase
        let endOff = startOff + bankBytes
        startOff >= PermanentAreaOffset && endOff > startOff && endOff <= MaxCompressedOffset

/// Total physical bank RAM used by the staggered pool: (K + 1) * H.
[<NoAlloc>]
let totalRamBytes (pool: StaggeredPoolState) : int64 =
    (int64 pool.ProcCount + 1L) * pool.BankBytes

/// Physical bank RAM a naive 2-space per-process design would require: 2 * K * H.
[<NoAlloc>]
let naiveTwoSpaceRamBytes (pool: StaggeredPoolState) : int64 =
    2L * int64 pool.ProcCount * pool.BankBytes

/// Exact SRAM bytes saved by sharing 1 global free half: (K - 1) * H.
[<NoAlloc>]
let savedRamBytes (pool: StaggeredPoolState) : int64 =
    (int64 pool.ProcCount - 1L) * pool.BankBytes

/// Create a staggered pool over explicit physical bank addresses (length must be procCount + 1).
/// Bank i (0 .. procCount - 1) is assigned as process i's initial active from-space;
/// Bank procCount starts as the single global shared free half.
let createPool
    (procCount: int)
    (bankBytes: int64)
    (arenaBase: int64)
    (permStart: int64)
    (permEnd: int64)
    (bankAddrs: int64[])
    : StaggeredPoolState =
    if procCount <= 0 then invalidArg "procCount" "procCount must be positive"
    if bankBytes <= 0L || (bankBytes &&& 7L) <> 0L then
        invalidArg "bankBytes" "bankBytes must be positive and 8-byte aligned"
    if bankAddrs.Length <> procCount + 1 then
        invalidArg "bankAddrs" "bankAddrs must contain exactly procCount + 1 banks"
    let mutable i = 0
    while i < bankAddrs.Length do
        if not (validateOffset32 arenaBase bankAddrs.[i] bankBytes) then
            invalidArg "bankAddrs" "bank address does not fit positive 32-bit offset from arenaBase"
        i <- i + 1
    let active = Array.zeroCreate procCount
    let borrowed = Array.zeroCreate procCount
    let ctxs = Array.zeroCreate procCount
    let mutable p = 0
    while p < procCount do
        active.[p] <- p
        borrowed.[p] <- -1
        ctxs.[p] <- 0L
        p <- p + 1
    { ProcCount = procCount
      BankBytes = bankBytes
      ArenaBase = arenaBase
      PermStart = permStart
      PermEnd = permEnd
      BankAddrs = bankAddrs
      ProcCtx = ctxs
      ProcActiveBank = active
      ProcBorrowedBank = borrowed
      FreeBankIndex = procCount
      GcLockOwner = -1
      AcquireCount = 0L
      ReleaseCount = 0L
      ScrubbedBytes = 0L
      MapEvents = 0L
      UnmapEvents = 0L
      ContentionRejects = 0L }

/// Convenience constructor for (procCount + 1) contiguous banks starting at `banksBase`.
let createContiguousPool
    (procCount: int)
    (bankBytes: int64)
    (arenaBase: int64)
    (permStart: int64)
    (permEnd: int64)
    (banksBase: int64)
    : StaggeredPoolState =
    let addrs = Array.zeroCreate (procCount + 1)
    let mutable i = 0
    while i <= procCount do
        addrs.[i] <- banksBase + int64 i * bankBytes
        i <- i + 1
    createPool procCount bankBytes arenaBase permStart permEnd addrs

/// Register `ctx` as the RuntimeContext for `procId` (NoAlloc).
[<NoAlloc>]
let registerProc (pool: StaggeredPoolState) (procId: int) (ctx: int64) : bool =
    if procId < 0 || procId >= pool.ProcCount || ctx = 0L then false
    else
        pool.ProcCtx.[procId] <- ctx
        true

/// Resolve `procId` from its RuntimeContext pointer `ctx`, or -1 if unknown (NoAlloc).
[<NoAlloc>]
let procIdOfCtx (pool: StaggeredPoolState) (ctx: int64) : int =
    let mutable i = 0
    let mutable found = -1
    while i < pool.ProcCount && found < 0 do
        if pool.ProcCtx.[i] = ctx then found <- i
        i <- i + 1
    found

/// Return the current active from-space physical base for `procId`, or 0L if invalid (NoAlloc).
[<NoAlloc>]
let activeBankOf (pool: StaggeredPoolState) (procId: int) : int64 =
    if procId < 0 || procId >= pool.ProcCount then 0L
    else pool.BankAddrs.[pool.ProcActiveBank.[procId]]

/// Return the current global free-half physical base, or 0L while locked by a GC (NoAlloc).
[<NoAlloc>]
let freeBankAddr (pool: StaggeredPoolState) : int64 =
    if pool.FreeBankIndex < 0 then 0L
    else pool.BankAddrs.[pool.FreeBankIndex]

/// Pure [<NoAlloc>] state transition for acquiring the single global free half.
/// Asserts exclusive GC lock; returns the physical to-space base or 0L on contention/error.
[<NoAlloc>]
let tryAcquireBank (pool: StaggeredPoolState) (procId: int) (size: int64) : int64 =
    if procId < 0 || procId >= pool.ProcCount then 0L
    elif size <= 0L || size > pool.BankBytes then 0L
    elif pool.GcLockOwner <> -1 || pool.FreeBankIndex < 0 then
        pool.ContentionRejects <- pool.ContentionRejects + 1L
        0L
    elif pool.ProcBorrowedBank.[procId] <> -1 then
        pool.ContentionRejects <- pool.ContentionRejects + 1L
        0L
    else
        let bankIdx = pool.FreeBankIndex
        let bankAddr = pool.BankAddrs.[bankIdx]
        if not (validateOffset32 pool.ArenaBase bankAddr pool.BankBytes) then 0L
        else
            pool.FreeBankIndex <- -1
            pool.GcLockOwner <- procId
            pool.ProcBorrowedBank.[procId] <- bankIdx
            pool.AcquireCount <- pool.AcquireCount + 1L
            bankAddr

/// Pure [<NoAlloc>] state transition for releasing the old from-space bank after Cheney flip.
/// Verifies lock ownership and bank identity, promotes the borrowed bank to active from-space,
/// returns the old from-space index as the new global free half (or -1 on violation).
[<NoAlloc>]
let tryReleaseBank (pool: StaggeredPoolState) (procId: int) (oldFromBase: int64) (size: int64) : int =
    if procId < 0 || procId >= pool.ProcCount then -1
    elif size <= 0L || size > pool.BankBytes then -1
    elif pool.GcLockOwner <> procId || pool.FreeBankIndex <> -1 then -1
    else
        let oldIdx = pool.ProcActiveBank.[procId]
        let newIdx = pool.ProcBorrowedBank.[procId]
        if newIdx < 0 || pool.BankAddrs.[oldIdx] <> oldFromBase then -1
        else
            pool.ProcActiveBank.[procId] <- newIdx
            pool.ProcBorrowedBank.[procId] <- -1
            pool.FreeBankIndex <- oldIdx
            pool.GcLockOwner <- -1
            pool.ReleaseCount <- pool.ReleaseCount + 1L
            pool.ScrubbedBytes <- pool.ScrubbedBytes + pool.BankBytes
            oldIdx

/// Pure [<NoAlloc>] release for transient non-flipping borrows (e.g. rt_copy_graph
/// borrowing the free half as a temporary forwarding table without flipping active bank).
[<NoAlloc>]
let tryCancelBorrowedBank (pool: StaggeredPoolState) (procId: int) (borrowedBase: int64) (size: int64) : int =
    if procId < 0 || procId >= pool.ProcCount then -1
    elif size <= 0L || size > pool.BankBytes then -1
    elif pool.GcLockOwner <> procId || pool.FreeBankIndex <> -1 then -1
    else
        let borrowedIdx = pool.ProcBorrowedBank.[procId]
        if borrowedIdx < 0 || pool.BankAddrs.[borrowedIdx] <> borrowedBase then -1
        else
            pool.ProcBorrowedBank.[procId] <- -1
            pool.FreeBankIndex <- borrowedIdx
            pool.GcLockOwner <- -1
            pool.ReleaseCount <- pool.ReleaseCount + 1L
            pool.ScrubbedBytes <- pool.ScrubbedBytes + pool.BankBytes
            borrowedIdx

/// Pure [<NoAlloc>] invariant checker: verifies that every physical bank 0..K appears
/// EXACTLY ONCE across {ProcActiveBank[0..K-1]} U {FreeBankIndex} (no bank aliasing
/// across processes and no leaked bank) and every bank has a valid positive 32-bit offset.
[<NoAlloc>]
let verifyPoolInvariants (pool: StaggeredPoolState) : bool =
    let totalBanks = pool.ProcCount + 1
    let mutable ok = true
    if pool.GcLockOwner = -1 then
        if pool.FreeBankIndex < 0 || pool.FreeBankIndex >= totalBanks then ok <- false
    else
        if pool.FreeBankIndex <> -1 then ok <- false
    let mutable b = 0
    while ok && b < totalBanks do
        if not (validateOffset32 pool.ArenaBase pool.BankAddrs.[b] pool.BankBytes) then
            ok <- false
        let mutable uses = 0
        if pool.FreeBankIndex = b then uses <- uses + 1
        let mutable p = 0
        while p < pool.ProcCount do
            if pool.ProcActiveBank.[p] = b then uses <- uses + 1
            if pool.ProcBorrowedBank.[p] = b then uses <- uses + 1
            p <- p + 1
        if uses <> 1 then ok <- false
        b <- b + 1
    ok

// ----------------------------------------------------------------------------
// Host / Kernel Driver API (with memory & MPU/PMP callbacks)
// ----------------------------------------------------------------------------

/// Initialize a process's RuntimeContext and NativeHost block for staggered no-MMU operation:
/// sets YoungFromBase = active bank, YoungToBase = 0 (no permanently reserved to-space),
/// HeapBase = heapBase, shared RO [PermStart, PermEnd), and GC acquire/release hooks.
/// Maps ONLY the process's active bank via ops.OnMapBank.
let initProcessContext
    (pool: StaggeredPoolState)
    (ops: StaggeredOps)
    (procId: int)
    (ctx: int64)
    (heapBase: int64)
    (cleanerBase: int64)
    (cleanerCap: int64)
    (firedBase: int64)
    (rootBase: int64)
    (rootCount: int64)
    (acquireHookAddr: int64)
    (releaseHookAddr: int64)
    : bool =
    if procId < 0 || procId >= pool.ProcCount || ctx = 0L then false
    else
        let fromBank = pool.BankAddrs.[pool.ProcActiveBank.[procId]]
        if not (validateOffset32 heapBase fromBank pool.BankBytes) then false
        elif not (validateOffset32 pool.ArenaBase fromBank pool.BankBytes) then false
        else
            ops.ZeroBytes (ctx - NativeHostSize) (NativeHostSize + ContextSize)
            ops.Write64 (ctx + CtxAllocPtr) fromBank
            ops.Write64 (ctx + CtxAllocEnd) (fromBank + pool.BankBytes)
            ops.Write64 (ctx + CtxHeapBase) heapBase
            ops.Write64 (ctx + CtxYoungFromBase) fromBank
            ops.Write64 (ctx + CtxYoungToBase) 0L
            ops.Write64 (ctx + CtxYoungSize) pool.BankBytes
            ops.Write64 (ctx + CtxYoungLimit) ((fromBank + pool.BankBytes) - heapBase)
            ops.Write64 (ctx + HostMagic) HostMagicValue
            ops.Write64 (ctx + HostCleanerBase) cleanerBase
            ops.Write64 (ctx + HostCleanerCap) cleanerCap
            ops.Write64 (ctx + HostFiredBase) firedBase
            ops.Write64 (ctx + HostRootBase) rootBase
            ops.Write64 (ctx + HostRootCount) rootCount
            ops.Write64 (ctx + HostPermStart) pool.PermStart
            ops.Write64 (ctx + HostPermEnd) pool.PermEnd
            ops.Write64 (ctx + HostGcAcquireHook) acquireHookAddr
            ops.Write64 (ctx + HostGcReleaseHook) releaseHookAddr
            registerProc pool procId ctx |> ignore
            ops.OnMapBank procId fromBank pool.BankBytes
            pool.MapEvents <- pool.MapEvents + 1L
            true

/// Acquire the single global free half as to-space for `procId`:
/// takes exclusive GC lock, validates 32-bit offset, maps the bank into `procId`
/// via MPU/PMP callback, writes `ctx.YoungToBase`, and returns `toBase` (or 0L).
let acquireToSpace
    (pool: StaggeredPoolState)
    (ops: StaggeredOps)
    (procId: int)
    (ctx: int64)
    (size: int64)
    : int64 =
    let toBase = tryAcquireBank pool procId size
    if toBase = 0L then 0L
    else
        ops.OnMapBank procId toBase pool.BankBytes
        pool.MapEvents <- pool.MapEvents + 1L
        ops.Write64 (ctx + CtxYoungToBase) toBase
        toBase

/// Release `oldFromBase` after Cheney GC flip (or transient rt_copy_graph borrow):
/// 1. Security-scrubs every byte of `oldFromBase` to zero while exclusively locked
///    so zero cross-process data can ever leak to the next borrower.
/// 2. Unmaps `oldFromBase` from `procId` via MPU/PMP callback.
/// 3. Clears `ctx.YoungToBase = 0L`.
/// 4. Returns `oldFromBase` as the new global shared free half and releases GC lock.
let releaseFromSpace
    (pool: StaggeredPoolState)
    (ops: StaggeredOps)
    (procId: int)
    (ctx: int64)
    (oldFromBase: int64)
    (size: int64)
    : bool =
    if procId < 0 || procId >= pool.ProcCount then false
    elif pool.GcLockOwner <> procId || pool.FreeBankIndex <> -1 then false
    else
        let oldActiveAddr = pool.BankAddrs.[pool.ProcActiveBank.[procId]]
        let borrowedIdx = pool.ProcBorrowedBank.[procId]
        let isFlipRelease = oldFromBase = oldActiveAddr
        let isBorrowCancel = borrowedIdx >= 0 && pool.BankAddrs.[borrowedIdx] = oldFromBase
        if not isFlipRelease && not isBorrowCancel then false
        else
            // 1. Word-by-word security scrub before unmapping / returning to global pool.
            ops.ZeroBytes oldFromBase pool.BankBytes
            // 2. Hardware MPU/PMP unmap from procId.
            ops.OnUnmapBank procId oldFromBase pool.BankBytes
            pool.UnmapEvents <- pool.UnmapEvents + 1L
            // 3. Clear ctx.YoungToBase so idle process holds no reference to free half.
            ops.Write64 (ctx + CtxYoungToBase) 0L
            // 4. Publish oldFromBase as the new global free half and release GC lock.
            let releasedIdx =
                if isFlipRelease then tryReleaseBank pool procId oldFromBase size
                else tryCancelBorrowedBank pool procId oldFromBase size
            releasedIdx >= 0

/// Convenience wrapper for GcAcquireToSpaceHook(ctx, size) -> toBase.
let acquireToSpaceByCtx (pool: StaggeredPoolState) (ops: StaggeredOps) (ctx: int64) (size: int64) : int64 =
    let procId = procIdOfCtx pool ctx
    if procId < 0 then 0L else acquireToSpace pool ops procId ctx size

/// Convenience wrapper for GcReleaseFromSpaceHook(ctx, oldFromBase, size) -> bool.
let releaseFromSpaceByCtx
    (pool: StaggeredPoolState)
    (ops: StaggeredOps)
    (ctx: int64)
    (oldFromBase: int64)
    (size: int64)
    : bool =
    let procId = procIdOfCtx pool ctx
    if procId < 0 then false else releaseFromSpace pool ops procId ctx oldFromBase size
