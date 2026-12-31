[<AutoOpen>]
module Ioapic

// ============================================================================
// IOAPIC (from the MADT; 0xFEC00000 when there is none). Shared by every
// driver that routes a legacy or PCI INTx line: ISA IRQs via ioapicRouteIsa
// (MADT interrupt source overrides), PCI INTx via ioapicRouteGsi with the
// GSI/polarity/trigger from the ACPI _PRT (pciIrqRoute, lib/protocols/acpi_client.fs).
// Needs only pci.fs (acpiIoapicAddr, acpiIoapicGsiBase, acpiIso*).
// ============================================================================
// The IOAPIC register window; mmioOf 0L = none. ioapicBase is the legacy raw
// mirror for ec, i2c_hid and xhci until they move.
let mutable ioapicMmio : MmioBase = mmioOf 0L
let ioapicBaseM () : MmioBase = ioapicMmio
// int32-port: retype when users move (ioapicBase)
let mutable ioapicBase = 0
let mutable ioapicMaxRedir = 0

// Protect the indexed window against other CPUs and the IRQ mask stub.
let ioapicReadReg (reg: int<regoff>) =
    let l = ioapicLock ()
    let enabled = irqSaveDisable ()
    spinLockK l
    let m = ioapicBaseM ()
    regWr32 m 0<regoff> (int reg)
    let v = regRd32 m 0x10<regoff>
    spinUnlockK l
    irqRestore enabled
    v

let ioapicWriteRegAt (m: MmioBase) (reg: int<regoff>) (v: int) =
    let l = ioapicLock ()
    let enabled = irqSaveDisable ()
    spinLockK l
    regWr32 m 0<regoff> (int reg)
    regWr32 m 0x10<regoff> v
    spinUnlockK l
    irqRestore enabled

let ioapicWriteReg reg value = ioapicWriteRegAt (ioapicBaseM ()) reg value

let ioapicRead (reg: int) = ioapicReadReg (reg * 1<regoff>)
let ioapicWrite (reg: int) (v: int) = ioapicWriteReg (reg * 1<regoff>) v

// An absent IOAPIC reads all ones (bit tests: no 32-bit constant compares).
let ioapicAbsent (ver: int) =
    (ver &&& 0xFFFF) = 0xFFFF && ((ver >>> 16) &&& 0xFFFF) = 0xFFFF

let ioapicInit () =
    if not ArchHw.isArm64 && ioapicMmio = mmioOf 0L then
        let l = ioapicLock ()
        let enabled = irqSaveDisable ()
        spinLockK l
        if ioapicMmio = mmioOf 0L then
            let p = if acpiIoapicAddr <> acpiNone then acpiIoapicAddr else paddrOf 0xFEC00000L
            let m = mmioOf (int64 (kvaOfPaddr p))
            regWr32 m 0<regoff> 1
            let ver = regRd32 m 0x10<regoff>
            if not (ioapicAbsent ver) then
                ioapicMaxRedir <- (ver >>> 16) &&& 0xFF
                let mutable pin = 0
                while pin <= ioapicMaxRedir do
                    regWr32 m 0<regoff> (0x10 + pin * 2)
                    regWr32 m 0x10<regoff> 0x10000
                    pin <- pin + 1
                ioapicBase <- int (int64 m)
                ioapicMmio <- m
        spinUnlockK l
        irqRestore enabled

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
