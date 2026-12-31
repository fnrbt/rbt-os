module ArchBoot

// ============================================================================
// x86_64 Boot Handoff HAL: UEFI memory map, GOP framebuffer, ACPI RSDP,
// and native VMM boot-info page facts (wraps os/rt_boot.fs).
// ============================================================================

let archBootInit () : unit = ()

let bootPage () : KPtr = kptrOf (rtBootPage ())

let ramBase () : PAddr = paddrOf 0L

let ramSize () : int64<bytes> =
    let mutable total = 0L
    let n = bootMemDescCount ()
    let mutable i = 0
    while i < n do
        if bootMemDescType i = 7 then
            total <- total + bootMemDescPages i * 4096L
        i <- i + 1
    total * 1L<bytes>

let cpuCount () : int = bootCpuCount ()
let dtbAddr () : PAddr = paddrOf 0L
let rsdpAddr () : PAddr = bootRsdp ()
let fbBase () : PAddr = bootGopFb ()
let fbWidth () : int<px> = bootGopW ()
let fbHeight () : int<px> = bootGopH ()
let fbStride () : int<bytes> = bootGopStride ()
let consoleKind () : int = 1
let consoleBase () : PAddr = paddrOf 0x3F8L
let irqChipKind () : int = 1
let irqChipBase () : PAddr = paddrOf 0xFEE00000L

// QEMU fw_cfg I/O ports (0x510 selector, 0x511 data) on x86_64
let fwcfgSel (key: int) : unit = ioWr16 (ioPortOf 0x510) 0<regoff> key
let fwcfgByte () : int = ioRd8 (ioPortOf 0x511) 0<regoff> &&& 0xFF
let fwcfgPresent () : int =
    if not (bootFirmwareAvailable ()) then 0
    else
        fwcfgSel 0
        let b0 = fwcfgByte ()
        let b1 = fwcfgByte ()
        let b2 = fwcfgByte ()
        let b3 = fwcfgByte ()
        let sigv = (b0 <<< 24) ||| (b1 <<< 16) ||| (b2 <<< 8) ||| b3
        if sigv = 0x51454D55 then 1 else 0

/// Optional arch wall-clock seconds (0 = fall back to BootExt CMOS RTC).
let wallClockSeconds () : int64 = 0L

/// Whether this platform uses x86 legacy serial IRQ 4 worker after dispatch.
let hasLegacySerialIrq () : bool = true

/// Trigger a QEMU fw_cfg DMA transfer for a 16-byte big-endian descriptor at `descDma`.
let fwcfgDmaWrite (descDma: DmaAddr) : unit =
    let swap32 (x: int) =
        ((x &&& 0xFF) <<< 24) ||| ((x &&& 0xFF00) <<< 8) ||| ((x >>> 8) &&& 0xFF00) ||| ((x >>> 24) &&& 0xFF)
    ioWr32 (ioPortOf 0x514) 0<regoff> (swap32 (dmaHi32 descDma))
    ioWr32 (ioPortOf 0x518) 0<regoff> (swap32 (dmaLo32 descDma))
