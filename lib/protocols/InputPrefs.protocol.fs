module InputPrefs

open Wire

// User input preferences for Settings: keyboard layout, key repeat timing,
// pointer speed, natural scroll, and touchpad tap-to-click. Separated from
// the live Input.Event stream so Settings cannot eavesdrop on keystrokes.

[<RequireQualifiedAccess>]
type KeyboardLayout =
    | UsQwerty
    | UkQwerty
    | DeQwertz
    | FrAzerty
    | Jp109
    | Colemak
    | Dvorak

[<RequireQualifiedAccess>]
type PrefsError =
    | Ok
    | OutOfRange
    | Unsupported
    | Denied

type Settings =
    { Layout: KeyboardLayout
      RepeatDelayMs: uint16
      RepeatRateCps: byte
      PointerSpeedPermille: uint16
      NaturalScroll: bool
      TapToClick: bool
      LeftHanded: bool }

[<Protocol>]
type Request =
    | [<WireId(1)>] Get
    | [<WireId(2)>] SetLayout of layout: KeyboardLayout
    | [<WireId(3)>] SetKeyRepeat of delayMs: uint16 * rateCps: byte
    | [<WireId(4)>] SetPointer of speedPermille: uint16 * naturalScroll: bool * tapToClick: bool * leftHanded: bool

[<Protocol>]
type Response =
    | [<WireId(1)>] Current of settings: Settings
    | [<WireId(2)>] Ack of status: PrefsError
