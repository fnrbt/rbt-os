/// GICv3 timer interrupt, preemptive round robin of two EL0 tasks, their system calls, blocking IPC, page
/// grant and isolation probes, evidence of their managed F# runs and calls, and the fatal exception report for
/// the QEMU arm64 `virt` machine. Only host fixtures run it without managed code. The assembly
/// owns the vectors, the CPU system registers, page tables, barriers, frame save/restore and CNTP. Nothing here
/// may use the heap, strings or module state: there is no runtime. User pointers are never dereferenced.
module ArmInterrupt

[<Literal>]
let private DtbLimit = 0x200000UL
[<Literal>]
let private MaxSpins = 1000000

// arm_boot_info. The scheduler state is the part at +0x200; pairs hold one uint64 per task.
[<Literal>]
let private BootState = 0x200UL
[<Literal>]
let private BootUart = 8<bytes>
[<Literal>]
let private BootTtbr0 = 0x180<bytes>   // full TTBR0 of each task's address space
[<Literal>]
let private BootPrivate = 0x190<bytes> // each task's private page: its tag, its progress, its tickets
[<Literal>]
let private BootEndpoint = 0x1b8<bytes> // kernel-only page owned by ArmEndpoint
[<Literal>]
let private BootClientValue = 0x1c0<bytes> // zero-extended uint32 passed to task 0; zero is valid
[<Literal>]
let private PrivateTag = 0<bytes>
[<Literal>]
let private PrivateProgress = 8<bytes>
[<Literal>]
let private PrivateLane0 = 16<bytes>
[<Literal>]
let private PrivateLane1 = 24<bytes>
[<Literal>]
let private PrivateOutput = 32<bytes>  // bound to task 1, so task 0 is denied
[<Literal>]
let private PrivateForeign = 40<bytes> // the other task's lane 0 ticket: always denied
[<Literal>]
let private PrivateGrant = 120<bytes>  // task 0: publish token; task 1: receive token
[<Literal>]
let private PrivateGrantForeign = 128<bytes> // the other task's grant token: always denied
[<Literal>]
let private PrivateClientValue = 0xe0<bytes> // task 0: BootClientValue; task 1: zero

// IPC state and evidence, relative to arm_boot_info. The SMP fields end at +0x3ff.
[<Literal>]
let private IpcStart = 0x400UL
[<Literal>]
let private IpcEnd = 0x4b0UL
[<Literal>]
let private Preemptions = 0x400<bytes>  // per task: ticks that found F# code making progress
[<Literal>]
let private ExitStatus = 0x410<bytes>   // per task
[<Literal>]
let private RunState = 0x420<bytes>     // per task
[<Literal>]
let private Sends = 0x430<bytes>
[<Literal>]
let private Receives = 0x438<bytes>
[<Literal>]
let private SendBlocks = 0x440<bytes>
[<Literal>]
let private ReceiveBlocks = 0x448<bytes>
[<Literal>]
let private Wakes = 0x450<bytes>
[<Literal>]
let private Closes = 0x458<bytes>
[<Literal>]
let private Denials = 0x460<bytes>
[<Literal>]
let private Eofs = 0x468<bytes>
[<Literal>]
let private OutputDigits = 0x470<bytes>
[<Literal>]
let private SyncSwitches = 0x478<bytes>
[<Literal>]
let private OutputValue = 0x480<bytes>
[<Literal>]
let private DeniedSends = 0x488<bytes>
[<Literal>]
let private DeniedReceives = 0x490<bytes>
[<Literal>]
let private DeniedCloses = 0x498<bytes>
[<Literal>]
let private DeniedOutputs = 0x4a0<bytes>
[<Literal>]
let private ClosedReceives = 0x4a8<bytes> // bit per lane: received after task 0 closed it, before it exited

// Page grant, relative to arm_boot_info. ArmGrant owns +0x580 to +0x5ff. The assembly applies GrantRequested
// to the page tables after each handler returns, and only it writes GrantActive.
[<Literal>]
let private GrantRequested = 0x518<bytes>
[<Literal>]
let private GrantActive = 0x520<bytes>
[<Literal>]
let private GrantStart = 0x600UL
[<Literal>]
let private GrantEnd = 0x6a0UL
[<Literal>]
let private GrantPublishes = 0x600<bytes>
[<Literal>]
let private GrantAcquires = 0x608<bytes>
[<Literal>]
let private GrantReleases = 0x610<bytes>
[<Literal>]
let private DeniedPublishes = 0x618<bytes>
[<Literal>]
let private DeniedAcquires = 0x620<bytes>
[<Literal>]
let private DeniedReleases = 0x628<bytes>
[<Literal>]
let private GrantBlocks = 0x630<bytes>
[<Literal>]
let private GrantWakes = 0x638<bytes>
[<Literal>]
let private GrantFaults = 0x640<bytes>   // bit per grant probe
[<Literal>]
let private GrantFaultEsr = 0x648<bytes> // ESR, FAR of each of the four grant probes
[<Literal>]
let private GrantFaultFar = 0x650<bytes>
[<Literal>]
let private GrantDigits = 0x688<bytes>
[<Literal>]
let private GrantDigest = 0x690<bytes>
[<Literal>]
let private GrantRetired = 0x698<bytes>

// Managed F# in each task's own window, relative to arm_boot_info. Sizes and windows are all zero when there
// is none.
[<Literal>]
let private BootRamBytes = 24<bytes>
[<Literal>]
let private BootClientArg = 0x1b0<bytes>    // uint32
[<Literal>]
let private ManagedWindows = 0x918<bytes>   // per task: physical address of its 2 MiB window
[<Literal>]
let private ManagedTextBytes = 0xC00<bytes> // per role: text end, compiled program size, copy fingerprint
[<Literal>]
let private ManagedCodeBytes = 0xC08<bytes>
[<Literal>]
let private ImageStride = 24UL

// Kernel evidence of managed preemptions: one record per task. Paired fields are before, then after, the
// collection. The copied fields are the task's own report, taken when it exits.
[<Literal>]
let private ManagedRecordStride = 0x80UL
[<Literal>]
let private ManagedRecordStart = 0x948UL
[<Literal>]
let private ManagedRecordEnd = 0x9c0UL
[<Literal>]
let private ManagedSamples = 0x948<bytes>
[<Literal>]
let private ManagedHeartbeats = 0x958<bytes>
[<Literal>]
let private ManagedElrs = 0x968<bytes>
[<Literal>]
let private ManagedSps = 0x978<bytes>
[<Literal>]
let private ManagedReport = 0x988<bytes>    // copied: context, graph before and after, collections, result
[<Literal>]
let private ManagedGraphBefore = 0x990<bytes>
[<Literal>]
let private ManagedGraphAfter = 0x998<bytes>
[<Literal>]
let private ManagedDelta = 0x9a0<bytes>
[<Literal>]
let private ManagedResult = 0x9a8<bytes>
[<Literal>]
let private ManagedX22s = 0x9b0<bytes>      // the saved heap base register

// Kernel evidence of system calls made by managed F#: one record per task, from its latest call.
[<Literal>]
let private CallRecordStride = 0x30UL
[<Literal>]
let private CallRecordStart = 0xa48UL
[<Literal>]
let private CallRecordEnd = 0xa78UL
[<Literal>]
let private CallCount = 0xa48<bytes>        // every accepted call but SysQuery once, whatever its result
[<Literal>]
let private CallReturn = 0xa50<bytes>       // x30: where in the managed F# the shim returns
[<Literal>]
let private CallSp = 0xa58<bytes>
[<Literal>]
let private CallX22 = 0xa60<bytes>
[<Literal>]
let private CallHash = 0xa68<bytes>         // copied from LaunchHash when the task exits
[<Literal>]
let private CallElr = 0xa70<bytes>

// Restart evidence in arm_boot_info. The supervisor advances Epoch before binding each pair.
// Retain the issued tickets in EL1: the task can overwrite its copies before it exits.
[<Literal>]
let private Epoch = 0xb00<bytes>
[<Literal>]
let private PreviousLane = 0xb08<bytes>      // per task, committed by reap
[<Literal>]
let private PreviousGrant = 0xb18<bytes>
[<Literal>]
let private ReportedDenials = 0xb28<bytes>   // per task, copied at exit
[<Literal>]
let private IssuedLane = 0xbc0<bytes>
[<Literal>]
let private IssuedGrant = 0xbd0<bytes>
[<Literal>]
let private ReapedEpoch = 0xbe0<bytes>
[<Literal>]
let private ObservedDenials = 0xbe8<bytes>   // per task: 1 = lane A, 2 = grant

// Launch area in each task's private page: the managed program's boot info. The task can write all of it.
[<Literal>]
let private LaunchArea = 0x800UL
[<Literal>]
let private LaunchAreaBytes = 0xa0UL
[<Literal>]
let private LaunchTag = 0<bytes>
[<Literal>]
let private LaunchSeed = 8<bytes>
[<Literal>]
let private LaunchPreemptions = 16<bytes>   // written from the kernel's counts, never read
[<Literal>]
let private LaunchHeartbeat = 24<bytes>     // uint32
[<Literal>]
let private LaunchReport = 32<bytes>        // the five fields of ManagedReport; the first is the context
[<Literal>]
let private LaunchReportBytes = 40UL
[<Literal>]
let private LaunchPhase = 72<bytes>         // 1: before the collection, 2: after it, 3: workload with system calls
[<Literal>]
let private LaunchRendezvous = 80<bytes>    // 1: both tasks have been preempted after their collections
[<Literal>]
let private LaunchHash = 96<bytes>          // graph hash after the workload; +88 is the task's own
[<Literal>]
let private LaunchEpoch = 104<bytes>
[<Literal>]
let private LaunchPreviousLane = 112<bytes>
[<Literal>]
let private LaunchPreviousGrant = 120<bytes>
[<Literal>]
let private LaunchDenials = 128<bytes>
[<Literal>]
let private LaunchWindow = 0x90<bytes>
[<Literal>]
let private LaunchWindowBytes = 0x98<bytes>

// ArmGrant.owner values. 3: published, mapped nowhere.
[<Literal>]
let private OwnerNone = 0UL          // retired, mapped nowhere
[<Literal>]
let private OwnerClient = 1UL        // task 0, read-write
[<Literal>]
let private OwnerService = 2UL       // task 1, read-only

// RunState values.
[<Literal>]
let private Runnable = 0UL
[<Literal>]
let private Sending = 1UL
[<Literal>]
let private Receiving = 2UL
[<Literal>]
let private Exited = 3UL
[<Literal>]
let private Acquiring = 4UL          // waiting for the page grant

// Scheduler state: uint64 fields. After arm_gic_init the assembly fills Frame0/Frame1, UserLabels and
// +72, the saved bootstrap SP, which is only cleared here.
[<Literal>]
let private Ticks = 0<bytes>
[<Literal>]
let private Progress0 = 8<bytes>     // Progress1 is at +16
[<Literal>]
let private Switches = 24<bytes>     // by the timer, to the other task
[<Literal>]
let private TimerId = 32<bytes>
[<Literal>]
let private Quantum = 40<bytes>
[<Literal>]
let private Current = 48<bytes>
[<Literal>]
let private Frame0 = 56<bytes>       // Frame1 is at +64
[<Literal>]
let private Result = 80<bytes>
[<Literal>]
let private Calls = 88<bytes>        // per task: successful calls; -ENOSYS calls are at +104
[<Literal>]
let private Stage = 120<bytes>       // per task: expected traps completed, in order
[<Literal>]
let private FaultEsr = 136<bytes>    // latest ESR, FAR of each of the five probes
[<Literal>]
let private FaultFar = 144<bytes>
[<Literal>]
let private UserLabels = 216<bytes>
[<Literal>]
let private StateBytes = 224UL

// UserLabels points at physical addresses: user code start and exclusive end (before any page padding, so
// not necessarily page aligned), the instruction of each expected trap in stage order, the kernel start,
// then the start and exclusive end of the call range, then the instruction of each grant probe, then the svc
// in the call range. The call range is the shim through which managed F# makes its system calls and grant
// probes. Without managed code it is the noalloc user F# code instead, and there is no svc entry.
[<Literal>]
let private LabelEntry = 0<bytes>
[<Literal>]
let private LabelEnd = 8<bytes>
[<Literal>]
let private LabelTraps = 16<bytes>
[<Literal>]
let private LabelKernel = 72<bytes>
[<Literal>]
let private LabelCallRange = 80<bytes>
[<Literal>]
let private LabelCallRangeEnd = 88<bytes>
[<Literal>]
let private LabelGrantProbes = 96<bytes>
[<Literal>]
let private LabelIpc = 128<bytes>

// Saved frame: x0.. at 8 bytes each.
[<Literal>]
let private FrameSize = 816UL
[<Literal>]
let private FrameX0 = 0<bytes>
[<Literal>]
let private FrameX1 = 8<bytes>
[<Literal>]
let private FrameX8 = 64<bytes>
[<Literal>]
let private FrameX22 = 176<bytes>    // the pinned heap base in compiled managed F#; x21 is scratch there
[<Literal>]
let private FrameX30 = 240<bytes>
[<Literal>]
let private FrameElr = 248<bytes>
[<Literal>]
let private FrameSpsr = 256<bytes>
[<Literal>]
let private FrameSpEl0 = 280<bytes>
[<Literal>]
let private FrameQ31 = 784<bytes>    // low half: task tag
[<Literal>]
let private FrameTpidr = 800<bytes>  // per-thread EL0 TLS/TEB base (TPIDR_EL0)
[<Literal>]
let private FrameTtbr0 = 808<bytes>

// HAL / TLS verification fields in arm_boot_info (0xD48..0xD58).
[<Literal>]
let private HalTpidrTask = 0xD48<bytes>
[<Literal>]
let private HalTpidrChecks = 0xD58<bytes>

[<Literal>]
let private MinPreemptions = 2UL     // of each task's F# code, for a successful run

// User address space.
[<Literal>]
let private UserText = 0x4000000000UL
[<Literal>]
let private UserGuard = 0x4000012000UL
[<Literal>]
let private UserStackLow = 0x4000013000UL
[<Literal>]
let private UserStackTop = 0x4000017000UL
[<Literal>]
let private UserGrant = 0x4000019000UL
[<Literal>]
let private ManagedCode = ArmUserLayout.ImageBase + ArmUserLayout.HeaderBytes
[<Literal>]
let private ManagedWindow = 0x4000400000UL   // context page, heap, then the runtime stack
[<Literal>]
let private ManagedWindowBytes = 0x200000UL
[<Literal>]
let private ManagedHeap = 0x4000401000UL     // ends where the runtime stack starts
[<Literal>]
let private ManagedStackLow = 0x4000500000UL
[<Literal>]
let private ManagedStackTop = 0x4000600000UL
[<Literal>]
let private ContextCollections = -24<bytes>  // relative to the runtime context
[<Literal>]
let private UserSpsr = 0x340UL      // EL0t, D/A/F masked, I unmasked (GIC IRQ)
[<Literal>]
let private UserSpsrAppleFiq = 0x300UL // EL0t, D/A masked, I & F unmasked (Apple AIC FIQ timer)
[<Literal>]
let private SpsrFixed = 0x3003DFUL   // SS, IL, DAIF and mode: everything EL0 cannot change

// Expected traps: stages 0 and 1 are calls, 2-6 are data aborts.
[<Literal>]
let private FirstProbe = 2UL
[<Literal>]
let private AllStages = 7UL
[<Literal>]
let private SysTag = 1UL             // returns the caller's tag
[<Literal>]
let private SysSend = 2UL            // ticket, word
[<Literal>]
let private SysReceive = 3UL         // ticket; also returns the word in x1 and the sender's tag in x2
[<Literal>]
let private SysClose = 4UL           // ticket
[<Literal>]
let private SysExit = 5UL            // status; does not return
[<Literal>]
let private SysOutput = 6UL          // ticket, lowercase ASCII hex digit
[<Literal>]
let private SysQuery = 7UL           // returns the caller's F# preemption count
[<Literal>]
let private SysPublish = 8UL         // grant token, length
[<Literal>]
let private SysAcquire = 9UL         // grant token; also returns release token, sender's tag, length in x1-x3
[<Literal>]
let private SysRelease = 10UL        // release token
[<Literal>]
let private SysUnknown = 255UL       // the unsupported call of stage 1
[<Literal>]
let private Eio = 0xFFFFFFFFFFFFFFFBUL       // -5
[<Literal>]
let private Ebadf = 0xFFFFFFFFFFFFFFF7UL     // -9
[<Literal>]
let private Eagain = 0xFFFFFFFFFFFFFFF5UL    // -11: would block, never returned to a task
[<Literal>]
let private Einval = 0xFFFFFFFFFFFFFFEAUL    // -22
[<Literal>]
let private Epipe = 0xFFFFFFFFFFFFFFE0UL     // -32: end of stream
[<Literal>]
let private Edeadlk = 0xFFFFFFFFFFFFFFDDUL   // -35
[<Literal>]
let private Enosys = 0xFFFFFFFFFFFFFFDAUL    // -38
[<Literal>]
let private SvcEsr = 0x56000000UL    // EC 0x15, IL, svc #0
[<Literal>]
let private WritePermission = 0x9200004FUL   // EC 0x24, IL, WnR, level 3 permission fault
[<Literal>]
let private WriteTranslation = 0x92000047UL  // EC 0x24, IL, WnR, level 3 translation fault
[<Literal>]
let private ReadPermission = 0x9200000FUL    // EC 0x24, IL, level 3 permission fault; level 2 is 0E
[<Literal>]
let private ReadTranslation = 0x92000007UL   // EC 0x24, IL, level 3 translation fault
[<Literal>]
let private AccessSyndrome = 0x01FFC000UL    // ISV, SAS, SSE, SRT, SF, AR: describe the instruction only

// Distributor. Bits 1 and 4 have the same meaning in the DS=1 view and in the Non-secure view of a
// GIC with two security states, so one sequence serves both.
[<Literal>]
let private GICD_CTLR = 0x0000
[<Literal>]
let private CtlrGroups = 0x3UL       // both group enables
[<Literal>]
let private CtlrGroup1 = 0x2UL       // EnableGrp1 (DS=1) / EnableGrp1A (Non-secure)
[<Literal>]
let private CtlrAre = 0x10UL         // ARE (DS=1) / ARE_NS (Non-secure)
[<Literal>]
let private CtlrDs = 0x40UL          // single security state
[<Literal>]
let private CtlrRwp = 0x80000000UL   // register write pending

// Redistributor RD_base frame; the SGI/PPI frame follows it.
[<Literal>]
let private GICR_CTLR = 0x0000
[<Literal>]
let private GICR_TYPER = 0x0008
[<Literal>]
let private GICR_TYPER_HI = 0x000C   // Aff3.Aff2.Aff1.Aff0
[<Literal>]
let private GICR_WAKER = 0x0014
[<Literal>]
let private PIDR2 = 0xFFE8           // same offset in the distributor
[<Literal>]
let private RedistRwp = 0x8UL
[<Literal>]
let private TyperVlpis = 0x2UL
[<Literal>]
let private TyperLast = 0x10UL
[<Literal>]
let private ProcessorSleep = 0x2UL
[<Literal>]
let private ChildrenAsleep = 0x4UL
[<Literal>]
let private FrameBytes = 0x10000UL   // every GICv3 register frame is 64 KiB

// SGI/PPI frame: one bit per INTID 0-31 unless noted.
[<Literal>]
let private IGROUPR0 = 0x0080
[<Literal>]
let private ISENABLER0 = 0x0100
[<Literal>]
let private ICENABLER0 = 0x0180
[<Literal>]
let private ICPENDR0 = 0x0280
[<Literal>]
let private IPRIORITYR0 = 0x0400     // one byte per INTID
[<Literal>]
let private ICFGR1 = 0x0C04          // two bits per INTID 16-31; the upper one selects edge
[<Literal>]
let private TimerPriority = 0x80UL

// PL011.
[<Literal>]
let private UART_DR = 0x00
[<Literal>]
let private UART_FR = 0x18
[<Literal>]
let private UartBusy = 0x08UL
[<Literal>]
let private UartTxFull = 0x20UL

let private load (address: uint64) (offset: int<bytes>) : uint64 =
    uint64 (kRd64 (kptrOf (int64 address)) offset)

/// A 32-bit word, zero-extended.
let private load32 (address: uint64) (offset: int<bytes>) : uint64 =
    uint64 (kRd32 (kptrOf (int64 address)) offset) &&& 0xFFFFFFFFUL

let private store (address: uint64) (offset: int<bytes>) (value: uint64) : unit =
    kWr64 (kptrOf (int64 address)) offset (int64 value)

let private bump (address: uint64) (offset: int<bytes>) : unit =
    store address offset (load address offset + 1UL)

/// A 32-bit register, zero-extended.
let private rd32 (device: MmioBase) (reg: int) : uint64 =
    uint64 (mmioRd32 device reg) &&& 0xFFFFFFFFUL

let private wr32 (device: MmioBase) (reg: int) (value: uint64) : unit =
    mmioWr32 device reg (int value)

/// Wait, for a bounded number of reads, until the bits in `mask` clear.
let private waitClear (device: MmioBase) (reg: int) (mask: uint64) : bool =
    let mutable spins = MaxSpins
    while spins > 0 && (rd32 device reg &&& mask) <> 0UL do
        spins <- spins - 1
    spins > 0

let private put (uart: MmioBase) (c: byte) : bool =
    waitClear uart UART_FR UartTxFull
    && (mmioWr32 uart UART_DR (int c)
        true)

// ---- GIC -------------------------------------------------------------------------------------------

/// Whole 64 KiB frames, at least `minimum` bytes, that do not wrap.
let private validRegion (start: uint64) (size: uint64) (minimum: uint64) : bool =
    start <> 0UL
    && size >= minimum
    && ((start ||| size) &&& (FrameBytes - 1UL)) = 0UL
    && start <= 0xFFFFFFFFFFFFFFFFUL - size

let private disjoint (a: uint64) (aSize: uint64) (b: uint64) (bSize: uint64) : bool =
    a + aSize <= b || b + bSize <= a

let private validPpi (intid: uint64) : bool = intid >= 16UL && intid <= 31UL

/// PIDR2.ArchRev is 3 for GICv3 and 4 for GICv4.
let private isGicV3 (device: MmioBase) : bool =
    let revision = (rd32 device PIDR2 >>> 4) &&& 15UL
    revision = 3UL || revision = 4UL

/// MPIDR_EL1 keeps Aff3 in bits 39:32; GICR_TYPER packs the four fields together.
let private affinityOf (mpidr: uint64) : uint64 =
    (mpidr &&& 0xFFFFFFUL) ||| ((mpidr >>> 8) &&& 0xFF000000UL)

/// RD_base of the redistributor for `affinity`, or 0. Frames after the one marked Last may be
/// unmapped, so the walk never goes past it.
let private findRedist (start: uint64) (size: uint64) (affinity: uint64) : uint64 =
    let mutable offset = 0UL
    let mutable found = 0UL
    let mutable walking = true
    while walking do
        // Invariant: offset <= size.
        if size - offset < 2UL * FrameBytes then walking <- false
        else
            let redist = mmioOf (int64 (start + offset))
            if not (isGicV3 redist) then walking <- false
            else
                let typer = rd32 redist GICR_TYPER
                // Virtual LPI support adds two more frames per CPU.
                let stride = if (typer &&& TyperVlpis) <> 0UL then 4UL * FrameBytes else 2UL * FrameBytes
                if size - offset < stride then walking <- false
                elif rd32 redist GICR_TYPER_HI = affinity then
                    found <- start + offset
                    walking <- false
                elif (typer &&& TyperLast) <> 0UL then walking <- false
                else offset <- offset + stride
    found

/// Write GICD_CTLR, wait for it to take effect and check the group enables and ARE.
let private setDistCtlr (dist: MmioBase) (value: uint64) : bool =
    wr32 dist GICD_CTLR value
    waitClear dist GICD_CTLR CtlrRwp
    && (rd32 dist GICD_CTLR &&& (CtlrGroups ||| CtlrAre)) = (value &&& (CtlrGroups ||| CtlrAre))

let private distCtlrOther (dist: MmioBase) : uint64 =
    rd32 dist GICD_CTLR &&& ~~~(CtlrRwp ||| CtlrGroups)

/// ARE may only change while both groups are disabled. ARE can also be fixed at one, so the disable
/// step keeps whatever value it has.
let private routeByAffinity (dist: MmioBase) : bool =
    setDistCtlr dist (distCtlrOther dist)
    && setDistCtlr dist (distCtlrOther dist ||| CtlrAre)

let private wakeRedist (redist: MmioBase) : bool =
    wr32 redist GICR_WAKER (rd32 redist GICR_WAKER &&& ~~~ProcessorSleep)
    waitClear redist GICR_WAKER ChildrenAsleep

/// Group 1, level sensitive, priority 0x80, not pending, enabled. Other INTIDs are unchanged: the
/// set/clear registers ignore zero bits and the rest are read-modify-write.
let private enablePpi (redist: MmioBase) (sgi: MmioBase) (ppi: uint64) (singleState: bool) : bool =
    let bit = 1UL <<< int ppi
    let priorityReg = IPRIORITYR0 + int (ppi &&& ~~~3UL)
    let priorityShift = int (ppi &&& 3UL) * 8
    let edge = 2UL <<< (int (ppi - 16UL) * 2)
    // The trigger mode may only change while the interrupt is disabled.
    wr32 sgi ICENABLER0 bit
    if not (waitClear redist GICR_CTLR RedistRwp) then false
    else
        wr32 sgi IGROUPR0 (rd32 sgi IGROUPR0 ||| bit)
        let others = rd32 sgi priorityReg &&& ~~~(0xFFUL <<< priorityShift)
        wr32 sgi priorityReg (others ||| (TimerPriority <<< priorityShift))
        wr32 sgi ICFGR1 (rd32 sgi ICFGR1 &&& ~~~edge)
        wr32 sgi ICPENDR0 bit
        wr32 sgi ISENABLER0 bit
        // With two security states IGROUPR0 reads as zero here, and a Secure PPI ignores the enable.
        (not singleState || (rd32 sgi IGROUPR0 &&& bit) <> 0UL)
        && ((rd32 sgi priorityReg >>> priorityShift) &&& 0xFFUL) = TimerPriority
        && (rd32 sgi ICFGR1 &&& edge) = 0UL
        && (rd32 sgi ISENABLER0 &&& bit) <> 0UL

/// The distributor's group enable comes last, so a failure leaves nothing forwarded.
let private gicSetup (distBase: uint64) (redistBase: uint64) (redistSize: uint64) (ppi: uint64) (affinity: uint64) : bool =
    let dist = mmioOf (int64 distBase)
    if not (isGicV3 dist) then false
    else
        let rdBase = findRedist redistBase redistSize affinity
        if rdBase = 0UL then false
        else
            let redist = mmioOf (int64 rdBase)
            let sgi = mmioOf (int64 (rdBase + FrameBytes))
            routeByAffinity dist
            && wakeRedist redist
            && enablePpi redist sgi ppi ((rd32 dist GICD_CTLR &&& CtlrDs) <> 0UL)
            && setDistCtlr dist (distCtlrOther dist ||| CtlrAre ||| CtlrGroup1)

/// A zero TimerId makes arm_irq_tick reject every interrupt until initialization succeeds.
let private resetState (state: uint64) : unit =
    let mutable offset = 0UL
    while offset < StateBytes do
        store (state + offset) Ticks 0UL
        offset <- offset + 8UL

let private validState (state: uint64) : bool = state > BootState && (state &&& 7UL) = 0UL

let private validPage (page: uint64) : bool = page <> 0UL && (page &&& 7UL) = 0UL

/// A launch and its reap must alternate. Both authorities persist across address-space reuse.
let private nextEpoch (boot: uint64) (epoch: uint64) : bool =
    epoch >= 1UL && epoch <= 0x7FFFUL && load boot ReapedEpoch = epoch - 1UL

let private sameGeneration (boot: uint64) (endpoint: uint64) (generation: uint64) : bool =
    ArmEndpoint.generation endpoint = generation && ArmGrant.generation boot = generation

let private retired (boot: uint64) (endpoint: uint64) : bool =
    ArmEndpoint.isRetired endpoint && ArmGrant.isRetired boot

/// Check the proposed generation before the supervisor publishes it, and again before minting rights.
let canLaunch (boot: uint64) (endpoint: uint64) (epoch: uint64) : bool =
    validPage boot && validPage endpoint && nextEpoch boot epoch
    && sameGeneration boot endpoint (epoch - 1UL)
    && (epoch = 1UL || retired boot endpoint)

/// Called on the bootstrap stack after arm_interrupt has disabled the timer and restored TTBR0.
/// Never discard a blocked continuation or an uncommitted grant mapping. Even a failed run can
/// be reaped safely once both exits and revocations have completed.
let reap (boot: uint64) : uint64 =
    if not (validPage boot) then 0UL
    else
        let endpoint = load boot BootEndpoint
        let epoch = load boot Epoch
        if not (nextEpoch boot epoch
                && load boot RunState = Exited && load (boot + 8UL) RunState = Exited
                && load boot GrantRequested = OwnerNone && load boot GrantActive = OwnerNone
                && load boot GrantRetired = 1UL && sameGeneration boot endpoint epoch
                && retired boot endpoint) then 0UL
        else
            resetState (boot + BootState)
            let mutable slot = boot
            while slot <= boot + 8UL do
                store slot PreviousLane (load slot IssuedLane)
                store slot PreviousGrant (load slot IssuedGrant)
                slot <- slot + 8UL
            store boot ReapedEpoch epoch
            1UL

/// Tickets are bound to the task they were issued to, so holding one is not enough to use it.
let private grantTickets (boot: uint64) (endpoint: uint64) (task: uint64) : unit =
    let slot = boot + task * 8UL
    let page = load slot BootPrivate
    let tag = task + 1UL
    let lane = ArmEndpoint.ticket endpoint tag 0UL
    let grant = ArmGrant.ticket boot tag
    store slot IssuedLane lane
    store slot IssuedGrant grant
    store slot ReportedDenials 0UL
    store slot ObservedDenials 0UL
    store page PrivateLane0 lane
    store page PrivateLane1 (ArmEndpoint.ticket endpoint tag 1UL)
    store page PrivateOutput (ArmEndpoint.ticket endpoint 2UL 2UL)
    store page PrivateForeign (ArmEndpoint.ticket endpoint (3UL - tag) 0UL)
    store page PrivateGrant grant
    store page PrivateGrantForeign (ArmGrant.ticket boot (3UL - tag))
    store page PrivateClientValue (if task = 0UL then load boot BootClientValue else 0UL)

/// Ask the assembly for the mapping that the grant's current state requires.
let private requestOwner (boot: uint64) : unit =
    let owner = ArmGrant.owner boot
    store boot GrantRequested owner
    if owner = OwnerNone then store boot GrantRetired 1UL

let private clearFields (boot: uint64) (first: uint64) (last: uint64) : unit =
    let mutable offset = first
    while offset < last do
        store (boot + offset) 0<bytes> 0UL
        offset <- offset + 8UL

/// Both roles must have executable bounds, or neither may have a managed runtime.
let private validActivation (boot: uint64) : bool =
    let text = load boot ManagedTextBytes
    let code = load boot ManagedCodeBytes
    let peerText = load (boot + ImageStride) ManagedTextBytes
    let peerCode = load (boot + ImageStride) ManagedCodeBytes
    let window0 = load boot ManagedWindows
    let window1 = load (boot + 8UL) ManagedWindows
    (text ||| code ||| peerText ||| peerCode ||| window0 ||| window1) = 0UL
    || (ArmUserLayout.validSizes text code
        && ArmUserLayout.validSizes peerText peerCode
        && window0 <> 0UL
        && window1 <> 0UL
        && window0 <> window1
        && ((window0 ||| window1) &&& 0xFFFUL) = 0UL)

let private managedActive (boot: uint64) : bool = load boot ManagedTextBytes <> 0UL

/// The base for the Managed* record offsets of `task`.
let private managedRecord (boot: uint64) (task: uint64) : uint64 = boot + task * ManagedRecordStride

/// The base for the Call* record offsets of `task`.
let private callRecord (boot: uint64) (task: uint64) : uint64 = boot + task * CallRecordStride

let private launchArea (boot: uint64) (task: uint64) : uint64 =
    load (boot + task * 8UL) BootPrivate + LaunchArea

/// Clear the task's evidence and give its managed program a fresh boot info, without kernel addresses.
let private prepareManaged (boot: uint64) (task: uint64) : unit =
    let launch = launchArea boot task
    clearFields (managedRecord boot task) ManagedRecordStart ManagedRecordEnd
    clearFields (callRecord boot task) CallRecordStart CallRecordEnd
    clearFields launch 0UL LaunchAreaBytes
    store launch LaunchTag (task + 1UL)
    store launch LaunchSeed (if task = 0UL then load32 boot BootClientArg else load boot BootRamBytes)
    store launch LaunchEpoch (load boot Epoch)
    store launch LaunchPreviousLane (load (boot + task * 8UL) PreviousLane)
    store launch LaunchPreviousGrant (load (boot + task * 8UL) PreviousGrant)
    store launch LaunchWindow ManagedWindow
    store launch LaunchWindowBytes ManagedWindowBytes

/// 1: both tasks are runnable, the endpoints are open, task 0 owns the grant page and the tickets and any
/// managed boot info are in the private pages. 0: failure.
let initIpc (state: uint64) : uint64 =
    if not (validState state) then 0UL
    else
        let boot = state - BootState
        let endpoint = load boot BootEndpoint
        if not (validPage (load boot BootPrivate)
                && validPage (load (boot + 8UL) BootPrivate)
                && validActivation boot
                && canLaunch boot endpoint (load boot Epoch)) then 0UL
        else
            // Do not disturb a live run on a duplicate start. Only the new assembly entry
            // may supply frame pointers, labels and bootstrap SP after initialization.
            resetState state
            clearFields boot IpcStart IpcEnd
            clearFields boot GrantStart GrantEnd
            clearFields boot 0xD48UL 0xD60UL
            if ArmEndpoint.init endpoint <> 1UL then 0UL
            elif ArmGrant.init boot <> 1UL then 0UL
            else
                requestOwner boot
                grantTickets boot endpoint 0UL
                grantTickets boot endpoint 1UL
                if managedActive boot then
                    prepareManaged boot 0UL
                    prepareManaged boot 1UL
                1UL

/// 1: GICv3 timer PPI enabled; 2: Apple AIC FIQ timer enabled (skip GICv3 icc_* sysregs); 0: failure.
[<NoAllocSysV("arm_gic_init")>]
let gicInit (dtb: uint64) (state: uint64) (mpidr: uint64) (cntfrq: uint64) : uint64 =
    if not (validState state) then 0UL
    else
        let quantum = cntfrq / 250UL    // 4000 us, as in os/proc.fs
        let irqKind = ArmFdtRanges.detectIrqChipKind dtb DtbLimit
        if irqKind = ArmFdtRanges.IrqAppleAic then
            if quantum <> 0UL
               && cntfrq <= 0xFFFFFFFFUL
               && initIpc state = 1UL
               && ArmAppleSoc.aicInitAny dtb then
                store state TimerId 30UL
                store state Quantum quantum
                2UL
            else 0UL
        else
            let distBase = ArmPlatform.gicDistBase dtb DtbLimit
            let distSize = ArmPlatform.gicDistSize dtb DtbLimit
            let redistBase = ArmPlatform.gicRedistBase dtb DtbLimit
            let redistSize = ArmPlatform.gicRedistSize dtb DtbLimit
            let ppi = ArmPlatform.timerIrq dtb DtbLimit
            if validRegion distBase distSize FrameBytes
               && validRegion redistBase redistSize (2UL * FrameBytes)
               && disjoint distBase distSize redistBase redistSize
               && validPpi ppi
               && quantum <> 0UL
               && cntfrq <= 0xFFFFFFFFUL    // CNTFRQ_EL0 has 32 significant bits
               && initIpc state = 1UL       // before the GIC, so a failure leaves nothing forwarded
               && gicSetup distBase redistBase redistSize ppi (affinityOf mpidr) then
                store state TimerId ppi
                store state Quantum quantum
                1UL
            else 0UL

// ---- scheduler ---------------------------------------------------------------------------------------

let private runState (state: uint64) (task: uint64) : uint64 =
    load (state - BootState + task * 8UL) RunState

let private setRunState (state: uint64) (task: uint64) (value: uint64) : unit =
    store (state - BootState + task * 8UL) RunState value

/// The run is not over and Current, bounded before it selects a slot, is a runnable task.
let private validSchedule (state: uint64) : bool =
    let current = load state Current
    current <= 1UL
    && runState state current = Runnable
    && runState state (current ^^^ 1UL) <= Acquiring
    && load state Result = 0UL

let private validTimer (state: uint64) (intid: uint64) : bool =
    validPpi intid && intid = load state TimerId

let private validFramePtr (frame: uint64) : bool =
    frame <> 0UL
    && (frame &&& 15UL) = 0UL
    && frame <= 0xFFFFFFFFFFFFFFFFUL - FrameSize

/// An instruction address inside the user code, not the padding that fills its last page.
let private validUserPc (state: uint64) (pc: uint64) : bool =
    let labels = load state UserLabels
    labels <> 0UL
    && (pc &&& 3UL) = 0UL
    && pc >= UserText
    && pc - UserText < load labels LabelEnd - load labels LabelEntry

let private validUserSp (sp: uint64) : bool =
    (sp &&& 15UL) = 0UL && sp >= UserStackLow && sp <= UserStackTop

/// An instruction address inside the managed text: not its launch addresses, not its padding. Always false
/// when there is no managed code.
let private validManagedPc (boot: uint64) (task: uint64) (pc: uint64) : bool =
    (pc &&& 3UL) = 0UL
    && pc >= ManagedCode
    && pc - ArmUserLayout.ImageBase < load (boot + task * ImageStride) ManagedTextBytes

let private validManagedSp (sp: uint64) : bool =
    (sp &&& 15UL) = 0UL && sp >= ManagedStackLow && sp <= ManagedStackTop

/// An instruction address inside the compiled managed F#, not the runtime that follows it.
let private inManagedFsharp (boot: uint64) (task: uint64) (pc: uint64) : bool =
    (pc &&& 3UL) = 0UL
    && pc >= ManagedCode
    && pc - ManagedCode < load (boot + task * ImageStride) ManagedCodeBytes

/// The frame is on the runtime stack and x22 is the heap base, from which compiled code derives its context.
let private onRuntime (frame: uint64) : bool =
    validManagedSp (load frame FrameSpEl0) && load frame FrameX22 = ManagedHeap

let private inCallRange (state: uint64) (pc: uint64) : bool =
    let labels = load state UserLabels
    let entry = load labels LabelEntry
    let offset = pc - UserText
    offset >= load labels LabelCallRange - entry && offset < load labels LabelCallRangeEnd - entry

/// The frame's PC and stack belong together. Managed code starts on the original stack. The only original
/// code that runs on the runtime's is the shim, and only when called from compiled managed F#.
let private validPcSp (state: uint64) (frame: uint64) (task: uint64) : bool =
    let boot = state - BootState
    let pc = load frame FrameElr
    let sp = load frame FrameSpEl0
    if validUserPc state pc then
        if managedActive boot && inCallRange state pc then
            onRuntime frame && inManagedFsharp boot task (load frame FrameX30)
        else validUserSp sp
    else
        load state UserLabels <> 0UL
        && validManagedPc boot task pc
        && (validUserSp sp || validManagedSp sp)

/// Per-thread TPIDR_EL0 check: EL0 may hold any arbitrary 64-bit TLS/TEB value, except it must
/// never carry the peer task's kernel-assigned TLS/TEB base (no cross-task TLS leak).
let private validTpidr (frame: uint64) (task: uint64) : bool =
    let tp = load frame FrameTpidr
    let peerTag = (task ^^^ 1UL) + 1UL
    let peerInitTp = 0x4000011300UL + (peerTag <<< 8)
    let peerLiveTp = peerInitTp + (peerTag <<< 4)
    tp <> peerInitTp && tp <> peerLiveTp

let private recordTpidr (state: uint64) (frame: uint64) (task: uint64) : unit =
    let tp = load frame FrameTpidr
    if tp <> 0UL then
        let boot = state - BootState
        store (boot + task * 8UL) HalTpidrTask tp
        bump boot HalTpidrChecks

/// `frame` is an EL0 context of `task` in its own address space. Every exception from EL0 starts at the
/// top of the task's kernel stack, so each task has one fixed frame address.
let private validContext (state: uint64) (frame: uint64) (task: uint64) : bool =
    let slot = state + task * 8UL
    let expectedSpsr =
        if load (state - BootState) 0xD10<bytes> = ArmFdtRanges.IrqAppleAic then UserSpsrAppleFiq
        else UserSpsr
    validFramePtr frame
    && frame = load slot Frame0
    && validPcSp state frame task
    && (load frame FrameSpsr &&& SpsrFixed) = expectedSpsr
    && load frame FrameQ31 = task + 1UL
    && validTpidr frame task
    && load frame FrameTtbr0 = load (slot - BootState) BootTtbr0

let private validNext (state: uint64) (frame: uint64) (task: uint64) : bool =
    let next = load (state + task * 8UL) Frame0
    validFramePtr next
    && disjoint frame FrameSize next FrameSize
    && validContext state next task

/// The private page carries the task's tag. Task 1 counts in twos, so its progress must also be even.
let private validPrivate (state: uint64) (task: uint64) : bool =
    let page = load (state - BootState + task * 8UL) BootPrivate
    validPage page
    && load page PrivateTag = task + 1UL
    && (task = 0UL || (load page PrivateProgress &&& 1UL) = 0UL)

/// The runtime context of a managed window mapped at `window`.
let private managedContext (window: uint64) : uint64 = window + 4096UL - uint64 Addr.rtCtxBytes

/// The runtime's own collection count, read through the kernel's mapping of the task's window.
let private managedCollections (boot: uint64) (task: uint64) : uint64 =
    let physical = load (boot + task * 8UL) ManagedWindows
    let window = uint64 (Addr.kvaOfPaddr (Addr.paddrOf (int64 physical)))
    load (managedContext window) ContextCollections

/// `phase`, the task's claim, is the one due and agrees with the runtime: 1 until the first sample after the
/// collection, 2 only once there is a sample from before it.
let private validPhase (boot: uint64) (task: uint64) (phase: uint64) : bool =
    let record = managedRecord boot task
    if phase = 1UL then load (record + 8UL) ManagedSamples = 0UL && managedCollections boot task = 0UL
    else phase = 2UL && load record ManagedSamples <> 0UL && managedCollections boot task = 1UL

/// Both tasks have a sample from after their collections.
let private bothCollected (boot: uint64) : bool =
    load (managedRecord boot 0UL + 8UL) ManagedSamples <> 0UL
    && load (managedRecord boot 1UL + 8UL) ManagedSamples <> 0UL

/// Let both tasks start their workloads.
let private publishRendezvous (boot: uint64) : unit =
    if bothCollected boot then
        store (launchArea boot 0UL) LaunchRendezvous 1UL
        store (launchArea boot 1UL) LaunchRendezvous 1UL

let private reportsContext (boot: uint64) (task: uint64) : bool =
    load (launchArea boot task) LaunchReport = managedContext ManagedWindow

/// `task` has seen the rendezvous and is in its workload. The kernel's own samples and the runtime's count
/// must agree, because the task can write its whole launch area.
let private inWorkload (boot: uint64) (task: uint64) : bool =
    let launch = launchArea boot task
    load launch LaunchPhase = 3UL
    && load launch LaunchRendezvous = 1UL
    && bothCollected boot
    && managedCollections boot task = 1UL
    && reportsContext boot task

/// Count a preemption of F# code that made progress since the last one: of managed F# in its workload, or of
/// the noalloc F# when there is no managed code. This is evidence only: progress is the task's own claim and
/// does not affect scheduling. It counts without a switch too, as a blocked peer may be waiting for it.
let private sampleProgress (state: uint64) (frame: uint64) (task: uint64) : unit =
    let slot = state + task * 8UL
    let boot = state - BootState
    let pc = load frame FrameElr
    let progress = load (load (slot - BootState) BootPrivate) PrivateProgress
    let working =
        if managedActive boot then inManagedFsharp boot task pc && onRuntime frame && inWorkload boot task
        else inCallRange state pc
    if working && progress > load slot Progress0 then
        store slot Progress0 progress
        bump (slot - BootState) Preemptions

/// Count a switch away from compiled managed F# whose heartbeat advanced since the last one. The task must
/// report the context that belongs to its saved x22.
/// The caller has validated the frame. Like sampleProgress this is evidence only and does not affect scheduling.
let private sampleManaged (state: uint64) (frame: uint64) (task: uint64) : unit =
    let boot = state - BootState
    let record = managedRecord boot task
    let launch = launchArea boot task
    let pc = load frame FrameElr
    let heartbeat = load32 launch LaunchHeartbeat
    let phase = load launch LaunchPhase
    if inManagedFsharp boot task pc
       && onRuntime frame
       && reportsContext boot task
       && heartbeat > load record ManagedHeartbeats
       && heartbeat > load (record + 8UL) ManagedHeartbeats
       && validPhase boot task phase then
        let pair = record + (phase - 1UL) * 8UL
        bump pair ManagedSamples
        store pair ManagedHeartbeats heartbeat
        store pair ManagedElrs pc
        store pair ManagedSps (load frame FrameSpEl0)
        store pair ManagedX22s (load frame FrameX22)
        store launch LaunchPreemptions (load record ManagedSamples + load (record + 8UL) ManagedSamples)
        publishRendezvous boot

/// Keep the exiting task's own report next to the kernel's evidence.
let private copyReport (boot: uint64) (task: uint64) : unit =
    let record = managedRecord boot task
    let launch = launchArea boot task
    let mutable offset = 0UL
    while offset < LaunchReportBytes do
        store (record + offset) ManagedReport (load (launch + offset) LaunchReport)
        offset <- offset + 8UL
    store (callRecord boot task) CallHash (load launch LaunchHash)
    store (boot + task * 8UL) ReportedDenials (load launch LaunchDenials)

let private inManagedHeap (address: uint64) : bool = address >= ManagedHeap && address < ManagedStackLow

/// The task was preempted in managed code before and after one collection, which moved its graph, and kept
/// its heap base and context: every sample already required the same ones. It then made system calls from
/// managed code, each checked before it was recorded, and its graph still had the same hash when it exited.
/// Trivially true without managed code.
let private managedProven (boot: uint64) (task: uint64) : bool =
    let record = managedRecord boot task
    let calls = callRecord boot task
    let before = load record ManagedGraphBefore
    let after = load record ManagedGraphAfter
    let result = load record ManagedResult
    let slot = boot + task * 8UL
    let expected = if load boot Epoch = 1UL then 0UL else 3UL
    not (managedActive boot)
    || (load record ManagedSamples <> 0UL
        && load (record + 8UL) ManagedSamples <> 0UL
        && load record ManagedReport = managedContext ManagedWindow
        && inManagedHeap before
        && inManagedHeap after
        && before <> after
        && load record ManagedDelta = 1UL
        && result <> 0UL
        && result <= 0xFFFFFFFFUL
        && load calls CallCount <> 0UL
        && load calls CallHash = result
        && load slot ReportedDenials = expected
        && load slot ObservedDenials = expected)

/// The task exited with status 0 after F# progress under preemption, both startup calls, all five probes and
/// any managed run.
let private proven (state: uint64) (task: uint64) : bool =
    let slot = state + task * 8UL
    managedProven (state - BootState) task
    && load slot Progress0 <> 0UL
    && load slot Calls = 1UL
    && load (slot + 16UL) Calls = 1UL
    && load slot Stage = AllStages
    && runState state task = Exited
    && load (slot - BootState) ExitStatus = 0UL
    && load (slot - BootState) Preemptions >= MinPreemptions

/// Make `task` current. The caller has already validated its frame.
let private switchTo (state: uint64) (task: uint64) : uint64 =
    store state Current task
    load (state + task * 8UL) Frame0

/// The frame to resume, which is the interrupted one if no other task is runnable, or 0 on failure.
[<NoAllocSysV("arm_irq_tick")>]
let irqTick (state: uint64) (framePtr: uint64) (intid: uint64) : uint64 =
    if not (validState state) then 0UL
    else
        let current = load state Current
        let other = current ^^^ 1UL
        if not (validSchedule state
                && validTimer state intid
                && validContext state framePtr current
                && validPrivate state current
                && (runState state other <> Runnable || validNext state framePtr other)) then
            store state Result 0UL
            0UL
        else
            bump state Ticks
            recordTpidr state framePtr current
            sampleProgress state framePtr current
            if runState state other = Runnable then
                sampleManaged state framePtr current
                bump state Switches
                switchTo state other
            else framePtr

// ---- blocking IPC --------------------------------------------------------------------------------------

// The vectors keep DAIF masked and only the boot CPU schedules, so each handler runs to completion
// before any other operation on the endpoints.

let private deny (state: uint64) (counter: int<bytes>) : unit =
    bump (state - BootState) Denials
    bump (state - BootState) counter

/// `ticket` is the receiver's ticket for `lane`, and the sender's own ticket for it is closed.
let private closedLane (endpoint: uint64) (ticket: uint64) (lane: uint64) : bool =
    ticket = ArmEndpoint.ticket endpoint 2UL lane && ArmEndpoint.ticket endpoint 1UL lane = 0UL

/// After a successful receive with `ticket`: record its lane if task 0 closed it explicitly, not by exiting.
let private recordClosedReceive (state: uint64) (endpoint: uint64) (ticket: uint64) : unit =
    if runState state 0UL <> Exited then
        let boot = state - BootState
        if closedLane endpoint ticket 0UL then
            store boot ClosedReceives (load boot ClosedReceives ||| 1UL)
        elif closedLane endpoint ticket 1UL then
            store boot ClosedReceives (load boot ClosedReceives ||| 2UL)

/// Try the send or receive whose arguments are in the task's kernel frame. Only a successful receive
/// changes the frame, so an operation that would block can be tried again.
let private tryTransfer (state: uint64) (frame: uint64) (task: uint64) (kind: uint64) : uint64 =
    let endpoint = load (state - BootState) BootEndpoint
    let ticket = load frame FrameX0
    if kind = Sending then ArmEndpoint.send endpoint (task + 1UL) ticket (load frame FrameX1)
    else
        // ArmEndpoint takes physical addresses; the endpoint page already is one.
        let result = ArmEndpoint.receive endpoint (task + 1UL) ticket (uint64 (Addr.paddrOfKva (Addr.kptrOf (int64 frame))))
        // `ticket` was loaded before the receive replaced x0.
        if result = 0UL then recordClosedReceive state endpoint ticket
        result

/// Return `result` to the task and count it. Called once per operation.
let private completeTransfer (state: uint64) (frame: uint64) (kind: uint64) (result: uint64) : unit =
    let boot = state - BootState
    store frame FrameX0 result
    if result = 0UL then
        if kind = Sending then bump boot Sends
        else bump boot Receives
    elif result = Ebadf then
        if kind = Sending then deny state DeniedSends
        else deny state DeniedReceives
    elif result = Epipe then bump boot Eofs

/// After `task` changed an endpoint, retry the other task's blocked operation. It becomes runnable only
/// if the operation completes. The caller has already validated its frame.
let private wakePeer (state: uint64) (task: uint64) : unit =
    let peer = task ^^^ 1UL
    let kind = runState state peer
    if kind = Sending || kind = Receiving then
        let frame = load (state + peer * 8UL) Frame0
        let result = tryTransfer state frame peer kind
        if result <> Eagain then
            completeTransfer state frame kind result
            setRunState state peer Runnable
            bump (state - BootState) Wakes

/// Leave the running task for the runnable `task`, outside the timer.
let private syncSwitch (state: uint64) (task: uint64) : uint64 =
    bump (state - BootState) SyncSwitches
    switchTo state task

/// Send or receive, blocking if necessary. Returns what userSync returns.
let private transferCall (state: uint64) (frame: uint64) (task: uint64) (kind: uint64) : uint64 =
    let mutable result = tryTransfer state frame task kind
    if result = Eagain then
        // Publish the blocked state, then check again before giving up the CPU.
        setRunState state task kind
        result <- tryTransfer state frame task kind
    let peer = task ^^^ 1UL
    if result = Eagain && runState state peer = Runnable then
        if kind = Sending then bump (state - BootState) SendBlocks
        else bump (state - BootState) ReceiveBlocks
        syncSwitch state peer
    else
        setRunState state task Runnable
        // With no runnable peer nothing could ever complete the operation.
        completeTransfer state frame kind (if result = Eagain then Edeadlk else result)
        if result = 0UL then wakePeer state task
        1UL

let private closeCall (state: uint64) (frame: uint64) (task: uint64) : unit =
    let result = ArmEndpoint.close (load (state - BootState) BootEndpoint) (task + 1UL) (load frame FrameX0)
    store frame FrameX0 result
    if result = 0UL then
        bump (state - BootState) Closes
        wakePeer state task
    elif result = Ebadf then deny state DeniedCloses

// ---- page grant ----------------------------------------------------------------------------------------

/// Only a successful acquire changes the frame (x1-x3), so one that would block can be tried again.
let private tryAcquire (boot: uint64) (frame: uint64) (task: uint64) : uint64 =
    ArmGrant.acquire boot (task + 1UL) (load frame FrameX0) frame

/// Return `result` to the task, count it and update the mapping. Called once per operation.
let private completeGrant (boot: uint64) (frame: uint64) (result: uint64) (successes: int<bytes>) (denials: int<bytes>) : unit =
    store frame FrameX0 result
    if result = 0UL then
        bump boot successes
        requestOwner boot
    elif result = Ebadf then bump boot denials

/// After `task` published or exited, retry the other task's blocked acquire. The caller has already
/// validated its frame.
let private wakeAcquirer (state: uint64) (task: uint64) : unit =
    let peer = task ^^^ 1UL
    if runState state peer = Acquiring then
        let boot = state - BootState
        let frame = load (state + peer * 8UL) Frame0
        let result = tryAcquire boot frame peer
        if result <> Eagain then
            completeGrant boot frame result GrantAcquires DeniedAcquires
            setRunState state peer Runnable
            bump boot GrantWakes

let private publishCall (state: uint64) (frame: uint64) (task: uint64) : unit =
    let boot = state - BootState
    let result = ArmGrant.publish boot (task + 1UL) (load frame FrameX0) (load frame FrameX1)
    completeGrant boot frame result GrantPublishes DeniedPublishes
    if result = 0UL then wakeAcquirer state task

/// Acquire, blocking if necessary as transferCall does. Returns what userSync returns.
let private acquireCall (state: uint64) (frame: uint64) (task: uint64) : uint64 =
    let boot = state - BootState
    let mutable result = tryAcquire boot frame task
    if result = Eagain then
        setRunState state task Acquiring
        result <- tryAcquire boot frame task
    let peer = task ^^^ 1UL
    if result = Eagain && runState state peer = Runnable then
        bump boot GrantBlocks
        syncSwitch state peer
    else
        setRunState state task Runnable
        completeGrant boot frame (if result = Eagain then Edeadlk else result) GrantAcquires DeniedAcquires
        1UL

let private releaseCall (state: uint64) (frame: uint64) (task: uint64) : unit =
    let boot = state - BootState
    let result = ArmGrant.release boot (task + 1UL) (load frame FrameX0)
    completeGrant boot frame result GrantReleases DeniedReleases

// ---- exit and output -----------------------------------------------------------------------------------

/// Returns what userSync returns: the other task's frame, or 2 when no task can run.
let private exitCall (state: uint64) (frame: uint64) (task: uint64) : uint64 =
    let boot = state - BootState
    let peer = task ^^^ 1UL
    if managedActive boot then copyReport boot task
    store (boot + task * 8UL) ExitStatus (load frame FrameX0)
    setRunState state task Exited
    // Both must run, even if the first fails.
    let endpointResult = ArmEndpoint.terminate (load boot BootEndpoint) (task + 1UL)
    let grantResult = ArmGrant.terminate boot (task + 1UL)
    let terminated = endpointResult = 0UL && grantResult = 0UL
    requestOwner boot
    wakePeer state task
    wakeAcquirer state task
    if terminated && runState state peer = Runnable then syncSwitch state peer
    else
        let success = terminated && proven state task && proven state peer
        store state Result (if success then load state Ticks else 0UL)
        2UL

let private recordDigit (boot: uint64) (value: int<bytes>) (count: int<bytes>) (digit: uint64) : unit =
    store boot value ((load boot value <<< 4) ||| digit)
    bump boot count

/// Write one hex digit to the UART for the holder of the output ticket. Digits written while the service
/// holds the grant are recorded separately.
let private outputCall (state: uint64) (frame: uint64) (task: uint64) : uint64 =
    let boot = state - BootState
    let c = load frame FrameX1
    let uart = load boot BootUart
    let decimal = c >= 48UL && c <= 57UL
    let conKind =
        let k = load boot 0xD00<bytes>
        if k <> 0UL then k else ArmFdtRanges.ConsolePl011
    if ArmEndpoint.authorize (load boot BootEndpoint) (task + 1UL) (load frame FrameX0) <> 0UL then
        deny state DeniedOutputs
        Ebadf
    elif not (decimal || (c >= 97UL && c <= 102UL)) then Einval
    elif uart = 0UL || (uart &&& 0xFFFUL) <> 0UL then Eio
    elif not (ArmHal.consolePutByte conKind uart (byte c)) then Eio
    else
        let digit = if decimal then c - 48UL else c - 87UL
        if ArmGrant.owner boot = OwnerService then recordDigit boot GrantDigest GrantDigits digit
        else recordDigit boot OutputValue OutputDigits digit
        0UL

// ---- synchronous exceptions from EL0 -------------------------------------------------------------------

/// The saved ELR is `past` bytes after the instruction at entry `index` of the label group `first`.
let private atLabel (state: uint64) (frame: uint64) (first: int<bytes>) (index: uint64) (past: uint64) : bool =
    let labels = load state UserLabels
    let offset = load (labels + index * 8UL) first - load labels LabelEntry
    load frame FrameElr = UserText + offset + past

/// The saved ELR is `past` bytes after the instruction expected to trap at `stage` (0-6).
let private atTrap (state: uint64) (frame: uint64) (stage: uint64) (past: uint64) : bool =
    atLabel state frame LabelTraps stage past

/// The tag call and every unknown one get an answer, but only the expected call, at its own instruction,
/// counts as evidence.
let private basicCall (state: uint64) (frame: uint64) (task: uint64) : unit =
    let slot = state + task * 8UL
    let known = load frame FrameX8 = SysTag
    let stage = if known then 0UL else 1UL
    store frame FrameX0 (if known then task + 1UL else Enosys)
    // ELR already points past the svc.
    if load slot Stage = stage && atTrap state frame stage 4UL then
        let counter = slot + stage * 16UL
        store counter Calls (load counter Calls + 1UL)
        store slot Stage (stage + 1UL)

/// The saved ELR is just past the shim's svc.
let private atIpc (state: uint64) (frame: uint64) : bool = atLabel state frame LabelIpc 0UL 4UL

/// With managed code, each task makes its two startup calls, once and in order, and then only calls from its
/// workload through the shim. validContext has already checked the stack, and x22 and x30 inside the shim.
let private validCall (state: uint64) (frame: uint64) (task: uint64) : bool =
    let boot = state - BootState
    let number = load frame FrameX8
    let stage = load (state + task * 8UL) Stage
    if not (managedActive boot) then true
    elif stage = 0UL then number = SysTag && atTrap state frame 0UL 4UL
    elif stage = 1UL then number = SysUnknown && atTrap state frame 1UL 4UL
    else
        stage = AllStages
        && atIpc state frame
        && inCallRange state (load frame FrameElr)
        && inWorkload boot task

/// Record a call that validCall accepted from managed F#. Queries update the registers but not the count: how
/// many a task makes depends on timing, and the count must be deterministic.
let private recordCall (boot: uint64) (frame: uint64) (task: uint64) : unit =
    let record = callRecord boot task
    if load frame FrameX8 <> SysQuery then bump record CallCount
    store record CallReturn (load frame FrameX30)
    store record CallSp (load frame FrameSpEl0)
    store record CallX22 (load frame FrameX22)
    store record CallElr (load frame FrameElr)

/// Perform a call whose frames have been checked. Returns what userSync returns, but never 0.
let private dispatchCall (state: uint64) (frame: uint64) (task: uint64) (number: uint64) : uint64 =
    if number = SysSend then transferCall state frame task Sending
    elif number = SysReceive then transferCall state frame task Receiving
    elif number = SysExit then exitCall state frame task
    elif number = SysAcquire then acquireCall state frame task
    else
        if number = SysClose then closeCall state frame task
        elif number = SysPublish then publishCall state frame task
        elif number = SysRelease then releaseCall state frame task
        elif number = SysOutput then store frame FrameX0 (outputCall state frame task)
        elif number = SysQuery then
            store frame FrameX0 (load (state - BootState + task * 8UL) Preemptions)
        else basicCall state frame task
        1UL

/// Only EBADF on the task's own previous right, used in its original role, proves revocation.
/// x0 held the ticket before dispatch; a denied call leaves x1 unchanged.
let private observeDenial (boot: uint64) (task: uint64) (number: uint64) (ticket: uint64) (arg: uint64) : unit =
    let slot = boot + task * 8UL
    if ticket = load slot PreviousLane
       && ((task = 0UL && number = SysSend && arg = 0UL) || (task = 1UL && number = SysReceive)) then
        store slot ObservedDenials (load slot ObservedDenials ||| 1UL)
    elif ticket = load slot PreviousGrant
         && ((task = 0UL && number = SysPublish && arg = 4096UL) || (task = 1UL && number = SysAcquire)) then
        store slot ObservedDenials (load slot ObservedDenials ||| 2UL)

/// Returns what userSync returns.
let private userCall (state: uint64) (frame: uint64) (task: uint64) : uint64 =
    let boot = state - BootState
    let number = load frame FrameX8
    let peer = task ^^^ 1UL
    // These calls may use or resume the other task's frame, so check it before changing anything.
    if not (validCall state frame task) then 0UL
    elif ((number >= SysSend && number <= SysExit) || number = SysPublish || number = SysAcquire)
         && runState state peer <> Exited
         && not (validNext state frame peer) then 0UL
    elif managedActive boot && atIpc state frame then
        // Before the call, because the last exit judges the whole run.
        recordCall boot frame task
        let ticket = load frame FrameX0
        let result = dispatchCall state frame task number
        if result = 1UL && load boot Epoch > 1UL && load frame FrameX0 = Ebadf then
            observeDenial boot task number ticket (load frame FrameX1)
        result
    else dispatchCall state frame task number

/// The address each probe touches: read-only text, the stack guard, the kernel, the UART and the other
/// task's private page.
let private probeAddress (state: uint64) (task: uint64) (stage: uint64) : uint64 =
    let boot = state - BootState
    if stage = 2UL then UserText
    elif stage = 3UL then UserGuard
    elif stage = 4UL then load (load state UserLabels) LabelKernel
    elif stage = 5UL then load boot BootUart
    else load (boot + (task ^^^ 1UL) * 8UL) BootPrivate

/// FnV, EA, CM, S1PTW and every other bit outside AccessSyndrome must match exactly.
let private probeSyndrome (stage: uint64) (esr: uint64) : bool =
    let fault = esr &&& ~~~AccessSyndrome
    if stage = 2UL then fault = WritePermission
    elif stage = 3UL then fault = WriteTranslation
    else (fault ||| 1UL) = ReadPermission

/// Record the probe that is due and step over its instruction. Any other fault is left alone.
let private userProbe (state: uint64) (frame: uint64) (task: uint64) (esr: uint64) (far: uint64) : bool =
    let slot = state + task * 8UL
    let stage = load slot Stage
    if not (stage >= FirstProbe
            && stage < AllStages
            && atTrap state frame stage 0UL
            && probeSyndrome stage esr
            && far = probeAddress state task stage) then false
    else
        // Once task 1 has finished, the recorded probes stay its own.
        if task = 1UL || load (state + 8UL) Stage <> AllStages then
            let evidence = state + (stage - FirstProbe) * 16UL
            store evidence FaultEsr esr
            store evidence FaultFar far
        store slot Stage (stage + 1UL)
        store frame FrameElr (load frame FrameElr + 4UL)
        true

// Grant probes, numbered as their GrantFaults bits and labels. 0: the service loads before the publish.
// 1: the client stores after it. 2: the service stores while it holds the grant. 3: it loads after releasing.

/// The only grant probe `task` may take next. The service's come in order; the client has one, which
/// preemption can place anywhere among them.
let private dueGrantProbe (task: uint64) (observed: uint64) : uint64 =
    if task = 0UL then 1UL
    elif (observed &&& 1UL) = 0UL then 0UL
    elif (observed &&& 4UL) = 0UL then 2UL
    else 3UL

/// The grant has reached the state in which `probe` must fault.
let private grantProbePhase (boot: uint64) (probe: uint64) (owner: uint64) : bool =
    if probe = 0UL then owner = OwnerClient && load boot GrantPublishes = 0UL
    elif probe = 1UL then owner <> OwnerClient && load boot GrantPublishes <> 0UL
    elif probe = 2UL then owner = OwnerService && load boot GrantAcquires <> 0UL
    else owner = OwnerNone && load boot GrantReleases <> 0UL

let private grantProbeSyndrome (probe: uint64) (esr: uint64) : bool =
    let fault = esr &&& ~~~AccessSyndrome
    if probe = 1UL then fault = WriteTranslation
    elif probe = 2UL then fault = WritePermission
    else fault = ReadTranslation

/// Record the grant probe that is due, once the task has completed every stage, and step over its
/// instruction. Any other fault is left alone.
let private grantProbe (state: uint64) (frame: uint64) (task: uint64) (esr: uint64) (far: uint64) : bool =
    let boot = state - BootState
    let observed = load boot GrantFaults
    let probe = dueGrantProbe task observed
    let bit = 1UL <<< int probe
    let owner = ArmGrant.owner boot
    if not (load (state + task * 8UL) Stage = AllStages
            && (observed &&& bit) = 0UL
            && atLabel state frame LabelGrantProbes probe 0UL
            && grantProbeSyndrome probe esr
            && far = UserGrant
            && load boot GrantRequested = owner
            && load boot GrantActive = owner
            && grantProbePhase boot probe owner) then false
    else
        let evidence = boot + probe * 16UL
        store evidence GrantFaultEsr esr
        store evidence GrantFaultFar far
        store boot GrantFaults (observed ||| bit)
        store frame FrameElr (load frame FrameElr + 4UL)
        true

/// 0: fatal, nothing was changed. 1: handled, resume the same frame. 2: the run is over and Result is the
/// tick count on success and 0 on failure. Otherwise: the frame of the other task, now current.
[<NoAllocSysV("arm_user_sync")>]
let userSync (state: uint64) (framePtr: uint64) (esr: uint64) (far: uint64) : uint64 =
    if not (validState state) then 0UL
    else
        let current = load state Current
        if not (validSchedule state && validContext state framePtr current) then 0UL
        elif esr = SvcEsr then
            let res = userCall state framePtr current
            if res <> 0UL then recordTpidr state framePtr current
            res
        elif userProbe state framePtr current esr far then 1UL
        elif grantProbe state framePtr current esr far then 1UL
        else 0UL

// ---- fatal exceptions ----------------------------------------------------------------------------------

/// Up to five characters: 0uy for `d` or `e` is padding and is not sent.
let private putText (uart: MmioBase) (a: byte) (b: byte) (c: byte) (d: byte) (e: byte) : bool =
    put uart a
    && put uart b
    && put uart c
    && (d = 0uy || put uart d)
    && (e = 0uy || put uart e)

/// Lowercase hex without leading zeros.
let private putHex (uart: MmioBase) (value: uint64) : bool =
    let mutable shift = 60
    while shift > 0 && (value >>> shift) = 0UL do
        shift <- shift - 4
    let mutable ok = true
    while ok && shift >= 0 do
        let digit = int ((value >>> shift) &&& 15UL)
        ok <- put uart (byte (if digit < 10 then 48 + digit else 87 + digit))
        shift <- shift - 4
    ok

/// Prints `EXCEPTION vector=4 esr=... elr=... far=...` on the UART that arm_boot set up; all values are
/// hex. 1: sent. 0: no usable UART, or it stopped responding.
[<NoAllocSysV("arm_exception")>]
let exceptionReport (uartBase: uint64) (vectorIndex: uint64) (esr: uint64) (elr: uint64) (far: uint64) : uint64 =
    if uartBase = 0UL || (uartBase &&& 0xFFFUL) <> 0UL then 0UL
    else
        let uart = mmioOf (int64 uartBase)
        if putText uart 'E'B 'X'B 'C'B 'E'B 'P'B
           && putText uart 'T'B 'I'B 'O'B 'N'B ' 'B
           && putText uart 'v'B 'e'B 'c'B 't'B 'o'B
           && put uart 'r'B
           && put uart '='B
           && putHex uart vectorIndex
           && putText uart ' 'B 'e'B 's'B 'r'B '='B
           && putHex uart esr
           && putText uart ' 'B 'e'B 'l'B 'r'B '='B
           && putHex uart elr
           && putText uart ' 'B 'f'B 'a'B 'r'B '='B
           && putHex uart far
           && put uart '\n'B
           && waitClear uart UART_FR UartBusy then 1UL
        else 0UL
