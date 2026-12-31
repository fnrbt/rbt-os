module Battery

open Wire

// Read-only battery and AC supply telemetry. Separated from Backlight and
// PowerPolicy so status bars and widgets can observe charge state with zero
// sleep, profile, or brightness authority.

[<RequireQualifiedAccess>]
type ChargeState =
    | Unknown
    | Charging
    | Discharging
    | Full
    | NotPresent

type Telemetry =
    { Index: byte
      State: ChargeState
      Percent: byte
      DesignMWh: int
      RemainingMWh: int
      RateMw: int
      VoltageMv: int
      AcOnline: bool }

[<Protocol>]
type Request =
    | [<WireId(1)>] Query of index: byte

[<Protocol>]
type Response =
    | [<WireId(1)>] State of telemetry: Telemetry
    | [<WireId(2)>] Changed of telemetry: Telemetry
