module Vpn

open Wire

// Strictly Settings/Prism control plane for VPN tunnels (e.g. WireGuard).
// A VPN is an ordinary Ring-0 process that consumes a monotonically attenuated
// `Net` capability (e.g. UDP to its peer endpoint only) and serves a normal
// `Net` capability (`Net.INetData`) downstream — giving an automatic zero-leak
// kill switch and free multi-hop composition without duplicating the data plane
// or introducing global firewall rules.

[<RequireQualifiedAccess>]
type TunnelKind =
    | WireGuard
    | OpenVpn
    | IpSec

[<RequireQualifiedAccess>]
type TunnelState =
    | Down
    | Handshaking
    | Up
    | Failed

[<RequireQualifiedAccess>]
type VpnError =
    | Ok
    | NotFound
    | InvalidConfig
    | Busy
    | Denied

type TunnelStatus =
    { TunnelId: int
      Kind: TunnelKind
      State: TunnelState
      HandshakeAgeSec: int
      RxBytes: int64
      TxBytes: int64 }

[<Protocol>]
type ControlRequest =
    | [<WireId(1)>] ListTunnels
    | [<WireId(2)>] SetEnabled of tunnelId: int * enabled: bool
    | [<WireId(3)>] AddPeer of tunnelId: int * configLen: int * peerConfig: SharedBuffer
    | [<WireId(4)>] RemovePeer of tunnelId: int * peerId: int

[<Protocol>]
type ControlResponse =
    | [<WireId(1)>] Status of index: int * total: int * info: TunnelStatus * label: SharedBuffer
    | [<WireId(2)>] StateChanged of tunnelId: int * state: TunnelState * handshakeAgeSec: int
    | [<WireId(3)>] Ack of status: VpnError
