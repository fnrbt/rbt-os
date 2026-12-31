/// FDT-driven PCIe ECAM bus scanner, BAR allocator, VirtIO 1.0 PCI modern transport,
/// and VirtIO-Input (Keyboard + Tablet/Pointer) driver for ARM64.
///
/// Freestanding subset: uint64/bool scalars, while/if, direct calls only. No heap or globals.
module ArmPcie

[<Literal>]
let private DtbLimit = 0x200000UL
[<Literal>]
let private Low32 = 0xFFFFFFFFUL
[<Literal>]
let private PageSize = 4096UL
[<Literal>]
let private VendorInvalid = 0xFFFFUL
[<Literal>]
let VendorVirtio = 0x1AF4UL
[<Literal>]
let VirtioDeviceIdGpu = 16UL
[<Literal>]
let VirtioDeviceIdInput = 18UL
[<Literal>]
let PciVirtioGpuModern = 0x1050UL
[<Literal>]
let PciVirtioInputModern = 0x1052UL

// PCI configuration space offsets.
[<Literal>]
let CfgVendorDevice = 0x00UL
[<Literal>]
let CfgCommandStatus = 0x04UL
[<Literal>]
let CfgClassRev = 0x08UL
[<Literal>]
let CfgHeaderType = 0x0CUL
[<Literal>]
let CfgBar0 = 0x10UL
[<Literal>]
let CfgCapPtr = 0x34UL

// PCI Capability IDs & VirtIO PCI cfg_type values (VirtIO 1.0 spec 4.1.4).
[<Literal>]
let private PciCapIdVndr = 0x09UL
[<Literal>]
let private VirtioPciCapCommon = 1UL
[<Literal>]
let private VirtioPciCapNotify = 2UL
[<Literal>]
let private VirtioPciCapIsr = 3UL
[<Literal>]
let private VirtioPciCapDevice = 4UL

// VirtIO 1.0 PCI common config offsets.
[<Literal>]
let private VpciDevFeatSel = 0x00
[<Literal>]
let private VpciDevFeat = 0x04
[<Literal>]
let private VpciDrvFeatSel = 0x08
[<Literal>]
let private VpciDrvFeat = 0x0C
[<Literal>]
let private VpciDeviceStatus = 0x14
[<Literal>]
let private VpciQueueSel = 0x16
[<Literal>]
let private VpciQueueSize = 0x18
[<Literal>]
let private VpciQueueEnable = 0x1C
[<Literal>]
let private VpciQueueNotifyOff = 0x1E
[<Literal>]
let private VpciQueueDescLo = 0x20
[<Literal>]
let private VpciQueueDescHi = 0x24
[<Literal>]
let private VpciQueueAvailLo = 0x28
[<Literal>]
let private VpciQueueAvailHi = 0x2C
[<Literal>]
let private VpciQueueUsedLo = 0x30
[<Literal>]
let private VpciQueueUsedHi = 0x34

// VirtIO device status values.
[<Literal>]
let private StatusAck = 1UL
[<Literal>]
let private StatusDriver = 3UL
[<Literal>]
let private StatusFeaturesOk = 11UL
[<Literal>]
let private StatusDriverOk = 15UL
[<Literal>]
let private StatusFailed = 0x80UL

// VirtIO PCI device descriptor block offsets (64 bytes per discovered device).
[<Literal>]
let DescCommonCfg = 0<bytes>
[<Literal>]
let DescNotifyBase = 8<bytes>
[<Literal>]
let DescNotifyMul = 16<bytes>
[<Literal>]
let DescIsrCfg = 24<bytes>
[<Literal>]
let DescDeviceCfg = 32<bytes>
[<Literal>]
let DescPciDevFn = 40<bytes>
[<Literal>]
let DescVendorDev = 48<bytes>
[<Literal>]
let DescKindFlags = 56<bytes>

// Queue page layout for VirtIO 1.0 PCI and unified input RX queues (16 descriptors fit easily in 4 KiB).
[<Literal>]
let private RingAvailOff = 0x200UL
[<Literal>]
let private RingUsedOff = 0x400UL
[<Literal>]
let private MetaQSize = 0x800UL
[<Literal>]
let private MetaNotifyAddr = 0x808UL
[<Literal>]
let private MetaQueueIdx = 0x810UL
[<Literal>]
let private MetaAvailIdx = 0x818UL
[<Literal>]
let private MetaUsedIdx = 0x820UL
[<Literal>]
let private MetaCommonCfg = 0x828UL
[<Literal>]
let private MetaIsPci = 0x830UL
[<Literal>]
let private MetaBufPage = 0x838UL
[<Literal>]
let private InputQueueSize = 16UL
[<Literal>]
let private GpuQueueSize = 8UL

// VirtIO-input config space selectors & Linux evdev types.
[<Literal>]
let private VirtioInputCfgIdName = 0x01UL
[<Literal>]
let private VirtioInputCfgEvBits = 0x11UL
[<Literal>]
let EvSyn = 0x00UL
[<Literal>]
let EvKey = 0x01UL
[<Literal>]
let EvRel = 0x02UL
[<Literal>]
let EvAbs = 0x03UL

// Input device classification results.
[<Literal>]
let InputKindNone = 0UL
[<Literal>]
let InputKindKeyboard = 1UL
[<Literal>]
let InputKindTablet = 2UL
[<Literal>]
let InputKindMouse = 3UL

// Boot info offsets for PCIe ECAM & VirtIO-input evidence (0xD60..0xDC8).
[<Literal>]
let private BiPcieEcamBase = 0xD60<bytes>
[<Literal>]
let private BiPcieEcamSize = 0xD68<bytes>
[<Literal>]
let private BiPcieMmioBase = 0xD70<bytes>
[<Literal>]
let private BiPcieMmioSize = 0xD78<bytes>
[<Literal>]
let private BiPcieCount = 0xD80<bytes>
[<Literal>]
let private BiPcieDev0Id = 0xD88<bytes>
[<Literal>]
let private BiPcieVirtioId = 0xD90<bytes>
[<Literal>]
let private BiVirtioInputBase = 0xD98<bytes>
[<Literal>]
let private BiVirtioInputOk = 0xDA0<bytes>
[<Literal>]
let private BiVirtioInputEv = 0xDA8<bytes>
[<Literal>]
let private BiPcieGpuFound = 0xDB0<bytes>
[<Literal>]
let private BiPcieKbdFound = 0xDB8<bytes>
[<Literal>]
let private BiPciePtrFound = 0xDC0<bytes>

let private rd16 (at: uint64) : uint64 = uint64 (kRd16 (kptrOf (int64 at)) 0<bytes>) &&& 0xFFFFUL
let private rd32 (at: uint64) : uint64 = uint64 (kRd32 (kptrOf (int64 at)) 0<bytes>) &&& Low32
let private rd64 (at: uint64) : uint64 = uint64 (kRd64 (kptrOf (int64 at)) 0<bytes>)
let private wr16 (at: uint64) (v: uint64) : unit = kWr16 (kptrOf (int64 at)) 0<bytes> (int v)
let private wr64 (at: uint64) (v: uint64) : unit = kWr64 (kptrOf (int64 at)) 0<bytes> (int64 v)

let private zeroPage (page: uint64) : unit =
    let mutable i = 0UL
    while i < PageSize do
        wr64 (page + i) 0UL
        i <- i + 8UL

// ---- PCIe ECAM Address & Config Access -----------------------------------------

/// Byte offset inside the ECAM window for `(bus, dev, fn, reg)`.
/// ECAM layout: bus[27:20] | dev[19:15] | fn[14:12] | reg[11:0].
let ecamOffset (bus: uint64) (dev: uint64) (fn: uint64) (reg: uint64) : uint64 =
    ((bus &&& 0xFFUL) <<< 20)
    ||| ((dev &&& 0x1FUL) <<< 15)
    ||| ((fn &&& 0x7UL) <<< 12)
    ||| (reg &&& 0xFFCUL)

let cfgRead32 (ecamBase: uint64) (ecamSize: uint64) (bus: uint64) (dev: uint64) (fn: uint64) (reg: uint64) : uint64 =
    let off = ecamOffset bus dev fn reg
    if ecamBase = 0UL || ecamSize < 4UL || reg >= 0x1000UL || (reg &&& 3UL) <> 0UL || off > ecamSize - 4UL then Low32
    else uint64 (mmioRd32 (mmioOf (int64 (ecamBase + off))) 0) &&& Low32

let cfgWrite32
    (ecamBase: uint64) (ecamSize: uint64)
    (bus: uint64) (dev: uint64) (fn: uint64) (reg: uint64) (value: uint64) : bool =
    let off = ecamOffset bus dev fn reg
    if ecamBase = 0UL || ecamSize < 4UL || reg >= 0x1000UL || (reg &&& 3UL) <> 0UL || off > ecamSize - 4UL then false
    else
        mmioWr32 (mmioOf (int64 (ecamBase + off))) 0 (int value)
        true

/// Translate a CPU physical address inside a PCIe window to the PCI bus address programmed into BARs.
let cpuToPciBusAddr (cpuAddr: uint64) (cpuWindowBase: uint64) (pciWindowBase: uint64) : uint64 =
    if cpuAddr < cpuWindowBase then 0UL
    else pciWindowBase + (cpuAddr - cpuWindowBase)

/// Translate a PCI bus address read back from a BAR to its CPU physical address.
let pciBusToCpuAddr (pciAddr: uint64) (cpuWindowBase: uint64) (pciWindowBase: uint64) (windowSize: uint64) : uint64 =
    if windowSize = 0UL || pciAddr < pciWindowBase || pciAddr - pciWindowBase >= windowSize then pciAddr
    else cpuWindowBase + (pciAddr - pciWindowBase)

/// Probe the byte size of BAR `barIndex` (0..5) for a type-0 PCIe function.
/// Disables COMMAND.IO/MEM/BM during probing to prevent fabric SErrors, then restores BARs and COMMAND.
/// Supports 32-bit Memory BARs, 64-bit Memory BARs (barIndex <= 4), and I/O BARs.
let probeBarSize
    (ecamBase: uint64) (ecamSize: uint64)
    (bus: uint64) (dev: uint64) (fn: uint64) (barIndex: uint64) : uint64 =
    if barIndex > 5UL then 0UL
    else
        let reg = CfgBar0 + (barIndex <<< 2)
        let origLo = cfgRead32 ecamBase ecamSize bus dev fn reg
        if origLo = Low32 then 0UL
        else
            let isIo = (origLo &&& 1UL) <> 0UL
            let is64 = not isIo && ((origLo >>> 1) &&& 3UL) = 2UL
            if is64 && barIndex >= 5UL then 0UL
            else
                let origCmd = cfgRead32 ecamBase ecamSize bus dev fn CfgCommandStatus &&& 0xFFFFUL
                if (origCmd &&& 7UL) <> 0UL then
                    cfgWrite32 ecamBase ecamSize bus dev fn CfgCommandStatus (origCmd &&& ~~~7UL) |> ignore
                let origHi = if is64 then cfgRead32 ecamBase ecamSize bus dev fn (reg + 4UL) else 0UL
                cfgWrite32 ecamBase ecamSize bus dev fn reg Low32 |> ignore
                if is64 then cfgWrite32 ecamBase ecamSize bus dev fn (reg + 4UL) Low32 |> ignore
                let maskLo = cfgRead32 ecamBase ecamSize bus dev fn reg
                let maskHi = if is64 then cfgRead32 ecamBase ecamSize bus dev fn (reg + 4UL) else 0UL
                // Restore original BAR values, then restore COMMAND decode bits
                cfgWrite32 ecamBase ecamSize bus dev fn reg origLo |> ignore
                if is64 then cfgWrite32 ecamBase ecamSize bus dev fn (reg + 4UL) origHi |> ignore
                if (origCmd &&& 7UL) <> 0UL then
                    cfgWrite32 ecamBase ecamSize bus dev fn CfgCommandStatus origCmd |> ignore
                if isIo then
                    let masked = maskLo &&& 0xFFFFFFFCUL
                    if masked = 0UL then 0UL
                    else ((~~~masked) + 1UL) &&& 0xFFFFUL
                elif is64 then
                    let masked = (maskHi <<< 32) ||| (maskLo &&& 0xFFFFFFF0UL)
                    if masked = 0UL then 0UL
                    else (~~~masked) + 1UL
                else
                    let masked = maskLo &&& 0xFFFFFFF0UL
                    if masked = 0UL then 0UL
                    else ((~~~masked) + 1UL) &&& Low32

/// Read the currently programmed memory base address of BAR `barIndex` (0..5); 0UL if I/O or unmapped.
let readBarAddr
    (ecamBase: uint64) (ecamSize: uint64)
    (bus: uint64) (dev: uint64) (fn: uint64) (barIndex: uint64) : uint64 =
    if barIndex > 5UL then 0UL
    else
        let reg = CfgBar0 + (barIndex <<< 2)
        let lo = cfgRead32 ecamBase ecamSize bus dev fn reg
        if lo = Low32 || (lo &&& 1UL) <> 0UL then 0UL
        else
            let is64 = ((lo >>> 1) &&& 3UL) = 2UL
            let baseLo = lo &&& 0xFFFFFFF0UL
            if is64 && barIndex < 5UL then
                let hi = cfgRead32 ecamBase ecamSize bus dev fn (reg + 4UL)
                (hi <<< 32) ||| baseLo
            else baseLo

/// Assign aligned PCI bus addresses for Memory BARs (supporting >16 MiB BARs, non-1:1 CPU->PCI
/// `ranges` translation, and optional 64-bit MMIO window), disabling decode during sizing/writes
/// before enabling MEM | BUSMASTER. Returns the advanced 32-bit CPU cursor.
let assignBarsTranslated
    (ecamBase: uint64) (ecamSize: uint64)
    (mmio32CpuBase: uint64) (mmio32BusBase: uint64) (mmio32Limit: uint64)
    (mmio64CpuBase: uint64) (mmio64BusBase: uint64) (mmio64Limit: uint64)
    (bus: uint64) (dev: uint64) (fn: uint64) (cursor32: uint64) (cursor64Ptr: uint64) : uint64 =
    let cmdStat0 = cfgRead32 ecamBase ecamSize bus dev fn CfgCommandStatus
    let savedCmd = cmdStat0 &&& 0xFFFFUL
    // Disable IO, MEM, and BUSMASTER decode before sizing or writing any BAR.
    if (savedCmd &&& 7UL) <> 0UL then
        cfgWrite32 ecamBase ecamSize bus dev fn CfgCommandStatus (savedCmd &&& ~~~7UL) |> ignore
    let mmio32Size = if mmio32Limit > mmio32CpuBase then mmio32Limit - mmio32CpuBase else 0UL
    let mmio64Size = if mmio64Limit > mmio64CpuBase then mmio64Limit - mmio64CpuBase else 0UL
    let mutable next32 = if cursor32 < mmio32CpuBase then mmio32CpuBase else cursor32
    let mutable next64 =
        if cursor64Ptr <> 0UL then
            let cur = rd64 cursor64Ptr
            if cur < mmio64CpuBase then mmio64CpuBase else cur
        else mmio64CpuBase
    let mutable bar = 0UL
    while bar < 6UL do
        let reg = CfgBar0 + (bar <<< 2)
        let origLo = cfgRead32 ecamBase ecamSize bus dev fn reg
        if origLo <> Low32 && (origLo &&& 1UL) = 0UL then
            let is64 = ((origLo >>> 1) &&& 3UL) = 2UL
            let size = probeBarSize ecamBase ecamSize bus dev fn bar
            if size <> 0UL then
                let existingBus = readBarAddr ecamBase ecamSize bus dev fn bar
                let in32 = mmio32Size > 0UL && existingBus >= mmio32BusBase && existingBus - mmio32BusBase < mmio32Size
                let in64 = mmio64Size > 0UL && existingBus >= mmio64BusBase && existingBus - mmio64BusBase < mmio64Size
                if not in32 && not in64 then
                    let align = if size < PageSize then PageSize else size
                    let mutable programmed = false
                    if is64 && bar < 5UL && mmio64Size >= size then
                        let aligned64 = (next64 + align - 1UL) &&& (~~~(align - 1UL))
                        if aligned64 >= mmio64CpuBase && aligned64 <= mmio64Limit - size then
                            let pciBus64 = cpuToPciBusAddr aligned64 mmio64CpuBase mmio64BusBase
                            cfgWrite32 ecamBase ecamSize bus dev fn reg (pciBus64 &&& Low32) |> ignore
                            cfgWrite32 ecamBase ecamSize bus dev fn (reg + 4UL) (pciBus64 >>> 32) |> ignore
                            next64 <- aligned64 + size
                            programmed <- true
                    if not programmed && mmio32Size >= size then
                        let aligned32 = (next32 + align - 1UL) &&& (~~~(align - 1UL))
                        if aligned32 >= mmio32CpuBase && aligned32 <= mmio32Limit - size then
                            let pciBus32 = cpuToPciBusAddr aligned32 mmio32CpuBase mmio32BusBase
                            cfgWrite32 ecamBase ecamSize bus dev fn reg (pciBus32 &&& Low32) |> ignore
                            if is64 && bar < 5UL then
                                cfgWrite32 ecamBase ecamSize bus dev fn (reg + 4UL) (pciBus32 >>> 32) |> ignore
                            next32 <- aligned32 + size
            if is64 then bar <- bar + 2UL else bar <- bar + 1UL
        else
            bar <- bar + 1UL
    if cursor64Ptr <> 0UL then wr64 cursor64Ptr next64
    let cmd = savedCmd ||| 0x06UL // MEM (bit 1) | BUSMASTER (bit 2)
    cfgWrite32 ecamBase ecamSize bus dev fn CfgCommandStatus cmd |> ignore
    Mem.kFlushFence ()
    next32

/// Backward-compatible wrapper when PCI bus addresses equal CPU physical addresses (1:1 window).
let assignBarsAndEnable
    (ecamBase: uint64) (ecamSize: uint64)
    (mmioBase: uint64) (mmioLimit: uint64)
    (bus: uint64) (dev: uint64) (fn: uint64) (cursor: uint64) : uint64 =
    assignBarsTranslated ecamBase ecamSize mmioBase mmioBase mmioLimit 0UL 0UL 0UL bus dev fn cursor 0UL

/// Walk the PCI capabilities list for a VirtIO 1.0 PCI function (with PCI bus -> CPU phys BAR translation)
/// and fill the 64-byte descriptor at `outDesc`.
let parseVirtioCapsTranslated
    (ecamBase: uint64) (ecamSize: uint64)
    (mmio32CpuBase: uint64) (mmio32BusBase: uint64) (mmio32Size: uint64)
    (mmio64CpuBase: uint64) (mmio64BusBase: uint64) (mmio64Size: uint64)
    (bus: uint64) (dev: uint64) (fn: uint64) (outDesc: uint64) : bool =
    if outDesc = 0UL then false
    else
        let d = kptrOf (int64 outDesc)
        kWr64 d DescCommonCfg 0L
        kWr64 d DescNotifyBase 0L
        kWr64 d DescNotifyMul 0L
        kWr64 d DescIsrCfg 0L
        kWr64 d DescDeviceCfg 0L
        kWr64 d DescPciDevFn (int64 ((bus <<< 16) ||| (dev <<< 8) ||| fn))
        let id = cfgRead32 ecamBase ecamSize bus dev fn CfgVendorDevice
        kWr64 d DescVendorDev (int64 id)
        kWr64 d DescKindFlags 1L // bit 0 = PCI
        let cmdStat = cfgRead32 ecamBase ecamSize bus dev fn CfgCommandStatus
        if (cmdStat &&& 0x100000UL) = 0UL then false // Status bit 4 (Capabilities List)
        else
            let mutable cap = cfgRead32 ecamBase ecamSize bus dev fn CfgCapPtr &&& 0xFCUL
            let mutable steps = 0UL
            while cap >= 0x40UL && cap < 0x100UL && steps < 48UL do
                let hdr = cfgRead32 ecamBase ecamSize bus dev fn cap
                let capId = hdr &&& 0xFFUL
                let nextCap = (hdr >>> 8) &&& 0xFCUL
                let cfgType = (hdr >>> 24) &&& 0xFFUL
                if capId = PciCapIdVndr then
                    let bar = cfgRead32 ecamBase ecamSize bus dev fn (cap + 4UL) &&& 0xFFUL
                    let off = cfgRead32 ecamBase ecamSize bus dev fn (cap + 8UL)
                    if bar < 6UL then
                        let barBus = readBarAddr ecamBase ecamSize bus dev fn bar
                        let barBase =
                            if barBus = 0UL then 0UL
                            elif mmio64Size > 0UL && barBus >= mmio64BusBase && barBus - mmio64BusBase < mmio64Size then
                                pciBusToCpuAddr barBus mmio64CpuBase mmio64BusBase mmio64Size
                            elif mmio32Size > 0UL && barBus >= mmio32BusBase && barBus - mmio32BusBase < mmio32Size then
                                pciBusToCpuAddr barBus mmio32CpuBase mmio32BusBase mmio32Size
                            else barBus
                        if barBase <> 0UL && barBase <= 0xFFFFFFFFFFFFFFFFUL - off then
                            let addr = barBase + off
                            if cfgType = VirtioPciCapCommon && kRd64 d DescCommonCfg = 0L then
                                kWr64 d DescCommonCfg (int64 addr)
                            elif cfgType = VirtioPciCapNotify && kRd64 d DescNotifyBase = 0L then
                                kWr64 d DescNotifyBase (int64 addr)
                                let mul = cfgRead32 ecamBase ecamSize bus dev fn (cap + 16UL)
                                kWr64 d DescNotifyMul (int64 mul)
                            elif cfgType = VirtioPciCapIsr && kRd64 d DescIsrCfg = 0L then
                                kWr64 d DescIsrCfg (int64 addr)
                            elif cfgType = VirtioPciCapDevice && kRd64 d DescDeviceCfg = 0L then
                                kWr64 d DescDeviceCfg (int64 addr)
                cap <- nextCap
                steps <- steps + 1UL
            kRd64 d DescCommonCfg <> 0L && kRd64 d DescNotifyBase <> 0L && kRd64 d DescDeviceCfg <> 0L

let parseVirtioCaps
    (ecamBase: uint64) (ecamSize: uint64)
    (bus: uint64) (dev: uint64) (fn: uint64) (outDesc: uint64) : bool =
    parseVirtioCapsTranslated ecamBase ecamSize 0UL 0UL 0UL 0UL 0UL 0UL bus dev fn outDesc

// ---- VirtIO 1.0 PCI Modern Transport -------------------------------------------

let vpciFail (devDesc: uint64) : unit =
    let common = uint64 (kRd64 (kptrOf (int64 devDesc)) DescCommonCfg)
    if common <> 0UL then
        let mm = mmioOf (int64 common)
        let cur = uint64 (mmioRd8 mm VpciDeviceStatus) &&& 0xFFUL
        mmioWr8 mm VpciDeviceStatus (int (cur ||| StatusFailed))

let vpciNegotiate (devDesc: uint64) (requiredLow: uint64) : bool =
    let common = uint64 (kRd64 (kptrOf (int64 devDesc)) DescCommonCfg)
    if common = 0UL then false
    else
        let mm = mmioOf (int64 common)
        Mem.kFlushFence ()
        mmioWr8 mm VpciDeviceStatus 0
        let mutable spins = 1000000UL
        while spins > 0UL && (uint64 (mmioRd8 mm VpciDeviceStatus) &&& 0xFFUL) <> 0UL do
            spins <- spins - 1UL
        Mem.kFlushFence ()
        if spins = 0UL then false
        else
            mmioWr8 mm VpciDeviceStatus (int StatusAck)
            mmioWr8 mm VpciDeviceStatus (int StatusDriver)
            mmioWr32 mm VpciDevFeatSel 0
            let featLo = uint64 (mmioRd32 mm VpciDevFeat) &&& Low32
            mmioWr32 mm VpciDevFeatSel 1
            let featHi = uint64 (mmioRd32 mm VpciDevFeat) &&& Low32
            if (featLo &&& requiredLow) <> requiredLow || (featHi &&& 1UL) <> 1UL then
                vpciFail devDesc
                false
            else
                mmioWr32 mm VpciDrvFeatSel 0
                mmioWr32 mm VpciDrvFeat (int requiredLow)
                mmioWr32 mm VpciDrvFeatSel 1
                mmioWr32 mm VpciDrvFeat 1
                mmioWr8 mm VpciDeviceStatus (int StatusFeaturesOk)
                let ok = (uint64 (mmioRd8 mm VpciDeviceStatus) &&& 0xFFUL) = StatusFeaturesOk
                if not ok then vpciFail devDesc
                ok

let vpciSetupQueue (devDesc: uint64) (queueIdx: uint64) (qPage: uint64) (qSize: uint64) : bool =
    let d = kptrOf (int64 devDesc)
    let common = uint64 (kRd64 d DescCommonCfg)
    let notifyBase = uint64 (kRd64 d DescNotifyBase)
    let notifyMul = uint64 (kRd64 d DescNotifyMul)
    if common = 0UL || notifyBase = 0UL || qPage = 0UL || (qPage &&& (PageSize - 1UL)) <> 0UL then false
    else
        let mm = mmioOf (int64 common)
        mmioWr16 mm VpciQueueSel (int queueIdx)
        let maxSz = uint64 (mmioRd16 mm VpciQueueSize) &&& 0xFFFFUL
        if maxSz < qSize then false
        else
            zeroPage qPage
            wr16 (qPage + RingAvailOff) 1UL // NO_INTERRUPT
            mmioWr16 mm VpciQueueSize (int qSize)
            let descDma = dmaOfKva (kptrOf (int64 qPage))
            let availDma = dmaOfKva (kptrOf (int64 (qPage + RingAvailOff)))
            let usedDma = dmaOfKva (kptrOf (int64 (qPage + RingUsedOff)))
            mmioWr32 mm VpciQueueDescLo (dmaLo32 descDma)
            mmioWr32 mm VpciQueueDescHi (dmaHi32 descDma)
            mmioWr32 mm VpciQueueAvailLo (dmaLo32 availDma)
            mmioWr32 mm VpciQueueAvailHi (dmaHi32 availDma)
            mmioWr32 mm VpciQueueUsedLo (dmaLo32 usedDma)
            mmioWr32 mm VpciQueueUsedHi (dmaHi32 usedDma)
            let qNotifyOff = uint64 (mmioRd16 mm VpciQueueNotifyOff) &&& 0xFFFFUL
            let notifyAddr = notifyBase + qNotifyOff * notifyMul
            wr64 (qPage + MetaQSize) qSize
            wr64 (qPage + MetaNotifyAddr) notifyAddr
            wr64 (qPage + MetaQueueIdx) queueIdx
            wr64 (qPage + MetaAvailIdx) 0UL
            wr64 (qPage + MetaUsedIdx) 0UL
            wr64 (qPage + MetaCommonCfg) common
            wr64 (qPage + MetaIsPci) 1UL
            wr64 (qPage + MetaBufPage) 0UL
            Mem.kFlushFence ()
            mmioWr16 mm VpciQueueEnable 1
            (uint64 (mmioRd16 mm VpciQueueEnable) &&& 0xFFFFUL) = 1UL

let vpciStart (devDesc: uint64) : bool =
    let common = uint64 (kRd64 (kptrOf (int64 devDesc)) DescCommonCfg)
    if common = 0UL then false
    else
        let mm = mmioOf (int64 common)
        Mem.kFlushFence ()
        mmioWr8 mm VpciDeviceStatus (int StatusDriverOk)
        (uint64 (mmioRd8 mm VpciDeviceStatus) &&& 0xFFUL) = StatusDriverOk

/// Write one descriptor into a VirtIO-PCI queue page.
let vpciDesc (qPage: uint64) (slot: uint64) (addr: uint64) (len: uint64) (flags: uint64) (next: uint64) : unit =
    vqWriteDesc (kptrOf (int64 qPage)) (int slot) (dmaOfKva (kptrOf (int64 addr)))
        (int len * 1<bytes>) (int flags) (int next)

/// Publish one chain head to a VirtIO-PCI queue and ring its doorbell.
let vpciSubmit (qPage: uint64) (head: uint64) : unit =
    let qSize = rd64 (qPage + MetaQSize)
    let availIdx = rd64 (qPage + MetaAvailIdx)
    let mask = qSize - 1UL
    kWr16 (kptrOf (int64 (qPage + RingAvailOff))) (vqAvailOff (int (availIdx &&& mask))) (int head)
    Mem.kFlushFence ()
    let nextIdx = (availIdx + 1UL) &&& 0xFFFFUL
    wr16 (qPage + RingAvailOff + 2UL) nextIdx
    wr64 (qPage + MetaAvailIdx) nextIdx
    Mem.kFlushFence ()
    let notifyAddr = rd64 (qPage + MetaNotifyAddr)
    let qIdx = rd64 (qPage + MetaQueueIdx)
    mmioWr16 (mmioOf (int64 notifyAddr)) 0 (int qIdx)

/// Wait for one completion on a synchronous VirtIO-PCI control queue (e.g. VirtIO-GPU controlq).
let vpciWaitUsed (qPage: uint64) : uint64 =
    let expected = (rd64 (qPage + MetaUsedIdx) + 1UL) &&& 0xFFFFUL
    let mutable spins = 10000000UL
    let mutable seen = rd16 (qPage + RingUsedOff + 2UL)
    while seen <> expected && spins > 0UL do
        spins <- spins - 1UL
        seen <- rd16 (qPage + RingUsedOff + 2UL)
    Mem.kFlushFence ()
    if seen <> expected then 0xFFFFFFFFFFFFFFFFUL
    else
        let qSize = rd64 (qPage + MetaQSize)
        let idx = rd64 (qPage + MetaUsedIdx)
        let elem = uint64 (kAdd (kptrOf (int64 (qPage + RingUsedOff))) (vqUsedElemOff (int (idx &&& (qSize - 1UL)))))
        let len = rd32 (elem + 4UL)
        wr64 (qPage + MetaUsedIdx) expected
        len

// ---- VirtIO-Input Classification & Live Event Ring (PCI + MMIO) ----------------

/// Query VirtIO-input config selector (`select`, `subsel`) at config space base `cfgBase`.
/// Works identically for PCI (`deviceCfg`) and MMIO (`mmioBase + 0x100`).
let inputCfgSize (cfgBase: uint64) (select: uint64) (subsel: uint64) : uint64 =
    if cfgBase = 0UL then 0UL
    else
        let mm = mmioOf (int64 cfgBase)
        mmioWr8 mm 0 (int (select &&& 0xFFUL))
        mmioWr8 mm 1 (int (subsel &&& 0xFFUL))
        Mem.kFlushFence ()
        uint64 (mmioRd8 mm 2) &&& 0xFFUL

/// Classify a VirtIO-input device by its supported evdev event classes:
/// Tablet (`EV_ABS`) > Mouse (`EV_REL`) > Keyboard (`EV_KEY`).
let inputClassify (cfgBase: uint64) : uint64 =
    if cfgBase = 0UL then InputKindNone
    elif inputCfgSize cfgBase VirtioInputCfgEvBits EvAbs <> 0UL then InputKindTablet
    elif inputCfgSize cfgBase VirtioInputCfgEvBits EvRel <> 0UL then InputKindMouse
    elif inputCfgSize cfgBase VirtioInputCfgEvBits EvKey <> 0UL then InputKindKeyboard
    else InputKindNone

/// Prime all 16 writable 8-byte `virtio_input_event` descriptors in `qPage` pointing to `bufPage`.
let private primeInputRing (qPage: uint64) (bufPage: uint64) : unit =
    zeroPage bufPage
    wr64 (qPage + MetaBufPage) bufPage
    let mutable i = 0UL
    while i < InputQueueSize do
        vpciDesc qPage i (bufPage + i * 8UL) 8UL 2UL 0UL // DescWrite = 2
        kWr16 (kptrOf (int64 (qPage + RingAvailOff))) (vqAvailOff (int i)) (int i)
        i <- i + 1UL
    Mem.kFlushFence ()
    wr16 (qPage + RingAvailOff + 2UL) InputQueueSize
    wr64 (qPage + MetaAvailIdx) InputQueueSize
    Mem.kFlushFence ()
    let notifyAddr = rd64 (qPage + MetaNotifyAddr)
    let isPci = rd64 (qPage + MetaIsPci)
    if isPci <> 0UL then
        mmioWr16 (mmioOf (int64 notifyAddr)) 0 0
    else
        mmioWr32 (mmioOf (int64 notifyAddr)) 0x50 0 // VirtIO-MMIO QueueNotify

/// Initialize a VirtIO-PCI input device (`devDesc`) for live event reception.
let inputSetupPci (devDesc: uint64) (qPage: uint64) (bufPage: uint64) : bool =
    if not (vpciNegotiate devDesc 0UL) then false
    elif not (vpciSetupQueue devDesc 0UL qPage InputQueueSize) then
        vpciFail devDesc
        false
    elif not (vpciStart devDesc) then
        vpciFail devDesc
        false
    else
        primeInputRing qPage bufPage
        true

/// Initialize a VirtIO-MMIO input device (`mmioDev`) for live event reception using the unified ring layout.
let inputSetupMmio (mmioDev: uint64) (qPage: uint64) (bufPage: uint64) : bool =
    if mmioDev = 0UL || not (ArmVirtio.negotiate mmioDev 0UL) then false
    else
        let mm = mmioOf (int64 mmioDev)
        mmioWr32 mm 0x030 0 // QueueSel = 0
        let maxSz = uint64 (mmioRd32 mm 0x034) &&& Low32
        if (uint64 (mmioRd32 mm 0x044) &&& Low32) <> 0UL || maxSz < InputQueueSize then
            ArmVirtio.fail mmioDev
            false
        else
            zeroPage qPage
            wr16 (qPage + RingAvailOff) 1UL // NO_INTERRUPT
            mmioWr32 mm 0x038 (int InputQueueSize)
            let descDma = dmaOfKva (kptrOf (int64 qPage))
            let availDma = dmaOfKva (kptrOf (int64 (qPage + RingAvailOff)))
            let usedDma = dmaOfKva (kptrOf (int64 (qPage + RingUsedOff)))
            mmioWr32 mm 0x080 (dmaLo32 descDma)
            mmioWr32 mm 0x084 (dmaHi32 descDma)
            mmioWr32 mm 0x090 (dmaLo32 availDma)
            mmioWr32 mm 0x094 (dmaHi32 availDma)
            mmioWr32 mm 0x0A0 (dmaLo32 usedDma)
            mmioWr32 mm 0x0A4 (dmaHi32 usedDma)
            Mem.kFlushFence ()
            mmioWr32 mm 0x044 1 // QueueReady = 1
            wr64 (qPage + MetaQSize) InputQueueSize
            wr64 (qPage + MetaNotifyAddr) mmioDev
            wr64 (qPage + MetaQueueIdx) 0UL
            wr64 (qPage + MetaAvailIdx) 0UL
            wr64 (qPage + MetaUsedIdx) 0UL
            wr64 (qPage + MetaCommonCfg) 0UL
            wr64 (qPage + MetaIsPci) 0UL
            if not (ArmVirtio.start mmioDev) then
                ArmVirtio.fail mmioDev
                false
            else
                primeInputRing qPage bufPage
                true

/// Non-blocking poll of a primed VirtIO-Input queue (PCI or MMIO).
/// Returns 0UL if no event is available, or a packed event word:
///   bit 63      = 1 (valid)
///   bits 62:48  = evType (u16: EV_SYN=0, EV_KEY=1, EV_REL=2, EV_ABS=3)
///   bits 47:32  = evCode (u16)
///   bits 31:0   = evValue (u32)
let inputPollEvent (qPage: uint64) : uint64 =
    if qPage = 0UL then 0UL
    else
        let qSize = rd64 (qPage + MetaQSize)
        if qSize = 0UL then 0UL
        else
            let lastUsed = rd64 (qPage + MetaUsedIdx)
            let usedIdx = rd16 (qPage + RingUsedOff + 2UL)
            if usedIdx = (lastUsed &&& 0xFFFFUL) then 0UL
            else
                Mem.kFlushFence ()
                let mask = qSize - 1UL
                let elem = uint64 (kAdd (kptrOf (int64 (qPage + RingUsedOff))) (vqUsedElemOff (int (lastUsed &&& mask))))
                let descId = rd32 elem &&& mask
                let bufPage = rd64 (qPage + MetaBufPage)
                let evAddr = bufPage + descId * 8UL
                let evType = rd16 evAddr
                let evCode = rd16 (evAddr + 2UL)
                let evVal = rd32 (evAddr + 4UL)
                wr64 (qPage + MetaUsedIdx) ((lastUsed + 1UL) &&& 0xFFFFUL)
                // Immediately recycle the descriptor back to the device!
                let availIdx = rd64 (qPage + MetaAvailIdx)
                kWr16 (kptrOf (int64 (qPage + RingAvailOff))) (vqAvailOff (int (availIdx &&& mask))) (int descId)
                Mem.kFlushFence ()
                let nextAvail = (availIdx + 1UL) &&& 0xFFFFUL
                wr16 (qPage + RingAvailOff + 2UL) nextAvail
                wr64 (qPage + MetaAvailIdx) nextAvail
                Mem.kFlushFence ()
                let notifyAddr = rd64 (qPage + MetaNotifyAddr)
                if rd64 (qPage + MetaIsPci) <> 0UL then
                    mmioWr16 (mmioOf (int64 notifyAddr)) 0 0
                else
                    mmioWr32 (mmioOf (int64 notifyAddr)) 0x50 0
                (1UL <<< 63)
                ||| ((evType &&& 0x7FFFUL) <<< 48)
                ||| ((evCode &&& 0xFFFFUL) <<< 32)
                ||| (evVal &&& Low32)

// ---- PCIe Bus 0 Scan & VirtIO-PCI Device Discovery -----------------------------

let private copyDesc (dst: uint64) (src: uint64) : unit =
    let mutable off = 0UL
    while off < 64UL do
        wr64 (dst + off) (rd64 (src + off))
        off <- off + 8UL

/// Scan ECAM buses starting at bus 0 and walking any discovered Type-1 PCI-to-PCI bridge
/// secondary/subordinate buses (up to the ECAM window's bus count).
/// Stores `HAL_PCIE_COUNT`, `HAL_PCIE_DEV0_ID`, and `HAL_PCIE_VIRTIO_ID` into `bootInfo` if nonzero.
let scanAllBuses (ecamBase: uint64) (ecamSize: uint64) (bootInfo: uint64) : uint64 =
    if ecamBase = 0UL || ecamSize < 0x100000UL then 0UL
    else
        let ecamMaxBus =
            let n = ecamSize >>> 20
            if n = 0UL then 0UL elif n > 256UL then 255UL else n - 1UL
        let mutable maxBusToScan = 0UL
        let mutable count = 0UL
        let mutable dev0Id = 0UL
        let mutable virtioId = 0UL
        let mutable bus = 0UL
        while bus <= maxBusToScan && bus <= ecamMaxBus do
            let mutable dev = 0UL
            while dev < 32UL do
                let id0 = cfgRead32 ecamBase ecamSize bus dev 0UL CfgVendorDevice
                let vendor0 = id0 &&& 0xFFFFUL
                if vendor0 <> VendorInvalid && vendor0 <> 0UL then
                    let hdr0 = (cfgRead32 ecamBase ecamSize bus dev 0UL CfgHeaderType >>> 16) &&& 0xFFUL
                    let maxFn = if (hdr0 &&& 0x80UL) <> 0UL then 8UL else 1UL
                    let mutable fn = 0UL
                    while fn < maxFn do
                        let id = if fn = 0UL then id0 else cfgRead32 ecamBase ecamSize bus dev fn CfgVendorDevice
                        let vendor = id &&& 0xFFFFUL
                        if vendor <> VendorInvalid && vendor <> 0UL then
                            if bus = 0UL && dev = 0UL && fn = 0UL then dev0Id <- id
                            if vendor = VendorVirtio && virtioId = 0UL then virtioId <- id
                            let hdr = (cfgRead32 ecamBase ecamSize bus dev fn CfgHeaderType >>> 16) &&& 0x7FUL
                            if hdr = 1UL then
                                // Type-1 PCI-to-PCI bridge: extend scan through subordinate bus (0x18 bits 23:16).
                                let busReg = cfgRead32 ecamBase ecamSize bus dev fn 0x18UL
                                let secBus = (busReg >>> 8) &&& 0xFFUL
                                let subBus = (busReg >>> 16) &&& 0xFFUL
                                let topBus = if subBus >= secBus then subBus else secBus
                                if topBus > maxBusToScan && topBus <= ecamMaxBus then maxBusToScan <- topBus
                            count <- count + 1UL
                        fn <- fn + 1UL
                dev <- dev + 1UL
            bus <- bus + 1UL
        if bootInfo <> 0UL then
            let info = kptrOf (int64 bootInfo)
            kWr64 info BiPcieCount (int64 count)
            kWr64 info BiPcieDev0Id (int64 dev0Id)
            kWr64 info BiPcieVirtioId (int64 virtioId)
        count

let scanBus0 (ecamBase: uint64) (ecamSize: uint64) (bootInfo: uint64) : uint64 =
    scanAllBuses ecamBase ecamSize bootInfo

/// Assign BARs to all VirtIO-PCI devices across bus 0 and downstream bridge buses and populate up to 3 descriptors in `descPage`:
///   +0   (64B): virtio-gpu-pci
///   +64  (64B): virtio-keyboard-pci
///   +128 (64B): virtio-tablet-pci / virtio-mouse-pci
///   +192 (64B): scratch temp descriptor
///   +256 (8B):  64-bit MMIO cursor
/// Returns bitmask: bit 0 = GPU, bit 1 = Keyboard, bit 2 = Tablet/Pointer.
let discoverPcieVirtio (dtb: uint64) (descPage: uint64) : uint64 =
    let ecamBase = ArmFdtRanges.pcieEcamBase dtb DtbLimit
    let ecamSize = ArmFdtRanges.pcieEcamSize dtb DtbLimit
    let mmioBase = ArmFdtRanges.pcieMmio32Base dtb DtbLimit
    let mmioBusBase = ArmFdtRanges.pcieMmio32BusAddr dtb DtbLimit
    let rawMmioSize = ArmFdtRanges.pcieMmio32Size dtb DtbLimit
    let mmio64Base = ArmFdtRanges.pcieMmio64Base dtb DtbLimit
    let mmio64BusBase = ArmFdtRanges.pcieMmio64BusAddr dtb DtbLimit
    let rawMmio64Size = ArmFdtRanges.pcieMmio64Size dtb DtbLimit
    if ecamBase = 0UL || ecamSize < 0x100000UL || mmioBase = 0UL || rawMmioSize = 0UL || descPage = 0UL then 0UL
    else
        zeroPage descPage
        let mmioSize = if rawMmioSize > 0x4000000UL then 0x4000000UL else rawMmioSize
        let mmioLimit = mmioBase + mmioSize
        let mmio64Size = if rawMmio64Size > 0x4000000UL then 0x4000000UL else rawMmio64Size
        let mmio64Limit = if mmio64Base <> 0UL && mmio64Size <> 0UL then mmio64Base + mmio64Size else 0UL
        let ecamMaxBus =
            let n = ecamSize >>> 20
            if n = 0UL then 0UL elif n > 256UL then 255UL else n - 1UL
        let gpuDesc = descPage
        let kbdDesc = descPage + 64UL
        let ptrDesc = descPage + 128UL
        let tmpDesc = descPage + 192UL
        let cursor64Ptr = descPage + 256UL
        wr64 cursor64Ptr mmio64Base
        let mutable cursor = mmioBase
        let mutable mask = 0UL
        let mutable maxBusToScan = 0UL
        let mutable bus = 0UL
        while bus <= maxBusToScan && bus <= ecamMaxBus do
            let mutable dev = 0UL
            while dev < 32UL do
                let id0 = cfgRead32 ecamBase ecamSize bus dev 0UL CfgVendorDevice
                let vendor0 = id0 &&& 0xFFFFUL
                if vendor0 <> VendorInvalid && vendor0 <> 0UL then
                    let hdr0 = (cfgRead32 ecamBase ecamSize bus dev 0UL CfgHeaderType >>> 16) &&& 0xFFUL
                    let maxFn = if (hdr0 &&& 0x80UL) <> 0UL then 8UL else 1UL
                    let mutable fn = 0UL
                    while fn < maxFn do
                        let id = if fn = 0UL then id0 else cfgRead32 ecamBase ecamSize bus dev fn CfgVendorDevice
                        let vendor = id &&& 0xFFFFUL
                        let devId = (id >>> 16) &&& 0xFFFFUL
                        let hdr = (cfgRead32 ecamBase ecamSize bus dev fn CfgHeaderType >>> 16) &&& 0x7FUL
                        if hdr = 1UL then
                            let busReg = cfgRead32 ecamBase ecamSize bus dev fn 0x18UL
                            let secBus = (busReg >>> 8) &&& 0xFFUL
                            let subBus = (busReg >>> 16) &&& 0xFFUL
                            let topBus = if subBus >= secBus then subBus else secBus
                            if topBus > maxBusToScan && topBus <= ecamMaxBus then maxBusToScan <- topBus
                        elif vendor = VendorVirtio then
                            cursor <- assignBarsTranslated ecamBase ecamSize mmioBase mmioBusBase mmioLimit mmio64Base mmio64BusBase mmio64Limit bus dev fn cursor cursor64Ptr
                            if devId = PciVirtioGpuModern && (mask &&& 1UL) = 0UL then
                                if parseVirtioCapsTranslated ecamBase ecamSize mmioBase mmioBusBase mmioSize mmio64Base mmio64BusBase mmio64Size bus dev fn gpuDesc then
                                    wr64 (gpuDesc + 56UL) 9UL // PCI | GPU
                                    mask <- mask ||| 1UL
                            elif devId = PciVirtioInputModern then
                                if parseVirtioCapsTranslated ecamBase ecamSize mmioBase mmioBusBase mmioSize mmio64Base mmio64BusBase mmio64Size bus dev fn tmpDesc then
                                    let cfg = rd64 (tmpDesc + 32UL)
                                    let kind = inputClassify cfg
                                    if (kind = InputKindTablet || kind = InputKindMouse) && (mask &&& 4UL) = 0UL then
                                        copyDesc ptrDesc tmpDesc
                                        wr64 (ptrDesc + 56UL) (if kind = InputKindTablet then 5UL else 13UL)
                                        mask <- mask ||| 4UL
                                    elif kind = InputKindKeyboard && (mask &&& 2UL) = 0UL then
                                        copyDesc kbdDesc tmpDesc
                                        wr64 (kbdDesc + 56UL) 3UL
                                        mask <- mask ||| 2UL
                        fn <- fn + 1UL
                dev <- dev + 1UL
            bus <- bus + 1UL
        mask

// ---- VirtIO-Input Probe & Init (MMIO + PCIe Fallback for Stage 10) -------------

/// Query a VirtIO-input config selector (`select`, `subsel`), returning the reported config `size`.
let private inputSelectConfig (dev: uint64) (select: uint64) (subsel: uint64) : uint64 =
    let mm = mmioOf (int64 dev)
    mmioWr32 mm 0x100 (int ((subsel <<< 8) ||| (select &&& 0xFFUL)))
    Mem.kFlushFence ()
    let word = uint64 (mmioRd32 mm 0x100) &&& Low32
    (word >>> 16) &&& 0xFFUL

/// Probe and initialize the first VirtIO-MMIO input device (`deviceId = 18`).
/// Sets up event queue 0 in `queuePage` and brings the device to DRIVER_OK.
/// Returns 1UL on success, 0UL if no VirtIO-input device is present or initialization fails.
let probeVirtioInput (dtb: uint64) (bootInfo: uint64) (queuePage: uint64) : uint64 =
    let dev = ArmVirtio.find dtb DtbLimit VirtioDeviceIdInput
    if dev = 0UL then 0UL
    elif not (ArmVirtio.negotiate dev 0UL) then 0UL
    else
        let nameLen = inputSelectConfig dev VirtioInputCfgIdName 0UL
        let evLen = inputSelectConfig dev VirtioInputCfgEvBits EvKey
        let evBits =
            if evLen <> 0UL then ArmVirtio.config32 dev 8UL &&& Low32
            else nameLen
        if not (ArmVirtio.setup dev 0UL queuePage) then
            ArmVirtio.fail dev
            0UL
        elif not (ArmVirtio.start dev) then
            ArmVirtio.fail dev
            0UL
        else
            if bootInfo <> 0UL then
                let info = kptrOf (int64 bootInfo)
                kWr64 info BiVirtioInputBase (int64 dev)
                kWr64 info BiVirtioInputOk 1L
                kWr64 info BiVirtioInputEv (int64 (if evBits <> 0UL then evBits else nameLen))
            1UL

/// Find the Nth VirtIO-MMIO input device matching `wantKind` (`InputKindKeyboard` / `InputKindTablet`).
let findMmioInputByKind (dtb: uint64) (wantKind: uint64) : uint64 =
    let count = ArmPlatform.virtioCount dtb DtbLimit
    let mutable i = 0UL
    let mutable found = 0UL
    while found = 0UL && i < count do
        let dev = ArmPlatform.virtioBase dtb DtbLimit i
        if dev <> 0UL && (dev &&& 3UL) = 0UL then
            let mm = mmioOf (int64 dev)
            if (uint64 (mmioRd32 mm 0x000) &&& Low32) = 0x74726976UL
               && (uint64 (mmioRd32 mm 0x004) &&& Low32) = 2UL
               && (uint64 (mmioRd32 mm 0x008) &&& Low32) = VirtioDeviceIdInput then
                let kind = inputClassify (dev + 0x100UL)
                if kind = wantKind then found <- dev
        i <- i + 1UL
    found

/// Boot stage 10: FDT-driven PCIe ECAM bus scan + VirtIO-input discovery and init.
/// Supports both VirtIO-MMIO input (standard proof mode) and VirtIO-PCI input (desktop mode).
/// Returns `1UL` if PCIe ECAM enumerated at least the host bridge and VirtIO-input initialized cleanly.
[<NoAllocSysV("arm_pcie_input")>]
let pcieAndInputInit (dtb: uint64) (bootInfo: uint64) (queuePage: uint64) : uint64 =
    if dtb = 0UL || bootInfo = 0UL then 0UL
    else
        let info = kptrOf (int64 bootInfo)
        let ecamBase = ArmFdtRanges.pcieEcamBase dtb DtbLimit
        let ecamSize = ArmFdtRanges.pcieEcamSize dtb DtbLimit
        let mmioBase = ArmFdtRanges.pcieMmio32Base dtb DtbLimit
        let mmioSize = ArmFdtRanges.pcieMmio32Size dtb DtbLimit
        kWr64 info BiPcieEcamBase (int64 ecamBase)
        kWr64 info BiPcieEcamSize (int64 ecamSize)
        kWr64 info BiPcieMmioBase (int64 mmioBase)
        kWr64 info BiPcieMmioSize (int64 mmioSize)
        kWr64 info BiPcieCount 0L
        kWr64 info BiPcieDev0Id 0L
        kWr64 info BiPcieVirtioId 0L
        kWr64 info BiVirtioInputBase 0L
        kWr64 info BiVirtioInputOk 0L
        kWr64 info BiVirtioInputEv 0L
        kWr64 info BiPcieGpuFound 0L
        kWr64 info BiPcieKbdFound 0L
        kWr64 info BiPciePtrFound 0L
        let pcieDevs =
            if ecamBase <> 0UL && ecamSize >= 0x100000UL && not (ecamBase >= 0x4000000000UL && ecamBase < 0x4040000000UL) then
                scanBus0 ecamBase ecamSize bootInfo
            else 0UL
        let mutable inputOk = probeVirtioInput dtb bootInfo queuePage
        if inputOk = 0UL && pcieDevs >= 2UL && queuePage <> 0UL then
            // PCIe-only VirtIO-Input (e.g. virtio-keyboard-pci + virtio-tablet-pci on Apple M1 HVF desktop).
            let mask = discoverPcieVirtio dtb (queuePage + 0x4000UL)
            kWr64 info BiPcieGpuFound (int64 (mask &&& 1UL))
            kWr64 info BiPcieKbdFound (int64 ((mask >>> 1) &&& 1UL))
            kWr64 info BiPciePtrFound (int64 ((mask >>> 2) &&& 1UL))
            let kbdDesc = queuePage + 0x4000UL + 64UL
            let ptrDesc = queuePage + 0x4000UL + 128UL
            let targetDesc = if (mask &&& 2UL) <> 0UL then kbdDesc elif (mask &&& 4UL) <> 0UL then ptrDesc else 0UL
            if targetDesc <> 0UL then
                let devCfg = rd64 (targetDesc + 32UL)
                let evBits =
                    let sz = inputCfgSize devCfg VirtioInputCfgEvBits EvKey
                    if sz <> 0UL then uint64 (mmioRd32 (mmioOf (int64 devCfg)) 8) &&& Low32 else 1UL
                kWr64 info BiVirtioInputBase (int64 devCfg)
                kWr64 info BiVirtioInputOk 1L
                kWr64 info BiVirtioInputEv (int64 (if evBits <> 0UL then evBits else 1UL))
                inputOk <- 1UL
        if pcieDevs >= 1UL && inputOk = 1UL then 1UL else 0UL
