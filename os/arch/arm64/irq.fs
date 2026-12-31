module ArchIrq

// ============================================================================
// ARM64 Interrupt Controller HAL: GICv2 / GICv3 / Apple AICv1-v2, ARM Generic
// Timer (CNTP_TVAL_EL0 / CNTP_CTL_EL0), PCIe INTx SPI routing, and SGI IPIs.
// ============================================================================

let irqSave () : bool =
    archHalCall0 4 <> 0L

let irqRestore (enabled: bool) : unit =
    archHalCall1 5 (if enabled then 1L else 0L) |> ignore

let private irqBase1 () : uint64 =
    let dtb = uint64 (int64 (ArchBoot.dtbAddr ()))
    if dtb = 0UL then 0UL else ArmFdtRanges.detectIrqChipReg1Base dtb 0x200000UL

let irqInit () : unit =
    let kind = uint64 (ArchBoot.irqChipKind ())
    let base0 = uint64 (int64 (ArchBoot.irqChipBase ()))
    let base1 = irqBase1 ()
    let st = archEl1IrqState ()
    if st <> kptrNull then
        kWr64 st 16<bytes> (int64 kind)
        kWr64 st 24<bytes> (int64 base0)
        kWr64 st 32<bytes> (int64 base1)
        ArchHw.dsb ()
    if kind <> 0UL && base0 <> 0UL then
        ArmHal.irqChipInit kind base0 base1 |> ignore
    // Enable GICv3 SRE/PMR/IGRPEN1 (or GICv2 CPU interface) + unmask PPI 30 & SPI 35..38.
    archHalCall0 34 |> ignore

let irqAck () : int =
    let kind = uint64 (ArchBoot.irqChipKind ())
    let base0 = uint64 (int64 (ArchBoot.irqChipBase ()))
    if kind = ArmFdtRanges.IrqGicV2 && base0 <> 0UL then
        int (ArmHal.gicV2Acknowledge (irqBase1 ()))
    else 1023

let irqEoi (irq: int) : unit =
    let kind = uint64 (ArchBoot.irqChipKind ())
    let base0 = uint64 (int64 (ArchBoot.irqChipBase ()))
    if kind = ArmFdtRanges.IrqGicV2 && base0 <> 0UL then
        ArmHal.gicV2Eoi (irqBase1 ()) (uint64 irq) |> ignore

let irqMask (irq: int) : unit =
    let kind = uint64 (ArchBoot.irqChipKind ())
    let base0 = uint64 (int64 (ArchBoot.irqChipBase ()))
    if kind <> 0UL && base0 <> 0UL then
        ArmHal.irqChipDisable kind base0 (irqBase1 ()) (uint64 irq) |> ignore

let irqUnmask (irq: int) : unit =
    let kind = uint64 (ArchBoot.irqChipKind ())
    let base0 = uint64 (int64 (ArchBoot.irqChipBase ()))
    if kind <> 0UL && base0 <> 0UL then
        ArmHal.irqChipEnable kind base0 (irqBase1 ()) (uint64 irq) |> ignore

let timerArmNs (ns: int64) : unit =
    let freq = ArchHw.counterFreqHz ()
    if freq > 0L then
        let ticks = if ns <= 0L then 1L else (ns * (freq / 1000000L)) / 1000L
        archHalCall1 20 (if ticks < 1L then 1L else ticks) |> ignore

let timerStop () : unit =
    archHalCall0 21 |> ignore

let sendIpi (targetCpu: int) (vector: int) : bool =
    archHalCall2 22 (int64 targetCpu) (int64 (vector &&& 15)) <> 0L

[<NoAlloc>]
let sendNmi (targetCpu: int) : bool =
    archHalCall2 22 (int64 targetCpu) 15L <> 0L

/// GICv3 ITS / GICv2m MSI address and SPI vector encoding (0 when no ITS configured).
let msiAddress (_cpuId: int) : int64 = 0L
let msiData (vector: int) : int = vector &&& 0x3FF

/// 10 ms counter ticks from architectural CNTFRQ_EL0 (no PIT calibration needed).
let calibrateCounter10ms () : int64<tsc> =
    let freq = ArchHw.counterFreqHz ()
    let ticks = if freq >= 1000000L then freq / 100L else 240000L
    ticks * 1L<tsc>

/// ARM64 BSP interrupt controller setup (GICv3/GICv2 distributor + CPU interface + PPI 30).
let bspEarlyInit (_nativeGuest: bool) : unit =
    irqInit ()

/// ARM Generic Timer runs at exact CNTFRQ_EL0 (1:1 with CNTVCT_EL0 -> ratio = 256).
let procTimerInitCalibrate () : int =
    irqUnmask 30
    256

let mutable private dbtSliceDeadline = 0L

let arm64SliceDeadline () : int64 = dbtSliceDeadline

/// Arm ARM Generic Physical Timer (CNTP_TVAL_EL0) for `count` ticks.
let procTimerArmCount (count: int) : unit =
    let ticks = if count < 1 then 1L else int64 count
    dbtSliceDeadline <- ArchHw.rdCounter () + ticks
    archHalCall1 20 ticks |> ignore

let procTimerStopArch () : unit =
    dbtSliceDeadline <- 0L
    archHalCall0 21 |> ignore

let supervisionTimerReadyArch (_tscPerLapicX256: int) : bool = false

/// Register a VirtIO PCI INTx handler into the EL1 GICv3/GICv2 dispatch table.
/// QEMU `virt` PCIe swizzles INTA..INTD onto SPI 3..6 (GIC INTIDs 35..38).
let registerPciVirtioIntx (bus: int) (dev: int) (fn: int) (isr: MmioBase) (wake1: KPtr) (wake2: KPtr) : bool =
    let st = archEl1IrqState ()
    if st = kptrNull || isr = mmioOf 0L then false
    else
        let pin = pciRd8 (bdfOf bus dev fn) 0x3D<regoff>
        let p = if pin >= 1 && pin <= 4 then pin else 1
        let intid = 35 + ((dev + p - 1) &&& 3)
        let mutable slot = 0
        let mutable placed = false
        while slot < 8 && not placed do
            let e = kAdd st ((64 + slot * 32) * 1<bytes>)
            if kRd64 e 0<bytes> = 0L then
                kWr64 e 8<bytes> (int64 isr)
                kWr64 e 16<bytes> (int64 wake1)
                kWr64 e 24<bytes> (int64 wake2)
                ArchHw.dsb ()
                kWr64 e 0<bytes> (int64 intid)
                ArchHw.dsb ()
                irqUnmask intid
                placed <- true
            slot <- slot + 1
        placed
