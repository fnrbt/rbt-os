module Theme

open Wire

// System appearance and accessibility preferences split by read vs write rights:
//   - `ReadRequest` / `ReadResponse` (`ThemeRead`): read-only observation for apps.
//   - `ControlRequest` / `ControlResponse` (`ThemeControl`): Settings ONLY.

[<RequireQualifiedAccess>]
type ThemeMode =
    | Light
    | Dark
    | HighContrast

[<RequireQualifiedAccess>]
type AccentColor =
    | Blue
    | Teal
    | Amber
    | Rose
    | Violet
    | Graphite

[<RequireQualifiedAccess>]
type ThemeError =
    | Ok
    | OutOfRange
    | Denied

type ThemeSpec =
    { Mode: ThemeMode
      Accent: AccentColor
      ScalePermille: uint16
      FontScalePermille: uint16
      ReduceMotion: bool }

// Read-only plane handed to ordinary applications.
[<Protocol>]
type ReadRequest =
    | [<WireId(1)>] Get

[<Protocol>]
type ReadResponse =
    | [<WireId(1)>] Current of spec: ThemeSpec
    | [<WireId(2)>] Changed of spec: ThemeSpec

// Write control plane handed ONLY to Settings.
[<Protocol>]
type ControlRequest =
    | [<WireId(1)>] Set of spec: ThemeSpec

[<Protocol>]
type ControlResponse =
    | [<WireId(1)>] Ack of status: ThemeError
