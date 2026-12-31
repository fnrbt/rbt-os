module Backlight

open Wire

// Attenuated per-panel brightness capability. Each endpoint governs exactly
// one display panel (in permille 0..1000) without granting sleep, power-profile,
// or unrelated display authority.

[<RequireQualifiedAccess>]
type BacklightError =
    | Ok
    | Unsupported
    | OutOfRange
    | Denied

[<Protocol>]
type Request =
    | [<WireId(1)>] Get
    | [<WireId(2)>] Set of permille: uint16

[<Protocol>]
type Response =
    | [<WireId(1)>] Value of permille: uint16 * maxNits: uint16
    | [<WireId(2)>] Ack of status: BacklightError
