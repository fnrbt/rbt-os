[<AutoOpen>]
module HvAcpi

// Firmware and fixed hardware for the Linux PCI profile. The builder receives
// only the two guest firmware pages; PM accesses receive a separate VMM block.
let HV_ACPI_GPA = 0xE0000L
let HV_FACS_GPA = HV_ACPI_GPA + 4096L
let HV_PM_BASE = 0x600
let HV_SCI = 9
let HV_ACPI_RESET = 0xCF9

let private acpiCopy p (s: string) n =
    strCopyBytes s p (n * 1<bytes>) |> ignore

let private acpiSum p len =
    let mutable s = 0
    for i = 0 to len - 1 do
        s <- s + kRd8 p (i * 1<bytes>)
    (-s) &&& 0xFF

let private acpiHeader p sig4 len rev =
    acpiCopy p sig4 4
    kWr32 p 4<bytes> len
    kWr8 p 8<bytes> rev
    acpiCopy (kAdd p 10<bytes>) "FSCVMM" 6
    acpiCopy (kAdd p 16<bytes>) "FSCVMM01" 8
    kWr32 p 24<bytes> 1
    acpiCopy (kAdd p 28<bytes>) "FSC " 4
    kWr32 p 32<bytes> 1
    kWr8 p 9<bytes> (acpiSum p len)

let private acpiGasIo p port bits =
    kWr8 p 0<bytes> 1  // System I/O
    kWr8 p 1<bytes> bits
    kWr8 p 3<bytes> (if bits = 8 then 1 elif bits = 16 then 2 else 3)
    kWr64 p 4<bytes> (int64 port)

// AML PkgLength includes its own bytes. Always use the two-byte encoding for
// generated packages, so lengths can be filled after emitting their contents.
let private amlPackageLength p start finish =
    let n = int (finish - start)
    kWr8 p start (0x40 ||| (n &&& 0xF))
    kWr8 p (start + 1<bytes>) (n >>> 4)

let private amlNameString p name value =
    kWr8 p 0<bytes> 0x08
    acpiCopy (kAdd p 1<bytes>) name 4
    kWr8 p 5<bytes> 0x0D
    let n = strCopyBytes value (kAdd p 6<bytes>) 8<bytes>
    7<bytes> + n

let private amlNameZero p name =
    kWr8 p 0<bytes> 0x08
    acpiCopy (kAdd p 1<bytes>) name 4
    6<bytes>

let private amlDevice p name =
    kWr16 p 0<bytes> 0x825B
    acpiCopy (kAdd p 4<bytes>) name 4
    8<bytes>

let private amlResourceBuffer p len =
    kWr8 p 0<bytes> 0x08
    acpiCopy (kAdd p 1<bytes>) "_CRS" 4
    kWr8 p 5<bytes> 0x11
    amlPackageLength p 6<bytes> (11<bytes> + len)
    kWr8 p 8<bytes> 0x0B
    kWr16 p 9<bytes> (int len)
    // EndTag with checksum checking disabled.
    kWr8 p (9<bytes> + len) 0x79
    kAdd p 11<bytes>

let private amlPciRoot p =
    let mutable n = amlDevice p "PCI0"
    n <- n + amlNameString (kAdd p n) "_HID" "PNP0A08"
    n <- n + amlNameString (kAdd p n) "_CID" "PNP0A03"
    n <- n + amlNameZero (kAdd p n) "_SEG"
    n <- n + amlNameZero (kAdd p n) "_BBN"
    n <- n + amlNameZero (kAdd p n) "_UID"
    let resourceBytes = 44<bytes>
    let bus = amlResourceBuffer (kAdd p n) resourceBytes
    // WordBusNumber: producer, fixed minimum/maximum, positive decode.
    kWr8 bus 0<bytes> 0x88
    kWr16 bus 1<bytes> 13
    kWr8 bus 3<bytes> 2
    kWr8 bus 4<bytes> 0x0C
    let buses = int ((PCI_ECAM_END - PCI_ECAM_BASE) >>> 20)
    kWr16 bus 10<bytes> (buses - 1)
    kWr16 bus 14<bytes> buses
    // DWordMemory: producer, fixed minimum/maximum, non-cacheable read/write.
    let mem = kAdd bus 16<bytes>
    kWr8 mem 0<bytes> 0x87
    kWr16 mem 1<bytes> 23
    kWr8 mem 4<bytes> 0x0C
    kWr8 mem 5<bytes> 1
    kWr32 mem 10<bytes> (int PCI_BAR_BASE)
    kWr32 mem 14<bytes> (int (PCI_BAR_END - 1L))
    kWr32 mem 22<bytes> (int (PCI_BAR_END - PCI_BAR_BASE))
    n <- n + 11<bytes> + resourceBytes
    // Route each endpoint's INTA and all four swizzled pins on the root port
    // directly to IOAPIC GSIs (Source = Zero; no interrupt-link device).
    let prt = kAdd p n
    let routes = PCI_SLOTS + 4
    kWr8 prt 0<bytes> 0x08
    acpiCopy (kAdd prt 1<bytes>) "_PRT" 4
    kWr8 prt 5<bytes> 0x12
    kWr8 prt 8<bytes> routes
    for i = 0 to routes - 1 do
        let dev = if i < PCI_SLOTS then i + 1 else PCI_SLOTS + 1
        let pin = if i < PCI_SLOTS then 0 else i - PCI_SLOTS
        let entry = kAdd prt (9<bytes> + i * 13<bytes>)
        kWr8 entry 0<bytes> 0x12
        kWr8 entry 1<bytes> 12
        kWr8 entry 2<bytes> 4
        kWr8 entry 3<bytes> 0x0C
        kWr32 entry 4<bytes> ((dev <<< 16) ||| 0xFFFF)
        kWr8 entry 8<bytes> 0x0A
        kWr8 entry 9<bytes> pin
        kWr8 entry 11<bytes> 0x0A
        kWr8 entry 12<bytes> (16 + i % 4)
    let prtBytes = 9<bytes> + routes * 13<bytes>
    amlPackageLength prt 6<bytes> prtBytes
    n <- n + prtBytes
    amlPackageLength p 2<bytes> n
    n

let private amlMotherboard p =
    let mutable n = amlDevice p "MBRD"
    n <- n + amlNameString (kAdd p n) "_HID" "PNP0C02"
    let mem = amlResourceBuffer (kAdd p n) 14<bytes>
    // Memory32Fixed: firmware consumes ECAM; no child BAR may use it.
    kWr8 mem 0<bytes> 0x86
    kWr16 mem 1<bytes> 9
    kWr8 mem 3<bytes> 1
    kWr32 mem 4<bytes> (int PCI_ECAM_BASE)
    kWr32 mem 8<bytes> (int (PCI_ECAM_END - PCI_ECAM_BASE))
    n <- n + 25<bytes>
    amlPackageLength p 2<bytes> n
    n

let private acpiDsdt p =
    let aml = kAdd p 36<bytes>
    // Name (_S5_, Package (2) { 5, 5 }).
    kWr8 aml 0<bytes> 0x08
    acpiCopy (kAdd aml 1<bytes>) "_S5_" 4
    kWr8 aml 5<bytes> 0x12
    kWr8 aml 6<bytes> 6
    kWr8 aml 7<bytes> 2
    kWr16 aml 8<bytes> 0x050A
    kWr16 aml 10<bytes> 0x050A
    // Scope (\_SB_) { Device (PCI0) ... Device (MBRD) ... }
    let sb = kAdd aml 12<bytes>
    kWr8 sb 0<bytes> 0x10
    kWr8 sb 3<bytes> 0x5C
    acpiCopy (kAdd sb 4<bytes>) "_SB_" 4
    let pci = amlPciRoot (kAdd sb 8<bytes>)
    let mb = amlMotherboard (kAdd sb (8<bytes> + pci))
    let sbBytes = 8<bytes> + pci + mb
    amlPackageLength sb 1<bytes> sbBytes
    acpiHeader p "DSDT" (48 + int sbBytes) 2

let private acpiFadt p dsdt =
    kWr32 p 40<bytes> (int dsdt)
    kWr16 p 46<bytes> HV_SCI
    // SMI_CMD is absent: SCI_EN is already set at power-on.
    kWr32 p 56<bytes> HV_PM_BASE
    kWr32 p 64<bytes> (HV_PM_BASE + 4)
    kWr32 p 76<bytes> (HV_PM_BASE + 8)
    kWr8 p 88<bytes> 4
    kWr8 p 89<bytes> 2
    kWr8 p 91<bytes> 4
    kWr16 p 96<bytes> 101   // No C2/C3.
    kWr16 p 98<bytes> 1001
    // IAPC_BOOT_ARCH: no CMOS RTC in this profile; wall time is via kvmclock.
    kWr16 p 109<bytes> 0x20
    // WBINVD, C1, reset support, fixed power button; no fixed sleep button
    // or PM1 RTC event.
    kWr32 p 112<bytes> 0x465
    acpiGasIo (kAdd p 116<bytes>) HV_ACPI_RESET 8
    kWr8 p 128<bytes> 6
    kWr64 p 132<bytes> HV_FACS_GPA
    kWr64 p 140<bytes> dsdt
    acpiGasIo (kAdd p 148<bytes>) HV_PM_BASE 32
    acpiGasIo (kAdd p 172<bytes>) (HV_PM_BASE + 4) 16
    acpiGasIo (kAdd p 208<bytes>) (HV_PM_BASE + 8) 32
    acpiHeader p "FACP" 268 5

let private acpiMadt p ncpu =
    kWr32 p 36<bytes> (int (0xFEEL <<< 20))
    // Local APIC IDs and processor UIDs are both the vCPU index.
    for i = 0 to ncpu - 1 do
        let lapic = kAdd p (44<bytes> + i * 8<bytes>)
        kWr8 lapic 1<bytes> 8
        kWr8 lapic 2<bytes> i
        kWr8 lapic 3<bytes> i
        kWr32 lapic 4<bytes> 1
    let io = kAdd p (44<bytes> + ncpu * 8<bytes>)
    kWr8 io 0<bytes> 1
    kWr8 io 1<bytes> 12
    kWr8 io 2<bytes> ncpu
    kWr32 io 4<bytes> (int IOAPIC_GPA)
    // ISA IRQ0 -> IOAPIC GSI2 (edge/high), SCI -> GSI9 (level/high).
    kWr8 io 12<bytes> 2
    kWr8 io 13<bytes> 10
    kWr32 io 16<bytes> 2
    kWr8 io 22<bytes> 2
    kWr8 io 23<bytes> 10
    kWr8 io 25<bytes> HV_SCI
    kWr32 io 26<bytes> HV_SCI
    kWr16 io 30<bytes> 0x0D
    kWr8 io 32<bytes> 4   // NMI on LINT1 of all CPUs.
    kWr8 io 33<bytes> 6
    kWr8 io 34<bytes> 0xFF
    kWr8 io 37<bytes> 1
    acpiHeader p "APIC" (82 + ncpu * 8) 3

let private acpiMcfg p =
    kWr64 p 44<bytes> PCI_ECAM_BASE
    kWr8 p 55<bytes> (int ((PCI_ECAM_END - PCI_ECAM_BASE) >>> 20) - 1)
    acpiHeader p "MCFG" 60 1

let private acpiViot p =
    kWr16 p 36<bytes> 2
    kWr16 p 38<bytes> 48
    kWr8 p 48<bytes> 1      // PCI range: endpoint ID == requester BDF.
    kWr16 p 50<bytes> 24
    kWr32 p 52<bytes> 0x08
    kWr16 p 60<bytes> 0x08  // Virtio data devices only; not xHCI or the IOMMU.
    kWr16 p 62<bytes> 0x30
    kWr16 p 64<bytes> 72
    kWr8 p 72<bytes> 3      // Virtio-IOMMU PCI output node.
    kWr16 p 74<bytes> 16
    kWr16 p 78<bytes> 0x40
    acpiHeader p "VIOT" 88 1

let hvAcpiBuild (tables: KPtr) (facs: KPtr) ncpu viot =
    kZero tables 4096<bytes>
    kZero facs 4096<bytes>
    acpiCopy facs "FACS" 4
    kWr32 facs 4<bytes> 64
    kWr8 facs 32<bytes> 2
    acpiDsdt (kAdd tables 0x440<bytes>)
    acpiFadt (kAdd tables 0x100<bytes>) (HV_ACPI_GPA + 0x440L)
    acpiMadt (kAdd tables 0x220<bytes>) ncpu
    acpiMcfg (kAdd tables 0x320<bytes>)
    let xsdt = kAdd tables 0x40<bytes>
    kWr64 xsdt 36<bytes> (HV_ACPI_GPA + 0x100L)
    kWr64 xsdt 44<bytes> (HV_ACPI_GPA + 0x220L)
    kWr64 xsdt 52<bytes> (HV_ACPI_GPA + 0x320L)
    if viot then
        acpiViot (kAdd tables 0x360<bytes>)
        kWr64 xsdt 60<bytes> (HV_ACPI_GPA + 0x360L)
    acpiHeader xsdt "XSDT" (if viot then 68 else 60) 1
    acpiCopy tables "RSD PTR " 8
    acpiCopy (kAdd tables 9<bytes>) "FSCVMM" 6
    kWr8 tables 15<bytes> 2
    kWr32 tables 20<bytes> 36
    kWr64 tables 24<bytes> (HV_ACPI_GPA + 0x40L)
    kWr8 tables 8<bytes> (acpiSum tables 20)
    kWr8 tables 32<bytes> (acpiSum tables 36)

// PM1_STS is write-one-to-clear. SCI stays on (no SMI handler). OSPM can
// enable the Global Lock event, but no firmware takes the lock in FACS,
// so there are no firmware lock-release events to raise.
let private acpiPowerBit = 0x100
let private acpiEventMask = acpiPowerBit ||| 0x20
let hvAcpiConfigure p pciProfile viot =
    kWr8 p 0<bytes> (if pciProfile then 1 else 0)
    kWr8 p 1<bytes> (if viot then 1 else 0)
let hvAcpiEnabled p = kRd8 p 0<bytes> <> 0
let hvAcpiHasViot p = kRd8 p 1<bytes> <> 0
let hvAcpiReset p = kZero (kAdd p 4<bytes>) 8<bytes>
let hvAcpiSci p =
    let evt = kRd32 p 4<bytes>
    evt &&& (evt >>> 16) &&& acpiEventMask <> 0
let hvAcpiPress p = kWr32 p 4<bytes> (kRd32 p 4<bytes> ||| acpiPowerBit)

let hvAcpiPmPort port = port >= HV_PM_BASE && port < HV_PM_BASE + 12
let hvAcpiTimerPort port size = port >= HV_PM_BASE + 8 && port + size <= HV_PM_BASE + 12
let hvAcpiTimerRead port size hz ticks =
    let t = (ticks / hz * 3579545L + ticks % hz * 3579545L / hz) &&& 0xFFFFFFL
    (t >>> ((port - HV_PM_BASE - 8) * 8)) &&& hvSizeMask size

let hvAcpiPmRead p port size =
    let off = port - HV_PM_BASE
    if off + size <= 4 then (int64 (kRd32 p 4<bytes>) >>> (off * 8)) &&& hvSizeMask size
    elif off >= 4 && off + size <= 6 then
        (int64 (kRd16 p 8<bytes> ||| 1) >>> ((off - 4) * 8)) &&& hvSizeMask size
    else hvSizeMask size

let hvAcpiPmWrite p port size value =
    let off = port - HV_PM_BASE
    if off + size <= 4 then
        let shift = off * 8
        let x = value <<< shift
        let mask = int (hvSizeMask size) <<< shift
        let old = kRd32 p 4<bytes>
        let status = old &&& acpiEventMask &&& ~~~(x &&& mask)
        let enable = ((old &&& ~~~mask) ||| (x &&& mask)) &&& (acpiEventMask <<< 16)
        kWr32 p 4<bytes> (status ||| enable)
        false
    elif off >= 4 && off + size <= 6 then
        let shift = (off - 4) * 8
        let mask = int (hvSizeMask size) <<< shift
        let cnt = (kRd16 p 8<bytes> &&& ~~~mask) ||| ((value <<< shift) &&& mask)
        kWr16 p 8<bytes> (cnt &&& 0x1C00)
        cnt &&& 0x3C00 = 0x3400
    else false
