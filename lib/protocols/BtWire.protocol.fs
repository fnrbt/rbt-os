module BtProto

open Wire

// Typed fingerprinted contracts for the 3-tier Ring-0 Bluetooth process graph:
//   Tier 1: bt-hci-usb (BtHciPipe, raw USB HCI + 12-bit conn_handle demuxer)
//   Tier 2: bt-link    (HCI link ctrl + SMP P-256 LESC + BtPowerboxPair + BtBondVault)
//   Tier 3: bt-hogp / bt-a2dp / bt-le-audio (scoped BtAclPipe / BtIsoPipe ONLY!)

[<Protocol>]
type BtHciPipe =
    | [<WireId(1)>] HciCmd    of opcode: int * length: int * payload: SharedBuffer
    | [<WireId(2)>] HciEvt    of code: int * length: int * payload: SharedBuffer
    | [<WireId(3)>] RouteBind of connHandle: int * encryptedOnly: bool * profileKind: int
    | [<WireId(4)>] RouteDrop of connHandle: int
    | [<WireId(5)>] HciGone

// Scoped strictly to ONE 12-bit conn_handle minted by bt-hci-usb/bt-link.
// A profile worker holding BtAclPipe can NEVER address another conn_handle.
[<Protocol>]
type BtAclPipe =
    | [<WireId(1)>] AclTx     of cid: int * length: int * payload: SharedBuffer
    | [<WireId(2)>] AclRx     of cid: int * length: int * payload: SharedBuffer
    | [<WireId(3)>] AclClosed of reason: int

// Scoped strictly to ONE BLE ISO CIS handle for bt-le-audio.
[<Protocol>]
type BtIsoPipe =
    | [<WireId(1)>] IsoTx     of seq: int * timestampUs: int * length: int * sdu: SharedBuffer
    | [<WireId(2)>] IsoRx     of seq: int * timestampUs: int * length: int * sdu: SharedBuffer
    | [<WireId(3)>] IsoClosed of reason: int

// Powerbox pairing approval gate (deny-by-default; explicit user consent).
[<Protocol>]
type BtPowerboxPair =
    | [<WireId(1)>] PairPrompt   of peerAddrLo: int * peerAddrHi: int * numericCode: int * requestedCaps: int
    | [<WireId(2)>] PairDecision of approved: bool * grantedCaps: int
    | [<WireId(3)>] PairRevoke   of peerAddrLo: int * peerAddrHi: int

// Encrypted LTK/IRK bond vault (keys NEVER leave bt-link / bt-bond-vault).
[<Protocol>]
type BtBondVault =
    | [<WireId(1)>] StoreSealed  of peerAddrLo: int * peerAddrHi: int * capMask: int * sealedBlob: SharedBuffer
    | [<WireId(2)>] LookupSealed of peerAddrLo: int * peerAddrHi: int
    | [<WireId(3)>] DeleteSealed of peerAddrLo: int * peerAddrHi: int
    | [<WireId(4)>] VaultFound   of capMask: int * sealedBlob: SharedBuffer
    | [<WireId(5)>] VaultMissing
    | [<WireId(6)>] VaultAck     of ok: bool
