module HvVirtioPci

// ============================================================================
// OASIS VirtIO 1.2 PCI Transport Engine (services/virtualization/hv_virtio_pci.fs).
//
// Device-agnostic, capability-based VirtIO 1.2 PCI transport built on HvCaps:
//   - Vendor 0x1AF4, modern Device ID 0x1040 + virtio_dev_id, Revision 1
//   - Full PCI Capability List:
//       * PCI_CAP_ID_MSIX (0x11)
//       * VIRTIO_PCI_CAP_COMMON_CFG (1)
//       * VIRTIO_PCI_CAP_NOTIFY_CFG (2) with notify_off_multiplier = 4
//       * VIRTIO_PCI_CAP_ISR_CFG (3)
//       * VIRTIO_PCI_CAP_DEVICE_CFG (4)
//       * VIRTIO_PCI_CAP_PCI_CFG (5) with working indirect BAR access window
//       * VIRTIO_PCI_CAP_SHARED_MEMORY_CFG (8) with 24-byte cap64 (64-bit
//         offset_lo/offset_hi & length_lo/length_hi) mapped to BAR4/BAR5
//   - MSI-X table + PBA + per-queue/config vector routing strictly through
//     attenuated IrqInjectCap(s), plus INTx ISR fallback when MSI-X disabled
//   - Clean F# DU device handler interface (VirtioDeviceRequest ->
//     VirtioDeviceResponse) driven purely via PciSlotCap, so ANY VirtIO device
//     runs identically inside a VMM or out-of-VMM on a mock PciSlotCap.
//
// Zero global mutable state, zero [<NoAlloc>], zero ambient authority.
// ============================================================================

open MemRegionCap
open HvCaps

#if !HOST_TEST
open Units
open Addr
open HvPci
open HvMsi
#endif

// ============================================================================
// OASIS VirtIO 1.2 PCI Specification Constants
// ============================================================================

[<Literal>]
let VIRTIO_PCI_VENDOR_ID = 0x1AF4

[<Literal>]
let VIRTIO_PCI_MODERN_DEV_BASE = 0x1040

[<Literal>]
let VIRTIO_PCI_REVISION_MODERN = 1

[<Literal>]
let PCI_CAP_ID_VNDR = 0x09

[<Literal>]
let PCI_CAP_ID_MSIX = 0x11

[<Literal>]
let VIRTIO_PCI_CAP_COMMON_CFG = 1

[<Literal>]
let VIRTIO_PCI_CAP_NOTIFY_CFG = 2

[<Literal>]
let VIRTIO_PCI_CAP_ISR_CFG = 3

[<Literal>]
let VIRTIO_PCI_CAP_DEVICE_CFG = 4

[<Literal>]
let VIRTIO_PCI_CAP_PCI_CFG = 5

[<Literal>]
let VIRTIO_PCI_CAP_SHARED_MEMORY_CFG = 8

[<Literal>]
let VIRTIO_MSI_NO_VECTOR = 0xFFFFus

// VirtIO 1.2 device status bits
[<Literal>]
let VIRTIO_STATUS_ACKNOWLEDGE = 1

[<Literal>]
let VIRTIO_STATUS_DRIVER = 2

[<Literal>]
let VIRTIO_STATUS_DRIVER_OK = 4

[<Literal>]
let VIRTIO_STATUS_FEATURES_OK = 8

[<Literal>]
let VIRTIO_STATUS_NEEDS_RESET = 0x40

[<Literal>]
let VIRTIO_STATUS_FAILED = 0x80

// Standard VirtIO 1.2 feature bits
let VIRTIO_F_VERSION_1 = 1UL <<< 32
let VIRTIO_F_ACCESS_PLATFORM = 1UL <<< 33
let VIRTIO_F_RING_RESET = 1UL <<< 40

// Split virtqueue descriptor flags
[<Literal>]
let VRING_DESC_F_NEXT = 1us

[<Literal>]
let VRING_DESC_F_WRITE = 2us

// BAR0 internal layout (64 KiB)
[<Literal>]
let BAR0_SIZE = 0x10000L

[<Literal>]
let BAR0_COMMON_OFFSET = 0x0000

[<Literal>]
let BAR0_COMMON_LENGTH = 0x003C

[<Literal>]
let BAR0_ISR_OFFSET = 0x0040

[<Literal>]
let BAR0_NOTIFY_OFFSET = 0x0100

[<Literal>]
let BAR0_NOTIFY_MULTIPLIER = 4

[<Literal>]
let BAR0_DEVICE_CFG_OFFSET = 0x0200

[<Literal>]
let BAR0_MSIX_TABLE_OFFSET = 0x8000

[<Literal>]
let BAR0_MSIX_PBA_OFFSET = 0x9000

// PCI Config Space capability offsets (4-byte aligned, non-overlapping within 0x40..0xFF)
[<Literal>]
let CAP_OFF_MSIX = 0x40

[<Literal>]
let CAP_OFF_COMMON = 0x50

[<Literal>]
let CAP_OFF_NOTIFY = 0x60

[<Literal>]
let CAP_OFF_ISR = 0x74

[<Literal>]
let CAP_OFF_DEVICE = 0x84

[<Literal>]
let CAP_OFF_PCI_CFG = 0x94

[<Literal>]
let CAP_OFF_SHM_BASE = 0xA8

// ============================================================================
// Device-Agnostic F# DU Handler Interface
// ============================================================================

type VirtqBuffer = {
    Gpa: int64<guestpa>
    Len: uint32
    Writable: bool
}

type VirtqChain = {
    HeadIndex: uint16
    Buffers: VirtqBuffer list
}

type VirtioShmRegionSpec = {
    ShmId: byte
    Offset: int64
    Length: int64
}

type VirtioDeviceRequest =
    | Reset
    | FeaturesNegotiated of uint64
    | ConfigRead of offset: int * size: int
    | ConfigWrite of offset: int * size: int * value: uint64
    | QueueNotify of queueIndex: int * chain: VirtqChain * dma: DmaViewCap * shm: ShmWindowCap option
    | ShmMapRequest of shmId: byte * windowOffset: int64 * region: MemRegionCap
    | ShmUnmapRequest of shmId: byte * windowOffset: int64

type VirtioDeviceResponse =
    | Ack
    | ConfigValue of uint64
    | UsedBytes of uint32
    | ShmMapped of int64<guestpa>
    | DeviceFailed of string

type VirtioDeviceSpec = {
    VirtioDeviceId: int
    PciClassCode: int
    DeviceFeatures: uint64
    QueueSizes: int[]
    ConfigSpaceSize: int
    ShmRegions: VirtioShmRegionSpec[]
    Handle: VirtioDeviceRequest -> VirtioDeviceResponse
}

// ============================================================================
// Internal Queue & MSI-X State
// ============================================================================

type VirtqState = {
    Index: int
    MaxSize: int
    mutable Size: int
    mutable Enabled: bool
    mutable MsixVector: uint16
    mutable DescGpa: uint64
    mutable DriverGpa: uint64
    mutable DeviceGpa: uint64
    mutable LastAvailIdx: uint16
    mutable UsedIdx: uint16
}

type MsixEntry = {
    mutable MsgTarget: uint64
    mutable MsgData: uint32
    mutable VectorCtrl: uint32 // bit 0 = masked (1 after reset)
}

type VirtioPciTransport = {
    Spec: VirtioDeviceSpec
    SlotCap: PciSlotCap
    VectorIrqs: IrqInjectCap[] // per MSI-X vector; falls back to SlotCap.Irq if empty
    ConfigSpace: byte[]        // 256-byte PCI configuration space
    Bar0Default: int64
    Bar4Default: int64
    Bar4Size: int64
    mutable Bar0Base: int64
    mutable Bar4Base: int64
    mutable Bar0Sizing: bool
    mutable Bar4SizingLo: bool
    mutable Bar4SizingHi: bool
    mutable Command: uint16
    mutable Status: uint16
    mutable DeviceFeatureSelect: uint32
    mutable DriverFeatureSelect: uint32
    mutable DriverFeatures: uint64
    mutable DeviceStatus: byte
    mutable ConfigGeneration: byte
    mutable ConfigMsixVector: uint16
    mutable QueueSelect: uint16
    mutable IsrStatus: byte
    mutable IntxAsserted: bool
    mutable MsixEnabled: bool
    mutable MsixFunctionMask: bool
    mutable MsixPba: uint64
    MsixTable: MsixEntry[]
    Queues: VirtqState[]
    // VIRTIO_PCI_CAP_PCI_CFG (5) indirect window state
    mutable PciCfgBar: byte
    mutable PciCfgOffset: uint32
    mutable PciCfgLength: uint32
    mutable TotalIrqsDelivered: int
    mutable TotalChainsProcessed: int
}

// ============================================================================
// Byte / Config Space Helpers
// ============================================================================

let private cfgRd8 (cfg: byte[]) (off: int) : uint64 =
    if off >= 0 && off < cfg.Length then uint64 cfg.[off] else 0xFFUL

let private cfgWr8 (cfg: byte[]) (off: int) (v: byte) =
    if off >= 0 && off < cfg.Length then cfg.[off] <- v

let private cfgRd16 (cfg: byte[]) (off: int) : uint64 =
    cfgRd8 cfg off ||| (cfgRd8 cfg (off + 1) <<< 8)

let private cfgRd32 (cfg: byte[]) (off: int) : uint64 =
    cfgRd8 cfg off
    ||| (cfgRd8 cfg (off + 1) <<< 8)
    ||| (cfgRd8 cfg (off + 2) <<< 16)
    ||| (cfgRd8 cfg (off + 3) <<< 24)

let private cfgWr16 (cfg: byte[]) (off: int) (v: uint16) =
    cfgWr8 cfg off (byte (v &&& 0xFFus))
    cfgWr8 cfg (off + 1) (byte ((v >>> 8) &&& 0xFFus))

let private cfgWr32 (cfg: byte[]) (off: int) (v: uint32) =
    cfgWr8 cfg off (byte (v &&& 0xFFu))
    cfgWr8 cfg (off + 1) (byte ((v >>> 8) &&& 0xFFu))
    cfgWr8 cfg (off + 2) (byte ((v >>> 16) &&& 0xFFu))
    cfgWr8 cfg (off + 3) (byte ((v >>> 24) &&& 0xFFu))

let private sizeMask64 (size: int) : uint64 =
    if size = 1 then 0xFFUL
    elif size = 2 then 0xFFFFUL
    elif size = 4 then 0xFFFFFFFFUL
    else 0xFFFFFFFFFFFFFFFFUL

let private nextPow2 (v: int64) : int64 =
    let mutable p = 4096L
    while p < v && p < (1L <<< 60) do p <- p * 2L
    p

// ============================================================================
// Construction & PCI Capability List Initialization
// ============================================================================

let private writeVirtioCap (cfg: byte[]) (off: int) (nextPtr: byte) (capLen: byte) (cfgType: byte) (bar: byte) (shmId: byte) (regionOff: uint32) (regionLen: uint32) =
    cfgWr8 cfg off (byte PCI_CAP_ID_VNDR)
    cfgWr8 cfg (off + 1) nextPtr
    cfgWr8 cfg (off + 2) capLen
    cfgWr8 cfg (off + 3) cfgType
    cfgWr8 cfg (off + 4) bar
    cfgWr8 cfg (off + 5) shmId
    cfgWr8 cfg (off + 6) 0uy
    cfgWr8 cfg (off + 7) 0uy
    cfgWr32 cfg (off + 8) regionOff
    cfgWr32 cfg (off + 12) regionLen

let private resetQueues (queues: VirtqState[]) =
    let mutable i = 0
    while i < queues.Length do
        let q = queues.[i]
        q.Size <- q.MaxSize
        q.Enabled <- false
        q.MsixVector <- VIRTIO_MSI_NO_VECTOR
        q.DescGpa <- 0UL
        q.DriverGpa <- 0UL
        q.DeviceGpa <- 0UL
        q.LastAvailIdx <- 0us
        q.UsedIdx <- 0us
        i <- i + 1

let private resetMsixTable (table: MsixEntry[]) =
    let mutable i = 0
    while i < table.Length do
        table.[i].MsgTarget <- 0UL
        table.[i].MsgData <- 0u
        table.[i].VectorCtrl <- 1u // masked on reset
        i <- i + 1

/// Create a VirtIO 1.2 PCI transport instance wired strictly to `slotCap` and
/// optional per-vector `IrqInjectCap`s (one per MSI-X vector: config + queues).
let createTransport
    (spec: VirtioDeviceSpec)
    (slotCap: PciSlotCap)
    (vectorIrqs: IrqInjectCap[])
    (bar0Default: int64)
    : HvCapResult<VirtioPciTransport> =
    if not (pciSlotIsLive slotCap) then Err Revoked
    elif spec.VirtioDeviceId <= 0 || spec.VirtioDeviceId > 0x3F || spec.QueueSizes.Length = 0 || spec.QueueSizes.Length > 32 then
        Err InvalidArg
    elif spec.ShmRegions.Length > 3 then
        Err InvalidArg
    else
        let nq = spec.QueueSizes.Length
        let msixCount = nq + 1 // vector 0 for config, vectors 1..nq for queues (or any guest mapping)
        let cfg = Array.zeroCreate<byte> 256
        let devId = VIRTIO_PCI_MODERN_DEV_BASE + spec.VirtioDeviceId
        // Standard Type 0 PCI header
        cfgWr16 cfg 0x00 (uint16 VIRTIO_PCI_VENDOR_ID)
        cfgWr16 cfg 0x02 (uint16 devId)
        cfgWr16 cfg 0x04 0us                                // Command
        cfgWr16 cfg 0x06 0x0010us                           // Status: Capabilities List
        cfgWr8 cfg 0x08 (byte VIRTIO_PCI_REVISION_MODERN)   // Revision ID = 1 (VirtIO 1.2 modern)
        cfgWr8 cfg 0x09 (byte (spec.PciClassCode &&& 0xFF))
        cfgWr8 cfg 0x0A (byte ((spec.PciClassCode >>> 8) &&& 0xFF))
        cfgWr8 cfg 0x0B (byte ((spec.PciClassCode >>> 16) &&& 0xFF))
        cfgWr8 cfg 0x0E 0uy                                 // Header Type 0
        // BAR0: 32-bit MMIO (64 KiB)
        cfgWr32 cfg 0x10 (uint32 (bar0Default &&& 0xFFFF0000L))
        // BAR4/BAR5: optional 64-bit prefetchable SHM BAR
        let shmBarBase, shmBarSize =
            match slotCap.ShmWindow with
            | Some win -> int64 win.BaseGpa, nextPow2 (int64 win.MaxBytes)
            | None ->
                if spec.ShmRegions.Length > 0 then
                    let mutable maxEnd = 4096L
                    let mutable i = 0
                    while i < spec.ShmRegions.Length do
                        let e = spec.ShmRegions.[i].Offset + spec.ShmRegions.[i].Length
                        if e > maxEnd then maxEnd <- e
                        i <- i + 1
                    0x200000000L, nextPow2 maxEnd
                else 0L, 0L
        if shmBarSize > 0L then
            cfgWr32 cfg 0x20 (uint32 ((shmBarBase &&& 0xFFFFFFFFL) ||| 0x0CL)) // 64-bit prefetchable
            cfgWr32 cfg 0x24 (uint32 ((shmBarBase >>> 32) &&& 0xFFFFFFFFL))
        // Subsystem Vendor / Device ID
        cfgWr16 cfg 0x2C (uint16 VIRTIO_PCI_VENDOR_ID)
        cfgWr16 cfg 0x2E (uint16 (0x40 + spec.VirtioDeviceId))
        // Capabilities Pointer
        cfgWr8 cfg 0x34 (byte CAP_OFF_MSIX)
        // Interrupt Line & Pin (INTA#)
        cfgWr8 cfg 0x3C (byte (slotCap.Irq.Vector &&& 0xFF))
        cfgWr8 cfg 0x3D 1uy

        // 1. MSI-X Capability (0x11, 12 bytes) at CAP_OFF_MSIX
        cfgWr8 cfg CAP_OFF_MSIX (byte PCI_CAP_ID_MSIX)
        cfgWr8 cfg (CAP_OFF_MSIX + 1) (byte CAP_OFF_COMMON)
        cfgWr16 cfg (CAP_OFF_MSIX + 2) (uint16 (msixCount - 1)) // Table Size = N - 1, disabled
        cfgWr32 cfg (CAP_OFF_MSIX + 4) (uint32 BAR0_MSIX_TABLE_OFFSET) // BIR 0
        cfgWr32 cfg (CAP_OFF_MSIX + 8) (uint32 BAR0_MSIX_PBA_OFFSET)   // BIR 0

        // 2. VIRTIO_PCI_CAP_COMMON_CFG (1, 16 bytes) at CAP_OFF_COMMON
        writeVirtioCap cfg CAP_OFF_COMMON (byte CAP_OFF_NOTIFY) 16uy (byte VIRTIO_PCI_CAP_COMMON_CFG) 0uy 0uy
            (uint32 BAR0_COMMON_OFFSET) (uint32 BAR0_COMMON_LENGTH)

        // 3. VIRTIO_PCI_CAP_NOTIFY_CFG (2, 20 bytes) at CAP_OFF_NOTIFY
        writeVirtioCap cfg CAP_OFF_NOTIFY (byte CAP_OFF_ISR) 20uy (byte VIRTIO_PCI_CAP_NOTIFY_CFG) 0uy 0uy
            (uint32 BAR0_NOTIFY_OFFSET) (uint32 (nq * BAR0_NOTIFY_MULTIPLIER))
        cfgWr32 cfg (CAP_OFF_NOTIFY + 16) (uint32 BAR0_NOTIFY_MULTIPLIER)

        // 4. VIRTIO_PCI_CAP_ISR_CFG (3, 16 bytes) at CAP_OFF_ISR
        writeVirtioCap cfg CAP_OFF_ISR (byte CAP_OFF_DEVICE) 16uy (byte VIRTIO_PCI_CAP_ISR_CFG) 0uy 0uy
            (uint32 BAR0_ISR_OFFSET) 4u

        // 5. VIRTIO_PCI_CAP_DEVICE_CFG (4, 16 bytes) at CAP_OFF_DEVICE
        let devCfgLen = if spec.ConfigSpaceSize > 0 then uint32 spec.ConfigSpaceSize else 4u
        writeVirtioCap cfg CAP_OFF_DEVICE (byte CAP_OFF_PCI_CFG) 16uy (byte VIRTIO_PCI_CAP_DEVICE_CFG) 0uy 0uy
            (uint32 BAR0_DEVICE_CFG_OFFSET) devCfgLen

        // 6. VIRTIO_PCI_CAP_PCI_CFG (5, 20 bytes) at CAP_OFF_PCI_CFG
        let firstShmNext = if spec.ShmRegions.Length > 0 then byte CAP_OFF_SHM_BASE else 0uy
        writeVirtioCap cfg CAP_OFF_PCI_CFG firstShmNext 20uy (byte VIRTIO_PCI_CAP_PCI_CFG) 0uy 0uy 0u 0u
        cfgWr32 cfg (CAP_OFF_PCI_CFG + 16) 0u

        // 7. VIRTIO_PCI_CAP_SHARED_MEMORY_CFG (8, 24-byte cap64) per SHM region
        let mutable sIdx = 0
        while sIdx < spec.ShmRegions.Length do
            let r = spec.ShmRegions.[sIdx]
            let capOff = CAP_OFF_SHM_BASE + sIdx * 24
            let nextOff = if sIdx + 1 < spec.ShmRegions.Length then byte (capOff + 24) else 0uy
            let offLo = uint32 (r.Offset &&& 0xFFFFFFFFL)
            let offHi = uint32 ((r.Offset >>> 32) &&& 0xFFFFFFFFL)
            let lenLo = uint32 (r.Length &&& 0xFFFFFFFFL)
            let lenHi = uint32 ((r.Length >>> 32) &&& 0xFFFFFFFFL)
            writeVirtioCap cfg capOff nextOff 24uy (byte VIRTIO_PCI_CAP_SHARED_MEMORY_CFG) 4uy r.ShmId offLo lenLo
            cfgWr32 cfg (capOff + 16) offHi
            cfgWr32 cfg (capOff + 20) lenHi
            sIdx <- sIdx + 1

        let queues = Array.init nq (fun i ->
            { Index = i
              MaxSize = spec.QueueSizes.[i]
              Size = spec.QueueSizes.[i]
              Enabled = false
              MsixVector = VIRTIO_MSI_NO_VECTOR
              DescGpa = 0UL
              DriverGpa = 0UL
              DeviceGpa = 0UL
              LastAvailIdx = 0us
              UsedIdx = 0us })

        let msixTable = Array.init msixCount (fun _ -> { MsgTarget = 0UL; MsgData = 0u; VectorCtrl = 1u })

        Ok {
            Spec = spec
            SlotCap = slotCap
            VectorIrqs = vectorIrqs
            ConfigSpace = cfg
            Bar0Default = bar0Default &&& 0xFFFF0000L
            Bar4Default = shmBarBase
            Bar4Size = shmBarSize
            Bar0Base = bar0Default &&& 0xFFFF0000L
            Bar4Base = shmBarBase
            Bar0Sizing = false
            Bar4SizingLo = false
            Bar4SizingHi = false
            Command = 0us
            Status = 0x0010us
            DeviceFeatureSelect = 0u
            DriverFeatureSelect = 0u
            DriverFeatures = 0UL
            DeviceStatus = 0uy
            ConfigGeneration = 0uy
            ConfigMsixVector = VIRTIO_MSI_NO_VECTOR
            QueueSelect = 0us
            IsrStatus = 0uy
            IntxAsserted = false
            MsixEnabled = false
            MsixFunctionMask = false
            MsixPba = 0UL
            MsixTable = msixTable
            Queues = queues
            PciCfgBar = 0uy
            PciCfgOffset = 0u
            PciCfgLength = 0u
            TotalIrqsDelivered = 0
            TotalChainsProcessed = 0
        }

// ============================================================================
// Interrupt Delivery (MSI-X with PBA masking + INTx ISR fallback)
// ============================================================================

let private deliverMsixVector (t: VirtioPciTransport) (vecIndex: int) : unit =
    if pciSlotIsLive t.SlotCap && vecIndex >= 0 && vecIndex < t.MsixTable.Length then
        let entry = t.MsixTable.[vecIndex]
        if t.MsixFunctionMask || (entry.VectorCtrl &&& 1u) <> 0u then
            t.MsixPba <- t.MsixPba ||| (1UL <<< vecIndex)
        else
            let irqCap =
                if vecIndex < t.VectorIrqs.Length then t.VectorIrqs.[vecIndex]
                else t.SlotCap.Irq
            match irqRaise irqCap with
            | Ok () -> t.TotalIrqsDelivered <- t.TotalIrqsDelivered + 1
            | Err _ -> ()

let private flushMsixPending (t: VirtioPciTransport) : unit =
    if t.MsixEnabled && not t.MsixFunctionMask && t.MsixPba <> 0UL && pciSlotIsLive t.SlotCap then
        let mutable i = 0
        while i < t.MsixTable.Length do
            let bit = 1UL <<< i
            if (t.MsixPba &&& bit) <> 0UL && (t.MsixTable.[i].VectorCtrl &&& 1u) = 0u then
                t.MsixPba <- t.MsixPba &&& ~~~bit
                deliverMsixVector t i
            i <- i + 1

let private signalQueueInterrupt (t: VirtioPciTransport) (qIdx: int) : unit =
    if pciSlotIsLive t.SlotCap then
        if t.MsixEnabled then
            let vec = t.Queues.[qIdx].MsixVector
            if vec <> VIRTIO_MSI_NO_VECTOR && int vec < t.MsixTable.Length then
                deliverMsixVector t (int vec)
        else
            t.IsrStatus <- t.IsrStatus ||| 1uy
            if (t.Command &&& 0x0400us) = 0us then
                t.IntxAsserted <- true
                t.Status <- t.Status ||| 0x0008us
                match irqRaise t.SlotCap.Irq with
                | Ok () -> t.TotalIrqsDelivered <- t.TotalIrqsDelivered + 1
                | Err _ -> ()

let signalConfigChange (t: VirtioPciTransport) : unit =
    if pciSlotIsLive t.SlotCap then
        t.ConfigGeneration <- t.ConfigGeneration + 1uy
        if t.MsixEnabled then
            let vec = t.ConfigMsixVector
            if vec <> VIRTIO_MSI_NO_VECTOR && int vec < t.MsixTable.Length then
                deliverMsixVector t (int vec)
        else
            t.IsrStatus <- t.IsrStatus ||| 2uy
            if (t.Command &&& 0x0400us) = 0us then
                t.IntxAsserted <- true
                t.Status <- t.Status ||| 0x0008us
                match irqRaise t.SlotCap.Irq with
                | Ok () -> t.TotalIrqsDelivered <- t.TotalIrqsDelivered + 1
                | Err _ -> ()

// ============================================================================
// Device Reset & Feature Negotiation State Machine
// ============================================================================

let resetDevice (t: VirtioPciTransport) : unit =
    t.DeviceFeatureSelect <- 0u
    t.DriverFeatureSelect <- 0u
    t.DriverFeatures <- 0UL
    t.DeviceStatus <- 0uy
    t.ConfigMsixVector <- VIRTIO_MSI_NO_VECTOR
    t.QueueSelect <- 0us
    t.IsrStatus <- 0uy
    t.IntxAsserted <- false
    t.Status <- t.Status &&& ~~~0x0008us
    t.MsixPba <- 0UL
    resetQueues t.Queues
    t.Spec.Handle Reset |> ignore

let private isOperational (t: VirtioPciTransport) : bool =
    let st = int t.DeviceStatus
    (st &&& (VIRTIO_STATUS_DRIVER_OK ||| VIRTIO_STATUS_FAILED)) = VIRTIO_STATUS_DRIVER_OK &&
    pciSlotIsLive t.SlotCap

let private writeDeviceStatus (t: VirtioPciTransport) (value: byte) : unit =
    if value = 0uy then resetDevice t
    else
        let old = int t.DeviceStatus
        let offered = t.Spec.DeviceFeatures ||| VIRTIO_F_VERSION_1 ||| VIRTIO_F_RING_RESET
        let required = VIRTIO_F_VERSION_1 ||| (t.Spec.DeviceFeatures &&& VIRTIO_F_ACCESS_PLATFORM)
        let mutable next = old ||| (int value &&& 0x8F)
        if (old &&& VIRTIO_STATUS_FEATURES_OK) = 0 && (next &&& VIRTIO_STATUS_FEATURES_OK) <> 0 then
            let validOrder = (next &&& (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER)) = (VIRTIO_STATUS_ACKNOWLEDGE ||| VIRTIO_STATUS_DRIVER)
            let subsetOk = (t.DriverFeatures &&& ~~~offered) = 0UL
            let reqOk = (t.DriverFeatures &&& required) = required
            if not (validOrder && subsetOk && reqOk) then
                next <- next &&& ~~~VIRTIO_STATUS_FEATURES_OK
            else
                match t.Spec.Handle (FeaturesNegotiated t.DriverFeatures) with
                | DeviceFailed _ -> next <- (next &&& ~~~VIRTIO_STATUS_FEATURES_OK) ||| VIRTIO_STATUS_FAILED
                | _ -> ()
        if (next &&& VIRTIO_STATUS_FEATURES_OK) = 0 then
            next <- next &&& ~~~VIRTIO_STATUS_DRIVER_OK
        t.DeviceStatus <- byte next

// ============================================================================
// Split Virtqueue Engine (strictly over PciSlotCap.DmaView!)
// ============================================================================

let private readDescriptorChain (dma: DmaViewCap) (q: VirtqState) (headIdx: uint16) : HvCapResult<VirtqChain> =
    let mutable cur = headIdx
    let mutable steps = 0
    let mutable more = true
    let mutable err : HvCapError option = None
    let acc = ResizeArray<VirtqBuffer>()
    while more && err.IsNone do
        if int cur >= q.Size || steps >= q.Size then
            err <- Some OutOfBounds
        else
            let descGpa = guestPA (int64 q.DescGpa + int64 cur * 16L)
            match dmaReadU64 dma descGpa,
                  dmaReadU32 dma (guestPA (int64 descGpa + 8L)),
                  dmaReadU16 dma (guestPA (int64 descGpa + 12L)),
                  dmaReadU16 dma (guestPA (int64 descGpa + 14L)) with
            | Ok bufGpa, Ok bufLen, Ok flags, Ok nextIdx ->
                acc.Add {
                    Gpa = guestPA (int64 bufGpa)
                    Len = bufLen
                    Writable = (flags &&& VRING_DESC_F_WRITE) <> 0us
                }
                steps <- steps + 1
                if (flags &&& VRING_DESC_F_NEXT) <> 0us then cur <- nextIdx
                else more <- false
            | Err e, _, _, _ | _, Err e, _, _ | _, _, Err e, _ | _, _, _, Err e ->
                err <- Some e
    match err with
    | Some e -> Err e
    | None ->
        let mutable bufs = []
        let mutable i = acc.Count - 1
        while i >= 0 do
            bufs <- acc.[i] :: bufs
            i <- i - 1
        Ok { HeadIndex = headIdx; Buffers = bufs }

let private pushUsedEntry (dma: DmaViewCap) (q: VirtqState) (headIdx: uint16) (writtenLen: uint32) : HvCapResult<unit> =
    let slot = int q.UsedIdx &&& (q.Size - 1)
    let elemGpa = guestPA (int64 q.DeviceGpa + 4L + int64 slot * 8L)
    match dmaWriteU32 dma elemGpa (uint32 headIdx) with
    | Err e -> Err e
    | Ok () ->
        match dmaWriteU32 dma (guestPA (int64 elemGpa + 4L)) writtenLen with
        | Err e -> Err e
        | Ok () ->
            q.UsedIdx <- q.UsedIdx + 1us
            dmaWriteU16 dma (guestPA (int64 q.DeviceGpa + 2L)) q.UsedIdx

/// Process all newly available descriptor chains on queue `qIdx`.
/// Strictly checks PciSlotCap liveness, Bus Master enable (PCI Command bit 2),
/// and DRIVER_OK status. Fails closed with zero DMA/IRQ on revocation.
let processQueue (t: VirtioPciTransport) (qIdx: int) : HvCapResult<int> =
    if not (pciSlotIsLive t.SlotCap) then Err Revoked
    elif not (isOperational t) then Err Denied
    elif (t.Command &&& 0x0004us) = 0us then Err Denied // Bus Master disabled
    elif qIdx < 0 || qIdx >= t.Queues.Length then Err OutOfBounds
    else
        let q = t.Queues.[qIdx]
        if not q.Enabled || q.Size <= 0 then Err Denied
        else
            let dma = t.SlotCap.DmaView
            match dmaReadU16 dma (guestPA (int64 q.DriverGpa + 2L)) with
            | Err e -> Err e
            | Ok availIdx ->
                let mutable processed = 0
                let mutable failedErr : HvCapError option = None
                while q.LastAvailIdx <> availIdx && processed < q.Size && failedErr.IsNone do
                    if not (pciSlotIsLive t.SlotCap) then
                        failedErr <- Some Revoked
                    else
                        let ringSlot = int q.LastAvailIdx &&& (q.Size - 1)
                        let entryGpa = guestPA (int64 q.DriverGpa + 4L + int64 ringSlot * 2L)
                        match dmaReadU16 dma entryGpa with
                        | Err e -> failedErr <- Some e
                        | Ok headIdx ->
                            q.LastAvailIdx <- q.LastAvailIdx + 1us
                            match readDescriptorChain dma q headIdx with
                            | Err e -> failedErr <- Some e
                            | Ok chain ->
                                match t.Spec.Handle (QueueNotify (qIdx, chain, dma, t.SlotCap.ShmWindow)) with
                                | UsedBytes written ->
                                    match pushUsedEntry dma q headIdx written with
                                    | Ok () ->
                                        processed <- processed + 1
                                        t.TotalChainsProcessed <- t.TotalChainsProcessed + 1
                                    | Err e -> failedErr <- Some e
                                | Ack ->
                                    match pushUsedEntry dma q headIdx 0u with
                                    | Ok () ->
                                        processed <- processed + 1
                                        t.TotalChainsProcessed <- t.TotalChainsProcessed + 1
                                    | Err e -> failedErr <- Some e
                                | DeviceFailed _ ->
                                    t.DeviceStatus <- t.DeviceStatus ||| byte VIRTIO_STATUS_NEEDS_RESET
                                    failedErr <- Some Revoked
                                | _ ->
                                    failedErr <- Some InvalidArg
                if processed > 0 && pciSlotIsLive t.SlotCap then
                    signalQueueInterrupt t qIdx
                match failedErr with
                | Some e -> Err e
                | None -> Ok processed

/// Request an SHM mapping through the transport's device handler (which in turn
/// maps strictly inside PciSlotCap.ShmWindow).
let requestShmMap (t: VirtioPciTransport) (shmId: byte) (windowOffset: int64) (region: MemRegionCap) : HvCapResult<int64<guestpa>> =
    if not (pciSlotIsLive t.SlotCap) then Err Revoked
    else
        match t.Spec.Handle (ShmMapRequest (shmId, windowOffset, region)) with
        | ShmMapped gpa -> Ok gpa
        | DeviceFailed _ -> Err Denied
        | _ -> Err InvalidArg

let requestShmUnmap (t: VirtioPciTransport) (shmId: byte) (windowOffset: int64) : HvCapResult<unit> =
    if not (pciSlotIsLive t.SlotCap) then Err Revoked
    else
        match t.Spec.Handle (ShmUnmapRequest (shmId, windowOffset)) with
        | Ack -> Ok ()
        | DeviceFailed _ -> Err Denied
        | _ -> Err InvalidArg

// ============================================================================
// BAR0 MMIO Read/Write (Common CFG, ISR, Notify, Device CFG, MSI-X Table & PBA)
// ============================================================================

let bar0Read (t: VirtioPciTransport) (off: int) (size: int) : uint64 =
    if not (pciSlotIsLive t.SlotCap) then sizeMask64 size
    elif size <> 1 && size <> 2 && size <> 4 && size <> 8 then sizeMask64 size
    elif off < 0 || int64 (off + size) > BAR0_SIZE then sizeMask64 size
    // 1. Common Configuration [0x0000..0x003C)
    elif off < BAR0_COMMON_LENGTH then
        let offered = t.Spec.DeviceFeatures ||| VIRTIO_F_VERSION_1 ||| VIRTIO_F_RING_RESET
        if off = 0x00 && size = 4 then uint64 t.DeviceFeatureSelect
        elif off = 0x04 && size = 4 then
            if t.DeviceFeatureSelect = 0u then offered &&& 0xFFFFFFFFUL
            elif t.DeviceFeatureSelect = 1u then (offered >>> 32) &&& 0xFFFFFFFFUL
            else 0UL
        elif off = 0x08 && size = 4 then uint64 t.DriverFeatureSelect
        elif off = 0x0C && size = 4 then
            if t.DriverFeatureSelect = 0u then t.DriverFeatures &&& 0xFFFFFFFFUL
            elif t.DriverFeatureSelect = 1u then (t.DriverFeatures >>> 32) &&& 0xFFFFFFFFUL
            else 0UL
        elif off = 0x10 && size = 2 then uint64 t.ConfigMsixVector
        elif off = 0x12 && size = 2 then uint64 t.Queues.Length
        elif off = 0x14 && size = 1 then uint64 t.DeviceStatus
        elif off = 0x15 && size = 1 then uint64 t.ConfigGeneration
        elif off = 0x16 && size = 2 then uint64 t.QueueSelect
        elif int t.QueueSelect < t.Queues.Length then
            let q = t.Queues.[int t.QueueSelect]
            if off = 0x18 && size = 2 then uint64 q.Size
            elif off = 0x1A && size = 2 then uint64 q.MsixVector
            elif off = 0x1C && size = 2 then (if q.Enabled then 1UL else 0UL)
            elif off = 0x1E && size = 2 then uint64 q.Index
            elif off = 0x20 && size = 8 then q.DescGpa
            elif off = 0x20 && size = 4 then q.DescGpa &&& 0xFFFFFFFFUL
            elif off = 0x24 && size = 4 then (q.DescGpa >>> 32) &&& 0xFFFFFFFFUL
            elif off = 0x28 && size = 8 then q.DriverGpa
            elif off = 0x28 && size = 4 then q.DriverGpa &&& 0xFFFFFFFFUL
            elif off = 0x2C && size = 4 then (q.DriverGpa >>> 32) &&& 0xFFFFFFFFUL
            elif off = 0x30 && size = 8 then q.DeviceGpa
            elif off = 0x30 && size = 4 then q.DeviceGpa &&& 0xFFFFFFFFUL
            elif off = 0x34 && size = 4 then (q.DeviceGpa >>> 32) &&& 0xFFFFFFFFUL
            elif off = 0x38 && size = 2 then uint64 q.Index
            elif off = 0x3A && size = 2 then 0UL // queue_reset reads 0 when done
            else 0UL
        elif off = 0x1A && size = 2 then uint64 VIRTIO_MSI_NO_VECTOR
        else 0UL
    // 2. ISR Status [0x0040..0x0044) — clear-on-read!
    elif off = BAR0_ISR_OFFSET && (size = 1 || size = 4) then
        let v = uint64 t.IsrStatus
        t.IsrStatus <- 0uy
        t.IntxAsserted <- false
        t.Status <- t.Status &&& ~~~0x0008us
        v
    // 3. Device-specific Config Space [0x0200..0x0200 + ConfigSpaceSize)
    elif off >= BAR0_DEVICE_CFG_OFFSET && off + size <= BAR0_DEVICE_CFG_OFFSET + t.Spec.ConfigSpaceSize then
        match t.Spec.Handle (ConfigRead (off - BAR0_DEVICE_CFG_OFFSET, size)) with
        | ConfigValue v -> v &&& sizeMask64 size
        | _ -> 0UL
    // 4. MSI-X Table [0x8000..0x8000 + N * 16)
    elif off >= BAR0_MSIX_TABLE_OFFSET && off + size <= BAR0_MSIX_TABLE_OFFSET + t.MsixTable.Length * 16 then
        let rel = off - BAR0_MSIX_TABLE_OFFSET
        let idx = rel / 16
        let field = rel % 16
        let e = t.MsixTable.[idx]
        if field = 0 && size = 4 then uint64 (uint32 (e.MsgTarget &&& 0xFFFFFFFFUL))
        elif field = 4 && size = 4 then uint64 (uint32 ((e.MsgTarget >>> 32) &&& 0xFFFFFFFFUL))
        elif field = 0 && size = 8 then e.MsgTarget
        elif field = 8 && size = 4 then uint64 e.MsgData
        elif field = 12 && size = 4 then uint64 e.VectorCtrl
        else 0UL
    // 5. MSI-X PBA [0x9000..0x9008)
    elif off >= BAR0_MSIX_PBA_OFFSET && off + size <= BAR0_MSIX_PBA_OFFSET + 8 then
        let shift = (off - BAR0_MSIX_PBA_OFFSET) * 8
        (t.MsixPba >>> shift) &&& sizeMask64 size
    else sizeMask64 size

let bar0Write (t: VirtioPciTransport) (off: int) (size: int) (value: uint64) : unit =
    if not (pciSlotIsLive t.SlotCap) then ()
    elif size <> 1 && size <> 2 && size <> 4 && size <> 8 then ()
    elif off < 0 || int64 (off + size) > BAR0_SIZE then ()
    // 1. Common Configuration
    elif off < BAR0_COMMON_LENGTH then
        if off = 0x00 && size = 4 then t.DeviceFeatureSelect <- uint32 value
        elif off = 0x08 && size = 4 then t.DriverFeatureSelect <- uint32 value
        elif off = 0x0C && size = 4 then
            if (int t.DeviceStatus &&& VIRTIO_STATUS_FEATURES_OK) = 0 then
                let w = value &&& 0xFFFFFFFFUL
                if t.DriverFeatureSelect = 0u then
                    t.DriverFeatures <- (t.DriverFeatures &&& 0xFFFFFFFF00000000UL) ||| w
                elif t.DriverFeatureSelect = 1u then
                    t.DriverFeatures <- (t.DriverFeatures &&& 0xFFFFFFFFUL) ||| (w <<< 32)
        elif off = 0x10 && size = 2 then
            let v = uint16 (value &&& 0xFFFFUL)
            t.ConfigMsixVector <- if int v < t.MsixTable.Length then v else VIRTIO_MSI_NO_VECTOR
        elif off = 0x14 && size = 1 then
            writeDeviceStatus t (byte (value &&& 0xFFUL))
        elif off = 0x16 && size = 2 then
            t.QueueSelect <- uint16 (value &&& 0xFFFFUL)
        elif int t.QueueSelect < t.Queues.Length then
            let q = t.Queues.[int t.QueueSelect]
            if off = 0x1A && size = 2 then
                let v = uint16 (value &&& 0xFFFFUL)
                q.MsixVector <- if int v < t.MsixTable.Length then v else VIRTIO_MSI_NO_VECTOR
            elif off = 0x3A && size = 2 && (value &&& 0xFFFFUL) = 1UL then
                if (t.DriverFeatures &&& VIRTIO_F_RING_RESET) <> 0UL then
                    q.Enabled <- false
                    q.Size <- q.MaxSize
                    q.MsixVector <- VIRTIO_MSI_NO_VECTOR
                    q.DescGpa <- 0UL
                    q.DriverGpa <- 0UL
                    q.DeviceGpa <- 0UL
                    q.LastAvailIdx <- 0us
                    q.UsedIdx <- 0us
            elif not q.Enabled then
                if off = 0x18 && size = 2 then
                    let n = int (value &&& 0xFFFFUL)
                    if n > 0 && n <= q.MaxSize && (n &&& (n - 1)) = 0 then q.Size <- n
                elif off = 0x1C && size = 2 && (value &&& 0xFFFFUL) = 1UL then
                    q.Enabled <- true
                elif off = 0x20 && size = 8 then q.DescGpa <- value
                elif off = 0x20 && size = 4 then q.DescGpa <- (q.DescGpa &&& 0xFFFFFFFF00000000UL) ||| (value &&& 0xFFFFFFFFUL)
                elif off = 0x24 && size = 4 then q.DescGpa <- (q.DescGpa &&& 0xFFFFFFFFUL) ||| ((value &&& 0xFFFFFFFFUL) <<< 32)
                elif off = 0x28 && size = 8 then q.DriverGpa <- value
                elif off = 0x28 && size = 4 then q.DriverGpa <- (q.DriverGpa &&& 0xFFFFFFFF00000000UL) ||| (value &&& 0xFFFFFFFFUL)
                elif off = 0x2C && size = 4 then q.DriverGpa <- (q.DriverGpa &&& 0xFFFFFFFFUL) ||| ((value &&& 0xFFFFFFFFUL) <<< 32)
                elif off = 0x30 && size = 8 then q.DeviceGpa <- value
                elif off = 0x30 && size = 4 then q.DeviceGpa <- (q.DeviceGpa &&& 0xFFFFFFFF00000000UL) ||| (value &&& 0xFFFFFFFFUL)
                elif off = 0x34 && size = 4 then q.DeviceGpa <- (q.DeviceGpa &&& 0xFFFFFFFFUL) ||| ((value &&& 0xFFFFFFFFUL) <<< 32)
    // 2. Queue Notify Doorbell [0x0100..0x0200)
    elif off >= BAR0_NOTIFY_OFFSET && off < BAR0_DEVICE_CFG_OFFSET && (size = 2 || size = 4) then
        let rel = off - BAR0_NOTIFY_OFFSET
        let qIdx = rel / BAR0_NOTIFY_MULTIPLIER
        if rel % BAR0_NOTIFY_MULTIPLIER = 0 && qIdx >= 0 && qIdx < t.Queues.Length && int (value &&& 0xFFFFUL) = qIdx then
            processQueue t qIdx |> ignore
    // 3. Device-specific Config Space
    elif off >= BAR0_DEVICE_CFG_OFFSET && off + size <= BAR0_DEVICE_CFG_OFFSET + t.Spec.ConfigSpaceSize then
        t.Spec.Handle (ConfigWrite (off - BAR0_DEVICE_CFG_OFFSET, size, value &&& sizeMask64 size)) |> ignore
    // 4. MSI-X Table [0x8000..0x8000 + N * 16)
    elif off >= BAR0_MSIX_TABLE_OFFSET && off + size <= BAR0_MSIX_TABLE_OFFSET + t.MsixTable.Length * 16 then
        let rel = off - BAR0_MSIX_TABLE_OFFSET
        let idx = rel / 16
        let field = rel % 16
        let e = t.MsixTable.[idx]
        if field = 0 && size = 4 then e.MsgTarget <- (e.MsgTarget &&& 0xFFFFFFFF00000000UL) ||| (value &&& 0xFFFFFFFFUL)
        elif field = 4 && size = 4 then e.MsgTarget <- (e.MsgTarget &&& 0xFFFFFFFFUL) ||| ((value &&& 0xFFFFFFFFUL) <<< 32)
        elif field = 0 && size = 8 then e.MsgTarget <- value
        elif field = 8 && size = 4 then e.MsgData <- uint32 value
        elif field = 12 && size = 4 then
            let oldMask = e.VectorCtrl &&& 1u
            e.VectorCtrl <- uint32 (value &&& 1UL)
            if oldMask <> 0u && e.VectorCtrl = 0u then flushMsixPending t

// ============================================================================
// PCI Config Space Read/Write (including BAR sizing, MSI-X ctrl, and PCI_CFG)
// ============================================================================

let configRead (t: VirtioPciTransport) (off: int) (size: int) : uint64 =
    if not (pciSlotIsLive t.SlotCap) then sizeMask64 size
    elif (size <> 1 && size <> 2 && size <> 4) || off < 0 || off + size > 256 || (off &&& (size - 1)) <> 0 then
        sizeMask64 size
    // Dynamic Command / Status
    elif off = 0x04 && size = 2 then uint64 t.Command
    elif off = 0x06 && size = 2 then uint64 t.Status
    elif off = 0x04 && size = 4 then uint64 t.Command ||| (uint64 t.Status <<< 16)
    // Dynamic BAR0
    elif off = 0x10 && size = 4 then
        if t.Bar0Sizing then uint64 (uint32 (~~~(BAR0_SIZE - 1L)))
        else uint64 (uint32 (t.Bar0Base &&& 0xFFFF0000L))
    // Dynamic BAR4/BAR5 (64-bit prefetchable SHM BAR)
    elif off = 0x20 && size = 4 && t.Bar4Size > 0L then
        if t.Bar4SizingLo then uint64 (uint32 ((~~~(t.Bar4Size - 1L) &&& 0xFFFFFFFFL) ||| 0x0CL))
        else uint64 (uint32 ((t.Bar4Base &&& 0xFFFFFFFFL) ||| 0x0CL))
    elif off = 0x24 && size = 4 && t.Bar4Size > 0L then
        if t.Bar4SizingHi then uint64 (uint32 (((~~~(t.Bar4Size - 1L)) >>> 32) &&& 0xFFFFFFFFL))
        else uint64 (uint32 ((t.Bar4Base >>> 32) &&& 0xFFFFFFFFL))
    // Dynamic MSI-X Message Control
    elif off = CAP_OFF_MSIX + 2 && size = 2 then
        let ctrl =
            uint16 (t.MsixTable.Length - 1)
            ||| (if t.MsixFunctionMask then 0x4000us else 0us)
            ||| (if t.MsixEnabled then 0x8000us else 0us)
        uint64 ctrl
    elif off = CAP_OFF_MSIX && size = 4 then
        let hdr = cfgRd16 t.ConfigSpace CAP_OFF_MSIX
        let ctrl =
            uint64 (t.MsixTable.Length - 1)
            ||| (if t.MsixFunctionMask then 0x4000UL else 0UL)
            ||| (if t.MsixEnabled then 0x8000UL else 0UL)
        hdr ||| (ctrl <<< 16)
    // VIRTIO_PCI_CAP_PCI_CFG (5): indirect access via pci_cfg_data at +16
    elif off = CAP_OFF_PCI_CFG + 4 && size = 1 then uint64 t.PciCfgBar
    elif off = CAP_OFF_PCI_CFG + 8 && size = 4 then uint64 t.PciCfgOffset
    elif off = CAP_OFF_PCI_CFG + 12 && size = 4 then uint64 t.PciCfgLength
    elif off = CAP_OFF_PCI_CFG + 16 && (size = 1 || size = 2 || size = 4) then
        if t.PciCfgBar = 0uy && (t.PciCfgLength = 1u || t.PciCfgLength = 2u || t.PciCfgLength = 4u) then
            bar0Read t (int t.PciCfgOffset) (int t.PciCfgLength) &&& sizeMask64 size
        else sizeMask64 size
    else
        if size = 1 then cfgRd8 t.ConfigSpace off
        elif size = 2 then cfgRd16 t.ConfigSpace off
        else cfgRd32 t.ConfigSpace off

let configWrite (t: VirtioPciTransport) (off: int) (size: int) (value: uint64) : unit =
    if not (pciSlotIsLive t.SlotCap) then ()
    elif (size <> 1 && size <> 2 && size <> 4) || off < 0 || off + size > 256 || (off &&& (size - 1)) <> 0 then ()
    elif off = 0x04 && (size = 2 || size = 4) then
        t.Command <- uint16 (value &&& 0x0546UL)
    // BAR0 write / sizing probe
    elif off = 0x10 && size = 4 then
        if (value &&& 0xFFFFFFFFUL) = 0xFFFFFFFFUL then t.Bar0Sizing <- true
        else
            t.Bar0Sizing <- false
            t.Bar0Base <- int64 (value &&& 0xFFFF0000UL)
    // BAR4/BAR5 write / sizing probe
    elif off = 0x20 && size = 4 && t.Bar4Size > 0L then
        if (value &&& 0xFFFFFFFFUL) = 0xFFFFFFFFUL then t.Bar4SizingLo <- true
        else
            t.Bar4SizingLo <- false
            let mask = ~~~(t.Bar4Size - 1L) &&& 0xFFFFFFFFL
            t.Bar4Base <- (t.Bar4Base &&& 0xFFFFFFFF00000000L) ||| (int64 (value &&& 0xFFFFFFFFUL) &&& mask)
    elif off = 0x24 && size = 4 && t.Bar4Size > 0L then
        if (value &&& 0xFFFFFFFFUL) = 0xFFFFFFFFUL then t.Bar4SizingHi <- true
        else
            t.Bar4SizingHi <- false
            t.Bar4Base <- (t.Bar4Base &&& 0xFFFFFFFFL) ||| ((int64 (value &&& 0xFFFFFFFFUL)) <<< 32)
    // MSI-X Message Control
    elif (off = CAP_OFF_MSIX + 2 && size = 2) || (off = CAP_OFF_MSIX + 3 && size = 1) || (off = CAP_OFF_MSIX && size = 4) then
        let hiByte =
            if off = CAP_OFF_MSIX + 3 then byte (value &&& 0xFFUL)
            elif off = CAP_OFF_MSIX + 2 then byte ((value >>> 8) &&& 0xFFUL)
            else byte ((value >>> 24) &&& 0xFFUL)
        let wasEnabled = t.MsixEnabled
        t.MsixEnabled <- (hiByte &&& 0x80uy) <> 0uy
        t.MsixFunctionMask <- (hiByte &&& 0x40uy) <> 0uy
        if t.MsixEnabled && not wasEnabled then
            t.IntxAsserted <- false
            t.Status <- t.Status &&& ~~~0x0008us
        if t.MsixEnabled && not t.MsixFunctionMask then flushMsixPending t
    // VIRTIO_PCI_CAP_PCI_CFG (5): selector + indirect write
    elif off = CAP_OFF_PCI_CFG + 4 && size = 1 then t.PciCfgBar <- byte (value &&& 0xFFUL)
    elif off = CAP_OFF_PCI_CFG + 8 && size = 4 then t.PciCfgOffset <- uint32 value
    elif off = CAP_OFF_PCI_CFG + 12 && size = 4 then t.PciCfgLength <- uint32 value
    elif off = CAP_OFF_PCI_CFG + 16 && (size = 1 || size = 2 || size = 4) then
        if t.PciCfgBar = 0uy && (t.PciCfgLength = 1u || t.PciCfgLength = 2u || t.PciCfgLength = 4u) then
            bar0Write t (int t.PciCfgOffset) (int t.PciCfgLength) (value &&& sizeMask64 (int t.PciCfgLength))

/// Wrap a VirtioPciTransport into a PciTrapPort so callers can interact with it
/// uniformly via PciSlotCap.TrapPort.
let asTrapPort (t: VirtioPciTransport) : PciTrapPort = {
    ReadConfig = fun off size -> int64 (configRead t off size)
    WriteConfig = fun off size v -> configWrite t off size (uint64 v)
    ReadBar = fun bar off size ->
        if bar = 0 then int64 (bar0Read t (int off) size) else -1L
    WriteBar = fun bar off size v ->
        if bar = 0 then bar0Write t (int off) size (uint64 v)
}

// ============================================================================
// VirtIO 1.2 PCI Capability Chain Parser (spec verification & diagnostics)
// ============================================================================

type ParsedPciCap =
    | MsixCap of offset: int * tableSize: int * tableBir: int * tableOff: int * pbaBir: int * pbaOff: int
    | VirtioCommonCap of offset: int * bar: byte * regionOff: uint32 * regionLen: uint32
    | VirtioNotifyCap of offset: int * bar: byte * regionOff: uint32 * regionLen: uint32 * multiplier: uint32
    | VirtioIsrCap of offset: int * bar: byte * regionOff: uint32 * regionLen: uint32
    | VirtioDeviceCfgCap of offset: int * bar: byte * regionOff: uint32 * regionLen: uint32
    | VirtioPciCfgCap of offset: int * bar: byte
    | VirtioShmCap64 of offset: int * bar: byte * shmId: byte * regionOff: int64 * regionLen: int64
    | UnknownCap of offset: int * capId: byte

/// Walk a PCI device's capability chain strictly through configRead (exact guest view).
let parseCapabilityChain (readCfg: int -> int -> uint64) : ParsedPciCap list =
    let results = ResizeArray<ParsedPciCap>()
    let status = readCfg 0x06 2
    if (status &&& 0x10UL) <> 0UL then
        let mutable ptr = int (readCfg 0x34 1) &&& 0xFC
        let mutable steps = 0
        while ptr >= 0x40 && ptr < 256 && steps < 48 do
            let capId = byte (readCfg ptr 1)
            let nextPtr = int (readCfg (ptr + 1) 1) &&& 0xFC
            if int capId = PCI_CAP_ID_MSIX then
                let ctrl = int (readCfg (ptr + 2) 2)
                let tbl = int (readCfg (ptr + 4) 4)
                let pba = int (readCfg (ptr + 8) 4)
                results.Add (MsixCap (ptr, (ctrl &&& 0x7FF) + 1, tbl &&& 7, tbl &&& ~~~7, pba &&& 7, pba &&& ~~~7))
            elif int capId = PCI_CAP_ID_VNDR then
                let capLen = int (readCfg (ptr + 2) 1)
                let cfgType = int (readCfg (ptr + 3) 1)
                let bar = byte (readCfg (ptr + 4) 1)
                let shmId = byte (readCfg (ptr + 5) 1)
                let offLo = uint32 (readCfg (ptr + 8) 4)
                let lenLo = uint32 (readCfg (ptr + 12) 4)
                if cfgType = VIRTIO_PCI_CAP_COMMON_CFG then
                    results.Add (VirtioCommonCap (ptr, bar, offLo, lenLo))
                elif cfgType = VIRTIO_PCI_CAP_NOTIFY_CFG && capLen >= 20 then
                    let mul = uint32 (readCfg (ptr + 16) 4)
                    results.Add (VirtioNotifyCap (ptr, bar, offLo, lenLo, mul))
                elif cfgType = VIRTIO_PCI_CAP_ISR_CFG then
                    results.Add (VirtioIsrCap (ptr, bar, offLo, lenLo))
                elif cfgType = VIRTIO_PCI_CAP_DEVICE_CFG then
                    results.Add (VirtioDeviceCfgCap (ptr, bar, offLo, lenLo))
                elif cfgType = VIRTIO_PCI_CAP_PCI_CFG then
                    results.Add (VirtioPciCfgCap (ptr, bar))
                elif cfgType = VIRTIO_PCI_CAP_SHARED_MEMORY_CFG && capLen >= 24 then
                    let offHi = uint32 (readCfg (ptr + 16) 4)
                    let lenHi = uint32 (readCfg (ptr + 20) 4)
                    let off64 = int64 (uint64 offLo ||| (uint64 offHi <<< 32))
                    let len64 = int64 (uint64 lenLo ||| (uint64 lenHi <<< 32))
                    results.Add (VirtioShmCap64 (ptr, bar, shmId, off64, len64))
                else
                    results.Add (UnknownCap (ptr, capId))
            else
                results.Add (UnknownCap (ptr, capId))
            ptr <- nextPtr
            steps <- steps + 1
    let mutable out = []
    let mutable i = results.Count - 1
    while i >= 0 do
        out <- results.[i] :: out
        i <- i - 1
    out

#if !HOST_TEST
/// Helper for Ring-0 VMM hv_vpci.fs to emit a 24-byte VIRTIO_PCI_CAP_SHARED_MEMORY_CFG (cap64)
/// into a VM's PCI config space.
let vpciWriteShmCap64 (vm: KPtr) (slot: int) (capOff: int) (bar: int) (shmId: int) (regionOff: int64) (regionLen: int64) =
    pciAddCap vm slot capOff PCI_CAP_ID_VNDR
    pciCfgPut vm slot (capOff + 2) 1 24L
    pciCfgPut vm slot (capOff + 3) 1 (int64 VIRTIO_PCI_CAP_SHARED_MEMORY_CFG)
    pciCfgPut vm slot (capOff + 4) 1 (int64 (bar &&& 0xFF))
    pciCfgPut vm slot (capOff + 5) 1 (int64 (shmId &&& 0xFF))
    pciCfgPut vm slot (capOff + 6) 2 0L
    pciCfgPut vm slot (capOff + 8) 4 (regionOff &&& 0xFFFFFFFFL)
    pciCfgPut vm slot (capOff + 12) 4 (regionLen &&& 0xFFFFFFFFL)
    pciCfgPut vm slot (capOff + 16) 4 ((regionOff >>> 32) &&& 0xFFFFFFFFL)
    pciCfgPut vm slot (capOff + 20) 4 ((regionLen >>> 32) &&& 0xFFFFFFFFL)
#endif

// ============================================================================
// ProtocolGen Wire Adapters (reusing Device.protocol.fs + VirtioPci.protocol.fs)
// ============================================================================

/// Reuse Device.protocol.fs (Device.Message) for scalar BAR0 register accesses.
let dispatchDeviceMessage (t: VirtioPciTransport) (msg: Device.Message) : Device.Message =
    if not (pciSlotIsLive t.SlotCap) then Device.Result (1, 0)
    else
        match msg with
        | Device.Read32 offset ->
            let v = bar0Read t offset 4
            Device.Result (0, int (uint32 v))
        | Device.Write32 (offset, value) ->
            bar0Write t offset 4 (uint64 (uint32 value))
            Device.Result (0, 0)
        | _ -> Device.Result (2, 0)

/// Dispatch VirtioPci.protocol.fs wire requests onto a VirtioPciTransport.
let dispatchVirtioPciWire (t: VirtioPciTransport) (req: VirtioPci.Request) : VirtioPci.Response =
    if not (pciSlotIsLive t.SlotCap) then VirtioPci.Failed 1
    else
        match req with
        | VirtioPci.Reset ->
            resetDevice t
            VirtioPci.Ack
        | VirtioPci.FeaturesNegotiated feats ->
            match t.Spec.Handle (FeaturesNegotiated (uint64 feats)) with
            | DeviceFailed _ -> VirtioPci.Failed 2
            | _ -> VirtioPci.Ack
        | VirtioPci.QueueEnable g ->
            if g.QueueIndex < 0 || g.QueueIndex >= t.Queues.Length then VirtioPci.Failed 3
            else
                let q = t.Queues.[g.QueueIndex]
                q.Size <- if g.QueueSize > 0 && g.QueueSize <= q.MaxSize then g.QueueSize else q.MaxSize
                q.DescGpa <- uint64 g.DescGpa
                q.DriverGpa <- uint64 g.DriverGpa
                q.DeviceGpa <- uint64 g.DeviceGpa
                q.Enabled <- true
                VirtioPci.Ack
        | VirtioPci.QueueDisable qIdx ->
            if qIdx < 0 || qIdx >= t.Queues.Length then VirtioPci.Failed 3
            else
                t.Queues.[qIdx].Enabled <- false
                VirtioPci.Ack
        | VirtioPci.QueueNotify qIdx ->
            match processQueue t qIdx with
            | Ok n when n > 0 -> VirtioPci.QueueUsed (1 <<< qIdx)
            | Ok _ -> VirtioPci.Ack
            | Err _ -> VirtioPci.Failed 1
        | VirtioPci.DeviceCfgRead (offset, size) ->
            match t.Spec.Handle (ConfigRead (offset, size)) with
            | ConfigValue v -> VirtioPci.ConfigValue (int64 v)
            | _ -> VirtioPci.Failed 4
        | VirtioPci.DeviceCfgWrite (offset, size, value) ->
            match t.Spec.Handle (ConfigWrite (offset, size, uint64 value)) with
            | DeviceFailed _ -> VirtioPci.Failed 4
            | _ -> VirtioPci.Ack
        | VirtioPci.ShmUnmap (shmId, windowOffset) ->
            match requestShmUnmap t shmId windowOffset with
            | Ok () -> VirtioPci.Ack
            | Err _ -> VirtioPci.Failed 5
        | VirtioPci.ShmMap _ ->
            // Backing SharedBuffer must be translated to a MemRegionCap by the boundary host.
            VirtioPci.Failed 6
        | VirtioPci.Freeze mask -> VirtioPci.Frozen mask
        | VirtioPci.Thaw mask -> VirtioPci.Thawed mask
