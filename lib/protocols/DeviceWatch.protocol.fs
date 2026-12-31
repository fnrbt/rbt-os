module DeviceWatch

open Wire

// Capability-based hardware discovery and binding (`udev` equivalent).
//
// Pipeline boundary:
//   - `WatchRequest` / `WatchEvent` form a read-only, bus/class-attenuable
//     enumeration and hotplug notification stream (safe for Settings hardware
//     inspector and `driver-loader` without granting any MMIO/DMA/IRQ access).
//   - `BindRequest` / `BindResponse` are held ONLY by the supervisor /
//     `driver-loader` to mint an attenuated `Device` endpoint for a single
//     `devId` and revoke it when `Removed` arrives.

[<RequireQualifiedAccess>]
type BusKind =
    | Pci
    | Usb
    | Acpi
    | Virtio
    | Bluetooth

[<RequireQualifiedAccess>]
type BindError =
    | Ok
    | NotFound
    | AlreadyBound
    | Denied
    | Revoked

// Read-only discovery plane (attenuable by bus or class at the provider).
[<Protocol>]
type WatchRequest =
    | [<WireId(1)>] Enumerate

[<Protocol>]
type WatchEvent =
    | [<WireId(1)>] Arrived of devId: int64 * bus: BusKind * classCode: uint32 * vendorId: uint16 * productId: uint16 * metaLen: int * meta: SharedBuffer
    | [<WireId(2)>] Removed of devId: int64
    | [<WireId(3)>] Enumerated of count: int

// Supervisor / driver-loader ONLY: mint and revoke scoped Device channels.
[<Protocol>]
type BindRequest =
    | [<WireId(1)>] Bind of devId: int64
    | [<WireId(2)>] Revoke of devId: int64

[<Protocol>]
type BindResponse =
    | [<WireId(1)>] Bound of devId: int64 * devicePort: Channel<unit>
    | [<WireId(2)>] Revoked of devId: int64
    | [<WireId(3)>] Ack of status: BindError
