module Power

open Wire

// Hardware-agnostic platform power, battery, thermal, backlight, and sleep
// contract unifying the Embedded Controller (EC) and ACPI power/thermal/
// battery/backlight subsystems.
//
// Pipeline boundary:
//   - `PowerEvent` is a read-only notification stream safe to delegate to
//     status monitors or shells without granting sleep or backlight control.
//   - `ControlRequest` / `ControlResponse` carry active power/sensor queries,
//     backlight control, and sleep-state transitions.

[<RequireQualifiedAccess>]
type BatteryState =
    | Unknown
    | Charging
    | Discharging
    | Full
    | NotPresent

[<RequireQualifiedAccess>]
type SleepTarget =
    | Active
    | IdleS0ix
    | SuspendS3
    | HibernateS4
    | PowerOff
    | Reboot

[<RequireQualifiedAccess>]
type ThermalTrip =
    | Normal
    | Passive
    | Hot
    | Critical

[<RequireQualifiedAccess>]
type PowerEventKind =
    | AcPlugged
    | AcUnplugged
    | BatteryLow
    | ThermalTripReached
    | LidClosed
    | LidOpened
    | EcQuery
    | SleepRequest

[<RequireQualifiedAccess>]
type PowerError =
    | Ok
    | Unsupported
    | Denied
    | Busy
    | HardwareFault

type BatteryInfo =
    { Index: byte
      State: BatteryState
      Percent: byte
      DesignMWh: int
      RemainingMWh: int
      RateMw: int
      VoltageMv: int }

type ThermalInfo =
    { Zone: byte
      TempDeciC: int
      Trip: ThermalTrip
      PassiveDeciC: int
      CriticalDeciC: int }

// Control plane: sensor queries, backlight updates, and sleep transitions.
[<Protocol>]
type ControlRequest =
    | [<WireId(1)>] QueryBattery of index: byte
    | [<WireId(2)>] QueryThermal of zone: byte
    | [<WireId(3)>] SetBacklight of outputId: byte * percent: byte
    | [<WireId(4)>] SleepState of target: SleepTarget

[<Protocol>]
type ControlResponse =
    | [<WireId(1)>] Battery of info: BatteryInfo
    | [<WireId(2)>] Thermal of info: ThermalInfo
    | [<WireId(3)>] Backlight of outputId: byte * percent: byte
    | [<WireId(4)>] Ack of status: PowerError

// Event plane: read-only unsolicited platform power and sensor notifications.
[<Protocol>]
type PowerEvent =
    | [<WireId(1)>] Notify of kind: PowerEventKind * source: int * value: int
    | [<WireId(2)>] BatteryChanged of info: BatteryInfo
    | [<WireId(3)>] ThermalChanged of info: ThermalInfo
    | [<WireId(4)>] SleepTransition of target: SleepTarget * entering: bool
