[<AutoOpen>]
module HvAcpi

// ============================================================================
// Guest ACPI (track H): enough for a systemd distro. RSDP / XSDT / FADT /
// MADT / DSDT at guest 0xE0000, classic (not hardware-reduced) fixed
// hardware in the VMM proc:
//   PM1a_EVT 0x600 (status, enable: PWRBTN bit 8), PM1a_CNT 0x604 (SCI_EN,
//   SLP_TYP / SLP_EN: S5 = power off), PM timer 0x608 (3.579545 MHz, 24 bit),
//   SCI on ISA IRQ 9 (level, active high), reset register 0xCF9 = 6.
// DSDT: just \_S5. The power button is the fixed-feature button, raised
// by the VMM (e.g. the compositor's CLOSE on the VM window).
// ============================================================================

let HV_ACPI_GPA = 0xE0000
let HV_PM_BASE = 0x600
let HV_SCI = 9

let acpiSum (a: int) (n: int) =
    let mutable s = 0
    let mutable i = 0
    while i < n do
        s <- s + ptrRead8 (a + i)
        i <- i + 1
    (256 - (s &&& 0xFF)) &&& 0xFF

let acpiSig4 (a: int) (s: string) =
    let _ = vmPutStrAtRaw a s
    ()

// Standard 36-byte header; checksum filled by acpiSeal
let acpiHeader (a: int) (sg: string) (len: int) (rev: int) =
    memzero a len
    acpiSig4 a sg
    ptrWrite32 (a + 4) len
    ptrWrite8 (a + 8) rev
    let _ = vmPutStrAtRaw (a + 10) "FSCVMM"
    let _ = vmPutStrAtRaw (a + 16) "FSCVMM01"
    ptrWrite32 (a + 24) 1
    let _ = vmPutStrAtRaw (a + 28) "FSC "
    ptrWrite32 (a + 32) 1

let acpiSeal (a: int) =
    ptrWrite8 (a + 9) 0
    ptrWrite8 (a + 9) (acpiSum a (ptrRead32 (a + 4)))

// Generic address structure (I/O space)
let acpiGasIo (a: int) (port: int) (bits: int) =
    ptrWrite8 a 1
    ptrWrite8 (a + 1) bits
    ptrWrite8 (a + 2) 0
    ptrWrite8 (a + 3) (if bits = 8 then 1 elif bits = 16 then 2 else 3)
    ptrWrite64 (a + 4) port

// Build the tables in guest memory at h (host address of HV_ACPI_GPA);
// returns the RSDP guest address
let vmBuildAcpi (h: int) (ncpu: int) : int =
    memzero h 0x4000
    let rsdp = h
    let xsdt = h + 0x100
    let fadt = h + 0x200
    let madt = h + 0x400
    let dsdt = h + 0x800
    let g (x: int) = HV_ACPI_GPA + (x - h)
    // DSDT: Name (_S5_, Package () { 5, 5, 0, 0 })
    let aml = [| 0x08; 0x5F; 0x53; 0x35; 0x5F; 0x12; 0x08; 0x04; 0x0A; 0x05; 0x0A; 0x05; 0x00; 0x00 |]
    acpiHeader dsdt "DSDT" (36 + Array.length aml) 2
    let mutable i = 0
    while i < Array.length aml do
        ptrWrite8 (dsdt + 36 + i) aml.[i]
        i <- i + 1
    acpiSeal dsdt
    // FACS (64-byte aligned, no checksum)
    let facs = h + 0x1000
    memzero facs 64
    acpiSig4 facs "FACS"
    ptrWrite32 (facs + 4) 64
    ptrWrite8 (facs + 32) 2
    // FADT (rev 5, 268 bytes)
    acpiHeader fadt "FACP" 268 5
    ptrWrite32 (fadt + 36) 0                      // FACS via X_FIRMWARE_CTRL only
    ptrWrite32 (fadt + 40) (g dsdt)
    ptrWrite64 (fadt + 132) (g facs)
    ptrWrite16 (fadt + 46) HV_SCI
    ptrWrite32 (fadt + 48) 0                      // SMI_CMD 0: always in ACPI mode
    ptrWrite32 (fadt + 56) HV_PM_BASE             // PM1a_EVT_BLK
    ptrWrite32 (fadt + 64) (HV_PM_BASE + 4)       // PM1a_CNT_BLK
    ptrWrite32 (fadt + 76) (HV_PM_BASE + 8)       // PM_TMR_BLK
    ptrWrite8 (fadt + 88) 4                       // PM1_EVT_LEN
    ptrWrite8 (fadt + 89) 2                       // PM1_CNT_LEN
    ptrWrite8 (fadt + 91) 4                       // PM_TMR_LEN
    ptrWrite16 (fadt + 96) 101                    // P_LVL2_LAT > 100: no C2
    ptrWrite16 (fadt + 98) 1001                   // P_LVL3_LAT > 1000: no C3
    ptrWrite16 (fadt + 109) 0                     // IAPC_BOOT_ARCH: no legacy devices claimed
    // flags: WBINVD(0) PROC_C1(2) SLP_BUTTON(5: control method/absent) RESET_REG_SUP(10)
    ptrWrite32 (fadt + 112) ((1 <<< 0) ||| (1 <<< 2) ||| (1 <<< 5) ||| (1 <<< 10))
    acpiGasIo (fadt + 116) 0xCF9 8                // RESET_REG
    ptrWrite8 (fadt + 128) 6                      // RESET_VALUE
    ptrWrite8 (fadt + 131) 5                      // FADT minor 1
    ptrWrite64 (fadt + 140) (g dsdt)              // X_DSDT
    acpiGasIo (fadt + 148) HV_PM_BASE 32          // X_PM1a_EVT_BLK
    acpiGasIo (fadt + 172) (HV_PM_BASE + 4) 16    // X_PM1a_CNT_BLK
    acpiGasIo (fadt + 208) (HV_PM_BASE + 8) 32    // X_PM_TMR_BLK
    acpiSeal fadt
    // MADT: local x2APICs, IOAPIC, overrides (IRQ0 -> GSI2, SCI level high)
    let mutable n = 44
    acpiHeader madt "APIC" 1024 3
    ptrWrite32 (madt + 36) 0xFEE00000
    ptrWrite32 (madt + 40) 0                      // no 8259 pair
    i <- 0
    while i < ncpu do
        let e = madt + n
        ptrWrite8 e 9                             // processor local x2APIC
        ptrWrite8 (e + 1) 16
        ptrWrite32 (e + 4) i
        ptrWrite32 (e + 8) 1
        ptrWrite32 (e + 12) i
        n <- n + 16
        i <- i + 1
    let io = madt + n
    ptrWrite8 io 1
    ptrWrite8 (io + 1) 12
    ptrWrite8 (io + 2) ncpu
    ptrWrite32 (io + 4) 0xFEC00000
    ptrWrite32 (io + 8) 0
    n <- n + 12
    let o1 = madt + n
    ptrWrite8 o1 2
    ptrWrite8 (o1 + 1) 10
    ptrWrite8 (o1 + 3) 0
    ptrWrite32 (o1 + 4) 2
    ptrWrite16 (o1 + 8) 0
    n <- n + 10
    let o2 = madt + n
    ptrWrite8 o2 2
    ptrWrite8 (o2 + 1) 10
    ptrWrite8 (o2 + 3) HV_SCI
    ptrWrite32 (o2 + 4) HV_SCI
    ptrWrite16 (o2 + 8) 0x0D                      // active high, level
    n <- n + 10
    // x2APIC NMI for all processors (LINT1)
    let nm = madt + n
    ptrWrite8 nm 10
    ptrWrite8 (nm + 1) 12
    ptrWrite16 (nm + 2) 0
    ptrWrite32 (nm + 4) (-1 &&& hvM32)
    ptrWrite8 (nm + 8) 1
    n <- n + 12
    ptrWrite32 (madt + 4) n
    acpiSeal madt
    // XSDT
    acpiHeader xsdt "XSDT" (36 + 16) 1
    ptrWrite64 (xsdt + 36) (g fadt)
    ptrWrite64 (xsdt + 44) (g madt)
    acpiSeal xsdt
    // RSDP (rev 2, 36 bytes)
    memzero rsdp 36
    let _ = vmPutStrAtRaw rsdp "RSD PTR "
    let _ = vmPutStrAtRaw (rsdp + 9) "FSCVMM"
    ptrWrite8 (rsdp + 15) 2
    ptrWrite32 (rsdp + 16) 0                      // no RSDT
    ptrWrite32 (rsdp + 20) 36
    ptrWrite64 (rsdp + 24) (g xsdt)
    ptrWrite8 (rsdp + 8) (acpiSum rsdp 20)
    ptrWrite8 (rsdp + 32) (acpiSum rsdp 36)
    HV_ACPI_GPA

// ---- fixed hardware (VMM proc) -------------------------------------------
// VM block fields
let VM_PM1STS = 0x2B70
let VM_PM1EN = 0x2B78
let VM_PM1CNT = 0x2B80

let vmSciUpdate (vm: int) =
    let pending = ptrRead64 (vm + VM_PM1STS) &&& ptrRead64 (vm + VM_PM1EN)
    let sciEn = ptrRead64 (vm + VM_PM1CNT) &&& 1
    vIoapicSetIrq vm HV_SCI (if pending <> 0 && sciEn = 1 then 1 else 0)

// The fixed power button (PWRBTN_STS, bit 8)
let vmPowerButton (vm: int) =
    ptrWrite64 (vm + VM_PM1STS) (ptrRead64 (vm + VM_PM1STS) ||| 0x100)
    vmSciUpdate vm

let vmPmTimer (vm: int) =
    let hz = ptrRead64 (vm + VM_TSCHZ)
    let d = cpuRdtsc () - ptrRead64 (vm + VM_BOOTTSC)
    // 3579545 Hz from TSC ticks without overflow: (d / hz) s + remainder
    let s = d / hz
    let r = d % hz
    ((s * 3579545) + (r * 3579545) / hz) &&& 0xFFFFFF

// Port read in 0x600..0x60B; -1 = not ours
let vmPmRead (vm: int) (port: int) (size: int) : int =
    let o = port - HV_PM_BASE
    if o = 0 then (ptrRead64 (vm + VM_PM1STS) ||| ((ptrRead64 (vm + VM_PM1EN)) <<< 16)) &&& hvSizeMask size
    elif o = 2 then ptrRead64 (vm + VM_PM1EN) &&& hvSizeMask size
    elif o = 4 then ptrRead64 (vm + VM_PM1CNT) &&& hvSizeMask size
    elif o = 8 then vmPmTimer vm &&& hvSizeMask size
    else hvSizeMask size

// Port write; returns 1 if the guest entered S5 (power off)
let vmPmWrite (vm: int) (port: int) (size: int) (x: int) : int =
    let o = port - HV_PM_BASE
    let mutable off = 0
    if o = 0 then
        // status: write 1 to clear (low half); a dword write also sets enable
        ptrWrite64 (vm + VM_PM1STS) (ptrRead64 (vm + VM_PM1STS) &&& ~~~(x &&& 0xFFFF))
        if size = 4 then ptrWrite64 (vm + VM_PM1EN) ((x >>> 16) &&& 0xFFFF)
    elif o = 2 then ptrWrite64 (vm + VM_PM1EN) (x &&& 0xFFFF)
    elif o = 4 then
        // SLP_EN (bit 13) with SLP_TYP 5 = S5
        if x &&& 0x2000 <> 0 && (x >>> 10) &&& 7 = 5 then off <- 1
        // SCI_EN is fixed at 1 (no SMI_CMD)
        ptrWrite64 (vm + VM_PM1CNT) ((x &&& 0x1C07) ||| 1)
    vmSciUpdate vm
    off
