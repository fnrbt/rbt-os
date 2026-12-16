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

        // Vector 0xF0 = scheduler wake IPI (schedKick): the same EOI + iretq
        // body, at isrStubPage+32. It only has to end a HLT.
        let mutable wi = 0
        while wi < Array.length bytes do
            ptrWrite8 (stub + 32 + wi) bytes.[wi]
            wi <- wi + 1
        idtSetEntry 0xF0 (stub + 32)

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

// ---------------------------------------------------------------------------
// Scheduler allocation guard. Kernel contexts (PID 0 and each AP's idle
// context) have no collector (ctx[72] = UD2 stub), so the scheduler loops
// must never allocate. allocPtrNow returns the live allocation pointer (R12):
// a raw stub "mov rax, r12; ret" called through callClosure1 (which syncs
// R12 to ctx[0] around the call). schedAllocCheck panics, naming the
// place, when the pointer moved since the mark.
let mutable allocPtrStub = 0
let mutable schedAllocGuard = 1      // 1 = check (cheap: one call per point)

let allocPtrNow () : int =
    if allocPtrStub = 0 then
        let pg = pageAllocContiguous 1
        if pg <> 0 then
            ptrWrite64 pg 0
            ptrWrite64 (pg + 8) (pg + 16)
            ptrWrite8 (pg + 16) 0x4C   // mov rax, r12
            ptrWrite8 (pg + 17) 0x89
            ptrWrite8 (pg + 18) 0xE0
            ptrWrite8 (pg + 19) 0xC3   // ret
            allocPtrStub <- pg
    if allocPtrStub = 0 then 0 else callClosure1 allocPtrStub 0

// Boot self-test: the guard sees a 4-slot array allocation (returns bytes
// moved; 0 would mean the guard is blind and gets disabled)
let schedAllocProbe () =
    let a = allocPtrNow ()
    let arr : int[] = Array.zeroCreate 4
    arr.[0] <- 1
    let d = allocPtrNow () - a
    if d = 0 then schedAllocGuard <- 0
    d

// ---------------------------------------------------------------------------
// Kernel heap freeze. The kernel context (PID 0) and the AP idle contexts
// have no collector, so after init they must not allocate at all. Freezing
// sets the context's allocation limit to the current allocation pointer: the
// next allocation, however small, calls the GC trampoline (the UD2 stub)
// and the panic screen names the allocating function. Runtime work that
// needs a heap belongs in a process.
// ---------------------------------------------------------------------------
let kernelHeapFreezeHere () =
    let p = allocPtrNow ()
    if p <> 0 then ctxWrite64 ctxAllocEnd p

let mutable kernelHeapFrozenAt = 0

let kernelHeapFreeze () =
    kernelHeapFrozenAt <- allocPtrNow ()
    kernelHeapFrozen <- 1
    putS "[KHEAP] kernel heap frozen at "
    putx kernelHeapFrozenAt
    nl ()
    kernelHeapFreezeHere ()

let schedAllocCheck (mark: int) (where: string) =
    if schedAllocGuard = 1 && mark <> 0 && allocPtrNow () <> mark then
        kernelPanic where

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
// Allocation-free (runs in the scheduler): recursion instead of mutables
let rec stackCanaryLowest (lo: int) (hi: int) (canary: int) : int =
    if lo >= hi then hi
    elif ptrRead64 lo <> canary then lo
    else stackCanaryLowest (lo + 8) hi canary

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
// delayUs: short delays (< delaySpinMaxUs) busy-wait. Longer ones don't
// spin (under QEMU icount each PAUSE costs host time but almost no virtual
// time, so spins crawl): a process sleeps on the timer (sync Never, via
// delaySleepHook, installed once the scheduler exists); the boot context
// halts with the LAPIC one-shot armed, if interrupts are on.
let delaySpinMaxUs = 50
let mutable delaySleepHook : int -> int = fun _ -> 0   // 1 = slept
let mutable delaySleepReady = 0      // 1 = delaySleepHook usable
let mutable delayHaltStub = 0

// raw stub: sti ; hlt ; ret (the STI shadow covers the HLT)
let delayHaltInit () =
    let pg = pageAllocContiguous 1
    if pg <> 0 then
        ptrWrite64 pg 0
        ptrWrite64 (pg + 8) (pg + 16)
        ptrWrite8 (pg + 16) 0xFB
        ptrWrite8 (pg + 17) 0xF4
        ptrWrite8 (pg + 18) 0xC3
        delayHaltStub <- pg

let delaySpinUntil (target: int) =
    while cpuRdtsc () < target do
        cpuPause ()

// Halt until target (boot context): LAPIC one-shot wakes us
let delayHaltUntil (target: int) =
    if delayHaltStub = 0 then delayHaltInit ()
    while cpuRdtsc () + tscPerUs * delaySpinMaxUs < target && delayHaltStub <> 0 do
        let left = target - cpuRdtsc ()
        let cnt = (left * 256) / tscPerLapicX256
        let cnt2 = if cnt > 0x7FFFFFFF then 0x7FFFFFFF elif cnt < 1 then 1 else cnt
        ptrWrite32 (lapicBase + 0x320) 48
        ptrWrite32 (lapicBase + 0x380) cnt2
        cpuCli ()
        let _ = callClosure0 delayHaltStub
        ()
    delaySpinUntil target

let delayLong (us: int) (target: int) =
    let slept = if delaySleepReady = 1 then delaySleepHook (us * tscPerUs - tscPerUs * delaySpinMaxUs) else 0
    if slept = 1 then delaySpinUntil target
    elif tscPerLapicX256 > 0 && idtPage <> 0 && cpuIfEnabled () = 1 then delayHaltUntil target
    else delaySpinUntil target

let delayUs (us: int) =
    if tscPerUs > 0 then
        let target = cpuRdtsc () + us * tscPerUs
        if us < delaySpinMaxUs then delaySpinUntil target
        else delayLong us target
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
    spinUnlock procSpawnLock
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
    if bufTable = 0 then bufInit ()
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

// Is the proc that created ring rb still alive (the same incarnation: ctx
// page and spawn serial match)? Kernel-created rings are always alive. For
// servers: write a reply to a dead client's ring and the message leaks (or
// lands in a reused ring); check first and msgRelease instead.
let ringOwnerAlive (rb: int) : int =
    let octx = ringOwnerCtx rb
    let ser = ringOwnerSerial rb
    let mutable alive = if ser = 0 then 1 else 0
    let mutable i = 1
    while alive = 0 && i < maxProcs do
        let d = procDesc i
        let st = ptrRead64 (d + procState)
        let ctx = ptrRead64 (d + procCtxPtr)
        if ctx = octx && st <> PROC_FREE && st <> PROC_DEAD then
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

// The smaller-deadline index of a and b (b only if it is in the heap)
let timerMinIdx (a: int) (b: int) =
    if b < timerCount && ptrRead64 (timerDeadlinesBase + b * 8) < ptrRead64 (timerDeadlinesBase + a * 8) then b
    else a

let rec timerSiftDown (i: int) =
    let smallest = timerMinIdx (timerMinIdx i (timerLeft i)) (timerRight i)
    if smallest <> i then
        timerSwap i smallest
        timerSiftDown smallest

let timerAppend (deadline: int) (pid: int) =
    if timerCount < timerMaxEntries then
        let idx = timerCount
        ptrWrite64 (timerDeadlinesBase + idx * 8) deadline
        ptrWrite64 (timerPidsBase + idx * 8) pid
        timerCount <- timerCount + 1
        timerSiftUp idx

// heap index of pid's entry, or -1
let rec timerFind (pid: int) (i: int) =
    if i >= timerCount then -1
    elif ptrRead64 (timerPidsBase + i * 8) = pid then i
    else timerFind pid (i + 1)

let timerUpdate (at: int) (deadline: int) =
    let old = ptrRead64 (timerDeadlinesBase + at * 8)
    ptrWrite64 (timerDeadlinesBase + at * 8) deadline
    if deadline < old then timerSiftUp at
    else timerSiftDown at

// One entry per pid: a proc's newer deadline replaces its old one (a timed
// sync woken early by its event left the old entry behind; enough of those
// filled the 64-entry heap and timerInsert dropped new deadlines, so a
// sleeper was never woken and every CPU idled forever: the smp4 soak
// stall). Bounded by maxProcs, so the heap can't overflow.
let timerInsert (deadline: int) (pid: int) =
    let at = timerFind pid 0
    if at >= 0 then timerUpdate at deadline
    else timerAppend deadline pid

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

// ---------------------------------------------------------------------------
// Scheduler paths run in kernel contexts (PID 0 on the BSP, each AP's idle
// context) that have no collector, so they must not allocate: no `let
// mutable` locals (fsc boxes them), no closures, tuples, options, lists or
// arrays. Loops are written as small recursive functions (bounded depth:
// maxProcs, timer entries, pause count). schedAllocCheck guards this.
// ---------------------------------------------------------------------------
let schedPidAt (last: int) (i: int) =
    let pid = ((last + i) - ((last + i) / maxProcs) * maxProcs)
    if pid < 0 then pid + maxProcs else pid

let schedRunnable (pid: int) =
    if pid > 0 && ptrRead64 (procDesc pid + procState) = PROC_READY && procMayRunHere pid = 1 then 1 else 0

// Round-robin starting from last scheduled + 1 (PID 0 = scheduler, skipped)
let rec schedScan (last: int) (i: int) =
    if i >= maxProcs then -1
    elif schedRunnable (schedPidAt last i) = 1 then schedPidAt last i
    else schedScan last (i + 1)

let findNextReady () =
    let found = schedScan (getLastSched ()) 1
    if found > 0 then setLastSched found
    found

let timerWake (pid: int) =
    if pid >= 0 && pid < maxProcs then
        if ptrRead64 (procDesc pid + procState) = PROC_SLEEPING then
            ptrWrite64 (procDesc pid + procState) PROC_READY
            ptrWrite64 (procDesc pid + procWakeDeadline) 0

let rec checkTimersAt (now: int) =
    let deadline = timerPeekDeadline ()
    if deadline > 0 && deadline <= now then
        timerWake (timerPop ())
        checkTimersAt now

let checkTimers () = checkTimersAt (cpuRdtsc ())

// YIELDING -> READY for pids i.. (state is saved once processSwitch returned)
let rec schedYieldingToReady (i: int) =
    if i < maxProcs then
        if ptrRead64 (procDesc i + procState) = PROC_YIELDING then
            ptrWrite64 (procDesc i + procState) PROC_READY
        schedYieldingToReady (i + 1)

let procAlive (pid: int) =
    let st = ptrRead64 (procDesc pid + procState)
    if st = PROC_READY || st = PROC_RUNNING || st = PROC_SLEEPING || st = PROC_YIELDING then 1 else 0

let rec schedAnyAlive (i: int) =
    if i >= maxProcs then 0
    elif procAlive i = 1 then 1
    else schedAnyAlive (i + 1)

let rec schedPause (n: int) =
    if n > 0 then
        cpuPause ()
        schedPause (n - 1)

// ---------------------------------------------------------------------------
// Idle: spin a little, then halt. After schedSpinBudget empty scheduler
// rounds a CPU arms its LAPIC one-shot for the next timer deadline (capped at
// schedIdleMaxUs), disables interrupts, re-checks for work and runs
// "sti; hlt" (the STI shadow covers the HLT, so a wakeup between the check
// and the HLT is not lost). Wakeups: the LAPIC timer, device MSIs (they land
// on the CPU that then schedules the woken proc) and the wake IPI (vector
// 49) that schedKick sends when a proc becomes READY while CPUs are halted.
// Allocation-free (kernel scheduler contexts have no collector).
// ---------------------------------------------------------------------------
let SCHED_WAKE_VECTOR = 0xF0   // 48 timer, 49/50 net, 52 xHCI, 53 Intel GPU, 0x41 PS/2
let schedSpinBudget = 64
let schedIdleMaxUs = 10000
let mutable schedIdleHalt = 1          // 0 = spin only (old behaviour)
let mutable schedHaltStub = 0
let mutable schedMaxCpu = 0            // highest LAPIC ID that went idle
let mutable schedHaltCount = 0         // number of halts (statistics)
let schedIdleSpins : int[] = Array.zeroCreate 256
let schedHalted : int[] = Array.zeroCreate 256

// raw stub: sti ; hlt ; ret
let schedHaltInit () =
    let pg = pageAllocContiguous 1
    if pg <> 0 then
        ptrWrite64 pg 0
        ptrWrite64 (pg + 8) (pg + 16)
        ptrWrite8 (pg + 16) 0xFB
        ptrWrite8 (pg + 17) 0xF4
        ptrWrite8 (pg + 18) 0xC3
        schedHaltStub <- pg

// Work for a scheduler: a READY proc this CPU may run, or a YIELDING one
let schedWorkAt (pid: int) =
    if schedRunnable pid = 1 then 1
    elif ptrRead64 (procDesc pid + procState) = PROC_YIELDING then 1
    else 0

let rec schedWorkPending (i: int) =
    if i >= maxProcs then 0
    elif schedWorkAt i = 1 then 1
    else schedWorkPending (i + 1)

// LAPIC one-shot for the earlier of the next timer deadline and the cap
let schedArmIdleTimer () =
    let now = cpuRdtsc ()
    let cap = now + tscPerUs * schedIdleMaxUs
    let dl = timerPeekDeadline ()
    let t = if dl > 0 && dl < cap then dl else cap
    let delta = if t > now then t - now else 1
    let cnt = if tscPerLapicX256 > 0 then (delta * 256) / tscPerLapicX256 else 100000
    let cnt2 = if cnt < 1 then 1 elif cnt > 0x7FFFFFFF then 0x7FFFFFFF else cnt
    lapicOneShot cnt2

// A scheduler found nothing to run (schedLock not held)
let schedIdle (cpuId: int) =
    let n = schedIdleSpins.[cpuId]
    if schedIdleHalt = 0 || n < schedSpinBudget || tscPerUs = 0 then
        schedIdleSpins.[cpuId] <- n + 1
        schedPause 100
    else
        if schedHaltStub = 0 then schedHaltInit ()
        if cpuId > schedMaxCpu then schedMaxCpu <- cpuId
        let wasIf = cpuIfEnabled ()
        schedArmIdleTimer ()
        cpuCli ()
        schedHalted.[cpuId] <- 1
        cpuMfence ()
        if schedWorkPending 1 = 0 && schedHaltStub <> 0 then
            schedHaltCount <- schedHaltCount + 1
            let _ = callClosure0 schedHaltStub
            ()
        schedHalted.[cpuId] <- 0
        if wasIf = 1 then cpuSti ()

// A scheduler round ran a proc: back to spinning first next time
let schedBusy (cpuId: int) = schedIdleSpins.[cpuId] <- 0

let rec schedAnyHalted (i: int) =
    if i > schedMaxCpu then 0
    elif schedHalted.[i] = 1 then 1
    else schedAnyHalted (i + 1)

// LAPIC ID of the CPU running ring-3 code right now (-1 = none). Set by
// usermode.fs around each dispatch of the isolated proc.
let mutable schedRing3Cpu = -1

// CPUs running the scheduler (ap.fs bootAPs sets it)
let mutable smpCpusOnline = 1

// A proc became READY: wake halted CPUs (fixed IPI, all excluding self),
// and preempt a CPU running ring 3 (timer vector 48: its ISR treats an
// interrupted ring 3 as a quantum end), so the native proc runs at once.
let schedKick () =
    if schedAnyHalted 0 = 1 then
        ptrWrite32 (lapicBase + 0x300) ((3 <<< 18) ||| SCHED_WAKE_VECTOR)
    let r = schedRing3Cpu
    if r >= 0 && r <> getLapicId () then
        ptrWrite32 (lapicBase + 0x310) (r <<< 24)
        ptrWrite32 (lapicBase + 0x300) 48

// ---------------------------------------------------------------------------
// isrWake: the one wake path for raw ISR stubs (WaitFlag events). Every
// device ISR that wakes a proc calls it instead of open-coding the wake.
//   entry isrWakeAddr ()      : rcx = WaitFlag address. Sets the flag to 1,
//                               then wakes the waiter registered at flag+4.
//   entry isrWakeAddr () + 16 : rcx = address of a proc's state word.
// The wake moves SLEEPING(3) -> READY(1) only, with lock cmpxchg (a proc
// woken by another event may already be running; a plain store let a second
// CPU dispatch it from a stale save area). If it woke someone, it sends
// vector 0xF0 to the other CPUs (only with SMP: a halted CPU picks the proc
// up) and, only if a ring-3 proc is dispatched on this CPU, a self-IPI
// vector 48, delivered after the stub's iretq, which preempts it at once.
// Clobbers rax, rcx, rdx and flags; needs a stack (call it, don't jmp).
// Stub pattern: push rax/rcx/rdx; movabs rcx, flag; movabs rax, isrWakeAddr;
// call rax; EOI; pop rdx/rcx/rax; iretq.
// ---------------------------------------------------------------------------
let isrWakeCode : int[] = [|
    0xC7; 0x01; 0x01; 0x00; 0x00; 0x00     //  0 mov dword [rcx], 1
    0x8B; 0x41; 0x04                       //  6 mov eax, [rcx+4]   (waiter state addr)
    0x85; 0xC0                             //  9 test eax, eax
    0x74; 0x48                             // 11 jz done
    0x48; 0x89; 0xC1                       // 13 mov rcx, rax
    0xBA; 0x01; 0x00; 0x00; 0x00           // 16 mov edx, 1 (READY)   <- entry 2
    0xB8; 0x03; 0x00; 0x00; 0x00           // 21 mov eax, 3 (SLEEPING)
    0xF0; 0x0F; 0xB1; 0x11                 // 26 lock cmpxchg [rcx], edx
    0x75; 0x35                             // 30 jne done
    0xB9; 0x00; 0x03; 0xE0; 0xFE           // 32 mov ecx, 0xFEE00300 (ICR low)
    0x80; 0x3D; 0xD4; 0x07; 0x00; 0x00; 0x00  // 37 cmp byte [rip+0x7D4], 0 (page+0x800: SMP)
    0x74; 0x0E                             // 44 je r3chk
    0xC7; 0x01; 0xF0; 0x00; 0x0C; 0x00     // 46 ICR = all-excluding-self, vector 0xF0
    0xF7; 0x01; 0x00; 0x10; 0x00; 0x00     // 52 test dword [rcx], 0x1000 (pending)
    0x75; 0xF8                             // 58 jnz 52
    0x8B; 0x81; 0x20; 0xFD; 0xFF; 0xFF     // 60 r3chk: mov eax, [rcx-0x2E0] (LAPIC ID reg)
    0xC1; 0xE8; 0x18                       // 66 shr eax, 24
    0xFF; 0xC0                             // 69 inc eax
    0x3B; 0x05; 0xBB; 0x07; 0x00; 0x00     // 71 cmp eax, [rip+0x7BB] (page+0x808: ring-3 cpu+1)
    0x75; 0x06                             // 77 jne done
    0xC7; 0x01; 0x30; 0x00; 0x04; 0x00     // 79 ICR = self, vector 48
    0xC3 |]                                // 85 done: ret

let mutable isrWakePage = 0

let isrWakeAddr () =
    if isrWakePage = 0 then
        let pg = pageAllocContiguous 1
        if pg <> 0 then
            let mutable i = 0
            while i < Array.length isrWakeCode do
                ptrWrite8 (pg + i) isrWakeCode.[i]
                i <- i + 1
            ptrWrite8 (pg + 0x800) 0
            ptrWrite32 (pg + 0x808) 0
            isrWakePage <- pg
    isrWakePage

// 1 once APs run the scheduler: wakes from ISRs also kick other CPUs
let isrWakeSetSmp (on: int) =
    let pg = isrWakeAddr ()
    if pg <> 0 then ptrWrite8 (pg + 0x800) on

// LAPIC ID of the CPU running a ring-3 proc, or -1: only then does a wake
// from an ISR send the self-IPI 48 that preempts it (usermode.fs dispatch)
let isrWakeSetRing3Cpu (cpu: int) =
    let pg = isrWakeAddr ()
    if pg <> 0 then ptrWrite32 (pg + 0x808) (cpu + 1)

// Emit the standard WaitFlag ISR stub at p (vector handler): wake + EOI +
// iretq. 39 bytes. Returns the next free byte.
let isrEmitWakeStub (p: int) (flagAddr: int) =
    ptrWrite8 p 0x50
    ptrWrite8 (p + 1) 0x51
    ptrWrite8 (p + 2) 0x52
    ptrWrite8 (p + 3) 0x48                 // movabs rcx, flagAddr
    ptrWrite8 (p + 4) 0xB9
    ptrWrite64 (p + 5) flagAddr
    ptrWrite8 (p + 13) 0x48                // movabs rax, isrWake
    ptrWrite8 (p + 14) 0xB8
    ptrWrite64 (p + 15) (isrWakeAddr ())
    ptrWrite8 (p + 23) 0xFF                // call rax
    ptrWrite8 (p + 24) 0xD0
    ptrWrite8 (p + 25) 0xB9                // mov ecx, 0xFEE000B0 (EOI)
    ptrWrite32 (p + 26) (lapicBase + 0xB0)
    ptrWrite8 (p + 30) 0x31                // xor eax, eax
    ptrWrite8 (p + 31) 0xC0
    ptrWrite8 (p + 32) 0x89                // mov [rcx], eax
    ptrWrite8 (p + 33) 0x01
    ptrWrite8 (p + 34) 0x5A                // pop rdx ; pop rcx ; pop rax
    ptrWrite8 (p + 35) 0x59
    ptrWrite8 (p + 36) 0x58
    ptrWrite8 (p + 37) 0x48                // iretq
    ptrWrite8 (p + 38) 0xCF
    p + 39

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

// ============================================================================
// Channel wakeup (ring buffer + process wake)
// ============================================================================

// Ring buffer offset +12 stores waitPid (-1 = none)
let ringSetWaiter (rb: int) (pid: int) =
    ptrWrite32 (rb + 12) pid

let ringClearWaiter (rb: int) =
    ptrWrite32 (rb + 12) 0

// "[WAKE] pid=" per channel wakeup (1 = on); off by default, it floods the
// on-screen log under block I/O.
let mutable ringWakeTrace = 0

let ringTryWriteWake (rb: int) (value: int) =
    let result = ringTryWrite rb value
    if result = 1 then
        let waiter = ptrRead32 (rb + 12)
        if waiter > 0 then
            if ringWakeTrace = 1 then
                putS "[WAKE] pid="
                putd waiter
                nl ()
            ptrWrite32 (rb + 12) 0
            // Only SLEEPING -> READY, and under schedLock (dispatch happens
            // under it): the waiter may already be running (woken by another
            // event of a Choose, waiter not yet cleared); forcing READY then
            // lets a second CPU dispatch it from a stale save area. (track I)
            spinLock schedLock
            if ptrRead64 (procDesc waiter + procState) = PROC_SLEEPING then
                ptrWrite64 (procDesc waiter + procState) PROC_READY
            spinUnlock schedLock
            schedKick ()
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
        bufCapLog "denied (ring has no reader)" 7 h 0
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
        if ctx <> 0 && st <> PROC_FREE && ptrRead64 (ctx + gstBase + gstSerial + 8) = ringSerialMagic then
            let im = ptrRead64 (ctx + gstBase + gstCapImplicit)
            let dn = ptrRead64 (ctx + gstBase + gstCapDenied)
            if im + dn > 0 then
                putS "[BUFCAP] pid="
                putd i
                putS " serial="
                putd (ptrRead64 (ctx + gstBase + gstSerial))
                putS " strict="
                putd (ptrRead64 (ctx + gstBase + gstCapStrict))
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

// In a process: sleep (1). In a kernel context (PID 0): can't block (0).
let delaySleep (t: int) =
    if getMyPid () = 0 then 0
    else
        if t > 0 then
            let _ = sync Never t
            ()
        1

// Called once processes can block (before the scheduler starts)
let delayInstallSleep () =
    delaySleepHook <- fun t -> delaySleep t
    delaySleepReady <- 1

// Receive a buf sent with ringSendBuf (blocking) and take it. 0 = not ours.
let ringRecvBuf (rb: int) : int =
    let h = sync (Recv rb) 0
    if bufTake h = 1 then h else 0

