[<AutoOpen>]
module Ap

// AP state shared with the trampoline and with each scheduler heap.
let mutable apTramp = kptrNull
let mutable smpCpusOnline = 1
let mutable apSchedCount = 0

let apCopyBytes (dst: KPtr) (data: int[]) =
    let mutable i = 0
    while i < data.Length do
        kWr8 dst (i * 1<bytes>) data.[i]
        i <- i + 1

let apUefiTypeAt (address: PAddr) =
    let mutable result = -1
    let mutable i = 0
    while i < bootMemDescCount () do
        let baseAddr = int64 (bootMemDescPhys i)
        let a = int64 address
        if a >= baseAddr && a + 4096L <= baseAddr + bootMemDescPages i * 4096L then
            result <- bootMemDescType i
        i <- i + 1
    result

let apPageUsable (address: PAddr) (pass: int) =
    let t = apUefiTypeAt address
    t = 7 || (pass = 1 && (t = 3 || t = 4))

let apPickTrampoline () : PAddr =
    if bootMemDescCount () = 0 || apPageUsable (paddrOf 0x8000L) 0 then paddrOf 0x8000L
    else
        let mutable found = paddrOf 0L
        let mutable pass = 0
        while pass < 2 && found = paddrOf 0L do
            let mutable a = 0x2000L
            while a <= 0xF000L && found = paddrOf 0L do
                let p = paddrOf a
                if apPageUsable p pass then found <- p
                a <- a + 0x1000L
            pass <- pass + 1
        found

// The first two stages run below 64 KiB; all their address fields are physical.
let apWriteTrampoline (tb: KPtr) (phys: PAddr) =
    let a = int (int64 phys)
    kZero tb 4096<bytes>
    apCopyBytes tb [| 0xFA; 0x31; 0xC0; 0x8E; 0xD8; 0x66; 0x0F; 0x01; 0x16; 0; 0;
                      0x0F; 0x20; 0xC0; 0x0C; 1; 0x0F; 0x22; 0xC0; 0xEA; 0; 0; 0x30; 0 |]
    kWr16 tb 9<bytes> (a + 0x240)
    kWr16 tb 20<bytes> (a + 0x40)
    let c = kAdd tb 0x40<bytes>
    apCopyBytes c [| 0x66; 0xB8; 0x10; 0; 0x8E; 0xD8; 0x8E; 0xC0; 0x8E; 0xD0;
                     0xA1; 0; 0; 0; 0; 0x0F; 0x22; 0xE0;
                     0xA1; 0; 0; 0; 0; 0x0F; 0x22; 0xD8;
                     0xB9; 0x80; 0; 0; 0xC0; 0xA1; 0; 0; 0; 0; 0x31; 0xD2; 0x0F; 0x30;
                     0xB9; 0x77; 2; 0; 0; 0xA1; 0; 0; 0; 0; 0x8B; 0x15; 0; 0; 0; 0; 0x0F; 0x30;
                     0xA1; 0; 0; 0; 0; 0x0F; 0x22; 0xC0; 0xEA; 0; 0; 0; 0; 8; 0 |]
    kWr32 c 11<bytes> (a + 0x298)
    kWr32 c 19<bytes> (a + 0x250)
    kWr32 c 32<bytes> (a + 0x290)
    kWr32 c 46<bytes> (a + 0x2A8)
    kWr32 c 52<bytes> (a + 0x2AC)
    kWr32 c 59<bytes> (a + 0x2A0)
    kWr32 c 67<bytes> (a + 0x100)
    let x = kAdd tb 0x100<bytes>
    // CPUID leaf 1 gives the initial xAPIC ID even when MMIO is still disabled.
    // Announce it, then wait for the BSP to publish this CPU's runtime block.
    apCopyBytes x [| 0xB8; 0x10; 0; 0; 0; 0x8E; 0xD8; 0x8E; 0xD0;
                     0x48; 0x8B; 0x04; 0x25; 0; 0; 0; 0; 0x0F; 0x22; 0xD8;
                     0x48; 0x8B; 0x04; 0x25; 0; 0; 0; 0; 0x0F; 0x01; 0x18;
                     0xB8; 1; 0; 0; 0; 0x0F; 0xA2; 0xC1; 0xEB; 24;
                     0xBF; 0; 0; 0; 0; 0xC6; 0x04; 0x1F; 1;
                     0xBF; 0; 0; 0; 0; 0x48; 0x8B; 0x3C; 0xDF;
                     0x48; 0x85; 0xFF; 0x74; 0xF2;
                     0xFF; 0x24; 0x25; 0; 0; 0; 0 |]
    kWr32 x 13<bytes> (a + 0x288)
    kWr32 x 24<bytes> (a + 0x268)
    kWr32 x 42<bytes> (a + 0x500)
    kWr32 x 51<bytes> (a + 0x600)
    kWr32 x 67<bytes> (a + 0x260)
    let g = kAdd tb 0x200<bytes>
    kWr16 g 8<bytes> 0xFFFF; kWr8 g 13<bytes> 0x9A; kWr8 g 14<bytes> 0xAF
    kWr16 g 16<bytes> 0xFFFF; kWr8 g 21<bytes> 0x92; kWr8 g 22<bytes> 0xCF
    kWr16 g 48<bytes> 0xFFFF; kWr8 g 53<bytes> 0x9A; kWr8 g 54<bytes> 0xCF
    kWr16 tb 0x240<bytes> 63
    kWr32 tb 0x242<bytes> (a + 0x200)
    // The protected-mode stage disables PCIDE; clear all low 12 bits of CR3
    // (PCID=0) so the AP loads a clean PML4 before re-enabling CR4.PCIDE.
    let cr3 = hwReadCr3 () &&& ~~~0xFFFL
    kWr64 tb 0x288<bytes> cr3
    let low =
        if cr3 < 0x100000000L then cr3
        else
            let pg = pageAllocK ()
            if pg = kptrNull || int64 (paddrOfKva pg) >= 0x100000000L then kernelPanic "AP low PML4"
            kCopy pg (kvaOfPaddr (paddrOf (cr3 &&& ~~~0xFFFL))) 4096<bytes>
            int64 (paddrOfKva pg)
    kWr64 tb 0x250<bytes> low
    kWr64 tb 0x290<bytes> ((hwReadMsr 0xC0000080 &&& ~~~0x400L) ||| 0x100L)
    kWr64 tb 0x298<bytes> ((hwReadCr4 () &&& ~~~((1L <<< 17) ||| (1L <<< 23))) ||| 0x20L)
    kWr64 tb 0x2A0<bytes> (hwReadCr0 () ||| (1L <<< 31) ||| 1L)
    kWr64 tb 0x2A8<bytes> (hwReadMsr 0x277)
    kWrPtr tb 0x268<bytes> nativeIdtr
    kWr64 tb 0x260<bytes> (int64 (cpuEnterCode ()))

let private pageGuardTestWait (stage: int) =
    let limit = deadlineInMs 30000L<ms>
    while kRd32 apTramp 0xE00<bytes> <> stage && not (deadlinePassed limit) do cpuRelax ()
    if kRd32 apTramp 0xE00<bytes> <> stage then kernelPanic "[GUARDTEST] rendezvous timeout"

let pageGuardTestAp () =
    if cpuIndex () = 1 && kRd32 apTramp 0xE10<bytes> = 1 then
        pageGuardTestWait 2
        let guard = kRdPtr apTramp 0xE08<bytes>
        if kRd64 guard 0<bytes> <> 0x4761726454657374L then kernelPanic "[GUARDTEST] prime failed"
        kWr32 apTramp 0xE00<bytes> 3
        pageGuardTestWait 4
        if kRd64 guard 0<bytes> <> 0x4761726454657374L then kernelPanic "[GUARDTEST] restored access failed"
        kWr32 apTramp 0xE00<bytes> 5
        pageGuardTestWait 6
        let value = kRd64 guard 0<bytes>
        putS "[GUARDTEST] FAIL stale mapping value="; putxL value; nl ()
        kernelPanic "[GUARDTEST] guard did not fault"

/// BSP, after apSignalReady; requires at least two CPUs and the shared IDT.
let pageGuardTestStart () =
    if apTramp <> kptrNull && kRd32 apTramp 0xE10<bytes> <> 0 then
        if smpCpusOnline < 2 then kernelPanic "[GUARDTEST] requires an AP"
        let user = paddrOf (int64 umUserWindowBase)
        if pageMapIdentity4kP user <> 0 || pageMapWcEarly user 4096L<bytes> <> kptrNull then
            kernelPanic "[GUARDTEST] mapped private user window"
        let pid = spawnProc "guardtest" 0 (heapSize 1048576L<bytes>) 0L<bytes> (fun () -> ())
        if int pid = 0 then kernelPanic "[GUARDTEST] spawn failed"
        let guard = kAdd (kRdPtr (kptrOf (rtProcRec (int pid))) 40<bytes>) -4096<bytes>
        let phys = paddrOfKva guard
        pageStackUnguard phys
        kWr64 guard 0<bytes> 0x4761726454657374L
        kWrPtr apTramp 0xE08<bytes> guard
        kWr32 apTramp 0xE00<bytes> 2
        pageGuardTestWait 3
        pageStackGuard phys
        pageStackUnguard phys
        kWr32 apTramp 0xE00<bytes> 4
        pageGuardTestWait 5
        pageStackGuard phys
        if pageMapIdentity4kP phys <> 0 || pageMapIdentityRangeP phys 4096 <> 0 then
            kernelPanic "[GUARDTEST] identity mapping replaced guard"
        if pageMapWcEarly phys 4096L<bytes> <> kptrNull then
            kernelPanic "[GUARDTEST] WC mapping replaced guard"
        putS "[GUARDTEST] primed and restored on AP; fault address="; putxL (int64 guard); nl ()
        kWr32 apTramp 0xE00<bytes> 6
        while true do cpuRelax ()

let private apStartupSlot cpu = (0x400 + cpu * 4) * 1<bytes>
let private apArrived = 1
let private apAdmitted = 2

let private apInitLocal (tb: KPtr) =
    let tss = umApCpuSetup ()
    // x2APIC must first be disabled before selecting xAPIC MMIO mode.
    let apic = hwReadMsr 0x1B
    let keep = apic &&& 0x100L
    if (apic &&& 0x400L) <> 0L then hwWriteMsr 0x1B ((apic &&& ~~~0xFFFL) ||| keep)
    hwWriteMsr 0x1B (int64 lapicMmio ||| keep ||| 0x800L)
    regWr32 lapicMmio 0xF0<regoff> 0x1FF
    regWr32 lapicMmio 0x3E0<regoff> 0x0B
    regWr32 lapicMmio 0x320<regoff> (0x10000 ||| 48)
    regWr32 lapicMmio 0x380<regoff> 0
    regWr32 lapicMmio 0x80<regoff> 0
    regWr32 lapicMmio 0x350<regoff> 0x10000
    regWr32 lapicMmio 0x370<regoff> 0x10000
    let apMaxLvt = (regRd32 lapicMmio 0x30<regoff> >>> 16) &&& 0xFF
    if apMaxLvt >= 4 then regWr32 lapicMmio 0x340<regoff> 0x10000
    if apMaxLvt >= 5 then regWr32 lapicMmio 0x330<regoff> 0x10000
    let cpu = cpuIndex ()
    // The trampoline loaded the shared IDT; the TSS and xAPIC are now live too.
    rtPanicPeerSet cpu true
    if hwReadMsr 0x277 <> kRd64 tb 0x2A8<bytes> then kernelPanic "AP PAT mismatch"
    // Enable CR4.PCIDE (if supported on BSP) and register per-CPU lazy FPU slot
    // before building the private Ring-3 gate or enrolling in TLB shootdowns.
    pcidEnableOnCurrentCpu cpu
    fpuRegisterCpu cpu
    // Interrupts are still masked, and this CPU has not run a process.
    supervisionApPrepare cpu tss
    kWr32 tb (apStartupSlot cpu) apArrived
    while kRd32 tb 0x300<bytes> = 0 do cpuRelax ()
    cpu

let private apActivate () =
    hwEnableInterrupts ()
    // Register logical CPU index BEFORE marking online so targeted
    // pageTlbShootdownMask calls never observe cpuIdx = -1 for an online AP.
    pageGuardRegisterCpu (cpuIndex ())
    pageGuardCpuOnline ()

let private apEntry (tb: KPtr) =
    let cpu = apInitLocal tb
    // A late AP must not enter the scheduler uncounted. The BSP grants
    // admission before releasing the common boot barrier.
    if kRd32 tb (apStartupSlot cpu) <> apAdmitted then
        while true do ArchHw.cpuHalt ()
    apActivate ()
    pageGuardTestAp ()
    putS "[AP] sched start cpu="; putd (getLapicId ()); nl ()
    procSchedule cpu

let apIcrWait () =
    let limit = deadlineInUs 100000L<us>
    while (regRd32 lapicMmio 0x300<regoff> &&& 0x1000) <> 0 && not (deadlinePassed limit) do cpuRelax ()
    if (regRd32 lapicMmio 0x300<regoff> &&& 0x1000) <> 0 then kernelPanic "AP ICR timeout"

let apSend (id: int) (cmd: int) =
    let enabled = irqSaveDisable ()
    apIcrWait ()
    regWr32 lapicMmio 0x310<regoff> (id <<< 24)
    regWr32 lapicMmio 0x300<regoff> cmd
    irqRestore enabled

let apPrepareCpu (tb: KPtr) (id: int) =
    if id < 0 || id >= 256 then kernelPanic "[SMP] invalid APIC ID"
    let cpu = cpuIndexFor id
    startCpu cpu (heapSize 1048576L<bytes>) (fun () -> apEntry tb)
    kWrPtr tb ((0x600 + id * 8) * 1<bytes>) (perCpuBlock cpu)
    cpu

// A SIPI is asynchronous: a virtual AP can be runnable without having been
// scheduled by the machine monitor yet. Do not admit it until setup finishes.
let private apStartupDeadline () = deadlineInMs 5000L<ms>

let apAwaitCpu (tb: KPtr) (id: int) (cpu: int) =
    let slot = apStartupSlot cpu
    let limit = apStartupDeadline ()
    while kRd32 tb slot = 0 && not (deadlinePassed limit) do cpuRelax ()
    if kRd32 tb slot = apArrived then
        smpCpusOnline <- smpCpusOnline + 1
        rtOnlineCpus <- smpCpusOnline
        let supervises = supervisionApAdmit cpu
        kWr32 tb slot apAdmitted
        putS "[AP] CPU "; putd id; putS " online pat=bsp"
        putS (if supervises then " ring3=private\n" else "\n")
        true
    else
        putS "[SMP] AP did not start: "; putd id; nl ()
        false

let bootAPs () =
    if ArchHw.isArm64 then
        rtProcAreaGet () |> ignore
        putS "[SMP] ARM64 BSP ready (1 CPU active)\n"
    else
    let phys = apPickTrampoline ()
    if phys = paddrOf 0L then putS "[SMP] no trampoline page\n"
    else
        putS "[SMP] trampoline="
        putx32 (int phys)
        putS " uefi-type="
        putd (apUefiTypeAt phys)
        nl ()
        let tb = kvaOfPaddr phys
        apTramp <- tb
        apWriteTrampoline tb phys
        // The opt-in test rendezvous occupies the unused end of this shared page.
        if fwcfgFind "opt/fsc/guardtest" <> 0 then
            kWr32 tb 0xE00<bytes> 1
            kWr32 tb 0xE10<bytes> 1
        // All idle heaps must inherit the same process table, not lazily
        // allocate a separate table when their first scheduler scan runs.
        rtProcAreaGet () |> ignore
        // Publish console SMP mode before startCpu copies the AP heap.
        putcSmp <- 1
        logRingSmp <- 1
        let bsp = getLapicId ()
        let vector = int (int64 phys / 4096L)
        if acpiCpuCount > 1 then
            let mutable i = 0
            let mutable failed = false
            while i < acpiCpuCount && i < acpiMaxCpuIds && smpCpusOnline < rtMaxCpus && not failed do
                let id = acpiCpuIds.[i]
                if id <> bsp then
                    let cpu = apPrepareCpu tb id
                    apSend id 0x4500
                    spinUs 10000L<us>
                    apSend id (0x4600 ||| vector)
                    spinUs 200L<us>
                    apSend id (0x4600 ||| vector)
                    failed <- not (apAwaitCpu tb id cpu)
                i <- i + 1
        elif acpiCpuCount = 0 then
            // All-excluding-self broadcast; excess APs stay parked in the
            // trampoline until a block is published for their APIC ID.
            apSend 0 0xC4500
            spinUs 10000L<us>
            apSend 0 (0xC4600 ||| vector)
            spinUs 200L<us>
            apSend 0 (0xC4600 ||| vector)
            let mutable limit = apStartupDeadline ()
            let mutable failed = false
            while not (deadlinePassed limit) && smpCpusOnline < rtMaxCpus && not failed do
                let mutable id = 0
                while id < 256 && smpCpusOnline < rtMaxCpus && not failed do
                    if id <> bsp && kRd8 tb ((0x500 + id) * 1<bytes>) <> 0 && kRdPtr tb ((0x600 + id * 8) * 1<bytes>) = kptrNull then
                        let cpu = apPrepareCpu tb id
                        failed <- not (apAwaitCpu tb id cpu)
                        limit <- apStartupDeadline ()
                    id <- id + 1
                cpuRelax ()
        putS "[SMP] "; putd smpCpusOnline; putS " CPUs online (madt="; putd acpiCpuCount; putS ")\n"

let apSignalReady () =
    if apTramp <> kptrNull then kWr32 apTramp 0x300<bytes> 1

// Isolated two-CPU boot diagnostic. BSP stays outside its scheduler so a
// dead AP cannot evade the watchdog, nor can BSP timers hide a missing IPI.
let private idleProbeWorker (requests: int, replies: int, irq: IrqWait) =
    let reply n =
        if ringTryWrite replies n <> 1 then kernelPanic "[IDLE] reply"
    reply 0
    for n in 1 .. 128 do
        if syncUntil (Recv requests) deadlineNever <> n then kernelPanic "[IDLE] ring"
        reply n
    if syncUntil (WaitIrq irq) deadlineNever <> 1 then kernelPanic "[IDLE] IRQ"
    let deadline = deadlineInMs 5L<ms>
    syncUntil Never deadline |> ignore
    if not (deadlinePassed deadline) then kernelPanic "[IDLE] early timeout"
    reply 129

let idleProbe () =
    bootAPs ()
    if smpCpusOnline <> 2 then kernelPanic "[IDLE] requires two CPUs"
    let bell = rtIdleDoorbell 1
    let awaitHalt () =
        let until = deadlineInMs 1000L<ms>
        while kRd64 bell 0<bytes> <> 2L do
            if deadlinePassed until then kernelPanic "[IDLE] AP failed to arm"
            cpuRelax ()
    let requests = ringCreate 2
    let replies = ringCreate 2
    if requests = 0 || replies = 0 then kernelPanic "[IDLE] rings"
    let expect n =
        let until = deadlineInMs 1000L<ms>
        let mutable result = ringTryRead replies
        while result = NOT_READY && not (deadlinePassed until) do
            cpuRelax ()
            result <- ringTryRead replies
        if result <> n then kernelPanic "[IDLE] lost wake"
    let irq = irqWaitAlloc ()
    let deliver = stubInstall "idle-irq" [| 0xCDuy; byte (int (irqWaitVector irq)); 0xC3uy |] []
    apSignalReady ()
    awaitHalt ()
    let count = kRd64 procTimerCounter 0<bytes>
    spinUs 5000L<us>
    if kRd64 procTimerCounter 0<bytes> <> count then kernelPanic "[IDLE] timer without work"
    let pid = Rt.spawnWith "idle-probe" 1 (heapSize 1048576L<bytes>) 0L<bytes> (requests, replies, irq) idleProbeWorker
    if int pid = 0 then kernelPanic "[IDLE] spawn"
    expect 0
    for n in 1 .. 128 do
        // Alternate waking a fully armed CPU and racing wait registration.
        if n % 2 = 1 then awaitHalt ()
        if ringTryWrite requests n <> 1 then kernelPanic "[IDLE] request"
        expect n
    awaitHalt ()
    let enabled = irqSaveDisable ()
    callCode0 deliver |> ignore
    if irqSaveDisable () then kernelPanic "[IDLE] IF changed"
    irqRestore enabled
    expect 129
    awaitHalt ()
    stubFree deliver
    if not (irqWaitFree irq true) then kernelPanic "[IDLE] release"
    ringFree requests
    ringFree replies
    putS "[IDLE] PASS quiet spawn ring IRQ deadline\n"

// Suspend from a scheduler boundary, with no process stack selected. Each
// AP retains its scheduler heap, stack, IDT, GDT/TSS and all proc slots.
let private cpuSleepPhase = 576<bytes>
let private cpuSleepFloor = 584<bytes>
let private cpuSleepRunning = 1
let private cpuSleepRequest = 2
let private cpuSleepParked = 3
let private cpuSleepRestored = 4

[<Struct>]
type CpuSleepRegisters = {
    Apic: int64
    Svr: int
    Lvt: int
    Divide: int
    Fs: int64
    Gs: int64
    KernelGs: int64
    Star: int64
    Lstar: int64
    Fmask: int64
    Tsc: int64
}

let cpuSleepSave () =
    { Apic = hwReadMsr 0x1B; Svr = regRd32 lapicMmio 0xF0<regoff>
      Lvt = regRd32 lapicMmio 0x320<regoff>; Divide = regRd32 lapicMmio 0x3E0<regoff>
      Fs = hwReadMsr 0xC0000100; Gs = hwReadMsr 0xC0000101; KernelGs = hwReadMsr 0xC0000102
      Star = hwReadMsr 0xC0000081; Lstar = hwReadMsr 0xC0000082; Fmask = hwReadMsr 0xC0000084
      Tsc = hwReadMsr 0x10 }

let cpuSleepRestore (saved: CpuSleepRegisters) (floor: int64) =
    let tsc = max saved.Tsc floor
    if hwReadMsr 0x10 < tsc then hwWriteMsr 0x10 tsc
    hwWriteMsr 0xC0000100 saved.Fs
    hwWriteMsr 0xC0000101 saved.Gs
    hwWriteMsr 0xC0000102 saved.KernelGs
    // The wake trampoline restores EFER.SCE, but reset clears the syscall
    // gate. Restore each CPU's selectors, target and flag mask before STI.
    hwWriteMsr 0xC0000081 saved.Star
    hwWriteMsr 0xC0000082 saved.Lstar
    hwWriteMsr 0xC0000084 saved.Fmask
    hwWriteMsr 0x1B saved.Apic
    regWr32 lapicMmio 0xF0<regoff> saved.Svr
    regWr32 lapicMmio 0x3E0<regoff> saved.Divide
    regWr32 lapicMmio 0x320<regoff> saved.Lvt
    procTimerStop ()

/// Save native ABI state, GDTR, IDTR and the aligned FXSAVE image (at +64).
/// Both sleep instructions leave the frame intact until reset-vector entry.
let cpuSleepCode (body: byte[]) =
    let save =
        [| 0x55uy; 0x53uy; 0x41uy; 0x54uy; 0x41uy; 0x55uy; 0x41uy; 0x56uy; 0x41uy; 0x57uy
           0x48uy; 0x89uy; 0x27uy                                        // mov [rdi],rsp
           0x48uy; 0x8Duy; 0x05uy; byte (17 + body.Length); 0uy; 0uy; 0uy // lea rax,[rip+restore]
           0x48uy; 0x89uy; 0x47uy; 8uy                                   // mov [rdi+8],rax
           0x0Fuy; 0x01uy; 0x4Fuy; 16uy                                  // sidt [rdi+16]
           0x0Fuy; 0x01uy; 0x47uy; 26uy                                  // sgdt [rdi+26]
           0x48uy; 0x0Fuy; 0xAEuy; 0x47uy; 64uy |]                         // fxsave64 [rdi+64]
    let restore = [| 0x41uy; 0x5Fuy; 0x41uy; 0x5Euy; 0x41uy; 0x5Duy; 0x41uy; 0x5Cuy; 0x5Buy; 0x5Duy; 0xC3uy |]
    Array.append save (Array.append body restore)

let private cpuSleepRetarget (phys: PAddr) (ctx: KPtr) =
    kWrPtr (kvaOfPaddr phys) 0x102<bytes> ctx

let cpuSleepVector (phys: PAddr) (ctx: KPtr) =
    // No AP executes this page while it is rewritten. Install the long-mode
    // resume entry over the cold-start entry, keeping its 16/32-bit stages.
    let tb = kvaOfPaddr phys
    apWriteTrampoline tb phys
    let stage = kAdd tb 0x100<bytes>
    apCopyBytes stage
        [| 0x48; 0xBF; 0; 0; 0; 0; 0; 0; 0; 0      // mov rdi,context
           0x66; 0xB8; 0x10; 0; 0x8E; 0xD8; 0x8E; 0xC0; 0x8E; 0xD0
           0x0F; 0x01; 0x57; 26                     // lgdt [rdi+26]
           0x48; 0x8B; 0x47; 28                     // mov rax,[rdi+28] (GDT base)
           0x80; 0x60; 61; 0xFD                     // clear TSS busy bit (0x38 + 5)
           0x66; 0xB8; 0x38; 0; 0x0F; 0x00; 0xD8  // mov ax,0x38; ltr ax
           0x0F; 0x01; 0x5F; 16                     // lidt [rdi+16]
           0x48; 0x0F; 0xAE; 0x4F; 64               // fxrstor64 [rdi+64]
           0xFC; 0x48; 0x8B; 0x27                   // cld; mov rsp,[rdi]
           0xB8; 1; 0; 0; 0; 0xFF; 0x67; 8 |]      // mov eax,1; jmp [rdi+8]
    cpuSleepRetarget phys ctx

[<Struct>]
type private ApSleepTarget = { Id: int; Cpu: int; Context: KPtr }

type ApSleepGroup = private { Trampoline: PAddr; Targets: ApSleepTarget[] }

let private apSleepAwait (ctx: KPtr) (phase: int) (until: Deadline) =
    while kRd32 ctx cpuSleepPhase <> phase && not (deadlinePassed until) do cpuRelax ()
    if kRd32 ctx cpuSleepPhase <> phase then kernelPanic "S3 AP rendezvous timeout"

let private apSleepAtBoundary (ctx: KPtr) (park: CodePtr) =
    if kRd32 ctx cpuSleepPhase = cpuSleepRequest then
        // Flush any lazily owned user FPU to memory before parking with IF=0.
        fpuFlushCurrentCpu ()
        // Exit pageGuardState BEFORE masking interrupts so in-flight shootdowns
        // complete and no remote CPU spins on this parked AP with IF=0.
        pageGuardCpuOffline ()
        let enabled = irqSaveDisable ()
        let saved = cpuSleepSave ()
        procTimerStop ()
        // Until restored, this CPU may be reset or held by firmware: no panic NMI.
        let cpu = cpuIndex ()
        rtPanicPeerSet cpu false
        // The stub publishes Parked only after saving the continuation.
        // With IF clear it cannot continue without an INIT/SIPI.
        if callCode2 park (int64 ctx) (int64 (kAdd ctx cpuSleepPhase)) <> 1L then
            kernelPanic "S3 AP returned without restart"
        cpuSleepRestore saved (kRd64 ctx cpuSleepFloor)
        pcidEnableOnCurrentCpu cpu
        pcidFlushLocalAll ()
        rtPanicPeerSet cpu true
        kWr32 ctx cpuSleepPhase cpuSleepRestored
        // No dispatch until all CPUs have acknowledged restart.
        while kRd32 ctx cpuSleepPhase <> cpuSleepRunning do cpuRelax ()
        irqRestore enabled
        pageGuardRegisterCpu cpu
        pageGuardCpuOnline ()

let private apStartAt (id: int) (phys: PAddr) =
    let vector = int (int64 phys / 4096L)
    apSend id 0x4500
    spinUs 10000L<us>
    apSend id (0x4600 ||| vector)
    spinUs 200L<us>
    apSend id (0x4600 ||| vector)
    apIcrWait ()

/// This lane starts only the explicitly wired MADT APs. It does not
/// broadcast SIPIs or publish the low handoff page as ordinary AP state.
let apSleepStart (phys: PAddr) (ids: int[]) =
    if phys = paddrOf 0L || ids.Length = 0 || ids.Length >= rtMaxCpus then
        kernelPanic "S3 AP configuration unavailable"
    let tb = kvaOfPaddr phys
    apWriteTrampoline tb phys
    rtProcAreaGet () |> ignore
    putcSmp <- 1
    logRingSmp <- 1
    let park = stubInstall "s3-ap-park" (cpuSleepCode
                   [| 0x0Fuy; 0x09uy                                    // wbinvd
                      0xC7uy; 0x06uy; byte cpuSleepParked; 0uy; 0uy; 0uy // mov dword [rsi],Parked
                      0xF4uy; 0xEBuy; 0xFDuy |]) []                    // hlt; jmp hlt
    let targets =
        Array.map (fun id ->
            let cpu = cpuIndexFor id
            let ctx = pageAllocK ()
            if ctx = kptrNull then kernelPanic "S3 AP context allocation failed"
            kZero ctx pageBytes
            startCpu cpu (heapSize 1048576L<bytes>) (fun () ->
                let local = apInitLocal tb
                apActivate ()
                kWr32 ctx cpuSleepPhase cpuSleepRunning
                procScheduleWith local (fun () -> apSleepAtBoundary ctx park))
            kWrPtr tb ((0x600 + id * 8) * 1<bytes>) (perCpuBlock cpu)
            { Id = id; Cpu = cpu; Context = ctx }) ids
    kWr32 tb 0x300<bytes> 1
    for target in targets do apStartAt target.Id phys
    let until = deadlineInMs 1000L<ms>
    for target in targets do apSleepAwait target.Context cpuSleepRunning until
    rtOnlineCpus <- targets.Length + 1
    { Trampoline = phys; Targets = targets }

let apSleepCpus (group: ApSleepGroup) = Array.map (fun target -> target.Cpu) group.Targets

let apSleepPark (group: ApSleepGroup) =
    for target in group.Targets do
        kWr32 target.Context cpuSleepPhase cpuSleepRequest
        rtWakeIdleCpu target.Cpu
    let until = deadlineInMs 1000L<ms>
    for target in group.Targets do apSleepAwait target.Context cpuSleepParked until

let apSleepRestart (group: ApSleepGroup) =
    for target in group.Targets do
        kWr64 target.Context cpuSleepFloor (hwReadMsr 0x10)
        cpuSleepRetarget group.Trampoline target.Context
        apStartAt target.Id group.Trampoline
        apSleepAwait target.Context cpuSleepRestored (deadlineInMs 1000L<ms>)
    for target in group.Targets do kWr32 target.Context cpuSleepPhase cpuSleepRunning

// ============================================================================
// Kernel panic: serial report + crash screen drawn straight into the
// framebuffer(s). Runs with interrupts off on whatever CPU failed; takes no
// locks, allocates nothing, never touches the GPU process or the scheduler.
// ============================================================================
// panicArea (one page) is filled by the exception stub (usermode.fs) or by
// panicSoftware:  +0..+120 GPRs by x86 number (rax rcx rdx rbx rsp rbp rsi
// rdi r8..r15), +128 vector (255 = software panic), +136 error code, +144 RIP,
// +152 CS, +160 RFLAGS, +168 RSP, +176 SS, +184 CR2, +192 CR3,
// +256 lock word (first CPU to panic wins; the rest park).
let mutable panicArea = kptrNull
let mutable private panicNativeStackLow = 0L
let mutable private panicNativeStackHigh = 0L
let mutable private panicNativeMessage = kptrNull
let mutable private panicNativeMessageLen = 0

// --- framebuffer text (8x16 font from font.fs, read-only) ---
let mutable panicFb = kptrNull
let mutable panicStride = 0
let mutable panicW = 0
let mutable panicH = 0

let panicFill (color: int) =
    let pair = (int64 color <<< 32) ||| int64 color
    let mutable y = 0
    while y < panicH do
        let row = kAdd panicFb ((y * panicStride) * 1<bytes>)
        let mutable x = 0
        while x + 1 < panicW do
            kWr64 row ((x * 4) * 1<bytes>) pair
            x <- x + 2
        y <- y + 1

let panicDrawChar (col: int) (rowIdx: int) (ch: int) (fg: int) (bg: int) =
    let x0 = col * 8
    let y0 = rowIdx * 16
    if x0 + 8 <= panicW && y0 + 16 <= panicH then
        let c = if ch < 32 || ch > 126 then 63 else ch
        let mutable r = 0
        while r < 16 do
            let bits = kRd8 panicArea ((2048 + c * 16 + r) * 1<bytes>)
            let p = kAdd panicFb (((y0 + r) * panicStride + x0 * 4) * 1<bytes>)
            let mutable b = 0
            while b < 8 do
                let px = if (bits >>> (7 - b)) &&& 1 = 1 then fg else bg
                kWr32 p ((b * 4) * 1<bytes>) px
                b <- b + 1
            r <- r + 1

// Text cursor (character cells)
let mutable panicCol = 0
let mutable panicRow = 0
let mutable panicFg = 0xFFFFFF
let panicBg = 0x00600000

let panicNl () =
    panicCol <- 0
    panicRow <- panicRow + 1

let panicCh (c: int) =
    if c = 10 then panicNl ()
    elif c = 13 then ()
    else
        if panicCol >= panicW / 8 then panicNl ()
        panicDrawChar panicCol panicRow c panicFg panicBg
        panicCol <- panicCol + 1

let panicDrawText (str: string) =
    let byteLen = int (strByteLen str)
    let mutable i = 0
    while i < byteLen do
        panicCh (strByteAt str i)
        i <- i + 1

let panicHex64 (v: int64) =
    let mutable sh = 60
    while sh >= 0 do
        let d = int ((v >>> sh) &&& 15L)
        panicCh (if d < 10 then 48 + d else 87 + d)
        sh <- sh - 4

let panicNativeDec (n: int) =
    if n >= 100 then panicCh (48 + n / 100)
    if n >= 10 then panicCh (48 + (n / 10) % 10)
    panicCh (48 + n % 10)

let panicA (off: int) = kRd64 panicArea (off * 1<bytes>)

let panicNativeReg (name: string) (off: int) =
    panicDrawText name
    panicCh 61
    panicHex64 (panicA off)
    panicDrawText "  "

let panicDrawHeader (cpu: int) (pid: int) =
    panicFg <- 0xFFFF40
    panicDrawText "*** KERNEL PANIC ***"
    panicNl ()
    panicFg <- 0xFFFFFF
    if panicA 128 = 255L then
        panicDrawText "software panic: "
        let mutable i = 0
        while i < panicNativeMessageLen do
            panicCh (kRd8 panicNativeMessage (i * 1<bytes>))
            i <- i + 1
    else
        panicDrawText "vector "
        panicNativeDec (int (panicA 128))
        panicDrawText " error "
        panicHex64 (panicA 136)
    panicDrawText " cpu "
    panicNativeDec cpu
    panicDrawText " pid "
    panicNativeDec pid
    panicNl ()

let panicDrawRegs () =
    panicNativeReg "RIP" 144; panicNativeReg "CS" 152; panicNativeReg "RFLAGS" 160; panicNl ()
    panicNativeReg "RSP" 168; panicNativeReg "SS" 176; panicNativeReg "CR2" 184; panicNl ()
    panicNativeReg "CR3" 192; panicNativeReg "RAX" 0; panicNativeReg "RBX" 24; panicNl ()
    panicNativeReg "RCX" 8; panicNativeReg "RDX" 16; panicNativeReg "RSI" 48; panicNl ()
    panicNativeReg "RDI" 56; panicNativeReg "RBP" 40; panicNativeReg "R8" 64; panicNl ()
    panicNativeReg "R9" 72; panicNativeReg "R10" 80; panicNativeReg "R11" 88; panicNl ()
    panicNativeReg "R12" 96; panicNativeReg "R13" 104; panicNativeReg "R14" 112; panicNl ()
    panicNativeReg "R15" 120; panicNl ()

// Walk the faulting address space without allocating or changing mappings.
// This permits kernel-stack traces without dereferencing an unmapped frame.
let panicNativeMapped (address: int64) =
    if address < 0L || address >= 0x0000800000000000L then false
    else
        let mask = 0x000FFFFFFFFFF000L
        let mutable table = kvaOfPaddr (paddrOf (panicA 192 &&& mask))
        let mutable shift = 39
        let mutable present = true
        let mutable leaf = false
        while shift >= 12 && present && not leaf do
            let index = int ((address >>> shift) &&& 0x1FFL)
            let entry = kRd64 table ((index * 8) * 1<bytes>)
            if entry &&& 1L = 0L then present <- false
            elif shift = 12 || (shift < 39 && entry &&& 0x80L <> 0L) then leaf <- true
            else
                table <- kvaOfPaddr (paddrOf (entry &&& mask))
                shift <- shift - 9
        present && leaf

let panicNativeFrameOk (p: int64) (previous: int64) =
    let inStack =
        if panicNativeStackHigh <> 0L then
            p >= panicNativeStackLow && p <= panicNativeStackHigh - 16L
        else
            let rsp = panicA 168
            p >= rsp && p - rsp < 1048576L
    panicA 152 &&& 3L = 0L && p > previous && p &&& 7L = 0L && inStack &&
    panicNativeMapped p && panicNativeMapped (p + 15L)

let panicDrawBacktrace () =
    panicFg <- 0x80FFFF
    panicDrawText "backtrace (return addresses):"
    panicNl ()
    panicFg <- 0xFFFFFF
    panicDrawText "  #0  "
    panicHex64 (panicA 144)
    panicNl ()
    let mutable fp = panicA 40
    let mutable previous = 0L
    let mutable n = 1
    while n < 12 && panicNativeFrameOk fp previous do
        let p = kptrOf fp
        panicDrawText "  #"
        panicNativeDec n
        panicDrawText "  "
        panicHex64 (kRd64 p 8<bytes>)
        panicNl ()
        previous <- fp
        fp <- kRd64 p 0<bytes>
        n <- n + 1


let panicDrawScreen (cpu: int) (pid: int) =
    panicFill panicBg
    panicCol <- 0
    panicRow <- 0
    panicDrawHeader cpu pid
    panicFg <- 0x80FFFF
    panicDrawText "press R to reboot, P to power off (PS/2 keyboard)"
    panicFg <- 0xFFFFFF
    panicNl ()
    panicNl ()
    panicDrawRegs ()
    panicNl ()
    panicDrawBacktrace ()

let panicSurface (fb: KPtr) (stride: int) (cpu: int) (pid: int) =
    if not (kIsNull fb) && stride >= panicW * 4 then
        panicFb <- fb
        panicStride <- stride
        panicDrawScreen cpu pid

// Every surface that may be on screen: the scanout buffers (linear Intel:
// both, whichever is front), the draw buffer, or the raw GOP framebuffer.
let panicDrawAll (cpu: int) (pid: int) =
    if gpuReady = 1 then
        panicW <- gpuFbWidth
        panicH <- gpuFbHeight
        if gpuBackend = 2 && intelTiling = 0 then
            panicSurface (intelBufCpuK 0) intelFbStride cpu pid
            panicSurface (intelBufCpuK 1) intelFbStride cpu pid
        panicSurface (gpuFbK ()) gpuFbStride cpu pid
    elif bootGopInfo () <> kptrNull then
        let gi = bootGopInfo ()
        panicW <- kRd32 gi 16<bytes>
        panicH <- kRd32 gi 20<bytes>
        panicSurface (kvaOfPaddr (paddrOf (kRd64 gi 0<bytes>))) (kRd32 gi 24<bytes> * 4) cpu pid
    ArchHw.wbinvd ()   // the display engine doesn't snoop CPU caches

let panicNativeSerialText (s: string) =
    let mutable i = 0
    let n = int (strByteLen s)
    while i < n do
        panicPutByte (strByteAt s i)
        i <- i + 1

let private panicReg (capture: bool) (name: string) (off: int) =
    if capture then
        LogCrash.text name
        LogCrash.putByte 61
        LogCrash.hex (panicA off)
        LogCrash.putByte 32
    else
        panicNativeSerialText name
        panicPutByte 61
        panicPutHex (panicA off)
        panicPutByte 32

let private panicEol capture =
    if capture then LogCrash.line () else panicPutByte 10

let private panicReport (capture: bool) =
    panicReg capture "RIP" 144; panicReg capture "CS" 152
    panicReg capture "RFLAGS" 160; panicEol capture
    panicReg capture "RSP" 168; panicReg capture "SS" 176
    panicReg capture "CR2" 184; panicReg capture "CR3" 192; panicEol capture
    panicReg capture "RAX" 0; panicReg capture "RBX" 24
    panicReg capture "RCX" 8; panicReg capture "RDX" 16; panicEol capture
    panicReg capture "RSI" 48; panicReg capture "RDI" 56
    panicReg capture "RBP" 40; panicReg capture "R8" 64; panicEol capture
    panicReg capture "R9" 72; panicReg capture "R10" 80
    panicReg capture "R11" 88; panicReg capture "R12" 96; panicEol capture
    panicReg capture "R13" 104; panicReg capture "R14" 112
    panicReg capture "R15" 120; panicEol capture
    if not capture then
        panicNativeSerialText "backtrace: "
        panicPutHex (panicA 144)
    let mutable fp = panicA 40
    let mutable previous = 0L
    let mutable n = 1
    while n < 12 && panicNativeFrameOk fp previous do
        let p = kptrOf fp
        let pc = kRd64 p 8<bytes>
        if capture then
            LogCrash.text "return="; LogCrash.hex pc; LogCrash.line ()
        else
            panicPutByte 32
            panicPutHex pc
        previous <- fp
        fp <- kRd64 p 0<bytes>
        n <- n + 1
    if not capture then panicPutByte 10

let private panicCapture (cpu: int) (pid: int) =
    if pid <> 0 then
        let recp = kptrOf (rtProcRec pid)
        panicNativeStackLow <- kRd64 recp 40<bytes>
        panicNativeStackHigh <- panicNativeStackLow + (kRd64 recp 48<bytes> - 1L) * 4096L
    else
        panicNativeStackLow <- 0L
        panicNativeStackHigh <- 0L
    if logCrashBase <> kptrNull then
        LogCrash.beginReport cpu pid
        panicReg true "vector" 128; panicReg true "error" 136; LogCrash.line ()
        if panicA 128 = 255L then
            LogCrash.text "software panic: "
            let mutable i = 0
            while i < panicNativeMessageLen do
                let b = kRd8 panicNativeMessage (i * 1<bytes>)
                LogCrash.putByte (if b < 32 then 32 else b)
                i <- i + 1
            LogCrash.line ()
        panicReport true
        LogCrash.finish ()

let private panicCurrentPid () =
    let slot = putcSlot 0
    if slot < processSlotCount then slot else 0

let mutable private panicKeyboardGsi = 0
let panicNativeWaitKey () =
    if ps2Irq = 1 then
        let idx = panicKeyboardGsi - acpiIoapicGsiBase
        // CPUs are stopped and may own the ordinary IOAPIC lock.
        let m = ioapicBaseM ()
        regWr32 m 0<regoff> (0x10 + idx * 2)
        regWr32 m 0x10<regoff> (1 <<< 16)
    let status = ioPortOf 0x64
    let data = ioPortOf 0x60
    while true do
        if ioRd8 status 0<regoff> &&& 0x21 = 1 then
            let b = ioRd8 data 0<regoff>
            let set2 = ps2Present = 1 && ps2Xlat = 0
            if b = (if set2 then 0x2D else 0x13) then acpiReboot ()
            if b = (if set2 then 0x4D else 0x19) then acpiPoweroff ()
        else cpuRelax ()

[<NoAlloc>]
let panicNativeEntry (vector: int64) (saved: int64) : int64 =
    // Other CPUs may have stopped while owning the console. Even the
    // reboot/poweroff hotkeys must stay on the emergency path.
    panicActive <- 1
    let sf = kptrOf saved
    // Copy the original registers before any report code may fault.
    let mutable i = 0
    while i < 16 do
        if i <> 4 then
            let off = if i < 4 then 128 - i * 8 else 136 - i * 8
            kWr64 panicArea ((i * 8) * 1<bytes>) (kRd64 sf (off * 1<bytes>))
        i <- i + 1
    kWr64 panicArea 128<bytes> vector
    kWr64 panicArea 136<bytes> (kRd64 sf 136<bytes>)
    kWr64 panicArea 144<bytes> (kRd64 sf 144<bytes>)
    kWr64 panicArea 152<bytes> (kRd64 sf 152<bytes>)
    kWr64 panicArea 160<bytes> (kRd64 sf 160<bytes>)
    kWr64 panicArea 168<bytes> (kRd64 sf 168<bytes>)
    kWr64 panicArea 32<bytes> (kRd64 sf 168<bytes>)
    kWr64 panicArea 176<bytes> (kRd64 sf 176<bytes>)
    kWr64 panicArea 184<bytes> (kRd64 sf 8<bytes>)
    kWr64 panicArea 192<bytes> (kRd64 sf 0<bytes>)
    let cpu = getLapicId ()
    let ctx =
        if kRd64 sf 152<bytes> &&& 3L = 3L then 0L
        else rtCurrentCtxOrR14 cpu (kRd64 sf 24<bytes>)
    let pid = if ctx = 0L then panicCurrentPid () else int (procOfContext ctx)
    panicCapture cpu pid
    panicReport false
    panicDrawAll cpu pid
    gpuPanicFlush ()
    panicNativeSerialText "press R to reboot, P to power off (PS/2 keyboard)\n"
    panicNativeWaitKey ()
    0L

[<NoAlloc>]
let panicNativeSoftware (message: int64) (length: int64) : int64 =
    panicActive <- 1
    // kernelPanic owns the same first-fault lock as the exception stubs.
    rtPanicStopPeers ()
    kWr64 panicArea 128<bytes> 255L
    kWr64 panicArea 168<bytes> (panicA 32)
    panicNativeMessage <- kptrOf message
    panicNativeMessageLen <- int length
    let cpu = getLapicId ()
    let pid = panicCurrentPid ()
    panicCapture cpu pid
    panicNativeSerialText "\n*** KERNEL PANIC: "
    let mutable i = 0
    while i < panicNativeMessageLen do
        panicPutByte (kRd8 panicNativeMessage (i * 1<bytes>))
        i <- i + 1
    panicPutByte 10
    panicReport false
    panicDrawAll cpu pid
    gpuPanicFlush ()
    panicNativeSerialText "press R to reboot, P to power off (PS/2 keyboard)\n"
    panicNativeWaitKey ()
    0L

let panicInit () =
    panicArea <- pageAllocK ()
    if kIsNull panicArea then kernelPanic "panic area allocation failed"
    kZero panicArea 4096<bytes>
    // The report stack cannot allocate an exception for an array bounds check.
    // Snapshot the printable glyphs and keyboard route before arming the gates.
    for i in 32 * 16 .. 127 * 16 - 1 do
        kWr8 panicArea ((2048 + i) * 1<bytes>) fontGlyphs.[i]
    panicKeyboardGsi <- acpiIsoGsi.[1]
    rtInstallPanicReport (fsharpEntry2 "panicReport" panicNativeEntry)
    let softwareEntry = fsharpEntry2 "panicSoftware" panicNativeSoftware
    // RDI = panicArea+512, RSI = length. Capture the SysV hook's actual
    // register state before the thunk changes heap or stack. Only the return
    // PC is read from the old stack. No instruction before PUSHFQ alters flags.
    let template =
        [| 0x48uy; 0x89uy; 0x87uy; 0uy; 0xFEuy; 0xFFuy; 0xFFuy    // save RAX at +0
           0x48uy; 0x89uy; 0xE0uy                                 // RAX = original RSP
           0x48uy; 0x8Duy; 0xA7uy; 0x80uy; 0xFEuy; 0xFFuy; 0xFFuy // RSP = area+128
           0x41uy; 0x57uy; 0x41uy; 0x56uy; 0x41uy; 0x55uy; 0x41uy; 0x54uy
           0x41uy; 0x53uy; 0x41uy; 0x52uy; 0x41uy; 0x51uy; 0x41uy; 0x50uy
           0x57uy; 0x56uy; 0x55uy; 0x50uy; 0x53uy; 0x52uy; 0x51uy // GPRs 15..1
           0x48uy; 0x8Buy; 0uy
           0x48uy; 0x89uy; 0x87uy; 0x90uy; 0xFEuy; 0xFFuy; 0xFFuy // return RIP at +144
           0x48uy; 0xBCuy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy // emergency stack
           0x9Cuy; 0x58uy
           0x48uy; 0x89uy; 0x87uy; 0xA0uy; 0xFEuy; 0xFFuy; 0xFFuy // RFLAGS
           0x8Cuy; 0x8Fuy; 0x98uy; 0xFEuy; 0xFFuy; 0xFFuy         // CS
           0x8Cuy; 0x97uy; 0xB0uy; 0xFEuy; 0xFFuy; 0xFFuy         // SS
           0x0Fuy; 0x20uy; 0xD0uy
           0x48uy; 0x89uy; 0x87uy; 0xB8uy; 0xFEuy; 0xFFuy; 0xFFuy // CR2
           0x0Fuy; 0x20uy; 0xD8uy
           0x48uy; 0x89uy; 0x87uy; 0xC0uy; 0xFEuy; 0xFFuy; 0xFFuy // CR3
           0x48uy; 0x83uy; 0xE4uy; 0xF0uy
           0x48uy; 0xB8uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy
           0xFFuy; 0xD0uy; 0xFAuy; 0xF4uy; 0xEBuy; 0xFDuy |]
    let softwareStub =
        stubInstall "panicSoftwareStack" template
            [ (52<bytes>, int64 (excEmergencyStackTop ())); (107<bytes>, int64 softwareEntry) ]
    panicHookMsg <- kAdd panicArea 512<bytes>
    panicHookCode <- kptrOfCode softwareStub

// ============================================================================
// Crash tests (QEMU: -fw_cfg name=opt/fsc/debug,string=<m>). Lower case =
// in kernel main just before the scheduler starts; upper case = inside a
// native process (possibly on an AP) after it has run a while.
//   p #PF (unmapped read)   g #GP (non-canonical read)   u #UD (ud2)
//   z #DE (divide by zero)  d #DF (stack pointer made non-canonical)
//   a kernelPanic (software assert)   O GC heap exhaustion (process only)
// ============================================================================
let mutable debugZero = 0

// 'O': keep allocating 4 KiB arrays, all reachable, until the process's GC
// heap is exhausted (the collector then traps with UD2).
type DebugChain =
    | DNil
    | DCons of int[] * DebugChain

let debugExhaustHeap () =
    let mutable acc = DNil
    let mutable n = 0
    while n < 100000000 do
        acc <- DCons (Array.zeroCreate 512, acc)
        n <- n + 1
    match acc with
    | DNil -> 0
    | DCons (_, _) -> n

let debugRawStub (code: byte[]) = stubInstall "debugFault" code []

let debugCrash (mode: int) =
    let m = mode ||| 0x20
    putS "[DEBUG] forcing crash, mode="
    putc mode
    nl ()
    if m = 0x70 then
        if kRd64 (kptrOf 0x00007FFFFFFF0000L) 0<bytes> = 12345L then putS "?\n"
    if m = 0x67 then
        if kRd64 (kptrOf 0x8000000000000000L) 0<bytes> = 12345L then putS "?\n"
    if m = 0x7A then
        callCode0 (debugRawStub [| 0x31uy; 0xD2uy; 0x31uy; 0xC9uy; 0xF7uy; 0xF1uy |]) |> ignore
    if m = 0x75 then
        callCode0 (debugRawStub [| 0x0Fuy; 0x0Buy |]) |> ignore
    if m = 0x64 then
        callCode0 (debugRawStub [| 0x48uy; 0xBCuy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0x80uy; 0x50uy |]) |> ignore
    if m = 0x61 then
        kernelPanic "debug assert (opt/fsc/debug)"
    if m = 0x6F then
        putd (debugExhaustHeap ())
    putS "[DEBUG] crash mode did not fault\n"

let debugCrashProc (mode: int) =
    let mutable i = 0
    while i < 50 do
        yield_ ()
        i <- i + 1
    putS "[DEBUG] crash proc on cpu "
    putd (getLapicId ())
    nl ()
    debugCrash mode

// ---------------------------------------------------------------------------
// Scheduler soak (QEMU: -fw_cfg name=opt/fsc/churn,string=<digit>): spawns
// 2 x digit processes that allocate garbage (so their collectors run), keep
// some of it live, yield and sleep on timers. Proc 0 of the set prints a
// heartbeat about every 10 s. Exercises the scheduler loops on every CPU.
// ---------------------------------------------------------------------------
// Heartbeat updates cross heaps through a ring; no process shares a GC object.
let churnWork (id: int) (keep: int[][]) (n: int) =
    let a : int[] = Array.zeroCreate (16 + (n &&& 63))
    a.[0] <- n
    keep.[n &&& 31] <- a
    List.length [ n; id; n + 1 ]

let churnProc (id: int, counts: int[]) =
    let keep : int[][] = Array.zeroCreate 32
    let start = nowUs ()
    let mutable beat = deadlineInUs 10000000L<us>
    let mutable n = 0
    let mutable total = 0
    while true do
        churnWork id keep n |> ignore
        n <- n + 1
        if (n &&& 255) = 0 then ringTryWriteWake counts.[id] 256 |> ignore
        if (n &&& 7) = 0 then syncUntil Never (deadlineInUs 200L<us>) |> ignore
        else yield_ ()
        if id = 0 then
            let mutable r = 0
            while r < counts.Length do
                let mutable value = ringTryRead counts.[r]
                while value <> NOT_READY do
                    total <- total + value
                    value <- ringTryRead counts.[r]
                r <- r + 1
            if deadlinePassed beat then
                putS "[CHURN] t="; putd (int ((nowUs () - start) / 1000000L<us>))
                putS "s iterations="; putd total
                putS " cpu="; putd (getLapicId ()); nl ()
                beat <- deadlineInUs 10000000L<us>

let churnStart () =
    let key = fwcfgFind "opt/fsc/churn"
    if key <> 0 then
        fwcfgSel key
        let d = fwcfgByte () - 0x30
        if d > 0 && d <= 9 then
            let counts : int[] = Array.zeroCreate (d * 2)
            let mutable i = 0
            while i < counts.Length do
                counts.[i] <- ringCreate 256
                if counts.[i] = 0 then kernelPanic "churn ring"
                i <- i + 1
            i <- 0
            while i < d * 2 do
                let pid = Rt.spawnWith "churn" (i % smpCpusOnline) (heapSize 1048576L<bytes>) 0L<bytes> (i, counts) churnProc
                if pid = 0<pid> then kernelPanic "churn spawn"
                putS "[CHURN] pid="; putd (int pid); nl ()
                i <- i + 1

let stormYieldProc () =
    while true do yield_ ()

let stormPit (hz: int) =
    let divisor = 1193182 / hz
    ioWr8 (ioPortOf 0x43) 0<regoff> 0x34
    ioWr8 (ioPortOf 0x40) 0<regoff> (divisor &&& 0xFF)
    ioWr8 (ioPortOf 0x40) 0<regoff> (divisor >>> 8)

let irqStormStart d =
    if d > 0 then
        ioapicInit ()
        let irq = irqWaitAlloc ()
        let routed = ioapicRouteIsa 0 (int (irqWaitVector irq)) (getLapicId ())
        if routed = 0 then kernelPanic "irqstorm route"
        stormPit (d * 5000)
        let pid = Rt.spawnProc "irqstorm" 0 (heapSize 1048576L<bytes>) 0L<bytes> stormYieldProc
        if pid = 0<pid> then kernelPanic "irqstorm spawn"
        putS "[STORM] PIT irq0 at "; putd (d * 5); putS " kHz routed="; putd routed
        putS " yield pid="; putd (int pid); nl ()

// A blocking receive resets a nearly exhausted budget. Check the next yield
// at exactly 64 immediate successes, then run beside a three-round sleeper.
let private syncHogStep (evt: Event) =
    if syncUntil evt deadlineNever <> 1 then kernelPanic "[HOG] lost ready result"

let private syncHogProc (cpu: int, progress: int, control: int) =
    if cpuIndex () <> cpu then kernelPanic "[HOG] hog affinity"
    let evt = Always 1
    for i in 1 .. 63 do syncHogStep evt
    ringTryWrite progress 1 |> ignore
    if syncUntil (Recv control) deadlineNever <> 1 then kernelPanic "[HOG] wake result"
    for i in 1 .. 63 do syncHogStep evt
    ringTryWrite progress 1 |> ignore
    syncHogStep evt
    if ringTryRead control <> 1 then kernelPanic "[HOG] did not yield on success 64"
    while ringTryRead control = NOT_READY do
        ringTryWrite progress 1 |> ignore
        for i in 1 .. 64 do syncHogStep evt
    ringFree progress
    ringFree control
    putS "[HOG] PASS victim ran 3 rounds\n"

let private syncHogVictim (cpu: int, progress: int, control: int) =
    if cpuIndex () <> cpu then kernelPanic "[HOG] victim affinity"
    if ringTryRead progress <> 1 then kernelPanic "[HOG] yielded before blocking"
    ringTryWrite control 1 |> ignore
    yield_ ()
    if ringTryRead progress <> 1 then kernelPanic "[HOG] yielded before success 64"
    ringTryWrite control 1 |> ignore
    for i in 1 .. 3 do
        syncUntil Never (deadlineInMs 10L<ms>) |> ignore
        if syncUntil (Recv progress) (deadlineInMs 100L<ms>) <> 1 then
            kernelPanic "[HOG] hog stopped making progress"
    ringTryWrite control 1 |> ignore

let syncHogStart () =
    if fwcfgFind "opt/fsc/synchog" <> 0 then
        let evt = Always 1
        for i in 1 .. 64 do syncHogStep evt // PID 0 cannot yield.
        let cpu = smpCpusOnline - 1
        let progress = ringCreate 2
        let control = ringCreate 2
        if progress = 0 || control = 0 then kernelPanic "[HOG] rings"
        let hs = heapSize 1048576L<bytes>
        let hp = Rt.spawnWith "sync-hog" cpu hs 0L<bytes> (cpu, progress, control) syncHogProc
        let vp = Rt.spawnWith "sync-victim" cpu hs 0L<bytes> (cpu, progress, control) syncHogVictim
        if hp = 0<pid> || vp = 0<pid> then kernelPanic "[HOG] spawn"
        putS "[HOG] hog pid="; putd (int hp); putS " victim pid="; putd (int vp)
        putS " cpu="; putd cpu; nl ()

let swProducer (a: int) =
    let mutable n = 1
    while true do
        ringTryWriteWake a n |> ignore
        let mutable i = (n * 37) &&& 255
        while i > 0 do cpuRelax (); i <- i - 1
        if (n &&& 7) = 0 then syncUntil Never (deadlineInUs (int64 (50 + (n &&& 127)) * 1L<us>)) |> ignore
        n <- n + 1

let swConsumer (a: int, b: int) =
    while true do
        let fwd v = ringTryWriteWake b v |> ignore; v
        syncUntil (Wrap(Recv a, fwd)) (deadlineInUs 10000L<us>) |> ignore

let swSink (id: int, b: int) =
    let start = nowUs ()
    let mutable beat = deadlineInUs 10000000L<us>
    let mutable forwarded = 0
    while true do
        if syncUntil (Recv b) (deadlineInUs 10000L<us>) <> NOT_READY then forwarded <- forwarded + 1
        if id = 0 && deadlinePassed beat then
            putS "[SYNCWRAP] t="; putd (int ((nowUs () - start) / 1000000L<us>))
            putS "s fwd="; putd forwarded; nl ()
            beat <- deadlineInUs 10000000L<us>

let swStartPair (id: int) =
    let a = ringCreate 64
    let b = ringCreate 64
    if a = 0 || b = 0 then kernelPanic "syncwrap ring"
    let cpu = id % smpCpusOnline
    let hs = heapSize 1048576L<bytes>
    let sink = Rt.spawnWith "sw-sink" cpu hs 0L<bytes> (id, b) swSink
    let consumer = Rt.spawnWith "sw-consumer" cpu hs 0L<bytes> (a, b) swConsumer
    let producer = Rt.spawnWith "sw-producer" cpu hs 0L<bytes> a swProducer
    if sink = 0<pid> || consumer = 0<pid> || producer = 0<pid> then kernelPanic "syncwrap spawn"

let syncWrapStart () =
    let key = fwcfgFind "opt/fsc/syncwrap"
    if key <> 0 then
        fwcfgSel key
        let d = fwcfgByte () - 0x30
        if d > 0 && d <= 4 then
            let mutable i = 0
            while i < d do swStartPair i; i <- i + 1
            putS "[SYNCWRAP] pairs="; putd d; nl ()

let private preemptTestSpinner (state: KPtr) =
    let mutable n = 0L
    while kRd64 state 8<bytes> = 0L do
        n <- n + 1L
        kWr64 state 0<bytes> n

// Force the preemption handler inside syncUntil's wait transition, where a
// compiler poll could land. Everything runs on one CPU, so its preemption count
// cannot change unless this process yields. State page (private to this test):
//   +0 spinner progress, +8 stop spinner, +16 armed injections,
//   +24 preemption count and +32 spinner progress at the last injection,
//   +40 deferred preemption delivered, +48 waiter's wait word at the send.
let private preemptSyncProbe (state: KPtr) (ready: bool) : bool =
    let cpu = cpuIndex ()
    let cell = rtWaitCell (selfPid ())
    let count = rtPreemptCount cpu
    if kRd64 cell 0<bytes> = 3L then
        // Only the guard may defer this one: no lock held, interrupts on.
        let enabled = irqSaveDisable ()
        irqRestore enabled
        if not enabled || kRd64 (perCpuBlock cpu) rtPreemptSpinDepthOff <> 0L then
            kernelPanic "[PREEMPT-SYNC] probe is not preemptible"
        rtPreemptSafePoint ()
        if kRd64 cell 0<bytes> <> 3L || rtPreemptCount cpu <> count then
            kernelPanic "[PREEMPT-SYNC] yielded inside the wait transition"
        if Raw.ctxRead64 (int rtPreemptPendingOff) <> 1L then
            kernelPanic "[PREEMPT-SYNC] deferred preemption was dropped"
        kWr64 state 24<bytes> count
        kWr64 state 32<bytes> (kRd64 state 0<bytes>)
        kWr64 state 16<bytes> (kRd64 state 16<bytes> + 1L)
        ready
    else
        // trySync. After an injection that did not sleep, nothing has yielded
        // voluntarily: a higher count is the deferred preemption.
        let again = ready && kRd64 state 16<bytes> <> 0L
        if again && count > kRd64 state 24<bytes> then kWr64 state 40<bytes> 1L
        again

/// This process is off its CPU's timer queue, awake, and preemptible again.
let private preemptSyncIdle () : bool =
    let pid = getMyPid ()
    let cell = procWait pid
    let enabled = irqSaveDisable () // hold the queue still while walking it
    let mutable next = kRd32 (procTimerHead (cpuIndex ())) 0<bytes>
    let mutable left = maxProcs
    while next <> 0 && next <> pid && left > 0 do
        next <- kRd32 (procTimerLink next) 0<bytes>
        left <- left - 1
    let idle = next = 0 && kRd64 cell 0<bytes> = 2L && kRd64 cell rtSyncGuardOff = 0L
    irqRestore enabled
    idle

// The flag is set inside the guarded transition, so on the same CPU the waiter
// has reached its deliberate yield before this process can see it.
let private preemptSyncSender (state: KPtr, waiter: int, tx: SendEndpoint) =
    let limit = deadlineInMs 2000L<ms>
    while kRd64 state 16<bytes> = 0L && not (deadlinePassed limit) do yield_ ()
    if kRd64 state 16<bytes> <> 0L then
        kWr64 state 48<bytes> (kRd64 (procWait waiter) 0<bytes>)
        if endpointTrySend tx 77 <> 1 then kernelPanic "[PREEMPT-SYNC] send"

let private preemptSyncTest () =
    let cpu = cpuIndex ()
    let state = pageAllocK ()
    if state = kptrNull then kernelPanic "[PREEMPT-SYNC] alloc"
    kZero state pageBytes
    let hs = heapSize 1048576L<bytes>
    let spinner = Rt.spawnWithIdentity "preempt-sync-spin" cpu hs 0L<bytes> state preemptTestSpinner
    if int64 spinner = 0L then kernelPanic "[PREEMPT-SYNC] spinner spawn"

    // Ready on the recheck: no sleep, so the preemption is due after disarm.
    let ready = Signaled (fun () -> preemptSyncProbe state true)
    if syncUntil ready (deadlineInMs 5000L<ms>) <> 1 || kRd64 state 16<bytes> <> 1L || not (preemptSyncIdle ()) then
        kernelPanic "[PREEMPT-SYNC] ready recheck"
    if kRd64 state 40<bytes> <> 1L then kernelPanic "[PREEMPT-SYNC] deferred preemption not delivered"

    // Asleep on an endpoint. The deadline only bounds a failure.
    let pending = Signaled (fun () -> preemptSyncProbe state false)
    kWr64 state 16<bytes> 0L
    let struct (ctl, tx, rx) = endpointCreate 4
    if int64 ctl = 0L then kernelPanic "[PREEMPT-SYNC] endpoint"
    let me = getMyPid ()
    let sender =
        spawnWithEndpointWiring "preempt-sync-send" cpu hs 0L<bytes> (fun child ->
            let moved = endpointMoveSend tx child false
            if int64 moved = 0L then None else Some (state, me, moved)) preemptSyncSender
    if int64 sender = 0L then kernelPanic "[PREEMPT-SYNC] sender spawn"
    let received = syncUntil (Choose(pending, EndpointRecv rx)) (deadlineInMs 5000L<ms>)
    if received <> 77 || kRd64 state 16<bytes> = 0L || kRd64 state 48<bytes> <> 3L || not (preemptSyncIdle ()) then
        kernelPanic "[PREEMPT-SYNC] endpoint wake"

    // Asleep until a deadline. The spinner never yields, so its progress plus
    // our return proves it was preempted. Repeat only if a stalled host used up
    // the whole interval before we could sleep.
    let mutable slept = false
    let mutable tries = 0
    while not slept && tries < 8 do
        kWr64 state 16<bytes> 0L
        let deadline = deadlineInMs 50L<ms>
        let result = syncUntil pending deadline
        if result <> NOT_READY || not (deadlinePassed deadline) || not (preemptSyncIdle ()) then
            kernelPanic "[PREEMPT-SYNC] timer wake"
        slept <- kRd64 state 16<bytes> <> 0L && kRd64 state 0<bytes> <> kRd64 state 32<bytes> &&
                 rtPreemptCount cpu > kRd64 state 24<bytes>
        tries <- tries + 1
    if not slept then kernelPanic "[PREEMPT-SYNC] spinner was not preempted"

    // Both peers must be gone before the page they read is freed.
    kWr64 state 8<bytes> 1L
    if not (waitRetired sender (deadlineInMs 5000L<ms>)) || not (waitRetired spinner (deadlineInMs 5000L<ms>)) then
        kernelPanic "[PREEMPT-SYNC] peers did not exit"
    endpointRevoke ctl |> ignore
    pageFreeK state
    putS "[PREEMPT-SYNC] PASS deferred=1 endpoint=1 timer=1 spinner_preempted=1\n"

let private preemptTestWaiter (state: KPtr) =
    let cpu = cpuIndex ()
    syncUntil Never (deadlineInMs 50L<ms>) |> ignore
    let spinner = kRd64 state 0<bytes>
    let count = rtPreemptCount cpu
    kWr64 state 8<bytes> 1L
    if spinner > 0L && count > 0L then
        putS "[PREEMPT-TEST] PASS preempted=1 spinner="; putd (int spinner)
        putS " count="; putd (int count); putS " waiter_ok=1\n"
        preemptSyncTest ()
    else
        putS "[PREEMPT-TEST] FAIL spinner="; putd (int spinner)
        putS " count="; putd (int count); nl ()
        kernelPanic "[PREEMPT-TEST] preemption did not fire"

let preemptTestStart () =
    if fwcfgFind "opt/fsc/preempt-test" <> 0 then
        let state = pageAllocK ()
        if state = kptrNull then kernelPanic "[PREEMPT-TEST] alloc"
        kZero state pageBytes
        let hs = heapSize 1048576L<bytes>
        let wp = Rt.spawnWith "preempt-wait" 0 hs 0L<bytes> state preemptTestWaiter
        let sp = Rt.spawnWith "preempt-spin" 0 hs 0L<bytes> state preemptTestSpinner
        if wp = 0<pid> || sp = 0<pid> then kernelPanic "[PREEMPT-TEST] spawn"
        putS "[PREEMPT-TEST] spawned spinner pid="; putd (int sp)
        putS " waiter pid="; putd (int wp); nl ()
