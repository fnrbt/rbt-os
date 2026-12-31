[<AutoOpen>]
module Stubs

open RcAttrs

// ============================================================================
// ARM64 Native-Entry & Stub Contract (compile-time twin of os/arch/x64/stubs.fs).
// Implements the executable stub arena, AArch64 closure/preemption thunks,
// LDAXR/STLXR atomic primitives, DAIF.I IRQ save/restore, and EL1 timer/IPI hooks.
// ============================================================================

[<Measure>] type code
type CodePtr = int64<code>

let codeOf (raw: int64) : CodePtr = raw * 1L<code>
let kptrOfCode (c: CodePtr) : KPtr = kptrOf (int64 c)

let stubUnit = 64
let mutable stubArena = 0L
let mutable stubArenaEnd = 0L
let mutable stubArenaNext = 0L
let mutable stubIdt = 0L
let mutable stubCs = 0
let mutable stubEoi = 0L

[<NoPreempt>]
let stubLock () =
    spinDepthDelta 1L
    while Raw.xchg64 stubArena 1L <> 0L do Raw.pause ()

[<NoPreempt>]
let stubUnlock () =
    Raw.xchg64 stubArena 0L |> ignore
    spinDepthDelta -1L

let stubFreeHead (units: int) : int64 = stubArena + int64 units * 8L

let private stubReserve (size: int<bytes>) : CodePtr =
    if stubArena = 0L then failwith "stubInstall: stubsInit not called"
    let units = (int size + 16 + stubUnit - 1) / stubUnit
    if units > 63 then failwith "stubInstall: template over 4 KiB"
    stubLock ()
    let head = stubFreeHead units
    let f = Raw.rd64 head
    let block =
        if f <> 0L then
            Raw.wr64 head (Raw.rd64 f)
            f
        else
            let b = stubArenaNext
            if b + int64 (units * stubUnit) > stubArenaEnd then
                stubUnlock ()
                failwith "stubInstall: stub arena full"
            stubArenaNext <- b + int64 (units * stubUnit)
            b
    stubUnlock ()
    Raw.wr64 block (int64 units)
    codeOf (block + 16L)

let private stubCopy (c: CodePtr) (off: int<bytes>) (template: byte[]) =
    let dst = int64 c + int64 off
    let mutable i = 0
    while i < template.Length do
        Raw.wr8 (dst + int64 i) (int template.[i])
        i <- i + 1

let private stubSyncExec (addr: int64) : unit =
    archHalCall1 31 addr |> ignore

let stubInstall (_name: string) (template: byte[]) (patches: (int<bytes> * int64) list) : CodePtr =
    let c = stubReserve (template.Length * 1<bytes>)
    stubCopy c 0<bytes> template
    let mutable ps = patches
    while not (List.isEmpty ps) do
        let (off, v) = List.head ps
        Raw.wr64 (int64 c + int64 off) v
        ps <- List.tail ps
    stubSyncExec (int64 c)
    c

let stubPatch64 (c: CodePtr) (off: int<bytes>) (v: int64) : unit =
    Raw.wr64 (int64 c + int64 off) v
    stubSyncExec (int64 c)

let stubFree (c: CodePtr) : unit =
    let block = int64 c - 16L
    let head = stubFreeHead (int (Raw.rd64 block))
    stubLock ()
    Raw.wr64 block (Raw.rd64 head)
    Raw.wr64 head block
    stubUnlock ()

let private stubIoapicLockOff = 512L
let private stubArenaHeaderEnd = 1088L
let ioapicLock () : SpinLock = kptrOf (stubArena + stubIoapicLockOff)

// Write an array of 32-bit AArch64 instructions into an executable stub block.
let private installArm64Code (words: uint32[]) : CodePtr =
    let c = stubReserve (words.Length * 4 * 1<bytes>)
    let baseAddr = int64 c
    let mutable i = 0
    while i < words.Length do
        Raw.wr32 (baseAddr + int64 (i * 4)) (int words.[i])
        i <- i + 1
    stubSyncExec baseAddr
    c

let stubsInit (idtBase: KPtr) (cs: int) (lapicEoi: MmioBase) (arena: KPtr) (arenaBytes: int<bytes>) : unit =
    stubIdt <- int64 idtBase
    stubCs <- cs
    stubEoi <- int64 lapicEoi
    ArchHw.makeRangeExecArch arena (int arenaBytes)
    let a = int64 arena
    let mutable i = 0L
    while i < stubArenaHeaderEnd do
        Raw.wr64 (a + i) 0L
        i <- i + 8L
    stubArena <- a
    stubArenaNext <- a + stubArenaHeaderEnd
    stubArenaEnd <- a + int64 arenaBytes
    // AArch64 atomicAnd64(x0=ptr, x1=mask) -> 0 using LDAXR/STLXR
    let andStub =
        installArm64Code
            [| 0xC85FFC09u // ldaxr x9, [x0]
               0x8A010129u // and   x9, x9, x1
               0xC80A7C09u // stlxr w10, x9, [x0]
               0x35FFFFAAu // cbnz  w10, -12
               0xAA1F03E0u // mov   x0, xzr
               0xD65F03C0u |] // ret
    // AArch64 atomicXadd64(x0=ptr, x1=delta) -> old using LDAXR/STLXR
    let xaddStub =
        installArm64Code
            [| 0xC85FFC09u // ldaxr x9, [x0]
               0x8B01012Bu // add   x11, x9, x1
               0xC80A7C0Bu // stlxr w10, x11, [x0]
               0x35FFFFAAu // cbnz  w10, -12
               0xAA0903E0u // mov   x0, x9
               0xD65F03C0u |] // ret
    atomicStubsInit (int64 andStub) (int64 xaddStub)

/// Disable local IRQs (DAIF.I = 1) and return true if they were enabled.
let irqSaveDisable () : bool = archHalCall0 4 <> 0L

/// Restore local IRQ enable state (DAIF.I = 0 when true).
let irqRestore (wasEnabled: bool) : unit =
    archHalCall1 5 (if wasEnabled then 1L else 0L) |> ignore

// ---- AArch64 F# closure & safe-point preemption thunks ---------------------
// rt_closure_entry expects AAPCS64 (x0 = record, x1 = arg0, x2 = arg1).
// A thunk at `dst` shifts (x0, x1) -> (x1, x2), loads x0 = record, and tail-calls rt_closure_entry.
// Layout (32 bytes at `dst`, fitting before `record` at `dst + 32` in rtEntryNew):
//   +0   mov x2, x1          (0xAA0103E2)
//   +4   mov x1, x0          (0xAA0003E1)
//   +8   ldr x0, [pc, #16]   (0x58000080) -> loads 64-bit record ptr at +24? Wait:
//   Use +0..+16 = 5 instructions (20 bytes) + 4B pad + 8B closureEntryAddr at +24:
//     If record = dst + 32: adr x0, #24 (at +8 -> +8+24 = +32!) = 0x100000C0
//     ldr x16, [pc, #12] (at +12 -> +12+12 = +24) = 0x58000070
//     br  x16 = 0xD61F0200
let archClosureThunkWrite (dst: int64) (record: int64) : unit =
    let disp = record - (dst + 8L)
    if disp = 24L then
        Raw.wr32 (dst + 0L) (int 0xAA0103E2u)   // mov x2, x1
        Raw.wr32 (dst + 4L) (int 0xAA0003E1u)   // mov x1, x0
        Raw.wr32 (dst + 8L) (int 0x100000C0u)   // adr x0, #24 (record = dst + 32)
        Raw.wr32 (dst + 12L) (int 0x58000070u)  // ldr x16, [pc, #12] (dst + 24)
        Raw.wr32 (dst + 16L) (int 0xD61F0200u)  // br  x16
        Raw.wr32 (dst + 20L) (int 0xD503201Fu)  // nop
        Raw.wr64 (dst + 24L) (Raw.closureEntryAddr ())
        stubSyncExec dst
    else
        // General case: record pointer stored at dst + 24, closureEntryAddr at dst + 32 (40 bytes)
        Raw.wr32 (dst + 0L) (int 0xAA0103E2u)   // mov x2, x1
        Raw.wr32 (dst + 4L) (int 0xAA0003E1u)   // mov x1, x0
        Raw.wr32 (dst + 8L) (int 0x58000080u)   // ldr x0, [pc, #16] (dst + 24)
        Raw.wr32 (dst + 12L) (int 0x580000B0u)  // ldr x16, [pc, #20] (dst + 32)
        Raw.wr32 (dst + 16L) (int 0xD61F0200u)  // br  x16
        Raw.wr32 (dst + 20L) (int 0xD503201Fu)  // nop
        Raw.wr64 (dst + 24L) record
        Raw.wr64 (dst + 32L) (Raw.closureEntryAddr ())
        stubSyncExec dst

/// AArch64 preemption safe-point thunk at `dst` (64-byte stub block; record at `dst + 40`).
/// Clears RuntimeContext.PreemptPending at `[x22 - 16]` (x22 = R14 = heapBase on AArch64)
/// before entering rt_closure_entry with `record = dst + 40`.
let archPreemptThunkWrite (dst: int64) : unit =
    Raw.wr32 (dst + 0L) (int 0xF81F02DFu)       // stur xzr, [x22, #-16]
    Raw.wr32 (dst + 4L) (int 0xAA0103E2u)       // mov x2, x1
    Raw.wr32 (dst + 8L) (int 0xAA0003E1u)       // mov x1, x0
    Raw.wr32 (dst + 12L) (int 0x100000E0u)      // adr x0, #28 (dst + 12 + 28 = dst + 40)
    Raw.wr32 (dst + 16L) (int 0x58000090u)      // ldr x16, [pc, #16] (dst + 16 + 16 = dst + 32)
    Raw.wr32 (dst + 20L) (int 0xD61F0200u)      // br  x16
    Raw.wr32 (dst + 24L) (int 0xD503201Fu)      // nop
    Raw.wr32 (dst + 28L) (int 0xD503201Fu)      // nop
    Raw.wr64 (dst + 32L) (Raw.closureEntryAddr ())
    Raw.wr64 (dst + 40L) 0L                     // ctx (patched per dispatch)
    Raw.wr64 (dst + 48L) 2L                     // root index 2 (rtPreemptSafePoint)
    stubSyncExec dst

/// Atomic interrupt-enable + WFI + interrupt-disable idle entry on AArch64.
let archIdleHaltStub () : CodePtr = codeOf (archHalOp 32)

// ---- Idle CPU wake & doorbell signaling ------------------------------------
let isrSignalEntry () : int64 = 0L

[<NoAlloc; NoPreempt>]
let notifyIdleCpu (doorbell: KPtr) : unit =
    if doorbell <> kptrNull then
        let prev = kXchg64 doorbell 0<bytes> 1L
        if prev = 2L then
            let targetCpu = (kRd32 doorbell 8<bytes> >>> 24) &&& 15
            archHalCall2 22 (int64 targetCpu) 0L |> ignore

[<NoAlloc; NoPreempt>]
let wakeWaiterCpu (cell: KPtr) : unit =
    let doorbell = kRdPtr cell 24<bytes>
    if doorbell <> kptrNull then notifyIdleCpu doorbell

// ---- Timer / IRQ / exception hooks -----------------------------------------
// el1_irq_state layout (at arm_boot_info + 0xEA0):
//   +0   timerCounter (KPtr)
//   +8   rtArea (KPtr)
//   +16  gicKind (1=GICv2, 2=GICv3, 3=AIC)
//   +24  gicDistBase
//   +32  gicCpuOrRedistBase
//   +64..+319  8 PCIe INTx entries x 32 bytes: { intid; isrAddr; wake1; wake2 }
let archEl1IrqState () : KPtr =
    let bi = archBootInfoPtr ()
    if bi = 0L then kptrNull else kptrOf (Raw.rd64 (bi + 0xEA0L))

let isrPreemptTimerStub (_vector: int<vector>) (counter: KPtr) (rtArea: KPtr) : unit =
    let st = archEl1IrqState ()
    if st <> kptrNull then
        kWrPtr st 0<bytes> counter
        kWrPtr st 8<bytes> rtArea
        ArchHw.dsb ()

let idtSetEntry (_vector: int<vector>) (_c: CodePtr) : unit = ()
let idtSetIst (_vector: int<vector>) (_ist: int) : unit = ()
let idtHasEntry (_vector: int<vector>) (_code: CodePtr) : bool = false
let descriptorLoadGdt (_gdtr: KPtr) : unit = ()
let descriptorLoadTask (_selector: int) : unit = ()
let descriptorActivateGdt (_code: KPtr) (_gdtr: KPtr) : unit = ()

let addressSpaceCurrent () : PAddr = paddrOf (ArchHw.readRoot () &&& 0x0000FFFFFFFFF000L)

let isrWakeMaskStub (_vector: int<vector>) (_counter: KPtr) (_reg: MmioBase) (_off: int<regoff>) (_value: int) : unit = ()
let isrWakeStub (_vector: int<vector>) (_counter: KPtr) : unit = ()
let isrWakePrefixed (_code: byte[]) (_counter: KPtr) : CodePtr = codeOf 0L
let isrWakeIoapicStub (_vector: int<vector>) (_counter: KPtr) (_controller: MmioBase) (_lock: SpinLock) (_reg: int<regoff>) (_maskedValue: int) : unit = ()
let isrIntxStub (_vector: int<vector>) (_head: KPtr) (_controller: MmioBase) (_reg: int) (_masked: int) : unit = ()
let isrGuardTlbStub (_vector: int<vector>) (_state: KPtr) : unit = ()
let isrNmStub (_fpuState: KPtr) : unit = ()
let isrFpuFlushIpiStub (_vector: int<vector>) (_fpuState: KPtr) : unit = ()
let isrEntryStub (_vector: int<vector>) (_entry: CodePtr) : unit = ()

let stubCtxToHeapBase = 1584L
let cpuEnterCode () : CodePtr = codeOf 0L

let callCode0 (c: CodePtr) : int64 = Raw.callRaw1 (int64 c) 0L
let callCode1 (c: CodePtr) (a: int64) : int64 = Raw.callRaw1 (int64 c) a
let callCode2 (c: CodePtr) (a: int64) (b: int64) : int64 = Raw.callRaw2 (int64 c) a b
let callCode3 (c: CodePtr) (a: int64) (b: int64) (d: int64) : int64 = Raw.callRaw3 (int64 c) a b d

let excHasErrorCode (_vector: int) : bool = false
let mutable private excLock = kptrNull
let mutable private excStackTop = kptrNull

let excSetEmergencyStack (lock: KPtr) (stackTop: KPtr) =
    excLock <- lock
    excStackTop <- stackTop

let excClaimPanic () = if excLock = kptrNull then true else kXchg64 excLock 0<bytes> 1L = 0L
let excReleasePanic () = if excLock <> kptrNull then kWr64 excLock 0<bytes> 0L
let excEmergencyStackTop () = excStackTop
let excStubInstall (_vector: int<vector>) (_entry: CodePtr) : unit = ()
let heapFaultStubInstall (_table: KPtr) : unit = ()

// ---- x86 CPUID / FPU / INVPCID compatibility hooks -------------------------
[<NoAlloc; NoPreempt>]
let cpuInvpcid (_invType: int) (_pcid: int) (_va: int64) : unit = ()
[<NoAlloc; NoPreempt>]
let cpuClts () : unit = ()
[<NoAlloc; NoPreempt>]
let cpuSetCr0Ts () : unit = ()
[<NoAlloc; NoPreempt>]
let cpuFxsave (_buf: KPtr) : unit = ()
[<NoAlloc; NoPreempt>]
let cpuFxrstor (_buf: KPtr) : unit = ()

[<Measure>] type cpuidProbe
type CpuIdProbe = int64<cpuidProbe>

[<Struct>]
type CpuIdRegs = { Eax: uint32; Ebx: uint32; Ecx: uint32; Edx: uint32 }

let cpuIdOpen () : CpuIdProbe = 0L<cpuidProbe>
let cpuIdQuery (_probe: CpuIdProbe) (_leaf: uint32) (_subleaf: uint32) : CpuIdRegs =
    { Eax = 0u; Ebx = 0u; Ecx = 0u; Edx = 0u }
let cpuIdClose (_probe: CpuIdProbe) : unit = ()
let cpuLeaf1Edx () : int = 0

[<Struct>]
type Ring3Gate = { Ring3Entry: CodePtr; Ring3State: KPtr }

let ring3SetCr3 (state: KPtr) (root: PAddr) : unit =
    if state <> kptrNull then kWr64 state 160<bytes> (int64 root)

[<NoAlloc>]
let isRing3PostSwapgsRip (_rip: int64) : bool = false
let ring3LocalCodePages = 1
let ring3LocalSupported (_code: KPtr) : bool = false
let ring3LocalSyscall (_gate: Ring3Gate) : int64 = 0L
let ring3Install (state: KPtr) (_kernelTimerCounter: KPtr) : Ring3Gate =
    { Ring3Entry = codeOf 0L; Ring3State = state }
let ring3InstallLocal (state: KPtr) (_kernelTimerCounter: KPtr) (_idt: KPtr) (_code: KPtr) : Ring3Gate =
    { Ring3Entry = codeOf 0L; Ring3State = state }
let mutable private ring3DispatchHook : (Ring3Gate -> int) = fun _ -> 0
let mutable private ring3FreeSpaceHook : (PAddr -> unit) = fun _ -> ()

let ring3RegisterDbt (dispatchFn: Ring3Gate -> int) (freeSpaceFn: PAddr -> unit) : unit =
    ring3DispatchHook <- dispatchFn
    ring3FreeSpaceHook <- freeSpaceFn

let ring3NotifyFreeSpace (root: PAddr) : unit =
    ring3FreeSpaceHook root

let ring3Dispatch (gate: Ring3Gate) : int =
    ring3DispatchHook gate
