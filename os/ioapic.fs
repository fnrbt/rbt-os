[<AutoOpen>]
module Ioapic

// ============================================================================
// IOAPIC (from the MADT; 0xFEC00000 when there is none). Shared by every
// driver that routes a legacy or PCI INTx line: ISA IRQs via ioapicRouteIsa
// (MADT interrupt source overrides), PCI INTx via ioapicRouteGsi with the
// GSI/polarity/trigger from the ACPI _PRT (pciIrqRoute, os/acpi_client.fs).
// Needs only pci.fs (acpiIoapicAddr, acpiIoapicGsiBase, acpiIso*).
// ============================================================================
let mutable ioapicBase = 0
let mutable ioapicMaxRedir = 0

let ioapicRead (reg: int) =
    ptrWrite32 ioapicBase reg
    ptrRead32 (ioapicBase + 0x10)

let ioapicWrite (reg: int) (v: int) =
    ptrWrite32 ioapicBase reg
    ptrWrite32 (ioapicBase + 0x10) v

let ioapicInit () =
    if ioapicBase = 0 then
        let b = if acpiIoapicAddr <> 0 then acpiIoapicAddr else (0xFEC <<< 20)
        ioapicBase <- b
        let ver = ioapicRead 1
        if ver = acpiU32 0xFFFF 0xFFFF then ioapicBase <- 0
        else ioapicMaxRedir <- (ver >>> 16) &&& 0xFF

// Route ISA IRQ (with its interrupt source override) to vector on cpu dest.
// MPS flags: polarity bits 0-1 (3 = active low), trigger bits 2-3 (3 = level).
let ioapicRouteIsa (irq: int) (vector: int) (dest: int) =
    let gsi = acpiIsoGsi.[irq]
    let flags = acpiIsoFlags.[irq]
    let idx = gsi - acpiIoapicGsiBase
    if ioapicBase <> 0 && idx >= 0 && idx <= ioapicMaxRedir then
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
    if ioapicBase <> 0 && idx >= 0 && idx <= ioapicMaxRedir then
        let pol = if activeLow = 1 then 1 <<< 13 else 0
        let trig = if level = 1 then 1 <<< 15 else 0
        ioapicWrite (0x10 + idx * 2) (1 <<< 16)                 // mask while editing
        ioapicWrite (0x11 + idx * 2) ((dest &&& 0xFF) <<< 24)
        ioapicWrite (0x10 + idx * 2) (vector ||| pol ||| trig)
        1
    else 0
