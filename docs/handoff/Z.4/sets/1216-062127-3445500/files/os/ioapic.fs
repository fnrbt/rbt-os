[<AutoOpen>]
module Ioapic

// ============================================================================
// IOAPIC (from the MADT; 0xFEC00000 when there is none). Shared by every
// driver that routes a legacy or PCI INTx line: ISA IRQs via ioapicRouteIsa
// (MADT interrupt source overrides), PCI INTx via ioapicRouteGsi with the
// GSI/polarity/trigger from the ACPI _PRT (pciIrqRoute, os/acpi_client.fs).
// Needs only pci.fs (acpiIoapicAddr, acpiIoapicGsiBase, acpiIso*).
// ============================================================================
// The IOAPIC register window; mmioOf 0L = none. ioapicBase is the legacy raw
// mirror for other files (acpi_svc, ec, i2c_hid, xhci) until they move.
let mutable ioapicMmio : MmioBase = mmioOf 0L
let ioapicBaseM () : MmioBase = ioapicMmio
// int32-port: retype when users move (ioapicBase)
let mutable ioapicBase = 0
let mutable ioapicMaxRedir = 0

// IOREGSEL at +0x00, IOWIN at +0x10
let ioapicRead (reg: int) =
    let m = ioapicBaseM ()
    mmioWr32 m 0 reg
    mmioRd32 m 0x10

let ioapicWrite (reg: int) (v: int) =
    let m = ioapicBaseM ()
    mmioWr32 m 0 reg
    mmioWr32 m 0x10 v

// An absent IOAPIC reads all ones (bit tests: no 32-bit constant compares).
let ioapicAbsent (ver: int) =
    (ver &&& 0xFFFF) = 0xFFFF && ((ver >>> 16) &&& 0xFFFF) = 0xFFFF

let ioapicInit () =
    if ioapicMmio = mmioOf 0L then
        // MADT address (32-bit field), else the architectural default 0xFEC00000
        let b = if acpiIoapicAddr <> 0 then int64 acpiIoapicAddr &&& 0xFFFFFFFFL else 0xFEC00000L
        ioapicMmio <- mmioOf b
        ioapicBase <- int b
        let ver = ioapicRead 1
        if ioapicAbsent ver then
            ioapicMmio <- mmioOf 0L
            ioapicBase <- 0
        else ioapicMaxRedir <- (ver >>> 16) &&& 0xFF

// Route ISA IRQ (with its interrupt source override) to vector on cpu dest.
// MPS flags: polarity bits 0-1 (3 = active low), trigger bits 2-3 (3 = level).
let ioapicRouteIsa (irq: int) (vector: int) (dest: int) =
    let gsi = acpiIsoGsi.[irq]
    let flags = acpiIsoFlags.[irq]
    let idx = gsi - acpiIoapicGsiBase
    if ioapicMmio <> mmioOf 0L && idx >= 0 && idx <= ioapicMaxRedir then
        let pol = if (flags &&& 3) = 3 then 1 <<< 13 else 0
        let trig = if ((flags >>> 2) &&& 3) = 3 then 1 <<< 15 else 0
        ioapicWrite (0x10 + idx * 2) (1 <<< 16)                 // mask while editing
        ioapicWrite (0x11 + idx * 2) ((dest &&& 0xFF) <<< 24)
        ioapicWrite (0x10 + idx * 2) (vector ||| pol ||| trig)
        1
    else 0

// Route a GSI (e.g. a PCI INTx from pciIrqRoute) to vector on cpu dest.
// activeLow / level are 0/1. Returns 1 if the GSI is on this IOAPIC.
let ioapicRouteGsi (gsi: int) (vector: int) (dest: int) (activeLow: int) (level: int) =
    ioapicInit ()
    let idx = gsi - acpiIoapicGsiBase
    if ioapicMmio <> mmioOf 0L && idx >= 0 && idx <= ioapicMaxRedir then
        let pol = if activeLow = 1 then 1 <<< 13 else 0
        let trig = if level = 1 then 1 <<< 15 else 0
        ioapicWrite (0x10 + idx * 2) (1 <<< 16)                 // mask while editing
        ioapicWrite (0x11 + idx * 2) ((dest &&& 0xFF) <<< 24)
        ioapicWrite (0x10 + idx * 2) (vector ||| pol ||| trig)
        1
    else 0
