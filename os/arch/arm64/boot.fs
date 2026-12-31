module ArchBoot

// ============================================================================
// ARM64 Boot Handoff HAL: FDT / Device Tree memory map, CPUs, console,
// interrupt controller, ECAM PCIe discovery, QEMU virt fw_cfg MMIO (0x09020000),
// and ARM PL031 RTC wall clock (0x09010000).
// ============================================================================

open Raw

let private bi () : int64 = archBootInfoPtr ()
let private biRd (off: int64) : int64 =
    let p = bi ()
    if p = 0L then 0L else rd64 (p + off)

let bootPage () : KPtr = kptrOf (bi ())
let dtbAddr () : PAddr = paddrOf (biRd 0L)
let ramBase () : PAddr = paddrOf (biRd 16L)
let ramSize () : int64<bytes> = biRd 24L * 1L<bytes>
let cpuCount () : int = int (biRd 32L)
let rsdpAddr () : PAddr = paddrOf 0L
let consoleKind () : int =
    let k = int (biRd 0xD00L)
    if k <> 0 then k else 1
let consoleBase () : PAddr =
    let b = biRd 0xD08L
    paddrOf (if b <> 0L then b else biRd 8L)
let irqChipKind () : int = int (biRd 0xD10L)
let irqChipBase () : PAddr = paddrOf (biRd 0xD18L)

let mutable private fbBasePhys : PAddr = paddrOf 0L
let mutable private fbW : int<px> = 0<px>
let mutable private fbH : int<px> = 0<px>
let mutable private fbStr : int<bytes> = 0<bytes>

let setFramebuffer (phys: PAddr) (w: int<px>) (h: int<px>) (stride: int<bytes>) : unit =
    fbBasePhys <- phys
    fbW <- w
    fbH <- h
    fbStr <- stride

let fbBase () : PAddr = fbBasePhys
let fbWidth () : int<px> = fbW
let fbHeight () : int<px> = fbH
let fbStride () : int<bytes> = fbStr

// QEMU ARM64 `virt` fw_cfg MMIO (0x09020000, published at arm_boot_info + 0xD88 when mapped):
//   +0x00: data register (8-bit/64-bit)
//   +0x08: 16-bit big-endian selector register
let private fwCfgBase () : int64 = biRd 0xD88L

let fwcfgSel (key: int) : unit =
    let b = fwCfgBase ()
    if b <> 0L then
        let be = ((key &&& 0xFF) <<< 8) ||| ((key >>> 8) &&& 0xFF)
        wr16 (b + 8L) be
        ArchHw.dsb ()

let fwcfgByte () : int =
    let b = fwCfgBase ()
    if b = 0L then 0 else rd8 b &&& 0xFF

let fwcfgPresent () : int =
    let b = fwCfgBase ()
    if b = 0L then 0
    else
        fwcfgSel 0
        let b0 = fwcfgByte ()
        let b1 = fwcfgByte ()
        let b2 = fwcfgByte ()
        let b3 = fwcfgByte ()
        let sigv = (b0 <<< 24) ||| (b1 <<< 16) ||| (b2 <<< 8) ||| b3
        if sigv = 0x51454D55 then 1 else 0

/// ARM PL031 RTC wall-clock seconds (0x09010000 on QEMU virt, published at arm_boot_info + 0xD90).
let wallClockSeconds () : int64 =
    let rtc = biRd 0xD90L
    if rtc = 0L then 0L
    else int64 (uint32 (rd32 rtc))

/// ARM64 keeps synchronous PL011/S5L UART output rather than legacy ISA IRQ 4.
let hasLegacySerialIrq () : bool = false

/// Trigger a QEMU ARM64 virt fw_cfg MMIO DMA transfer (+0x10 64-bit big-endian address).
let fwcfgDmaWrite (descDma: DmaAddr) : unit =
    let b = fwCfgBase ()
    if b <> 0L then
        let swap32 (x: int) =
            ((x &&& 0xFF) <<< 24) ||| ((x &&& 0xFF00) <<< 8) ||| ((x >>> 8) &&& 0xFF00) ||| ((x >>> 24) &&& 0xFF)
        let hi = int64 (uint32 (swap32 (dmaHi32 descDma)))
        let lo = int64 (uint32 (swap32 (dmaLo32 descDma)))
        // Little-endian 64-bit store of big-endian 64-bit address: low 32 bits = BSWAP(hi), high 32 bits = BSWAP(lo)
        wr64 (b + 0x10L) (hi ||| (lo <<< 32))
        ArchHw.dsb ()

/// Initialize ARM64 boot facts: calibrate shared Time from CNTFRQ_EL0 and configure PCIe ECAM from FDT.
let archBootInit () : unit =
    let freqHz = ArchHw.counterFreqHz ()
    if freqHz >= 1000000L then
        timeSetTscPerUs (freqHz / 1000000L)
    let ecam = biRd 0xD60L
    let ecamSz = biRd 0xD68L
    let inUserSlot (a: int64) = a >= 0x4000000000L && a < 0x4040000000L
    if ecam <> 0L && ecamSz >= 0x100000L && not (inUserSlot ecam) then
        let maxBus = min 255 (int ((ecamSz >>> 20) - 1L))
        hwSetEcam (paddrOf ecam) maxBus
    else
        let dtb = uint64 (int64 (dtbAddr ()))
        if dtb <> 0UL then
            let e = ArmFdtRanges.pcieEcamBase dtb 0x200000UL
            let sz = ArmFdtRanges.pcieEcamSize dtb 0x200000UL
            if e <> 0UL && sz >= 0x100000UL && not (inUserSlot (int64 e)) then
                let busEnd = int (ArmFdtRanges.pcieBusEnd dtb 0x200000UL)
                let maxBus = if busEnd > 0 then busEnd else int ((sz >>> 20) - 1UL)
                hwSetEcam (paddrOf (int64 e)) (if maxBus > 255 then 255 else maxBus)
