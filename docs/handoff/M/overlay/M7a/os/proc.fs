[<AutoOpen>]
module Proc

// ============================================================================
// LAPIC Timer
// ============================================================================

let lapicBase = (0xFEE <<< 20)  // 0xFEE00000 — avoid sign extension of int literal
let lapicEoi        = lapicBase + 0xB0
let lapicSpurious   = lapicBase + 0xF0
let lapicLvtTimer   = lapicBase + 0x320
let lapicInitCount  = lapicBase + 0x380
let lapicCurrCount  = lapicBase + 0x390
let lapicDivConfig  = lapicBase + 0x3E0
let ia32ApicBaseMsr = 0x1B
let apicGlobalEnable = 1 <<< 11

let apicX2Enable = 1 <<< 10
let mutable lapicWasX2 = 0      // firmware handed this CPU over in x2APIC mode
let mutable lapicMsrBase = 0    // base the firmware had programmed

// All LAPIC access here is xAPIC MMIO at the fixed lapicBase (also baked into
// ISR stubs and the MSI address). Real firmware may hand over in x2APIC mode
// (MMIO then does nothing) or, rarely, with a relocated base, so force xAPIC
// mode at lapicBase: x2APIC -> disabled -> xAPIC is the architected path.
let lapicForceXapic () =
    let apicMsr = cpuReadMsr ia32ApicBaseMsr
    lapicMsrBase <- apicMsr &&& ~~~0xFFF
    let keep = apicMsr &&& 0x100        // BSP flag (read-only, harmless)
    if apicMsr &&& apicX2Enable <> 0 then
        lapicWasX2 <- 1
        cpuWriteMsr ia32ApicBaseMsr (lapicMsrBase ||| keep)
    cpuWriteMsr ia32ApicBaseMsr (lapicBase ||| keep ||| apicGlobalEnable)

let lapicInit () =
    // Enable the local APIC globally; firmware usually leaves this on, but
    // relying on that makes HLT wakeups non-deterministic under QEMU.
    lapicForceXapic ()
    // Enable LAPIC in the spurious interrupt register.
    ptrWrite32 lapicSpurious (0x100 ||| 0xFF)
    // Divide config: divide by 1 (0x0B)
    ptrWrite32 lapicDivConfig 0x0B
    // LVT Timer: vector 48, one-shot mode, unmasked
    ptrWrite32 lapicLvtTimer 48
    ptrWrite32 lapicInitCount 0

let lapicOneShot (count: int) =
    if count > 0 then
        ptrWrite32 lapicLvtTimer 48
        ptrWrite32 lapicInitCount count

// ============================================================================
// IDT — Minimal interrupt descriptor table
// ============================================================================

let mutable idtPage = 0
let mutable isrStubPage = 0

// Write a single IDT entry (16 bytes): interrupt gate, DPL=0, present, code seg 0x08
let mutable currentCS = 0x38  // default to UEFI's typical CS; updated at boot

let idtSetEntry (vector: int) (handler: int) =
    let entry = idtPage + vector * 16
    let offsetLo = handler &&& 0xFFFF
    let offsetMid = (handler >>> 16) &&& 0xFFFF
    let offsetHi = (handler >>> 32) &&& 0xFFFFFFFF
    ptrWrite16 entry offsetLo               // offset 15:0
    ptrWrite16 (entry + 2) currentCS        // code segment selector
    ptrWrite8 (entry + 4) 0                 // IST = 0
    ptrWrite8 (entry + 5) 0x8E             // type_attr: present, DPL=0, interrupt gate (0x8E)
    ptrWrite16 (entry + 6) offsetMid        // offset 31:16
    ptrWrite32 (entry + 8) offsetHi         // offset 63:32
    ptrWrite32 (entry + 12) 0              // reserved

let idtInit () =
    idtPage <- pageAllocContiguous 1   // 256 entries * 16 bytes = 4096
    isrStubPage <- pageAllocContiguous 1
    if idtPage = 0 || isrStubPage = 0 then ()
    else
        // Zero IDT
        let mutable i = 0
        while i < 4096 do
            ptrWrite64 (idtPage + i) 0
            i <- i + 8

        // Write LAPIC timer ISR stub at isrStubPage (vector 48)
        // LAPIC EOI = write 0 to 0xFEE000B0
        // Use movabs rcx, imm64 for 64-bit address
        let stub = isrStubPage
        let eoiAddr = lapicBase + 0xB0
        // Write the imm64 bytes for EOI address first
        let b0 = eoiAddr &&& 0xFF
        let b1 = (eoiAddr >>> 8) &&& 0xFF
        let b2 = (eoiAddr >>> 16) &&& 0xFF
        let b3 = (eoiAddr >>> 24) &&& 0xFF
        // Stub: push rax; push rcx; movabs rcx,eoiAddr; xor eax,eax; mov [rcx],eax; pop rcx; pop rax; iretq
        let bytes = [| 0x50; 0x51;                         // push rax; push rcx
                       0x48; 0xB9; b0; b1; b2; b3; 0; 0; 0; 0;  // movabs rcx, eoiAddr
                       0x31; 0xC0;                         // xor eax, eax
                       0x89; 0x01;                         // mov [rcx], eax
                       0x59; 0x58;                         // pop rcx; pop rax
                       0x48; 0xCF |]                       // iretq
        let mutable bi = 0
        while bi < Array.length bytes do
            ptrWrite8 (stub + bi) bytes.[bi]
            bi <- bi + 1

        // Set IDT entry for vector 48
        idtSetEntry 48 stub

        // Build IDTR: [limit:16][base:64] = 10 bytes, must be in memory
        // isrStubPage layout: +0 timer stub, +64/+128 net MSI-X stubs (net.fs),
        // +256 IDTR (also read by AP boot, ap.fs), +512 xHCI stub (xhci.fs).
        let idtr = isrStubPage + 256  // use space in stub page (after stub code)
        ptrWrite16 idtr 4095          // limit = 256*16 - 1
        ptrWrite64 (idtr + 2) idtPage // base
        cpuLidt idtr

// ============================================================================
// Raw-code helpers: RFLAGS read, BSP boot-stack switch
// ============================================================================

// A raw stub is called through a fake closure [0][codePtr]. callClosure1
// returns the stub's RAX; callClosure0 always returns 0 (its codegen ends
// with xor eax,eax), so value-returning stubs must use callClosure1.
let mutable cpuFlagsClosure = 0

let cpuFlagsInit () =
    spinLock ipcInitLock
    let pg = if cpuFlagsClosure = 0 then pageAllocContiguous 1 else 0
    if pg <> 0 then
        ptrWrite64 pg 0
        ptrWrite64 (pg + 8) (pg + 16)
        ptrWrite8 (pg + 16) 0x9C   // pushfq
        ptrWrite8 (pg + 17) 0x58   // pop rax
        ptrWrite8 (pg + 18) 0xC3   // ret
        cpuFlagsClosure <- pg
    spinUnlock ipcInitLock

// Current RFLAGS (0 before the page allocator is up).
let cpuReadFlags () : int =
    if cpuFlagsClosure = 0 then cpuFlagsInit ()
    if cpuFlagsClosure = 0 then 0 else callClosure1 cpuFlagsClosure 0

let cpuIfEnabled () : int = (cpuReadFlags () >>> 9) &&& 1

// Boot (BSP / PID 0) stack. UEFI hands us its own stack of unknown size, and
// fsc frames run up to ~40KB, so early in boot kernel.fs switches RSP to a
// kernel-owned 1 MiB stack with a canary page below it. The switch must be a
// callClosure0 made directly from kernel.fs top-level code: the stub pops its
// return address, loads the new RSP and jumps back, so the *caller* keeps
// running on the new stack (its own locals stay RBP-relative on the old one).
// Done inside a helper function, the helper's epilogue (mov rsp, rbp) would
// undo it.
let bootStackPages = 256
let bootStackCanary = (0x5AFEC0DE <<< 32) ||| 0x0B0075
let mutable bootStackGuard = 0      // canary page
let mutable bootStackLow = 0        // lowest usable byte
let mutable bootStackHigh = 0       // deepest use seen (bytes)
let mutable bootStackOverflowed = 0

let bootStackLimit () = bootStackLow + bootStackPages * 4096

let stackCanaryFill (lo: int) (hi: int) (canary: int) =
    let mutable a = lo
    while a < hi do
        ptrWrite64 a canary
        a <- a + 8

// Lowest address in [lo, hi) whose canary was overwritten (hi if none).
let stackCanaryLowest (lo: int) (hi: int) (canary: int) : int =
    let mutable a = lo
    let mutable found = hi
    while a < hi do
        if ptrRead64 a <> canary then
            found <- a
            a <- hi
        else
            a <- a + 8
    found

let bootStackEmitStub (stub: int) (top: int) =
    ptrWrite64 stub 0
    ptrWrite64 (stub + 8) (stub + 16)
    ptrWrite8 (stub + 16) 0x58          // pop rax          (our return address)
    ptrWrite8 (stub + 17) 0x48          // movabs rsp, top
    ptrWrite8 (stub + 18) 0xBC
    ptrWrite64 (stub + 19) top
    ptrWrite8 (stub + 27) 0xFF          // jmp rax
    ptrWrite8 (stub + 28) 0xE0

// Allocates guard + stack + stub page; returns the fake closure to pass to
// callClosure0 (0 on failure: then stay on the UEFI stack).
let bootStackPrepare () : int =
    let g = pageAllocContiguous (bootStackPages + 2)
    if g = 0 then 0
    else
        bootStackGuard <- g
        bootStackLow <- g + 4096
        let lim = bootStackLimit ()
        stackCanaryFill g lim bootStackCanary
        bootStackEmitStub lim (lim - 16)
        lim

let bootStackReportOverflow () =
    if bootStackOverflowed = 0 then
        bootStackOverflowed <- 1
        putS "[BOOT] STACK OVERFLOW: boot stack ran into its guard page\n"
        kernelPanic "boot stack overflow (canary page overwritten)"

let bootStackCheck () =
    if bootStackGuard <> 0 then
        let lim = bootStackLimit ()
        let low = stackCanaryLowest bootStackGuard lim bootStackCanary
        let used = lim - low
        if used > bootStackHigh then
            bootStackHigh <- used
            putS "[BOOT] stack high-water="
            putd used
            putS " of "
            putd (bootStackPages * 4096)
            putS " bytes\n"
        if low < bootStackLow then bootStackReportOverflow ()

// ============================================================================
// TSC Calibration
// ============================================================================

// Calibration: store scaled ratio (x256) for precision
let mutable tscPerLapicX256 = 0

let mutable calibTscElapsed = 0
let mutable calibLapicElapsed = 0

let calibrateTsc () =
    // Use a large countdown to get a precise ratio
    // Start LAPIC counting from 10M ticks
    let initCount = 10000000
    ptrWrite32 lapicInitCount initCount
    let tsc0 = cpuRdtsc ()
    // Busy-wait until LAPIC counts down to ~0 (or close to it)
    let target = 1000  // stop near the end
    let mutable curr = ptrRead32 lapicCurrCount
    while curr > target do
        cpuPause ()
        curr <- ptrRead32 lapicCurrCount
    let tsc1 = cpuRdtsc ()
    let lapicFinal = ptrRead32 lapicCurrCount
    calibTscElapsed <- tsc1 - tsc0
    calibLapicElapsed <- initCount - lapicFinal
    if calibLapicElapsed > 0 then
        // Store ratio * 256 to avoid integer truncation
        tscPerLapicX256 <- (calibTscElapsed * 256) / calibLapicElapsed
    // Stop LAPIC timer
    ptrWrite32 lapicInitCount 0

// ---------------------------------------------------------------------------
// Absolute TSC rate (for real-time delays such as INIT-SIPI-SIPI): ~10 ms
// measured against the ACPI PM timer (3.579545 MHz, from the FADT), else
// PIT channel 2 (1.193182 MHz, gated through port 0x61). 0 = unknown.
// ---------------------------------------------------------------------------
let mutable tscPerUs = 0
let mutable tscCalibSource = 0   // 1 = ACPI PM timer, 2 = PIT, 0 = none

let pmTimerMask () = if acpiPmTmr32 = 1 then (1 <<< 32) - 1 else 0xFFFFFF

// TSC ticks across 35795 PM-timer ticks (10 ms), or 0 on timeout
let tscMeasurePm () =
    let mask = pmTimerMask ()
    let p0 = portIn32 acpiPmTmrPort &&& mask
    let t0 = cpuRdtsc ()
    let mutable elapsed = 0
    let mutable guard = 0
    while elapsed < 35795 && guard < 100000000 do
        elapsed <- ((portIn32 acpiPmTmrPort &&& mask) - p0) &&& mask
        guard <- guard + 1
    if elapsed >= 35795 then cpuRdtsc () - t0 else 0

// TSC ticks across a PIT channel-2 one-shot of 11932 ticks (10 ms), or 0
let tscMeasurePit () =
    let gate = portIn8 0x61
    portOut8 0x61 ((gate &&& 0xFD) ||| 0x01)   // speaker off, gate on
    portOut8 0x43 0xB0                          // ch2, lo/hi, mode 0, binary
    portOut8 0x42 (11932 &&& 0xFF)
    portOut8 0x42 (11932 >>> 8)
    let t0 = cpuRdtsc ()
    let mutable guard = 0
    while (portIn8 0x61 &&& 0x20) = 0 && guard < 100000000 do
        guard <- guard + 1
    let t1 = cpuRdtsc ()
    portOut8 0x61 gate
    if guard < 100000000 then t1 - t0 else 0

// ---------------------------------------------------------------------------
// Full CPUID (the cpuCpuid intrinsic only returns ECX): a raw stub called as
// callClosure1 stub leaf; it stores EAX/EBX/ECX/EDX at stub+16..+28.
//   push rbx; mov eax,esi; xor ecx,ecx; cpuid; mov [rdi+16],eax;
//   mov [rdi+20],ebx; mov [rdi+24],ecx; mov [rdi+28],edx; pop rbx; ret
let mutable cpuidStub = 0
let cpuidStubBytes = [| 0x53; 0x89; 0xF0; 0x31; 0xC9; 0x0F; 0xA2; 0x89; 0x47; 0x10;
                        0x89; 0x5F; 0x14; 0x89; 0x4F; 0x18; 0x89; 0x57; 0x1C; 0x5B; 0xC3 |]

let cpuidQuery (leaf: int) =
    if cpuidStub = 0 then
        let pg = pageAllocContiguous 1
        if pg <> 0 then
            let mutable i = 0
            while i < Array.length cpuidStubBytes do
                ptrWrite8 (pg + 64 + i) cpuidStubBytes.[i]
                i <- i + 1
            ptrWrite64 (pg + 8) (pg + 64)
            cpuidStub <- pg
    if cpuidStub <> 0 then
        let _ = callClosure1 cpuidStub leaf
        ()

let cpuidEax () = if cpuidStub = 0 then 0 else ptrRead32 (cpuidStub + 16)
let cpuidEbx () = if cpuidStub = 0 then 0 else ptrRead32 (cpuidStub + 20)
let cpuidEcx () = if cpuidStub = 0 then 0 else ptrRead32 (cpuidStub + 24)
let cpuidEdx () = if cpuidStub = 0 then 0 else ptrRead32 (cpuidStub + 28)

let mutable tscInvariant = 0     // CPUID 0x80000007 EDX bit 8
let mutable tscCpuidHz = 0       // from CPUID 0x15 (crystal x ratio), 0 = n/a
let mutable tscCpuidMhz16 = 0    // CPUID 0x16 EAX base MHz, 0 = n/a

let tscCpuidProbe () =
    cpuidQuery 0
    let maxBasic = cpuidEax ()
    let ext = 0x8000 <<< 16
    cpuidQuery ext
    let maxExt = cpuidEax ()
    if maxExt >= ext + 7 && maxExt < ext + 0x100 then
        cpuidQuery (ext + 7)
        tscInvariant <- (cpuidEdx () >>> 8) &&& 1
    if maxBasic >= 0x15 then
        cpuidQuery 0x15
        let den = cpuidEax ()
        let num = cpuidEbx ()
        let crystal = cpuidEcx ()
        if den <> 0 && num <> 0 && crystal <> 0 then tscCpuidHz <- (crystal * num) / den
    if maxBasic >= 0x16 then
        cpuidQuery 0x16
        tscCpuidMhz16 <- cpuidEax () &&& 0xFFFF

// ---------------------------------------------------------------------------
// HPET (ACPI "HPET" table): main counter as a clock source
let mutable hpetBase = 0
let mutable hpetPeriodFs = 0     // femtoseconds per tick

let hpetInit () =
    if acpiHpet <> 0 && hpetBase = 0 then
        let b = ptrRead64 (acpiHpet + 44)
        if ptrRead8 (acpiHpet + 40) = 0 && b <> 0 then
            let per = (ptrRead64 b >>> 32) &&& 0xFFFFFFFF
            if per > 0 && per <= 100000000 then        // <= 100 ns (spec)
                hpetBase <- b
                hpetPeriodFs <- per
                let cfg = ptrRead64 (b + 0x10)
                ptrWrite64 (b + 0x10) (cfg ||| 1)       // ENABLE_CNF

let hpetCounter () = if hpetBase = 0 then 0 else ptrRead64 (hpetBase + 0xF0)

// TSC ticks across 10 ms of HPET, or 0
let tscMeasureHpet () =
    if hpetBase = 0 then 0
    else
        let ticks = (10000 * 1000000000) / hpetPeriodFs      // 10 ms in HPET ticks
        let h0 = hpetCounter ()
        let t0 = cpuRdtsc ()
        let mutable guard = 0
        while hpetCounter () - h0 < ticks && guard < 100000000 do
            guard <- guard + 1
        if guard < 100000000 then cpuRdtsc () - t0 else 0

// Source order: CPUID 0x15 (exact on Intel) -> HPET -> ACPI PM timer -> PIT
// -> CPUID 0x16 nominal MHz. tscCalibSource: 1 PM, 2 PIT, 3 HPET, 4 CPUID.15,
// 5 CPUID.16, 0 none.
let tscCalibrateMeasured () =
    let viaHpet = tscMeasureHpet ()
    if viaHpet > 0 then
        tscPerUs <- viaHpet / 10000
        tscCalibSource <- 3
    else
        let viaPm = if acpiPmTmrPort <> 0 then tscMeasurePm () else 0
        if viaPm > 0 then
            tscPerUs <- viaPm / 10000
            tscCalibSource <- 1
        else
            let viaPit = tscMeasurePit ()
            if viaPit > 0 then
                tscPerUs <- viaPit / 10000
                tscCalibSource <- 2

let tscCalibrateAbs () =
    tscCpuidProbe ()
    hpetInit ()
    if tscCpuidHz > 0 then
        tscPerUs <- tscCpuidHz / 1000000
        tscCalibSource <- 4
    else tscCalibrateMeasured ()
    if tscCalibSource = 0 && tscCpuidMhz16 > 0 then
        tscPerUs <- tscCpuidMhz16
        tscCalibSource <- 5

// Busy-wait about `us` microseconds (crude loop if the TSC rate is unknown)
let delayUs (us: int) =
    if tscPerUs > 0 then
        let target = cpuRdtsc () + us * tscPerUs
        while cpuRdtsc () < target do
            cpuPause ()
    else
        let mutable i = 0
        while i < us * 1000 do
            i <- i + 1

let tscToLapic (tscDelta: int) =
    if tscPerLapicX256 > 0 then (tscDelta * 256) / tscPerLapicX256
    else 1000000

// ============================================================================
// SMP: Per-CPU state
// ============================================================================

// CPUs brought up (BSP included); more than this in the MADT stay parked.
let maxCpus = 8
let perCpuEntrySize = 64  // bytes per CPU entry, indexed by LAPIC ID (0-255)
let perCpuTableBytes = 256 * perCpuEntrySize
// Per-CPU layout:
//  +0:  currentPid (8)
//  +8:  idleSaveRSP (8)
//  +16: idleSaveRBP (8)
//  +24: idleSaveRBX (8)
//  +32: idleCtxPtr (8)
//  +40: hasLock (4) + padding (4)
//  +48: lastSched (8)
//  +56: (reserved 8)

let mutable perCpuTable = 0

let getLapicId () =
    (ptrRead32 (lapicBase + 0x20)) >>> 24

let getMyPid () = ptrRead64 (perCpuTable + getLapicId () * perCpuEntrySize)
let setMyPid (pid: int) = ptrWrite64 (perCpuTable + getLapicId () * perCpuEntrySize) pid

// LAPIC ID of the BSP (usually, but not necessarily, 0 on real machines)
let mutable bspLapicId = 0
let onBsp () = if getLapicId () = bspLapicId then 1 else 0

let mutable procSpawnLock = 0     // perCpuInit (lock page + 192)

let perCpuInit () =
    bspLapicId <- getLapicId ()
    perCpuTable <- pageAllocContiguous (perCpuTableBytes / 4096)
    if perCpuTable <> 0 then
        memzero perCpuTable perCpuTableBytes
    // Allocate lock page (separate cache lines)
    let lockPage = pageAllocContiguous 1
    if lockPage <> 0 then
        memzero lockPage 4096
        schedLock <- lockPage
        pageAllocLock <- lockPage + 64
        msgAllocLock <- lockPage + 128
        procSpawnLock <- lockPage + 192
        ipcInitLock <- lockPage + 256
        gcCopyLock <- lockPage + 320
    // shared runtime state set up while boot is still single-threaded
    bufInit ()
    cpuFlagsInit ()

// ============================================================================
// Process table
// ============================================================================

[<Literal>]
let PROC_FREE = 0
[<Literal>]
let PROC_READY = 1
[<Literal>]
let PROC_RUNNING = 2
[<Literal>]
let PROC_SLEEPING = 3
[<Literal>]
let PROC_DEAD = 4
[<Literal>]
let PROC_YIELDING = 5

let maxProcs = 64   // track M: dozens of small-heap procs (descriptor table = 1 page)
let procEntrySize = 64  // bytes per process descriptor

// Offsets within a process descriptor
[<Literal>]
let procSaveRSP = 0
[<Literal>]
let procSaveRBP = 8
[<Literal>]
let procSaveRBX = 16
[<Literal>]
let procCtxPtr = 24
[<Literal>]
let procState = 32
[<Literal>]
let procWakeDeadline = 40
[<Literal>]
let procStackBase = 48
[<Literal>]
let procHeapFromBase = 56

let mutable procTable = 0
let mutable currentPid = 0

let procDesc (pid: int) = procTable + pid * procEntrySize

let procTableInit () =
    let pages = ((maxProcs * procEntrySize) + 4095) / 4096
    procTable <- pageAllocContiguous pages
    if procTable <> 0 then
        // Zero all entries
        let mutable i = 0
        while i < maxProcs * procEntrySize do
            ptrWrite64 (procTable + i) 0
            i <- i + 8
        // PID 0 = kernel/scheduler, mark as running
        ptrWrite64 (procDesc 0 + procState) PROC_RUNNING
        // Store the kernel's context pointer (R14) so processes can switch back
        ptrWrite64 (procDesc 0 + procCtxPtr) (ctxSelfAddr ())

// ============================================================================
// Process spawn
// ============================================================================

// Global used to pass closure pointer to new process
let mutable newProcessClosure = 0

// Called when a spawned process's closure returns.
// Marks itself dead and switches back to the scheduler.
// BSP: acquires schedLock, transfers to scheduler.
// AP: no lock needed (DEAD not schedulable, so no race).
let processExit () =
    gcRunAllCleaners ()       // release the bufs this proc still owns
    let myPid = getMyPid ()
    let d = procDesc myPid
    ptrWrite64 (d + procSaveRBX) ((0xDEAD <<< 20) ||| 0xDEAD)   // procExitMagic: reaper waits
    let cpuId = getLapicId ()
    if cpuId = bspLapicId then
        spinLock schedLock
        ptrWrite64 (d + procState) PROC_DEAD
        let schedD = procDesc 0
        let schedCtx = ptrRead64 (schedD + procCtxPtr)
        currentPid <- 0
        setMyPid 0
        // schedLock transfers to scheduler (it will inherit the held lock)
        processSwitch (d + procSaveRSP) (schedD + procSaveRSP) schedCtx
    else
        // AP: set DEAD (not schedulable, no race), no lock needed
        ptrWrite64 (d + procState) PROC_DEAD
        let save = perCpuTable + cpuId * perCpuEntrySize + 8
        let ctx = ptrRead64 (perCpuTable + cpuId * perCpuEntrySize + 32)
        setMyPid 0
        processSwitch (d + procSaveRSP) save ctx
    ()

// Find a free process slot
let procFindFree () =
    let mutable i = 1  // skip PID 0 (scheduler)
    let mutable found = -1
    while i < maxProcs && found = -1 do
        if ptrRead64 (procDesc i + procState) = PROC_FREE then
            found <- i
        i <- i + 1
    found

let procStackPages = 256
let procStackCanary = (0x5AFEC0DE <<< 32) ||| 0x057AC
let mutable procStackOverflowPid = 0

// Canary over the lowest stack page, past the trampoline (stackBase+64..+4096).
let procStackCanaryFill (stackBase: int) =
    stackCanaryFill (stackBase + 64) (stackBase + 4096) procStackCanary

let procStackReport (pid: int) =
    if procStackOverflowPid = 0 then
        procStackOverflowPid <- pid
        putS "[PROC] STACK OVERFLOW: pid="
        putd pid
        putS " ran into the bottom page of its stack\n"
        kernelPanic "process stack overflow (canary page overwritten)"

// Called by the scheduler after a process switches back: checks the top 64
// bytes of the process's canary page (the first part an overflow reaches).
let procStackCheck (pid: int) =
    let base_ = ptrRead64 (procDesc pid + procStackBase)
    if base_ <> 0 then
        let low = stackCanaryLowest (base_ + 4096 - 64) (base_ + 4096) procStackCanary
        if low < base_ + 4096 then procStackReport pid

// ---------------------------------------------------------------------------
// Spawn with a per-process heap (track M). The heap starts small and grows on
// pressure (ipc.fs gcHookBody); bulk data belongs in bufs, not here.
//   spawnWith heapBytes stackPages budgetUs f
//     heapBytes  initial semispace (0 = gcMinHeapBytes, 16 KiB)
//     stackPages stack size in pages (0 = procStackPages)
//     budgetUs   GC pause budget in microseconds (0 = none): latency-critical
//                procs also collect whenever they block with garbage pending
// A process that spawns gets its closure graph copied into the child's heap
// (gcCopyGraph); kernel-made closures stay in the kernel heap, which never
// collects. Dead slots are reaped (heap, stack, ctx, cleaner pages freed) by
// the next spawn or procReapDead; processExit first runs the proc's cleaners,
// which releases the bufs it still owns.
// ---------------------------------------------------------------------------
[<Literal>]
let PROC_SPAWNING = 6
let procCleanerPages = 2
let procExitMagic = (0xDEAD <<< 20) ||| 0xDEAD
let mutable procSpawned = 0
let mutable procReaped = 0
let mutable procCopiedBytes = 0

let procReapSlot (pid: int) =
    let d = procDesc pid
    let ctx = ptrRead64 (d + procCtxPtr)
    if ctx <> 0 then
        // buf references the dead proc still owns (grants it never took)
        if ptrRead64 (ctx + gstBase + gstSerial + 8) = ringSerialMagic then
            bufCapSweep (ptrRead64 (ctx + gstBase + gstSerial))
        ipcClearProc pid
        gcHeapFree ctx
        gcFreeRegion (ptrRead64 (ctx + ctxCleanerTableBase)) (procCleanerPages * 4096)
        let sb = ptrRead64 (d + procStackBase)
        if sb <> 0 then gcFreeRegion sb (ptrRead64 (ctx + gstBase + gstStackPages) * 4096)
        pageFree ctx
    memzero d procEntrySize
    procReaped <- procReaped + 1

// A DEAD proc is reapable once processSwitch has stored its registers (the
// last store overwrites the exit magic in the RBX slot): its stack is idle.
let procReapDead () =
    spinLock schedLock
    let mutable i = 1
    while i < maxProcs do
        let d = procDesc i
        if ptrRead64 (d + procState) = PROC_DEAD && ptrRead64 (d + procSaveRBX) <> procExitMagic then
            procReapSlot i
        i <- i + 1
    spinUnlock schedLock

let procClaimSlot () : int =
    spinLock procSpawnLock
    let pid = procFindFree ()
    if pid <> -1 then ptrWrite64 (procDesc pid + procState) PROC_SPAWNING
    spinUnlock procSpawnLock
    pid

let procCopyKernelTables (ctx: int) =
    let copyCtxField off = ptrWrite64 (ctx + off) (ctxRead64 off)
    copyCtxField ctxTypeDescTable
    copyCtxField ctxTypeDescCount
    copyCtxField ctxStackMapTable
    copyCtxField ctxStackMapCount
    copyCtxField ctxFuncTableBase
    copyCtxField ctxFuncTableCount
    copyCtxField ctxBuiltinTableBase
    copyCtxField ctxBuiltinTableCount
    copyCtxField ctxFuncGcInfoBase
    copyCtxField ctxFuncGcInfoCount
    copyCtxField ctxCodeBaseAddr
    copyCtxField ctxGcTrampoline

// ctx page with heap fields, tables and cleaner table; 0 on failure.
let procMakeCtx (pid: int) (heapSize: int) : int =
    let ctx = pageAllocContiguous 1
    if ctx = 0 then 0
    else
        memzero ctx 4096
        ptrWrite64 (procDesc pid + procCtxPtr) ctx
        let fromBase = pageAllocContiguous (heapSize / 4096)
        let toBase = pageAllocContiguous (heapSize / 4096)
        ptrWrite64 (ctx + ctxYoungFromBase) fromBase
        ptrWrite64 (ctx + ctxYoungToBase) toBase
        ptrWrite64 (ctx + ctxYoungSize) heapSize
        ptrWrite64 (ctx + ctxAllocPtr) fromBase
        ptrWrite64 (ctx + ctxAllocEnd) (fromBase + heapSize)
        procCopyKernelTables ctx
        let cleanerPage = pageAllocContiguous procCleanerPages
        ptrWrite64 (ctx + ctxCleanerTableBase) cleanerPage
        if cleanerPage <> 0 then
            memzero cleanerPage (procCleanerPages * 4096)
            ptrWrite64 (ctx + ctxCleanerTableCap) (procCleanerPages * 256)
        if fromBase = 0 || toBase = 0 || cleanerPage = 0 then 0
        else
            gcHeapSetup ctx pid fromBase heapSize
            ctx

// Entry trampoline at the stack base:
//   mov rdi, rbx; mov r11, [rdi+8]; push rbp; mov rbp, rsp; call r11; hlt; jmp -2
let procWriteTramp (tramp: int) =
    let trampBytes = [| 0x48; 0x89; 0xDF; 0x4C; 0x8B; 0x5F; 0x08; 0x55;
                        0x48; 0x89; 0xE5; 0x41; 0xFF; 0xD3; 0xF4; 0xEB; 0xFD |]
    let mutable ti = 0
    while ti < Array.length trampBytes do
        ptrWrite8 (tramp + ti) trampBytes.[ti]
        ti <- ti + 1

// Place the entry closure: a process parent's closure graph is copied into
// the child's from-space. Returns the closure address for the child, 0 = fail.
let procPlaceClosure (ctx: int) (closureAddr: int) : int =
    let lo = ctxRead64 ctxYoungFromBase
    // from-space only: during a pending resize ctxYoungSize is the new size,
    // and a shrink then left objects above lo + size uncopied (the child ran
    // on the parent's closure graph: shared objects, no BufRef adoption)
    let hi = lo + gcFromSize (ctxSelfAddr ())
    if getMyPid () = 0 || closureAddr < lo || closureAddr >= hi then closureAddr
    else
        let fromBase = ptrRead64 (ctx + ctxYoungFromBase)
        let size = ptrRead64 (ctx + ctxYoungSize)
        let freeCell = ctx + gstBase + gstSmId     // scratch until the first GC
        // gcCopyTable/Count/ChildCtx are shared scratch: one spawn copy at a time
        spinLock gcCopyLock
        gcCopyChildCtx <- ctx
        let r = gcCopyGraph closureAddr lo hi fromBase (fromBase + size - gcGap) freeCell
        spinUnlock gcCopyLock
        let used = ptrRead64 freeCell
        ptrWrite64 (ctx + ctxAllocPtr) used
        ptrWrite64 (ctx + gstBase + gstPostAp) used
        procCopiedBytes <- procCopiedBytes + (used - fromBase)
        r

let mutable procSerial = 0

let procSpawnInto (pid: int) (heapBytes: int) (stackPages: int) (budgetUs: int) (f: unit -> unit) : int =
    let d = procDesc pid
    let hb0 = if heapBytes <= 0 then gcMinHeapBytes else heapBytes
    let heapSize = ((hb0 + 4095) / 4096) * 4096
    let ctx = procMakeCtx pid heapSize
    if ctx = 0 then -1
    else
    spinLock procSpawnLock
    procSerial <- procSerial + 1
    ptrWrite64 (ctx + gstBase + gstSerial) procSerial
    ptrWrite64 (ctx + gstBase + gstSerial + 8) ringSerialMagic
    let ser = procSerial
    spinUnlock procSpawnLock
    ipcSetProcSerial pid ser
    gcSetBudgetUs ctx budgetUs tscPerUs
    let sp = if stackPages <= 0 then procStackPages else stackPages
    let stackBase = pageAllocContiguous sp
    if stackBase = 0 then -1
    else
    ptrWrite64 (d + procStackBase) stackBase
    ptrWrite64 (ctx + gstBase + gstStackPages) sp
    procStackCanaryFill stackBase
    procWriteTramp stackBase
    let wrapper () =
        f ()
        processExit ()
    let closureAddr = procPlaceClosure ctx (objAddr wrapper)
    if closureAddr = 0 then
        putS "[SPAWN] closure graph too big for the child heap\n"
        -1
    else
    // Stack layout matches processSwitch: [top] resume addr, R15=0, R13=0
    let newSP = stackBase + sp * 4096 - 24
    ptrWrite64 newSP stackBase
    ptrWrite64 (newSP + 8) 0
    ptrWrite64 (newSP + 16) 0
    ptrWrite64 (d + procSaveRSP) newSP
    ptrWrite64 (d + procSaveRBP) 0
    ptrWrite64 (d + procSaveRBX) closureAddr
    ptrWrite64 (d + procWakeDeadline) 0
    ptrWrite64 (d + procHeapFromBase) (ptrRead64 (ctx + ctxYoungFromBase))
    procSpawned <- procSpawned + 1
    cpuMfence ()
    ptrWrite64 (d + procState) PROC_READY
    pid

let spawnWith (heapBytes: int) (stackPages: int) (budgetUs: int) (f: unit -> unit) : int =
    if gcShimPage = 0 then gcHeapInit ()
    if kIsNull bufTable then bufInit ()
    procReapDead ()
    let pid = procClaimSlot ()
    if pid = -1 then -1
    else
        let r = procSpawnInto pid heapBytes stackPages budgetUs f
        if r = -1 then
            spinLock schedLock
            procReapSlot pid
            spinUnlock schedLock
        r

let spawn (f: unit -> unit) : int = spawnWith 0 0 0 f

// Is the proc that created ring rb still alive (the same incarnation: its
// spawn serial matches a live proc's)? Kernel-created rings are always alive. For
// servers: write a reply to a dead client's ring and the message leaks (or
// lands in a reused ring); check first and msgRelease instead.
let ringOwnerAlive (rb: int) : int =
    let ser = ringOwnerSerial rb
    let mutable alive = if ser = 0 then 1 else 0
    let mutable i = 1
    while alive = 0 && i < maxProcs do
        let d = procDesc i
        let st = ptrRead64 (d + procState)
        let ctx = ptrRead64 (d + procCtxPtr)
        if ctx <> 0 && st <> PROC_FREE && st <> PROC_DEAD then
            if ptrRead64 (ctx + gstBase + gstSerial) = ser then alive <- 1
        i <- i + 1
    alive

// ============================================================================
// No callbacks between processes (enforcement). Procs interact only through
// rings and buf handles; no proc ever runs a closure belonging to another
// proc (or to the kernel). Two checks:
//  * xheapCheckCall (objAddr f) site -- before calling a stored closure:
//    the closure must lie in the caller's own GC heap (a kernel boot-heap
//    closure belongs to pid 0). Otherwise: [XHEAP] cross-proc call.
//  * xheapCheck v site -- at a store into shared state (global, table,
//    ring): a pointer into a proc's GC heap there dangles after that proc's
//    next collection and is how a cross-proc call starts. Kernel boot-heap
//    values (never move), buf handles and plain ints pass.
// xheapPanic = 1 halts at the first violation. Compiler-emitted store checks
// for module-level mutables (debug builds) are requested from track K.
// ============================================================================
let mutable xheapOn = 1
let mutable xheapPanic = 0
let mutable xheapErrors = 0

let xheapInHeap (ctx: int) (v: int) : int =
    let sz = ptrRead64 (ctx + ctxYoungSize)
    let a = ptrRead64 (ctx + ctxYoungFromBase)
    let b = ptrRead64 (ctx + ctxYoungToBase)
    let inA = if v >= a && v < a + gcFromSize ctx then 1 else 0
    let inB = if v >= b && v < b + sz then 1 else 0
    inA ||| inB

// pid whose GC heap holds v: 0 = kernel boot heap, -1 = no GC heap
let xheapOwner (v: int) : int =
    let mutable owner = -1
    let mutable i = 0
    while i < maxProcs do
        let st = ptrRead64 (procDesc i + procState)
        let ctx = ptrRead64 (procDesc i + procCtxPtr)
        let live = if (i = 0 || (st <> PROC_FREE && st <> PROC_DEAD)) && ctx <> 0 then 1 else 0
        if live = 1 && owner < 0 then
            if xheapInHeap ctx v = 1 then owner <- i
        i <- i + 1
    owner

let xheapReport (what: string) (v: int) (site: string) (owner: int) =
    xheapErrors <- xheapErrors + 1
    putS "[XHEAP] "
    putS what
    putS " at "
    putS site
    putS " value="
    putx v
    putS " owner pid "
    putd owner
    putS " current pid "
    putd (getMyPid ())
    putS " -- procs talk only through rings and buf handles\n"
    if xheapPanic = 1 then
        cpuCli ()
        while true do cpuHlt ()

let xheapCheck (v: int) (site: string) =
    if xheapOn = 1 then
        let o = xheapOwner v
        if o > 0 then xheapReport "proc-heap pointer stored in shared state" v site o

let xheapCheckCall (cl: int) (site: string) =
    if xheapOn = 1 then
        let o = xheapOwner cl
        if o >= 0 && o <> getMyPid () then xheapReport "cross-proc call" cl site o

// One line of heap/GC stats for a live proc (ctx from its descriptor).
let procHeapLine (pid: int) =
    let ctx = ptrRead64 (procDesc pid + procCtxPtr)
    if ctx <> 0 then
        if pid = getMyPid () then gcAccount ctx   // accumulators are owner-only
        putS "[HEAP] pid="
        putd pid
        putS " semi="
        putd (ptrRead64 (ctx + ctxYoungSize) / 1024)
        putS "K live="
        putd (gcStatAt ctx gstLastLive)
        putS " maxlive="
        putd (gcStatAt ctx gstMaxLive)
        putS " gcs="
        putd (gcStatAt ctx gstCount)
        putS " idle="
        putd (gcStatAt ctx gstIdle)
        putS " grow="
        putd (gcStatAt ctx gstGrows)
        putS " p50="
        putd (gcPausePct ctx 50)
        putS " p99="
        putd (gcPausePct ctx 99)
        putS " max="
        putd (gcStatAt ctx gstMax)
        putS " hotmax="
        putd (gcStatAt ctx gstHotMax)
        putS " big="
        putd (gcStatAt ctx gstBigCount)
        putS "/"
        putd (gcStatAt ctx gstBigMax)
        putS " budget="
        putd (gcStatAt ctx gstBudget)
        putS " over="
        putd (gcStatAt ctx gstOver)
        putS " livewarn="
        putd (gcStatAt ctx gstLiveWarn)
        putS " noprog="
        putd (gcStatAt ctx gstNoProg)
        putS " shrink="
        putd (gcStatAt ctx gstShrinks)
        gcHeapLineExtra ctx
        nl ()

let procHeapDump () =
    let mutable i = 1
    while i < maxProcs do
        let st = ptrRead64 (procDesc i + procState)
        if st <> PROC_FREE && st <> PROC_DEAD then procHeapLine i
        i <- i + 1
    putS "[HEAP] spawned="
    putd procSpawned
    putS " reaped="
    putd procReaped
    putS " closure-copied="
    putd procCopiedBytes
    putS " cyc/livebyte x256="
    putd (gcCyclesPerLiveByteX256 ())
    nl ()

// ============================================================================
// Timer priority queue (min-heap, raw memory)
// ============================================================================

let timerMaxEntries = 64
let mutable timerCount = 0
let mutable timerDeadlinesBase = 0  // array of int64 deadlines
let mutable timerPidsBase = 0       // parallel array of int64 pids

let timerInit () =
    timerDeadlinesBase <- pageAllocContiguous 1
    timerPidsBase <- pageAllocContiguous 1
    if timerDeadlinesBase <> 0 then
        let mutable i = 0
        while i < timerMaxEntries * 8 do
            ptrWrite64 (timerDeadlinesBase + i) 0
            ptrWrite64 (timerPidsBase + i) 0
            i <- i + 8

let timerParent (i: int) = (i - 1) / 2
let timerLeft (i: int) = 2 * i + 1
let timerRight (i: int) = 2 * i + 2

let timerSwap (i: int) (j: int) =
    let di = ptrRead64 (timerDeadlinesBase + i * 8)
    let dj = ptrRead64 (timerDeadlinesBase + j * 8)
    let pi = ptrRead64 (timerPidsBase + i * 8)
    let pj = ptrRead64 (timerPidsBase + j * 8)
    ptrWrite64 (timerDeadlinesBase + i * 8) dj
    ptrWrite64 (timerDeadlinesBase + j * 8) di
    ptrWrite64 (timerPidsBase + i * 8) pj
    ptrWrite64 (timerPidsBase + j * 8) pi

let rec timerSiftUp (i: int) =
    if i > 0 then
        let p = timerParent i
        let di = ptrRead64 (timerDeadlinesBase + i * 8)
        let dp = ptrRead64 (timerDeadlinesBase + p * 8)
        if di < dp then
            timerSwap i p
            timerSiftUp p

let rec timerSiftDown (i: int) =
    let l = timerLeft i
    let r = timerRight i
    let mutable smallest = i
    if l < timerCount then
        if ptrRead64 (timerDeadlinesBase + l * 8) < ptrRead64 (timerDeadlinesBase + smallest * 8) then
            smallest <- l
    if r < timerCount then
        if ptrRead64 (timerDeadlinesBase + r * 8) < ptrRead64 (timerDeadlinesBase + smallest * 8) then
            smallest <- r
    if smallest <> i then
        timerSwap i smallest
        timerSiftDown smallest

let timerInsert (deadline: int) (pid: int) =
    if timerCount < timerMaxEntries then
        let idx = timerCount
        ptrWrite64 (timerDeadlinesBase + idx * 8) deadline
        ptrWrite64 (timerPidsBase + idx * 8) pid
        timerCount <- timerCount + 1
        timerSiftUp idx

let timerPeekDeadline () =
    if timerCount > 0 then ptrRead64 timerDeadlinesBase
    else 0

let timerPop () =
    if timerCount > 0 then
        let pid = ptrRead64 timerPidsBase
        timerCount <- timerCount - 1
        if timerCount > 0 then
            ptrWrite64 timerDeadlinesBase (ptrRead64 (timerDeadlinesBase + timerCount * 8))
            ptrWrite64 timerPidsBase (ptrRead64 (timerPidsBase + timerCount * 8))
            timerSiftDown 0
        pid
    else -1

// ============================================================================
// Scheduler
// ============================================================================

// Per-CPU last-scheduled PID for round-robin fairness
// Stored at perCpuTable + cpuId * perCpuEntrySize + 40
let getLastSched () =
    ptrRead64 (perCpuTable + getLapicId () * perCpuEntrySize + 48)
let setLastSched (pid: int) =
    ptrWrite64 (perCpuTable + getLapicId () * perCpuEntrySize + 48) pid

// A proc only the BSP may run (the ring-3 host: TSS, SYSCALL MSRs and the
// preemption timer are set up on the BSP only). APs skip it instead of
// picking it up just to have it yield straight back. 0 = none.
let mutable procBspOnlyPid = 0
let procMayRunHere (pid: int) =
    if pid <> procBspOnlyPid then 1 else onBsp ()

let findNextReady () =
    // Round-robin starting from last scheduled + 1
    let last = getLastSched ()
    let mutable i = 1
    let mutable found = -1
    while i < maxProcs && found = -1 do
        let pid = ((last + i) - ((last + i) / maxProcs) * maxProcs)
        let pid2 = if pid < 0 then pid + maxProcs else pid
        if pid2 > 0 then  // skip PID 0 (scheduler)
            if ptrRead64 (procDesc pid2 + procState) = PROC_READY && procMayRunHere pid2 = 1 then
                found <- pid2
        i <- i + 1
    if found > 0 then setLastSched found
    found

let checkTimers () =
    let now = cpuRdtsc ()
    let mutable cont = 1
    while cont = 1 do
        let deadline = timerPeekDeadline ()
        if deadline > 0 && deadline <= now then
            let pid = timerPop ()
            if pid >= 0 && pid < maxProcs then
                let st = ptrRead64 (procDesc pid + procState)
                if st = PROC_SLEEPING then
                    ptrWrite64 (procDesc pid + procState) PROC_READY
                    ptrWrite64 (procDesc pid + procWakeDeadline) 0
        else
            cont <- 0

// GC safe point for yield_/sync (track M). Kept in its own function: an
// `if .. then call` at the top of yield_/sync made fsc miscompile the AP
// branch of yield_ (registers holding save/ctx clobbered across the call;
// smp4 #UD/#GP with RIP in the per-CPU table pages). yield_ and sync now
// make one unconditional call before their original bodies.
let procSafePoint () =
    if getMyPid () <> 0 then gcSafePoint 1

let yieldSwitch () =
    let myPid = getMyPid ()
    let d = procDesc myPid
    let cpuId = getLapicId ()
    if cpuId = bspLapicId then
        spinLock schedLock
        ptrWrite64 (d + procState) PROC_READY
        let schedD = procDesc 0
        currentPid <- 0
        setMyPid 0
        let schedCtx = ptrRead64 (schedD + procCtxPtr)
        // schedLock transfers to BSP scheduler
        processSwitch (d + procSaveRSP) (schedD + procSaveRSP) schedCtx
    else
        // AP: like sync, hold schedLock through processSwitch and hand it to
        // the AP idle loop (hasLock flag, offset 40). The old YIELDING state
        // did not close the race: every scheduler (BSP and the other APs)
        // turns YIELDING into READY at the top of its loop, so another CPU
        // could dispatch this proc from its stale saved RSP while this CPU
        // was still between the state write and processSwitch's register
        // save (smp4 #UD/#GP/#BP with RIP in per-CPU pages / garbage).
        spinLock schedLock
        ptrWrite64 (d + procState) PROC_READY
        ptrWrite32 (perCpuTable + cpuId * perCpuEntrySize + 40) 1
        let save = perCpuTable + cpuId * perCpuEntrySize + 8
        let ctx = ptrRead64 (perCpuTable + cpuId * perCpuEntrySize + 32)
        setMyPid 0
        processSwitch (d + procSaveRSP) save ctx

let yield_ () =
    procSafePoint ()
    yieldSwitch ()

// rt.fs fsc hooks (RB8): rt.fs forwards spawnProc/selfPid/yieldProc/exitProc,
// gcCollect and gcSafePoint here until their bodies move into rt.fs (RC/main
// option B). The kernel calls this once on the BSP, after perCpuInit (selfPid
// reads the per-CPU table) and before the first spawn. Hooks with no fsc body
// yet stay "not installed" (they panic with their name): switchFromIdle,
// switchToIdle, gcPolicy (their rt-proc/rt-gc sets), startCpu (ap.fs) and spawnIsolated (usermode.fs), which
// compile after proc.fs.
let procRtSpawn (wb: int64) (sb: int64) (f: unit -> unit) : int64 =
    let pid = spawnWith (int wb) (int (sb / 4096L)) 0 f
    if pid < 0 then 0L else int64 pid          // rt: Pid 0 = could not spawn

let procRtGcCollect () =
    if gcShimPage <> 0 then gcIdleCollect ()

let procRtHooksInit () =
    rtInstallFscHooks
        (fun _ _ wb sb f -> procRtSpawn wb sb f)
        (fun () -> int64 (getMyPid ()))
        (fun () -> yield_ ())
        (fun () -> processExit ())
        (fun _ _ -> rtHookMissing "switchFromIdle")
        (fun () -> rtHookMissing "switchToIdle")
        (fun _ _ _ -> rtHookMissing "startCpu")
        (fun _ _ _ _ -> rtHookMissing "spawnIsolated"; 0L)
        (fun () -> procRtGcCollect ())
        (fun () -> gcSafePoint 1)
        (fun _ -> rtHookMissing "gcPolicy")
    // cleaners are rt.fs code under fsc (M.rtc); kinds must exist by now
    rtBootDone <- 1

// ============================================================================
// Channel wakeup (ring buffer + process wake)
// ============================================================================

// The ring header's waiter word holds the pid of a proc blocked on it (0 = none).
let ringSetWaiter (rb: int) (pid: int) =
    ringSetWaiterWord rb pid

let ringClearWaiter (rb: int) =
    ringSetWaiterWord rb 0

// "[WAKE] pid=" per channel wakeup (1 = on); off by default, it floods the
// on-screen log under block I/O.
let mutable ringWakeTrace = 0

let ringTryWriteWake (rb: int) (value: int) =
    let result = ringTryWrite rb value
    if result = 1 then
        let waiter = ringWaiter rb
        if waiter > 0 then
            if ringWakeTrace = 1 then
                putS "[WAKE] pid="
                putd waiter
                nl ()
            ringSetWaiterWord rb 0
            // Only SLEEPING -> READY, and under schedLock (dispatch happens
            // under it): the waiter may already be running (woken by another
            // event of a Choose, waiter not yet cleared); forcing READY then
            // lets a second CPU dispatch it from a stale save area. (track I)
            spinLock schedLock
            if ptrRead64 (procDesc waiter + procState) = PROC_SLEEPING then
                ptrWrite64 (procDesc waiter + procState) PROC_READY
            spinUnlock schedLock
    result

// Spawn serial of a live proc (its buf identity): 0 for pid 0, -2 when
// there is no such live proc (a grant to -2 is refused).
let procSerialOf (pid: int) : int =
    if pid = 0 then 0
    elif pid < 0 || pid >= maxProcs then -2
    else
        let d = procDesc pid
        let ctx = ptrRead64 (d + procCtxPtr)
        let st = ptrRead64 (d + procState)
        if ctx = 0 || st = PROC_FREE || st = PROC_DEAD then -2
        elif ptrRead64 (ctx + gstBase + gstSerial + 8) <> ringSerialMagic then -2
        else ptrRead64 (ctx + gstBase + gstSerial)

// Is the proc with spawn serial `ser` alive?
let procSerialAlive (ser: int) : int =
    let mutable r = 0
    let mutable i = 1
    while r = 0 && i < maxProcs do
        let d = procDesc i
        let ctx = ptrRead64 (d + procCtxPtr)
        let st = ptrRead64 (d + procState)
        if ctx <> 0 && st <> PROC_FREE && st <> PROC_DEAD then
            if ptrRead64 (ctx + gstBase + gstSerial + 8) = ringSerialMagic && ptrRead64 (ctx + gstBase + gstSerial) = ser then r <- 1
        i <- i + 1
    r

// Send a buf through a ring: given to the ring's reader (ringSetReader).
// No reader registered: a bearer grant (audit) / refused (enforce).
// Ring full: the grant is taken back. 1 = sent.
let ringSendBuf (rb: int) (h: int) : int =
    let rs0 = ringReaderSerial rb
    let rs = if rs0 > 0 && procSerialAlive rs0 = 0 then -1 else rs0
    let dest = if rs >= 0 then rs else bufBearer
    if rs < 0 then bufCapBearer <- bufCapBearer + 1
    if rs < 0 && bufCapMode = 2 then
        bufCapDenied <- bufCapDenied + 1
        bufCapLog "denied (ring has no reader)" 7 h kptrNull
        0
    elif bufGiveTo h dest = 0 then 0
    elif ringTryWriteWake rb h = 1 then 1
    else
        bufReclaim h dest
        0


// Capability transfer by pid (see bufGiveTo / bufShareTo in ipc.fs).
let bufGive (h: int) (pid: int) : int = bufGiveTo h (procSerialOf pid)
let bufShare (h: int) (pid: int) : int = bufShareTo h (procSerialOf pid)

// Per-proc capability counters of the live procs ([BUFCAP] lines).
let bufCapReport () =
    bufStatsPrint ()
    let mutable i = 0
    while i < maxProcs do
        let ctx = ptrRead64 (procDesc i + procCtxPtr)
        let st = ptrRead64 (procDesc i + procState)
        if ctx <> 0 && st <> PROC_FREE && ipcSerialOfPid i <> 0 then
            let im = ipcCapImplicitOf i
            let dn = ipcCapDeniedOf i
            if im + dn > 0 then
                putS "[BUFCAP] pid="
                putd i
                putS " serial="
                putd (ipcSerialOfPid i)
                putS " strict="
                putd (ipcCapStrictOf i)
                putS " implicit="
                putd im
                putS " denied="
                putd dn
                nl ()
        i <- i + 1

// ============================================================================
// Blocking sync
// ============================================================================

// Register waiters on ring buffers in an event tree
let rec registerWaiters (evt: Event) (pid: int) =
    match evt with
    | Recv rb -> ringSetWaiter rb pid
    | Send(rb, _) -> ringSetWaiter rb pid
    | Choose(a, b) -> registerWaiters a pid; registerWaiters b pid
    | Wrap(inner, _) -> registerWaiters inner pid
    | Always _ -> ()
    | Never -> ()
    | WaitFlag addr ->
        // Store process state address at addr+4 for ISR to wake us
        ptrWrite32 (addr + 4) (procDesc pid + procState)

let rec clearWaiters (evt: Event) =
    match evt with
    | Recv rb -> ringClearWaiter rb
    | Send(rb, _) -> ringClearWaiter rb
    | Choose(a, b) -> clearWaiters a; clearWaiters b
    | Wrap(inner, _) -> clearWaiters inner
    | Always _ -> ()
    | Never -> ()
    | WaitFlag addr -> ptrWrite32 (addr + 4) 0

// Blocking sync: tries event, if not ready, sleeps until woken
// Uses double-check pattern for ISR safety (WaitFlag)
// BSP: acquires schedLock, transfers to scheduler.
// AP: acquires schedLock for state/waiter setup, releases before processSwitch.
let syncBlock (evt: Event) (timeoutTsc: int) : int =
    let r = trySync evt
    if r <> NOT_READY then r
    else
    let myPid = getMyPid ()
    let d = procDesc myPid
    let mutable result = NOT_READY
    // timeoutTsc > 0: return NOT_READY once the deadline has passed (it used
    // to go straight back to sleep, so a timed sync never timed out)
    let deadline = if timeoutTsc > 0 then cpuRdtsc () + timeoutTsc else 0
    let mutable timedOut = 0
    while result = NOT_READY && timedOut = 0 do
        spinLock schedLock
        ptrWrite64 (d + procState) PROC_SLEEPING
        registerWaiters evt myPid
        // Double-check: event may have become ready between trySync and registerWaiters
        let r2 = trySync evt
        if r2 <> NOT_READY then
            clearWaiters evt
            ptrWrite64 (d + procState) PROC_RUNNING
            spinUnlock schedLock
            result <- r2
        else
            if timeoutTsc > 0 then
                ptrWrite64 (d + procWakeDeadline) deadline
            let cpuId = getLapicId ()
            if cpuId = bspLapicId then
                // BSP: schedLock transfers to scheduler
                let schedD = procDesc 0
                currentPid <- 0
                setMyPid 0
                processSwitch (d + procSaveRSP) (schedD + procSaveRSP) (ptrRead64 (schedD + procCtxPtr))
            else
                // AP: hold schedLock through processSwitch to prevent
                // dispatch before registers are saved. Transfer lock to
                // AP idle loop via per-CPU hasLock flag at offset 40.
                ptrWrite32 (perCpuTable + cpuId * perCpuEntrySize + 40) 1
                let save = perCpuTable + cpuId * perCpuEntrySize + 8
                let ctxVal = ptrRead64 (perCpuTable + cpuId * perCpuEntrySize + 32)
                setMyPid 0
                processSwitch (d + procSaveRSP) save ctxVal
            // Woken up — lock is NOT held
            clearWaiters evt
            result <- trySync evt
            if result = NOT_READY && deadline > 0 && cpuRdtsc () >= deadline then timedOut <- 1
    result

// Blocking sync. Not ready: GC safe point (collect while we would block
// anyway), then the original blocking path.
let sync (evt: Event) (timeoutTsc: int) : int =
    let r = trySync evt
    if r <> NOT_READY then r
    else
        procSafePoint ()
        syncBlock evt timeoutTsc

// Receive a buf sent with ringSendBuf (blocking) and take it. 0 = not ours.
let ringRecvBuf (rb: int) : int =
    let h = sync (Recv rb) 0
    if bufTake h = 1 then h else 0

