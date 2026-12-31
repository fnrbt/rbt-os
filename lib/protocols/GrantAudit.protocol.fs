module GrantAudit

open Wire

// Privacy & Capabilities audit and revocation plane for Settings. Allows a
// user to inspect and revoke delegated grants (Camera, Microphone, Storage,
// ScreenCapture, etc.) without Settings itself holding any of those rights.

[<RequireQualifiedAccess>]
type CapabilityClass =
    | Camera
    | Microphone
    | ScreenCapture
    | Storage
    | Network
    | Bluetooth
    | UsbDevice
    | Clipboard

[<RequireQualifiedAccess>]
type GrantScope =
    | OneShot
    | Session
    | Persistent

[<RequireQualifiedAccess>]
type AuditError =
    | Ok
    | NotFound
    | NotRevocable
    | Denied

type GrantEntry =
    { GrantId: int64
      SubjectId: int
      Kind: CapabilityClass
      Scope: GrantScope
      Revocable: bool
      Active: bool }

[<Protocol>]
type Request =
    | [<WireId(1)>] ListGrants
    | [<WireId(2)>] Revoke of grantId: int64

[<Protocol>]
type Response =
    | [<WireId(1)>] Entry of index: int * total: int * grant: GrantEntry * label: SharedBuffer
    | [<WireId(2)>] Revoked of grantId: int64
    | [<WireId(3)>] Ack of status: AuditError
