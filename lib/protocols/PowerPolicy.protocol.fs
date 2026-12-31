module PowerPolicy

open Wire

// Platform power policy, sleep transitions, and EC/ACPI platform events.
// Isolated from read-only Battery telemetry and per-panel Backlight grants.

[<RequireQualifiedAccess>]
type PowerProfile =
    | PowerSaver
    | Balanced
    | Performance

[<RequireQualifiedAccess>]
type SleepAction =
    | IdleS0ix
    | SuspendS3
    | HibernateS4
    | PowerOff
    | Reboot

[<RequireQualifiedAccess>]
type PlatformEvent =
    | AcChanged
    | LidChanged
    | ThermalTrip
    | EcQuery
    | SleepButton

[<RequireQualifiedAccess>]
type PolicyError =
    | Ok
    | Denied
    | Busy
    | Unsupported
    | HardwareFault

[<Protocol>]
type Request =
    | [<WireId(1)>] GetProfile
    | [<WireId(2)>] SetProfile of profile: PowerProfile
    | [<WireId(3)>] RequestSleep of action: SleepAction

[<Protocol>]
type Response =
    | [<WireId(1)>] Profile of profile: PowerProfile
    | [<WireId(2)>] Event of kind: PlatformEvent * source: int * value: int
    | [<WireId(3)>] Ack of status: PolicyError
