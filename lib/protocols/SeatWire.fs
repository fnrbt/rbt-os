/// Seat v1. One instance per output. A source is a dense local index, not
/// a device number or receive capability. Hosted outputs have one source (0).
module SeatWire


[<Literal>]
let Sources = 1
[<Literal>]
let Screen = 2
[<Literal>]
let RelativeX = 3
[<Literal>]
let RelativeY = 4
[<Literal>]
let AbsoluteX = 5
[<Literal>]
let AbsoluteY = 6
[<Literal>]
let ParentPointer = 7
[<Literal>]
let Apply = 8
[<Literal>]
let Key = 9
[<Literal>]
let ReleaseConsole = 10
[<Literal>]
let ParentKey = 11
[<Literal>]
let Handled = 12
[<Literal>]
let Blur = 13

// Key replies: low byte = disposition, next byte = HID modifiers.
[<Literal>]
let Forward = 0
[<Literal>]
let Suppress = 1
[<Literal>]
let Console = 2
[<Literal>]
let Unfocus = 3
[<Literal>]
let Fullscreen = 4
[<Literal>]
let Cycle = 5
[<Literal>]
let Shortcut = 6
[<Literal>]
let ShiftShortcut = 7
[<Literal>]
let CycleSource = 8

let request (op: int) (source: int) (data: int) =
    CompositWire.request (CompositWire.SeatBase + op) data source

let screen (width: int) (height: int) =
    // Two 30-bit extents consume the entire low 60 bits.
    (int64 CompositWire.ScreenBase <<< 56) ||| (int64 width <<< 30) ||| int64 height

// A parent sends signed 24.8 local positions. Preserve both integer parts
// (including their signs) in one message; subpixels never reach hit testing.
let parentPointer (x: int) (y: int) =
    request ParentPointer ((x >>> 8) &&& 0xffffff) y

let private phase value = if value = 0 then 0 elif value = 1 then 1 else 2

// Key data: usage in bits 0..15, phase in 16..17, target in 18..19 (0 none,
// 1 window, 2 console, 3 nested desktop, which routes its own Space chords).
// This bit leaves Super+Space and Super+Shift+Space to the focused desktop.
[<Literal>]
let ShellSpace = 0x100000

let key source usage value focused console shellSpace =
    let target = if focused then 0x40000 elif console then 0x80000 else 0
    let route = if shellSpace then ShellSpace else 0
    request Key source (usage ||| (phase value <<< 16) ||| target ||| route)

/// A key whose focused window is a nested desktop.
let nestedKey source usage value =
    request Key source (usage ||| (phase value <<< 16) ||| 0xc0000)

/// Held modifiers that make Space a source shortcut: Super, or Ctrl+Shift.
let sourceChord (mods: int) =
    mods &&& 0x88 <> 0 || (mods &&& 0x11 <> 0 && mods &&& 0x22 <> 0)

/// Super, optionally with Shift. Ctrl or Alt leaves the chord to the seat.
let shellChord (mods: int) = mods &&& 0x88 <> 0 && mods &&& 0x55 = 0

let parentKey code value mods =
    request ParentKey ((mods &&& 255) ||| (phase value <<< 8)) code

let action (reply: int64) = int reply &&& 255
let modifiers (reply: int64) = int (reply >>> 8) &&& 255
