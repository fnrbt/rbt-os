[<AutoOpen>]
module Pci

// ============================================================================
// PIC — 8259 Programmable Interrupt Controller
// ============================================================================

let picDisable () =
    if not ArchHw.isArm64 then
        // Remap first (so spurious IRQs don't hit exception vectors)
        ioWr8 (ioPortOf 0x20) 0<regoff> 0x11; ioWait ()
        ioWr8 (ioPortOf 0xA0) 0<regoff> 0x11; ioWait ()
        ioWr8 (ioPortOf 0x21) 0<regoff> 32;   ioWait ()
        ioWr8 (ioPortOf 0xA1) 0<regoff> 40;   ioWait ()
        ioWr8 (ioPortOf 0x21) 0<regoff> 0x04; ioWait ()
        ioWr8 (ioPortOf 0xA1) 0<regoff> 0x02; ioWait ()
        ioWr8 (ioPortOf 0x21) 0<regoff> 0x01; ioWait ()
        ioWr8 (ioPortOf 0xA1) 0<regoff> 0x01; ioWait ()
        // Mask ALL IRQs on both PICs
        ioWr8 (ioPortOf 0x21) 0<regoff> 0xFF
        ioWr8 (ioPortOf 0xA1) 0<regoff> 0xFF

// ============================================================================
// ACPI discovery (real-hardware bring-up)
// ============================================================================
// Prefer the RSDP from bootRsdp (); otherwise scan RuntimeServicesData for
// the EFI system table, ACPI reclaim/NVS memory, and the legacy BIOS window.
// From the XSDT/RSDT we take the MADT (CPU APIC IDs, LAPIC/IOAPIC bases) and
// the MCFG (PCIe ECAM base). Everything degrades to the old behaviour
// (port-I/O PCI config, broadcast SIPI) when a table is missing.

let acpiNone : PAddr = paddrOf 0L
let mutable acpiRsdp = acpiNone
let mutable acpiRsdpVia = 0       // 4 = boot-info SystemTable, 1 = scanned EFI config table, 2 = ACPI memory scan, 3 = legacy BIOS area
let mutable acpiMadt = acpiNone
let mutable acpiMcfg = paddrOf 0L
let mutable acpiLapicAddr = acpiNone
let mutable acpiIoapicAddr = acpiNone
let mutable acpiIoapicCount = 0
let mutable acpiCpuCount = 0      // enabled CPUs listed in the MADT (BSP included)
let acpiMaxCpuIds = 64
let acpiCpuIds : int[] = Array.zeroCreate 64   // their APIC IDs, MADT order
let mutable acpiFadt = acpiNone
let mutable acpiHpet = acpiNone          // HPET table (base address GAS at +44)
let mutable acpiDmar = acpiNone
let mutable acpiIvrs = acpiNone
let mutable acpiDsdt = acpiNone
// MADT: first IOAPIC's GSI base; ISA IRQ -> GSI / MPS flags (interrupt
// source overrides, identity with flags 0 when none)
let mutable acpiIoapicGsiBase = 0
let acpiIsoGsi : int[] = [| 0; 1; 2; 3; 4; 5; 6; 7; 8; 9; 10; 11; 12; 13; 14; 15 |]
let acpiIsoFlags : int[] = Array.zeroCreate 16
// FADT: power management (reboot/poweroff)
let mutable acpiResetSup = 0      // Flags bit 10
let mutable acpiResetSpace = 0    // RESET_REG GAS space (0 mem, 1 I/O, 2 PCI cfg)
let mutable acpiResetAddr = acpiNone
let mutable acpiResetVal = 0
let mutable acpiHwReduced = 0     // Flags bit 20 (HW_REDUCED_ACPI)
let mutable acpiSleepCtrlSpace = 0
let mutable acpiSleepCtrlAddr = acpiNone
// Pre-mapped MMIO windows populated by acpiPreparePowerMmio () in dev.fs (safe from [<NoAlloc>] panic paths).
let mutable acpiResetMmio : MmioBase = mmioOf 0L
let mutable acpiSleepCtrlMmio : MmioBase = mmioOf 0L
let mutable acpiPm1aCnt = 0       // PM1a/b control I/O ports
let mutable acpiPm1bCnt = 0
let mutable acpiSmiCmd = 0
let mutable acpiEnableVal = 0
let mutable acpiBootArch = -1     // IAPC_BOOT_ARCH (-1 = not in this FADT)
let mutable acpiSlpTypA = -1      // \_S5 package (from the DSDT), -1 = not found
let mutable acpiSlpTypB = -1
let mutable acpiPmTmrPort = 0     // ACPI PM timer (3.579545 MHz) I/O port, 0 = none
let mutable acpiPmTmr32 = 0       // 1 = 32-bit counter, 0 = 24-bit

// 32-bit constants >= 0x80000000 must not be written as literals (they
// sign-extend), so build them from 16-bit halves.
let acpiU32 (hi: int) (lo: int) = (hi <<< 16) ||| lo

let acpiSum (k: KPtr) (len: int<bytes>) =
    let mutable s = 0
    let mutable i = 0<bytes>
    while i < len do
        s <- s + kRd8 k i
        i <- i + 1<bytes>
    s &&& 0xFF

// "RSD PTR " + valid ACPI 1.0 checksum over the first 20 bytes
let acpiIsRsdp (k: KPtr) =
    if kRd32 k 0<bytes> <> 0x20445352 then 0
    elif kRd32 k 4<bytes> <> 0x20525450 then 0
    elif acpiSum k 20<bytes> <> 0 then 0
    else 1

// EFI_SYSTEM_TABLE: "IBI SYST", sane table count, non-null table pointer
let acpiIsSystemTable (k: KPtr) =
    if kRd32 k 0<bytes> <> 0x20494249 then 0
    elif kRd32 k 4<bytes> <> 0x54535953 then 0
    else
        let n = kRd64 k 0x68<bytes>
        if n < 1L || n > 256L || kRd64 k 0x70<bytes> = 0L then 0 else 1

// ACPI 2.0 GUID 8868e871-e4f1-11d3-bc22-0080c73c8881,
// ACPI 1.0 GUID eb9d2d30-2d88-11d3-9a16-0090273fc14d
let acpiGuidIs20 (g: KPtr) =
    if kRd32 g 0<bytes> <> acpiU32 0x8868 0xE871 then 0
    elif kRd32 g 4<bytes> <> 0x11D3E4F1 then 0
    elif kRd32 g 8<bytes> <> acpiU32 0x8000 0x22BC then 0
    elif kRd32 g 12<bytes> <> acpiU32 0x8188 0x3CC7 then 0
    else 1

let acpiGuidIs10 (g: KPtr) =
    if kRd32 g 0<bytes> <> acpiU32 0xEB9D 0x2D30 then 0
    elif kRd32 g 4<bytes> <> 0x11D32D88 then 0
    elif kRd32 g 8<bytes> <> acpiU32 0x9000 0x169A then 0
    elif kRd32 g 12<bytes> <> 0x4DC13F27 then 0
    else 1

// 1 if p is a valid RSDP (signature and checksum)
let acpiRsdpOk (p: PAddr) =
    if p = acpiNone then 0 else acpiIsRsdp (kvaOfPaddr p)

// RSDP from a system table's configuration table (prefers ACPI 2.0)
let acpiRsdpFromSystemTable (st: KPtr) : PAddr =
    let n = kRd64 st 0x68<bytes>
    let ct = kvaOfPaddr (paddrOf (kRd64 st 0x70<bytes>))
    let mutable r20 = acpiNone
    let mutable r10 = acpiNone
    let mutable i = 0L
    while i < n do
        let e = kAddL ct (i * 24L<bytes>)
        if acpiGuidIs20 e = 1 then r20 <- paddrOf (kRd64 e 16<bytes>)
        if acpiGuidIs10 e = 1 then r10 <- paddrOf (kRd64 e 16<bytes>)
        i <- i + 1L
    if acpiRsdpOk r20 = 1 then r20
    elif acpiRsdpOk r10 = 1 then r10
    else acpiNone

let acpiScanForSystemTable (start: PAddr) (bytes: int64<bytes>) : PAddr =
    let k = kvaOfPaddr start
    let mutable off = 0L<bytes>
    let mutable found = acpiNone
    while off < bytes && found = acpiNone do
        let a = kAddL k off
        if acpiIsSystemTable a = 1 then
            found <- acpiRsdpFromSystemTable a
        off <- off + 8L<bytes>
    found

let acpiScanForRsdp (start: PAddr) (bytes: int64<bytes>) : PAddr =
    let k = kvaOfPaddr start
    let mutable off = 0L<bytes>
    let mutable found = acpiNone
    while off < bytes && found = acpiNone do
        let a = kAddL k off
        if acpiIsRsdp a = 1 then found <- paddrOfKva a
        off <- off + 16L<bytes>
    found

// Scan every UEFI memory-map region of type typ with the given scanner
// (0 = system-table scan, 1 = RSDP scan).
let acpiScanMap (typ: int) (mode: int) : PAddr =
    let n = bootMemDescCount ()
    let mutable found = acpiNone
    let mutable di = 0
    while di < n && found = acpiNone do
        if bootMemDescType di = typ then
            let phys = bootMemDescPhys di
            let bytes = bootMemDescPages di * 4096L<bytes>
            if mode = 0 then found <- acpiScanForSystemTable phys bytes
            else found <- acpiScanForRsdp phys bytes
        di <- di + 1
    found

// The runtime knows where the boot page lives in each context ABI.
let mutable bootInfoAddr = kptrNull
let bootInfoInit () =
    let b = kptrOf (rtBootPage ())
    if b <> kptrNull && kRd64 b 56<bytes> >= 1L then bootInfoAddr <- b

let bootGopInfo () =
    if bootInfoAddr <> kptrNull && kRd32 bootInfoAddr 32<bytes> = 0x474F5021 then bootInfoAddr
    elif not ArchHw.isArm64 && kRd32 (kptrOf 0x1000L) 32<bytes> = 0x474F5021 then kptrOf 0x1000L
    else kptrNull

// RSDP: the SystemTable the stub handed over (rt_boot bootRsdp), else scan
// EfiRuntimeServicesData for the SystemTable, ACPI reclaim/NVS memory for the
// RSDP, and the legacy E0000-FFFFF window.
let acpiFindRsdp () : PAddr =
    let bi = bootRsdp ()
    let viaBi = if acpiRsdpOk bi = 1 then bi else acpiNone
    let viaSt = if viaBi <> acpiNone then viaBi else acpiScanMap 6 0   // else scan EfiRuntimeServicesData
    if viaSt <> acpiNone then
        let via = if viaBi <> acpiNone then 4 else 1   // 4 = boot-info SystemTable
        acpiRsdpVia <- via
        viaSt
    else
        let viaReclaim = acpiScanMap 9 1  // EfiACPIReclaimMemory
        let viaNvs = if viaReclaim = acpiNone then acpiScanMap 10 1 else acpiNone
        if viaReclaim <> acpiNone then
            acpiRsdpVia <- 2
            viaReclaim
        elif viaNvs <> acpiNone then
            acpiRsdpVia <- 2
            viaNvs
        else
            let legacy = acpiScanForRsdp (paddrOf 0xE0000L) 0x20000L<bytes>
            if legacy <> acpiNone then acpiRsdpVia <- 3
            legacy

// Remember the tables we use from one XSDT/RSDT entry
let acpiNoteTable (t: PAddr) =
    if t <> acpiNone then
        let sigv = kRd32 (kvaOfPaddr t) 0<bytes>
        if sigv = 0x43495041 then acpiMadt <- t      // "APIC"
        if sigv = 0x4746434D then acpiMcfg <- t      // "MCFG"
        if sigv = 0x50434146 then acpiFadt <- t      // "FACP"
        if sigv = 0x54455048 then acpiHpet <- t      // "HPET"
        if sigv = 0x52414D44 then acpiDmar <- t
        if sigv = 0x53525649 then acpiIvrs <- t

let acpiWalkSdt (rsdp: PAddr) =
    let r = kvaOfPaddr rsdp
    let rev = kRd8 r 15<bytes>
    let xsdt = if rev >= 2 then kRd64 r 24<bytes> else 0L
    let sdtRaw = if xsdt <> 0L then xsdt else int64 (kRd32 r 16<bytes>) &&& 0xFFFFFFFFL
    let esz = if xsdt <> 0L then 8<bytes> else 4<bytes>
    if sdtRaw <> 0L then
        let sdt = kvaOfPaddr (paddrOf sdtRaw)
        let len = kRd32 sdt 4<bytes> * 1<bytes>
        let count = (len - 36<bytes>) / esz
        let mutable i = 0
        while i < count do
            let off = 36<bytes> + i * esz
            let t = if esz = 8<bytes> then kRd64 sdt off else int64 (kRd32 sdt off) &&& 0xFFFFFFFFL
            acpiNoteTable (paddrOf t)
            i <- i + 1

let acpiMadtCpu (apicId: int) (flags: int) =
    // bit 0 = enabled; online-capable-but-disabled CPUs are not started
    if flags &&& 1 = 1 && apicId < 256 then
        if acpiCpuCount < acpiMaxCpuIds then acpiCpuIds.[acpiCpuCount] <- apicId
        acpiCpuCount <- acpiCpuCount + 1

// Interrupt source override: bus(+2)=0 ISA, source IRQ(+3), GSI(+4), flags(+8)
let acpiMadtIso (e: KPtr) =
    let irq = kRd8 e 3<bytes>
    if kRd8 e 2<bytes> = 0 && irq < 16 then
        acpiIsoGsi.[irq] <- kRd32 e 4<bytes>
        acpiIsoFlags.[irq] <- kRd16 e 8<bytes>

let acpiMadtEntry (e: KPtr) =
    let typ = kRd8 e 0<bytes>
    if typ = 0 then acpiMadtCpu (kRd8 e 3<bytes>) (kRd32 e 4<bytes>)
    if typ = 9 then acpiMadtCpu (kRd32 e 4<bytes>) (kRd32 e 8<bytes>)
    if typ = 1 then
        if acpiIoapicCount = 0 then
            acpiIoapicAddr <- paddrOf (int64 (kRd32 e 4<bytes>) &&& 0xFFFFFFFFL)
            acpiIoapicGsiBase <- kRd32 e 8<bytes>
        acpiIoapicCount <- acpiIoapicCount + 1
    if typ = 2 then acpiMadtIso e
    if typ = 5 then acpiLapicAddr <- paddrOf (kRd64 e 4<bytes>)

let acpiParseMadt (madt: PAddr) =
    let m = kvaOfPaddr madt
    acpiLapicAddr <- paddrOf (int64 (kRd32 m 36<bytes>) &&& 0xFFFFFFFFL)
    let finish = kRd32 m 4<bytes> * 1<bytes>
    let mutable off = 44<bytes>
    let mutable safety = 4096
    while off + 2<bytes> <= finish && safety > 0 do
        let e = kAdd m off
        let len = kRd8 e 1<bytes> * 1<bytes>
        acpiMadtEntry e
        let step = if len < 2<bytes> then finish - off else len
        off <- off + step
        safety <- safety - 1

type PciEcamWindow = private { Physical: PAddr; FirstBus: int; LastBus: int }
type PciConfigPage = private { ConfigPhysical: PAddr }

let pciEcamFunction (window: PciEcamWindow) (bdf: Bdf) =
    let bus = bdfBus bdf
    if bus < window.FirstBus || bus > window.LastBus then None
    else
        let offset = (int64 bus <<< 20) ||| (int64 (bdfDev bdf) <<< 15) ||| (int64 (bdfFn bdf) <<< 12)
        Some { ConfigPhysical = paddrOf (int64 window.Physical + offset) }

let private configRegs config = mmioOf (int64 (kvaOfPaddr config.ConfigPhysical))
let private configFits (off: int<regoff>) width =
    off >= 0<regoff> && off <= (4096 - width) * 1<regoff> && int off &&& (width - 1) = 0

let configRead8 config off = if configFits off 1 then regRd8 (configRegs config) off else 0xFF
let configRead16 config off = if configFits off 2 then regRd16 (configRegs config) off else 0xFFFF
let configRead32 config off = if configFits off 4 then regRd32 (configRegs config) off else -1
let configWrite16 config off value = if configFits off 2 then regWr16 (configRegs config) off value
let configWrite32 config off value = if configFits off 4 then regWr32 (configRegs config) off value

let configFindCapability config capId =
    let mutable off = if configRead16 config 6<regoff> &&& 0x10 = 0 then 0 else configRead8 config 0x34<regoff> &&& 0xFC
    let mutable found = 0
    let mutable left = 48
    while off >= 0x40 && found = 0 && left > 0 do
        let header = configRead16 config (off * 1<regoff>)
        if header &&& 0xFF = capId then found <- off
        else off <- (header >>> 8) &&& 0xFC
        left <- left - 1
    found * 1<regoff>

let configFindExtendedCapability config (capId: int) : int<regoff> =
    let mutable off = 0x100
    let mutable found = 0
    let mutable left = (0x1000 - 0x100) / 4
    while off >= 0x100 && off <= 0xFFC && off &&& 3 = 0 && found = 0 && left > 0 do
        let hdr = configRead32 config (off * 1<regoff>)
        let id = hdr &&& 0xFFFF
        if id = 0 || id = 0xFFFF || hdr &&& 0xF0000 = 0 then off <- 0
        elif id = capId then found <- off
        else off <- (hdr >>> 20) &&& 0xFFF
        left <- left - 1
    found * 1<regoff>

// First valid MCFG allocation for PCI segment 0. Keep the handed-over
// window separate from the legacy configuration API's installed mapping.
let acpiParseMcfg (table: PAddr) =
    let m = kvaOfPaddr table
    let finish = kRd32 m 4<bytes> * 1<bytes>
    let mutable off = 44<bytes>
    let mutable window = None
    let mutable found = false
    while not found && off + 16<bytes> <= finish do
        let e = kAdd m off
        if kRd16 e 8<bytes> = 0 then
            let phys = paddrOf (kRd64 e 0<bytes>)
            let first = kRd8 e 10<bytes>
            let last = kRd8 e 11<bytes>
            if phys <> paddrOf 0L && first <= last then
                window <- Some { Physical = phys; FirstBus = first; LastBus = last }
                found <- true
        off <- off + 16<bytes>
    window

// FADT: PM timer port (PM_TMR_BLK, else X_PM_TMR_BLK if it is in I/O space)
// \_S5_ in the DSDT: NameOp "_S5_" PackageOp PkgLength NumElements, then
// SLP_TYPa, SLP_TYPb as integer constants (ZeroOp, OneOp, BytePrefix 0x0A,
// WordPrefix 0x0B, DWordPrefix 0x0C, QWordPrefix 0x0E).
let mutable acpiAmlLen = 1<bytes>
let acpiAmlConst (q: KPtr) =
    let b = kRd8 q 0<bytes>
    if b = 0x0A then
        acpiAmlLen <- 2<bytes>
        kRd8 q 1<bytes>
    elif b = 0x0B then
        acpiAmlLen <- 3<bytes>
        kRd16 q 1<bytes>
    elif b = 0x0C then
        acpiAmlLen <- 5<bytes>
        kRd32 q 1<bytes>
    elif b = 0x0E then
        acpiAmlLen <- 9<bytes>
        int (kRd64 q 1<bytes>)
    else
        acpiAmlLen <- 1<bytes>
        if b = 0xFF then 0 else b

let acpiS5At (p: KPtr) (avail: int<bytes>) =
    // p -> "_S5_"; p+4 = PackageOp
    if avail >= 8<bytes> && kRd8 p 4<bytes> = 0x12 then
        let extra = (kRd8 p 5<bytes> >>> 6) * 1<bytes>
        let hdr = 6<bytes> + extra + 1<bytes> // skip PkgLength and NumElements
        if hdr + 2<bytes> <= avail then
            let q = kAdd p hdr
            acpiSlpTypA <- acpiAmlConst q
            if hdr + acpiAmlLen + 1<bytes> <= avail then
                acpiSlpTypB <- acpiAmlConst (kAdd q acpiAmlLen)

let acpiFindS5 (dsdtP: PAddr) =
    let dsdt = kvaOfPaddr dsdtP
    if dsdtP <> acpiNone && kRd32 dsdt 0<bytes> = 0x54445344 then   // "DSDT"
        let total = kRd32 dsdt 4<bytes> * 1<bytes>
        let finish = total - 8<bytes>
        let mutable off = 36<bytes>
        while off < finish && acpiSlpTypA < 0 do
            let p = kAdd dsdt off
            if kRd32 p 0<bytes> = 0x5F35535F then acpiS5At p (total - off)    // "_S5_"
            off <- off + 1<bytes>

let acpiParseFadtPower (f: KPtr) (len: int) =
    let xd = if len >= 148 then kRd64 f 140<bytes> else 0L
    let d32 = int64 (kRd32 f 40<bytes>) &&& 0xFFFFFFFFL
    let d = if xd <> 0L then xd else d32
    acpiDsdt <- paddrOf d
    acpiSmiCmd <- kRd32 f 48<bytes>
    acpiEnableVal <- kRd8 f 52<bytes>
    // ACPI 6.x: prefer X_PM1a/b_CNT_BLK when valid I/O space, else legacy PM1a/b_CNT_BLK.
    acpiPm1aCnt <- 0
    acpiPm1bCnt <- 0
    if len >= 184 && kRd8 f 172<bytes> = 1 then
        let port = kRd64 f 176<bytes>
        if port > 0L && port < 0x10000L then acpiPm1aCnt <- int port
    if acpiPm1aCnt = 0 then acpiPm1aCnt <- kRd32 f 64<bytes>
    if len >= 196 && kRd8 f 184<bytes> = 1 then
        let port = kRd64 f 188<bytes>
        if port > 0L && port < 0x10000L then acpiPm1bCnt <- int port
    if acpiPm1bCnt = 0 then acpiPm1bCnt <- kRd32 f 68<bytes>
    if len >= 111 && kRd8 f 8<bytes> >= 2 then acpiBootArch <- kRd16 f 109<bytes>
    if len >= 116 then acpiHwReduced <- (kRd32 f 112<bytes> >>> 20) &&& 1
    if len >= 129 then
        acpiResetSup <- (kRd32 f 112<bytes> >>> 10) &&& 1
        acpiResetSpace <- kRd8 f 116<bytes>
        acpiResetAddr <- paddrOf (kRd64 f 120<bytes>)
        acpiResetVal <- kRd8 f 128<bytes>
    if len >= 256 then
        acpiSleepCtrlSpace <- kRd8 f 244<bytes>
        acpiSleepCtrlAddr <- paddrOf (kRd64 f 248<bytes>)
    acpiFindS5 (paddrOf d)

let acpiParseFadt (fadt: PAddr) =
    let f = kvaOfPaddr fadt
    let len = kRd32 f 4<bytes>
    let blk = if len >= 80 then kRd32 f 76<bytes> else 0
    let xspace = if len >= 220 then kRd8 f 208<bytes> else 0
    let xaddr = if len >= 220 then kRd64 f 212<bytes> else 0L
    if blk <> 0 then acpiPmTmrPort <- blk
    elif xspace = 1 && xaddr > 0L && xaddr < 0x10000L then acpiPmTmrPort <- int xaddr
    if len >= 116 then acpiPmTmr32 <- (kRd32 f 112<bytes> >>> 8) &&& 1
    acpiParseFadtPower f len


let acpiReport () =
    putS "[ACPI] rsdp="
    putxL (int64 acpiRsdp)
    putS " via="
    putd acpiRsdpVia
    putS " bootinfo="
    putxL (int64 bootInfoAddr)
    putS " madt="
    putxL (int64 acpiMadt)
    putS " mcfg="
    putxL (int64 acpiMcfg)
    nl ()
    putS "[ACPI] cpus="
    putd acpiCpuCount
    putS " lapic="
    putxL (int64 acpiLapicAddr)
    putS " ioapic="
    putxL (int64 acpiIoapicAddr)
    putS " ecam="
    putxL (int64 (pciEcamBase ()))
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
    putxL (int64 acpiHpet)
    putS " reset="
    putd acpiResetSup
    putS "/"
    putd acpiResetSpace
    putS "/"
    putxL (int64 acpiResetAddr)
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
    if ArchHw.isArm64 then
        ArchBoot.archBootInit ()
        if pciHasEcam () then
            putS "[FDT] ecam="
            putxL (int64 (pciEcamBase ()))
            putS " buses=0-"
            putd pciEcamBusEnd
            nl ()
            Some { Physical = paddrOf (int64 (pciEcamBase ())); FirstBus = 0; LastBus = pciEcamBusEnd }
        else None
    else
        acpiRsdp <- acpiFindRsdp ()
        if acpiRsdp <> acpiNone then
            acpiWalkSdt acpiRsdp
            if acpiMadt <> acpiNone then acpiParseMadt acpiMadt
            if acpiFadt <> acpiNone then acpiParseFadt acpiFadt
        let window = if acpiMcfg <> acpiNone then acpiParseMcfg acpiMcfg else None
        match window with
        | Some ecam -> hwSetEcam ecam.Physical ecam.LastBus
        | None -> ()
        acpiReport ()
        window

// ============================================================================
// PCI configuration space access
// ============================================================================

// Config space by (bus, dev, fn, offset): compat wrappers over hw.fs (pciRd*/pciWr* on a Bdf; ECAM
// from MCFG via hwSetEcam, else port I/O 0xCF8/0xCFC for the first 256 bytes). New code uses the
// Bdf API directly; these go once the last (bus, dev, fn) caller is ported (RB8 pci.fs port, S1).
// Each is a second API: tagged for the hook ratchet (scripts/check_hw_abstraction.sh), count only down.
// Beyond 256 bytes without ECAM a read gives -1 (all ones), as hw.fs pciRd32.
let pciCfgOff (offset: int) : int<regoff> = offset * 1<regoff>
// RC-HOOK: compat (bus,dev,fn) API, deleted when its callers use Bdf (RB8 + driver owners)
let pciRead32 (bus: int) (dev: int) (func: int) (offset: int) = pciRd32 (bdfOf bus dev func) (pciCfgOff offset)
// RC-HOOK: compat (bus,dev,fn) API, deleted when its callers use Bdf (RB8 + driver owners)
let pciWrite32 (bus: int) (dev: int) (func: int) (offset: int) (value: int) = pciWr32 (bdfOf bus dev func) (pciCfgOff offset) value
// RC-HOOK: compat (bus,dev,fn) API, deleted when its callers use Bdf (RB8 + driver owners)
let pciRead8 (bus: int) (dev: int) (func: int) (offset: int) = pciRd8 (bdfOf bus dev func) (pciCfgOff offset)
// RC-HOOK: compat (bus,dev,fn) API, deleted when its callers use Bdf (RB8 + driver owners)
let pciRead16 (bus: int) (dev: int) (func: int) (offset: int) = pciRd16 (bdfOf bus dev func) (pciCfgOff offset)
// RC-HOOK: compat (bus,dev,fn) API, deleted when its callers use Bdf (RB8 + driver owners)
let pciWrite16 (bus: int) (dev: int) (func: int) (offset: int) (value: int) = pciWr16 (bdfOf bus dev func) (pciCfgOff offset) value
// RC-HOOK: compat (bus,dev,fn) API, deleted when its callers use Bdf (RB8 + driver owners)
let pciEnableBusMaster (bus: int) (dev: int) (func: int) = pciEnable (bdfOf bus dev func) false false true
// RC-HOOK: compat (bus,dev,fn) API, deleted when its callers use Bdf (RB8 + driver owners)
let pciEnableMemoryBusMaster (bus: int) (dev: int) (func: int) = pciEnable (bdfOf bus dev func) true false true
/// Config-space offset of capability capId, or 0 if not found.
// RC-HOOK: compat (bus,dev,fn) API, deleted when its callers use Bdf (RB8 + driver owners)
let pciFindCap (bus: int) (dev: int) (func: int) (capId: int) = int (pciCapFind (bdfOf bus dev func) capId)


// Print one PCI function
let pciPrintDev (bus: int) (dev: int) (func: int) (id: int) =
    putS "[PCI] "
    putx16 (id &&& 0xFFFF); putc 58; putx16 ((id >>> 16) &&& 0xFFFF)  // vid:did
    let classCode = pciRead32 bus dev func 0x08
    putS " cl="
    putx8 ((classCode >>> 24) &&& 0xFF); putc 46; putx8 ((classCode >>> 16) &&& 0xFF)
    putS " dev="
    putd bus; putc 58; putd dev; putc 46; putd func
    putS " rev="; putx8 (classCode &&& 255)
    if pciRead32 bus dev func 0x0c &&& 0x007F0000 = 0 then
        let sub = pciRead32 bus dev func 0x2c
        putS " sub="; putx16 (sub &&& 0xFFFF); putc 58; putx16 ((sub >>> 16) &&& 0xFFFF)
    let bar0 = pciRead32 bus dev func 0x10 &&& ~~~3
    if bar0 <> 0 then
        putS " bar0="
        putx32 bar0
    nl ()



// The bus walk itself (every bus, bridges numbered) is pciEnumInit in
// os/pci_enum.fs; the boot listing is pciTablePrint.

// ============================================================================
// QEMU fw_cfg (debug knobs): `-fw_cfg name=opt/fsc/debug,string=<mode>`.
// Absent on real hardware (signature check fails) -> mode 0.
// ============================================================================
let fwcfgSel (key: int) = ArchBoot.fwcfgSel key
let fwcfgByte () = ArchBoot.fwcfgByte ()

let fwcfgBE (n: int) =
    let mutable v = 0
    let mutable i = 0
    while i < n do
        v <- (v <<< 8) ||| fwcfgByte ()
        i <- i + 1
    v

// Only a firmware boot may probe the fw_cfg ports: a native guest and the host build have none.
// Top-level probes run before kernel.fs, so the guard is here.
let fwcfgPresent () = ArchBoot.fwcfgPresent ()

// Reads one 56-byte directory name and compares it with str
let fwcfgNameIs (str: string) =
    let len = int (strByteLen str)
    let mutable same = 1
    let mutable i = 0
    while i < 56 do
        let c = fwcfgByte ()
        let want = if i < len then strByteAt str i else 0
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
        let _ = ioRd8 (ioPortOf 0x80) 0<regoff>
        i <- i + 1



[<Struct>]
type AcpiModeHardware =
    { Pm1a: IoPort
      Smi: IoPort
      Enable: int }

[<Struct>]
type AcpiPowerHardware =
    { Mode: AcpiModeHardware
      Pm1b: IoPort
      SleepA: int
      SleepB: int
      ResetSupported: bool
      ResetSpace: int
      ResetAddress: PAddr
      ResetValue: int }

let acpiModeHardware () =
    { Pm1a = ioPortOf acpiPm1aCnt; Smi = ioPortOf acpiSmiCmd; Enable = acpiEnableVal }

let acpiPowerHardware () =
    { Mode = acpiModeHardware ()
      Pm1b = ioPortOf acpiPm1bCnt; SleepA = acpiSlpTypA; SleepB = acpiSlpTypB
      ResetSupported = acpiResetSup = 1; ResetSpace = acpiResetSpace
      ResetAddress = acpiResetAddr; ResetValue = acpiResetVal }

// FADT RESET_REG (I/O, safely mapped memory, or PCI config 0:dev.fn), else fall through.
let private acpiResetViaReg supported space (address: PAddr) value =
    let addr = int64 address
    if supported then
        if space = 1 && addr > 0L && addr < 0x10000L then
            ioWr8 (ioPortOf (int addr)) 0<regoff> value
        if space = 0 && address <> acpiNone then
            // Guard against page-faulting on unmapped physical RESET_REG MMIO;
            // only write if acpiPreparePowerMmio () successfully identity-mapped the page.
            if acpiResetMmio <> mmioOf 0L then mmioWr8 acpiResetMmio 0 value
        if space = 2 then
            let dev = int ((addr >>> 32) &&& 0x1FL)
            let fn = int ((addr >>> 16) &&& 7L)
            let off = int (addr &&& 0xFFL)
            let sh = (off &&& 3) * 8
            let old = pciRead32 0 dev fn (off &&& 0xFC)
            pciWrite32 0 dev fn (off &&& 0xFC) ((old &&& ~~~(0xFF <<< sh)) ||| (value <<< sh))
        pwrSpin 500000

// Keyboard-controller pulse of the reset line
let kbcReset () =
    let mutable g = 0
    while (ioRd8 (ioPortOf 0x64) 0<regoff> &&& 2) <> 0 && g < 100000 do
        g <- g + 1
    ioWr8 (ioPortOf 0x64) 0<regoff> 0xFE
    pwrSpin 500000

// Reset: FADT register -> 8042 -> PCI reset port 0xCF9 -> triple fault
let private acpiRebootRegisters supported space address value =
    ArchHw.irqDisable ()
    putS "[PWR] reboot\n"
    serialFlushTerminal ()
    acpiResetViaReg supported space address value
    kbcReset ()
    ioWr8 (ioPortOf 0xCF9) 0<regoff> 0x02
    pwrSpin 10
    ioWr8 (ioPortOf 0xCF9) 0<regoff> 0x06
    pwrSpin 500000
    // The reserved zero descriptor is outside every GC heap.
    hwLoadIdtr (baseRawAt baseRawOffResetIdtr)
    ArchHw.cpuHalt ()

let acpiRebootWith (hw: AcpiPowerHardware) =
    acpiRebootRegisters hw.ResetSupported hw.ResetSpace hw.ResetAddress hw.ResetValue

// Panic paths cannot allocate a wiring record.
let acpiReboot () = acpiRebootRegisters (acpiResetSup = 1) acpiResetSpace acpiResetAddr acpiResetVal

// SCI_EN: hand power management to the OS (needed before SLP_EN on some boards)
let private acpiEnterModeRegisters (control: IoPort) (smi: IoPort) (enable: int) =
    if control <> ioPortOf 0 && smi <> ioPortOf 0 && enable <> 0 then
        if (ioRd16 control 0<regoff> &&& 1) = 0 then
            ioWr8 smi 0<regoff> enable
            let mutable g = 0
            while (ioRd16 control 0<regoff> &&& 1) = 0 && g < 3000 do
                pwrSpin 1000
                g <- g + 1

let acpiEnterMode (hw: AcpiModeHardware) = acpiEnterModeRegisters hw.Pm1a hw.Smi hw.Enable
let acpiEnterAcpiMode () = acpiEnterModeRegisters (ioPortOf acpiPm1aCnt) (ioPortOf acpiSmiCmd) acpiEnableVal

let private acpiSleepWrite (port: IoPort) (typ: int) =
    if port <> ioPortOf 0 then
        let v = ioRd16 port 0<regoff> &&& ~~~0x3C00
        ioWr16 port 0<regoff> (v ||| ((typ &&& 7) <<< 10) ||| 0x2000)

// ACPI 6.x HW_REDUCED_ACPI SLEEP_CONTROL_REG byte encoding: SLP_TYPx in bits [4:2], SLP_EN in bit 5.
let acpiHwReducedSleepVal (typ: int) : int =
    ((typ &&& 7) <<< 2) ||| 0x20

// S5 soft-off. Returns only on failure. ([<NoAlloc>] safe for panic paths.)
let private acpiPoweroffRegisters pm1a pm1b smi enable ta tb =
    putS "[PWR] poweroff s5="
    putd ta
    nl ()
    if ta >= 0 then
        if acpiHwReduced = 1 && acpiSleepCtrlAddr <> acpiNone then
            let v = acpiHwReducedSleepVal ta
            ArchHw.irqDisable ()
            serialFlushTerminal ()
            let addr = int64 acpiSleepCtrlAddr
            if acpiSleepCtrlSpace = 1 && addr > 0L && addr < 0x10000L then
                ioWr8 (ioPortOf (int addr)) 0<regoff> v
                pwrSpin 1000000
            elif acpiSleepCtrlSpace = 0 && acpiSleepCtrlMmio <> mmioOf 0L then
                mmioWr8 acpiSleepCtrlMmio 0 v
                pwrSpin 1000000
        if pm1a <> ioPortOf 0 then
            acpiEnterModeRegisters pm1a smi enable
            ArchHw.irqDisable ()
            serialFlushTerminal ()
            acpiSleepWrite pm1a ta
            acpiSleepWrite pm1b tb
            pwrSpin 1000000
    putS "[PWR] poweroff failed (no \\_S5 / PM1 or SLEEP_CONTROL)\n"

let acpiPoweroffWith (hw: AcpiPowerHardware) ta tb =
    acpiPoweroffRegisters hw.Mode.Pm1a hw.Pm1b hw.Mode.Smi hw.Mode.Enable ta tb

/// Non-panic S5 soft-off helper that invokes \_PTS(5) before committing poweroff registers.
let acpiPoweroffPrepared (pts: int -> unit) (hw: AcpiPowerHardware) ta tb =
    if ta >= 0 then pts 5
    acpiPoweroffWith hw ta tb

let acpiPoweroff () =
    acpiPoweroffRegisters (ioPortOf acpiPm1aCnt) (ioPortOf acpiPm1bCnt) (ioPortOf acpiSmiCmd) acpiEnableVal acpiSlpTypA acpiSlpTypB
