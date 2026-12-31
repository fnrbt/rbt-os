module Net

open Wire

// Hardware-agnostic zero-copy network interface contract unifying virtio-net,
// rtw88, tg3, brcmfmac, rtl8125, e1000, igc, USB NICs, and WireGuard tunnels.
//
// Pipeline boundary:
//   - `INetData` / `DataRequest` / `DataEvent` form the hot zero-copy packet
//     data-plane carrying kernel-attached `SharedBuffer` frames (safe to hand
//     to a netstack, VM virtio-net backend, or tunnel without admin rights).
//   - `ControlRequest` / `ControlResponse` form the wired/generic NIC control
//     plane (MAC/MTU/link queries, link/MTU administration, and data delegation).
//   - `WifiRequest` / `WifiResponse` form the Settings/wireless control plane
//     (radio power, scan, connect, forget), strictly isolated from `INetData`.

[<RequireQualifiedAccess>]
type LinkState =
    | Down
    | Up

[<RequireQualifiedAccess>]
type Duplex =
    | Half
    | Full

[<RequireQualifiedAccess>]
type ChecksumMode =
    | None
    | Partial
    | Complete

[<RequireQualifiedAccess>]
type TxStatus =
    | Sent
    | Dropped
    | LinkDown
    | Oversize

[<RequireQualifiedAccess>]
type NetError =
    | Ok
    | Denied
    | InvalidMtu
    | Unsupported
    | Busy
    | Fault

type DeviceInfo =
    { MacLo: uint32
      MacHi: uint16
      Mtu: int
      SpeedMbps: int
      Link: LinkState
      Duplex: Duplex }

// Data plane: hot zero-copy RX/TX ring over off-heap SharedBuffer frames.
[<Capability>]
type INetData =
    [<WireId(1)>]
    abstract member SubmitRx: capacity: int * frame: SharedBuffer -> unit
    [<WireId(2)>]
    abstract member SubmitTx: offset: int * length: int * checksum: ChecksumMode * frame: SharedBuffer -> unit

[<Protocol>]
type DataRequest =
    | [<WireId(1)>] SubmitRx of capacity: int * frame: SharedBuffer
    | [<WireId(2)>] SubmitTx of offset: int * length: int * checksum: ChecksumMode * frame: SharedBuffer

[<Protocol>]
type DataEvent =
    | [<WireId(1)>] RxReady of offset: int * length: int * checksum: ChecksumMode * frame: SharedBuffer
    | [<WireId(2)>] TxComplete of token: int * status: TxStatus

[<RequireQualifiedAccess>]
type ProtoPolicy =
    | Offline
    | TcpOnly
    | UdpOnly
    | TcpUdp
    | Any

type NetPolicy =
    { Proto: ProtoPolicy
      CidrIpv4: uint32
      CidrPrefix: byte
      PortMin: uint16
      PortMax: uint16
      AllowDns: bool
      RateKbps: int }

// Control plane: interface metadata, link/MTU policy, and hierarchical
// monotonic attenuation of `Channel<INetData>` (e.g. NIC -> WireGuard -> App).
[<Protocol>]
type ControlRequest =
    | [<WireId(1)>] QueryInfo
    | [<WireId(2)>] SetLinkState of state: LinkState
    | [<WireId(3)>] SetMtu of mtu: int
    | [<WireId(4)>] OpenData
    | [<WireId(5)>] Attenuate of policy: NetPolicy

[<Protocol>]
type ControlResponse =
    | [<WireId(1)>] Info of info: DeviceInfo
    | [<WireId(2)>] DataChannel of port: Channel<INetData>
    | [<WireId(3)>] LinkChanged of state: LinkState * speedMbps: int * duplex: Duplex
    | [<WireId(4)>] Ack of status: NetError

[<RequireQualifiedAccess>]
type RadioState =
    | Off
    | On

[<RequireQualifiedAccess>]
type WifiSecurity =
    | Open
    | Wpa2Psk
    | Wpa3Sae
    | Enterprise

[<RequireQualifiedAccess>]
type WifiState =
    | Disconnected
    | Scanning
    | Associating
    | Connected

type BssSummary =
    { BssidLo: uint32
      BssidHi: uint16
      Channel: uint16
      Rssi: int16
      Security: WifiSecurity
      Connected: bool
      Saved: bool }

// Wireless Settings control plane: radio power, scan, connect, forget.
// Credentials and SSIDs travel in off-heap SharedBuffer attachments.
[<Protocol>]
type WifiRequest =
    | [<WireId(1)>] SetRadioPower of state: RadioState
    | [<WireId(2)>] Scan
    | [<WireId(3)>] Connect of security: WifiSecurity * length: int * credentials: SharedBuffer
    | [<WireId(4)>] Disconnect
    | [<WireId(5)>] Forget of length: int * ssid: SharedBuffer

[<Protocol>]
type WifiResponse =
    | [<WireId(1)>] ScanResult of index: int * total: int * bss: BssSummary * ssid: SharedBuffer
    | [<WireId(2)>] StateChanged of state: WifiState * channel: uint16 * rssi: int16
    | [<WireId(3)>] RadioChanged of state: RadioState
    | [<WireId(4)>] Ack of status: NetError
