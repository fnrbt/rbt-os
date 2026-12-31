module VirtioPci

open Wire

// Cross-process wire contract for VirtIO 1.2 PCI slot transport <-> device worker.
// Ordinary scalar MMIO register accesses reuse Device.Message (Device.protocol.fs);
// scanout and presentation graphics reuse Graphics.Request (Graphics.protocol.fs).
// This contract carries VirtIO 1.2 PCI lifecycle, split-queue geometry/doorbells,
// MSI-X/INTx completion signaling, and SHM BAR64 map/unmap operations.

type QueueGeometry = {
    QueueIndex: int
    QueueSize: int
    DescGpa: int64
    DriverGpa: int64
    DeviceGpa: int64
}

[<Protocol>]
type Request =
    | [<WireId(1)>] Reset
    | [<WireId(2)>] FeaturesNegotiated of driverFeatures: int64
    | [<WireId(3)>] QueueEnable of geometry: QueueGeometry
    | [<WireId(4)>] QueueDisable of queueIndex: int
    | [<WireId(5)>] QueueNotify of queueIndex: int
    | [<WireId(6)>] DeviceCfgRead of offset: int * size: int
    | [<WireId(7)>] DeviceCfgWrite of offset: int * size: int * value: int64
    | [<WireId(8)>] ShmMap of shmId: byte * windowOffset: int64 * lengthBytes: int64 * region: SharedBuffer
    | [<WireId(9)>] ShmUnmap of shmId: byte * windowOffset: int64
    | [<WireId(10)>] Freeze of reasonMask: int
    | [<WireId(11)>] Thaw of reasonMask: int

[<Protocol>]
type Response =
    | [<WireId(1)>] Ack
    | [<WireId(2)>] ConfigValue of value: int64
    | [<WireId(3)>] QueueUsed of queueMask: int
    | [<WireId(4)>] ConfigChanged
    | [<WireId(5)>] ShmMapped of mappedGpa: int64
    | [<WireId(6)>] Frozen of reasonMask: int
    | [<WireId(7)>] Thawed of reasonMask: int
    | [<WireId(8)>] Failed of status: int
