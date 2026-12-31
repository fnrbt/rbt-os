module Net

open Wire

// Hardware-agnostic zero-copy network interface contract unifying virtio-net,
// rtw88, tg3, brcmfmac, rtl8125, e1000, igc, USB NICs, and WireGuard tunnels.
//
// Pipeline boundary:
//   - `INetData` / `DataRequest` / `DataEvent` form the hot zero-copy packet
//     data-plane carrying kernel-attached `SharedBuffer` frames (safe to hand
//     to a netstack, VM virtio-net backend, or tunnel without admin rights).
//   - `ControlRequest` / `ControlResponse` form the slow control-plane
//     (MAC/MTU/link queries, link/MTU administration, and data-plane delegation).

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

// Control plane: interface metadata, link/MTU policy, and data-plane grant.
[<Protocol>]
type ControlRequest =
    | [<WireId(1)>] QueryInfo
    | [<WireId(2)>] SetLinkState of state: LinkState
    | [<WireId(3)>] SetMtu of mtu: int
    | [<WireId(4)>] OpenData

[<Protocol>]
type ControlResponse =
    | [<WireId(1)>] Info of info: DeviceInfo
    | [<WireId(2)>] DataChannel of port: Channel<INetData>
    | [<WireId(3)>] LinkChanged of state: LinkState * speedMbps: int * duplex: Duplex
    | [<WireId(4)>] Ack of status: NetError
