module UserProcess

// ============================================================================
// Format-agnostic hierarchical ring-3 spawn capability over os/um_section.fs and
// os/user_gate.fs (os/usermode_minimal.fs in the pure-OS manifests).
//
// Zero knowledge of ELF, PE, BLV4SNAP, or any image format.
// Zero ambient authority and no global mutable state: every domain forms a
// strict ownership tree with carved page/process budgets, attenuated rights,
// revocable AdoptCaps (single-use or reusable), cycle-checked reparenting,
// atomic handover, and transitive generation-bumped teardown.
// ============================================================================

#if !HOST_TEST
open Units
open Addr
open Base
open Page
open Hw
open Rt
open UmSection
#endif

// Hardware ABI constants matching os/page.fs, os/um_section.fs, os/usermode.fs,
// and os/stubs.fs.
[<Literal>]
let private pageSize = 4096
[<Literal>]
let private pageSize64 = 4096L
[<Literal>]
let private pageMask = 4095L

#if HOST_TEST
let userWindowBase : int64 = 0x8000000000L
let defaultStackVa : int64 = userWindowBase + 0x3FF00000L
let private nxFlag : int64 = 1L <<< 63
let mutable hostLowVaEnabled = false
let mutable hostFixedExeEnabled = false
let mutable hostCurrentCpu = 0
let mutable hostMonotonicUs : int64 = 1000L
/// Optional host-test hook invoked on cross-core TLB shootdown:
/// `(spaceId, tlbGen, activeCpuMask) -> remoteAckCount`.
let mutable hostShootdownHook : (int64 -> int64 -> int64 -> int) option = None
let pageLowBase : int64 = 0x81000000L
let pageLowLimit : int64 = 0xC0000000L
let pageFixedExeBase : int64 = 0x140000000L
let pageFixedExeLimit : int64 = 0x180000000L
let private pageLowActive () = hostLowVaEnabled
let private pageFixedExeActive () = hostFixedExeEnabled
let private currentCpuIndex () = hostCurrentCpu
let private monotonicNowUs () = hostMonotonicUs
#else
let userWindowBase : int64 = int64 umUserWindowBase
let defaultStackVa : int64 = int64 umUserWindowBase + 0x3FF00000L
let private nxFlag : int64 = umNx
// Ring-3 exception state offsets matching os/stubs.fs and os/usermode.fs.
let private faultVectorOff = 1232<bytes>
let private faultAddrOff = 1248<bytes>
let private faultErrorOff = 1256<bytes>
let private currentCpuIndex () = cpuIndex ()
let private monotonicNowUs () = int64 (nowUs ())
#endif

// Lower canonical x86-64 user virtual address bounds (4 KiB granularity).
// Excludes the low null/identity guard (< 64 KiB) and the kernel/non-canonical half (>= 0x800000000000L).
let minCanonicalUserVa : int64 = 0x10000L
let maxCanonicalUserVa : int64 = 0x7FFFFFFFF000L
let private canonicalUserEnd : int64 = maxCanonicalUserVa + pageSize64

// Validate that `[userVa, userVa + pages * 4096)` lies entirely inside allowed
// canonical user virtual address space without integer overflow:
//   - PML4[0] (low kernel / identity map) is strictly rejected.
//   - PML4[1] is permitted only inside `userWindowBase .. defaultStackVa + pageSize64`.
//   - PML4[2..255] are permitted only when vacant in the kernel PML4 (non-HOST_TEST)
//     and not supervisor-occupied in `sbRoot` (when non-null).
//   - Non-canonical and kernel-half VAs (>= 0x800000000000L) are strictly rejected.
#if HOST_TEST
let isAllowedUserVaRange (_sbRoot: nativeint) (userVa: int64) (pages: int) : bool =
    if pages <= 0 || userVa < minCanonicalUserVa || userVa > maxCanonicalUserVa then
        false
    else
        let maxPages = (canonicalUserEnd - userVa) / pageSize64
        if int64 pages > maxPages then
            false
        else
            let rangeEnd = userVa + int64 pages * pageSize64
            let firstSlot = int ((userVa >>> 39) &&& 0x1FFL)
            let lastSlot = int (((rangeEnd - 1L) >>> 39) &&& 0x1FFL)
            let winEnd = defaultStackVa + pageSize64
            let mutable ok = true
            let mutable slot = firstSlot
            while ok && slot <= lastSlot do
                if slot > 255 then
                    ok <- false
                elif slot = 0 then
                    let slotLo = max userVa 0L
                    let slotHi = min rangeEnd (1L <<< 39)
                    let inLow = pageLowActive () && slotLo >= pageLowBase && slotHi <= pageLowLimit
                    let inFixed = pageFixedExeActive () && slotLo >= pageFixedExeBase && slotHi <= pageFixedExeLimit
                    if not (inLow || inFixed) then
                        ok <- false
                elif slot = 1 then
                    let slotLo = max userVa (1L <<< 39)
                    let slotHi = min rangeEnd (2L <<< 39)
                    if slotLo < userWindowBase || slotHi > winEnd then
                        ok <- false
                slot <- slot + 1
            ok
#else
let isAllowedUserVaRange (sbRoot: KPtr) (userVa: int64) (pages: int) : bool =
    if pages <= 0 || userVa < minCanonicalUserVa || userVa > maxCanonicalUserVa then
        false
    else
        let maxPages = (canonicalUserEnd - userVa) / pageSize64
        if int64 pages > maxPages then
            false
        else
            let rangeEnd = userVa + int64 pages * pageSize64
            let firstSlot = int ((userVa >>> 39) &&& 0x1FFL)
            let lastSlot = int (((rangeEnd - 1L) >>> 39) &&& 0x1FFL)
            let kernelPml4 = kvaOfPaddr (addressSpaceCurrent ())
            let winEnd = defaultStackVa + pageSize64
            let mutable ok = true
            let mutable slot = firstSlot
            while ok && slot <= lastSlot do
                if slot > 255 then
                    ok <- false
                elif slot = 0 then
                    let slotLo = max userVa 0L
                    let slotHi = min rangeEnd (1L <<< 39)
                    let inLow = pageLowActive () && slotLo >= pageLowBase && slotHi <= pageLowLimit
                    let inFixed = pageFixedExeActive () && slotLo >= pageFixedExeBase && slotHi <= pageFixedExeLimit
                    if not (inLow || inFixed) then
                        ok <- false
                elif slot = 1 then
                    let slotLo = max userVa (1L <<< 39)
                    let slotHi = min rangeEnd (2L <<< 39)
                    if slotLo < userWindowBase || slotHi > winEnd then
                        ok <- false
                else
                    let off = (slot * 8) * 1<bytes>
                    if kRd64 kernelPml4 off &&& 1L <> 0L then
                        ok <- false
                    elif sbRoot <> kptrNull then
                        let ue = kRd64 sbRoot off
                        if ue &&& 1L <> 0L && ue &&& 4L = 0L then
                            ok <- false
                slot <- slot + 1
            ok
#endif

// x86-64 leaf PTE flags (strict W^X: RWX never exists):
//   0x400L                = Non-present reserved software bit (NoAccess)
//   nxFlag ||| 0xC00L     = Non-present PAGE_GUARD | RO (preserves frame; one-shot #PF)
//   nxFlag ||| 0xC02L     = Non-present PAGE_GUARD | RW (preserves frame; one-shot #PF)
//   5L                    = Present | User (RX-only: writable=0, NX=0)
//   nxFlag ||| 5L         = Present | User | NoExecute (RO+NX)
//   nxFlag ||| 7L         = Present | ReadWrite | User | NoExecute (RW+NX)
let private noAccessPteFlags : int64 = 0x400L
let private guardRoPteFlags : int64 = nxFlag ||| 0xC00L
let private guardRwPteFlags : int64 = nxFlag ||| 0xC02L
let private rxPteFlags : int64 = 5L
let private roNxPteFlags : int64 = nxFlag ||| 5L
let private rwNxPteFlags : int64 = nxFlag ||| 7L

// Canonical fixed Ring-3 RO kernel clock page and per-process RO status page
// (matching os/clock_page.fs, user/dotnet-pal/rbt_pal.h, user/nt/native.h,
// and user/win/win_protocol.h byte-for-byte).
[<Literal>]
let clockPageVa : int64 = 0x803FFFE000L
[<Literal>]
let procStatusPageVa : int64 = 0x803FFFF000L
let clockPagePteFlags : int64 = roNxPteFlags

/// Verify strict Read-Only + User + Present + NX leaf PTE permissions
/// (Present=1, Write=0, User=1, NX=1).
let isStrictReadOnlyUserNxPte (pte: int64) : bool =
    (pte &&& 1L <> 0L) &&
    (pte &&& 2L = 0L) &&
    (pte &&& 4L <> 0L) &&
    (pte &&& nxFlag <> 0L)

#if HOST_TEST
[<Literal>]
let private hostClockMagic : int64 = 0x524254434C4B3031L // "RBTCLK01"
[<Literal>]
let private hostStatusMagic : int64 = 0x5242545354413031L // "RBTSTA01"

let private hostWr32 (buf: byte[]) (off: int) (v: int) : unit =
    buf.[off]     <- byte (v &&& 0xFF)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFF)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFF)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFF)

let private hostRd32 (buf: byte[]) (off: int) : int =
    (int buf.[off]) ||| (int buf.[off + 1] <<< 8) ||| (int buf.[off + 2] <<< 16) ||| (int buf.[off + 3] <<< 24)

let private hostWr64 (buf: byte[]) (off: int) (v: int64) : unit =
    hostWr32 buf off (int (v &&& 0xFFFFFFFFL))
    hostWr32 buf (off + 4) (int ((v >>> 32) &&& 0xFFFFFFFFL))

let private hostInitClockPage () : byte[] =
    let page = Array.zeroCreate<byte> pageSize
    // 2.4 GHz reference TSC: mult = 1789569707, shift = 32
    hostWr64 page 0 hostClockMagic
    hostWr32 page 8 2 // even seqlock version
    hostWr32 page 12 3 // VALID | TSC_INVARIANT
    hostWr64 page 16 2400000000L
    hostWr32 page 24 1789569707
    hostWr32 page 28 32
    hostWr64 page 32 0L // tsc_base
    hostWr64 page 40 0L // mono_ns_base
    hostWr64 page 48 0L // wall_unix_ns_base
    hostWr64 page 56 0L // tick_count_ms
    hostWr64 page 64 1000000L // qpc_freq_hz (1 MHz)
    hostWr64 page 72 0L // irq_ticks
    page

let private hostClockPage : byte[] = hostInitClockPage ()
let mutable private hostClockTsc : int64 = 0L
let mutable private hostClockMonoNs : int64 = 0L

/// Host-test helper: advance the mapped RO clock page seqlock snapshot.
let hostAdvanceClock (deltaTsc: int64) (irqTicks: int64) : unit =
    if deltaTsc >= 0L then
        let ver = hostRd32 hostClockPage 8
        hostWr32 hostClockPage 8 (ver + 1)
        hostClockTsc <- hostClockTsc + deltaTsc
        // At 2.4 GHz: ns = delta * 1000 / 2400
        let rawNs = (hostClockTsc * 1000L) / 2400L
        let monoNs = if rawNs > hostClockMonoNs then rawNs else hostClockMonoNs
        hostClockMonoNs <- monoNs
        let tickMs = monoNs / 1000000L
        hostWr64 hostClockPage 32 hostClockTsc
        hostWr64 hostClockPage 40 monoNs
        hostWr64 hostClockPage 56 tickMs
        hostWr64 hostClockPage 72 irqTicks
        hostWr32 hostClockPage 128 (int (tickMs &&& 0xFFFFFFFFL))
        hostWr64 hostClockPage 136 (monoNs / 100L)
        hostWr64 hostClockPage 152 tickMs
        hostWr32 hostClockPage 8 (ver + 2)

let private hostInitStatusPage (pid: int64) : byte[] =
    let page = Array.zeroCreate<byte> pageSize
    hostWr64 page 0 hostStatusMagic
    hostWr32 page 8 1
    hostWr32 page 12 1 // WIN32_MSG_SEQ_ACTIVE
    hostWr32 page 16 0 // win32_msg_seq
    hostWr32 page 20 0 // win32_pending
    hostWr64 page 24 pid
    page
#endif

type UserProcessError =
    | Revoked
    | Denied
    | BudgetExceeded
    | ProcessLimitExceeded
    | InvalidSegment
    | InvalidAddress
    | NotDirectChild
    | CycleDetected
    | AlreadyExists
    | NotFound
    | BackendError

type DomainRights = {
    CanDerive: bool
    CanSpawn: bool
    CanHandover: bool
}

type SegmentKind =
    | CodeRx
    | DualCodeWx
    | PrivateRwNx
    | LazyRwNx
    | SharedAlias

/// Per-page protection states (strictly no RWX).
type PagePerm =
    | NoAccess
    | ReadOnly
    | ReadWrite
    | ExecRead
    | GuardReadOnly
    | GuardReadWrite

// ---- Syscall numbers & ABI constants for SMP ring-3 primitives -------------
[<Literal>]
let sysFutexNr = 0x64L
[<Literal>]
let sysThreadCtlNr = 0x65L
[<Literal>]
let sysExceptionCtlNr = 0x66L

// SYS_FUTEX (0x64) operations
[<Literal>]
let futexOpWait = 0L
[<Literal>]
let futexOpWake = 1L
[<Literal>]
let futexOpWaitBitset = 2L
[<Literal>]
let futexOpWakeBitset = 3L
[<Literal>]
let futexOpRequeue = 4L

// SYS_THREAD_CTL (0x65) operations
[<Literal>]
let threadOpGetTid = 0L
[<Literal>]
let threadOpSetFsBase = 1L
[<Literal>]
let threadOpSetGsBase = 2L
[<Literal>]
let threadOpCreateThread = 3L
[<Literal>]
let threadOpExitThread = 4L
[<Literal>]
let threadOpYield = 5L
[<Literal>]
let threadOpGetFsBase = 6L
[<Literal>]
let threadOpGetGsBase = 7L

// SYS_EXCEPTION_CTL (0x66) operations
[<Literal>]
let excOpSetHandler = 0L
[<Literal>]
let excOpGetHandler = 1L
[<Literal>]
let excOpSetAltStack = 2L
[<Literal>]
let excOpReturn = 3L

// RbtUserExceptionFrame binary ABI constants (224 bytes, 16-byte aligned).
[<Literal>]
let userExceptionFrameMagic = 0x5242544558434631L // "RBTEXCF1"
[<Literal>]
let userExceptionFrameVersion = 1
[<Literal>]
let userExceptionFrameSize = 224
[<Literal>]
let userExceptionFlagAltStack = 1L
[<Literal>]
let userExceptionFlagGuardCleared = 2L

// NT-compatible exception status codes delivered in RbtUserExceptionFrame.ExceptionCode.
[<Literal>]
let statusGuardPageViolation = 0x80000001L
[<Literal>]
let statusDatatypeMisalignment = 0x80000002L
[<Literal>]
let statusBreakpoint = 0x80000003L
[<Literal>]
let statusSingleStep = 0x80000004L
[<Literal>]
let statusAccessViolation = 0xC0000005L
[<Literal>]
let statusIllegalInstruction = 0xC000001DL
[<Literal>]
let statusFloatInvalidOperation = 0xC000008DL
[<Literal>]
let statusIntegerDivideByZero = 0xC0000094L
[<Literal>]
let statusStackOverflow = 0xC00000FDL

// Standard negative errno values for SMP ring-3 syscalls.
[<Literal>]
let errnoEperm = -1L
[<Literal>]
let errnoEnoent = -2L
[<Literal>]
let errnoEintr = -4L
[<Literal>]
let errnoEagain = -11L
[<Literal>]
let errnoEnomem = -12L
[<Literal>]
let errnoEacces = -13L
[<Literal>]
let errnoEinval = -22L
[<Literal>]
let errnoEnosys = -38L
[<Literal>]
let errnoEtimedout = -110L

[<Literal>]
let private futexBucketCount = 64
[<Literal>]
let private futexBucketMask = 63

type RbtUserExceptionFrame = {
    Magic: int64
    Version: int
    Vector: int
    ExceptionCode: int64
    ErrorCode: int64
    Cr2: int64
    Rip: int64
    Rsp: int64
    Rflags: int64
    Rax: int64
    Rbx: int64
    Rcx: int64
    Rdx: int64
    Rsi: int64
    Rdi: int64
    Rbp: int64
    R8: int64
    R9: int64
    R10: int64
    R11: int64
    R12: int64
    R13: int64
    R14: int64
    R15: int64
    FsBase: int64
    GsBase: int64
    ThreadId: int64
    Flags: int64
    Reserved: int64
}

type VmQueryInfo = {
    BaseVa: int64
    SizeBytes: int64
    State: int64
    Perm: PagePerm
}

[<RequireQualifiedAccess>]
type ThreadState =
    | Ready
    | BlockedOnFutex of int64
    | Exited of int64
    | Killed

type FaultDelivery =
    | DeliverToUpcall of handlerVa: int64 * faultLocation: int64 * errorCode: int64
    | PropagateFault

// Signal numbers (x86-64 POSIX/Linux numbering) and ABI constants matching
// user/dotnet-pal/rbt_pal.h byte-for-byte.
[<Literal>]
let sigIll = 4
[<Literal>]
let sigTrap = 5
[<Literal>]
let sigBus = 7
[<Literal>]
let sigFpe = 8
[<Literal>]
let sigUsr1 = 10
[<Literal>]
let sigSegv = 11
[<Literal>]
let sigUsr2 = 12
[<Literal>]
let sigAlrm = 14
[<Literal>]
let sigMax = 31
[<Literal>]
let sigTableSize = 32

[<Literal>]
let saSiginfo = 0x00000004L
[<Literal>]
let ucontextMagic = 0x5242545543545831L // "RBTUCTX1"
[<Literal>]
let ucontextVersion = 1
[<Literal>]
let ucontextSize = 208
[<Literal>]
let siginfoSize = 48
[<Literal>]
let sigRedZoneBytes = 128L
[<Literal>]
let userCs32 = 0x23L
[<Literal>]
let userCs64 = 0x33L
[<Literal>]
let userCs = 0x33L
[<Literal>]
let userSs = 0x2BL
[<Literal>]
let compat32VaLimit = 0x100000000L // 4 GiB (PML4[0] low-VA boundary for WoW64 CS=0x23)

let isValidUserCs (cs: int64) : bool = cs = userCs64 || cs = userCs32
let isValidUserSs (ss: int64) : bool = ss = userSs || ss = 0x1BL
let isCompat32UserVa (va: int64) : bool = va >= minCanonicalUserVa && va < compat32VaLimit
// User arithmetic flags (CF|PF|AF|ZF|SF|DF|OF) and forced bits (IF|Reserved1).
// Privileged/system bits (IOPL, NT, VM, VIF, VIP, RF, AC, TF, ID) are always stripped.
[<Literal>]
let rflagsUserSafeMask = 0x00000CD5L
[<Literal>]
let rflagsForcedBits = 0x00000202L
[<Literal>]
let supportedSignalMask =
    (1L <<< sigIll)
    ||| (1L <<< sigTrap)
    ||| (1L <<< sigBus)
    ||| (1L <<< sigFpe)
    ||| (1L <<< sigUsr1)
    ||| (1L <<< sigSegv)
    ||| (1L <<< sigUsr2)
    ||| (1L <<< sigAlrm)

type SigAction = {
    HandlerVa: int64
    RestorerVa: int64
    Flags: int64
    Mask: int64
}

let emptySigAction : SigAction = {
    HandlerVa = 0L
    RestorerVa = 0L
    Flags = 0L
    Mask = 0L
}

type UContext = {
    Magic: int64
    Version: int
    Signo: int
    Rax: int64
    Rbx: int64
    Rcx: int64
    Rdx: int64
    Rsi: int64
    Rdi: int64
    Rbp: int64
    Rsp: int64
    R8: int64
    R9: int64
    R10: int64
    R11: int64
    R12: int64
    R13: int64
    R14: int64
    R15: int64
    Rip: int64
    Rflags: int64
    Cs: int64
    Ss: int64
    FaultAddr: int64
    ErrCode: int64
    SigMask: int64
    Reserved: int64
}

type SigInfo = {
    SiSigno: int
    SiErrno: int
    SiCode: int
    SiTid: int
    SiAddr: int64
    SiErrCode: int64
    SiValue: int64
    Reserved: int64
}

type SignalFrameLayout = {
    RetSlotVa: int64
    UContextVa: int64
    SigInfoVa: int64
    FrameHiVa: int64
}

type SegmentSpec = {
    UserVa: int64
    Pages: int
    Kind: SegmentKind
    InitialBytes: byte[] option
}

/// Callback invoked on ring-3 SYSCALL with (rax, rdi, rsi, rdx, r10, r8, r9) -> rax.
type SyscallHandler = int64 -> int64 -> int64 -> int64 -> int64 -> int64 -> int64 -> int64

type UserProcessStop =
    | SyscallReturn of int64
    | Preempted
    | Exited of int64
    | Faulted of vector: int * errorCode: int64 * faultLocation: int64
    | Killed

/// Delegated supervision authority carried by a supervised domain.
/// `SupvChooseBroker` lets it derive children bound to a different endpoint. No right
/// removes supervision: an ordinary `derive` always inherits the parent's binding.
type SupervisionRights = {
    SupvChooseBroker: bool
}

/// Vector reported by `Faulted` when a supervised subject cannot run because its broker
/// endpoint is dead or revoked. Terminal for that subject.
[<Literal>]
let supervisionFaultVector = -3

#if HOST_TEST
type KernelPage = int64
type SupervisionCell = int64[]
#else
type KernelPage = KPtr
type SupervisionCell = KPtr
#endif

/// Authority to delegate address spaces to one supervising host. Held by their owner.
type SupervisionOwner = private { mutable OwnerCell: SupervisionCell }

/// The other end: authority to execute only what the owner has delegated and not withdrawn.
/// Issued once per owner. Copying the record into the host's heap moves the lease.
type SupervisionLease = private { mutable LeaseCell: SupervisionCell }

/// One delegated target, as claimed through a lease. The serial is never reused by its owner.
type SupvDelegation = private {
    DelegatedBy: SupervisionLease
    DelegatedSlot: int
    DelegatedSerial: int64
}

[<RequireQualifiedAccess>]
type SupervisedPhase =
    | Stalled   // endpoint queue was full; re-queued when the subject is next resumed
    | Queued
    | Delivered
    | Replied
    | Aborted

type SharedRegion = {
    Owner: Domain
    Pages: int
    mutable RefCount: int
    mutable RwMapCount: int
    mutable RxMapCount: int
    mutable Sealed: bool
    mutable HandleLive: bool
    mutable Freed: bool
    mutable FreeCount: int
#if HOST_TEST
    HostPages: byte[][]
#else
    Frames: KPtr[]
#endif
}

and Region = {
    UserVa: int64
    Pages: int
    mutable Kind: SegmentKind
    IsImplicitStack: bool
    Perms: PagePerm[]
    mutable DefaultPerm: PagePerm
    SparsePerms: ResizeArray<struct (int * int * PagePerm)>
    mutable CommittedPages: int
    mutable Shared: SharedRegion option
    SharedOffsetPages: int
#if HOST_TEST
    HostPages: byte[][]
    LazyHostPages: ResizeArray<struct (int * byte[])>
#else
    Frames: KPtr[]
#endif
}

and Domain = {
    mutable Generation: int64
    mutable Parent: Domain option
    mutable MemBudgetPages: int
    mutable MaxProcesses: int
    mutable MaxThreads: int
    mutable UsedPages: int
    mutable UsedProcesses: int
    mutable UsedThreads: int
    Rights: DomainRights
    mutable Active: bool
    Children: ResizeArray<Domain>
    Processes: ResizeArray<UserProc>
    SharedRegions: ResizeArray<SharedRegion>
    mutable Mark: int
    mutable NextSpaceId: int64
    /// Fixed at derivation, before the domain is published; never rebound.
    Supervision: SupervisionBinding option
#if !HOST_TEST
    mutable Gate: Ring3Gate option
#endif
}

/// Shared address-space state separated from per-thread execution state (`UserThread`).
/// Multiple `UserThread`s may execute concurrently on BSP + APs against one `AddressSpace`,
/// synchronized via its spinlock, `ActiveCpuMask` bitmask, `TlbGen` generation counter,
/// and per-bucket futex wait queues keyed on `(AddressSpace.Id, userVa)`.
and AddressSpace = {
    Id: int64
    mutable Generation: int64
    mutable Owner: Domain
    Regions: ResizeArray<Region>
    mutable PageCount: int
    mutable Alive: bool
    mutable ActiveCpuMask: int64
    mutable TlbGen: int64
    mutable ShootdownCount: int64
    mutable ShootdownAcks: int64
    mutable ExceptionHandlerVa: int64
    FutexBuckets: ResizeArray<FutexWaiter>[]
#if HOST_TEST
    SpaceLock: obj
    mutable SpaceLockOwner: int
    FutexLocks: obj[]
#else
    mutable Root: KPtr
    /// Raw non-moving page shared across all CPUs:
    ///   +0:  AddressSpace spinlock
    ///   +8:  ActiveCpuMask (bit c = CPU c running ring-3 in this CR3)
    ///   +16: TlbGen (monotonic TLB generation)
    ///   +24: ShootdownCount
    ///   +32: ShootdownAcks
    ///   +40: ExceptionHandlerVa
    ///   +64..575: 64 per-bucket futex SpinLock words (8 bytes each)
    mutable RawMeta: KPtr
    mutable SyncedSupervisorEpoch: int64
#endif
}

and FutexWaiter = {
    SpaceId: int64
    mutable UserVa: int64
    Thread: UserThread
    Bitset: uint32
    DeadlineUs: int64
    mutable Woken: bool
    mutable TimedOut: bool
    mutable Cancelled: bool
}

and UserProc = {
    Space: AddressSpace
    mutable Generation: int64
    mutable Owner: Domain
    Regions: ResizeArray<Region>
    EntryVa: int64
    StackVa: int64
    mutable PageCount: int
    mutable Alive: bool
    mutable Running: bool
    mutable InSyscall: bool
    mutable Mark: int
    Threads: ResizeArray<UserThread>
    mutable NextThreadId: int
    mutable LiveThreadCount: int
    mutable FsBase: int64
    mutable GsBase: int64
    mutable ExceptionStackTop: int64
    mutable ExceptionStackSize: int64
    mutable InExceptionHandler: bool
    mutable FaultUpcallVa: int64 option
    mutable InFaultUpcall: bool
    SigHandlers: SigAction[]
    /// Binding captured from the owner at spawn; survives reparenting.
    Supervision: SupervisionBinding option
    /// Kernel-assigned identity, unique within the supervising endpoint (0 = unsupervised).
    SupvSubjectId: int64
    /// Continuation of the main register state while its SYSCALL awaits a reply.
    mutable SupvPending: SupervisedCall option
    /// Endpoints this process owns as a broker.
    SupvEndpoints: ResizeArray<SupervisorEndpoint>
#if HOST_TEST
    HostStatusPage: byte[]
#else
    mutable Root: KPtr
    mutable State: KPtr
    mutable StatusPage: KPtr
    mutable Gate: Ring3Gate option
    mutable SyncedSupervisorEpoch: int64
#endif
}

and UserThread = {
    Id: int
    Space: AddressSpace
    UserProc: UserProc
    Generation: int64
    EntryVa: int64
    StackVa: int64
    Arg0: int64
    mutable FsBase: int64
    mutable GsBase: int64
    mutable ExceptionRip: int64
    mutable ExceptionStackTop: int64
    mutable ExceptionStackSize: int64
    mutable InExceptionHandler: bool
    mutable RunningCpu: int
    mutable LastTlbGen: int64
    mutable State: ThreadState
    mutable FutexWaiter: FutexWaiter option
    mutable FutexTimedOut: bool
    mutable PendingSignals: int64
    mutable SignalMask: int64
    mutable InSignalFrame: bool
    /// Continuation of this thread while its SYSCALL awaits a reply.
    mutable SupvPending: SupervisedCall option
#if !HOST_TEST
    mutable HwState: KPtr
#endif
}

/// Where an endpoint's traps go: a mailbox page inside a broker process, or synchronously
/// to the kernel host holding the lease for one delegated target.
and SupvDelivery =
    private
    | ToMailbox of broker: UserProc * brokerGeneration: int64 * mailboxVa: int64
    | ToHolder of SupvDelegation

/// Opaque supervision capability. Holding it is the authority to bind subjects to that
/// supervisor and to answer their traps. Both deliveries share one lifecycle: issue,
/// generation-bound admission, single consumption, abort and revocation.
and SupervisorEndpoint = private {
    SupvDelivery: SupvDelivery
    mutable SupvLive: bool
    mutable SupvNextTicket: int64
    mutable SupvNextSubject: int64
    SupvQueue: ResizeArray<SupervisedCall>
    mutable SupvInFlight: SupervisedCall option
    mutable SupvPublishedTicket: int64
    mutable SupvRejected: int64
    mutable SupvMark: int
}

/// One trap. Kernel-resident; brokers only ever see a copy of the context.
and SupervisedCall = private {
    SupvTicket: int64
    SupvEndpoint: SupervisorEndpoint
    SupvCaller: UserProc
    SupvCallerGeneration: int64
    SupvThreadId: int
    /// Why the caller stopped: `trapFault`, `trapSyscall` or `trapInterrupted`.
    SupvReason: int
    /// Mailbox payload. A lease holder reads the stopped thread's own state instead.
    SupvContext: UContext option
    mutable SupvServed: bool
    mutable SupvPhase: SupervisedPhase
    mutable SupvResult: int64
}

and SupervisionBinding = private {
    SupvBoundTo: SupervisorEndpoint
    SupvRights: SupervisionRights
}

/// The lease holder's side: the domain its delegated children are carved from.
type DelegatedSupervisor = private {
    HolderLease: SupervisionLease
    HolderDomain: Domain
}

/// One process executing a delegated target in a fresh root of its own.
type DelegatedChild = private {
    ChildDomain: Domain
    ChildProcess: UserProc
    ChildEndpoint: SupervisorEndpoint
}

type DelegatedThread = private {
    TrappedThread: UserThread
    TrapEndpoint: SupervisorEndpoint
}

type AdoptCap = {
    Target: Domain
    Generation: int64
    MaxPages: int
    MaxProcesses: int
    SingleUse: bool
    mutable Used: bool
    mutable Active: bool
}

// Physical identity check for tree nodes without global counters or obj.ReferenceEquals.
let private sameDomain (a: Domain) (b: Domain) : bool =
    let saved = a.Mark
    a.Mark <- saved + 1
    let same = b.Mark = a.Mark
    a.Mark <- saved
    same

let private sameProcess (a: UserProc) (b: UserProc) : bool =
    let saved = a.Mark
    a.Mark <- saved + 1
    let same = b.Mark = a.Mark
    a.Mark <- saved
    same

let private findChildIndex (parent: Domain) (child: Domain) : int =
    let mutable idx = -1
    let mutable i = 0
    while i < parent.Children.Count && idx < 0 do
        if sameDomain parent.Children.[i] child then idx <- i
        i <- i + 1
    idx

let private findProcessIndex (owner: Domain) (sb: UserProc) : int =
    let mutable idx = -1
    let mutable i = 0
    while i < owner.Processes.Count && idx < 0 do
        if sameProcess owner.Processes.[i] sb then idx <- i
        i <- i + 1
    idx

/// Returns true if `candidate` is `ancestor` itself or any descendant of `ancestor`.
let private isInSubtree (ancestor: Domain) (candidate: Domain) : bool =
    let stack = ResizeArray<Domain>()
    stack.Add ancestor
    let mutable found = false
    while stack.Count > 0 && not found do
        let top = stack.Count - 1
        let cur = stack.[top]
        stack.RemoveAt top
        if sameDomain cur candidate then
            found <- true
        else
            for i = 0 to cur.Children.Count - 1 do
                stack.Add cur.Children.[i]
    found

let private domainChainActive (d: Domain) : bool =
    let mutable cur = Some d
    let mutable active = true
    let mutable doneWalk = false
    while not doneWalk do
        match cur with
        | None -> doneWalk <- true
        | Some node ->
            if not node.Active then
                active <- false
                doneWalk <- true
            else
                cur <- node.Parent
    active

let private checkAdoptLive (cap: AdoptCap) : bool =
    cap.Active &&
    cap.Target.Active &&
    cap.Generation = cap.Target.Generation &&
    (not cap.SingleUse || not cap.Used) &&
    domainChainActive cap.Target

let private rightsAttenuated (parent: DomainRights) (child: DomainRights) : bool =
    (not child.CanDerive || parent.CanDerive) &&
    (not child.CanSpawn || parent.CanSpawn) &&
    (not child.CanHandover || parent.CanHandover)

// ---- Delegation cells -------------------------------------------------------
//
// An owner and its supervising host have separate heaps, so what they share is one
// supervisor-only page of 64-bit words. Only the owner writes targets and serials; the host
// only claims a slot. Both run on the BSP and never touch the cell concurrently.

let private cellRefs = 0
let private cellLive = 1
let private cellMaxChildren = 2
let private cellMaxThreads = 3
let private cellUsedThreads = 4
let private cellNextSerial = 5
let private cellLeased = 6
// Page accounting: what was taken for this owner's delegations, and what the allocator took
// back. Only the holder writes these while it has the lease, and only the owner otherwise.
let private cellRootsCharged = 7
let private cellRootsFreed = 8
let private cellPagesCharged = 9
let private cellPagesFreed = 10
let private cellWorkerCharged = 11
let private cellWorkerFreed = 12
// Per slot: serial (0 = vacant), target root, thread budget, claimed by the host.
let private slotSerial = 0
let private slotTarget = 1
let private slotThreads = 2
let private slotClaimed = 3
let private cellSlot (slot: int) (word: int) : int = 16 + slot * 4 + word
[<Literal>]
let private cellSlotLimit = 124

/// Kernel pages owned by a fresh delegated root (PML4 + private PDPT/PD pages)
/// and by each thread (register state). Borrowed tables are never charged here.
#if HOST_TEST
let private delegatedRootPages () : int = 2
#else
let private delegatedRootPages () : int = umAddressSpacePages ()
#endif
[<Literal>]
let private delegatedThreadPages = 1
/// Keeps a holder's whole page budget well inside an int.
[<Literal>]
let private supervisedThreadLimit = 1048576

#if HOST_TEST
let private noPage : KernelPage = 0L
let private noCell : SupervisionCell = Array.zeroCreate<int64> 0
let private cellMissing (cell: SupervisionCell) : bool = cell.Length = 0
let private cellNew () : SupervisionCell = Array.zeroCreate<int64> 512
let private cellFree (_cell: SupervisionCell) : bool = true
let private cellGet (cell: SupervisionCell) (word: int) : int64 = cell.[word]
let private cellSet (cell: SupervisionCell) (word: int) (value: int64) : unit = cell.[word] <- value
let private pageWord (page: KernelPage) : int64 = page
let private onSupervisorCpu () : bool = true
#else
let private noPage : KernelPage = kptrNull
let private noCell : SupervisionCell = kptrNull
let private cellMissing (cell: SupervisionCell) : bool = cell = kptrNull
let private cellNew () : SupervisionCell = umTryNewPage ()
let private cellFree (cell: SupervisionCell) : bool = pageTryFreeK cell
let private cellGet (cell: SupervisionCell) (word: int) : int64 = kRd64 cell (word * 8<bytes>)
let private cellSet (cell: SupervisionCell) (word: int) (value: int64) : unit = kWr64 cell (word * 8<bytes>) value
let private pageWord (page: KernelPage) : int64 =
    if page = kptrNull then 0L else int64 (paddrOfKva page)
let private onSupervisorCpu () : bool = cpuIndex () = 0
#endif

let private cellUsable (cell: SupervisionCell) : bool =
    onSupervisorCpu () && not (cellMissing cell) && cellGet cell cellLive = 1L

/// Occupied slot whose `word` holds `value`, or -1.
let private cellFind (cell: SupervisionCell) (word: int) (value: int64) : int =
    let mutable found = -1
    if value <> 0L && cellUsable cell then
        for slot = 0 to int (cellGet cell cellMaxChildren) - 1 do
            if cellGet cell (cellSlot slot slotSerial) <> 0L && cellGet cell (cellSlot slot word) = value then
                found <- slot
    found

/// Drop one reference. True if it was the last and the allocator took the cell back.
let private cellRelease (cell: SupervisionCell) : bool =
    if cellMissing cell then false
    else
        let refs = cellGet cell cellRefs - 1L
        cellSet cell cellRefs refs
        refs = 0L && cellFree cell

let private cellAdd (cell: SupervisionCell) (word: int) (count: int) : unit =
    if count <> 0 && not (cellMissing cell) then cellSet cell word (cellGet cell word + int64 count)

/// Whether the owner still delegates `serial` in `slot`. Reads only the shared cell, so a
/// proc without the holder's heap may ask while the holder keeps its lease.
let delegationCurrent (cell: SupervisionCell) (slot: int) (serial: int64) : bool =
    cellUsable cell && serial <> 0L && cellGet cell (cellSlot slot slotSerial) = serial

let private delegationLive (d: SupvDelegation) : bool =
    delegationCurrent d.DelegatedBy.LeaseCell d.DelegatedSlot d.DelegatedSerial

/// Create the authority to delegate at most `maxChildren` live targets, which between them
/// may run at most `maxThreads` threads.
let createSupervisionOwner (maxChildren: int) (maxThreads: int) : SupervisionOwner option =
    if not (onSupervisorCpu ()) || maxChildren < 1 || maxChildren > cellSlotLimit ||
       maxThreads < 1 || maxThreads > supervisedThreadLimit then None
    else
        let cell = cellNew ()
        if cellMissing cell then None
        else
            cellSet cell cellRefs 1L
            cellSet cell cellLive 1L
            cellSet cell cellMaxChildren (int64 maxChildren)
            cellSet cell cellMaxThreads (int64 maxThreads)
            cellSet cell cellNextSerial 1L
            cellSet cell cellPagesCharged 1L // the cell itself
            Some { OwnerCell = cell }

/// Issue the owner's only lease. The holder must release it.
let leaseSupervision (owner: SupervisionOwner) : SupervisionLease option =
    let cell = owner.OwnerCell
    if not (cellUsable cell) || cellGet cell cellLeased <> 0L then None
    else
        cellSet cell cellLeased 1L
        cellSet cell cellRefs (cellGet cell cellRefs + 1L)
        Some { LeaseCell = cell }

let releaseSupervisionLease (lease: SupervisionLease) : unit =
    let cell = lease.LeaseCell
    lease.LeaseCell <- noCell
    cellRelease cell |> ignore

/// Delegate one mapped address space with a thread budget. Returns its serial, or 0.
/// `target` must stay allocated until it is withdrawn and the holder has torn down.
let delegateChild (owner: SupervisionOwner) (target: KernelPage) (maxThreads: int) : int64 =
    let cell = owner.OwnerCell
    let root = pageWord target
    if root = 0L || maxThreads < 1 || not (cellUsable cell) || cellFind cell slotTarget root >= 0 then 0L
    elif int64 maxThreads > cellGet cell cellMaxThreads - cellGet cell cellUsedThreads then 0L
    else
        let limit = int (cellGet cell cellMaxChildren)
        let mutable slot = 0
        while slot < limit && cellGet cell (cellSlot slot slotSerial) <> 0L do slot <- slot + 1
        if slot = limit then 0L
        else
            let serial = cellGet cell cellNextSerial
            cellSet cell cellNextSerial (serial + 1L)
            cellSet cell cellUsedThreads (cellGet cell cellUsedThreads + int64 maxThreads)
            cellSet cell (cellSlot slot slotTarget) root
            cellSet cell (cellSlot slot slotThreads) (int64 maxThreads)
            cellSet cell (cellSlot slot slotClaimed) 0L
            cellSet cell (cellSlot slot slotSerial) serial
            serial

/// Withdraw one target. Its endpoint is dead from here on, so no trap can be answered.
let withdrawChild (owner: SupervisionOwner) (serial: int64) : bool =
    let cell = owner.OwnerCell
    let slot = cellFind cell slotSerial serial
    if slot < 0 then false
    else
        cellSet cell cellUsedThreads (cellGet cell cellUsedThreads - cellGet cell (cellSlot slot slotThreads))
        for word = 0 to 3 do cellSet cell (cellSlot slot word) 0L
        true

/// Withdraw every target at once and refuse new ones.
let revokeSupervision (owner: SupervisionOwner) : unit =
    if not (cellMissing owner.OwnerCell) then cellSet owner.OwnerCell cellLive 0L

let releaseSupervisionOwner (owner: SupervisionOwner) : unit =
    revokeSupervision owner
    let cell = owner.OwnerCell
    owner.OwnerCell <- noCell
    cellRelease cell |> ignore

#if !HOST_TEST
/// What an owner's delegations took from the allocator, and what it took back. `Pages`
/// includes the roots' own pages and the shared cell, but not the worker's page.
type SupervisionAccount = {
    RootsCharged: int64
    RootsFreed: int64
    PagesCharged: int64
    PagesFreed: int64
    WorkerCharged: int64
    WorkerFreed: int64
}

/// `releaseSupervisionOwner`, returning the final account. Call it after the holder has
/// released its lease: until then the cell, at least, is outstanding.
let retireSupervisionOwner (owner: SupervisionOwner) : SupervisionAccount =
    revokeSupervision owner
    let cell = owner.OwnerCell
    owner.OwnerCell <- noCell
    let count word = if cellMissing cell then 0L else cellGet cell word
    // Read the counters first: the last release frees the page that holds them.
    let rootsCharged = count cellRootsCharged
    let rootsFreed = count cellRootsFreed
    let pagesCharged = count cellPagesCharged
    let pagesFreed = count cellPagesFreed
    let workerCharged = count cellWorkerCharged
    let workerFreed = count cellWorkerFreed
    let cellFreed = if cellRelease cell then 1L else 0L
    { RootsCharged = rootsCharged; RootsFreed = rootsFreed
      PagesCharged = pagesCharged; PagesFreed = pagesFreed + cellFreed
      WorkerCharged = workerCharged; WorkerFreed = workerFreed }

/// Everything charged was freed. An empty account proves nothing, so it is not balanced.
let supervisionBalanced (a: SupervisionAccount) : bool =
    a.PagesCharged > 0L && a.RootsCharged = a.RootsFreed &&
    a.PagesCharged = a.PagesFreed && a.WorkerCharged = a.WorkerFreed
#endif

// ---- Syscall supervision: capability state ---------------------------------

let private sameEndpoint (a: SupervisorEndpoint) (b: SupervisorEndpoint) : bool =
    let saved = a.SupvMark
    a.SupvMark <- saved + 1
    let same = b.SupvMark = a.SupvMark
    a.SupvMark <- saved
    same

let private newEndpoint (delivery: SupvDelivery) : SupervisorEndpoint =
    {
        SupvDelivery = delivery
        SupvLive = true
        SupvNextTicket = 1L
        SupvNextSubject = 1L
        SupvQueue = ResizeArray<SupervisedCall>()
        SupvInFlight = None
        SupvPublishedTicket = 0L
        SupvRejected = 0L
        SupvMark = 0
    }

/// True while `ep` is unrevoked and its supervisor is the one it was created for: the same
/// broker generation in a live domain chain, or a delegation the owner has not withdrawn.
let supervisorEndpointActive (ep: SupervisorEndpoint) : bool =
    ep.SupvLive &&
    (match ep.SupvDelivery with
     | ToMailbox (broker, generation, _) ->
        broker.Alive && broker.Generation = generation && domainChainActive broker.Owner
     | ToHolder delegation -> delegationLive delegation)

/// Permanently revoke an endpoint. Undelivered and unanswered callers never resume:
/// their next resume reports `Faulted (supervisionFaultVector, _, _)`.
let revokeSupervisorEndpoint (ep: SupervisorEndpoint) : unit =
    ep.SupvLive <- false
    ep.SupvInFlight <- None
    ep.SupvQueue.Clear()

/// Invalidate a caller's continuation (caller killed or exited), so a late reply is stale.
let private supvAbort (pending: SupervisedCall option) : unit =
    match pending with
    | None -> ()
    | Some call ->
        call.SupvPhase <- SupervisedPhase.Aborted
        let ep = call.SupvEndpoint
        match ep.SupvInFlight with
        | Some cur when cur.SupvTicket = call.SupvTicket -> ep.SupvInFlight <- None
        | _ -> ()

/// A fault can be retried but not answered.
let private trapFault = 0
/// A SYSCALL can be serviced once and answered.
let private trapSyscall = 1
/// An interruption asked nothing of the holder: it can only be reloaded.
let private trapInterrupted = 2

/// The only constructor of a trap. `ticket` must be at least `ep.SupvNextTicket`, so no
/// ticket is ever issued twice on an endpoint.
let private supvIssue (ep: SupervisorEndpoint) (ticket: int64) (caller: UserProc) (threadId: int)
                      (reason: int) (context: UContext option) : SupervisedCall =
    ep.SupvNextTicket <- ticket + 1L
    {
        SupvTicket = ticket
        SupvEndpoint = ep
        SupvCaller = caller
        SupvCallerGeneration = caller.Generation
        SupvThreadId = threadId
        SupvReason = reason
        SupvContext = context
        SupvServed = false
        SupvPhase = SupervisedPhase.Stalled
        SupvResult = 0L
    }

/// Whether `ticket` names this delivered, unanswered trap of a caller that still exists,
/// on an endpoint that is still live. A ticket alone never selects a trap.
let private supvAdmits (call: SupervisedCall) (ticket: int64) : bool =
    call.SupvTicket = ticket &&
    (match call.SupvPhase with
     | SupervisedPhase.Delivered -> true
     | _ -> false) &&
    call.SupvCaller.Alive &&
    call.SupvCaller.Generation = call.SupvCallerGeneration &&
    supervisorEndpointActive call.SupvEndpoint

/// The only way to answer a trap. Call it only after `supvAdmits`, which no longer admits the
/// call afterwards: that makes every ticket single-use.
let private supvCommitReply (call: SupervisedCall) (result: int64) : unit =
    call.SupvResult <- result
    call.SupvPhase <- SupervisedPhase.Replied

/// Answer one trap, at most once. Anything else (stale, duplicate, undelivered, other
/// endpoint) is counted and has no other effect. `reloadDelegatedPair` answers two at once.
let private supvConsume (ep: SupervisorEndpoint) (pending: SupervisedCall option) (ticket: int64) (result: int64) : bool =
    match pending with
    | Some call when supvAdmits call ticket ->
        supvCommitReply call result
        true
    | _ ->
        ep.SupvRejected <- ep.SupvRejected + 1L
        false

let private supervisionLive (binding: SupervisionBinding option) : bool =
    match binding with
    | None -> true
    | Some b -> supervisorEndpointActive b.SupvBoundTo

/// Whether something carrying `subject` may live under a domain carrying `target`.
/// An unsupervised target admits anything, because the subject keeps its own binding.
/// A supervised target admits only what it could itself have derived. The relation is
/// transitive, so checking a subtree's root covers the whole subtree.
let private supervisionAdmits (target: SupervisionBinding option) (subject: SupervisionBinding option) : bool =
    match target with
    | None -> true
    | Some t ->
        match subject with
        | None -> false
        | Some s ->
            (t.SupvRights.SupvChooseBroker || sameEndpoint t.SupvBoundTo s.SupvBoundTo) &&
            (t.SupvRights.SupvChooseBroker || not s.SupvRights.SupvChooseBroker)

let private supvNextSubjectId (binding: SupervisionBinding option) : int64 =
    match binding with
    | None -> 0L
    | Some b ->
        let id = b.SupvBoundTo.SupvNextSubject
        b.SupvBoundTo.SupvNextSubject <- id + 1L
        id

/// Create a root capability domain with full rights and explicit thread budget.
let createRootWithThreads (memBudgetPages: int) (maxProcesses: int) (maxThreads: int) : Domain =
    {
        Generation = 1L
        Parent = None
        MemBudgetPages = if memBudgetPages < 0 then 0 else memBudgetPages
        MaxProcesses = if maxProcesses < 0 then 0 else maxProcesses
        MaxThreads = if maxThreads < 0 then 0 else maxThreads
        UsedPages = 0
        UsedProcesses = 0
        UsedThreads = 0
        Rights = { CanDerive = true; CanSpawn = true; CanHandover = true }
        Active = true
        Children = ResizeArray<Domain>()
        Processes = ResizeArray<UserProc>()
        SharedRegions = ResizeArray<SharedRegion>()
        Mark = 0
        NextSpaceId = 1L
        Supervision = None
#if !HOST_TEST
        Gate = None
#endif
    }

/// Create a root capability domain with full rights and the specified budgets.
let createRoot (memBudgetPages: int) (maxProcesses: int) : Domain =
    let defaultThreads = max 1 (maxProcesses * 8)
    createRootWithThreads memBudgetPages maxProcesses defaultThreads

#if !HOST_TEST
/// Attach a Ring3Gate explicitly to a domain (propagated to newly derived children
/// and newly spawned user processes). No global gate is stored.
let bindGate (d: Domain) (gate: Ring3Gate) : Result<unit, UserProcessError> =
    if not (domainChainActive d) then Error Revoked
    else
        d.Gate <- Some gate
        Ok ()

/// Create a root domain with an explicitly bound Ring3Gate.
let createRootWithGate (gate: Ring3Gate) (memBudgetPages: int) (maxProcesses: int) : Domain =
    let root = createRoot memBudgetPages maxProcesses
    root.Gate <- Some gate
    root
#endif

let private deriveBound
    (parent: Domain)
    (memPages: int)
    (maxProcesses: int)
    (maxThreads: int)
    (rights: DomainRights)
    (binding: SupervisionBinding option)
    : Result<Domain, UserProcessError> =
    if not (domainChainActive parent) then Error Revoked
    elif not (supervisionLive binding) then Error Revoked
    elif not (supervisionAdmits parent.Supervision binding) then Error Denied
    elif not parent.Rights.CanDerive then Error Denied
    elif not (rightsAttenuated parent.Rights rights) then Error Denied
    elif memPages < 0 || maxProcesses < 0 || maxThreads < 0 then Error Denied
    elif memPages > parent.MemBudgetPages - parent.UsedPages then Error BudgetExceeded
    elif maxProcesses > parent.MaxProcesses - parent.UsedProcesses then Error ProcessLimitExceeded
    elif maxThreads > parent.MaxThreads - parent.UsedThreads then Error BudgetExceeded
    else
        let child = {
            Generation = 1L
            Parent = Some parent
            MemBudgetPages = memPages
            MaxProcesses = maxProcesses
            MaxThreads = maxThreads
            UsedPages = 0
            UsedProcesses = 0
            UsedThreads = 0
            Rights = rights
            Active = true
            Children = ResizeArray<Domain>()
            Processes = ResizeArray<UserProc>()
            SharedRegions = ResizeArray<SharedRegion>()
            Mark = 0
            NextSpaceId = 1L
            Supervision = binding
#if !HOST_TEST
            Gate = parent.Gate
#endif
        }
        parent.UsedPages <- parent.UsedPages + memPages
        parent.UsedProcesses <- parent.UsedProcesses + maxProcesses
        parent.UsedThreads <- parent.UsedThreads + maxThreads
        parent.Children.Add child
        Ok child

/// Strictly carve a child domain's page, process, and thread budgets and attenuated
/// rights out of `parent`. Any supervision binding is inherited unchanged.
let deriveWithThreads
    (parent: Domain)
    (memPages: int)
    (maxProcesses: int)
    (maxThreads: int)
    (rights: DomainRights)
    : Result<Domain, UserProcessError> =
    deriveBound parent memPages maxProcesses maxThreads rights parent.Supervision

/// Derive a child whose every process traps its SYSCALLs to `endpoint`. The binding is in
/// place before the child is published. A supervised parent may only keep its own endpoint
/// (with equal or fewer supervision rights) unless it holds `SupvChooseBroker`.
let deriveSupervisedWithThreads
    (parent: Domain)
    (memPages: int)
    (maxProcesses: int)
    (maxThreads: int)
    (rights: DomainRights)
    (endpoint: SupervisorEndpoint)
    (supervision: SupervisionRights)
    : Result<Domain, UserProcessError> =
    let binding = { SupvBoundTo = endpoint; SupvRights = supervision }
    deriveBound parent memPages maxProcesses maxThreads rights (Some binding)

/// `deriveSupervisedWithThreads` with the same default thread budget as `derive`.
let deriveSupervised
    (parent: Domain)
    (memPages: int)
    (maxProcesses: int)
    (rights: DomainRights)
    (endpoint: SupervisorEndpoint)
    (supervision: SupervisionRights)
    : Result<Domain, UserProcessError> =
    let remaining = max 0 (parent.MaxThreads - parent.UsedThreads)
    let threads = min (max 1 (maxProcesses * 8)) remaining
    deriveSupervisedWithThreads parent memPages maxProcesses threads rights endpoint supervision

/// Supervision rights held by `d`, or None when it is unsupervised.
let domainSupervisionRights (d: Domain) : SupervisionRights option =
    match d.Supervision with
    | None -> None
    | Some b -> Some b.SupvRights

/// Strictly carve a child domain's budget and attenuated rights out of `parent`.
/// Defaults `maxThreads` to `max 1 (maxProcesses * 8)`, capped to parent's remaining thread budget.
let derive
    (parent: Domain)
    (memPages: int)
    (maxProcesses: int)
    (rights: DomainRights)
    : Result<Domain, UserProcessError> =
    let remainingThreads = parent.MaxThreads - parent.UsedThreads
    let requestedThreads = max 1 (maxProcesses * 8)
    let cappedThreads = if remainingThreads <= 0 then 0 else min requestedThreads remainingThreads
    deriveWithThreads parent memPages maxProcesses cappedThreads rights

/// Mint a revocable adoption capability bound to `target`'s current generation.
let mintAdopt
    (target: Domain)
    (maxPages: int)
    (maxProcesses: int)
    (singleUse: bool)
    : Result<AdoptCap, UserProcessError> =
    if not (domainChainActive target) then Error Revoked
    elif maxPages < 0 || maxProcesses < 0 then Error Denied
    else
        Ok {
            Target = target
            Generation = target.Generation
            MaxPages = maxPages
            MaxProcesses = maxProcesses
            SingleUse = singleUse
            Used = false
            Active = true
        }

/// Revoke an adoption capability immediately.
let revokeAdopt (cap: AdoptCap) : unit =
    cap.Active <- false

// ---- AddressSpace SMP lock, ActiveCpuMask, TLB shootdown & Futex cancel ----

let private rootDomainOf (d: Domain) : Domain =
    let mutable cur = d
    let mutable keep = true
    while keep do
        match cur.Parent with
        | Some p -> cur <- p
        | None -> keep <- false
    cur

let private allocSpaceId (d: Domain) : int64 =
    let root = rootDomainOf d
    let id = root.NextSpaceId
    root.NextSpaceId <- id + 1L
    id

#if HOST_TEST
/// Non-reentrant AddressSpace lock in HOST_TEST: fails immediately if the
/// current thread attempts to re-enter spaceLock, matching kernel spinLockK.
let private spaceLock (space: AddressSpace) : unit =
    let tid = System.Threading.Thread.CurrentThread.ManagedThreadId
    if System.Threading.Volatile.Read(&space.SpaceLockOwner) = tid then
        failwith "DEADLOCK: non-reentrant spaceLock re-entered on same thread"
    System.Threading.Monitor.Enter space.SpaceLock
    System.Threading.Volatile.Write(&space.SpaceLockOwner, tid)

let private spaceUnlock (space: AddressSpace) : unit =
    System.Threading.Volatile.Write(&space.SpaceLockOwner, 0)
    System.Threading.Monitor.Exit space.SpaceLock

let addressSpaceActiveCpuMask (space: AddressSpace) : int64 =
    System.Threading.Volatile.Read(&space.ActiveCpuMask)

let addressSpaceTlbGen (space: AddressSpace) : int64 =
    System.Threading.Volatile.Read(&space.TlbGen)

/// Lock-free atomic bit set on `ActiveCpuMask` (zero spaceLock spin under IF=0).
let enterAddressSpaceCpu (space: AddressSpace) (cpu: int) : unit =
    if cpu >= 0 && cpu < 64 then
        let bit = 1L <<< cpu
        let mutable doneCas = false
        while not doneCas do
            let cur = System.Threading.Volatile.Read(&space.ActiveCpuMask)
            let next = cur ||| bit
            if System.Threading.Interlocked.CompareExchange(&space.ActiveCpuMask, next, cur) = cur then
                doneCas <- true

/// Lock-free atomic bit clear on `ActiveCpuMask` (zero spaceLock spin under IF=0).
let leaveAddressSpaceCpu (space: AddressSpace) (cpu: int) : unit =
    if cpu >= 0 && cpu < 64 then
        let clear = ~~~(1L <<< cpu)
        let mutable doneCas = false
        while not doneCas do
            let cur = System.Threading.Volatile.Read(&space.ActiveCpuMask)
            let next = cur &&& clear
            if System.Threading.Interlocked.CompareExchange(&space.ActiveCpuMask, next, cur) = cur then
                doneCas <- true

/// Increment `space.TlbGen` and snapshot `ActiveCpuMask` under `spaceLock`,
/// DROP `spaceLock` BEFORE issuing shootdown IPIs / waiting for acks.
let shootdownAddressSpace (space: AddressSpace) : int =
    spaceLock space
    let nextGen = space.TlbGen + 1L
    space.TlbGen <- nextGen
    let mask = System.Threading.Volatile.Read(&space.ActiveCpuMask)
    spaceUnlock space
    let self = currentCpuIndex ()
    let remoteMask = if self >= 0 && self < 64 then mask &&& ~~~(1L <<< self) else mask
    let acks =
        if remoteMask = 0L then 0
        else
            match hostShootdownHook with
            | Some hook -> hook space.Id nextGen mask
            | None ->
                let mutable cnt = 0
                for c = 0 to 63 do
                    if (remoteMask &&& (1L <<< c)) <> 0L then cnt <- cnt + 1
                cnt
    if remoteMask <> 0L then
        System.Threading.Interlocked.Increment(&space.ShootdownCount) |> ignore
        System.Threading.Interlocked.Add(&space.ShootdownAcks, int64 acks) |> ignore
    acks

let private futexBucketIndex (spaceId: int64) (userVa: int64) : int =
    let h = (spaceId * 0x9E3779B97F4A7C15L) ^^^ (userVa >>> 2)
    int ((h ^^^ (h >>> 16)) &&& int64 futexBucketMask)

let private futexLockBucket (space: AddressSpace) (bucket: int) : unit =
    System.Threading.Monitor.Enter space.FutexLocks.[bucket]

let private futexUnlockBucket (space: AddressSpace) (bucket: int) : unit =
    System.Threading.Monitor.Exit space.FutexLocks.[bucket]
#else
let private rawMetaActiveMaskOff = 8<bytes>
let private rawMetaTlbGenOff = 16<bytes>
let private rawMetaShootCountOff = 24<bytes>
let private rawMetaShootAcksOff = 32<bytes>
let private rawMetaExcHandlerOff = 40<bytes>
let private rawMetaFutexLockBase = 64

let private spaceLock (space: AddressSpace) : unit =
    if space.RawMeta <> kptrNull then
        spinLockK space.RawMeta

let private spaceUnlock (space: AddressSpace) : unit =
    if space.RawMeta <> kptrNull then
        spinUnlockK space.RawMeta

let addressSpaceActiveCpuMask (space: AddressSpace) : int64 =
    if space.RawMeta <> kptrNull then kRd64 space.RawMeta rawMetaActiveMaskOff
    else space.ActiveCpuMask

let addressSpaceTlbGen (space: AddressSpace) : int64 =
    if space.RawMeta <> kptrNull then kRd64 space.RawMeta rawMetaTlbGenOff
    else space.TlbGen

/// Lock-free atomic bit set on `ActiveCpuMask` (zero spaceLock spin under IF=0).
let enterAddressSpaceCpu (space: AddressSpace) (cpu: int) : unit =
    if cpu >= 0 && cpu < 64 then
        let bit = 1L <<< cpu
        if space.RawMeta <> kptrNull then
            kAtomicOr64 space.RawMeta rawMetaActiveMaskOff bit
        else
            space.ActiveCpuMask <- space.ActiveCpuMask ||| bit
        dmaRmb ()

/// Lock-free atomic bit clear on `ActiveCpuMask` (zero spaceLock spin under IF=0).
let leaveAddressSpaceCpu (space: AddressSpace) (cpu: int) : unit =
    if cpu >= 0 && cpu < 64 then
        let clear = ~~~(1L <<< cpu)
        dmaRmb ()
        if space.RawMeta <> kptrNull then
            kAtomicAnd64 space.RawMeta rawMetaActiveMaskOff clear
        else
            space.ActiveCpuMask <- space.ActiveCpuMask &&& clear

/// Bump `space.TlbGen` and snapshot `ActiveCpuMask` under `spaceLock`,
/// DROP `spaceLock` BEFORE sending LAPIC IPIs / waiting for acks.
/// Always flushes local TLB. Returns remote CPU ack count.
let shootdownAddressSpace (space: AddressSpace) : int =
    dmaRmb ()
    let mask =
        if space.RawMeta <> kptrNull then
            spaceLock space
            let nextGen = kRd64 space.RawMeta rawMetaTlbGenOff + 1L
            kWr64 space.RawMeta rawMetaTlbGenOff nextGen
            space.TlbGen <- nextGen
            let m = kRd64 space.RawMeta rawMetaActiveMaskOff
            spaceUnlock space
            m
        else
            space.TlbGen <- space.TlbGen + 1L
            space.ActiveCpuMask
    let self = currentCpuIndex ()
    let remoteMask = if self >= 0 && self < 64 then mask &&& ~~~(1L <<< self) else mask
    let acks = pageTlbShootdownMask remoteMask
    if remoteMask <> 0L then
        if space.RawMeta <> kptrNull then
            let sc = kAtomicXadd64 space.RawMeta rawMetaShootCountOff 1L + 1L
            let sa = kAtomicXadd64 space.RawMeta rawMetaShootAcksOff (int64 acks) + int64 acks
            space.ShootdownCount <- sc
            space.ShootdownAcks <- sa
        else
            space.ShootdownCount <- space.ShootdownCount + 1L
            space.ShootdownAcks <- space.ShootdownAcks + int64 acks
    acks

let private futexBucketIndex (spaceId: int64) (userVa: int64) : int =
    let h = (spaceId * 0x9E3779B97F4A7C15L) ^^^ (userVa >>> 2)
    int ((h ^^^ (h >>> 16)) &&& int64 futexBucketMask)

let private futexLockBucket (space: AddressSpace) (bucket: int) : unit =
    if space.RawMeta <> kptrNull then
        spinLockK (kAdd space.RawMeta ((rawMetaFutexLockBase + bucket * 8) * 1<bytes>))

let private futexUnlockBucket (space: AddressSpace) (bucket: int) : unit =
    if space.RawMeta <> kptrNull then
        spinUnlockK (kAdd space.RawMeta ((rawMetaFutexLockBase + bucket * 8) * 1<bytes>))

let private syncSupervisorIfNeeded (sb: UserProc) : unit =
    let epoch = pageKernelMapEpoch
    if sb.SyncedSupervisorEpoch <> epoch then
        spaceLock sb.Space
        if sb.SyncedSupervisorEpoch <> epoch && sb.Root <> kptrNull then
            umSyncSupervisorMappings (kvaOfPaddr (addressSpaceCurrent ())) sb.Root
            sb.SyncedSupervisorEpoch <- epoch
            sb.Space.SyncedSupervisorEpoch <- epoch
        spaceUnlock sb.Space
#endif

/// Remove and mark cancelled any futex waiter currently queued for `th`.
/// Loops and re-verifies `waiter.UserVa` under the bucket lock so a concurrent
/// `futexRequeueEx` moving the waiter from bucket b1 -> b2 can never orphan it.
let futexCancelThread (th: UserThread) : unit =
    let mutable finished = false
    while not finished do
        match th.FutexWaiter with
        | None -> finished <- true
        | Some waiter ->
            let space = th.Space
            let observedVa = waiter.UserVa
            let b = futexBucketIndex space.Id observedVa
            futexLockBucket space b
            if waiter.UserVa <> observedVa && not waiter.Cancelled && not waiter.Woken && not waiter.TimedOut then
                // Concurrent futexRequeueEx moved this waiter to another bucket; retry.
                futexUnlockBucket space b
            else
                let q = space.FutexBuckets.[b]
                let mutable i = q.Count - 1
                while i >= 0 do
                    if q.[i].Thread.Id = th.Id && q.[i].Thread.Generation = th.Generation then
                        q.[i].Cancelled <- true
                        q.RemoveAt i
                    i <- i - 1
                waiter.Cancelled <- true
                th.FutexWaiter <- None
                futexUnlockBucket space b
                finished <- true

/// Cancel and drain every queued futex waiter across all buckets in `space`.
let futexCancelSpace (space: AddressSpace) : int =
    let mutable cancelled = 0
    for b = 0 to futexBucketCount - 1 do
        futexLockBucket space b
        let q = space.FutexBuckets.[b]
        for i = 0 to q.Count - 1 do
            let w = q.[i]
            w.Cancelled <- true
            w.Thread.FutexWaiter <- None
            cancelled <- cancelled + 1
        q.Clear()
        futexUnlockBucket space b
    cancelled

let private isWritablePerm (perm: PagePerm) : bool =
    perm = ReadWrite || perm = GuardReadWrite

let private sharedRegionDecRef (sr: SharedRegion) : unit =
    if sr.RefCount > 0 then
        sr.RefCount <- sr.RefCount - 1
    if sr.RefCount = 0 && not sr.Freed then
        sr.Freed <- true
#if HOST_TEST
        for p = 0 to sr.HostPages.Length - 1 do
            sr.HostPages.[p] <- [||]
        sr.FreeCount <- sr.FreeCount + sr.Pages
#else
        for p = 0 to sr.Frames.Length - 1 do
            if sr.Frames.[p] <> kptrNull then
                pageFreeK sr.Frames.[p]
                sr.Frames.[p] <- kptrNull
                sr.FreeCount <- sr.FreeCount + 1
#endif
        if sr.Owner.Active then
            sr.Owner.UsedPages <- sr.Owner.UsedPages - sr.Pages

#if !HOST_TEST
/// The cell that accounts for this process's pages, or none unless it is a delegated child.
let private accountCell (sb: UserProc) : SupervisionCell =
    match sb.Supervision with
    | None -> noCell
    | Some binding ->
        match binding.SupvBoundTo.SupvDelivery with
        | ToHolder delegation -> delegation.DelegatedBy.LeaseCell
        | ToMailbox _ -> noCell

let private freeThreadState (th: UserThread) : unit =
    if th.HwState <> kptrNull then
        fpuReleaseThread th.HwState
        if pageTryFreeK th.HwState then cellAdd (accountCell th.UserProc) cellPagesFreed 1
        th.HwState <- kptrNull
#endif

/// Wait until every thread in `sb` has exited ring-3 (`th.RunningCpu = -1`)
/// and no CPU remains marked active in `sb.Space.ActiveCpuMask`.
let private waitForThreadsQuiescent (sb: UserProc) : unit =
    let hasActive () =
        let mutable active = addressSpaceActiveCpuMask sb.Space <> 0L
        let mutable i = 0
        while not active && i < sb.Threads.Count do
            if sb.Threads.[i].RunningCpu >= 0 then active <- true
            i <- i + 1
        active
    let mutable spins = 0
    while hasActive () && spins < 1000000 do
#if HOST_TEST
        System.Threading.Thread.Yield () |> ignore
#else
        yield_ ()
#endif
        spins <- spins + 1

/// Free a user process's backing pages, kill all live threads, bump generation, and mark it dead.
/// Strictly orders SMP teardown to prevent Ring-0 UAF:
///   1. Mark dead, cancel futexes, and WAIT for every thread `RunningCpu = -1` & `ActiveCpuMask = 0`.
///   2. Unmap / clear all PTEs (including 0xC00L guard and 0x400L transitional leaves).
///   3. Issue TLB shootdown AFTER unmapping and BEFORE freeing frames / Root / RawMeta / HwState.
let private reapProcessPages (sb: UserProc) : int =
    if sb.Alive then
        sb.Alive <- false
        sb.Running <- false
        sb.InSyscall <- false
        sb.Generation <- sb.Generation + 1L
        sb.FsBase <- 0L
        sb.GsBase <- 0L
        sb.ExceptionStackTop <- 0L
        sb.ExceptionStackSize <- 0L
        sb.InExceptionHandler <- false
        sb.FaultUpcallVa <- None
        sb.InFaultUpcall <- false
        sb.Space.Alive <- false
        sb.Space.Generation <- sb.Generation
        sb.Space.ExceptionHandlerVa <- 0L
        futexCancelSpace sb.Space |> ignore
        for s = 0 to sigTableSize - 1 do
            sb.SigHandlers.[s] <- emptySigAction
        for i = 0 to sb.SupvEndpoints.Count - 1 do
            revokeSupervisorEndpoint sb.SupvEndpoints.[i]
        sb.SupvEndpoints.Clear()
        supvAbort sb.SupvPending
        sb.SupvPending <- None
        for i = 0 to sb.Threads.Count - 1 do
            let th = sb.Threads.[i]
            supvAbort th.SupvPending
            th.SupvPending <- None
            th.FutexWaiter <- None
            th.FutexTimedOut <- false
            th.GsBase <- 0L
            th.ExceptionRip <- 0L
            th.ExceptionStackTop <- 0L
            th.ExceptionStackSize <- 0L
            th.InExceptionHandler <- false
            match th.State with
            | ThreadState.Ready | ThreadState.BlockedOnFutex _ ->
                th.State <- ThreadState.Killed
                th.FsBase <- 0L
                th.PendingSignals <- 0L
                th.SignalMask <- 0L
                th.InSignalFrame <- false
            | ThreadState.Exited _ | ThreadState.Killed -> ()
        // Step 1: Wait until all threads have left ring-3 (RunningCpu = -1)
        // before unmapping or freeing any hardware state, page tables, or RawMeta.
        waitForThreadsQuiescent sb
        let killedThreads = sb.LiveThreadCount
        sb.LiveThreadCount <- 0
#if HOST_TEST
        // Step 2 (HOST_TEST): Clear region references, shoot down, then drop shared refs.
        let sharedToDrop = ResizeArray<SharedRegion>()
        for i = 0 to sb.Regions.Count - 1 do
            let r = sb.Regions.[i]
            let pages = r.HostPages
            for p = 0 to pages.Length - 1 do
                pages.[p] <- [||]
            match r.Shared with
            | Some sr ->
                if isWritablePerm r.DefaultPerm && sr.RwMapCount > 0 then
                    sr.RwMapCount <- sr.RwMapCount - 1
                if r.DefaultPerm = ExecRead && sr.RxMapCount > 0 then
                    sr.RxMapCount <- sr.RxMapCount - 1
                r.Shared <- None
                sharedToDrop.Add sr
            | None -> ()
            r.LazyHostPages.Clear()
            r.CommittedPages <- 0
        // Step 3: Shoot down AFTER unmapping and BEFORE releasing backing pages.
        shootdownAddressSpace sb.Space |> ignore
        for i = 0 to sharedToDrop.Count - 1 do
            sharedRegionDecRef sharedToDrop.[i]
#else
        let sharedToDrop = ResizeArray<SharedRegion>()
        let deferredFrames = ResizeArray<KPtr>()
        if sb.Root <> kptrNull then
            // Flush & release this address space's PCID before freeing any frames or tables.
            pcidFreeSpace (paddrOfKva sb.Root)
            // Step 2: Unmap all PTEs (including non-present 0xC00L guard and 0x400L transitional
            // decommit leaves) BEFORE shooting down TLBs and BEFORE freeing any physical frame.
            for i = 0 to sb.Regions.Count - 1 do
                let r = sb.Regions.[i]
                match r.Shared with
                | Some sr ->
                    if isWritablePerm r.DefaultPerm && sr.RwMapCount > 0 then
                        sr.RwMapCount <- sr.RwMapCount - 1
                    if r.DefaultPerm = ExecRead && sr.RxMapCount > 0 then
                        sr.RxMapCount <- sr.RxMapCount - 1
                    for p = 0 to r.Pages - 1 do
                        let slot = umLeafSlot sb.Root ((r.UserVa + int64 p * pageSize64) * 1L<userva>)
                        if slot <> kptrNull then kWr64 slot 0<bytes> 0L
                    r.Shared <- None
                    sharedToDrop.Add sr
                | None ->
                    if r.Kind = LazyRwNx then
                        // Clear non-present 0xC00L (PAGE_GUARD) and 0x400L (transitional decommit) leaves.
                        let endVa = r.UserVa + int64 r.Pages * pageSize64
                        let mutable pml4Cur = r.UserVa
                        while pml4Cur < endVa do
                            let pml4e = kRd64 sb.Root ((int ((pml4Cur >>> 39) &&& 0x1FFL) * 8) * 1<bytes>)
                            if pml4e &&& 1L = 0L || pml4e &&& 4L = 0L then
                                pml4Cur <- min endVa (((pml4Cur >>> 39) + 1L) <<< 39)
                            else
                                let pdpt = kvaOfPaddr (paddrOf (pml4e &&& umPageAddressMask))
                                let pdpte = kRd64 pdpt ((int ((pml4Cur >>> 30) &&& 0x1FFL) * 8) * 1<bytes>)
                                if pdpte &&& 1L = 0L || pdpte &&& 0x80L <> 0L || pdpte &&& 4L = 0L then
                                    pml4Cur <- min endVa (((pml4Cur >>> 30) + 1L) <<< 30)
                                else
                                    let pd = kvaOfPaddr (paddrOf (pdpte &&& umPageAddressMask))
                                    let pde = kRd64 pd ((int ((pml4Cur >>> 21) &&& 0x1FFL) * 8) * 1<bytes>)
                                    if pde &&& 1L = 0L || pde &&& 0x80L <> 0L || pde &&& 4L = 0L then
                                        pml4Cur <- min endVa (((pml4Cur >>> 21) + 1L) <<< 21)
                                    else
                                        let pt = kvaOfPaddr (paddrOf (pde &&& umPageAddressMask))
                                        let pti = int ((pml4Cur >>> 12) &&& 0x1FFL)
                                        let ptEndVa = min endVa (((pml4Cur >>> 21) + 1L) <<< 21)
                                        let ptiEnd = pti + int ((ptEndVa - pml4Cur) / pageSize64)
                                        for k = pti to ptiEnd - 1 do
                                            let off = (k * 8) * 1<bytes>
                                            let pte = kRd64 pt off
                                            if (pte &&& umLoan) = 0L && (pte &&& umPageAddressMask) <> 0L then
                                                if (pte &&& 1L) <> 0L then
                                                    kWr64 pt off (pte &&& ~~~1L)
                                                    deferredFrames.Add (kvaOfPaddr (paddrOf (pte &&& umPageAddressMask)))
                                                    kWr64 pt off 0L
                                                elif (pte &&& 0x400L) <> 0L then
                                                    deferredFrames.Add (kvaOfPaddr (paddrOf (pte &&& umPageAddressMask)))
                                                    kWr64 pt off 0L
                                        pml4Cur <- ptEndVa
                    else
                        for p = 0 to r.Frames.Length - 1 do
                            let va = (r.UserVa + int64 p * pageSize64) * 1L<userva>
                            let slot = umLeafSlot sb.Root va
                            if slot <> kptrNull then kWr64 slot 0<bytes> 0L
                            if r.Frames.[p] <> kptrNull then
                                deferredFrames.Add r.Frames.[p]
                                r.Frames.[p] <- kptrNull
                r.CommittedPages <- 0
        // Step 3: Synchronous TLB shootdown AFTER all PTEs are cleared and BEFORE any frame/Root/RawMeta is freed.
        shootdownAddressSpace sb.Space |> ignore
        // Step 4: Now safe to free physical frames, page tables, thread HwStates, State, and RawMeta.
        for i = 0 to sharedToDrop.Count - 1 do
            sharedRegionDecRef sharedToDrop.[i]
        for i = 0 to deferredFrames.Count - 1 do
            pageFreeK deferredFrames.[i]
        for i = 0 to sb.Threads.Count - 1 do
            freeThreadState sb.Threads.[i]
        if sb.Root <> kptrNull then
            let entries = releaseUserEntries sb.Root 4
            let root = if pageTryFreeK sb.Root then 1 else 0
            let cell = accountCell sb
            cellAdd cell cellRootsFreed root
            cellAdd cell cellPagesFreed (entries + root)
            sb.Root <- kptrNull
            sb.Space.Root <- kptrNull
        if sb.State <> kptrNull then
            fpuReleaseThread sb.State
            pageFreeK sb.State
            sb.State <- kptrNull
        if sb.Space.RawMeta <> kptrNull then
            pageFreeK sb.Space.RawMeta
            sb.Space.RawMeta <- kptrNull
        if sb.StatusPage <> kptrNull then
            ClockPage.freeProcStatusPage sb.StatusPage
            sb.StatusPage <- kptrNull
        for i = 0 to sb.Regions.Count - 1 do
            let frames = sb.Regions.[i].Frames
            for p = 0 to frames.Length - 1 do
                frames.[p] <- kptrNull
#endif
        killedThreads
    else
        0

/// Kill a user process, reap all threads, free its backing memory, detach it from its owner,
/// and return its page, process, and thread budgets.
let kill (sb: UserProc) : unit =
    if sb.Alive then
        let owner = sb.Owner
        let killedThreads = reapProcessPages sb
        let idx = findProcessIndex owner sb
        if idx >= 0 then
            owner.Processes.RemoveAt idx
        if owner.Active then
            owner.UsedPages <- owner.UsedPages - sb.PageCount
            owner.UsedProcesses <- owner.UsedProcesses - 1
            owner.UsedThreads <- owner.UsedThreads - killedThreads

/// Bump `d`'s generation, mark inactive, transitively kill every descendant domain
/// and process (reaping threads and freeing physical pages on non-host builds), and
/// return `d`'s reserved budgets to its parent.
let revokeDomain (d: Domain) : unit =
    if d.Active then
        let oldParent = d.Parent
        let stack = ResizeArray<Domain>()
        stack.Add d
        while stack.Count > 0 do
            let top = stack.Count - 1
            let cur = stack.[top]
            stack.RemoveAt top
            if cur.Active then
                cur.Generation <- cur.Generation + 1L
                cur.Active <- false
            while cur.Processes.Count > 0 do
                let last = cur.Processes.Count - 1
                let sb = cur.Processes.[last]
                cur.Processes.RemoveAt last
                reapProcessPages sb |> ignore
            while cur.SharedRegions.Count > 0 do
                let last = cur.SharedRegions.Count - 1
                let sr = cur.SharedRegions.[last]
                cur.SharedRegions.RemoveAt last
                if sr.HandleLive then
                    sr.HandleLive <- false
                    sharedRegionDecRef sr
            while cur.Children.Count > 0 do
                let last = cur.Children.Count - 1
                let ch = cur.Children.[last]
                cur.Children.RemoveAt last
                ch.Parent <- None
                stack.Add ch
            cur.UsedPages <- 0
            cur.UsedProcesses <- 0
            cur.UsedThreads <- 0
        d.Parent <- None
        match oldParent with
        | Some parent when parent.Active ->
            let idx = findChildIndex parent d
            if idx >= 0 then
                parent.Children.RemoveAt idx
            parent.UsedPages <- parent.UsedPages - d.MemBudgetPages
            parent.UsedProcesses <- parent.UsedProcesses - d.MaxProcesses
            parent.UsedThreads <- parent.UsedThreads - d.MaxThreads
        | _ -> ()

/// Atomically reparent a live user process to `adopt.Target`, transferring page, user process,
/// and live-thread budget accounting away from the old domain. The process keeps its own
/// supervision binding; a supervised target rejects anything it could not have derived.
let reparentProcess (sb: UserProc) (adopt: AdoptCap) : Result<unit, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif not (checkAdoptLive adopt) then Error Revoked
    elif sb.PageCount > adopt.MaxPages then Error BudgetExceeded
    elif 1 > adopt.MaxProcesses then Error ProcessLimitExceeded
    elif sameDomain sb.Owner adopt.Target then
        if adopt.SingleUse then adopt.Used <- true
        Ok ()
    elif not (supervisionAdmits adopt.Target.Supervision sb.Supervision) then Error Denied
    elif sb.PageCount > adopt.Target.MemBudgetPages - adopt.Target.UsedPages then Error BudgetExceeded
    elif 1 > adopt.Target.MaxProcesses - adopt.Target.UsedProcesses then Error ProcessLimitExceeded
    elif sb.LiveThreadCount > adopt.Target.MaxThreads - adopt.Target.UsedThreads then Error BudgetExceeded
    else
        let oldOwner = sb.Owner
        let target = adopt.Target
        let idx = findProcessIndex oldOwner sb
        if idx < 0 then Error NotFound
        else
            oldOwner.Processes.RemoveAt idx
            oldOwner.UsedPages <- oldOwner.UsedPages - sb.PageCount
            oldOwner.UsedProcesses <- oldOwner.UsedProcesses - 1
            oldOwner.UsedThreads <- oldOwner.UsedThreads - sb.LiveThreadCount
            target.UsedPages <- target.UsedPages + sb.PageCount
            target.UsedProcesses <- target.UsedProcesses + 1
            target.UsedThreads <- target.UsedThreads + sb.LiveThreadCount
            sb.Owner <- target
            sb.Space.Owner <- target
            target.Processes.Add sb
            if adopt.SingleUse then adopt.Used <- true
            Ok ()

/// Atomically reparent a live domain subtree to `adopt.Target`, rejecting cycles
/// where `adopt.Target` is `child` itself or any descendant of `child`.
let reparentDomain (child: Domain) (adopt: AdoptCap) : Result<unit, UserProcessError> =
    if not (domainChainActive child) then Error Revoked
    elif not (checkAdoptLive adopt) then Error Revoked
    elif isInSubtree child adopt.Target then Error CycleDetected
    elif child.MemBudgetPages > adopt.MaxPages then Error BudgetExceeded
    elif child.MaxProcesses > adopt.MaxProcesses then Error ProcessLimitExceeded
    else
        let alreadyChild =
            match child.Parent with
            | Some p -> sameDomain p adopt.Target
            | None -> false
        if alreadyChild then
            if adopt.SingleUse then adopt.Used <- true
            Ok ()
        elif not (supervisionAdmits adopt.Target.Supervision child.Supervision) then Error Denied
        elif child.MemBudgetPages > adopt.Target.MemBudgetPages - adopt.Target.UsedPages then Error BudgetExceeded
        elif child.MaxProcesses > adopt.Target.MaxProcesses - adopt.Target.UsedProcesses then Error ProcessLimitExceeded
        elif child.MaxThreads > adopt.Target.MaxThreads - adopt.Target.UsedThreads then Error BudgetExceeded
        else
            let target = adopt.Target
            match child.Parent with
            | Some oldParent ->
                let idx = findChildIndex oldParent child
                if idx >= 0 then
                    oldParent.Children.RemoveAt idx
                oldParent.UsedPages <- oldParent.UsedPages - child.MemBudgetPages
                oldParent.UsedProcesses <- oldParent.UsedProcesses - child.MaxProcesses
                oldParent.UsedThreads <- oldParent.UsedThreads - child.MaxThreads
            | None -> ()
            target.UsedPages <- target.UsedPages + child.MemBudgetPages
            target.UsedProcesses <- target.UsedProcesses + child.MaxProcesses
            target.UsedThreads <- target.UsedThreads + child.MaxThreads
            child.Parent <- Some target
            target.Children.Add child
            if adopt.SingleUse then adopt.Used <- true
            Ok ()

/// Atomically promote a direct active child into `current`'s parent slot,
/// inheriting `current`'s parent link and budget ceilings while preserving
/// `promotedChild`'s used accounting. Kills all sibling subtrees and user processes
/// owned directly by `current`, then retires `current`.
let handover (current: Domain) (promotedChild: Domain) : Result<unit, UserProcessError> =
    if not (domainChainActive current) then Error Revoked
    elif not current.Rights.CanHandover then Error Denied
    elif not promotedChild.Active then Error Revoked
    else
        let isDirect =
            match promotedChild.Parent with
            | Some p -> sameDomain p current
            | None -> false
        let childIdx = if isDirect then findChildIndex current promotedChild else -1
        if childIdx < 0 then Error NotDirectChild
        else
            // Kill all direct user processes of `current`.
            while current.Processes.Count > 0 do
                let last = current.Processes.Count - 1
                let sb = current.Processes.[last]
                current.Processes.RemoveAt last
                reapProcessPages sb |> ignore
            // Revoke all sibling children of `promotedChild`.
            let siblings = ResizeArray<Domain>()
            for i = 0 to current.Children.Count - 1 do
                let c = current.Children.[i]
                if not (sameDomain c promotedChild) then
                    siblings.Add c
            current.Children.Clear()
            for i = 0 to siblings.Count - 1 do
                revokeDomain siblings.[i]
            // Replace `current` inside `current.Parent` without changing parent usage,
            // since `promotedChild` inherits `current`'s exact ceiling.
            let newParent = current.Parent
            match newParent with
            | Some parent ->
                let parentSlot = findChildIndex parent current
                if parentSlot >= 0 then
                    parent.Children.[parentSlot] <- promotedChild
                else
                    parent.Children.Add promotedChild
            | None -> ()
            promotedChild.Parent <- newParent
            promotedChild.MemBudgetPages <- current.MemBudgetPages
            promotedChild.MaxProcesses <- current.MaxProcesses
            promotedChild.MaxThreads <- current.MaxThreads
            // Retire `current` and invalidate any AdoptCaps it previously minted.
            current.Generation <- current.Generation + 1L
            current.Active <- false
            current.Parent <- None
            current.UsedPages <- 0
            current.UsedProcesses <- 0
            current.UsedThreads <- 0
            Ok ()

// ---- Segment validation & spawn --------------------------------------------

let private rangesOverlap (aStart: int64) (aPages: int) (bStart: int64) (bPages: int) : bool =
    let aEnd = aStart + int64 aPages * pageSize64
    let bEnd = bStart + int64 bPages * pageSize64
    aStart < bEnd && bStart < aEnd

let private defaultPermForKind (kind: SegmentKind) : PagePerm =
    match kind with
    | CodeRx | DualCodeWx -> ExecRead
    | PrivateRwNx | LazyRwNx -> ReadWrite
    | SharedAlias -> ReadOnly

let private isGuardPerm (perm: PagePerm) : bool =
    perm = GuardReadOnly || perm = GuardReadWrite

let private unguardPerm (perm: PagePerm) : PagePerm =
    match perm with
    | GuardReadOnly -> ReadOnly
    | GuardReadWrite -> ReadWrite
    | _ -> perm

let private isPermTightening (oldPerm: PagePerm) (newPerm: PagePerm) : bool =
    if oldPerm = newPerm then false
    elif oldPerm = NoAccess || isGuardPerm oldPerm then false
    else
        newPerm = NoAccess
        || isGuardPerm newPerm
        || (oldPerm = ReadWrite && newPerm <> ReadWrite)
        || (oldPerm = ExecRead && newPerm <> ExecRead)

let private pteFlagsForPerm (perm: PagePerm) : int64 =
    match perm with
    | NoAccess -> noAccessPteFlags
    | ReadOnly -> roNxPteFlags
    | ReadWrite -> rwNxPteFlags
    | ExecRead -> rxPteFlags
    | GuardReadOnly -> guardRoPteFlags
    | GuardReadWrite -> guardRwPteFlags

/// Return the effective guest PTE flags for a `PagePerm` (strictly no RWX).
let sharedPteFlags (perm: PagePerm) : int64 = pteFlagsForPerm perm

let private regionPteFlags (kind: SegmentKind) : int64 =
    match kind with
    | CodeRx -> rxPteFlags
    | DualCodeWx -> rxPteFlags
    | PrivateRwNx | LazyRwNx -> rwNxPteFlags
    | SharedAlias -> roNxPteFlags

/// Return the effective guest PTE flags for a region kind (5L for RX/DualCodeWx, umNx ||| 7L for PrivateRwNx/LazyRwNx).
let pteFlagsForKind (kind: SegmentKind) : int64 = regionPteFlags kind

// ---- LazyRwNx sparse permission & demand-paging helpers --------------------

let private regionPermAt (r: Region) (pg: int) : PagePerm =
    if r.Kind <> LazyRwNx then r.Perms.[pg]
    else
        let sp = r.SparsePerms
        let mutable lo = 0
        let mutable hi = sp.Count - 1
        let mutable found = r.DefaultPerm
        while lo <= hi do
            let mid = (lo + hi) >>> 1
            let struct (s, c, p) = sp.[mid]
            if pg < s then hi <- mid - 1
            elif pg >= s + c then lo <- mid + 1
            else
                found <- p
                lo <- hi + 1
        found

let private setLazyPermRange (r: Region) (startPg: int) (count: int) (perm: PagePerm) : unit =
    if count > 0 then
        let endPg = startPg + count
        let sp = r.SparsePerms
        let updated = ResizeArray<struct (int * int * PagePerm)>(sp.Count + 2)
        let mutable inserted = false
        let push (s: int) (c: int) (p: PagePerm) =
            if c > 0 && p <> r.DefaultPerm then
                if updated.Count > 0 then
                    let lastIdx = updated.Count - 1
                    let struct (ls, lc, lp) = updated.[lastIdx]
                    if lp = p && ls + lc = s then
                        updated.[lastIdx] <- struct (ls, lc + c, lp)
                    else
                        updated.Add (struct (s, c, p))
                else
                    updated.Add (struct (s, c, p))
        for i = 0 to sp.Count - 1 do
            let struct (s, c, p) = sp.[i]
            let e = s + c
            if e <= startPg then
                push s c p
            elif s >= endPg then
                if not inserted then
                    push startPg count perm
                    inserted <- true
                push s c p
            else
                if s < startPg then
                    push s (startPg - s) p
                if not inserted then
                    push startPg count perm
                    inserted <- true
                if e > endPg then
                    push endPg (e - endPg) p
        if not inserted then
            push startPg count perm
        sp.Clear()
        for i = 0 to updated.Count - 1 do
            sp.Add updated.[i]

let private copySparseSubrange (src: Region) (offsetPg: int) (countPg: int) : ResizeArray<struct (int * int * PagePerm)> =
    let out = ResizeArray<struct (int * int * PagePerm)>()
    let endPg = offsetPg + countPg
    for i = 0 to src.SparsePerms.Count - 1 do
        let struct (s, c, p) = src.SparsePerms.[i]
        let ovS = max s offsetPg
        let ovE = min (s + c) endPg
        if ovS < ovE then
            out.Add (struct (ovS - offsetPg, ovE - ovS, p))
    out

let private lazyRegionNew (userVa: int64) (pages: int) (defaultPerm: PagePerm) : Region =
    {
        UserVa = userVa
        Pages = pages
        Kind = LazyRwNx
        IsImplicitStack = false
        Perms = [||]
        DefaultPerm = defaultPerm
        SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
        CommittedPages = 0
        Shared = None
        SharedOffsetPages = 0
#if HOST_TEST
        HostPages = [||]
        LazyHostPages = ResizeArray<struct (int * byte[])>()
#else
        Frames = [||]
#endif
    }

#if HOST_TEST
let private findLazyHostPage (r: Region) (pg: int) : int =
    let arr = r.LazyHostPages
    let mutable found = -1
    let mutable i = 0
    while i < arr.Count && found < 0 do
        let struct (p, _) = arr.[i]
        if p = pg then found <- i
        i <- i + 1
    found

let private commitLazyPage (sb: UserProc) (r: Region) (pg: int) : Result<unit, UserProcessError> =
    let perm = regionPermAt r pg
    if perm = NoAccess || perm = ExecRead then Error Denied
    elif findLazyHostPage r pg >= 0 then Ok ()
    elif sb.Owner.UsedPages >= sb.Owner.MemBudgetPages then Error BudgetExceeded
    else
        r.LazyHostPages.Add (struct (pg, Array.zeroCreate<byte> pageSize))
        r.CommittedPages <- r.CommittedPages + 1
        sb.PageCount <- sb.PageCount + 1
        sb.Space.PageCount <- sb.PageCount
        sb.Owner.UsedPages <- sb.Owner.UsedPages + 1
        Ok ()

let private isLazyPageCommitted (sb: UserProc) (r: Region) (pg: int) : bool =
    ignore sb
    findLazyHostPage r pg >= 0

/// Phase 1 (called under spaceLock): detach host pages without calling shootdownAddressSpace.
let private uncommitLazyPhase1Locked (sb: UserProc) (r: Region) (startPg: int) (count: int) : int =
    let endPg = startPg + count
    let arr = r.LazyHostPages
    let mutable freed = 0
    let mutable i = arr.Count - 1
    while i >= 0 do
        let struct (pg, _) = arr.[i]
        if pg >= startPg && pg < endPg then
            arr.RemoveAt i
            freed <- freed + 1
        i <- i - 1
    if freed > 0 then
        r.CommittedPages <- r.CommittedPages - freed
        sb.PageCount <- sb.PageCount - freed
        sb.Space.PageCount <- sb.PageCount
        if sb.Owner.Active then
            sb.Owner.UsedPages <- sb.Owner.UsedPages - freed
    freed

let private uncommitLazyPhase3Locked (_sb: UserProc) (_r: Region) (_startPg: int) (_count: int) : int = 0
#else
let private lazyLeafKva (sb: UserProc) (r: Region) (pg: int) : KPtr =
    if sb.Root = kptrNull then kptrNull
    else
        let va = (r.UserVa + int64 pg * pageSize64) * 1L<userva>
        let slot = umLeafSlot sb.Root va
        if slot = kptrNull then kptrNull
        else
            let pte = kRd64 slot 0<bytes>
            if pte &&& 1L = 0L then kptrNull
            else kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))

let private isOwnedLazyLeaf (pte: int64) : bool =
    if (pte &&& umLoan) <> 0L then false
    elif (pte &&& 1L) <> 0L then true
    else (pte &&& 0xC00L) = 0xC00L && (pte &&& umPageAddressMask) <> 0L

/// True if `pte` is in phase-1 decommit transition (`P=0, 0x400L set, 0x800L clear, phys != 0`).
/// A concurrent demand `#PF` MUST NOT overwrite a transitional decommit leaf.
let private isTransitionalDecommitLeaf (pte: int64) : bool =
    (pte &&& umLoan) = 0L && (pte &&& 1L) = 0L && (pte &&& 0xC00L) = 0x400L && (pte &&& umPageAddressMask) <> 0L

let private isLazyPageCommitted (sb: UserProc) (r: Region) (pg: int) : bool =
    if sb.Root = kptrNull then false
    else
        let va = (r.UserVa + int64 pg * pageSize64) * 1L<userva>
        let slot = umLeafSlot sb.Root va
        if slot = kptrNull then false
        else isOwnedLazyLeaf (kRd64 slot 0<bytes>)

let private commitLazyPage (sb: UserProc) (r: Region) (pg: int) : Result<unit, UserProcessError> =
    let perm = regionPermAt r pg
    if perm = NoAccess || perm = ExecRead then Error Denied
    elif sb.Root = kptrNull then Error BackendError
    else
        let va = (r.UserVa + int64 pg * pageSize64) * 1L<userva>
        let slot = umLeafSlot sb.Root va
        if slot <> kptrNull && isTransitionalDecommitLeaf (kRd64 slot 0<bytes>) then Error BackendError
        elif slot <> kptrNull && isOwnedLazyLeaf (kRd64 slot 0<bytes>) then Ok ()
        elif sb.Owner.UsedPages >= sb.Owner.MemBudgetPages then Error BudgetExceeded
        else
            let page = umTryNewPage ()
            if page = kptrNull then Error BackendError
            elif not (umTryMapUserPage sb.Root va (paddrOfKva page) (pteFlagsForPerm perm)) then
                pageFreeK page
                Error BackendError
            else
                r.CommittedPages <- r.CommittedPages + 1
                sb.PageCount <- sb.PageCount + 1
                sb.Space.PageCount <- sb.PageCount
                sb.Owner.UsedPages <- sb.Owner.UsedPages + 1
                Ok ()

let private walkLazyLeaves (root: KPtr) (startVa: int64) (endVa: int64) (mode: int) (newFlags: int64) : int =
    // mode:
    //   0 = count committed owned leaves (present or PAGE_GUARD)
    //   1 = free unmapped/cleared transitional leaves (after shootdown) and zero PTEs
    //   2 = update flags on committed owned leaves (present or PAGE_GUARD)
    //   3 = phase-1 unmap: clear Present bit (keep phys addr + 0x400L marker) before shootdown
    let mutable count = 0
    if root <> kptrNull && startVa < endVa then
        let mutable curVa = startVa
        while curVa < endVa do
            let pml4i = int ((curVa >>> 39) &&& 0x1FFL)
            let pml4e = kRd64 root ((pml4i * 8) * 1<bytes>)
            if pml4e &&& 1L = 0L || pml4e &&& 4L = 0L then
                let nextPml4 = ((curVa >>> 39) + 1L) <<< 39
                curVa <- if nextPml4 < endVa then nextPml4 else endVa
            else
                let pdpt = kvaOfPaddr (paddrOf (pml4e &&& umPageAddressMask))
                let pdpti = int ((curVa >>> 30) &&& 0x1FFL)
                let pdpte = kRd64 pdpt ((pdpti * 8) * 1<bytes>)
                if pdpte &&& 1L = 0L || pdpte &&& 0x80L <> 0L || pdpte &&& 4L = 0L then
                    let nextPdpt = ((curVa >>> 30) + 1L) <<< 30
                    curVa <- if nextPdpt < endVa then nextPdpt else endVa
                else
                    let pd = kvaOfPaddr (paddrOf (pdpte &&& umPageAddressMask))
                    let pdi = int ((curVa >>> 21) &&& 0x1FFL)
                    let pde = kRd64 pd ((pdi * 8) * 1<bytes>)
                    if pde &&& 1L = 0L || pde &&& 0x80L <> 0L || pde &&& 4L = 0L then
                        let nextPd = ((curVa >>> 21) + 1L) <<< 21
                        curVa <- if nextPd < endVa then nextPd else endVa
                    else
                        let pt = kvaOfPaddr (paddrOf (pde &&& umPageAddressMask))
                        let pti = int ((curVa >>> 12) &&& 0x1FFL)
                        let ptEndVa = min endVa (((curVa >>> 21) + 1L) <<< 21)
                        let ptiEnd = pti + int ((ptEndVa - curVa) / pageSize64)
                        let mutable k = pti
                        while k < ptiEnd do
                            let off = (k * 8) * 1<bytes>
                            let pte = kRd64 pt off
                            if mode = 1 then
                                if isTransitionalDecommitLeaf pte then
                                    let frame = kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))
                                    kWr64 pt off 0L
                                    pcidFlushSpaceVa root (curVa + int64 (k - pti) * pageSize64)
                                    pageFreeK frame
                                    count <- count + 1
                            elif isOwnedLazyLeaf pte then
                                if mode = 3 then
                                    let phys = pte &&& umPageAddressMask
                                    kWr64 pt off (phys ||| 0x400L)
                                elif mode = 2 then
                                    let phys = pte &&& umPageAddressMask
                                    kWr64 pt off (phys ||| newFlags)
                                count <- count + 1
                            k <- k + 1
                        curVa <- ptEndVa
    count

/// Phase 1 (under spaceLock): clear Present bit and mark transitional 0x400L.
/// NEVER calls shootdownAddressSpace while holding spaceLock.
let private uncommitLazyPhase1Locked (sb: UserProc) (r: Region) (startPg: int) (count: int) : int =
    if sb.Root <> kptrNull && r.CommittedPages > 0 && count > 0 then
        let startVa = r.UserVa + int64 startPg * pageSize64
        let endVa = startVa + int64 count * pageSize64
        walkLazyLeaves sb.Root startVa endVa 3 0L
    else 0

/// Phase 3 (under spaceLock AFTER shootdownAddressSpace): zero transitional PTEs and free frames.
let private uncommitLazyPhase3Locked (sb: UserProc) (r: Region) (startPg: int) (count: int) : int =
    if sb.Root <> kptrNull && count > 0 then
        let startVa = r.UserVa + int64 startPg * pageSize64
        let endVa = startVa + int64 count * pageSize64
        let freed = walkLazyLeaves sb.Root startVa endVa 1 0L
        if freed > 0 then
            r.CommittedPages <- max 0 (r.CommittedPages - freed)
            sb.PageCount <- max 0 (sb.PageCount - freed)
            sb.Space.PageCount <- sb.PageCount
            if sb.Owner.Active then
                sb.Owner.UsedPages <- max 0 (sb.Owner.UsedPages - freed)
        freed
    else 0
#endif

let private isAllowedForProcess (sb: UserProc) (userVa: int64) (pages: int) : bool =
#if HOST_TEST
    ignore sb
    isAllowedUserVaRange 0n userVa pages
#else
    isAllowedUserVaRange sb.Root userVa pages
#endif

let private isAllowedAtRoot (userVa: int64) (pages: int) : bool =
#if HOST_TEST
    isAllowedUserVaRange 0n userVa pages
#else
    isAllowedUserVaRange kptrNull userVa pages
#endif

let private validateSpawnSpec
    (segments: SegmentSpec[])
    (entryVa: int64)
    (stackVa: int64)
    : Result<struct (bool * int), UserProcessError> =
    if (stackVa &&& pageMask) <> 0L || not (isAllowedAtRoot stackVa 1) then
        Error InvalidAddress
    elif entryVa < minCanonicalUserVa || entryVa >= canonicalUserEnd ||
         not (isAllowedAtRoot (entryVa &&& ~~~pageMask) 1) then
        Error InvalidAddress
    else
        let mutable okErr : UserProcessError option = None
        let mutable segPages = 0
        let mutable hasEntry = false
        let mutable stackCovered = false
        let mutable i = 0
        while i < segments.Length && okErr = None do
            let seg = segments.[i]
            if seg.Pages <= 0 || (seg.UserVa &&& pageMask) <> 0L then
                okErr <- Some InvalidSegment
            elif not (isAllowedAtRoot seg.UserVa seg.Pages) then
                okErr <- Some InvalidAddress
            else
                // Check InitialBytes length fits inside segment (LazyRwNx must have None; SharedAlias disallowed in spawn).
                let byteCap = int64 seg.Pages * pageSize64
                match seg.Kind, seg.InitialBytes with
                | SharedAlias, _ -> okErr <- Some InvalidSegment
                | LazyRwNx, Some _ -> okErr <- Some InvalidSegment
                | _, Some init when int64 init.Length > byteCap -> okErr <- Some InvalidSegment
                | _ -> ()
                // Check overlap against all earlier segments.
                if okErr = None then
                    let mutable j = 0
                    while j < i && okErr = None do
                        if rangesOverlap seg.UserVa seg.Pages segments.[j].UserVa segments.[j].Pages then
                            okErr <- Some InvalidSegment
                        j <- j + 1
                // Check stack page overlap: allowed only if PrivateRwNx.
                if okErr = None && rangesOverlap seg.UserVa seg.Pages stackVa 1 then
                    match seg.Kind with
                    | PrivateRwNx -> stackCovered <- true
                    | CodeRx | DualCodeWx | LazyRwNx | SharedAlias -> okErr <- Some InvalidSegment
                // Check whether entryVa falls inside an executable segment.
                if okErr = None then
                    let segEnd = seg.UserVa + int64 seg.Pages * pageSize64
                    if entryVa >= seg.UserVa && entryVa < segEnd then
                        match seg.Kind with
                        | CodeRx | DualCodeWx -> hasEntry <- true
                        | PrivateRwNx | LazyRwNx | SharedAlias -> okErr <- Some InvalidAddress
                if okErr = None && seg.Kind <> LazyRwNx then
                    segPages <- segPages + seg.Pages
            i <- i + 1
        match okErr with
        | Some e -> Error e
        | None when not hasEntry -> Error InvalidAddress
        | None ->
            let totalPages = if stackCovered then segPages else segPages + 1
            Ok (struct (stackCovered, totalPages))

/// Record a constructed process in `d` and charge it. The caller has checked the budgets.
let private publishProcessWithMeta (d: Domain) (regions: ResizeArray<Region>) (entryVa: int64) (stackVa: int64)
                                   (pageCount: int) (root: KernelPage) (state: KernelPage) (rawMeta: KernelPage) : UserProc =
    let space : AddressSpace = {
        Id = allocSpaceId d
        Generation = 1L
        Owner = d
        Regions = regions
        PageCount = pageCount
        Alive = true
        ActiveCpuMask = 0L
        TlbGen = 1L
        ShootdownCount = 0L
        ShootdownAcks = 0L
        ExceptionHandlerVa = 0L
        FutexBuckets = Array.init futexBucketCount (fun _ -> ResizeArray<FutexWaiter>())
#if HOST_TEST
        SpaceLock = obj ()
        SpaceLockOwner = 0
        FutexLocks = Array.init futexBucketCount (fun _ -> obj ())
#else
        Root = root
        RawMeta = rawMeta
        SyncedSupervisorEpoch = pageKernelMapEpoch
#endif
    }
#if !HOST_TEST
    if rawMeta <> kptrNull then
        kWr64 rawMeta rawMetaTlbGenOff 1L
#endif
    let sb = {
        Space = space
        Generation = 1L
        Owner = d
        Regions = regions
        EntryVa = entryVa
        StackVa = stackVa
        PageCount = pageCount
        Alive = true
        Running = false
        InSyscall = false
        Mark = 0
        Threads = ResizeArray<UserThread>()
        NextThreadId = 1
        LiveThreadCount = 0
        FsBase = 0L
        GsBase = 0L
        ExceptionStackTop = 0L
        ExceptionStackSize = 0L
        InExceptionHandler = false
        FaultUpcallVa = None
        InFaultUpcall = false
        SigHandlers = Array.create sigTableSize emptySigAction
        Supervision = d.Supervision
        SupvSubjectId = supvNextSubjectId d.Supervision
        SupvPending = None
        SupvEndpoints = ResizeArray<SupervisorEndpoint>()
#if HOST_TEST
        HostStatusPage = hostInitStatusPage space.Id
#else
        Root = root
        State = state
        StatusPage = kptrNull
        Gate = d.Gate
        SyncedSupervisorEpoch = pageKernelMapEpoch
#endif
    }
    d.UsedPages <- d.UsedPages + pageCount
    d.UsedProcesses <- d.UsedProcesses + 1
    d.Processes.Add sb
    sb

let private publishProcess (d: Domain) (regions: ResizeArray<Region>) (entryVa: int64) (stackVa: int64)
                           (pageCount: int) (root: KernelPage) (state: KernelPage) : UserProc =
    publishProcessWithMeta d regions entryVa stackVa pageCount root state noPage

/// Spawn an isolated ring-3 user process charged against `d`.
let spawn
    (d: Domain)
    (segments: SegmentSpec[])
    (entryVa: int64)
    (stackVa: int64)
    : Result<UserProc, UserProcessError> =
    if not (domainChainActive d) then Error Revoked
    elif not d.Rights.CanSpawn then Error Denied
    elif not (supervisionLive d.Supervision) then Error Revoked
    else
        match validateSpawnSpec segments entryVa stackVa with
        | Error e -> Error e
        | Ok (struct (stackCovered, totalPages)) ->
            if totalPages > d.MemBudgetPages - d.UsedPages then Error BudgetExceeded
            elif 1 > d.MaxProcesses - d.UsedProcesses then Error ProcessLimitExceeded
            else
#if HOST_TEST
                let regions = ResizeArray<Region>()
                for i = 0 to segments.Length - 1 do
                    let spec = segments.[i]
                    if spec.Kind = LazyRwNx then
                        regions.Add (lazyRegionNew spec.UserVa spec.Pages ReadWrite)
                    else
                        let hostPages = Array.init spec.Pages (fun _ -> Array.zeroCreate<byte> pageSize)
                        match spec.InitialBytes with
                        | Some init ->
                            let mutable copied = 0
                            while copied < init.Length do
                                let p = copied / pageSize
                                let within = copied % pageSize
                                let chunk = min (init.Length - copied) (pageSize - within)
                                Array.blit init copied hostPages.[p] within chunk
                                copied <- copied + chunk
                        | None -> ()
                        regions.Add {
                            UserVa = spec.UserVa
                            Pages = spec.Pages
                            Kind = spec.Kind
                            IsImplicitStack = false
                            Perms = Array.create spec.Pages (defaultPermForKind spec.Kind)
                            DefaultPerm = defaultPermForKind spec.Kind
                            SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
                            CommittedPages = 0
                            Shared = None
                            SharedOffsetPages = 0
                            HostPages = hostPages
                            LazyHostPages = ResizeArray<struct (int * byte[])>()
                        }
                if not stackCovered then
                    regions.Add {
                        UserVa = stackVa
                        Pages = 1
                        Kind = PrivateRwNx
                        IsImplicitStack = true
                        Perms = [| ReadWrite |]
                        DefaultPerm = ReadWrite
                        SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
                        CommittedPages = 0
                        Shared = None
                        SharedOffsetPages = 0
                        HostPages = [| Array.zeroCreate<byte> pageSize |]
                        LazyHostPages = ResizeArray<struct (int * byte[])>()
                    }
                Ok (publishProcess d regions entryVa stackVa totalPages noPage noPage)
#else
                let root = umTryCreateAddressSpace ()
                if root = kptrNull then Error BackendError
                else
                    let state = umTryNewPage ()
                    if state = kptrNull then
                        umFreeUserTable root 4
                        Error BackendError
                    else
                        let regions = ResizeArray<Region>()
                        let mutable ok = true
                        let mutable i = 0
                        while ok && i < segments.Length do
                            let spec = segments.[i]
                            if spec.Kind = LazyRwNx then
                                regions.Add (lazyRegionNew spec.UserVa spec.Pages ReadWrite)
                            else
                                let flags = regionPteFlags spec.Kind
                                let frames = Array.create spec.Pages kptrNull
                                let mutable p = 0
                                while ok && p < spec.Pages do
                                    let page = umTryNewPage ()
                                    if page = kptrNull then
                                        ok <- false
                                    else
                                        let va = (spec.UserVa + int64 p * pageSize64) * 1L<userva>
                                        if not (umTryMapUserPage root va (paddrOfKva page) flags) then
                                            pageFreeK page
                                            ok <- false
                                        else
                                            frames.[p] <- page
                                            p <- p + 1
                                if ok then
                                    match spec.InitialBytes with
                                    | Some init ->
                                        let mutable copied = 0
                                        while copied < init.Length do
                                            let pg = copied / pageSize
                                            let within = copied % pageSize
                                            let chunk = min (init.Length - copied) (pageSize - within)
                                            let dst = frames.[pg]
                                            for k = 0 to chunk - 1 do
                                                kWr8 dst ((within + k) * 1<bytes>) (int init.[copied + k])
                                            copied <- copied + chunk
                                    | None -> ()
                                    regions.Add {
                                        UserVa = spec.UserVa
                                        Pages = spec.Pages
                                        Kind = spec.Kind
                                        IsImplicitStack = false
                                        Perms = Array.create spec.Pages (defaultPermForKind spec.Kind)
                                        DefaultPerm = defaultPermForKind spec.Kind
                                        SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
                                        CommittedPages = 0
                                        Shared = None
                                        SharedOffsetPages = 0
                                        Frames = frames
                                    }
                            i <- i + 1
                        if ok && not stackCovered then
                            let stackPage = umTryNewPage ()
                            if stackPage = kptrNull then
                                ok <- false
                            elif not (umTryMapUserPage root (stackVa * 1L<userva>) (paddrOfKva stackPage) rwNxPteFlags) then
                                pageFreeK stackPage
                                ok <- false
                            else
                                regions.Add {
                                    UserVa = stackVa
                                    Pages = 1
                                    Kind = PrivateRwNx
                                    IsImplicitStack = true
                                    Perms = [| ReadWrite |]
                                    DefaultPerm = ReadWrite
                                    SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
                                    CommittedPages = 0
                                    Shared = None
                                    SharedOffsetPages = 0
                                    Frames = [| stackPage |]
                                }
                        if not ok then
                            umFreeUserTable root 4
                            pageFreeK state
                            Error BackendError
                        else
                            let rawMeta = umTryNewPage ()
                            if rawMeta = kptrNull then
                                umFreeUserTable root 4
                                pageFreeK state
                                Error BackendError
                            else
                                // Map canonical global RO clock page and per-process RO status page
                                // (strictly USER=1, WRITE=0, NX=1).
                                let clockOk = if ClockPage.isReady () then umMapClockPage root else true
                                let statusPage = ClockPage.allocProcStatusPage 0L
                                let statusOk =
                                    if statusPage <> kptrNull then umMapProcStatusPage root statusPage
                                    else false
                                if not clockOk || not statusOk then
                                    if statusPage <> kptrNull then ClockPage.freeProcStatusPage statusPage
                                    umFreeUserTable root 4
                                    pageFreeK state
                                    pageFreeK rawMeta
                                    Error BackendError
                                else
                                    let sp = stackVa + pageSize64 - 8L
                                    umInitState state (paddrOfKva root) (entryVa * 1L<userva>) sp 0L
                                    let sb = publishProcessWithMeta d regions entryVa stackVa totalPages root state rawMeta
                                    sb.StatusPage <- statusPage
                                    kWr64 statusPage (ClockPage.statusOffProcessId * 1<bytes>) sb.Space.Id
                                    Ok sb
#endif

// ---- Region & guest memory access ------------------------------------------

let private findRegionForVa (sb: UserProc) (userVa: int64) : int =
    let mutable found = -1
    let mutable i = 0
    while i < sb.Regions.Count && found < 0 do
        let r = sb.Regions.[i]
        let rEnd = r.UserVa + int64 r.Pages * pageSize64
        if userVa >= r.UserVa && userVa < rEnd then found <- i
        i <- i + 1
    found

let private isExecutableVa (sb: UserProc) (userVa: int64) : bool =
    let rIdx = findRegionForVa sb userVa
    if rIdx < 0 then false
    else
        let r = sb.Regions.[rIdx]
        let pg = int ((userVa - r.UserVa) / pageSize64)
        regionPermAt r pg = ExecRead

let private isWritableVa (sb: UserProc) (userVa: int64) : bool =
    let rIdx = findRegionForVa sb userVa
    if rIdx < 0 then false
    else
        let r = sb.Regions.[rIdx]
        let pg = int ((userVa - r.UserVa) / pageSize64)
        (r.Kind = PrivateRwNx || r.Kind = LazyRwNx || r.Kind = SharedAlias) && regionPermAt r pg = ReadWrite

/// Query the current per-page permission at `userVa` without allocating or committing pages.
let queryPagePerm (sb: UserProc) (userVa: int64) : PagePerm option =
    if not sb.Alive then None
    else
        let rIdx = findRegionForVa sb userVa
        if rIdx < 0 then None
        else
            let r = sb.Regions.[rIdx]
            let pg = int ((userVa - r.UserVa) / pageSize64)
            Some (regionPermAt r pg)

let private validateGuestRange (sb: UserProc) (userVa: int64) (len: int) (requireWritable: bool) : Result<unit, UserProcessError> =
    if len = 0 then
        if userVa = defaultStackVa + pageSize64 then Ok ()
        elif userVa < minCanonicalUserVa || userVa >= canonicalUserEnd then Error InvalidAddress
        elif not (isAllowedForProcess sb (userVa &&& ~~~pageMask) 1) then Error InvalidAddress
        else Ok ()
    else
        if userVa < minCanonicalUserVa || userVa >= canonicalUserEnd || int64 len > canonicalUserEnd - userVa then
            Error InvalidAddress
        else
            let firstPage = userVa &&& ~~~pageMask
            let lastPage = (userVa + int64 len - 1L) &&& ~~~pageMask
            let pageSpan = int ((lastPage - firstPage) / pageSize64) + 1
            if not (isAllowedForProcess sb firstPage pageSpan) then
                Error InvalidAddress
            else
                let mutable remaining = len
                let mutable curVa = userVa
                let mutable err : UserProcessError option = None
                while remaining > 0 && err = None do
                    let rIdx = findRegionForVa sb curVa
                    if rIdx < 0 then
                        err <- Some InvalidAddress
                    else
                        let r = sb.Regions.[rIdx]
                        let rel64 = curVa - r.UserVa
                        let pg = int (rel64 / pageSize64)
                        let within = int (rel64 &&& pageMask)
                        let perm = regionPermAt r pg
                        if requireWritable then
                            if (r.Kind <> PrivateRwNx && r.Kind <> LazyRwNx && r.Kind <> SharedAlias) || perm <> ReadWrite then
                                err <- Some Denied
                        elif perm = NoAccess || isGuardPerm perm then
                            err <- Some Denied
                        if err = None then
                            let avail = pageSize - within
                            let step = if remaining < avail then remaining else avail
                            curVa <- curVa + int64 step
                            remaining <- remaining - step
                match err with
                | Some e -> Error e
                | None -> Ok ()

/// Write bytes into the kernel/host RW alias of a `DualCodeWx` region (0-based
/// index into the `segments` array passed to `spawn`, or returned by `allocDualRegion`).
/// The ring-3 PTE stays RX-only.
let writeDualCode (sb: UserProc) (regionId: int) (offset: int) (bytes: byte[]) : Result<unit, UserProcessError> =
    if not sb.Alive then Error Revoked
    elif regionId < 0 || regionId >= sb.Regions.Count then Error NotFound
    else
        let r = sb.Regions.[regionId]
        if r.IsImplicitStack || r.Kind <> DualCodeWx then Error Denied
        else
            let cap = int64 r.Pages * pageSize64
            if offset < 0 || int64 offset > cap - int64 bytes.Length then Error InvalidAddress
            else
                let mutable written = 0
                while written < bytes.Length do
                    let at = offset + written
                    let pg = at / pageSize
                    let within = at % pageSize
                    let chunk = min (bytes.Length - written) (pageSize - within)
#if HOST_TEST
                    Array.blit bytes written r.HostPages.[pg] within chunk
#else
                    let dst = r.Frames.[pg]
                    for k = 0 to chunk - 1 do
                        kWr8 dst ((within + k) * 1<bytes>) (int bytes.[written + k])
#endif
                    written <- written + chunk
                Ok ()

// ---- Dynamic page protection, W^X commit & fault upcalls -------------------

/// Change per-page protection for a page-aligned range inside mapped regions of `sb`.
/// Strictly rejects upgrading `CodeRx` or `DualCodeWx` regions to `ReadWrite`.
/// Strictly rejects granting `ExecRead` on `LazyRwNx` regions.
/// Strictly prohibits `RWX` (no writable+executable `PagePerm` exists).
/// For `LazyRwNx` ranges, operates per region slice (sparse-safe on multi-GiB reservations),
/// and setting `NoAccess` uncommits present frames and refunds `sb.Owner.UsedPages`.
let protectPages (sb: UserProc) (userVa: int64) (pageCount: int) (perm: PagePerm) : Result<unit, UserProcessError> =
    if not sb.Alive then Error Revoked
    else
        if pageCount <= 0 || (userVa &&& pageMask) <> 0L || not (isAllowedForProcess sb userVa pageCount) then
            Error InvalidAddress
        else
            let endVa = userVa + int64 pageCount * pageSize64
            let phase3Slices = ResizeArray<struct (Region * int * int)>()
            let mutable needShootdown = false
            spaceLock sb.Space
            let res =
                // Pass 1: validate every region slice atomically before mutating any state or PTE.
                let mutable err : UserProcessError option = None
                let mutable curVa = userVa
                while curVa < endVa && err = None do
                    let rIdx = findRegionForVa sb curVa
                    if rIdx < 0 then
                        err <- Some InvalidAddress
                    else
                        let r = sb.Regions.[rIdx]
                        let rEnd = r.UserVa + int64 r.Pages * pageSize64
                        let sliceEnd = min endVa rEnd
                        if isWritablePerm perm && (r.Kind = CodeRx || r.Kind = DualCodeWx) then
                            err <- Some Denied
                        elif r.Kind = LazyRwNx && perm = ExecRead then
                            err <- Some Denied
                        elif r.Kind = SharedAlias &&
                             ((r.DefaultPerm = ExecRead && isWritablePerm perm) ||
                              (isWritablePerm r.DefaultPerm && perm = ExecRead) ||
                              (r.DefaultPerm = ReadOnly && (isWritablePerm perm || perm = ExecRead))) then
                            err <- Some Denied
#if !HOST_TEST
                        elif r.Kind <> LazyRwNx then
                            let mutable va = curVa
                            while va < sliceEnd && err = None do
                                if sb.Root = kptrNull || umLeafSlot sb.Root (va * 1L<userva>) = kptrNull then
                                    err <- Some BackendError
                                va <- va + pageSize64
#endif
                        curVa <- sliceEnd
                match err with
                | Some e -> Error e
                | None ->
                    let flags = pteFlagsForPerm perm
                    let mutable applyVa = userVa
                    while applyVa < endVa do
                        let r = sb.Regions.[findRegionForVa sb applyVa]
                        let rEnd = r.UserVa + int64 r.Pages * pageSize64
                        let sliceEnd = min endVa rEnd
                        let startPg = int ((applyVa - r.UserVa) / pageSize64)
                        let slicePages = int ((sliceEnd - applyVa) / pageSize64)
                        if r.Kind = LazyRwNx then
                            if perm = NoAccess then
                                setLazyPermRange r startPg slicePages perm
                                if uncommitLazyPhase1Locked sb r startPg slicePages > 0 then
                                    needShootdown <- true
                                    phase3Slices.Add (struct (r, startPg, slicePages))
                            else
                                if r.CommittedPages > 0 then
                                    if isGuardPerm perm || perm = ReadOnly then
                                        needShootdown <- true
                                    else
                                        let mutable p = 0
                                        while p < slicePages && not needShootdown do
                                            if isPermTightening (regionPermAt r (startPg + p)) perm then
                                                needShootdown <- true
                                            p <- p + 1
                                setLazyPermRange r startPg slicePages perm
#if !HOST_TEST
                                walkLazyLeaves sb.Root applyVa sliceEnd 2 flags |> ignore
#else
                                ignore flags
#endif
                        else
                            for p = 0 to slicePages - 1 do
                                let pg = startPg + p
                                if isPermTightening r.Perms.[pg] perm then
                                    needShootdown <- true
                                r.Perms.[pg] <- perm
#if !HOST_TEST
                                let va = applyVa + int64 p * pageSize64
                                let slot = umLeafSlot sb.Root (va * 1L<userva>)
                                let phys = int64 (paddrOfKva r.Frames.[pg]) &&& umPageAddressMask
                                let loanBit = if r.Kind = SharedAlias then umLoan else 0L
                                kWr64 slot 0<bytes> (phys ||| flags ||| loanBit)
#else
                                ignore flags
#endif
                        applyVa <- sliceEnd
                    Ok ()
            spaceUnlock sb.Space
            // Always perform TLB shootdown OUTSIDE spaceLock (never self-deadlock).
            if needShootdown then
                shootdownAddressSpace sb.Space |> ignore
            if phase3Slices.Count > 0 then
                spaceLock sb.Space
                for k = 0 to phase3Slices.Count - 1 do
                    let struct (r, startPg, slicePages) = phase3Slices.[k]
                    uncommitLazyPhase3Locked sb r startPg slicePages |> ignore
                spaceUnlock sb.Space
            res

/// Eagerly commit zero-filled physical frames into a reserved `LazyRwNx` range
/// with strict-W^X data permission (`ReadOnly`, `ReadWrite`, `GuardReadOnly`, or `GuardReadWrite`).
/// Charges `sb.Owner.UsedPages` atomically with rollback on budget/allocator failure.
let commitVirtualRange (sb: UserProc) (userVa: int64) (pages: int) (perm: PagePerm) : Result<unit, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif perm = NoAccess || perm = ExecRead then Error Denied
    elif pages <= 0 || (userVa &&& pageMask) <> 0L || not (isAllowedForProcess sb userVa pages) then Error InvalidAddress
    else
        let mutable needShootdown = false
        let rollbackSlices = ResizeArray<struct (Region * int)>()
        spaceLock sb.Space
        let res =
            let endVa = userVa + int64 pages * pageSize64
            let mutable curVa = userVa
            let mutable err : UserProcessError option = None
            let mutable newlyNeeded = 0
            while curVa < endVa && err = None do
                let rIdx = findRegionForVa sb curVa
                if rIdx < 0 then err <- Some InvalidAddress
                else
                    let r = sb.Regions.[rIdx]
                    if r.Kind <> LazyRwNx then err <- Some Denied
                    else
                        let pg = int ((curVa - r.UserVa) / pageSize64)
                        if isLazyPageCommitted sb r pg then
                            // Strict W^X: reject overwriting an already-committed ExecRead page via commit.
                            if regionPermAt r pg = ExecRead then err <- Some Denied
                        else
                            newlyNeeded <- newlyNeeded + 1
                        curVa <- curVa + pageSize64
            match err with
            | Some e -> Error e
            | None ->
                if newlyNeeded > sb.Owner.MemBudgetPages - sb.Owner.UsedPages then
                    Error BudgetExceeded
                else
                    let committedNow = ResizeArray<struct (Region * int * PagePerm)>()
                    let mutable applyVa = userVa
                    let mutable commitErr : UserProcessError option = None
                    while applyVa < endVa && commitErr = None do
                        let r = sb.Regions.[findRegionForVa sb applyVa]
                        let pg = int ((applyVa - r.UserVa) / pageSize64)
                        let prevPerm = regionPermAt r pg
                        let wasCommitted = isLazyPageCommitted sb r pg
                        setLazyPermRange r pg 1 perm
                        if not wasCommitted then
                            match commitLazyPage sb r pg with
                            | Ok () ->
                                committedNow.Add (struct (r, pg, prevPerm))
                            | Error e ->
                                setLazyPermRange r pg 1 prevPerm
                                commitErr <- Some e
                        else
                            if isPermTightening prevPerm perm || isGuardPerm perm then
                                needShootdown <- true
#if !HOST_TEST
                            let va = applyVa * 1L<userva>
                            let slot = umLeafSlot sb.Root va
                            if slot <> kptrNull then
                                let phys = kRd64 slot 0<bytes> &&& umPageAddressMask
                                kWr64 slot 0<bytes> (phys ||| pteFlagsForPerm perm)
#endif
                        applyVa <- applyVa + pageSize64
                    match commitErr with
                    | Some e ->
                        // Phase-1 rollback newly committed frames under spaceLock; shootdown + phase-3 outside.
                        for k = committedNow.Count - 1 downto 0 do
                            let struct (r, pg, prevPerm) = committedNow.[k]
                            if uncommitLazyPhase1Locked sb r pg 1 > 0 then
                                rollbackSlices.Add (struct (r, pg))
                            setLazyPermRange r pg 1 prevPerm
                        Error e
                    | None ->
                        if isGuardPerm perm then
                            needShootdown <- true
                        Ok ()
        spaceUnlock sb.Space
        if rollbackSlices.Count > 0 then
            shootdownAddressSpace sb.Space |> ignore
            spaceLock sb.Space
            for k = 0 to rollbackSlices.Count - 1 do
                let struct (r, pg) = rollbackSlices.[k]
                uncommitLazyPhase3Locked sb r pg 1 |> ignore
            spaceUnlock sb.Space
        elif needShootdown then
            shootdownAddressSpace sb.Space |> ignore
        res

/// Unmap and return physical frames for a page-aligned range inside reserved `LazyRwNx` region(s),
/// issuing a synchronous cross-core TLB shootdown OUTSIDE spaceLock before freeing frames.
let decommitVirtualRange (sb: UserProc) (userVa: int64) (pages: int) : Result<unit, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif pages <= 0 || (userVa &&& pageMask) <> 0L || not (isAllowedForProcess sb userVa pages) then Error InvalidAddress
    else
        let phase3Slices = ResizeArray<struct (Region * int * int)>()
        spaceLock sb.Space
        let res =
            let endVa = userVa + int64 pages * pageSize64
            let mutable curVa = userVa
            let mutable err : UserProcessError option = None
            while curVa < endVa && err = None do
                let rIdx = findRegionForVa sb curVa
                if rIdx < 0 then err <- Some InvalidAddress
                else
                    let r = sb.Regions.[rIdx]
                    if r.Kind <> LazyRwNx then err <- Some Denied
                    else curVa <- min endVa (r.UserVa + int64 r.Pages * pageSize64)
            match err with
            | Some e -> Error e
            | None ->
                let mutable applyVa = userVa
                while applyVa < endVa do
                    let r = sb.Regions.[findRegionForVa sb applyVa]
                    let rEnd = r.UserVa + int64 r.Pages * pageSize64
                    let sliceEnd = min endVa rEnd
                    let startPg = int ((applyVa - r.UserVa) / pageSize64)
                    let slicePages = int ((sliceEnd - applyVa) / pageSize64)
                    setLazyPermRange r startPg slicePages NoAccess
                    if uncommitLazyPhase1Locked sb r startPg slicePages > 0 then
                        phase3Slices.Add (struct (r, startPg, slicePages))
                    applyVa <- sliceEnd
                Ok ()
        spaceUnlock sb.Space
        if phase3Slices.Count > 0 then
            // Phase 2: shoot down TLBs strictly OUTSIDE spaceLock.
            shootdownAddressSpace sb.Space |> ignore
            // Phase 3: free unmapped frames under spaceLock.
            spaceLock sb.Space
            for k = 0 to phase3Slices.Count - 1 do
                let struct (r, startPg, slicePages) = phase3Slices.[k]
                uncommitLazyPhase3Locked sb r startPg slicePages |> ignore
            spaceUnlock sb.Space
        res

/// Change protection on a mapped range (including committed `LazyRwNx` VM pages -> `ExecRead`
/// for strict-W^X JIT/PE loaders, or `GuardReadOnly` / `GuardReadWrite`).
/// Returns the previous `PagePerm` of the first page. Triggers TLB shootdown OUTSIDE spaceLock.
let protectVirtualRange (sb: UserProc) (userVa: int64) (pages: int) (perm: PagePerm) : Result<PagePerm, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif pages <= 0 || (userVa &&& pageMask) <> 0L || not (isAllowedForProcess sb userVa pages) then Error InvalidAddress
    else
        let phase3Slices = ResizeArray<struct (Region * int * int)>()
        let mutable needShootdown = false
        spaceLock sb.Space
        let res =
            let endVa = userVa + int64 pages * pageSize64
            let mutable err : UserProcessError option = None
            let mutable firstPrev = NoAccess
            let mutable havePrev = false
            let mutable curVa = userVa
            while curVa < endVa && err = None do
                let rIdx = findRegionForVa sb curVa
                if rIdx < 0 then err <- Some InvalidAddress
                else
                    let r = sb.Regions.[rIdx]
                    let rEnd = r.UserVa + int64 r.Pages * pageSize64
                    let sliceEnd = min endVa rEnd
                    let startPg = int ((curVa - r.UserVa) / pageSize64)
                    let slicePages = int ((sliceEnd - curVa) / pageSize64)
                    if not havePrev then
                        firstPrev <- regionPermAt r startPg
                        havePrev <- true
                    if isWritablePerm perm && (r.Kind = CodeRx || r.Kind = DualCodeWx) then
                        err <- Some Denied
                    elif r.Kind = LazyRwNx && perm = ExecRead then
                        // Strict W^X: allow RX transition on LazyRwNx ONLY if every page is already committed.
                        let mutable p = 0
                        while p < slicePages && err = None do
                            if not (isLazyPageCommitted sb r (startPg + p)) then
                                err <- Some Denied
                            p <- p + 1
                    elif r.Kind = SharedAlias &&
                         ((r.DefaultPerm = ExecRead && isWritablePerm perm) ||
                          (isWritablePerm r.DefaultPerm && perm = ExecRead) ||
                          (r.DefaultPerm = ReadOnly && (isWritablePerm perm || perm = ExecRead))) then
                        err <- Some Denied
#if !HOST_TEST
                    elif r.Kind <> LazyRwNx then
                        let mutable va = curVa
                        while va < sliceEnd && err = None do
                            if sb.Root = kptrNull || umLeafSlot sb.Root (va * 1L<userva>) = kptrNull then
                                err <- Some BackendError
                            va <- va + pageSize64
#endif
                    curVa <- sliceEnd
            match err with
            | Some e -> Error e
            | None ->
                let flags = pteFlagsForPerm perm
                let mutable applyVa = userVa
                while applyVa < endVa do
                    let r = sb.Regions.[findRegionForVa sb applyVa]
                    let rEnd = r.UserVa + int64 r.Pages * pageSize64
                    let sliceEnd = min endVa rEnd
                    let startPg = int ((applyVa - r.UserVa) / pageSize64)
                    let slicePages = int ((sliceEnd - applyVa) / pageSize64)
                    if r.Kind = LazyRwNx then
                        if perm = NoAccess then
                            setLazyPermRange r startPg slicePages perm
                            if uncommitLazyPhase1Locked sb r startPg slicePages > 0 then
                                needShootdown <- true
                                phase3Slices.Add (struct (r, startPg, slicePages))
                        else
                            if r.CommittedPages > 0 then
                                for p = 0 to slicePages - 1 do
                                    if isPermTightening (regionPermAt r (startPg + p)) perm then
                                        needShootdown <- true
                            setLazyPermRange r startPg slicePages perm
#if !HOST_TEST
                            walkLazyLeaves sb.Root applyVa sliceEnd 2 flags |> ignore
#else
                            ignore flags
#endif
                    else
                        for p = 0 to slicePages - 1 do
                            let pg = startPg + p
                            if isPermTightening r.Perms.[pg] perm then
                                needShootdown <- true
                            r.Perms.[pg] <- perm
#if !HOST_TEST
                            let va = applyVa + int64 p * pageSize64
                            let slot = umLeafSlot sb.Root (va * 1L<userva>)
                            let phys = int64 (paddrOfKva r.Frames.[pg]) &&& umPageAddressMask
                            let loanBit = if r.Kind = SharedAlias then umLoan else 0L
                            kWr64 slot 0<bytes> (phys ||| flags ||| loanBit)
#else
                            ignore flags
#endif
                    applyVa <- sliceEnd
                Ok firstPrev
        spaceUnlock sb.Space
#if !HOST_TEST
        match res with
        | Ok _ -> pcidFlushSpaceRange sb.Root userVa pages
        | Error _ -> ()
#endif
        if needShootdown then
            shootdownAddressSpace sb.Space |> ignore
        if phase3Slices.Count > 0 then
            spaceLock sb.Space
            for k = 0 to phase3Slices.Count - 1 do
                let struct (r, startPg, slicePages) = phase3Slices.[k]
                uncommitLazyPhase3Locked sb r startPg slicePages |> ignore
            spaceUnlock sb.Space
        res

/// Query virtual memory state (0 = Free, 1 = Reserved, 2 = Committed), base VA,
/// contiguous span size in bytes, and protection for `userVa`.
let queryVirtualRange (sb: UserProc) (userVa: int64) : Result<VmQueryInfo, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif userVa < minCanonicalUserVa || userVa >= canonicalUserEnd then Error InvalidAddress
    else
        let pageVa = userVa &&& ~~~pageMask
        let rIdx = findRegionForVa sb pageVa
        if rIdx < 0 then
            Ok { BaseVa = pageVa; SizeBytes = pageSize64; State = 0L; Perm = NoAccess }
        else
            let r = sb.Regions.[rIdx]
            let pg = int ((pageVa - r.UserVa) / pageSize64)
            let perm = regionPermAt r pg
            let stateOf (p: int) =
                if r.Kind <> LazyRwNx then 2L
                elif isLazyPageCommitted sb r p then 2L
                else 1L
            let st = stateOf pg
            // Coalesce contiguous pages in this region with the same (state, perm).
            let mutable firstPg = pg
            let mutable lastPg = pg + 1
            if r.Kind <> LazyRwNx then
                while firstPg > 0 && r.Perms.[firstPg - 1] = perm do firstPg <- firstPg - 1
                while lastPg < r.Pages && r.Perms.[lastPg] = perm do lastPg <- lastPg + 1
            elif r.CommittedPages = 0 && r.SparsePerms.Count = 0 then
                firstPg <- 0
                lastPg <- r.Pages
            else
                // Bound scan on huge sparse regions to avoid O(GiB) loops.
                let scanLimit = 4096
                let mutable steps = 0
                while firstPg > 0 && steps < scanLimit && regionPermAt r (firstPg - 1) = perm && stateOf (firstPg - 1) = st do
                    firstPg <- firstPg - 1
                    steps <- steps + 1
                steps <- 0
                while lastPg < r.Pages && steps < scanLimit && regionPermAt r lastPg = perm && stateOf lastPg = st do
                    lastPg <- lastPg + 1
                    steps <- steps + 1
            Ok {
                BaseVa = r.UserVa + int64 firstPg * pageSize64
                SizeBytes = int64 (lastPg - firstPg) * pageSize64
                State = st
                Perm = perm
            }

/// Atomically check whether `faultVa` hit a `PAGE_GUARD` page (`GuardReadOnly` or `GuardReadWrite`).
/// If so, clears the one-shot `PAGE_GUARD` bit (restoring `ReadOnly`/`ReadWrite` in region metadata
/// and hardware PTE, committing a zeroed frame if lazy uncommitted), flushes + shoots down TLB,
/// and returns `true` so the caller delivers `STATUS_GUARD_PAGE_VIOLATION` (`0x80000001`).
let tryClearGuardPage (sb: UserProc) (faultVa: int64) : bool =
    if not sb.Alive || not (domainChainActive sb.Owner) then false
    else
        let pageVa = faultVa &&& ~~~pageMask
        if not (isAllowedForProcess sb pageVa 1) then false
        else
            spaceLock sb.Space
            let cleared =
                let rIdx = findRegionForVa sb pageVa
                if rIdx < 0 then false
                else
                    let r = sb.Regions.[rIdx]
                    let pg = int ((pageVa - r.UserVa) / pageSize64)
                    let perm = regionPermAt r pg
                    if not (isGuardPerm perm) then false
                    else
                        let restored = unguardPerm perm
                        let sharedSealedBlock =
                            match r.Shared with
                            | Some sr when restored = ReadWrite && sr.Sealed -> true
                            | _ -> false
                        if sharedSealedBlock then false
                        elif r.Kind = LazyRwNx then
                            setLazyPermRange r pg 1 restored
                            if not (isLazyPageCommitted sb r pg) then
                                match commitLazyPage sb r pg with
                                | Ok () -> true
                                | Error _ ->
                                    setLazyPermRange r pg 1 perm
                                    false
                            else
#if !HOST_TEST
                                let slot = umLeafSlot sb.Root (pageVa * 1L<userva>)
                                if slot <> kptrNull then
                                    let phys = kRd64 slot 0<bytes> &&& umPageAddressMask
                                    kWr64 slot 0<bytes> (phys ||| pteFlagsForPerm restored)
#endif
                                true
                        else
                            r.Perms.[pg] <- restored
#if !HOST_TEST
                            let slot = umLeafSlot sb.Root (pageVa * 1L<userva>)
                            if slot <> kptrNull then
                                let phys = int64 (paddrOfKva r.Frames.[pg]) &&& umPageAddressMask
                                let loanBit = if r.Kind = SharedAlias then umLoan else 0L
                                kWr64 slot 0<bytes> (phys ||| pteFlagsForPerm restored ||| loanBit)
#endif
                            true
            spaceUnlock sb.Space
            if cleared then
                shootdownAddressSpace sb.Space |> ignore
            cleared

/// Reserve a new non-overlapping `LazyRwNx` virtual region with zero eager physical
/// frames or page tables. Strictly rejects `ExecRead` (data reservations are NX).
let allocVirtualRegion (sb: UserProc) (userVa: int64) (pages: int) (defaultPerm: PagePerm) : Result<int, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif pages <= 0 || (userVa &&& pageMask) <> 0L then Error InvalidSegment
    elif defaultPerm = ExecRead then Error Denied
    elif not (isAllowedForProcess sb userVa pages) then Error InvalidAddress
    else
        let mutable overlaps = false
        let mutable i = 0
        while i < sb.Regions.Count && not overlaps do
            let r = sb.Regions.[i]
            if rangesOverlap userVa pages r.UserVa r.Pages then overlaps <- true
            i <- i + 1
        if overlaps then Error InvalidSegment
        else
            sb.Regions.Add (lazyRegionNew userVa pages defaultPerm)
            Ok (sb.Regions.Count - 1)

/// Uncommit and release a page-aligned range covered strictly by `LazyRwNx` region(s).
/// Supports full removal, edge trimming, and splitting so the VA range can be reused.
let freeVirtualRegion (sb: UserProc) (userVa: int64) (pages: int) : Result<unit, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif pages <= 0 || (userVa &&& pageMask) <> 0L || not (isAllowedForProcess sb userVa pages) then Error InvalidAddress
    else
        let endVa = userVa + int64 pages * pageSize64
        let phase3Slices = ResizeArray<struct (Region * int * int)>()
        spaceLock sb.Space
        let validateErr =
            let mutable curVa = userVa
            let mutable err : UserProcessError option = None
            while curVa < endVa && err = None do
                let rIdx = findRegionForVa sb curVa
                if rIdx < 0 then
                    err <- Some InvalidAddress
                else
                    let r = sb.Regions.[rIdx]
                    if r.Kind <> LazyRwNx then
                        err <- Some Denied
                    else
                        let rEnd = r.UserVa + int64 r.Pages * pageSize64
                        curVa <- min endVa rEnd
            if err = None then
                for i = sb.Regions.Count - 1 downto 0 do
                    let r = sb.Regions.[i]
                    if r.Kind = LazyRwNx then
                        let rEnd = r.UserVa + int64 r.Pages * pageSize64
                        let ovStart = max userVa r.UserVa
                        let ovEnd = min endVa rEnd
                        if ovStart < ovEnd then
                            let ovStartPg = int ((ovStart - r.UserVa) / pageSize64)
                            let ovCountPg = int ((ovEnd - ovStart) / pageSize64)
                            setLazyPermRange r ovStartPg ovCountPg NoAccess
                            if uncommitLazyPhase1Locked sb r ovStartPg ovCountPg > 0 then
                                phase3Slices.Add (struct (r, ovStartPg, ovCountPg))
            err
        spaceUnlock sb.Space
        match validateErr with
        | Some e -> Error e
        | None ->
            if phase3Slices.Count > 0 then
                shootdownAddressSpace sb.Space |> ignore
            spaceLock sb.Space
            for k = 0 to phase3Slices.Count - 1 do
                let struct (r, ovStartPg, ovCountPg) = phase3Slices.[k]
                uncommitLazyPhase3Locked sb r ovStartPg ovCountPg |> ignore
            let mutable i = sb.Regions.Count - 1
            while i >= 0 do
                let r = sb.Regions.[i]
                if r.Kind = LazyRwNx then
                    let rEnd = r.UserVa + int64 r.Pages * pageSize64
                    let ovStart = max userVa r.UserVa
                    let ovEnd = min endVa rEnd
                    if ovStart < ovEnd then
                        let hasLeft = ovStart > r.UserVa
                        let hasRight = ovEnd < rEnd
                        if not hasLeft && not hasRight then
                            sb.Regions.RemoveAt i
                        else
                            let leftPages = int ((ovStart - r.UserVa) / pageSize64)
                            let rightStartPg = int ((ovEnd - r.UserVa) / pageSize64)
                            let rightPages = r.Pages - rightStartPg
                            let makeSub (subVa: int64) (subOffPg: int) (subCountPg: int) : Region =
                                let sp = copySparseSubrange r subOffPg subCountPg
#if HOST_TEST
                                let hp = ResizeArray<struct (int * byte[])>()
                                for k = 0 to r.LazyHostPages.Count - 1 do
                                    let struct (pg, bytes) = r.LazyHostPages.[k]
                                    if pg >= subOffPg && pg < subOffPg + subCountPg then
                                        hp.Add (struct (pg - subOffPg, bytes))
                                {
                                    UserVa = subVa
                                    Pages = subCountPg
                                    Kind = LazyRwNx
                                    IsImplicitStack = false
                                    Perms = [||]
                                    DefaultPerm = r.DefaultPerm
                                    SparsePerms = sp
                                    CommittedPages = hp.Count
                                    Shared = None
                                    SharedOffsetPages = 0
                                    HostPages = [||]
                                    LazyHostPages = hp
                                }
#else
                                let subEndVa = subVa + int64 subCountPg * pageSize64
                                let cnt = if r.CommittedPages = 0 then 0 else walkLazyLeaves sb.Root subVa subEndVa 0 0L
                                {
                                    UserVa = subVa
                                    Pages = subCountPg
                                    Kind = LazyRwNx
                                    IsImplicitStack = false
                                    Perms = [||]
                                    DefaultPerm = r.DefaultPerm
                                    SparsePerms = sp
                                    CommittedPages = cnt
                                    Shared = None
                                    SharedOffsetPages = 0
                                    Frames = [||]
                                }
#endif
                            if hasLeft && hasRight then
                                let leftR = makeSub r.UserVa 0 leftPages
                                let rightR = makeSub ovEnd rightStartPg rightPages
                                sb.Regions.[i] <- leftR
                                sb.Regions.Insert (i + 1, rightR)
                            elif hasLeft then
                                sb.Regions.[i] <- makeSub r.UserVa 0 leftPages
                            else
                                sb.Regions.[i] <- makeSub ovEnd rightStartPg rightPages
                i <- i - 1
            spaceUnlock sb.Space
            Ok ()

/// Demand zero-fill a non-present user `#PF` on a `LazyRwNx` page whose policy permits
/// the attempted read/write. Serialized under `spaceLock` against `decommitVirtualRange`.
let tryHandleDemandPageFault (sb: UserProc) (faultVa: int64) (errCode: int64) : bool =
    if not sb.Alive || not (domainChainActive sb.Owner) then false
    // Require P=0 (not present), U=1 (user), RSVD=0, I/D=0 (not instruction fetch).
    elif (errCode &&& 0x1DL) <> 0x04L then false
    else
        let pageVa = faultVa &&& ~~~pageMask
        if not (isAllowedForProcess sb pageVa 1) then false
        else
            spaceLock sb.Space
            let handled =
                if not sb.Alive || not (domainChainActive sb.Owner) then false
                else
                    let rIdx = findRegionForVa sb pageVa
                    if rIdx < 0 then false
                    else
                        let r = sb.Regions.[rIdx]
                        if r.Kind <> LazyRwNx then false
                        else
                            let pg = int ((pageVa - r.UserVa) / pageSize64)
                            let perm = regionPermAt r pg
                            let isWrite = (errCode &&& 2L) <> 0L
                            let allowed =
                                if isWrite then perm = ReadWrite
                                else perm = ReadOnly || perm = ReadWrite
                            if not allowed then false
                            else
                                match commitLazyPage sb r pg with
                                | Ok () -> true
                                | Error _ -> false
            spaceUnlock sb.Space
            handled

/// Allocate a new non-overlapping `DualCodeWx` region in a live user process, charging
/// `sb.Owner.MemBudgetPages`. Returns the regionId for `writeDualCode` and `sealRegionRx`.
let allocDualRegion (sb: UserProc) (userVa: int64) (pages: int) : Result<int, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif pages <= 0 || (userVa &&& pageMask) <> 0L then Error InvalidSegment
    else
        if not (isAllowedForProcess sb userVa pages) then Error InvalidAddress
        else
            let mutable overlaps = false
            let mutable i = 0
            while i < sb.Regions.Count && not overlaps do
                let r = sb.Regions.[i]
                if rangesOverlap userVa pages r.UserVa r.Pages then overlaps <- true
                i <- i + 1
            if overlaps then Error InvalidSegment
            elif pages > sb.Owner.MemBudgetPages - sb.Owner.UsedPages then Error BudgetExceeded
            else
#if HOST_TEST
                let hostPages = Array.init pages (fun _ -> Array.zeroCreate<byte> pageSize)
                let region = {
                    UserVa = userVa
                    Pages = pages
                    Kind = DualCodeWx
                    IsImplicitStack = false
                    Perms = Array.create pages ExecRead
                    DefaultPerm = ExecRead
                    SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
                    CommittedPages = 0
                    Shared = None
                    SharedOffsetPages = 0
                    HostPages = hostPages
                    LazyHostPages = ResizeArray<struct (int * byte[])>()
                }
                sb.Regions.Add region
                sb.PageCount <- sb.PageCount + pages
                sb.Owner.UsedPages <- sb.Owner.UsedPages + pages
                Ok (sb.Regions.Count - 1)
#else
                if sb.Root = kptrNull then Error BackendError
                else
                    let frames = Array.create pages kptrNull
                    let mutable ok = true
                    let mutable p = 0
                    while ok && p < pages do
                        let page = umTryNewPage ()
                        if page = kptrNull then
                            ok <- false
                        else
                            let va = (userVa + int64 p * pageSize64) * 1L<userva>
                            if not (umTryMapUserPage sb.Root va (paddrOfKva page) rxPteFlags) then
                                pageFreeK page
                                ok <- false
                            else
                                frames.[p] <- page
                                p <- p + 1
                    if not ok then
                        // Roll back pages mapped during this failed call.
                        for q = 0 to p - 1 do
                            let va = (userVa + int64 q * pageSize64) * 1L<userva>
                            let slot = umLeafSlot sb.Root va
                            if slot <> kptrNull then
                                kWr64 slot 0<bytes> 0L
                            pageFreeK frames.[q]
                        Error BackendError
                    else
                        let region = {
                            UserVa = userVa
                            Pages = pages
                            Kind = DualCodeWx
                            IsImplicitStack = false
                            Perms = Array.create pages ExecRead
                            DefaultPerm = ExecRead
                            SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
                            CommittedPages = 0
                            Shared = None
                            SharedOffsetPages = 0
                            Frames = frames
                        }
                        sb.Regions.Add region
                        sb.PageCount <- sb.PageCount + pages
                        sb.Owner.UsedPages <- sb.Owner.UsedPages + pages
                        Ok (sb.Regions.Count - 1)
#endif

/// One-way transition turning a `PrivateRwNx` or `DualCodeWx` region into immutable `CodeRx`.
/// Permanently drops writeability: subsequent `writeDualCode`, `writeGuest`, or
/// `protectPages ... ReadWrite` return `Error Denied`.
let sealRegionRx (sb: UserProc) (regionId: int) : Result<unit, UserProcessError> =
    if not sb.Alive then Error Revoked
    elif regionId < 0 || regionId >= sb.Regions.Count then Error NotFound
    else
        let r = sb.Regions.[regionId]
        if r.IsImplicitStack || r.Kind = LazyRwNx || r.Kind = SharedAlias then Error Denied
        elif r.Kind = CodeRx then Ok ()
        else
#if !HOST_TEST
            let mutable missing = false
            for p = 0 to r.Pages - 1 do
                if r.Perms.[p] <> NoAccess then
                    let va = (r.UserVa + int64 p * pageSize64) * 1L<userva>
                    if sb.Root = kptrNull || umLeafSlot sb.Root va = kptrNull then
                        missing <- true
            if missing then Error BackendError
            else
                r.Kind <- CodeRx
                for p = 0 to r.Pages - 1 do
                    if r.Perms.[p] <> NoAccess then
                        r.Perms.[p] <- ExecRead
                        let va = (r.UserVa + int64 p * pageSize64) * 1L<userva>
                        let slot = umLeafSlot sb.Root va
                        let phys = int64 (paddrOfKva r.Frames.[p]) &&& umPageAddressMask
                        kWr64 slot 0<bytes> (phys ||| rxPteFlags)
                Ok ()
#else
            r.Kind <- CodeRx
            for p = 0 to r.Pages - 1 do
                if r.Perms.[p] <> NoAccess then
                    r.Perms.[p] <- ExecRead
            Ok ()
#endif

// ---- Refcounted shared-frame dual-VA mappings (strict W^X) ----------------

/// Physical identity: `a` and `b` are one record iff flipping `a.HandleLive` changes
/// `b.HandleLive` from its own prior value (distinct records may hold different values).
let private sameShared (a: SharedRegion) (b: SharedRegion) : bool =
    let savedA = a.HandleLive
    let savedB = b.HandleLive
    a.HandleLive <- not savedA
    let same = b.HandleLive <> savedB
    a.HandleLive <- savedA
    same

let private findSharedIndex (owner: Domain) (sr: SharedRegion) : int =
    let mutable idx = -1
    let mutable i = 0
    while i < owner.SharedRegions.Count && idx < 0 do
        if sameShared owner.SharedRegions.[i] sr then idx <- i
        i <- i + 1
    idx

/// Allocate a refcounted shared-frame backing object charged against `d.MemBudgetPages`.
/// Frames stay alive until the handle is released AND every mapped alias is unmapped or reaped.
let createSharedRegion (d: Domain) (pages: int) : Result<SharedRegion, UserProcessError> =
    if not (domainChainActive d) then Error Revoked
    elif pages <= 0 then Error InvalidSegment
    elif pages > d.MemBudgetPages - d.UsedPages then Error BudgetExceeded
    else
#if HOST_TEST
        let hostPages = Array.init pages (fun _ -> Array.zeroCreate<byte> pageSize)
        let sr = {
            Owner = d
            Pages = pages
            RefCount = 1
            RwMapCount = 0
            RxMapCount = 0
            Sealed = false
            HandleLive = true
            Freed = false
            FreeCount = 0
            HostPages = hostPages
        }
        d.UsedPages <- d.UsedPages + pages
        d.SharedRegions.Add sr
        Ok sr
#else
        let frames = Array.create pages kptrNull
        let mutable ok = true
        let mutable p = 0
        while ok && p < pages do
            let page = umTryNewPage ()
            if page = kptrNull then
                ok <- false
            else
                frames.[p] <- page
                p <- p + 1
        if not ok then
            for q = 0 to p - 1 do
                pageFreeK frames.[q]
            Error BackendError
        else
            let sr = {
                Owner = d
                Pages = pages
                RefCount = 1
                RwMapCount = 0
                RxMapCount = 0
                Sealed = false
                HandleLive = true
                Freed = false
                FreeCount = 0
                Frames = frames
            }
            d.UsedPages <- d.UsedPages + pages
            d.SharedRegions.Add sr
            Ok sr
#endif

/// Release the creator handle reference on `sr`. Idempotent.
/// Existing mappings remain valid until unmapped or reaped; frames are freed and
/// domain budget returned only when the final reference drops.
let releaseSharedRegion (sr: SharedRegion) : unit =
    if sr.HandleLive then
        sr.HandleLive <- false
        if sr.Owner.Active then
            let idx = findSharedIndex sr.Owner sr
            if idx >= 0 then
                sr.Owner.SharedRegions.RemoveAt idx
        sharedRegionDecRef sr

let private hasRegionOverlap (sb: UserProc) (userVa: int64) (pages: int) : bool =
    let mutable overlaps = false
    let mutable i = 0
    while i < sb.Regions.Count && not overlaps do
        let r = sb.Regions.[i]
        if rangesOverlap userVa pages r.UserVa r.Pages then overlaps <- true
        i <- i + 1
    overlaps

/// Map a subrange `[offsetPages, offsetPages + mapPages)` of `sr` into `sb` at `userVa`
/// with a single strict-W^X `PagePerm` (`ExecRead`, `ReadWrite`, `ReadOnly`, or `NoAccess`).
/// On kernel builds, leaf PTEs carry `umLoan` so `umFreeUserTable` never double-frees shared frames.
let private mapSharedRegionInternal
    (allowDualExec: bool)
    (sb: UserProc)
    (sr: SharedRegion)
    (userVa: int64)
    (offsetPages: int)
    (mapPages: int)
    (perm: PagePerm)
    : Result<int, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif not sr.HandleLive || sr.Freed || not (domainChainActive sr.Owner) then Error Revoked
    elif mapPages <= 0 || offsetPages < 0 || offsetPages > sr.Pages - mapPages then Error InvalidSegment
    elif (userVa &&& pageMask) <> 0L then Error InvalidSegment
    elif not (isAllowedForProcess sb userVa mapPages) then Error InvalidAddress
    // Strict W^X: reject simultaneous RW (including GuardReadWrite) + RX unless explicitly dual-exec.
    elif isWritablePerm perm && sr.Sealed then Error Denied
    elif not allowDualExec && perm = ExecRead && sr.RwMapCount > 0 then Error Denied
    elif not allowDualExec && isWritablePerm perm && sr.RxMapCount > 0 then Error Denied
    else
        spaceLock sb.Space
        let res =
            if hasRegionOverlap sb userVa mapPages then Error InvalidSegment
            else
#if HOST_TEST
                let aliasPages = Array.init mapPages (fun p -> sr.HostPages.[offsetPages + p])
                let region = {
                    UserVa = userVa
                    Pages = mapPages
                    Kind = SharedAlias
                    IsImplicitStack = false
                    Perms = Array.create mapPages perm
                    DefaultPerm = perm
                    SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
                    CommittedPages = 0
                    Shared = Some sr
                    SharedOffsetPages = offsetPages
                    HostPages = aliasPages
                    LazyHostPages = ResizeArray<struct (int * byte[])>()
                }
                sr.RefCount <- sr.RefCount + 1
                if isWritablePerm perm then
                    sr.RwMapCount <- sr.RwMapCount + 1
                if perm = ExecRead then
                    sr.RxMapCount <- sr.RxMapCount + 1
                sb.Regions.Add region
                Ok (sb.Regions.Count - 1)
#else
                if sb.Root = kptrNull then Error BackendError
                else
                    let flags = pteFlagsForPerm perm ||| umLoan
                    let aliasFrames = Array.create mapPages kptrNull
                    let mutable ok = true
                    let mutable p = 0
                    while ok && p < mapPages do
                        let frame = sr.Frames.[offsetPages + p]
                        let va = (userVa + int64 p * pageSize64) * 1L<userva>
                        if frame = kptrNull || not (umTryMapUserPage sb.Root va (paddrOfKva frame) flags) then
                            ok <- false
                        else
                            aliasFrames.[p] <- frame
                            p <- p + 1
                    if not ok then
                        for q = 0 to p - 1 do
                            let va = (userVa + int64 q * pageSize64) * 1L<userva>
                            let slot = umLeafSlot sb.Root va
                            if slot <> kptrNull then
                                kWr64 slot 0<bytes> 0L
                        Error BackendError
                    else
                        let region = {
                            UserVa = userVa
                            Pages = mapPages
                            Kind = SharedAlias
                            IsImplicitStack = false
                            Perms = Array.create mapPages perm
                            DefaultPerm = perm
                            SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
                            CommittedPages = 0
                            Shared = Some sr
                            SharedOffsetPages = offsetPages
                            Frames = aliasFrames
                        }
                        sr.RefCount <- sr.RefCount + 1
                        if isWritablePerm perm then
                            sr.RwMapCount <- sr.RwMapCount + 1
                        if perm = ExecRead then
                            sr.RxMapCount <- sr.RxMapCount + 1
                        sb.Regions.Add region
                        Ok (sb.Regions.Count - 1)
#endif
        spaceUnlock sb.Space
        res

let mapSharedRegion
    (sb: UserProc)
    (sr: SharedRegion)
    (userVa: int64)
    (offsetPages: int)
    (mapPages: int)
    (perm: PagePerm)
    : Result<int, UserProcessError> =
    mapSharedRegionInternal false sb sr userVa offsetPages mapPages perm

let mapSharedRegionAllowDual
    (sb: UserProc)
    (sr: SharedRegion)
    (userVa: int64)
    (offsetPages: int)
    (mapPages: int)
    (perm: PagePerm)
    : Result<int, UserProcessError> =
    mapSharedRegionInternal true sb sr userVa offsetPages mapPages perm

/// Unmap a `SharedAlias` region whose base matches `userVa`, clearing its leaf PTEs
/// under spaceLock, issuing TLB shootdown OUTSIDE spaceLock, then decrementing refcount.
let unmapSharedRegion (sb: UserProc) (userVa: int64) : Result<unit, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif (userVa &&& pageMask) <> 0L || not (isAllowedForProcess sb userVa 1) then Error InvalidAddress
    else
        spaceLock sb.Space
        let removed =
            let mutable idx = -1
            let mutable i = 0
            while i < sb.Regions.Count && idx < 0 do
                let r = sb.Regions.[i]
                if r.UserVa = userVa && r.Kind = SharedAlias then
                    idx <- i
                i <- i + 1
            if idx < 0 then None
            else
                let r = sb.Regions.[idx]
                sb.Regions.RemoveAt idx
#if HOST_TEST
                for p = 0 to r.HostPages.Length - 1 do
                    r.HostPages.[p] <- [||]
#else
                if sb.Root <> kptrNull then
                    for p = 0 to r.Pages - 1 do
                        let va = (r.UserVa + int64 p * pageSize64) * 1L<userva>
                        let slot = umLeafSlot sb.Root va
                        if slot <> kptrNull then
                            kWr64 slot 0<bytes> 0L
                for p = 0 to r.Frames.Length - 1 do
                    r.Frames.[p] <- kptrNull
#endif
                Some r
        spaceUnlock sb.Space
        match removed with
        | None -> Error NotFound
        | Some r ->
            // Synchronous cross-core TLB/PCID shootdown OUTSIDE spaceLock before dropping refcount.
#if !HOST_TEST
            if sb.Root <> kptrNull then
                pcidFlushSpaceRange sb.Root r.UserVa r.Pages
#endif
            shootdownAddressSpace sb.Space |> ignore
            match r.Shared with
            | Some sr ->
                if isWritablePerm r.DefaultPerm && sr.RwMapCount > 0 then
                    sr.RwMapCount <- sr.RwMapCount - 1
                if r.DefaultPerm = ExecRead && sr.RxMapCount > 0 then
                    sr.RxMapCount <- sr.RxMapCount - 1
                r.Shared <- None
                sharedRegionDecRef sr
            | None -> ()
            Ok ()

/// Atomically map two separate non-overlapping canonical VAs backed by the exact same
/// physical frames of `sr`: `rxVa` as `ExecRead` (`rxPteFlags`, no write) and `rwVa` as
/// `ReadWrite` (`rwNxPteFlags`, no exec). Never maps `RWX`.
let mapDualSharedPair
    (sb: UserProc)
    (sr: SharedRegion)
    (rxVa: int64)
    (rwVa: int64)
    (offsetPages: int)
    (mapPages: int)
    : Result<int * int, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif not sr.HandleLive || sr.Freed || not (domainChainActive sr.Owner) then Error Revoked
    elif mapPages <= 0 || offsetPages < 0 || offsetPages > sr.Pages - mapPages then Error InvalidSegment
    elif (rxVa &&& pageMask) <> 0L || (rwVa &&& pageMask) <> 0L then Error InvalidSegment
    elif not (isAllowedForProcess sb rxVa mapPages) || not (isAllowedForProcess sb rwVa mapPages) then Error InvalidAddress
    elif rangesOverlap rxVa mapPages rwVa mapPages then Error InvalidSegment
    else
        match mapSharedRegionAllowDual sb sr rxVa offsetPages mapPages ExecRead with
        | Error e -> Error e
        | Ok rxId ->
            match mapSharedRegionAllowDual sb sr rwVa offsetPages mapPages ReadWrite with
            | Error e ->
                unmapSharedRegion sb rxVa |> ignore
                Error e
            | Ok rwId ->
                Ok (rxId, rwId)

/// Register an executable ring-3 `#PF` fault upcall handler in `sb`.
let registerFaultUpcall (sb: UserProc) (handlerVa: int64) : Result<unit, UserProcessError> =
    if not sb.Alive then Error Revoked
    elif not (isExecutableVa sb handlerVa) then Error InvalidAddress
    else
        sb.FaultUpcallVa <- Some handlerVa
        Ok ()

/// Mark the end of an active `#PF` fault upcall so subsequent faults may be delivered.
let completeFaultUpcall (sb: UserProc) : unit =
    sb.InFaultUpcall <- false

/// Decide whether a `#PF` should be delivered to the registered ring-3 upcall or propagated.
/// Sets `sb.InFaultUpcall` when returning `DeliverToUpcall` to guard against recursive `#PF`.
let simulateFaultDelivery (sb: UserProc) (faultLocation: int64) (errorCode: int64) : FaultDelivery =
    if not sb.Alive then PropagateFault
    else
        match sb.FaultUpcallVa with
        | None -> PropagateFault
        | Some _ when sb.InFaultUpcall -> PropagateFault
        | Some handlerVa ->
            sb.InFaultUpcall <- true
            DeliverToUpcall (handlerVa, faultLocation, errorCode)

// ---- Multi-thread shared CR3, TLS (FS/GS), & bucketed futex ----------------

let private publishThread (sb: UserProc) (entryVa: int64) (stackVa: int64) (arg0: int64) (hwState: KernelPage) : UserThread =
    let th = {
        Id = sb.NextThreadId
        Space = sb.Space
        UserProc = sb
        Generation = sb.Generation
        EntryVa = entryVa
        StackVa = stackVa
        Arg0 = arg0
        FsBase = 0L
        GsBase = 0L
        ExceptionRip = 0L
        ExceptionStackTop = 0L
        ExceptionStackSize = 0L
        InExceptionHandler = false
        RunningCpu = -1
        LastTlbGen = addressSpaceTlbGen sb.Space
        State = ThreadState.Ready
        FutexWaiter = None
        FutexTimedOut = false
        PendingSignals = 0L
        SignalMask = 0L
        InSignalFrame = false
        SupvPending = None
#if !HOST_TEST
        HwState = hwState
#endif
    }
    sb.NextThreadId <- sb.NextThreadId + 1
    sb.Threads.Add th
    sb.LiveThreadCount <- sb.LiveThreadCount + 1
    sb.Owner.UsedThreads <- sb.Owner.UsedThreads + 1
    th

/// Spawn a new thread sharing `sb`'s address space (CR3), charging `sb.Owner.UsedThreads`.
/// Validates `entryVa` is executable and `stackVa` is 16-byte aligned and writable.
/// On kernel builds, allocates and initializes a private hardware register state page.
let spawnThread (sb: UserProc) (entryVa: int64) (stackVa: int64) (arg0: int64) : Result<UserThread, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif not (supervisionLive sb.Supervision) then Error Revoked
    elif sb.Owner.UsedThreads >= sb.Owner.MaxThreads then Error BudgetExceeded
    elif not (isExecutableVa sb entryVa) then Error InvalidAddress
    elif (stackVa &&& 15L) <> 0L || not (isWritableVa sb stackVa) then Error InvalidAddress
    else
#if !HOST_TEST
        if sb.Root = kptrNull then Error BackendError
        else
            let thState = umTryNewPage ()
            if thState = kptrNull then Error BackendError
            else
                umInitState thState (paddrOfKva sb.Root) (entryVa * 1L<userva>) stackVa arg0
                spaceLock sb.Space
                let th = publishThread sb entryVa stackVa arg0 thState
                spaceUnlock sb.Space
                Ok th
#else
        spaceLock sb.Space
        let th = publishThread sb entryVa stackVa arg0 noPage
        spaceUnlock sb.Space
        Ok th
#endif

let private isValidTlsBase (baseVa: int64) : bool =
    baseVa = 0L || (baseVa >= minCanonicalUserVa && baseVa <= maxCanonicalUserVa)

/// Set a live thread's x86-64 `%fs` TLS base (MSR 0xC0000100).
/// Accepts 0L (cleared) or any canonical user VA in `minCanonicalUserVa .. maxCanonicalUserVa`.
let setThreadFsBase (th: UserThread) (fsBase: int64) : Result<unit, UserProcessError> =
    let sb = th.UserProc
    if not sb.Alive || not (domainChainActive sb.Owner) || th.Generation <> sb.Generation then Error Revoked
    else
        match th.State with
        | ThreadState.Exited _ | ThreadState.Killed -> Error Revoked
        | ThreadState.Ready | ThreadState.BlockedOnFutex _ ->
            if isValidTlsBase fsBase then
                th.FsBase <- fsBase
                Ok ()
            else
                Error InvalidAddress

/// Set a live thread's user x86-64 `%gs` TLS/TEB base (staged in IA32_KERNEL_GS_BASE 0xC0000102
/// and swapped into user `%gs` via SWAPGS on ring-3 entry so kernel GS_BASE stays per-CPU).
/// Accepts 0L (cleared) or any canonical user VA in `minCanonicalUserVa .. maxCanonicalUserVa`.
let setThreadGsBase (th: UserThread) (gsBase: int64) : Result<unit, UserProcessError> =
    let sb = th.UserProc
    if not sb.Alive || not (domainChainActive sb.Owner) || th.Generation <> sb.Generation then Error Revoked
    else
        match th.State with
        | ThreadState.Exited _ | ThreadState.Killed -> Error Revoked
        | ThreadState.Ready | ThreadState.BlockedOnFutex _ ->
            if isValidTlsBase gsBase then
                th.GsBase <- gsBase
                Ok ()
            else
                Error InvalidAddress

/// Set the main thread's `%fs` base on a single-threaded `UserProc`.
let setProcessFsBase (sb: UserProc) (fsBase: int64) : Result<unit, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif isValidTlsBase fsBase then
        sb.FsBase <- fsBase
        Ok ()
    else Error InvalidAddress

/// Set the main thread's user `%gs` base (TEB) on a single-threaded `UserProc`.
let setProcessGsBase (sb: UserProc) (gsBase: int64) : Result<unit, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif isValidTlsBase gsBase then
        sb.GsBase <- gsBase
        Ok ()
    else Error InvalidAddress

/// Mark a thread exited, cancel any queued futex wait, free its hardware state page,
/// and release its thread budget slot. Idempotent on already exited/killed threads.
let exitThread (th: UserThread) (code: int64) : unit =
    match th.State with
    | ThreadState.Ready | ThreadState.BlockedOnFutex _ ->
        futexCancelThread th
        th.State <- ThreadState.Exited code
        supvAbort th.SupvPending
        th.SupvPending <- None
        th.FsBase <- 0L
        th.GsBase <- 0L
        th.RunningCpu <- -1
        th.ExceptionRip <- 0L
        th.ExceptionStackTop <- 0L
        th.ExceptionStackSize <- 0L
        th.InExceptionHandler <- false
#if !HOST_TEST
        freeThreadState th
#endif
        let sb = th.UserProc
        spaceLock sb.Space
        if sb.LiveThreadCount > 0 then
            sb.LiveThreadCount <- sb.LiveThreadCount - 1
        if sb.Alive && sb.Owner.Active && sb.Owner.UsedThreads > 0 then
            sb.Owner.UsedThreads <- sb.Owner.UsedThreads - 1
        spaceUnlock sb.Space
    | ThreadState.Exited _ | ThreadState.Killed -> ()

let private readGuestInt32Le (sb: UserProc) (userVa: int64) : Result<int32, UserProcessError> =
    match validateGuestRange sb userVa 4 false with
    | Error e -> Error e
    | Ok () ->
        let b = Array.zeroCreate<byte> 4
        let mutable ok = true
        let mutable i = 0
        while i < 4 && ok do
            let curVa = userVa + int64 i
            let r = sb.Regions.[findRegionForVa sb curVa]
            let rel64 = curVa - r.UserVa
            let pg = int (rel64 / pageSize64)
            let within = int (rel64 &&& pageMask)
            if r.Kind = LazyRwNx then
#if HOST_TEST
                let hIdx = findLazyHostPage r pg
                if hIdx >= 0 then
                    let struct (_, page) = r.LazyHostPages.[hIdx]
                    b.[i] <- page.[within]
                else
                    b.[i] <- 0uy
#else
                let src = lazyLeafKva sb r pg
                if src <> kptrNull then
                    b.[i] <- byte (kRd8 src (within * 1<bytes>))
                else
                    b.[i] <- 0uy
#endif
            else
#if HOST_TEST
                b.[i] <- r.HostPages.[pg].[within]
#else
                b.[i] <- byte (kRd8 r.Frames.[pg] (within * 1<bytes>))
#endif
            i <- i + 1
        Ok (int32 ((int b.[0] &&& 0xFF) ||| ((int b.[1] &&& 0xFF) <<< 8) ||| ((int b.[2] &&& 0xFF) <<< 16) ||| ((int b.[3] &&& 0xFF) <<< 24)))

/// Atomic space-locked + bucket-locked futex wait with bitset and overflow-safe
/// monotonic-clock timeout (`timeoutNs`: `0L` = infinite, `> 0L` = relative ns).
/// Acquires `spaceLock -> futexBucketLock` so reading `*wordVa` never races decommit/free.
let futexWaitEx (sb: UserProc) (th: UserThread) (wordVa: int64) (expected: int32) (timeoutNs: int64) (bitset: uint32) : Result<bool, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif not (sameProcess th.UserProc sb) || th.Generation <> sb.Generation then Error Denied
    elif (wordVa &&& 3L) <> 0L || timeoutNs < 0L || bitset = 0u then Error InvalidAddress
    else
        match th.State with
        | ThreadState.Exited _ | ThreadState.Killed -> Error Revoked
        | ThreadState.BlockedOnFutex _ -> Error Denied
        | ThreadState.Ready ->
            let space = sb.Space
            let b = futexBucketIndex space.Id wordVa
            spaceLock space
            futexLockBucket space b
            let res =
                if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
                else
                    match readGuestInt32Le sb wordVa with
                    | Error e -> Error e
                    | Ok actual ->
                        if actual <> expected then
                            Ok false
                        else
                            let deadlineUs =
                                if timeoutNs = 0L then 0L
                                else
                                    // Overflow-safe ceil(timeoutNs / 1000) + saturating deadline add.
                                    let delayUs =
                                        if timeoutNs > System.Int64.MaxValue - 999L then System.Int64.MaxValue / 1000L
                                        else max 1L ((timeoutNs + 999L) / 1000L)
                                    let now = monotonicNowUs ()
                                    if delayUs > System.Int64.MaxValue - now then System.Int64.MaxValue
                                    else now + delayUs
                            let waiter : FutexWaiter = {
                                SpaceId = space.Id
                                UserVa = wordVa
                                Thread = th
                                Bitset = bitset
                                DeadlineUs = deadlineUs
                                Woken = false
                                TimedOut = false
                                Cancelled = false
                            }
                            space.FutexBuckets.[b].Add waiter
                            th.FutexWaiter <- Some waiter
                            th.FutexTimedOut <- false
                            th.State <- ThreadState.BlockedOnFutex wordVa
                            Ok true
            futexUnlockBucket space b
            spaceUnlock space
            res

/// Wake up to `maxWake` threads in `sb` blocked on `(sb.Space.Id, wordVa)` whose wait bitset
/// intersects `bitset` (FIFO order under bucket spinlock). Returns count woken.
let futexWakeEx (sb: UserProc) (wordVa: int64) (maxWake: int) (bitset: uint32) : Result<int, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif (wordVa &&& 3L) <> 0L || bitset = 0u || maxWake < 0 then Error InvalidAddress
    elif maxWake = 0 then Ok 0
    else
        let space = sb.Space
        let b = futexBucketIndex space.Id wordVa
        futexLockBucket space b
        let q = space.FutexBuckets.[b]
        let mutable woken = 0
        let mutable i = 0
        while i < q.Count && woken < maxWake do
            let w = q.[i]
            if not w.Cancelled && w.SpaceId = space.Id && w.UserVa = wordVa && (w.Bitset &&& bitset) <> 0u then
                q.RemoveAt i
                w.Woken <- true
                w.Thread.FutexWaiter <- None
                match w.Thread.State with
                | ThreadState.BlockedOnFutex _ -> w.Thread.State <- ThreadState.Ready
                | _ -> ()
                woken <- woken + 1
            else
                i <- i + 1
        futexUnlockBucket space b
        Ok woken

/// Wake up to `wakeCount` waiters on `uaddr` and atomically requeue up to `requeueCount`
/// remaining waiters from `uaddr` onto `uaddr2` under `spaceLock -> ascending bucket locks`.
/// Skips cancelled/non-blocked waiters so exited threads can never be resurrected.
let futexRequeueEx (sb: UserProc) (uaddr: int64) (wakeCount: int) (requeueCount: int) (uaddr2: int64) : Result<int, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif (uaddr &&& 3L) <> 0L || (uaddr2 &&& 3L) <> 0L || wakeCount < 0 || requeueCount < 0 then Error InvalidAddress
    else
        let space = sb.Space
        spaceLock space
        let validRes =
            match validateGuestRange sb uaddr 4 false, validateGuestRange sb uaddr2 4 false with
            | Error e, _ -> Error e
            | _, Error e -> Error e
            | Ok (), Ok () -> Ok ()
        match validRes with
        | Error e ->
            spaceUnlock space
            Error e
        | Ok () ->
            let b1 = futexBucketIndex space.Id uaddr
            let b2 = futexBucketIndex space.Id uaddr2
            // Acquire in strict ascending bucket order to prevent ABBA deadlocks.
            if b1 = b2 then
                futexLockBucket space b1
            elif b1 < b2 then
                futexLockBucket space b1
                futexLockBucket space b2
            else
                futexLockBucket space b2
                futexLockBucket space b1
            let q1 = space.FutexBuckets.[b1]
            let q2 = space.FutexBuckets.[b2]
            let mutable woken = 0
            let mutable requeued = 0
            let mutable i = 0
            while i < q1.Count && (woken < wakeCount || (uaddr <> uaddr2 && requeued < requeueCount)) do
                let w = q1.[i]
                let isLiveBlocked =
                    not w.Cancelled && not w.Woken && not w.TimedOut
                    && (match w.Thread.State with ThreadState.BlockedOnFutex va when va = uaddr -> true | _ -> false)
                if not isLiveBlocked then
                    if w.Cancelled then q1.RemoveAt i else i <- i + 1
                elif w.SpaceId = space.Id && w.UserVa = uaddr then
                    if woken < wakeCount then
                        q1.RemoveAt i
                        w.Woken <- true
                        w.Thread.FutexWaiter <- None
                        w.Thread.State <- ThreadState.Ready
                        woken <- woken + 1
                    elif uaddr <> uaddr2 && requeued < requeueCount then
                        w.UserVa <- uaddr2
                        w.Thread.State <- ThreadState.BlockedOnFutex uaddr2
                        if b1 <> b2 then
                            q1.RemoveAt i
                            q2.Add w
                        else
                            i <- i + 1
                        requeued <- requeued + 1
                    else
                        i <- i + 1
                else
                    i <- i + 1
            if b1 = b2 then
                futexUnlockBucket space b1
            elif b1 < b2 then
                futexUnlockBucket space b2
                futexUnlockBucket space b1
            else
                futexUnlockBucket space b1
                futexUnlockBucket space b2
            spaceUnlock space
            Ok (woken + requeued)

/// Poll all futex buckets in `space` against monotonic timestamp `nowMicros` and wake
/// any waiter whose finite deadline has expired (`TimedOut <- true`, `th.FutexTimedOut <- true`).
/// NEVER writes directly to `w.Thread.HwState` (eliminates Ring-0 HwState UAF); `runThread`
/// delivers `-ETIMEDOUT` into `HwState[0]` safely while owning `RunningCpu`.
let futexPollTimeouts (space: AddressSpace) (nowMicros: int64) : int =
    let mutable expired = 0
    for b = 0 to futexBucketCount - 1 do
        futexLockBucket space b
        let q = space.FutexBuckets.[b]
        let mutable i = q.Count - 1
        while i >= 0 do
            let w = q.[i]
            if w.Cancelled then
                q.RemoveAt i
            elif w.DeadlineUs > 0L && nowMicros >= w.DeadlineUs then
                q.RemoveAt i
                w.TimedOut <- true
                w.Thread.FutexWaiter <- None
                match w.Thread.State with
                | ThreadState.BlockedOnFutex _ ->
                    w.Thread.FutexTimedOut <- true
                    w.Thread.State <- ThreadState.Ready
                | _ -> ()
                expired <- expired + 1
            i <- i - 1
        futexUnlockBucket space b
    expired

/// Park `th` on `wordVa` if the 32-bit little-endian value at `wordVa` equals `expected`.
/// Backwards-compatible wrapper over bucket-locked `futexWaitEx` (infinite timeout, full bitset).
let futexWait (sb: UserProc) (th: UserThread) (wordVa: int64) (expected: int32) : Result<bool, UserProcessError> =
    futexWaitEx sb th wordVa expected 0L 0xFFFFFFFFu

/// Wake up to `maxWake` threads in `sb` blocked on `wordVa`, returning the count woken.
/// Backwards-compatible wrapper over bucket-locked `futexWakeEx` (full bitset).
let futexWake (sb: UserProc) (wordVa: int64) (maxWake: int) : Result<int, UserProcessError> =
    if maxWake <= 0 then
        if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
        elif (wordVa &&& 3L) <> 0L then Error InvalidAddress
        else Ok 0
    else
        futexWakeEx sb wordVa maxWake 0xFFFFFFFFu

/// Notify a process's per-process RO status page that a Win32/Prism surface event arrived.
let notifyWin32Msg (sb: UserProc) : unit =
    if sb.Alive then
#if HOST_TEST
        let next = hostRd32 sb.HostStatusPage 16 + 1
        hostWr32 sb.HostStatusPage 20 1
        hostWr32 sb.HostStatusPage 16 next
#else
        ClockPage.notifyWin32Msg sb.StatusPage
#endif

/// Clear the pending flag on a process's per-process RO status page after confirming empty queue.
let clearWin32Pending (sb: UserProc) : unit =
    if sb.Alive then
#if HOST_TEST
        hostWr32 sb.HostStatusPage 20 0
#else
        ClockPage.clearWin32Pending sb.StatusPage
#endif

/// Inspect the actual leaf PTE flags of the mapped RO clock page (`0x803FFFE000L`).
let clockPageLeafPte (sb: UserProc) : int64 =
    if not sb.Alive then 0L
    else
#if HOST_TEST
        clockPagePteFlags
#else
        if sb.Root = kptrNull then 0L
        else
            let slot = umLeafSlot sb.Root (clockPageVa * 1L<userva>)
            if slot = kptrNull then 0L else kRd64 slot 0<bytes>
#endif

/// Inspect the actual leaf PTE flags of the mapped RO per-process status page (`0x803FFFF000L`).
let procStatusLeafPte (sb: UserProc) : int64 =
    if not sb.Alive then 0L
    else
#if HOST_TEST
        clockPagePteFlags
#else
        if sb.Root = kptrNull then 0L
        else
            let slot = umLeafSlot sb.Root (procStatusPageVa * 1L<userva>)
            if slot = kptrNull then 0L else kRd64 slot 0<bytes>
#endif

/// Read guest memory from a stopped user process with full bounds and mapping validation.
let readGuest (sb: UserProc) (userVa: int64) (dst: byte[]) (dstOff: int) (len: int) : Result<unit, UserProcessError> =
    if not sb.Alive then Error Revoked
    elif sb.Running && not sb.InSyscall then Error Denied
    elif len < 0 || dstOff < 0 || dstOff > dst.Length - len then Error InvalidAddress
    elif len > 0 && userVa >= clockPageVa && userVa <= clockPageVa + pageSize64 - int64 len then
        let off = int (userVa - clockPageVa)
#if HOST_TEST
        Array.blit hostClockPage off dst dstOff len
        Ok ()
#else
        if ClockPage.copyClockBytes off dst dstOff len then Ok () else Error InvalidAddress
#endif
    elif len > 0 && userVa >= procStatusPageVa && userVa <= procStatusPageVa + pageSize64 - int64 len then
        let off = int (userVa - procStatusPageVa)
#if HOST_TEST
        Array.blit sb.HostStatusPage off dst dstOff len
        Ok ()
#else
        if ClockPage.copyStatusBytes sb.StatusPage off dst dstOff len then Ok () else Error InvalidAddress
#endif
    else
        match validateGuestRange sb userVa len false with
        | Error e -> Error e
        | Ok () ->
            let mutable copied = 0
            while copied < len do
                let curVa = userVa + int64 copied
                let r = sb.Regions.[findRegionForVa sb curVa]
                let rel64 = curVa - r.UserVa
                let pg = int (rel64 / pageSize64)
                let within = int (rel64 &&& pageMask)
                let chunk = min (len - copied) (pageSize - within)
                if r.Kind = LazyRwNx then
#if HOST_TEST
                    let hIdx = findLazyHostPage r pg
                    if hIdx >= 0 then
                        let struct (_, page) = r.LazyHostPages.[hIdx]
                        Array.blit page within dst (dstOff + copied) chunk
                    else
                        System.Array.Clear (dst, dstOff + copied, chunk)
#else
                    let src = lazyLeafKva sb r pg
                    if src <> kptrNull then
                        for k = 0 to chunk - 1 do
                            dst.[dstOff + copied + k] <- byte (kRd8 src ((within + k) * 1<bytes>))
                    else
                        for k = 0 to chunk - 1 do
                            dst.[dstOff + copied + k] <- 0uy
#endif
                else
#if HOST_TEST
                    Array.blit r.HostPages.[pg] within dst (dstOff + copied) chunk
#else
                    let src = r.Frames.[pg]
                    for k = 0 to chunk - 1 do
                        dst.[dstOff + copied + k] <- byte (kRd8 src ((within + k) * 1<bytes>))
#endif
                copied <- copied + chunk
            Ok ()

/// Write guest memory into a stopped user process's `PrivateRwNx` or `LazyRwNx` regions only.
/// Rejects writes to `CodeRx`, `DualCodeWx`, and the canonical RO clock/status pages.
/// Lazily commits zero-filled pages on write into `LazyRwNx`.
let writeGuest (sb: UserProc) (userVa: int64) (src: byte[]) (srcOff: int) (len: int) : Result<unit, UserProcessError> =
    if not sb.Alive then Error Revoked
    elif sb.Running && not sb.InSyscall then Error Denied
    elif len < 0 || srcOff < 0 || srcOff > src.Length - len then Error InvalidAddress
    elif len > 0 && ((userVa >= clockPageVa && userVa < clockPageVa + pageSize64) ||
                     (userVa >= procStatusPageVa && userVa < procStatusPageVa + pageSize64)) then
        // Strictly RO mapped kernel clock/status pages: ring-3 writes fault (#PF).
        Error Denied
    else
        match validateGuestRange sb userVa len true with
        | Error e -> Error e
        | Ok () ->
            let mutable copied = 0
            let mutable writeErr : UserProcessError option = None
            while copied < len && writeErr = None do
                let curVa = userVa + int64 copied
                let r = sb.Regions.[findRegionForVa sb curVa]
                let rel64 = curVa - r.UserVa
                let pg = int (rel64 / pageSize64)
                let within = int (rel64 &&& pageMask)
                let chunk = min (len - copied) (pageSize - within)
                if r.Kind = LazyRwNx then
                    match commitLazyPage sb r pg with
                    | Error e -> writeErr <- Some e
                    | Ok () ->
#if HOST_TEST
                        let hIdx = findLazyHostPage r pg
                        let struct (_, page) = r.LazyHostPages.[hIdx]
                        Array.blit src (srcOff + copied) page within chunk
#else
                        let dst = lazyLeafKva sb r pg
                        for k = 0 to chunk - 1 do
                            kWr8 dst ((within + k) * 1<bytes>) (int src.[srcOff + copied + k])
#endif
                else
#if HOST_TEST
                    Array.blit src (srcOff + copied) r.HostPages.[pg] within chunk
#else
                    let dst = r.Frames.[pg]
                    for k = 0 to chunk - 1 do
                        kWr8 dst ((within + k) * 1<bytes>) (int src.[srcOff + copied + k])
#endif
                copied <- copied + chunk
            match writeErr with
            | Some e -> Error e
            | None -> Ok ()

#if HOST_TEST
/// Return direct backing byte[] pages for a validated contiguous PrivateRwNx region.
let getRegionBackingPages (sb: UserProc) (userVa: int64) (pages: int) : byte[][] option =
    if not sb.Alive || pages <= 0 || (userVa &&& pageMask) <> 0L then None
    else
        let idx = findRegionForVa sb userVa
        if idx < 0 then None
        else
            let r = sb.Regions.[idx]
            if r.Kind <> PrivateRwNx || userVa < r.UserVa then None
            else
                let startPg = int ((userVa - r.UserVa) / pageSize64)
                if startPg < 0 || startPg + pages > r.Pages then None
                else Some (Array.init pages (fun i -> r.HostPages.[startPg + i]))
#else
/// Return direct kernel page pointers for a validated contiguous PrivateRwNx region.
let getRegionBackingPages (sb: UserProc) (userVa: int64) (pages: int) : KPtr[] option =
    if not sb.Alive || pages <= 0 || (userVa &&& pageMask) <> 0L then None
    else
        let idx = findRegionForVa sb userVa
        if idx < 0 then None
        else
            let r = sb.Regions.[idx]
            if r.Kind <> PrivateRwNx || userVa < r.UserVa then None
            else
                let startPg = int ((userVa - r.UserVa) / pageSize64)
                if startPg < 0 || startPg + pages > r.Pages then None
                else Some (Array.init pages (fun i -> r.Frames.[startPg + i]))
#endif

// ---- Full x86-64 ucontext_t signal upcalls, sigreturn & pthread_kill --------

let private putSigU32LE (buf: byte[]) (off: int) (v: int64) : unit =
    buf.[off]     <- byte (v &&& 0xFFL)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFL)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFL)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFL)

let private putSigI32LE (buf: byte[]) (off: int) (v: int) : unit =
    putSigU32LE buf off (int64 v)

let private putSigI64LE (buf: byte[]) (off: int) (v: int64) : unit =
    let u = uint64 v
    let mutable i = 0
    while i < 8 do
        buf.[off + i] <- byte ((u >>> (i * 8)) &&& 0xFFUL)
        i <- i + 1

let private getSigU32LE (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private getSigI32LE (buf: byte[]) (off: int) : int =
    int (getSigU32LE buf off)

let private getSigI64LE (buf: byte[]) (off: int) : int64 =
    let lo = int64 (getSigU32LE buf off)
    let hi = int64 (getSigU32LE buf (off + 4))
    lo ||| (hi <<< 32)

/// Returns true iff `signo` is one of the supported Phase-1 POSIX signal numbers.
let isSupportedSignal (signo: int) : bool =
    signo >= 1 && signo <= sigMax && (supportedSignalMask &&& (1L <<< signo)) <> 0L

/// Strictly validate that `va` lies in the lower canonical x86-64 user half
/// (`minCanonicalUserVa <= va < 0x0000800000000000L`).
let isCanonicalUserVa (va: int64) : bool =
    va >= minCanonicalUserVa && va < canonicalUserEnd

/// Strip privileged/system RFLAGS bits (IOPL, NT, VM, VIF, VIP, RF, AC, TF, ID,
/// and all upper bits) while preserving user arithmetic flags + DF and forcing IF=1.
let sanitizeRflags (raw: int64) : int64 =
    (raw &&& rflagsUserSafeMask) ||| rflagsForcedBits

/// Map an x86-64 hardware exception vector to its Phase-1 signal number (0 if unmapped).
let vectorToSignal (vec: int) : int =
    match vec with
    | 0 | 4 | 7 | 16 | 19 -> sigFpe
    | 1 | 3 -> sigTrap
    | 6 -> sigIll
    | 13 | 14 -> sigSegv
    | 17 -> sigBus
    | _ -> 0

/// Encode `UContext` into its exact 208-byte little-endian ABI representation.
let encodeUContext (uc: UContext) : byte[] =
    let buf = Array.zeroCreate<byte> ucontextSize
    putSigI64LE buf 0 uc.Magic
    putSigI32LE buf 8 uc.Version
    putSigI32LE buf 12 uc.Signo
    putSigI64LE buf 16 uc.Rax
    putSigI64LE buf 24 uc.Rbx
    putSigI64LE buf 32 uc.Rcx
    putSigI64LE buf 40 uc.Rdx
    putSigI64LE buf 48 uc.Rsi
    putSigI64LE buf 56 uc.Rdi
    putSigI64LE buf 64 uc.Rbp
    putSigI64LE buf 72 uc.Rsp
    putSigI64LE buf 80 uc.R8
    putSigI64LE buf 88 uc.R9
    putSigI64LE buf 96 uc.R10
    putSigI64LE buf 104 uc.R11
    putSigI64LE buf 112 uc.R12
    putSigI64LE buf 120 uc.R13
    putSigI64LE buf 128 uc.R14
    putSigI64LE buf 136 uc.R15
    putSigI64LE buf 144 uc.Rip
    putSigI64LE buf 152 uc.Rflags
    putSigI64LE buf 160 uc.Cs
    putSigI64LE buf 168 uc.Ss
    putSigI64LE buf 176 uc.FaultAddr
    putSigI64LE buf 184 uc.ErrCode
    putSigI64LE buf 192 uc.SigMask
    putSigI64LE buf 200 uc.Reserved
    buf

/// Decode a 208-byte little-endian `rbt_ucontext_t` from `buf.[off..]`.
let decodeUContext (buf: byte[]) (off: int) : Result<UContext, UserProcessError> =
    if off < 0 || off > buf.Length - ucontextSize then
        Error InvalidAddress
    else
        Ok {
            Magic = getSigI64LE buf (off + 0)
            Version = getSigI32LE buf (off + 8)
            Signo = getSigI32LE buf (off + 12)
            Rax = getSigI64LE buf (off + 16)
            Rbx = getSigI64LE buf (off + 24)
            Rcx = getSigI64LE buf (off + 32)
            Rdx = getSigI64LE buf (off + 40)
            Rsi = getSigI64LE buf (off + 48)
            Rdi = getSigI64LE buf (off + 56)
            Rbp = getSigI64LE buf (off + 64)
            Rsp = getSigI64LE buf (off + 72)
            R8 = getSigI64LE buf (off + 80)
            R9 = getSigI64LE buf (off + 88)
            R10 = getSigI64LE buf (off + 96)
            R11 = getSigI64LE buf (off + 104)
            R12 = getSigI64LE buf (off + 112)
            R13 = getSigI64LE buf (off + 120)
            R14 = getSigI64LE buf (off + 128)
            R15 = getSigI64LE buf (off + 136)
            Rip = getSigI64LE buf (off + 144)
            Rflags = getSigI64LE buf (off + 152)
            Cs = getSigI64LE buf (off + 160)
            Ss = getSigI64LE buf (off + 168)
            FaultAddr = getSigI64LE buf (off + 176)
            ErrCode = getSigI64LE buf (off + 184)
            SigMask = getSigI64LE buf (off + 192)
            Reserved = getSigI64LE buf (off + 200)
        }

/// Encode `SigInfo` into its exact 48-byte little-endian ABI representation.
let encodeSigInfo (si: SigInfo) : byte[] =
    let buf = Array.zeroCreate<byte> siginfoSize
    putSigI32LE buf 0 si.SiSigno
    putSigI32LE buf 4 si.SiErrno
    putSigI32LE buf 8 si.SiCode
    putSigI32LE buf 12 si.SiTid
    putSigI64LE buf 16 si.SiAddr
    putSigI64LE buf 24 si.SiErrCode
    putSigI64LE buf 32 si.SiValue
    putSigI64LE buf 40 si.Reserved
    buf

/// Register or clear (`handlerVa = 0L`) a full `ucontext_t` signal handler in `sb`.
let registerSigHandler (sb: UserProc) (signo: int) (handlerVa: int64) (flags: int64) (mask: int64) (restorerVa: int64) : Result<unit, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif not (isSupportedSignal signo) then Error InvalidAddress
    elif (flags &&& ~~~saSiginfo) <> 0L then Error InvalidAddress
    elif handlerVa = 0L then
        sb.SigHandlers.[signo] <- emptySigAction
        Ok ()
    elif not (isCanonicalUserVa handlerVa) || not (isExecutableVa sb handlerVa) then Error InvalidAddress
    elif restorerVa <> 0L && (not (isCanonicalUserVa restorerVa) || not (isExecutableVa sb restorerVa)) then Error InvalidAddress
    else
        sb.SigHandlers.[signo] <- {
            HandlerVa = handlerVa
            RestorerVa = restorerVa
            Flags = flags
            Mask = mask &&& supportedSignalMask
        }
        Ok ()

/// True iff `sb` has a registered `ucontext_t` handler for `signo`.
let hasSigHandler (sb: UserProc) (signo: int) : bool =
    sb.Alive && isSupportedSignal signo && sb.SigHandlers.[signo].HandlerVa <> 0L

/// Latch a pending signal bit on a sibling thread within the same user process/CR3.
/// Cross-user process targets are strictly rejected with `Error Denied` (mapped to `-RBT_EPERM`).
let threadSignal (caller: UserThread) (target: UserThread) (signo: int) : Result<unit, UserProcessError> =
    let callerSb = caller.UserProc
    let targetSb = target.UserProc
    if not callerSb.Alive || not (domainChainActive callerSb.Owner) || caller.Generation <> callerSb.Generation then
        Error Revoked
    elif not (sameProcess callerSb targetSb) then
        Error Denied
    elif not targetSb.Alive || target.Generation <> targetSb.Generation then
        Error Revoked
    else
        match target.State with
        | ThreadState.Exited _ | ThreadState.Killed -> Error NotFound
        | ThreadState.Ready ->
            if signo = 0 then Ok ()
            elif not (isSupportedSignal signo) then Error InvalidAddress
            else
                target.PendingSignals <- target.PendingSignals ||| (1L <<< signo)
                Ok ()
        | ThreadState.BlockedOnFutex _ ->
            if signo = 0 then Ok ()
            elif not (isSupportedSignal signo) then Error InvalidAddress
            else
                target.PendingSignals <- target.PendingSignals ||| (1L <<< signo)
                if hasSigHandler targetSb signo && (target.SignalMask &&& (1L <<< signo)) = 0L then
                    futexCancelThread target
                    target.State <- ThreadState.Ready
#if !HOST_TEST
                    if target.HwState <> kptrNull then
                        kWr64 target.HwState 0<bytes> -4L
#endif
                Ok ()

/// Compute overflow-free, red-zone-safe, SysV-aligned signal frame layout on user stack.
/// `UContextVa` and `SigInfoVa` are 16-byte aligned; `RetSlotVa % 16 = 8` on handler entry.
let computeSignalFrameLayout (origRsp: int64) : Result<SignalFrameLayout, UserProcessError> =
    let minFrameBytes = int64 (ucontextSize + siginfoSize + 8)
    let minSafeOrigRsp = minCanonicalUserVa + sigRedZoneBytes + minFrameBytes
    if not (isCanonicalUserVa origRsp) || origRsp < minSafeOrigRsp then
        Error InvalidAddress
    else
        let safeTop = origRsp - sigRedZoneBytes
        let frameHi = safeTop &&& ~~~15L
        let sigInfoVa = frameHi - int64 siginfoSize
        let uctxVa = sigInfoVa - int64 ucontextSize
        let retSlotVa = uctxVa - 8L
        if retSlotVa < minCanonicalUserVa || frameHi > canonicalUserEnd || retSlotVa >= frameHi then
            Error InvalidAddress
        else
            Ok {
                RetSlotVa = retSlotVa
                UContextVa = uctxVa
                SigInfoVa = sigInfoVa
                FrameHiVa = frameHi
            }

/// Push a `rbt_siginfo_t`, `rbt_ucontext_t`, and restorer return address onto the
/// guest's writable user stack and return the handler-entry `UContext` + layout.
/// Fails closed if the stack cannot hold the frame or the handler is invalid/unmapped.
let pushSignalFrame (sb: UserProc) (th: UserThread) (signo: int) (faultAddr: int64) (errCode: int64) (ctx: UContext) : Result<UContext * SignalFrameLayout, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) || th.Generation <> sb.Generation then
        Error Revoked
    elif not (sameProcess sb th.UserProc) then
        Error Denied
    elif th.InSignalFrame || not (isSupportedSignal signo) then
        Error Denied
    else
        let action = sb.SigHandlers.[signo]
        if action.HandlerVa = 0L || not (isCanonicalUserVa action.HandlerVa) || not (isExecutableVa sb action.HandlerVa) then
            Error NotFound
        elif action.RestorerVa <> 0L && (not (isCanonicalUserVa action.RestorerVa) || not (isExecutableVa sb action.RestorerVa)) then
            Error InvalidAddress
        else
            match computeSignalFrameLayout ctx.Rsp with
            | Error e -> Error e
            | Ok layout ->
                let totalBytes = ucontextSize + siginfoSize + 8
                let savedCtx = {
                    ctx with
                        Magic = ucontextMagic
                        Version = ucontextVersion
                        Signo = signo
                        Rflags = sanitizeRflags ctx.Rflags
                        Cs = userCs
                        Ss = userSs
                        FaultAddr = faultAddr
                        ErrCode = errCode
                        SigMask = th.SignalMask
                        Reserved = 0L
                }
                let info = {
                    SiSigno = signo
                    SiErrno = 0
                    SiCode = 0
                    SiTid = th.Id
                    SiAddr = faultAddr
                    SiErrCode = errCode
                    SiValue = 0L
                    Reserved = 0L
                }
                let frame = Array.zeroCreate<byte> totalBytes
                putSigI64LE frame 0 action.RestorerVa
                let uctxBytes = encodeUContext savedCtx
                let infoBytes = encodeSigInfo info
                Array.blit uctxBytes 0 frame 8 ucontextSize
                Array.blit infoBytes 0 frame (8 + ucontextSize) siginfoSize
                let wasInSyscall = sb.InSyscall
                sb.InSyscall <- true
                let writeRes = writeGuest sb layout.RetSlotVa frame 0 totalBytes
                sb.InSyscall <- wasInSyscall
                match writeRes with
                | Error e -> Error e
                | Ok () ->
                    th.InSignalFrame <- true
                    th.SignalMask <- (th.SignalMask ||| action.Mask ||| (1L <<< signo)) &&& supportedSignalMask
                    let entryCtx = {
                        ctx with
                            Magic = ucontextMagic
                            Version = ucontextVersion
                            Signo = signo
                            Rdi = int64 signo
                            Rsi = layout.SigInfoVa
                            Rdx = layout.UContextVa
                            Rsp = layout.RetSlotVa
                            Rip = action.HandlerVa
                            Rflags = rflagsForcedBits
                            Cs = userCs
                            Ss = userSs
                    }
                    Ok (entryCtx, layout)

/// Strictly validate a candidate `UContext` before restoring into ring-3 hardware state.
/// Preserves valid `CS = 0x23` (WoW64 32-bit compat) vs `CS = 0x33` (64-bit) and enforces
/// `< 4 GiB` canonical RIP/RSP whenever `CS = 0x23`.
let validateUContextForRestore (sb: UserProc) (uc: UContext) : Result<UContext, UserProcessError> =
    if not sb.Alive then Error Revoked
    elif uc.Magic <> ucontextMagic || uc.Version <> ucontextVersion then Error InvalidAddress
    elif not (isValidUserCs uc.Cs) || not (isValidUserSs uc.Ss) then Error InvalidAddress
    elif uc.Cs = userCs32 && (not (isCompat32UserVa uc.Rip) || not (isCompat32UserVa uc.Rsp)) then Error InvalidAddress
    elif not (isCanonicalUserVa uc.Rip) || not (isExecutableVa sb uc.Rip) then Error InvalidAddress
    elif not (isCanonicalUserVa uc.Rsp) || not (isWritableVa sb uc.Rsp) then Error InvalidAddress
    else
        Ok {
            uc with
                Rflags = sanitizeRflags uc.Rflags
                Cs = uc.Cs
                Ss = userSs
                SigMask = uc.SigMask &&& supportedSignalMask
                Reserved = 0L
        }

/// Read, validate, sanitize, and pop a user-stack `rbt_ucontext_t` frame.
/// On error, leaves `th.SignalMask` and `th.InSignalFrame` untouched.
let sigreturnWithContext (sb: UserProc) (th: UserThread) (uctxVa: int64) : Result<UContext, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) || th.Generation <> sb.Generation then
        Error Revoked
    elif not (sameProcess sb th.UserProc) then
        Error Denied
    elif not (isCanonicalUserVa uctxVa) || (uctxVa &&& 7L) <> 0L then
        Error InvalidAddress
    else
        let buf = Array.zeroCreate<byte> ucontextSize
        match readGuest sb uctxVa buf 0 ucontextSize with
        | Error e -> Error e
        | Ok () ->
            match decodeUContext buf 0 with
            | Error e -> Error e
            | Ok rawUc ->
                match validateUContextForRestore sb rawUc with
                | Error e -> Error e
                | Ok safeUc ->
                    th.SignalMask <- safeUc.SigMask
                    th.InSignalFrame <- false
                    Ok safeUc

/// Attempt to deliver the lowest-numbered unmasked pending signal with a registered
/// handler on `th`. Clears the delivered pending bit once pushed (delivers once).
let tryDeliverPendingSignal (sb: UserProc) (th: UserThread) (ctx: UContext) : Result<UContext option, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) || th.Generation <> sb.Generation then
        Error Revoked
    elif th.InSignalFrame then
        Ok None
    else
        let deliverable = th.PendingSignals &&& ~~~th.SignalMask &&& supportedSignalMask
        if deliverable = 0L then
            Ok None
        else
            let mutable picked = 0
            let mutable s = 1
            while s <= sigMax && picked = 0 do
                if (deliverable &&& (1L <<< s)) <> 0L && hasSigHandler sb s then
                    picked <- s
                s <- s + 1
            if picked = 0 then
                Ok None
            else
                match pushSignalFrame sb th picked 0L 0L ctx with
                | Error e -> Error e
                | Ok (entryCtx, _) ->
                    th.PendingSignals <- th.PendingSignals &&& ~~~(1L <<< picked)
                    Ok (Some entryCtx)

// ---- User-Mode Exception Trampoline (PAGE_GUARD / SEH / Signals, 0x66) -----

/// True iff hardware exception vector `vec` is eligible for ring-3 exception trampoline delivery.
let isTrampolineVector (vec: int) : bool =
    match vec with
    | 0 | 1 | 3 | 6 | 12 | 13 | 14 | 16 | 17 | 19 -> true
    | _ -> false

/// Map hardware exception vector + guard-page flag to NT-compatible exception status code.
let vectorToExceptionCode (vec: int) (wasGuardPage: bool) : int64 =
    match vec with
    | 14 when wasGuardPage -> statusGuardPageViolation
    | 14 | 13 -> statusAccessViolation
    | 12 -> statusStackOverflow
    | 6 -> statusIllegalInstruction
    | 0 -> statusIntegerDivideByZero
    | 3 -> statusBreakpoint
    | 1 -> statusSingleStep
    | 16 | 19 -> statusFloatInvalidOperation
    | 17 -> statusDatatypeMisalignment
    | _ -> statusAccessViolation

/// Encode `RbtUserExceptionFrame` into its exact 224-byte little-endian binary ABI.
let encodeUserExceptionFrame (f: RbtUserExceptionFrame) : byte[] =
    let buf = Array.zeroCreate<byte> userExceptionFrameSize
    putSigI64LE buf 0 f.Magic
    putSigI32LE buf 8 f.Version
    putSigI32LE buf 12 f.Vector
    putSigI64LE buf 16 f.ExceptionCode
    putSigI64LE buf 24 f.ErrorCode
    putSigI64LE buf 32 f.Cr2
    putSigI64LE buf 40 f.Rip
    putSigI64LE buf 48 f.Rsp
    putSigI64LE buf 56 f.Rflags
    putSigI64LE buf 64 f.Rax
    putSigI64LE buf 72 f.Rbx
    putSigI64LE buf 80 f.Rcx
    putSigI64LE buf 88 f.Rdx
    putSigI64LE buf 96 f.Rsi
    putSigI64LE buf 104 f.Rdi
    putSigI64LE buf 112 f.Rbp
    putSigI64LE buf 120 f.R8
    putSigI64LE buf 128 f.R9
    putSigI64LE buf 136 f.R10
    putSigI64LE buf 144 f.R11
    putSigI64LE buf 152 f.R12
    putSigI64LE buf 160 f.R13
    putSigI64LE buf 168 f.R14
    putSigI64LE buf 176 f.R15
    putSigI64LE buf 184 f.FsBase
    putSigI64LE buf 192 f.GsBase
    putSigI64LE buf 200 f.ThreadId
    putSigI64LE buf 208 f.Flags
    putSigI64LE buf 216 f.Reserved
    buf

/// Decode a 224-byte little-endian `RbtUserExceptionFrame` from `buf.[off..]`.
let decodeUserExceptionFrame (buf: byte[]) (off: int) : Result<RbtUserExceptionFrame, UserProcessError> =
    if off < 0 || off > buf.Length - userExceptionFrameSize then
        Error InvalidAddress
    else
        Ok {
            Magic = getSigI64LE buf (off + 0)
            Version = getSigI32LE buf (off + 8)
            Vector = getSigI32LE buf (off + 12)
            ExceptionCode = getSigI64LE buf (off + 16)
            ErrorCode = getSigI64LE buf (off + 24)
            Cr2 = getSigI64LE buf (off + 32)
            Rip = getSigI64LE buf (off + 40)
            Rsp = getSigI64LE buf (off + 48)
            Rflags = getSigI64LE buf (off + 56)
            Rax = getSigI64LE buf (off + 64)
            Rbx = getSigI64LE buf (off + 72)
            Rcx = getSigI64LE buf (off + 80)
            Rdx = getSigI64LE buf (off + 88)
            Rsi = getSigI64LE buf (off + 96)
            Rdi = getSigI64LE buf (off + 104)
            Rbp = getSigI64LE buf (off + 112)
            R8  = getSigI64LE buf (off + 120)
            R9  = getSigI64LE buf (off + 128)
            R10 = getSigI64LE buf (off + 136)
            R11 = getSigI64LE buf (off + 144)
            R12 = getSigI64LE buf (off + 152)
            R13 = getSigI64LE buf (off + 160)
            R14 = getSigI64LE buf (off + 168)
            R15 = getSigI64LE buf (off + 176)
            FsBase = getSigI64LE buf (off + 184)
            GsBase = getSigI64LE buf (off + 192)
            ThreadId = getSigI64LE buf (off + 200)
            Flags = getSigI64LE buf (off + 208)
            Reserved = getSigI64LE buf (off + 216)
        }

/// Register or clear (`handlerRip = 0L`) the per-AddressSpace user exception trampoline RIP.
/// Validates `handlerRip` is canonical and lies in an executable (`ExecRead`) user region.
let registerExceptionHandler (sb: UserProc) (handlerRip: int64) : Result<unit, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif handlerRip = 0L then
        spaceLock sb.Space
        sb.Space.ExceptionHandlerVa <- 0L
#if !HOST_TEST
        if sb.Space.RawMeta <> kptrNull then
            kWr64 sb.Space.RawMeta rawMetaExcHandlerOff 0L
#endif
        spaceUnlock sb.Space
        Ok ()
    elif not (isCanonicalUserVa handlerRip) || not (isExecutableVa sb handlerRip) then
        Error InvalidAddress
    else
        spaceLock sb.Space
        sb.Space.ExceptionHandlerVa <- handlerRip
#if !HOST_TEST
        if sb.Space.RawMeta <> kptrNull then
            kWr64 sb.Space.RawMeta rawMetaExcHandlerOff handlerRip
#endif
        spaceUnlock sb.Space
        Ok ()

/// Return the currently registered per-AddressSpace exception handler RIP (0L if none).
let getExceptionHandler (sb: UserProc) : int64 =
    if not sb.Alive then 0L
    else
#if !HOST_TEST
        if sb.Space.RawMeta <> kptrNull then kRd64 sb.Space.RawMeta rawMetaExcHandlerOff
        else sb.Space.ExceptionHandlerVa
#else
        sb.Space.ExceptionHandlerVa
#endif

let private validateAltStack (sb: UserProc) (altStackTop: int64) (altStackSize: int64) : Result<unit, UserProcessError> =
    if altStackTop = 0L && altStackSize = 0L then Ok ()
    elif altStackSize < pageSize64 || altStackSize > 0x4000000L then Error InvalidAddress
    elif (altStackTop &&& 15L) <> 0L then Error InvalidAddress
    elif altStackTop < minCanonicalUserVa + altStackSize || altStackTop > canonicalUserEnd then Error InvalidAddress
    else
        let stackLow = altStackTop - altStackSize
        validateGuestRange sb stackLow (int altStackSize) true

/// Configure or clear (`top = 0L, size = 0L`) a thread's exception alt-stack.
let setThreadExceptionAltStack (th: UserThread) (altStackTop: int64) (altStackSize: int64) : Result<unit, UserProcessError> =
    let sb = th.UserProc
    if not sb.Alive || not (domainChainActive sb.Owner) || th.Generation <> sb.Generation then Error Revoked
    else
        match th.State with
        | ThreadState.Exited _ | ThreadState.Killed -> Error Revoked
        | ThreadState.Ready | ThreadState.BlockedOnFutex _ ->
            match validateAltStack sb altStackTop altStackSize with
            | Error e -> Error e
            | Ok () ->
                th.ExceptionStackTop <- altStackTop
                th.ExceptionStackSize <- altStackSize
                Ok ()

/// Configure or clear (`top = 0L, size = 0L`) the main thread's exception alt-stack on `sb`.
let setProcessExceptionAltStack (sb: UserProc) (altStackTop: int64) (altStackSize: int64) : Result<unit, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    else
        match validateAltStack sb altStackTop altStackSize with
        | Error e -> Error e
        | Ok () ->
            sb.ExceptionStackTop <- altStackTop
            sb.ExceptionStackSize <- altStackSize
            Ok ()

/// Deliver a ring-3 CPU fault (`#PF` incl. `PAGE_GUARD`, `#GP`, `#UD`, `#DE`, `#XM`, `#BP`, `#SS`, etc.)
/// to the registered user exception trampoline by pushing a 224-byte `RbtUserExceptionFrame` onto
/// the thread's alt-stack (if configured) or red-zone-safe thread stack.
///
/// One-shot `PAGE_GUARD`: if `vector = 14` hit a `GuardReadOnly` or `GuardReadWrite` page, atomically
/// clears the `PAGE_GUARD` bit (restoring underlying `RO`/`RW` + TLB shootdown) and sets
/// `ExceptionCode = STATUS_GUARD_PAGE_VIOLATION (0x80000001)`.
///
/// Fail-closed: returns `Error` (leaving caller to immediately terminate the process) if:
///   - No exception handler is registered or the handler is no longer executable,
///   - The thread is already inside an exception handler (double-fault inside handler!), or
///   - Pushing the frame faults (unmapped/overflowed/read-only/guarded stack).
let deliverUserException
    (sb: UserProc)
    (thOpt: UserThread option)
    (vector: int)
    (errorCode: int64)
    (cr2: int64)
    (ctx: UContext)
    : Result<UContext * int64, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif not (isTrampolineVector vector) then Error Denied
    else
        let wasGuard = (vector = 14) && tryClearGuardPage sb cr2
        let excCode = vectorToExceptionCode vector wasGuard
        let alreadyInHandler, altTop, altSize, tid, fsBase, gsBase, thRipOverride =
            match thOpt with
            | Some th ->
                (th.InExceptionHandler, th.ExceptionStackTop, th.ExceptionStackSize,
                 int64 th.Id, th.FsBase, th.GsBase, th.ExceptionRip)
            | None ->
                (sb.InExceptionHandler, sb.ExceptionStackTop, sb.ExceptionStackSize,
                 0L, sb.FsBase, sb.GsBase, 0L)
        let handlerVa =
            if thRipOverride <> 0L then thRipOverride else getExceptionHandler sb
        if alreadyInHandler then
            // Double-fault inside exception handler -> fail closed!
            Error Denied
        elif handlerVa = 0L || not (isCanonicalUserVa handlerVa) || not (isExecutableVa sb handlerVa) then
            Error NotFound
        else
            let useAlt = altTop <> 0L && altSize >= pageSize64
            let minStackLow = if useAlt then altTop - altSize else minCanonicalUserVa
            let baseSp = if useAlt then altTop else ctx.Rsp - sigRedZoneBytes
            let minNeed = int64 userExceptionFrameSize + 8L
            if not (isCanonicalUserVa baseSp) && baseSp <> canonicalUserEnd then
                Error InvalidAddress
            elif baseSp < minStackLow + minNeed then
                Error InvalidAddress
            else
                let frameVa = (baseSp - int64 userExceptionFrameSize) &&& ~~~15L
                let retSlotVa = frameVa - 8L
                if retSlotVa < minStackLow || frameVa + int64 userExceptionFrameSize > canonicalUserEnd then
                    Error InvalidAddress
                else
                    let flags =
                        (if useAlt then userExceptionFlagAltStack else 0L)
                        ||| (if wasGuard then userExceptionFlagGuardCleared else 0L)
                    let frame : RbtUserExceptionFrame = {
                        Magic = userExceptionFrameMagic
                        Version = userExceptionFrameVersion
                        Vector = vector
                        ExceptionCode = excCode
                        ErrorCode = errorCode
                        Cr2 = if vector = 14 then cr2 else 0L
                        Rip = ctx.Rip
                        Rsp = ctx.Rsp
                        Rflags = sanitizeRflags ctx.Rflags
                        Rax = ctx.Rax
                        Rbx = ctx.Rbx
                        Rcx = ctx.Rcx
                        Rdx = ctx.Rdx
                        Rsi = ctx.Rsi
                        Rdi = ctx.Rdi
                        Rbp = ctx.Rbp
                        R8  = ctx.R8
                        R9  = ctx.R9
                        R10 = ctx.R10
                        R11 = ctx.R11
                        R12 = ctx.R12
                        R13 = ctx.R13
                        R14 = ctx.R14
                        R15 = ctx.R15
                        FsBase = fsBase
                        GsBase = gsBase
                        ThreadId = tid
                        Flags = flags
                        Reserved = 0L
                    }
                    let totalBytes = 8 + userExceptionFrameSize
                    let wire = Array.zeroCreate<byte> totalBytes
                    putSigI64LE wire 0 0L // sentinel return slot
                    let frameBytes = encodeUserExceptionFrame frame
                    Array.blit frameBytes 0 wire 8 userExceptionFrameSize
                    let wasInSyscall = sb.InSyscall
                    sb.InSyscall <- true
                    let writeRes = writeGuest sb retSlotVa wire 0 totalBytes
                    sb.InSyscall <- wasInSyscall
                    match writeRes with
                    | Error e -> Error e
                    | Ok () ->
                        match thOpt with
                        | Some th -> th.InExceptionHandler <- true
                        | None -> sb.InExceptionHandler <- true
                        let entryCtx = {
                            ctx with
                                Magic = ucontextMagic
                                Version = ucontextVersion
                                Signo = vectorToSignal vector
                                // Pass frameVa in BOTH RDI (SysV arg1) and RCX (Win64 arg1).
                                Rdi = frameVa
                                Rcx = frameVa
                                Rsi = excCode
                                Rdx = int64 vector
                                Rsp = retSlotVa
                                Rip = handlerVa
                                Rflags = rflagsForcedBits
                                Cs = userCs
                                Ss = userSs
                                FaultAddr = if vector = 14 then cr2 else 0L
                                ErrCode = errorCode
                        }
                        Ok (entryCtx, frameVa)

/// Read, strictly validate, and restore a `RbtUserExceptionFrame` from guest memory
/// (`SYS_EXCEPTION_CTL` `EXC_OP_RETURN`). Clears `InExceptionHandler` only on success.
let returnFromUserException (sb: UserProc) (thOpt: UserThread option) (frameVa: int64) : Result<UContext, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif not (isCanonicalUserVa frameVa) || (frameVa &&& 7L) <> 0L then Error InvalidAddress
    else
        let buf = Array.zeroCreate<byte> userExceptionFrameSize
        match readGuest sb frameVa buf 0 userExceptionFrameSize with
        | Error e -> Error e
        | Ok () ->
            match decodeUserExceptionFrame buf 0 with
            | Error e -> Error e
            | Ok f ->
                let targetCs = if f.Reserved = 0L then userCs64 else f.Reserved
                if f.Magic <> userExceptionFrameMagic || f.Version <> userExceptionFrameVersion then
                    Error InvalidAddress
                elif not (isValidUserCs targetCs) then
                    Error InvalidAddress
                elif targetCs = userCs32 && (not (isCompat32UserVa f.Rip) || not (isCompat32UserVa f.Rsp)) then
                    Error InvalidAddress
                elif not (isCanonicalUserVa f.Rip) || not (isExecutableVa sb f.Rip) then
                    Error InvalidAddress
                elif not (isCanonicalUserVa f.Rsp) || not (isWritableVa sb f.Rsp) then
                    Error InvalidAddress
                else
                    match thOpt with
                    | Some th -> th.InExceptionHandler <- false
                    | None -> sb.InExceptionHandler <- false
                    let sigMask = match thOpt with Some th -> th.SignalMask | None -> 0L
                    Ok {
                        Magic = ucontextMagic
                        Version = ucontextVersion
                        Signo = 0
                        Rax = f.Rax
                        Rbx = f.Rbx
                        Rcx = f.Rcx
                        Rdx = f.Rdx
                        Rsi = f.Rsi
                        Rdi = f.Rdi
                        Rbp = f.Rbp
                        Rsp = f.Rsp
                        R8  = f.R8
                        R9  = f.R9
                        R10 = f.R10
                        R11 = f.R11
                        R12 = f.R12
                        R13 = f.R13
                        R14 = f.R14
                        R15 = f.R15
                        Rip = f.Rip
                        Rflags = sanitizeRflags f.Rflags
                        Cs = targetCs
                        Ss = userSs
                        FaultAddr = 0L
                        ErrCode = 0L
                        SigMask = sigMask
                        Reserved = 0L
                    }

let private mapErrToErrno (e: UserProcessError) : int64 =
    match e with
    | Revoked -> errnoEperm
    | Denied -> errnoEacces
    | BudgetExceeded | ProcessLimitExceeded | BackendError -> errnoEnomem
    | InvalidSegment | InvalidAddress | NotDirectChild | CycleDetected -> errnoEinval
    | NotFound -> errnoEnoent
    | AlreadyExists -> errnoEinval

/// Syscall `0x64` (`SYS_FUTEX`):
///   op=0 FUTEX_WAIT        (uaddr, expected, timeoutNs, _)
///   op=1 FUTEX_WAKE        (uaddr, maxCount, _, _)
///   op=2 FUTEX_WAIT_BITSET (uaddr, expected, timeoutNs, bitset)
///   op=3 FUTEX_WAKE_BITSET (uaddr, maxCount, bitset, _)
///   op=4 FUTEX_REQUEUE     (uaddr, wakeCount, requeueCount, uaddr2)
let sysFutex (sb: UserProc) (thOpt: UserThread option) (op: int64) (uaddr: int64) (arg2: int64) (arg3: int64) (arg4: int64) : int64 =
    if not sb.Alive || not (domainChainActive sb.Owner) then errnoEperm
    else
        match op with
        | 0L -> // FUTEX_WAIT (uaddr, expected, timeoutNs)
            match thOpt with
            | None -> errnoEinval
            | Some th ->
                match futexWaitEx sb th uaddr (int32 arg2) arg3 0xFFFFFFFFu with
                | Ok true -> 0L
                | Ok false -> errnoEagain
                | Error e -> mapErrToErrno e
        | 1L -> // FUTEX_WAKE (uaddr, maxCount)
            if arg2 < 0L || arg2 > int64 System.Int32.MaxValue then errnoEinval
            else
                match futexWakeEx sb uaddr (int arg2) 0xFFFFFFFFu with
                | Ok n -> int64 n
                | Error e -> mapErrToErrno e
        | 2L -> // FUTEX_WAIT_BITSET (uaddr, expected, timeoutNs, bitset)
            let bitset = uint32 (arg4 &&& 0xFFFFFFFFL)
            match thOpt with
            | None -> errnoEinval
            | Some th ->
                match futexWaitEx sb th uaddr (int32 arg2) arg3 bitset with
                | Ok true -> 0L
                | Ok false -> errnoEagain
                | Error e -> mapErrToErrno e
        | 3L -> // FUTEX_WAKE_BITSET (uaddr, maxCount, bitset)
            let bitset = uint32 (arg3 &&& 0xFFFFFFFFL)
            if arg2 < 0L || arg2 > int64 System.Int32.MaxValue then errnoEinval
            else
                match futexWakeEx sb uaddr (int arg2) bitset with
                | Ok n -> int64 n
                | Error e -> mapErrToErrno e
        | 4L -> // FUTEX_REQUEUE (uaddr, wakeCount, requeueCount, uaddr2)
            if arg2 < 0L || arg2 > int64 System.Int32.MaxValue ||
               arg3 < 0L || arg3 > int64 System.Int32.MaxValue then errnoEinval
            else
                match futexRequeueEx sb uaddr (int arg2) (int arg3) arg4 with
                | Ok n -> int64 n
                | Error e -> mapErrToErrno e
        | _ -> errnoEnosys

/// Syscall `0x65` (`SYS_THREAD_CTL`):
///   op=0 GET_TID       () -> tid (0 for main thread, >= 1 for UserThread)
///   op=1 SET_FS_BASE   (fsBase) -> 0 or -EINVAL
///   op=2 SET_GS_BASE   (gsBase) -> 0 or -EINVAL
///   op=3 CREATE_THREAD (entryVa, stackVa, arg0, tlsFsBase, tlsGsBase) -> new tid or negative errno
///   op=4 EXIT_THREAD   (exitCode) -> 0
///   op=5 YIELD         () -> 0
///   op=6 GET_FS_BASE   () -> fsBase
///   op=7 GET_GS_BASE   () -> gsBase
let sysThreadCtl (sb: UserProc) (thOpt: UserThread option) (op: int64) (arg1: int64) (arg2: int64) (arg3: int64) (arg4: int64) (arg5: int64) : int64 =
    if not sb.Alive || not (domainChainActive sb.Owner) then errnoEperm
    else
        match op with
        | 0L -> // GET_TID
            match thOpt with Some th -> int64 th.Id | None -> 0L
        | 1L -> // SET_FS_BASE
            let res =
                match thOpt with
                | Some th -> setThreadFsBase th arg1
                | None -> setProcessFsBase sb arg1
            match res with Ok () -> 0L | Error e -> mapErrToErrno e
        | 2L -> // SET_GS_BASE
            let res =
                match thOpt with
                | Some th -> setThreadGsBase th arg1
                | None -> setProcessGsBase sb arg1
            match res with Ok () -> 0L | Error e -> mapErrToErrno e
        | 3L -> // CREATE_THREAD (entryVa, stackVa, arg0, tlsFsBase, tlsGsBase)
            if not (isValidTlsBase arg4) || not (isValidTlsBase arg5) then errnoEinval
            else
                match spawnThread sb arg1 arg2 arg3 with
                | Error e -> mapErrToErrno e
                | Ok newTh ->
                    newTh.FsBase <- arg4
                    newTh.GsBase <- arg5
                    int64 newTh.Id
        | 4L -> // EXIT_THREAD (exitCode)
            match thOpt with
            | Some th ->
                exitThread th arg1
                0L
            | None ->
                kill sb
                0L
        | 5L -> // YIELD
#if !HOST_TEST
            yield_ ()
#endif
            0L
        | 6L -> // GET_FS_BASE
            match thOpt with Some th -> th.FsBase | None -> sb.FsBase
        | 7L -> // GET_GS_BASE
            match thOpt with Some th -> th.GsBase | None -> sb.GsBase
        | 8L -> // SET_COMPAT_CS (arg1: 0x23 for WoW64 32-bit compat, 0x33 for 64-bit)
            if not (isValidUserCs arg1) then errnoEinval
            else
#if !HOST_TEST
                let st = match thOpt with Some th -> th.HwState | None -> sb.State
                if st = kptrNull then errnoEinval
                elif arg1 = userCs32 && (not (isCompat32UserVa (kRd64 st 128<bytes>)) || not (isCompat32UserVa (kRd64 st 56<bytes>))) then
                    errnoEinval
                else
                    kWr64 st 144<bytes> arg1
                    0L
#else
                0L
#endif
        | 9L -> // GET_CS () -> active ring-3 code segment (0x23 or 0x33)
#if !HOST_TEST
            let st = match thOpt with Some th -> th.HwState | None -> sb.State
            if st = kptrNull then userCs64
            else
                let c = kRd64 st 144<bytes>
                if isValidUserCs c then c else userCs64
#else
            userCs64
#endif
        | _ -> errnoEnosys

// ---- Syscall supervision: broker mailbox -----------------------------------
//
// One page in the broker, little-endian:
//   +0    u64 magic "RBTSUPV1"
//   +8    u64 mailbox VA
//   +16   u64 request ticket (0 = idle)
//   +24   i64 subject id     (kernel-assigned, unique per endpoint)
//   +32   i64 subject process generation
//   +40   i64 thread id      (0 = the process's main register state)
//   +48   16 reserved zero bytes
//   +64   208-byte UContext after SYSCALL: every user GPR, RIP, RSP, sanitized RFLAGS.
//         Linux args are RDI RSI RDX R10 R8 R9; the Windows veneer passes R10 RDX R8 R9.
//         RCX/R11 hold the architectural SYSCALL clobbers.
//   +512  u64 reply ticket   (the broker stores this last; the kernel zeroes it)
//   +520  i64 reply RAX
//
// The page is only touched while the broker is stopped, so the kernel's writes are atomic
// to it. Only the reply ticket and RAX are read back, never an address or an identity.

[<Literal>]
let supervisorMailboxMagic = 0x5242545355505631L // "RBTSUPV1"
[<Literal>]
let supvRequestTicketOff = 16
[<Literal>]
let supvSubjectOff = 24
[<Literal>]
let supvGenerationOff = 32
[<Literal>]
let supvThreadOff = 40
[<Literal>]
let supvContextOff = 64
[<Literal>]
let supvReplyTicketOff = 512
[<Literal>]
let supvReplyValueOff = 520
[<Literal>]
let private supvFrameBytes = 528
[<Literal>]
let private supvQueueLimit = 64
[<Literal>]
let private supvEndpointLimit = 16

let private endpointUsesMailbox (ep: SupervisorEndpoint) (va: int64) : bool =
    match ep.SupvDelivery with
    | ToMailbox (_, _, mailboxVa) -> mailboxVa = va
    | ToHolder _ -> false

/// Create an endpoint delivering to the private RW page at `mailboxVa` in `broker`.
/// The broker must be stopped. The page is overwritten.
let createSupervisorEndpoint (broker: UserProc) (mailboxVa: int64) : Result<SupervisorEndpoint, UserProcessError> =
    if not broker.Alive || not (domainChainActive broker.Owner) then Error Revoked
    elif broker.Running && not broker.InSyscall then Error Denied
    elif (mailboxVa &&& pageMask) <> 0L then Error InvalidAddress
    else
        let rIdx = findRegionForVa broker mailboxVa
        if rIdx < 0 then Error InvalidAddress
        elif broker.Regions.[rIdx].Kind <> PrivateRwNx || not (isWritableVa broker mailboxVa) then Error Denied
        else
            let mutable taken = false
            let mutable i = broker.SupvEndpoints.Count - 1
            while i >= 0 do
                let other = broker.SupvEndpoints.[i]
                if not other.SupvLive then broker.SupvEndpoints.RemoveAt i
                elif endpointUsesMailbox other mailboxVa then taken <- true
                i <- i - 1
            if taken then Error AlreadyExists
            elif broker.SupvEndpoints.Count >= supvEndpointLimit then Error BudgetExceeded
            else
                let page = Array.zeroCreate<byte> pageSize
                putSigI64LE page 0 supervisorMailboxMagic
                putSigI64LE page 8 mailboxVa
                match writeGuest broker mailboxVa page 0 pageSize with
                | Error e -> Error e
                | Ok () ->
                    let ep = newEndpoint (ToMailbox (broker, broker.Generation, mailboxVa))
                    broker.SupvEndpoints.Add ep
                    Ok ep

/// Answer the call currently delivered to a mailbox, freeing it for the next one.
let private supvComplete (ep: SupervisorEndpoint) (ticket: int64) (result: int64) : bool =
    if supvConsume ep ep.SupvInFlight ticket result then
        ep.SupvInFlight <- None
        true
    else false

let private supvDrainReply (ep: SupervisorEndpoint) (broker: UserProc) (mailboxVa: int64) : unit =
    let buf = Array.zeroCreate<byte> 16
    let replyVa = mailboxVa + int64 supvReplyTicketOff
    match readGuest broker replyVa buf 0 16 with
    | Error _ -> revokeSupervisorEndpoint ep
    | Ok () ->
        let ticket = getSigI64LE buf 0
        if ticket <> 0L then
            let result = getSigI64LE buf 8
            match writeGuest broker replyVa (Array.zeroCreate<byte> 16) 0 16 with
            | Error _ -> revokeSupervisorEndpoint ep
            | Ok () -> supvComplete ep ticket result |> ignore

let private supvIsAborted (call: SupervisedCall) : bool =
    match call.SupvPhase with
    | SupervisedPhase.Aborted -> true
    | _ -> false

let private supvPublishNext (ep: SupervisorEndpoint) (broker: UserProc) (mailboxVa: int64) : unit =
    match ep.SupvInFlight with
    | Some _ -> ()
    | None ->
        while ep.SupvQueue.Count > 0 && supvIsAborted ep.SupvQueue.[0] do
            ep.SupvQueue.RemoveAt 0
        if ep.SupvQueue.Count > 0 then
            let call = ep.SupvQueue.[0]
            let frame = Array.zeroCreate<byte> supvFrameBytes
            putSigI64LE frame 0 supervisorMailboxMagic
            putSigI64LE frame 8 mailboxVa
            putSigI64LE frame supvRequestTicketOff call.SupvTicket
            putSigI64LE frame supvSubjectOff call.SupvCaller.SupvSubjectId
            putSigI64LE frame supvGenerationOff call.SupvCallerGeneration
            putSigI64LE frame supvThreadOff (int64 call.SupvThreadId)
            match call.SupvContext with
            | Some context -> Array.blit (encodeUContext context) 0 frame supvContextOff ucontextSize
            | None -> ()
            match writeGuest broker mailboxVa frame 0 supvFrameBytes with
            | Error _ -> revokeSupervisorEndpoint ep
            | Ok () ->
                ep.SupvQueue.RemoveAt 0
                call.SupvPhase <- SupervisedPhase.Delivered
                ep.SupvInFlight <- Some call
                ep.SupvPublishedTicket <- call.SupvTicket
        elif ep.SupvPublishedTicket <> 0L then
            let ticketVa = mailboxVa + int64 supvRequestTicketOff
            match writeGuest broker ticketVa (Array.zeroCreate<byte> 8) 0 8 with
            | Error _ -> revokeSupervisorEndpoint ep
            | Ok () -> ep.SupvPublishedTicket <- 0L

/// Drain the broker's reply and deliver the next queued call. A no-op while the broker is
/// mid-run in another host fiber; its own resume loop then services the mailbox. The resume
/// paths call this automatically, so hosts need it only to force progress. A lease holder
/// is called synchronously and has nothing to drain.
let serviceSupervisorEndpoint (ep: SupervisorEndpoint) : unit =
    if ep.SupvLive then
        if not (supervisorEndpointActive ep) then revokeSupervisorEndpoint ep
        else
            match ep.SupvDelivery with
            | ToMailbox (broker, _, mailboxVa) ->
                if not broker.Running || broker.InSyscall then
                    supvDrainReply ep broker mailboxVa
                    if ep.SupvLive then supvPublishNext ep broker mailboxVa
            | ToHolder _ -> ()

/// Trusted-host reply for the call in flight on `ep`. The ticket is single-use.
let replySupervisedCall (ep: SupervisorEndpoint) (ticket: int64) (result: int64) : Result<unit, UserProcessError> =
    if not (supervisorEndpointActive ep) then Error Revoked
    elif not (supvComplete ep ticket result) then Error Denied
    else
        serviceSupervisorEndpoint ep
        Ok ()

/// Ticket of the call delivered to the broker and not yet answered.
let supervisorInFlightTicket (ep: SupervisorEndpoint) : int64 option =
    match ep.SupvInFlight with
    | Some call -> Some call.SupvTicket
    | None -> None

/// Number of replies rejected as stale, duplicate, or belonging elsewhere.
let supervisorRejectedReplies (ep: SupervisorEndpoint) : int64 = ep.SupvRejected

let private supvIsPending (pending: SupervisedCall option) : bool =
    match pending with
    | Some _ -> true
    | None -> false

/// Tells a supervision stop apart from a timer `Preempted`: true from the trapped SYSCALL
/// until the resume that returns its `SyscallReturn`.
let supervisionPending (sb: UserProc) : bool = supvIsPending sb.SupvPending
let supervisionPendingThread (th: UserThread) : bool = supvIsPending th.SupvPending

let private supvEnqueue (call: SupervisedCall) : unit =
    let ep = call.SupvEndpoint
    if ep.SupvQueue.Count >= supvQueueLimit then
        let mutable i = ep.SupvQueue.Count - 1
        while i >= 0 do
            if supvIsAborted ep.SupvQueue.[i] then ep.SupvQueue.RemoveAt i
            i <- i - 1
    if ep.SupvQueue.Count < supvQueueLimit then
        call.SupvPhase <- SupervisedPhase.Queued
        ep.SupvQueue.Add call

let private supvSubmit (binding: SupervisionBinding) (sb: UserProc) (threadId: int) (ctx: UContext) : SupervisedCall =
    let ep = binding.SupvBoundTo
    let call = supvIssue ep ep.SupvNextTicket sb threadId trapSyscall (Some ctx)
    if supervisorEndpointActive ep then
        supvEnqueue call
        serviceSupervisorEndpoint ep
    call

let private supvDeadStop : UserProcessStop = Faulted (supervisionFaultVector, 0L, 0L)

let private supvStopAfterSubmit (call: SupervisedCall) : UserProcessStop =
    if supervisorEndpointActive call.SupvEndpoint then Preempted else supvDeadStop

[<RequireQualifiedAccess>]
type private SupvEntry =
    | Run
    | Blocked
    | Complete of int64
    | Dead

/// Decide whether a register state may enter ring 3. An accepted reply completes even if
/// the broker has died since; otherwise a dead endpoint stops the subject for good.
let private supvEnter (sb: UserProc) (pending: SupervisedCall option) : SupvEntry =
    match sb.Supervision with
    | None -> SupvEntry.Run
    | Some b ->
        let ep = b.SupvBoundTo
        match pending with
        | None -> if supervisorEndpointActive ep then SupvEntry.Run else SupvEntry.Dead
        | Some call ->
            match call.SupvPhase with
            | SupervisedPhase.Replied -> ()
            | SupervisedPhase.Stalled when supervisorEndpointActive ep ->
                serviceSupervisorEndpoint ep
                supvEnqueue call
                serviceSupervisorEndpoint ep
            | _ -> serviceSupervisorEndpoint ep
            match call.SupvPhase with
            | SupervisedPhase.Replied -> SupvEntry.Complete call.SupvResult
            | _ -> if supervisorEndpointActive ep then SupvEntry.Blocked else SupvEntry.Dead

#if !HOST_TEST
/// Service every endpoint of a broker that is between ring-3 dispatches.
let private supvServiceStopped (sb: UserProc) : unit =
    if sb.SupvEndpoints.Count > 0 then
        let wasInSyscall = sb.InSyscall
        sb.InSyscall <- true
        for i = 0 to sb.SupvEndpoints.Count - 1 do
            serviceSupervisorEndpoint sb.SupvEndpoints.[i]
        sb.InSyscall <- wasInSyscall
#endif

// ---- Delegated children: synchronous supervision ----------------------------
//
// The holder of a lease executes an address space that something else mapped. Each delegated
// target gets one process with a fresh, empty root; the holder decides what that root
// borrows. A thread's SYSCALL or fault stops it and hands the holder a one-shot ticket, under
// the same endpoint rules as a mailbox call. Nothing here interprets registers or images.

/// Start supervising with `lease`, which now belongs to the result. The children together
/// cannot exceed the owner's child and thread budgets, nor the pages those admit.
let openDelegatedSupervisor (lease: SupervisionLease) : DelegatedSupervisor =
    let cell = lease.LeaseCell
    let children = if cellUsable cell then int (cellGet cell cellMaxChildren) else 0
    let threads = if cellUsable cell then int (cellGet cell cellMaxThreads) else 0
    let pages = children * delegatedRootPages () + threads * delegatedThreadPages
    { HolderLease = lease; HolderDomain = createRootWithThreads pages children threads }

let delegatedChildLimit (supervisor: DelegatedSupervisor) : int = supervisor.HolderDomain.MaxProcesses

/// Pages reserved by the children not yet torn down, and the most they can reserve.
let delegatedSupervisorPages (supervisor: DelegatedSupervisor) : struct (int * int) =
    struct (supervisor.HolderDomain.UsedPages, supervisor.HolderDomain.MemBudgetPages)

/// Kill every remaining child, then drop the lease.
let closeDelegatedSupervisor (supervisor: DelegatedSupervisor) : unit =
    revokeDomain supervisor.HolderDomain
    releaseSupervisionLease supervisor.HolderLease

/// Create the one process that may execute `target`, in a fresh root that it owns. Denied
/// unless the owner currently delegates exactly that address space to this holder.
let spawnDelegatedChild (supervisor: DelegatedSupervisor) (target: KernelPage) : Result<DelegatedChild, UserProcessError> =
    let cell = supervisor.HolderLease.LeaseCell
    let slot = cellFind cell slotTarget (pageWord target)
    if slot < 0 then Error Denied
    elif cellGet cell (cellSlot slot slotClaimed) <> 0L then Error AlreadyExists
    else
        let endpoint =
            newEndpoint (ToHolder { DelegatedBy = supervisor.HolderLease
                                    DelegatedSlot = slot
                                    DelegatedSerial = cellGet cell (cellSlot slot slotSerial) })
        let threads = int (cellGet cell (cellSlot slot slotThreads))
        let rights : DomainRights = { CanDerive = false; CanSpawn = false; CanHandover = false }
        let rootPages = delegatedRootPages ()
        let pages = rootPages + threads * delegatedThreadPages
        match deriveSupervisedWithThreads supervisor.HolderDomain pages 1 threads rights endpoint { SupvChooseBroker = false } with
        | Error e -> Error e
        | Ok domain ->
#if HOST_TEST
            let root : KernelPage = 1L
#else
            let root : KernelPage = umTryCreateAddressSpace ()
#endif
            if root = noPage then
                revokeDomain domain
                Error BackendError
            else
                cellSet cell (cellSlot slot slotClaimed) 1L
                cellAdd cell cellRootsCharged 1
                cellAdd cell cellPagesCharged rootPages
                let sb = publishProcess domain (ResizeArray<Region>()) 0L 0L rootPages root noPage
                Ok { ChildDomain = domain; ChildProcess = sb; ChildEndpoint = endpoint }

/// False once the owner has withdrawn the target, or the child has been revoked.
let delegatedChildLive (child: DelegatedChild) : bool =
    supervisorEndpointActive child.ChildEndpoint && child.ChildProcess.Alive

/// Pages this child's root and threads own now, and their ceiling. Tables or frames the
/// holder installs in the root itself are the holder's to bound.
let delegatedChildPages (child: DelegatedChild) : struct (int * int) =
    struct (child.ChildDomain.UsedPages, child.ChildDomain.MemBudgetPages)

let private chargeDelegatedThread (sb: UserProc) (pages: int) : unit =
    sb.PageCount <- sb.PageCount + pages
    sb.Owner.UsedPages <- sb.Owner.UsedPages + pages

/// The owner's serial for this child's target. Identifies it to the owner; grants nothing.
let delegatedChildSerial (child: DelegatedChild) : int64 =
    match child.ChildEndpoint.SupvDelivery with
    | ToHolder delegation -> delegation.DelegatedSerial
    | ToMailbox _ -> 0L

/// Revoke the endpoint, kill every thread and free the child's root. Anything the root
/// borrowed must be marked as a loan. A target still delegated may be claimed again.
let revokeDelegatedChild (child: DelegatedChild) : unit =
    let ep = child.ChildEndpoint
    if ep.SupvLive then
        match ep.SupvDelivery with
        | ToHolder delegation when delegationLive delegation ->
            cellSet delegation.DelegatedBy.LeaseCell (cellSlot delegation.DelegatedSlot slotClaimed) 0L
        | _ -> ()
        revokeSupervisorEndpoint ep
        revokeDomain child.ChildDomain

/// Add a thread within the child's budget. Its registers are blank until the holder loads
/// them.
let spawnDelegatedThread (child: DelegatedChild) : Result<DelegatedThread, UserProcessError> =
    let sb = child.ChildProcess
    if not (delegatedChildLive child) || not (domainChainActive sb.Owner) then Error Revoked
    elif sb.Owner.UsedThreads >= sb.Owner.MaxThreads then Error BudgetExceeded
    elif delegatedThreadPages > sb.Owner.MemBudgetPages - sb.Owner.UsedPages then Error BudgetExceeded
    else
#if HOST_TEST
        chargeDelegatedThread sb delegatedThreadPages
        Ok { TrappedThread = publishThread sb 0L 0L 0L noPage; TrapEndpoint = child.ChildEndpoint }
#else
        let state = umTryNewPage ()
        if state = kptrNull then Error BackendError
        else
            umInitState state (paddrOfKva sb.Root) 0L<userva> 0L 0L
            chargeDelegatedThread sb delegatedThreadPages
            cellAdd (accountCell sb) cellPagesCharged delegatedThreadPages
            Ok { TrappedThread = publishThread sb 0L 0L 0L state; TrapEndpoint = child.ChildEndpoint }
#endif

/// End one thread, invalidate its ticket and return its budget. Later calls do nothing.
let retireDelegatedThread (thread: DelegatedThread) : unit =
    let th = thread.TrappedThread
    let charged =
        th.UserProc.Alive &&
        (match th.State with
         | ThreadState.Ready | ThreadState.BlockedOnFutex _ -> true
         | ThreadState.Exited _ | ThreadState.Killed -> false)
    exitThread th 0L
    if charged then chargeDelegatedThread th.UserProc (-delegatedThreadPages)
    let threads = th.UserProc.Threads
    let mutable i = threads.Count - 1
    while i >= 0 do
        if threads.[i].Id = th.Id then threads.RemoveAt i
        i <- i - 1

/// Whether the thread may enter ring 3: never while a trap is outstanding, nor after
/// withdrawal or teardown.
let delegatedThreadRunnable (thread: DelegatedThread) : bool =
    let th = thread.TrappedThread
    supervisorEndpointActive thread.TrapEndpoint &&
    th.UserProc.Alive && th.Generation = th.UserProc.Generation &&
    not (supvIsPending th.SupvPending) &&
    (match th.State with
     | ThreadState.Ready -> true
     | _ -> false)

/// The arguments of `delegationCurrent` for this thread's target.
let delegatedThreadLease (thread: DelegatedThread) : struct (SupervisionCell * int * int64) =
    match thread.TrapEndpoint.SupvDelivery with
    | ToHolder d -> struct (d.DelegatedBy.LeaseCell, d.DelegatedSlot, d.DelegatedSerial)
    | ToMailbox _ -> struct (noCell, 0, 0L)

/// Stop a running thread and deliver it to the holder. `nonce` becomes the ticket and must
/// exceed every earlier one for this child. Returns 0 if the thread could not have been running.
let private trapDelegated (thread: DelegatedThread) (nonce: int64) (reason: int) : int64 =
    let ep = thread.TrapEndpoint
    if nonce < ep.SupvNextTicket || not (delegatedThreadRunnable thread) then 0L
    else
        let th = thread.TrappedThread
        let call = supvIssue ep nonce th.UserProc th.Id reason None
        call.SupvPhase <- SupervisedPhase.Delivered
        th.SupvPending <- Some call
        nonce

/// Stop a running thread on a SYSCALL or a fault; see `trapDelegated`.
let trapDelegatedThread (thread: DelegatedThread) (nonce: int64) (syscall: bool) : int64 =
    trapDelegated thread nonce (if syscall then trapSyscall else trapFault)

/// Stop a running thread that neither made a SYSCALL nor faulted; see `trapDelegated`.
/// Only `reloadDelegatedThread` or `reloadDelegatedPair` makes it runnable again.
let trapDelegatedInterrupt (thread: DelegatedThread) (nonce: int64) : int64 =
    trapDelegated thread nonce trapInterrupted

/// Whether `ticket` is this thread's outstanding trap. Consumes nothing.
let delegatedTrapOpen (thread: DelegatedThread) (ticket: int64) : bool =
    match thread.TrappedThread.SupvPending with
    | Some call -> supvAdmits call ticket
    | None -> false

/// Why the thread is stopped. `trapFault` with no trap, which `settleTrap` then rejects.
let private trapReason (thread: DelegatedThread) : int =
    match thread.TrappedThread.SupvPending with
    | Some call -> call.SupvReason
    | None -> trapFault

let private settleTrap (thread: DelegatedThread) (ticket: int64) (result: int64) : bool =
    if supvConsume thread.TrapEndpoint thread.TrappedThread.SupvPending ticket result then
        thread.TrappedThread.SupvPending <- None
        true
    else false

/// Answer a SYSCALL with RAX = `result` and make the thread runnable. Consumes the ticket.
let replyDelegatedTrap (thread: DelegatedThread) (ticket: int64) (result: int64) : bool =
    if trapReason thread = trapSyscall && settleTrap thread ticket result then
#if !HOST_TEST
        kWr64 thread.TrappedThread.HwState 0<bytes> result
#endif
        true
    else false

/// Make a faulted thread runnable at the same instruction. Consumes the ticket.
let retryDelegatedFault (thread: DelegatedThread) (ticket: int64) : bool =
    trapReason thread = trapFault && settleTrap thread ticket 0L

/// Make any stopped thread runnable; the holder must load its registers before it runs.
/// Consumes the ticket.
let reloadDelegatedThread (thread: DelegatedThread) (ticket: int64) : bool = settleTrap thread ticket 0L

/// Whether these are two different threads of exactly this child, which is still live.
/// Liveness comes first: it fails off the BSP, before `sameEndpoint` touches a mark.
let private delegatedPairOwned (child: DelegatedChild) (first: DelegatedThread) (second: DelegatedThread) : bool =
    delegatedChildLive child &&
    sameEndpoint child.ChildEndpoint first.TrapEndpoint &&
    sameEndpoint child.ChildEndpoint second.TrapEndpoint &&
#if !HOST_TEST
    first.TrappedThread.HwState <> kptrNull &&
    second.TrappedThread.HwState <> kptrNull &&
    first.TrappedThread.HwState <> second.TrappedThread.HwState &&
#endif
    first.TrappedThread.Id <> second.TrappedThread.Id

/// Whether both threads may enter ring 3 together, `bsp` on the BSP and `ap` on an AP. Ask on
/// the BSP. The caller keeps its lease and the frozen root until both gates are quiescent.
let internal delegatedPairRunnable (child: DelegatedChild) (bsp: DelegatedThread) (ap: DelegatedThread) : bool =
    delegatedPairOwned child bsp ap && delegatedThreadRunnable bsp && delegatedThreadRunnable ap

/// Make two interrupted threads of `child` runnable, consuming both tickets, or change nothing.
/// The holder must load both threads' registers before they run.
let internal reloadDelegatedPair (child: DelegatedChild) (first: DelegatedThread) (firstTicket: int64)
                                 (second: DelegatedThread) (secondTicket: int64) : bool =
    // Authorization changes only on the BSP, and only the BSP passes the checks. With its
    // interrupts masked, the owner cannot withdraw between the checks and the commit. Nothing
    // here blocks, allocates or fails part way, and a caller may already have masked them.
#if !HOST_TEST
    let wasEnabled = irqSaveDisable ()
#endif
    let mutable reloaded = false
    if delegatedPairOwned child first second then
        match first.TrappedThread.SupvPending with
        | Some firstCall when firstCall.SupvReason = trapInterrupted && supvAdmits firstCall firstTicket ->
            match second.TrappedThread.SupvPending with
            | Some secondCall when secondCall.SupvReason = trapInterrupted && supvAdmits secondCall secondTicket ->
                supvCommitReply firstCall 0L
                supvCommitReply secondCall 0L
                first.TrappedThread.SupvPending <- None
                second.TrappedThread.SupvPending <- None
                reloaded <- true
            | _ -> ()
        | _ -> ()
#if !HOST_TEST
    irqRestore wasEnabled
#endif
    reloaded

/// Claim the one service that may be performed for a stopped SYSCALL before its reply.
let takeDelegatedService (thread: DelegatedThread) (ticket: int64) : bool =
    match thread.TrappedThread.SupvPending with
    | Some call when call.SupvReason = trapSyscall && not call.SupvServed && supvAdmits call ticket ->
        call.SupvServed <- true
        true
    | _ -> false

// ---- Delegated children: asynchronous supervision decisions -----------------
//
// The holder may hand one runnable thread to a worker proc of its own and collect the stop
// later. They share words: what the holder wants, the job it last submitted, and the job whose
// stop the worker last published. Jobs count up from 1, so an old stop never matches a new job.
// These functions decide from sampled words only. The caller supplies the memory ordering.

/// What the holder wants. Only a worker told to run may touch the job's memory.
/// Hold: there is no job, or it was cancelled.
[<Literal>]
let asyncHold = 0L
[<Literal>]
let asyncRun = 1L
[<Literal>]
let asyncQuit = 2L
/// The job is only interrupted, and will be run again or cancelled.
[<Literal>]
let asyncSuspend = 3L

/// Result of a wait or a collection that must be tried again (EAGAIN).
[<Literal>]
let asyncPending = -11L

/// Longest time that either side sleeps before it looks at the shared words again, in us,
/// while there is a job.
[<Literal>]
let asyncParkUs = 500L

[<RequireQualifiedAccess>]
type AsyncStep =
    | Execute
    | Poll      // the thread is inside its own wait for a reply
    | Park
    | Quit

/// Whether `job` is the current submission, still wanted and not yet stopped.
let asyncMayTouch (want: int64) (current: int64) (stopped: int64) (job: int64) : bool =
    want = asyncRun && job <> 0L && current = job && stopped <> job

/// Whether the owner still delegates `serial` in `slot`, for the worker on any CPU. The owner
/// may withdraw meanwhile: each word is read once, and a serial is never used again, so a stale
/// answer is only an old one. Call it only inside a claim, which keeps the holder's lease alive.
let asyncDelegationCurrent (cell: SupervisionCell) (slot: int) (serial: int64) : bool =
    not (cellMissing cell) && serial <> 0L && slot >= 0 && slot < cellSlotLimit &&
    cellGet cell cellLive = 1L && cellGet cell (cellSlot slot slotSerial) = serial

/// Placement bits of the CPUs that may run a worker beside the holder. Never the BSP, bit 0.
/// Zero means that the worker must share the BSP.
let asyncPlacement (online: int) (ready: int -> bool) : int =
    let mutable mask = 0
    for cpu = 1 to min online 31 - 1 do
        if ready cpu then mask <- mask ||| (1 <<< cpu)
    mask

/// What a worker reports before it takes a job. A refused worker exits without running one.
[<Literal>]
let asyncStarting = 0L
[<Literal>]
let asyncStarted = 1L
[<Literal>]
let asyncRefused = 2L

/// Whether a worker placed on `expected`, but running on `actual`, may use its gate.
/// `gateLocal` is asked only on the right CPU, and never on the BSP.
let asyncMayDispatch (expected: int) (actual: int) (gateLocal: unit -> bool) : bool =
    actual = expected && (expected = 0 || gateLocal ())

let asyncWorkerStep (want: int64) (job: int64) (stopped: int64) (polling: bool) : AsyncStep =
    if want = asyncQuit then AsyncStep.Quit
    elif not (asyncMayTouch want job stopped job) then AsyncStep.Park
    elif polling then AsyncStep.Poll
    else AsyncStep.Execute

/// Whether a parked worker has nothing to do until the holder writes run or quit. The holder
/// signals after each such write, so this park needs no timeout.
let asyncWorkerIdle (want: int64) (job: int64) (stopped: int64) : bool =
    want = asyncHold || (want = asyncRun && (job = 0L || stopped = job))

/// Longest budget that a submission may carry, in us.
[<Literal>]
let asyncBudgetLimitUs = 1000000L

/// A budget is the time in us from submission to an interruption. Zero means no limit.
let asyncBudgetValid (budget: int64) : bool = budget >= 0L && budget <= asyncBudgetLimitUs

/// Bound on one park or turn that starts with `left` us of the budget.
let asyncWaitUs (left: int64) : int64 = max 0L (min asyncParkUs left)

/// Published reason of a stop: 1 and 3 are the thread's own SYSCALL and fault.
[<Literal>]
let asyncReasonWithdrawn = 0
[<Literal>]
let asyncReasonInterrupted = 2

[<RequireQualifiedAccess>]
type AsyncOutcome =
    | Continue
    | Wait         // the thread began its own wait for a reply
    | Stopped      // by its own SYSCALL or fault
    | Interrupted  // by the end of its budget
    | Withdrawn

/// Before each slice. A withdrawn target never runs, and neither does a spent budget.
let asyncBeforeSlice (delegated: bool) (left: int64) : AsyncOutcome =
    if not delegated then AsyncOutcome.Withdrawn
    elif left <= 0L then AsyncOutcome.Interrupted
    else AsyncOutcome.Continue

/// After a slice that ended with `reason`: 1 SYSCALL, 2 timer, 3 fault. The thread's own stop
/// wins over a budget that ends with it, and a wait must first get its result.
let asyncSliceOutcome (reason: int) (waits: bool) (left: int64) : AsyncOutcome =
    if reason = 1 && waits then AsyncOutcome.Wait
    elif reason <> 2 then AsyncOutcome.Stopped
    elif left <= 0L then AsyncOutcome.Interrupted
    else AsyncOutcome.Continue

/// The thread's wait, from its link's readiness: 1 readable, -32 disconnected, 0 timed out, or
/// asyncPending. A message that arrives with the deadline is reported as readable.
let asyncPollResult (readiness: int) (expired: bool) : int64 =
    if readiness > 0 then 1L
    elif readiness < 0 then -32L
    elif expired then 0L
    else asyncPending

/// Whether the holder needs no more from the job's link: it took the job back, or the job has
/// stopped. The worker tests this first, because it may no longer look at the link.
let asyncHolderReleased (want: int64) (job: int64) (stopped: int64) : bool =
    want <> asyncRun || stopped = job

/// Level condition that ends the holder's park. Every signal to it is only a hint to retest this.
let asyncHolderWakes (want: int64) (job: int64) (stopped: int64) (readiness: int) : bool =
    asyncHolderReleased want job stopped || readiness <> 0

[<RequireQualifiedAccess>]
type AsyncCollect =
    | Pending
    | Stopped
    | Revoked

/// `runnable` is delegatedThreadRunnable. Revocation wins over a stop that raced with it, and
/// a stop counts only once the worker has left the job's memory.
let asyncCollect (runnable: bool) (job: int64) (stopped: int64) (quiescent: bool) : AsyncCollect =
    if not runnable then AsyncCollect.Revoked
    elif job <> 0L && stopped = job && quiescent then AsyncCollect.Stopped
    else AsyncCollect.Pending

#if !HOST_TEST
/// Account for pages that the holder itself adds to a child: `charged` were allocated, and
/// `freed` were taken back by the allocator. Pages that the child's root owns are counted as
/// freed with the root. Does nothing once the holder has closed.
let internal accountDelegatedPages (child: DelegatedChild) (charged: int) (freed: int) : unit =
    let cell = accountCell child.ChildProcess
    cellAdd cell cellPagesCharged charged
    cellAdd cell cellPagesFreed freed

/// The same for the page that the holder shares with its worker.
let internal accountSupervisionWorker (supervisor: DelegatedSupervisor) (charged: int) (freed: int) : unit =
    let cell = supervisor.HolderLease.LeaseCell
    cellAdd cell cellWorkerCharged charged
    cellAdd cell cellWorkerFreed freed

let delegatedChildRoot (child: DelegatedChild) : KPtr = child.ChildProcess.Root

/// The saved registers of a live thread, or null after teardown.
let delegatedThreadState (thread: DelegatedThread) : KPtr = thread.TrappedThread.HwState

/// Register state and root for one slice, or nulls when the thread must not run.
let delegatedExecution (thread: DelegatedThread) : struct (KPtr * KPtr) =
    if delegatedThreadRunnable thread then
        struct (thread.TrappedThread.HwState, thread.TrappedThread.UserProc.Root)
    else struct (kptrNull, kptrNull)
#endif

// ---- Ring-3 execution ------------------------------------------------------

#if !HOST_TEST
let private readHwUContext (state: KPtr) (signo: int) (faultAddr: int64) (errCode: int64) (sigMask: int64) : UContext =
    {
        Magic = ucontextMagic
        Version = ucontextVersion
        Signo = signo
        Rax = kRd64 state 0<bytes>
        Rbx = kRd64 state 8<bytes>
        Rcx = kRd64 state 16<bytes>
        Rdx = kRd64 state 24<bytes>
        Rsi = kRd64 state 32<bytes>
        Rdi = kRd64 state 40<bytes>
        Rbp = kRd64 state 48<bytes>
        Rsp = kRd64 state 56<bytes>
        R8  = kRd64 state 64<bytes>
        R9  = kRd64 state 72<bytes>
        R10 = kRd64 state 80<bytes>
        R11 = kRd64 state 88<bytes>
        R12 = kRd64 state 96<bytes>
        R13 = kRd64 state 104<bytes>
        R14 = kRd64 state 112<bytes>
        R15 = kRd64 state 120<bytes>
        Rip = kRd64 state 128<bytes>
        Rflags = sanitizeRflags (kRd64 state 136<bytes>)
        Cs = (let hwCs = kRd64 state 144<bytes> in if isValidUserCs hwCs then hwCs else userCs64)
        Ss = userSs
        FaultAddr = faultAddr
        ErrCode = errCode
        SigMask = sigMask
        Reserved = 0L
    }

let private writeHwUContext (state: KPtr) (uc: UContext) : unit =
    kWr64 state 0<bytes> uc.Rax
    kWr64 state 8<bytes> uc.Rbx
    kWr64 state 16<bytes> uc.Rcx
    kWr64 state 24<bytes> uc.Rdx
    kWr64 state 32<bytes> uc.Rsi
    kWr64 state 40<bytes> uc.Rdi
    kWr64 state 48<bytes> uc.Rbp
    kWr64 state 56<bytes> uc.Rsp
    kWr64 state 64<bytes> uc.R8
    kWr64 state 72<bytes> uc.R9
    kWr64 state 80<bytes> uc.R10
    kWr64 state 88<bytes> uc.R11
    kWr64 state 96<bytes> uc.R12
    kWr64 state 104<bytes> uc.R13
    kWr64 state 112<bytes> uc.R14
    kWr64 state 120<bytes> uc.R15
    kWr64 state 128<bytes> uc.Rip
    kWr64 state 136<bytes> (sanitizeRflags uc.Rflags)
    kWr64 state 144<bytes> (if isValidUserCs uc.Cs then uc.Cs else userCs64)
    kWr64 state 152<bytes> userSs

/// Kernel syscall backend for `RBT_SYS_SIGRETURN`: validates and restores a user-stack
/// `rbt_ucontext_t` into `th.HwState`, returning the restored `rax` so the syscall exit
/// path does not clobber it. On validation failure leaves hardware state untouched.
let sigreturnThread (sb: UserProc) (th: UserThread) (uctxVa: int64) : Result<int64, UserProcessError> =
    if th.HwState = kptrNull then Error BackendError
    else
        match sigreturnWithContext sb th uctxVa with
        | Error e -> Error e
        | Ok safeUc ->
            writeHwUContext th.HwState safeUc
            Ok safeUc.Rax

/// Lower-half canonical check for an IRET target. Unlike `isCanonicalUserVa` this admits the
/// low guard: such an address cannot fault the IRET itself, only the ring-3 code after it.
let private isIretSafeVa (va: int64) : bool =
    va >= 0L && va < canonicalUserEnd

/// 32-bit WoW64 Compatibility-Mode (`CS = 0x23`) IRET bounds check: RIP and RSP must lie `< 4 GiB`.
let private isIretCompat32SafeVa (va: int64) : bool =
    va >= 0L && va < compat32VaLimit

/// Ring 3 can load any RSP and then SYSCALL (or be preempted), and a non-canonical RIP or
/// RSP (or `>= 4 GiB` in `CS = 0x23` compat mode) makes the kernel's IRET fault or truncate.
/// Must hold immediately before every `ring3Dispatch`.
let private iretStateSafe (state: KPtr) : bool =
    let cs = kRd64 state 144<bytes>
    let ss = kRd64 state 152<bytes>
    let rip = kRd64 state 128<bytes>
    let rsp = kRd64 state 56<bytes>
    if not (isValidUserCs cs) || not (isValidUserSs ss) then false
    elif cs = userCs32 then isIretCompat32SafeVa rip && isIretCompat32SafeVa rsp
    else isIretSafeVa rip && isIretSafeVa rsp

/// The #GP reported in place of an unsafe IRET; the location is the offending RIP or RSP.
let private iretUnsafeStop (state: KPtr) : UserProcessStop =
    let cs = kRd64 state 144<bytes>
    let rip = kRd64 state 128<bytes>
    let ripOk = if cs = userCs32 then isIretCompat32SafeVa rip else isIretSafeVa rip
    let bad = if ripOk then kRd64 state 56<bytes> else rip
    Faulted (13, 0L, bad)
#endif

/// Syscall `0x66` (`SYS_EXCEPTION_CTL`):
///   op=0 SET_HANDLER   (handlerRip) -> 0 or -EINVAL
///   op=1 GET_HANDLER   () -> current handlerRip (0 if none)
///   op=2 SET_ALT_STACK (altStackTop, altStackSize) -> 0 or -EINVAL
///   op=3 RETURN        (frameVa: 0 = clear InExceptionHandler only, non-zero = restore frame) -> restored RAX or 0 or -EINVAL
let sysExceptionCtl (sb: UserProc) (thOpt: UserThread option) (op: int64) (arg1: int64) (arg2: int64) : int64 =
    if not sb.Alive || not (domainChainActive sb.Owner) then errnoEperm
    else
        match op with
        | 0L -> // SET_HANDLER
            match registerExceptionHandler sb arg1 with
            | Ok () -> 0L
            | Error e -> mapErrToErrno e
        | 1L -> // GET_HANDLER
            getExceptionHandler sb
        | 2L -> // SET_ALT_STACK
            let res =
                match thOpt with
                | Some th -> setThreadExceptionAltStack th arg1 arg2
                | None -> setProcessExceptionAltStack sb arg1 arg2
            match res with Ok () -> 0L | Error e -> mapErrToErrno e
        | 3L -> // RETURN
            if arg1 = 0L then
                match thOpt with
                | Some th -> th.InExceptionHandler <- false
                | None -> sb.InExceptionHandler <- false
                0L
            else
                match returnFromUserException sb thOpt arg1 with
                | Error e -> mapErrToErrno e
                | Ok safeUc ->
#if !HOST_TEST
                    match thOpt with
                    | Some th when th.HwState <> kptrNull -> writeHwUContext th.HwState safeUc
                    | None when sb.State <> kptrNull -> writeHwUContext sb.State safeUc
                    | _ -> ()
#endif
                    safeUc.Rax
        | _ -> errnoEnosys

/// Dispatch SMP ring-3 kernel syscalls (`0x64` SYS_FUTEX, `0x65` SYS_THREAD_CTL, `0x66` SYS_EXCEPTION_CTL).
/// Returns `Some rax` if handled, `None` for any other syscall number.
let dispatchSmpSyscall
    (sb: UserProc)
    (thOpt: UserThread option)
    (rax: int64)
    (rdi: int64)
    (rsi: int64)
    (rdx: int64)
    (r10: int64)
    (r8: int64)
    (r9: int64)
    : int64 option =
    if rax = sysFutexNr then Some (sysFutex sb thOpt rdi rsi rdx r10 r8)
    elif rax = sysThreadCtlNr then Some (sysThreadCtl sb thOpt rdi rsi rdx r10 r8 r9)
    elif rax = sysExceptionCtlNr then Some (sysExceptionCtl sb thOpt rdi rsi rdx)
    else None

#if !HOST_TEST
/// Timer budget of an ordinary process entry, and the largest a metered slice may request.
let private processSliceUs = 10000L<us>
/// With `singleSlice`, ring 3 is entered at most once: a timer stop or a handled fault
/// returns `Preempted` without yielding, where the ordinary mode loops back into ring 3.
/// `sliceUs` arms the timer for each entry. `meter`, when present, accumulates in element 0
/// the TSC cycles spent across `ring3Dispatch`; when absent the TSC is never read for it.
let private runProcess (singleSlice: bool) (sliceUs: int64<us>) (meter: int64[] option) (gate: Ring3Gate) (sb: UserProc) (onSyscall: SyscallHandler) : UserProcessStop =
    if not sb.Alive || sb.Root = kptrNull || sb.State = kptrNull then Killed
    elif sb.Running then Faulted (-1, 0L, 0L)
    else
        sb.Running <- true
        let mutable resultStop : UserProcessStop option = None
        let mutable dispatched = false
        while resultStop = None do
            // Rechecked on every pass: timer and fault retries loop here without returning.
            if not sb.Alive then
                resultStop <- Some Killed
            elif not (supervisionLive sb.Supervision) then
                resultStop <- Some supvDeadStop
            elif singleSlice && dispatched then
                resultStop <- Some Preempted
            elif not (iretStateSafe sb.State) then
                resultStop <- Some (iretUnsafeStop sb.State)
            elif not (isValidTlsBase sb.FsBase) || not (isValidTlsBase sb.GsBase) then
                resultStop <- Some (Faulted (13, 0L, 0L))
            else
                supvServiceStopped sb
                syncSupervisorIfNeeded sb
                let targetState = sb.State
                let cpu = cpuIndex ()
                let fs = sb.FsBase
                let gs = sb.GsBase
                ring3BeforeDispatch targetState
                let wasEnabled = irqSaveDisable ()
                enterAddressSpaceCpu sb.Space cpu
                ring3EnterPrepared gate targetState
                let savedFs = hwReadMsr 0xC0000100
                hwWriteMsr 0xC0000100 fs
                let savedKgs = hwReadMsr 0xC0000102
                hwWriteMsr 0xC0000102 gs
                procTimerArm (usToCycles sliceUs)
                dispatched <- true
                let reason =
                    match meter with
                    | None -> ring3Dispatch gate
                    | Some spent ->
                        let entered = cycles ()
                        let stopped = ring3Dispatch gate
                        let left = cycles ()
                        spent.[0] <- spent.[0] + int64 (left - entered)
                        stopped
                procTimerStop ()
                hwWriteMsr 0xC0000102 savedKgs
                hwWriteMsr 0xC0000100 savedFs
                ring3AfterDispatch gate targetState
                if reason = 3 then
                    kWr64 targetState faultVectorOff (kRd64 gate.Ring3State faultVectorOff)
                    kWr64 targetState faultAddrOff (kRd64 gate.Ring3State faultAddrOff)
                    kWr64 targetState faultErrorOff (kRd64 gate.Ring3State faultErrorOff)
                leaveAddressSpaceCpu sb.Space cpu
                irqRestore wasEnabled
                supvServiceStopped sb
                if reason = 1 && sb.Supervision.IsSome then
                    let call = supvSubmit sb.Supervision.Value sb 0 (readHwUContext targetState 0 0L 0L 0L)
                    sb.SupvPending <- Some call
                    resultStop <- Some (supvStopAfterSubmit call)
                elif reason = 1 then
                    let rax = kRd64 targetState 0<bytes>
                    let rdi = kRd64 targetState 40<bytes>
                    let rsi = kRd64 targetState 32<bytes>
                    let rdx = kRd64 targetState 24<bytes>
                    let r10 = kRd64 targetState 80<bytes>
                    let r8  = kRd64 targetState 64<bytes>
                    let r9  = kRd64 targetState 72<bytes>
                    sb.InSyscall <- true
                    let ret = onSyscall rax rdi rsi rdx r10 r8 r9
                    sb.InSyscall <- false
                    if sb.Alive && sb.State <> kptrNull then
                        kWr64 targetState 0<bytes> ret
                    resultStop <- Some (SyscallReturn ret)
                elif reason = 2 then
                    if not singleSlice then yield_ ()
                elif reason = 3 then
                    let vec = int (kRd64 targetState faultVectorOff)
                    let err = kRd64 targetState faultErrorOff
                    let faultVa = kRd64 targetState faultAddrOff
                    if vec = 14 && tryHandleDemandPageFault sb faultVa err then
                        ()
                    elif isTrampolineVector vec && getExceptionHandler sb <> 0L then
                        let curCtx = readHwUContext targetState (vectorToSignal vec) faultVa err 0L
                        match deliverUserException sb None vec err faultVa curCtx with
                        | Ok (entryCtx, _) ->
                            writeHwUContext targetState entryCtx
                        | Error _ ->
                            // Fail-closed: double-fault inside handler or unmapped/overflowed stack.
                            kill sb
                            resultStop <- Some (Faulted (vec, err, faultVa))
                    elif vec = 14 && tryClearGuardPage sb faultVa then
                        // PAGE_GUARD hit with no registered handler -> fail-closed terminate.
                        kill sb
                        resultStop <- Some (Faulted (vec, statusGuardPageViolation, faultVa))
                    elif vec = 14 then
                        match simulateFaultDelivery sb faultVa err with
                        | DeliverToUpcall (handlerVa, fva, ferr) ->
                            kWr64 targetState 40<bytes> fva
                            kWr64 targetState 32<bytes> ferr
                            kWr64 targetState 128<bytes> handlerVa
                            kWr64 targetState 136<bytes> 0x202L
                        | PropagateFault ->
                            resultStop <- Some (Faulted (vec, err, faultVa))
                    else
                        resultStop <- Some (Faulted (vec, err, faultVa))
                else
                    resultStop <- Some (Faulted (-2, int64 reason, 0L))
        sb.Running <- false
        match resultStop with
        | Some s -> s
        | None -> Killed

/// Resume a user process using an explicitly supplied Ring3Gate.
/// A supervised process never reaches `onSyscall`: its SYSCALL returns `Preempted` with
/// `supervisionPending` true, resumes yield and return `Preempted` until the broker replies,
/// and the resume that accepts the reply returns `SyscallReturn` without entering ring 3.
let resumeWithGate (gate: Ring3Gate) (sb: UserProc) (onSyscall: SyscallHandler) : UserProcessStop =
    if not sb.Alive || sb.Root = kptrNull || sb.State = kptrNull || sb.Running then
        runProcess false processSliceUs None gate sb onSyscall
    else
        match supvEnter sb sb.SupvPending with
        | SupvEntry.Run -> runProcess false processSliceUs None gate sb onSyscall
        | SupvEntry.Blocked ->
            yield_ ()
            Preempted
        | SupvEntry.Complete ret ->
            sb.SupvPending <- None
            kWr64 sb.State 0<bytes> ret
            SyscallReturn ret
        | SupvEntry.Dead -> supvDeadStop

/// The single-entry path shared by the slice APIs. Supervised processes are rejected here,
/// so no slice variant can bypass the broker.
let private runSlice (sliceUs: int64<us>) (meter: int64[] option) (gate: Ring3Gate) (sb: UserProc) (onSyscall: SyscallHandler) : UserProcessStop =
    if sb.Alive && sb.Root <> kptrNull && sb.State <> kptrNull && sb.Supervision.IsSome then
        Faulted (-1, 0L, 0L)
    else
        runProcess true sliceUs meter gate sb onSyscall

/// Resume an unsupervised process for at most one ring-3 entry. A timer stop or a handled
/// fault returns `Preempted` without yielding, so the caller can poll shared rings between
/// slices and owns the decision to yield. A supervised process is rejected with
/// `Faulted (-1, 0, 0)` and never enters ring 3.
let resumeSliceWithGate (gate: Ring3Gate) (sb: UserProc) (onSyscall: SyscallHandler) : UserProcessStop =
    runSlice processSliceUs None gate sb onSyscall

/// `resumeSliceWithGate` with a caller-chosen timer cap of 1..10000 microseconds, also
/// returning the TSC cycles elapsed across `ring3Dispatch` alone: register copies, timer
/// setup, fault handling and `onSyscall` are excluded. The count is 0 when ring 3 was not
/// entered. A budget out of range returns `Faulted (-1, 0, 0)` without entering ring 3.
let resumeMeteredSliceWithGate (gate: Ring3Gate) (sb: UserProc) (onSyscall: SyscallHandler) (us: int64) : struct (UserProcessStop * int64) =
    if us < 1L || us > int64 processSliceUs then struct (Faulted (-1, 0L, 0L), 0L)
    else
        let spent = Array.zeroCreate<int64> 1
        let stop = runSlice (us * 1L<us>) (Some spent) gate sb onSyscall
        struct (stop, spent.[0])

/// Resume a single `UserThread` using an explicitly supplied CPU-local `Ring3Gate`.
/// Multiple `UserThread`s sharing one `AddressSpace` may run concurrently across BSP + APs:
/// each thread claims only its own `RunningCpu` slot and updates `AddressSpace.ActiveCpuMask`.
/// Saves/restores `IA32_FS_BASE` (`0xC0000100`) and user `IA32_KERNEL_GS_BASE` (`0xC0000102`,
/// swapped via SWAPGS so kernel `IA32_GS_BASE` stays per-CPU on every core).
let private runThread (gate: Ring3Gate) (th: UserThread) (onSyscall: SyscallHandler) : UserProcessStop =
    let sb = th.UserProc
    if not sb.Alive || th.Generation <> sb.Generation || sb.Root = kptrNull || th.HwState = kptrNull then Killed
    else
        futexPollTimeouts sb.Space (monotonicNowUs ()) |> ignore
        let cpu = cpuIndex ()
        spaceLock sb.Space
        let claimed =
            if th.RunningCpu >= 0 then false
            else
                th.RunningCpu <- cpu
                true
        spaceUnlock sb.Space
        if not claimed then Faulted (-1, 0L, 0L)
        else
            let mutable resultStop : UserProcessStop option = None
            while resultStop = None do
                if not sb.Alive || th.Generation <> sb.Generation || th.HwState = kptrNull then
                    resultStop <- Some Killed
                elif not (supervisionLive sb.Supervision) then
                    resultStop <- Some supvDeadStop
                else
                    match th.State with
                    | ThreadState.Exited code -> resultStop <- Some (Exited code)
                    | ThreadState.Killed -> resultStop <- Some Killed
                    | ThreadState.BlockedOnFutex _ -> resultStop <- Some (Faulted (-1, 0L, 0L))
                    | ThreadState.Ready ->
                        supvServiceStopped sb
                        syncSupervisorIfNeeded sb
                        let targetState = th.HwState
                        // Deliver deferred -ETIMEDOUT safely while this thread owns RunningCpu.
                        if th.FutexTimedOut then
                            th.FutexTimedOut <- false
                            kWr64 targetState 0<bytes> errnoEtimedout
                        let pendingOk =
                            if not th.InSignalFrame && (th.PendingSignals &&& ~~~th.SignalMask &&& supportedSignalMask) <> 0L then
                                let curCtx = readHwUContext targetState 0 0L 0L th.SignalMask
                                match tryDeliverPendingSignal sb th curCtx with
                                | Ok (Some entryCtx) ->
                                    writeHwUContext targetState entryCtx
                                    true
                                | Ok None -> true
                                | Error _ -> false
                            else
                                true
                        if not pendingOk then
                            resultStop <- Some Killed
                        elif not (iretStateSafe targetState) then
                            resultStop <- Some (iretUnsafeStop targetState)
                        elif not (isValidTlsBase th.FsBase) || not (isValidTlsBase th.GsBase) then
                            resultStop <- Some (Faulted (13, 0L, 0L))
                        else
                            let fs = th.FsBase
                            let gs = th.GsBase
                            ring3BeforeDispatch targetState
                            let wasEnabled = irqSaveDisable ()
                            enterAddressSpaceCpu sb.Space cpu
                            th.LastTlbGen <- addressSpaceTlbGen sb.Space
                            ring3EnterPrepared gate targetState
                            let savedFs = hwReadMsr 0xC0000100
                            hwWriteMsr 0xC0000100 fs
                            let savedKgs = hwReadMsr 0xC0000102
                            hwWriteMsr 0xC0000102 gs
                            procTimerArm (usToCycles 5000L<us>)
                            let reason = ring3Dispatch gate
                            procTimerStop ()
                            hwWriteMsr 0xC0000102 savedKgs
                            hwWriteMsr 0xC0000100 savedFs
                            ring3AfterDispatch gate targetState
                            if reason = 3 then
                                kWr64 targetState faultVectorOff (kRd64 gate.Ring3State faultVectorOff)
                                kWr64 targetState faultAddrOff (kRd64 gate.Ring3State faultAddrOff)
                                kWr64 targetState faultErrorOff (kRd64 gate.Ring3State faultErrorOff)
                            leaveAddressSpaceCpu sb.Space cpu
                            irqRestore wasEnabled
                            supvServiceStopped sb
                            if reason = 1 && sb.Supervision.IsSome then
                                let ctx = readHwUContext targetState 0 0L 0L th.SignalMask
                                let call = supvSubmit sb.Supervision.Value sb th.Id ctx
                                th.SupvPending <- Some call
                                resultStop <- Some (supvStopAfterSubmit call)
                            elif reason = 1 then
                                let rax = kRd64 targetState 0<bytes>
                                let rdi = kRd64 targetState 40<bytes>
                                let rsi = kRd64 targetState 32<bytes>
                                let rdx = kRd64 targetState 24<bytes>
                                let r10 = kRd64 targetState 80<bytes>
                                let r8  = kRd64 targetState 64<bytes>
                                let r9  = kRd64 targetState 72<bytes>
                                sb.InSyscall <- true
                                let ret = onSyscall rax rdi rsi rdx r10 r8 r9
                                sb.InSyscall <- false
                                if sb.Alive && th.HwState <> kptrNull then
                                    let finalRet =
                                        if th.FutexTimedOut then
                                            th.FutexTimedOut <- false
                                            errnoEtimedout
                                        else ret
                                    kWr64 targetState 0<bytes> finalRet
                                resultStop <- Some (SyscallReturn ret)
                            elif reason = 2 then
                                yield_ ()
                                // The broker may have died or been revoked during the yield.
                                resultStop <- Some (if supervisionLive sb.Supervision then Preempted else supvDeadStop)
                            elif reason = 3 then
                                let vec = int (kRd64 targetState faultVectorOff)
                                let err = kRd64 targetState faultErrorOff
                                let faultVa = kRd64 targetState faultAddrOff
                                let signo = vectorToSignal vec
                                if vec = 14 && tryHandleDemandPageFault sb faultVa err then
                                    ()
                                elif isTrampolineVector vec && (th.ExceptionRip <> 0L || getExceptionHandler sb <> 0L) then
                                    let faultCtx = readHwUContext targetState signo faultVa err th.SignalMask
                                    match deliverUserException sb (Some th) vec err faultVa faultCtx with
                                    | Ok (entryCtx, _) ->
                                        writeHwUContext targetState entryCtx
                                    | Error _ ->
                                        // Fail-closed: double-fault inside handler or stack write fault -> terminate process.
                                        kill sb
                                        resultStop <- Some (Faulted (vec, err, faultVa))
                                elif vec = 14 && tryClearGuardPage sb faultVa then
                                    // PAGE_GUARD hit with no registered exception handler -> fail-closed terminate.
                                    kill sb
                                    resultStop <- Some (Faulted (vec, statusGuardPageViolation, faultVa))
                                elif signo <> 0 && hasSigHandler sb signo && not th.InSignalFrame then
                                    let fAddr = if vec = 14 then faultVa else 0L
                                    let fErr = if vec = 14 then err else 0L
                                    let faultCtx = readHwUContext targetState signo fAddr fErr th.SignalMask
                                    match pushSignalFrame sb th signo fAddr fErr faultCtx with
                                    | Ok (entryCtx, _) ->
                                        writeHwUContext targetState entryCtx
                                    | Error _ ->
                                        resultStop <- Some (Faulted (vec, err, faultVa))
                                elif vec = 14 then
                                    match simulateFaultDelivery sb faultVa err with
                                    | DeliverToUpcall (handlerVa, fva, ferr) ->
                                        kWr64 targetState 40<bytes> fva
                                        kWr64 targetState 32<bytes> ferr
                                        kWr64 targetState 128<bytes> handlerVa
                                        kWr64 targetState 136<bytes> 0x202L
                                    | PropagateFault ->
                                        resultStop <- Some (Faulted (vec, err, faultVa))
                                else
                                    resultStop <- Some (Faulted (vec, err, faultVa))
                            else
                                resultStop <- Some (Faulted (-2, int64 reason, 0L))
            spaceLock sb.Space
            th.RunningCpu <- -1
            spaceUnlock sb.Space
            match resultStop with
            | Some s -> s
            | None -> Killed

/// Resume a single `UserThread` on the current CPU using an explicitly supplied CPU-local gate;
/// supervised threads behave as described on `resumeWithGate`, each with its own continuation.
let resumeThreadWithGate (gate: Ring3Gate) (th: UserThread) (onSyscall: SyscallHandler) : UserProcessStop =
    if cpuIndex () = 0 then ClockPage.refresh procTimerCounter
    let sb = th.UserProc
    if not sb.Alive || th.Generation <> sb.Generation || th.HwState = kptrNull || th.RunningCpu >= 0 then
        runThread gate th onSyscall
    else
        match th.State with
        | ThreadState.Exited _ | ThreadState.Killed | ThreadState.BlockedOnFutex _ -> runThread gate th onSyscall
        | ThreadState.Ready ->
            match supvEnter sb th.SupvPending with
            | SupvEntry.Run -> runThread gate th onSyscall
            | SupvEntry.Blocked ->
                yield_ ()
                Preempted
            | SupvEntry.Complete ret ->
                th.SupvPending <- None
                kWr64 th.HwState 0<bytes> ret
                SyscallReturn ret
            | SupvEntry.Dead -> supvDeadStop

/// SMP-aware resume: resolves the calling CPU's own `Ring3Gate` (BSP gate on CPU 0 or
/// admitted AP's private gate on CPU > 0) and runs `th` concurrently in its `AddressSpace`.
let resumeThreadOnCpu (bspGate: Ring3Gate) (th: UserThread) (onSyscall: SyscallHandler) : UserProcessStop =
    match ring3GateForCurrentCpu bspGate with
    | Some localGate -> resumeThreadWithGate localGate th onSyscall
    | None -> Faulted (-1, 0L, 0L)

/// Resume a user process using the gate bound to its domain when spawned.
let resume (sb: UserProc) (onSyscall: SyscallHandler) : UserProcessStop =
    if not sb.Alive then Killed
    else
        match sb.Gate with
        | Some gate -> resumeWithGate gate sb onSyscall
        | None -> Faulted (-1, 0L, 0L)
#else
/// Host-test stub for `resume`: returns `Killed` for dead user processes, otherwise
/// invokes `onSyscall` with zeroed registers and returns `SyscallReturn`. A supervised
/// process traps the same zeroed SYSCALL to its endpoint instead.
let resume (sb: UserProc) (onSyscall: SyscallHandler) : UserProcessStop =
    if not sb.Alive then Killed
    elif sb.Running then Faulted (-1, 0L, 0L)
    else
        match supvEnter sb sb.SupvPending with
        | SupvEntry.Blocked -> Preempted
        | SupvEntry.Dead -> supvDeadStop
        | SupvEntry.Complete ret ->
            sb.SupvPending <- None
            SyscallReturn ret
        | SupvEntry.Run ->
            match sb.Supervision with
            | Some binding ->
                let ctx = {
                    Magic = ucontextMagic
                    Version = ucontextVersion
                    Signo = 0
                    Rax = 0L
                    Rbx = 0L
                    Rcx = 0L
                    Rdx = 0L
                    Rsi = 0L
                    Rdi = 0L
                    Rbp = 0L
                    Rsp = sb.StackVa + pageSize64 - 8L
                    R8 = 0L
                    R9 = 0L
                    R10 = 0L
                    R11 = 0L
                    R12 = 0L
                    R13 = 0L
                    R14 = 0L
                    R15 = 0L
                    Rip = sb.EntryVa
                    Rflags = rflagsForcedBits
                    Cs = userCs
                    Ss = userSs
                    FaultAddr = 0L
                    ErrCode = 0L
                    SigMask = 0L
                    Reserved = 0L
                }
                let call = supvSubmit binding sb 0 ctx
                sb.SupvPending <- Some call
                supvStopAfterSubmit call
            | None ->
                sb.Running <- true
                sb.InSyscall <- true
                let ret = onSyscall 0L 0L 0L 0L 0L 0L 0L
                sb.InSyscall <- false
                sb.Running <- false
                SyscallReturn ret
#endif
