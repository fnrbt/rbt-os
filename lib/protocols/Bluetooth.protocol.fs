module Bluetooth

open Wire

// User/Settings (Prism) control-plane and attenuated per-device BLE GATT
// contract for Bluetooth. Internal HCI, ACL, ISO, and BondVault framing stay
// private inside the Bluetooth stack (`BtWire`) and are never exposed here.
//
// Pipeline boundary:
//   - `ControlRequest` / `ControlResponse` form the Settings/Prism management
//     plane (radio power, discovery scan, pairing, connect/disconnect, forget,
//     and scoped GATT channel delegation).
//   - `IBtGattDevice` / `GattRequest` / `GattResponse` form an attenuated
//     per-device capability handed to an application for a single BLE GATT
//     peripheral, granting zero room-scanning, pairing, or bond-vault rights.

[<RequireQualifiedAccess>]
type RadioState =
    | Off
    | On

[<RequireQualifiedAccess>]
type AddressKind =
    | Public
    | Random

[<RequireQualifiedAccess>]
type DeviceKind =
    | Unknown
    | Audio
    | Input
    | Phone
    | Peripheral

[<RequireQualifiedAccess>]
type PairMethod =
    | JustWorks
    | NumericComparison
    | Passkey

[<RequireQualifiedAccess>]
type ConnectionState =
    | Disconnected
    | Connecting
    | Connected
    | Disconnecting

[<RequireQualifiedAccess>]
type BtError =
    | Ok
    | RadioOff
    | NotFound
    | Busy
    | PairingFailed
    | Denied
    | Unsupported

type PeerId =
    { MacLo: uint32
      MacHi: uint16
      Kind: AddressKind }

type DeviceSummary =
    { Peer: PeerId
      Kind: DeviceKind
      Rssi: int16
      Paired: bool
      Connected: bool
      BatteryPercent: byte }

// Attenuated per-device BLE GATT plane: scoped to one paired peripheral.
[<Capability>]
type IBtGattDevice =
    [<WireId(1)>]
    abstract member ReadChar: handle: uint16 -> unit
    [<WireId(2)>]
    abstract member WriteChar: handle: uint16 * length: int * data: SharedBuffer -> unit
    [<WireId(3)>]
    abstract member Subscribe: handle: uint16 * enable: bool -> unit

[<Protocol>]
type GattRequest =
    | [<WireId(1)>] DiscoverServices
    | [<WireId(2)>] ReadChar of handle: uint16
    | [<WireId(3)>] WriteChar of handle: uint16 * length: int * data: SharedBuffer
    | [<WireId(4)>] Subscribe of handle: uint16 * enable: bool

[<Protocol>]
type GattResponse =
    | [<WireId(1)>] ServiceFound of startHandle: uint16 * endHandle: uint16 * uuid16: uint16
    | [<WireId(2)>] Value of handle: uint16 * length: int * data: SharedBuffer
    | [<WireId(3)>] Notification of handle: uint16 * length: int * data: SharedBuffer
    | [<WireId(4)>] Ack of status: BtError

// Settings/Prism control plane: radio power, discovery, pairing, lifecycle.
[<Protocol>]
type ControlRequest =
    | [<WireId(1)>] SetRadioPower of state: RadioState
    | [<WireId(2)>] StartScan
    | [<WireId(3)>] StopScan
    | [<WireId(4)>] ListDevices
    | [<WireId(5)>] RequestPair of peer: PeerId * method: PairMethod
    | [<WireId(6)>] Connect of peer: PeerId
    | [<WireId(7)>] Disconnect of peer: PeerId
    | [<WireId(8)>] Forget of peer: PeerId
    | [<WireId(9)>] OpenGatt of peer: PeerId

[<Protocol>]
type ControlResponse =
    | [<WireId(1)>] DeviceFound of info: DeviceSummary * name: SharedBuffer
    | [<WireId(2)>] DeviceStatus of index: int * total: int * info: DeviceSummary
    | [<WireId(3)>] GattOpened of port: Channel<IBtGattDevice>
    | [<WireId(4)>] RadioChanged of state: RadioState
    | [<WireId(5)>] ConnectionChanged of peer: PeerId * state: ConnectionState
    | [<WireId(6)>] Ack of status: BtError
