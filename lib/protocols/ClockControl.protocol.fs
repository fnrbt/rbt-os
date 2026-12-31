module ClockControl

open Wire

// System clock and timezone control-plane for Settings: query wall clock,
// configure IANA timezone name + UTC offset, toggle NTP, or set wall time.

[<RequireQualifiedAccess>]
type ClockError =
    | Ok
    | InvalidTime
    | InvalidTimezone
    | Denied

type ClockState =
    { WallUnixSec: int64
      TzOffsetMin: int16
      NtpEnabled: bool
      Synced: bool }

[<Protocol>]
type Request =
    | [<WireId(1)>] Query
    | [<WireId(2)>] SetTimezone of offsetMin: int16 * nameLen: int * tzName: SharedBuffer
    | [<WireId(3)>] SetNtp of enabled: bool
    | [<WireId(4)>] SetWallClock of unixSec: int64

[<Protocol>]
type Response =
    | [<WireId(1)>] State of state: ClockState * tzNameLen: int * tzName: SharedBuffer
    | [<WireId(2)>] Ack of status: ClockError
