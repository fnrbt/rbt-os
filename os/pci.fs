[<AutoOpen>]
module Pci

// ============================================================================
// PIC — 8259 Programmable Interrupt Controller
// ============================================================================

let picDisable () =
    // Remap first (so spurious IRQs don't hit exception vectors)
    portOut8 0x20 0x11; ioWait ()
    portOut8 0xA0 0x11; ioWait ()
    portOut8 0x21 32;   ioWait ()
    portOut8 0xA1 40;   ioWait ()
    portOut8 0x21 0x04; ioWait ()
    portOut8 0xA1 0x02; ioWait ()
    portOut8 0x21 0x01; ioWait ()
    portOut8 0xA1 0x01; ioWait ()
    // Mask ALL IRQs on both PICs
    portOut8 0x21 0xFF
    portOut8 0xA1 0xFF

// ============================================================================
// ACPI discovery (real-hardware bring-up)
// ============================================================================
// The UEFI stub hands over only the memory map, not the SystemTable, so the
// RSDP is found by (1) locating the EFI_SYSTEM_TABLE ("IBI SYST") in
// RuntimeServicesData and reading its ACPI configuration-table entry, then
// (2) scanning ACPI reclaim/NVS memory and (3) the legacy E0000-FFFFF window.
// From the XSDT/RSDT we take the MADT (CPU APIC IDs, LAPIC/IOAPIC bases) and
// the MCFG (PCIe ECAM base). Everything degrades to the old behaviour
// (port-I/O PCI config, broadcast SIPI) when a table is missing.

let mutable acpiRsdp = 0
let mutable acpiRsdpVia = 0       // 4 = boot-info SystemTable, 1 = scanned EFI config table, 2 = ACPI memory scan, 3 = legacy BIOS area
let mutable acpiMadt = 0
let mutable acpiMcfg = 0
let mutable acpiLapicAddr = 0
let mutable acpiIoapicAddr = 0
let mutable acpiIoapicCount = 0
let mutable acpiCpuCount = 0      // enabled CPUs listed in the MADT (BSP included)
let acpiMaxCpuIds = 64
let acpiCpuIds : int[] = Array.zeroCreate 64   // their APIC IDs, MADT order
let mutable acpiFadt = 0
let mutable acpiHpet = 0          // HPET table (base address GAS at +44)
let mutable acpiDsdt = 0
// MADT: first IOAPIC's GSI base; ISA IRQ -> GSI / MPS flags (interrupt
// source overrides, identity with flags 0 when none)
let mutable acpiIoapicGsiBase = 0
let acpiIsoGsi : int[] = [| 0; 1; 2; 3; 4; 5; 6; 7; 8; 9; 10; 11; 12; 13; 14; 15 |]
let acpiIsoFlags : int[] = Array.zeroCreate 16
// FADT: power management (reboot/poweroff)
let mutable acpiResetSup = 0      // Flags bit 10
let mutable acpiResetSpace = 0    // RESET_REG GAS space (0 mem, 1 I/O, 2 PCI cfg)
let mutable acpiResetAddr = 0
let mutable acpiResetVal = 0
let mutable acpiPm1aCnt = 0       // PM1a/b control I/O ports
let mutable acpiPm1bCnt = 0
let mutable acpiSmiCmd = 0
let mutable acpiEnableVal = 0
let mutable acpiBootArch = -1     // IAPC_BOOT_ARCH (-1 = not in this FADT)
let mutable acpiSlpTypA = -1      // \_S5 package (from the DSDT), -1 = not found
let mutable acpiSlpTypB = -1
let mutable acpiPmTmrPort = 0     // ACPI PM timer (3.579545 MHz) I/O port, 0 = none
let mutable acpiPmTmr32 = 0       // 1 = 32-bit counter, 0 = 24-bit
let mutable pciEcamBase = 0       // 0 = no MCFG: use port I/O 0xCF8/0xCFC
let mutable pciEcamBusEnd = 0

// 32-bit constants >= 0x80000000 must not be written as literals (they
// sign-extend), so build them from 16-bit halves.
let acpiU32 (hi: int) (lo: int) = (hi <<< 16) ||| lo

let acpiSum (addr: int) (len: int) =
    let mutable s = 0
    let mutable i = 0
    while i < len do
        s <- s + ptrRead8 (addr + i)
        i <- i + 1
    s &&& 0xFF

// "RSD PTR " + valid ACPI 1.0 checksum over the first 20 bytes
let acpiIsRsdp (a: int) =
    if ptrRead32 a <> 0x20445352 then 0
    elif ptrRead32 (a + 4) <> 0x20525450 then 0
    elif acpiSum a 20 <> 0 then 0
    else 1

// EFI_SYSTEM_TABLE: "IBI SYST", sane table count, non-null table pointer
let acpiIsSystemTable (a: int) =
    if ptrRead32 a <> 0x20494249 then 0
    elif ptrRead32 (a + 4) <> 0x54535953 then 0
    else
        let n = ptrRead64 (a + 0x68)
        if n < 1 || n > 256 || ptrRead64 (a + 0x70) = 0 then 0 else 1

// ACPI 2.0 GUID 8868e871-e4f1-11d3-bc22-0080c73c8881,
// ACPI 1.0 GUID eb9d2d30-2d88-11d3-9a16-0090273fc14d
let acpiGuidIs20 (g: int) =
    if ptrRead32 g <> acpiU32 0x8868 0xE871 then 0
    elif ptrRead32 (g + 4) <> 0x11D3E4F1 then 0
    else 1

let acpiGuidIs10 (g: int) =
    if ptrRead32 g <> acpiU32 0xEB9D 0x2D30 then 0
    elif ptrRead32 (g + 4) <> 0x11D32D88 then 0
    else 1

// RSDP from the system table's configuration table (prefers ACPI 2.0)
let acpiRsdpFromSystemTable (st: int) =
    let n = ptrRead64 (st + 0x68)
    let ct = ptrRead64 (st + 0x70)
    let mutable r20 = 0
    let mutable r10 = 0
    let mutable i = 0
    while i < n do
        let e = ct + i * 24
        if acpiGuidIs20 e = 1 then r20 <- ptrRead64 (e + 16)
        if acpiGuidIs10 e = 1 then r10 <- ptrRead64 (e + 16)
        i <- i + 1
    if r20 <> 0 && acpiIsRsdp r20 = 1 then r20
    elif r10 <> 0 && acpiIsRsdp r10 = 1 then r10
    else 0

let acpiScanForSystemTable (start: int) (bytes: int) =
    let mutable a = start
    let mutable found = 0
    while a < start + bytes && found = 0 do
        if acpiIsSystemTable a = 1 then
            found <- acpiRsdpFromSystemTable a
        a <- a + 8
    found

let acpiScanForRsdp (start: int) (bytes: int) =
    let mutable a = start
    let mutable found = 0
    while a < start + bytes && found = 0 do
        if acpiIsRsdp a = 1 then found <- a
        a <- a + 16
    found

// Scan every UEFI memory-map region of type typ with the given scanner
// (0 = system-table scan, 1 = RSDP scan).
let acpiScanMap (typ: int) (mode: int) =
    let mapBase = ctxRead64 ctxMemoryMapBase
    let mapCount = ctxRead64 ctxMemoryMapCount
    let descSize = ctxRead64 ctxMemoryMapDescSize
    let mutable found = 0
    let mutable di = 0
    if mapBase <> 0 && descSize <> 0 then
        while di < mapCount && found = 0 do
            let desc = mapBase + di * descSize
            if ptrRead32 desc = typ then
                let phys = ptrRead64 (desc + 8)
                let bytes = ptrRead64 (desc + 24) * 4096
                if mode = 0 then found <- acpiScanForSystemTable phys bytes
                else found <- acpiScanForRsdp phys bytes
            di <- di + 1
    found

// Boot-info page from the UEFI stub (ctx[64], version >= 1): +0x00..+0x23
// GOP fields (old phys 0x1000 layout), +0x28 EFI SystemTable, +0x30 image
// handle, +0x38 version. Cached by acpiInit (other CPUs' contexts lack it).
let ctxBootInfo = 64
let mutable bootInfoAddr = 0

let bootInfoInit () =
    let b = ctxRead64 ctxBootInfo
    if b <> 0 && ptrRead64 (b + 0x38) >= 1 then bootInfoAddr <- b

// GOP info block (same layout as the legacy phys 0x1000 copy): the boot-info
// page if valid, else the legacy copy, else 0. gpu_drv's gopReadInfo and the
// panic screen read through this.
let bootGopInfo () =
    if bootInfoAddr <> 0 && ptrRead32 (bootInfoAddr + 0x20) = 0x474F5021 then bootInfoAddr
    elif ptrRead32 0x1020 = 0x474F5021 then 0x1000
    else 0

// RSDP via the SystemTable the stub handed over (0 if none)
let acpiRsdpFromBootInfo () =
    if bootInfoAddr = 0 then 0
    else
        let st = ptrRead64 (bootInfoAddr + 0x28)
        if st <> 0 && acpiIsSystemTable st = 1 then acpiRsdpFromSystemTable st else 0

let acpiFindRsdp () =
    let viaBi = acpiRsdpFromBootInfo ()
    let viaSt = if viaBi <> 0 then viaBi else acpiScanMap 6 0   // else scan EfiRuntimeServicesData
    if viaSt <> 0 then
        let via = if viaBi <> 0 then 4 else 1   // 4 = boot-info SystemTable
        acpiRsdpVia <- via
        viaSt
    else
        let viaReclaim = acpiScanMap 9 1  // EfiACPIReclaimMemory
        let viaNvs = if viaReclaim = 0 then acpiScanMap 10 1 else 0
        if viaReclaim <> 0 then
            acpiRsdpVia <- 2
            viaReclaim
        elif viaNvs <> 0 then
            acpiRsdpVia <- 2
            viaNvs
        else
            let legacy = acpiScanForRsdp 0xE0000 0x20000
            if legacy <> 0 then acpiRsdpVia <- 3
            legacy

// Remember the tables we use from one XSDT/RSDT entry
let acpiNoteTable (t: int) =
    if t <> 0 then
        let sigv = ptrRead32 t
        if sigv = 0x43495041 then acpiMadt <- t      // "APIC"
        if sigv = 0x4746434D then acpiMcfg <- t      // "MCFG"
        if sigv = 0x50434146 then acpiFadt <- t      // "FACP"
        if sigv = 0x54455048 then acpiHpet <- t      // "HPET"

let acpiWalkSdt (rsdp: int) =
    let rev = ptrRead8 (rsdp + 15)
    let xsdt = if rev >= 2 then ptrRead64 (rsdp + 24) else 0
    let sdt = if xsdt <> 0 then xsdt else ptrRead32 (rsdp + 16)
    let esz = if xsdt <> 0 then 8 else 4
    if sdt <> 0 then
        let len = ptrRead32 (sdt + 4)
        let count = (len - 36) / esz
        let mutable i = 0
        while i < count do
            let ep = sdt + 36 + i * esz
            let t = if esz = 8 then ptrRead64 ep else ptrRead32 ep
            acpiNoteTable t
            i <- i + 1

let acpiMadtCpu (apicId: int) (flags: int) =
    // bit 0 = enabled; online-capable-but-disabled CPUs are not started
    if flags &&& 1 = 1 && apicId < 256 then
        if acpiCpuCount < acpiMaxCpuIds then acpiCpuIds.[acpiCpuCount] <- apicId
        acpiCpuCount <- acpiCpuCount + 1

// Interrupt source override: bus(+2)=0 ISA, source IRQ(+3), GSI(+4), flags(+8)
let acpiMadtIso (e: int) =
    let irq = ptrRead8 (e + 3)
    if ptrRead8 (e + 2) = 0 && irq < 16 then
        acpiIsoGsi.[irq] <- ptrRead32 (e + 4)
        acpiIsoFlags.[irq] <- ptrRead16 (e + 8)

let acpiMadtEntry (e: int) =
    let typ = ptrRead8 e
    if typ = 0 then acpiMadtCpu (ptrRead8 (e + 3)) (ptrRead32 (e + 4))
    if typ = 9 then acpiMadtCpu (ptrRead32 (e + 4)) (ptrRead32 (e + 8))
    if typ = 1 then
        if acpiIoapicCount = 0 then
            acpiIoapicAddr <- ptrRead32 (e + 4)
            acpiIoapicGsiBase <- ptrRead32 (e + 8)
        acpiIoapicCount <- acpiIoapicCount + 1
    if typ = 2 then acpiMadtIso e
    if typ = 5 then acpiLapicAddr <- ptrRead64 (e + 4)

let acpiParseMadt (m: int) =
    acpiLapicAddr <- ptrRead32 (m + 36)
    let finish = m + ptrRead32 (m + 4)
    let mutable e = m + 44
    let mutable safety = 4096
    while e + 2 <= finish && safety > 0 do
        let len = ptrRead8 (e + 1)
        acpiMadtEntry e
        let step = if len < 2 then finish - e else len
        e <- e + step
        safety <- safety - 1

// First MCFG allocation for PCI segment 0
let acpiParseMcfg (m: int) =
    let finish = m + ptrRead32 (m + 4)
    let mutable e = m + 44
    while e + 16 <= finish do
        if pciEcamBase = 0 && ptrRead16 (e + 8) = 0 then
            pciEcamBase <- ptrRead64 e
            pciEcamBusEnd <- ptrRead8 (e + 11)
        e <- e + 16

// FADT: PM timer port (PM_TMR_BLK, else X_PM_TMR_BLK if it is in I/O space)
// \_S5_ in the DSDT: NameOp "_S5_" PackageOp PkgLength NumElements, then
// SLP_TYPa, SLP_TYPb as integer constants (BytePrefix 0x0A n, ZeroOp, OneOp)
let mutable acpiAmlLen = 1
let acpiAmlConst (q: int) =
    let b = ptrRead8 q
    if b = 0x0A then
        acpiAmlLen <- 2
        ptrRead8 (q + 1)
    elif b = 0x0B then
        acpiAmlLen <- 3
        ptrRead16 (q + 1)
    else
        acpiAmlLen <- 1
        if b = 0xFF then 0 else b

let acpiS5At (p: int) =
    // p -> "_S5_"; p+4 = PackageOp
    if ptrRead8 (p + 4) = 0x12 then
        let extra = ptrRead8 (p + 5) >>> 6
        let q = p + 6 + extra + 1           // skip PkgLength and NumElements
        acpiSlpTypA <- acpiAmlConst q
        acpiSlpTypB <- acpiAmlConst (q + acpiAmlLen)

let acpiFindS5 (dsdt: int) =
    if dsdt <> 0 && ptrRead32 dsdt = 0x54445344 then   // "DSDT"
        let finish = dsdt + ptrRead32 (dsdt + 4) - 8
        let mutable p = dsdt + 36
        while p < finish && acpiSlpTypA < 0 do
            if ptrRead32 p = 0x5F35535F then acpiS5At p    // "_S5_"
            p <- p + 1

let acpiParseFadtPower (f: int) (len: int) =
    let xd = if len >= 148 then ptrRead64 (f + 140) else 0
    let d32 = ptrRead32 (f + 40)
    let d = if xd <> 0 then xd else d32
    acpiDsdt <- d
    acpiSmiCmd <- ptrRead32 (f + 48)
    acpiEnableVal <- ptrRead8 (f + 52)
    acpiPm1aCnt <- ptrRead32 (f + 64)
    acpiPm1bCnt <- ptrRead32 (f + 68)
    if len >= 184 && acpiPm1aCnt = 0 && ptrRead8 (f + 172) = 1 then acpiPm1aCnt <- ptrRead64 (f + 176)
    if len >= 196 && acpiPm1bCnt = 0 && ptrRead8 (f + 184) = 1 then acpiPm1bCnt <- ptrRead64 (f + 188)
    if len >= 111 && ptrRead8 (f + 8) >= 2 then acpiBootArch <- ptrRead16 (f + 109)
    if len >= 129 then
        acpiResetSup <- (ptrRead32 (f + 112) >>> 10) &&& 1
        acpiResetSpace <- ptrRead8 (f + 116)
        acpiResetAddr <- ptrRead64 (f + 120)
        acpiResetVal <- ptrRead8 (f + 128)
    acpiFindS5 acpiDsdt

let acpiParseFadt (f: int) =
    let len = ptrRead32 (f + 4)
    let blk = if len >= 80 then ptrRead32 (f + 76) else 0
    let xspace = if len >= 220 then ptrRead8 (f + 208) else 0
    let xaddr = if len >= 220 then ptrRead64 (f + 212) else 0
    if blk <> 0 then acpiPmTmrPort <- blk
    elif xspace = 1 && xaddr > 0 && xaddr < 0x10000 then acpiPmTmrPort <- xaddr
    if len >= 116 then acpiPmTmr32 <- (ptrRead32 (f + 112) >>> 8) &&& 1
    acpiParseFadtPower f len


let acpiReport () =
    putS "[ACPI] rsdp="
    putx acpiRsdp
    putS " via="
    putd acpiRsdpVia
    putS " bootinfo="
    putx32 bootInfoAddr
    putS " madt="
    putx32 acpiMadt
    putS " mcfg="
    putx32 acpiMcfg
    nl ()
    putS "[ACPI] cpus="
    putd acpiCpuCount
    putS " lapic="
    putx32 acpiLapicAddr
    putS " ioapic="
    putx32 acpiIoapicAddr
    putS " ecam="
    putx pciEcamBase
    putS " buses=0-"
    putd pciEcamBusEnd
    putS " pmtmr="
    putx16 acpiPmTmrPort
    nl ()
    putS "[ACPI] irq1->gsi "
    putd acpiIsoGsi.[1]
    putS " gsibase="
    putd acpiIoapicGsiBase
    putS " hpet="
    putx32 acpiHpet
    putS " reset="
    putd acpiResetSup
    putS "/"
    putd acpiResetSpace
    putS "/"
    putx16 acpiResetAddr
    putS "/"
    putx16 acpiResetVal
    putS " pm1a="
    putx16 acpiPm1aCnt
    putS " pm1b="
    putx16 acpiPm1bCnt
    putS " s5="
    putd acpiSlpTypA
    putS ","
    putd acpiSlpTypB
    putS " bootarch="
    putd acpiBootArch
    nl ()

let acpiInit () =
    bootInfoInit ()
    acpiRsdp <- acpiFindRsdp ()
    if acpiRsdp <> 0 then
        acpiWalkSdt acpiRsdp
        if acpiMadt <> 0 then acpiParseMadt acpiMadt
        if acpiMcfg <> 0 then acpiParseMcfg acpiMcfg
        if acpiFadt <> 0 then acpiParseFadt acpiFadt
    acpiReport ()

// ============================================================================
// PCI configuration space access
// ============================================================================

let pciAddr (bus: int) (dev: int) (func: int) (offset: int) =
    (1 <<< 31) ||| (bus <<< 16) ||| (dev <<< 11) ||| (func <<< 8) ||| (offset &&& 0xFC)

// PCIe ECAM (MMCONFIG, from the ACPI MCFG) when available: the full 4 KiB
// config space and every bus the host bridge decodes. Port I/O 0xCF8/0xCFC
// (first 256 bytes only) is the fallback, e.g. on i440fx or without ACPI.
let pciEcamAddr (bus: int) (dev: int) (func: int) (offset: int) =
    pciEcamBase + (bus <<< 20) + (dev <<< 15) + (func <<< 12) + (offset &&& 0xFFC)

let pciUseEcam (bus: int) = if pciEcamBase <> 0 && bus <= pciEcamBusEnd then 1 else 0

let pciRead32 (bus: int) (dev: int) (func: int) (offset: int) =
    if pciUseEcam bus = 1 then ptrRead32 (pciEcamAddr bus dev func offset)
    elif offset >= 0x100 then acpiU32 0xFFFF 0xFFFF
    else
        portOut32 0xCF8 (pciAddr bus dev func offset)
        portIn32 0xCFC

let pciWrite32 (bus: int) (dev: int) (func: int) (offset: int) (value: int) =
    if pciUseEcam bus = 1 then ptrWrite32 (pciEcamAddr bus dev func offset) value
    elif offset < 0x100 then
        portOut32 0xCF8 (pciAddr bus dev func offset)
        portOut32 0xCFC value

let pciRead8 (bus: int) (dev: int) (func: int) (offset: int) =
    let dword = pciRead32 bus dev func (offset &&& 0xFC)
    let shift = (offset &&& 3) * 8
    (dword >>> shift) &&& 0xFF

let pciRead16 (bus: int) (dev: int) (func: int) (offset: int) =
    let dword = pciRead32 bus dev func (offset &&& 0xFC)
    let shift = (offset &&& 2) * 8
    (dword >>> shift) &&& 0xFFFF

let pciWrite16 (bus: int) (dev: int) (func: int) (offset: int) (value: int) =
    let dword = pciRead32 bus dev func (offset &&& 0xFC)
    let shift = (offset &&& 2) * 8
    let mask = ~~~(0xFFFF <<< shift)
    let newDword = (dword &&& mask) ||| ((value &&& 0xFFFF) <<< shift)
    pciWrite32 bus dev func (offset &&& 0xFC) newDword

let pciEnableBusMaster (bus: int) (dev: int) (func: int) =
    let cmd = pciRead32 bus dev func 0x04
    pciWrite32 bus dev func 0x04 (cmd ||| (1 <<< 2))

let pciEnableMemoryBusMaster (bus: int) (dev: int) (func: int) =
    let cmd = pciRead32 bus dev func 0x04
    pciWrite32 bus dev func 0x04 (cmd ||| (1 <<< 1) ||| (1 <<< 2))

// Walk PCI capability list, return config-space offset of capId, or 0 if not found
let pciFindCap (bus: int) (dev: int) (func: int) (capId: int) =
    let status = pciRead16 bus dev func 0x06
    if status &&& 0x10 = 0 then 0
    else
        let mutable ptr = pciRead8 bus dev func 0x34 &&& 0xFC
        let mutable found = 0
        let mutable safety = 48
        while ptr <> 0 && found = 0 && safety > 0 do
            let id = pciRead8 bus dev func ptr
            if id = capId then found <- ptr
            else
                ptr <- pciRead8 bus dev func (ptr + 1) &&& 0xFC
            safety <- safety - 1
        found

// ============================================================================
// MSI-X support
// ============================================================================

let mutable msixLastTableBase = 0
let mutable msixLastTableSize = 0

// Enable MSI-X on a PCI device. Sets msixLastTableBase/Size.
// Leaves function mask SET — call msixUnmask after configuring entries.
let msixEnable (bus: int) (dev: int) (func: int) (capOff: int) =
    let msgCtrl = pciRead16 bus dev func (capOff + 2)
    msixLastTableSize <- (msgCtrl &&& 0x7FF) + 1
    let tableOffBir = pciRead32 bus dev func (capOff + 4)
    let bir = tableOffBir &&& 7
    let tableOff = tableOffBir &&& ~~~7
    let barOff = 0x10 + bir * 4
    let barVal = pciRead32 bus dev func barOff &&& ~~~0xF
    msixLastTableBase <- barVal + tableOff
    // Enable MSI-X (bit 15) + function mask (bit 14)
    pciWrite16 bus dev func (capOff + 2) (msgCtrl ||| 0xC000)

// MSI-X table entry layout (16 bytes)
[<Struct>]
type MsixEntry = {
    mutable msgAddrLo: int
    mutable msgAddrHi: int
    mutable msgData: int
    mutable vectorCtrl: int
}

// Configure one MSI-X table entry: target LAPIC, given vector, unmasked
let msixSetEntry (tableBase: int) (index: int) (vector: int) =
    let mutable e = structAt<MsixEntry> (tableBase + index * 16)
    e.msgAddrLo <- 0xFEE <<< 20  // 0xFEE00000
    e.msgAddrHi <- 0
    e.msgData <- vector
    e.vectorCtrl <- 0  // unmasked

// Clear function mask to start delivering interrupts
let msixUnmask (bus: int) (dev: int) (func: int) (capOff: int) =
    let msgCtrl = pciRead16 bus dev func (capOff + 2)
    pciWrite16 bus dev func (capOff + 2) ((msgCtrl ||| 0x8000) &&& ~~~0x4000)

// Print one PCI function
let pciPrintDev (bus: int) (dev: int) (func: int) (id: int) =
    putS "  "
    putx16 (id &&& 0xFFFF); putc 58; putx16 ((id >>> 16) &&& 0xFFFF)  // vid:did
    let classCode = pciRead32 bus dev func 0x08
    putS " cl="
    putx8 ((classCode >>> 24) &&& 0xFF); putc 46; putx8 ((classCode >>> 16) &&& 0xFF)
    putS " dev="
    putd bus; putc 58; putd dev; putc 46; putd func
    let bar0 = pciRead32 bus dev func 0x10 &&& ~~~3
    if bar0 <> 0 then
        putS " bar0="
        putx32 bar0
    nl ()

// 1 if function 0 of bus:dev is multi-function
let pciIsMultiFunc (bus: int) (dev: int) =
    ((pciRead32 bus dev 0 0x0C) >>> 23) &&& 1

// Print all functions of one device slot
let pciScanSlot (bus: int) (dev: int) =
    let id0 = pciRead32 bus dev 0 0x00
    if (id0 &&& 0xFFFF) <> 0xFFFF then
        pciPrintDev bus dev 0 id0
        let nfunc = if pciIsMultiFunc bus dev = 1 then 8 else 1
        let mutable func = 1
        while func < nfunc do
            let id = pciRead32 bus dev func 0x00
            if (id &&& 0xFFFF) <> 0xFFFF then pciPrintDev bus dev func id
            func <- func + 1

let pciScanBus (bus: int) =
    let mutable dev = 0
    while dev < 32 do
        pciScanSlot bus dev
        dev <- dev + 1

// Bus 0 always; with ECAM every bus the MCFG covers (devices behind PCIe
// root ports / bridges sit on buses > 0 on real machines).
let pciScan () =
    let lastBus = if pciEcamBase <> 0 then pciEcamBusEnd else 0
    let mutable bus = 0
    while bus <= lastBus do
        pciScanBus bus
        bus <- bus + 1

// ============================================================================
// QEMU fw_cfg (debug knobs): `-fw_cfg name=opt/fsc/debug,string=<mode>`.
// Absent on real hardware (signature check fails) -> mode 0.
// ============================================================================
let fwcfgSel (key: int) = portOut16 0x510 key
let fwcfgByte () = portIn8 0x511 &&& 0xFF

let fwcfgBE (n: int) =
    let mutable v = 0
    let mutable i = 0
    while i < n do
        v <- (v <<< 8) ||| fwcfgByte ()
        i <- i + 1
    v

let fwcfgPresent () =
    fwcfgSel 0
    let sigv = fwcfgBE 4
    if sigv = 0x51454D55 then 1 else 0   // "QEMU"

// Reads one 56-byte directory name and compares it with str
let fwcfgNameIs (str: string) =
    let s = objAddr str
    let len = (ptrRead64 s >>> 16) &&& 0xFFFF
    let mutable same = 1
    let mutable i = 0
    while i < 56 do
        let c = fwcfgByte ()
        let want = if i < len then ptrRead8 (s + 16 + i) else 0
        if c <> want then same <- 0
        i <- i + 1
    same

// Selector key of the named file, or 0
let fwcfgFind (name: string) =
    if fwcfgPresent () = 0 then 0
    else
        fwcfgSel 0x19
        let count = fwcfgBE 4
        let mutable found = 0
        let mutable i = 0
        while i < count && i < 4096 do
            let _ = fwcfgBE 4      // size
            let sel = fwcfgBE 2
            let _ = fwcfgBE 2
            if fwcfgNameIs name = 1 && found = 0 then found <- sel
            i <- i + 1
        found

// First byte of opt/fsc/debug (e.g. 'p' = page fault test), 0 if none
let fwcfgDebugMode () =
    let key = fwcfgFind "opt/fsc/debug"
    if key = 0 then 0
    else
        fwcfgSel key
        fwcfgByte ()

// ============================================================================
// Reboot / power off (ACPI FADT reset register, \_S5 via PM1 control)
// ============================================================================

// ~n microseconds (port 0x80 reads take about 1 us on PC chipsets)
let pwrSpin (n: int) =
    let mutable i = 0
    while i < n do
        let _ = portIn8 0x80
        i <- i + 1

let pwrZeroIdtr : int[] = Array.zeroCreate 2

// FADT RESET_REG (I/O, memory or PCI config 0:dev.fn), else 0
let acpiResetViaReg () =
    if acpiResetSup = 1 then
        if acpiResetSpace = 1 then portOut8 acpiResetAddr acpiResetVal
        if acpiResetSpace = 0 && acpiResetAddr <> 0 then ptrWrite8 acpiResetAddr acpiResetVal
        if acpiResetSpace = 2 then
            let dev = (acpiResetAddr >>> 32) &&& 0x1F
            let fn = (acpiResetAddr >>> 16) &&& 7
            let off = acpiResetAddr &&& 0xFF
            let sh = (off &&& 3) * 8
            let old = pciRead32 0 dev fn (off &&& 0xFC)
            pciWrite32 0 dev fn (off &&& 0xFC) ((old &&& ~~~(0xFF <<< sh)) ||| (acpiResetVal <<< sh))
        pwrSpin 500000

// Keyboard-controller pulse of the reset line
let kbcReset () =
    let mutable g = 0
    while (portIn8 0x64 &&& 2) <> 0 && g < 100000 do
        g <- g + 1
    portOut8 0x64 0xFE
    pwrSpin 500000

// Reset: FADT register -> 8042 -> PCI reset port 0xCF9 -> triple fault
let acpiReboot () =
    cpuCli ()
    putS "[PWR] reboot\n"
    acpiResetViaReg ()
    kbcReset ()
    portOut8 0xCF9 0x02
    pwrSpin 10
    portOut8 0xCF9 0x06
    pwrSpin 500000
    cpuLidt (objAddr pwrZeroIdtr + 16)   // empty IDT: the next fault triple-faults
    cpuUd2 ()

// SCI_EN: hand power management to the OS (needed before SLP_EN on some boards)
let acpiEnterAcpiMode () =
    if acpiPm1aCnt <> 0 && acpiSmiCmd <> 0 && acpiEnableVal <> 0 then
        if (portIn16 acpiPm1aCnt &&& 1) = 0 then
            portOut8 acpiSmiCmd acpiEnableVal
            let mutable g = 0
            while (portIn16 acpiPm1aCnt &&& 1) = 0 && g < 3000 do
                pwrSpin 1000
                g <- g + 1

let acpiSleepWrite (port: int) (typ: int) =
    if port <> 0 then
        let v = portIn16 port &&& ~~~0x3C00
        portOut16 port (v ||| ((typ &&& 7) <<< 10) ||| 0x2000)

// S5 soft-off. Returns only on failure.
let acpiPoweroff () =
    putS "[PWR] poweroff s5="
    putd acpiSlpTypA
    nl ()
    if acpiSlpTypA >= 0 && acpiPm1aCnt <> 0 then
        acpiEnterAcpiMode ()
        cpuCli ()
        acpiSleepWrite acpiPm1aCnt acpiSlpTypA
        acpiSleepWrite acpiPm1bCnt acpiSlpTypB
        pwrSpin 1000000
    putS "[PWR] poweroff failed (no \\_S5 / PM1 control)\n"
