module ArchIrq

// ============================================================================
// x86_64 Interrupt Controller HAL: LAPIC/IOAPIC/IDT, one-shot timer, IPI/NMI,
// and MSI address/data encoding.
// ============================================================================

open Raw

let irqSave () : bool = irqSaveDisable ()
let irqRestore (enabled: bool) : unit = Stubs.irqRestore enabled
let irqInit () : unit = ioapicInit ()

/// x86_64 delivers vectors through the IDT directly; ack returns 0.
let irqAck () : int = 0

let irqEoi (_irq: int) : unit =
    wr32 0xFEE000B0L 0

let irqMask (gsi: int) : unit =
    let idx = gsi - acpiIoapicGsiBase
    if ioapicMmio <> mmioOf 0L && idx >= 0 && idx <= ioapicMaxRedir then
        let lo = ioapicRead (0x10 + idx * 2)
        ioapicWrite (0x10 + idx * 2) (lo ||| (1 <<< 16))

let irqUnmask (gsi: int) : unit =
    let idx = gsi - acpiIoapicGsiBase
    if ioapicMmio <> mmioOf 0L && idx >= 0 && idx <= ioapicMaxRedir then
        let lo = ioapicRead (0x10 + idx * 2)
        ioapicWrite (0x10 + idx * 2) (lo &&& ~~~(1 <<< 16))

let timerStop () : unit =
    wr32 0xFEE00380L 0

let timerArmNs (ns: int64) : unit =
    let freq = ArchHw.counterFreqHz ()
    if freq > 0L then
        let ticks = if ns <= 0L then 1L else (ns * (freq / 1000000L)) / 1000L
        let count = if ticks < 1L then 1 elif ticks > 2147483647L then 2147483647 else int ticks
        wr32 0xFEE00320L 48
        wr32 0xFEE00380L count

let sendIpi (targetApicId: int) (vector: int) : bool =
    let mutable polls = 100000
    while polls > 0 && (rd32 0xFEE00300L &&& 0x1000) <> 0 do
        pause ()
        polls <- polls - 1
    if polls = 0 then false
    else
        wr32 0xFEE00310L ((targetApicId &&& 255) <<< 24)
        wr32 0xFEE00300L (0x4000 ||| (vector &&& 255))
        true

[<NoAlloc>]
let sendNmi (targetApicId: int) : bool =
    let mutable polls = 100000
    while polls > 0 && (rd32 0xFEE00300L &&& 0x1000) <> 0 do
        pause ()
        polls <- polls - 1
    if polls = 0 then false
    else
        wr32 0xFEE00310L ((targetApicId &&& 255) <<< 24)
        wr32 0xFEE00300L 0x4400
        true

/// x86 APIC MSI address and data words for PCI MSI / MSI-X programming.
let msiAddress (cpuId: int) : int64 =
    0xFEE00000L ||| (int64 (cpuId &&& 255) <<< 12)

let msiData (vector: int) : int =
    vector &&& 255

/// x86_64 PIT channel 2 10ms counter calibration.
let calibrateCounter10ms () : int64<tsc> =
    let gatePort = ioPortOf 0x61
    let data = ioPortOf 0x42
    let gate = ioRd8 gatePort 0<regoff>
    ioWr8 gatePort 0<regoff> ((gate &&& 0xFD) ||| 1)
    ioWr8 (ioPortOf 0x43) 0<regoff> 0xB0
    ioWr8 data 0<regoff> (11932 &&& 255)
    ioWr8 data 0<regoff> (11932 >>> 8)
    let t0 = cycles ()
    let mutable guard = 0
    while (ioRd8 gatePort 0<regoff> &&& 0x20) = 0 && guard < 100000000 do
        guard <- guard + 1
    let elapsed = cycles () - t0
    ioWr8 gatePort 0<regoff> gate
    if guard < 100000000 then elapsed else 0L<tsc>

/// x86_64 BSP LAPIC + 8259 PIC remap + spurious IDT vectors.
let bspEarlyInit (nativeGuest: bool) : unit =
    let apicMsr = hwReadMsr 0x1B
    if apicMsr &&& 0x400L <> 0L then hwWriteMsr 0x1B (apicMsr &&& ~~~0xC00L)
    hwWriteMsr 0x1B (int64 lapicMmio ||| (apicMsr &&& 0x100L) ||| 0x800L)
    if nativeGuest && hwReadMsr 0x1B &&& 0xC00L <> 0x800L then kernelPanic "[RBT-NATIVE] VMM must provide an xAPIC"
    let spurious = stubInstall "spurious" [| 0x48uy; 0xCFuy |] []
    let mutable spv = 32
    while spv <= 255 do
        idtSetEntry (spv * 1<vector>) spurious
        spv <- spv + 1
    let pic1 = ioPortOf 0x20
    let pic2 = ioPortOf 0xA0
    let ioDelayPort = ioPortOf 0x80
    if not nativeGuest then
        ioWr8 pic1 0<regoff> 0x11; ioWr8 ioDelayPort 0<regoff> 0
        ioWr8 pic2 0<regoff> 0x11; ioWr8 ioDelayPort 0<regoff> 0
        ioWr8 pic1 1<regoff> 0x20; ioWr8 ioDelayPort 0<regoff> 0
        ioWr8 pic2 1<regoff> 0x28; ioWr8 ioDelayPort 0<regoff> 0
        ioWr8 pic1 1<regoff> 0x04; ioWr8 ioDelayPort 0<regoff> 0
        ioWr8 pic2 1<regoff> 0x02; ioWr8 ioDelayPort 0<regoff> 0
        ioWr8 pic1 1<regoff> 0x01; ioWr8 ioDelayPort 0<regoff> 0
        ioWr8 pic2 1<regoff> 0x01; ioWr8 ioDelayPort 0<regoff> 0
        ioWr8 pic1 1<regoff> 0xFF; ioWr8 ioDelayPort 0<regoff> 0
        ioWr8 pic2 1<regoff> 0xFF; ioWr8 ioDelayPort 0<regoff> 0
    regWr32 lapicMmio 0x80<regoff> 0
    regWr32 lapicMmio 0x350<regoff> 0x10000
    regWr32 lapicMmio 0x370<regoff> 0x10000
    let bspMaxLvt = (regRd32 lapicMmio 0x30<regoff> >>> 16) &&& 0xFF
    if bspMaxLvt >= 4 then regWr32 lapicMmio 0x340<regoff> 0x10000
    if bspMaxLvt >= 5 then regWr32 lapicMmio 0x330<regoff> 0x10000
    if not nativeGuest then ioapicInit ()

/// x86_64 LAPIC timer calibration; returns tscPerLapicX256.
let procTimerInitCalibrate () : int =
    regWr32 lapicMmio 0xF0<regoff> 0x1FF
    regWr32 lapicMmio 0x3E0<regoff> 0x0B
    regWr32 lapicMmio 0x320<regoff> (0x10000 ||| 48)
    regWr32 lapicMmio 0x380<regoff> 0x7FFFFFFF
    let t0 = cycles ()
    let initial = regRd32 lapicMmio 0x390<regoff>
    spinUs 2000L<us>
    let elapsed = initial - regRd32 lapicMmio 0x390<regoff>
    let ticks = cycles () - t0
    regWr32 lapicMmio 0x380<regoff> 0
    if elapsed <= 0 then kernelPanic "LAPIC timer stopped"
    let ratio = int (int64 ticks * 256L / int64 elapsed)
    if ratio <= 0 then kernelPanic "LAPIC calibration"
    ratio

/// x86_64 LAPIC one-shot timer arm.
let procTimerArmCount (count: int) : unit =
    regWr32 lapicMmio 0x320<regoff> 48
    regWr32 lapicMmio 0x380<regoff> count

let procTimerStopArch () : unit =
    regWr32 lapicMmio 0x380<regoff> 0

let supervisionTimerReadyArch (tscPerLapicX256: int) : bool =
    let configured =
        tscPerLapicX256 > 0 &&
        regRd32 lapicMmio 0xF0<regoff> &&& 0x100 <> 0 &&
        regRd32 lapicMmio 0x3E0<regoff> &&& 0x0B = 0x0B &&
        regRd32 lapicMmio 0x320<regoff> &&& 0x700FF = (0x10000 ||| 48)
    if not configured then false
    else
        regWr32 lapicMmio 0x380<regoff> 0x7FFFFFFF
        let first = regRd32 lapicMmio 0x390<regoff>
        spinUs 20L<us>
        let counting = regRd32 lapicMmio 0x390<regoff> < first
        procTimerStopArch ()
        counting

/// Register a VirtIO PCI INTx handler on ARM64 GICv3 (unused on x86_64 which uses IOAPIC/MSI).
let registerPciVirtioIntx (_bus: int) (_dev: int) (_fn: int) (_isr: MmioBase) (_wake1: KPtr) (_wake2: KPtr) : bool = false
