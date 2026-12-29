/// High byte selects a shell operation; the low 56 bits hold either scalar
/// arguments or a borrowed raw page address, valid only during that call.
module ShellWire

[<Literal>]
let Start = 32
[<Literal>]
let Catalog = 33
[<Literal>]
let Windows = 34
[<Literal>]
let Tick = 35
[<Literal>]
let Stats = 36
[<Literal>]
let Blit = 37
[<Literal>]
let Captures = 38
[<Literal>]
let ReservedTop = 39
[<Literal>]
let Move = 40
[<Literal>]
let Press = 41
[<Literal>]
let Release = 42
[<Literal>]
let Scroll = 43
[<Literal>]
let Key = 44
[<Literal>]
let Launcher = 45
[<Literal>]
let Help = 46
[<Literal>]
let Dismiss = 47
[<Literal>]
let Dispose = 48
[<Literal>]
let Poll = 49
[<Literal>]
let SetReducedMotion = 50
[<Literal>]
let IsAnimating = 51
[<Literal>]
let SetAppearance = 52
[<Literal>]
let ReadAppearance = 53
[<Literal>]
let ToggleAppearance = 54

// Poll returns zero or one command (argument in the low 32 bits). All
// other replies have a low 32-bit result and independent notification bits.
[<Literal>]
let Launch = 1
[<Literal>]
let Focus = 2
[<Literal>]
let Switch = 3
[<Literal>]
let Exit = 4
[<Literal>]
let AppearanceChanged = 5
[<Literal>]
let Repaint = 0x100000000L
[<Literal>]
let Pending = 0x200000000L

let pack (op: int) (payload: int64) = (int64 op <<< 56) ||| (payload &&& 0x00FFFFFFFFFFFFFFL)
let payload (word: int64) = word <<< 8 >>> 8

// The hosted desktop fits in 12-bit x/y coordinates. Keep all 32 wheel bits.
let scroll x y delta = CompositWire.request Scroll delta (x ||| (y <<< 12))

// Start: width, height, local Unix ms (i64), stats, then a counted catalog.
// Stats: CPU millionths at 16, then i64 uptime/used/total at 24/32/40.
// Catalog: count at 48, followed by length-prefixed UTF-8 strings padded to
// four bytes. Windows: workspace, count, then {id, focused, title, appId}.
// Blit: raw XRGB destination (i64), byte stride, width, height, damage bounds
// (x0, y0, x1, y1), repaint flag. All fields i32 unless marked otherwise.
// SetReducedMotion: scalar 0 or 1. IsAnimating: no argument, replies 0 or 1.
// SetAppearance: a length-prefixed Theme.appearanceSpec at 0. It alone is also
// valid before Start, so the panel is built in its first theme. Replies 0 and
// changes nothing if the spec is malformed. ReadAppearance fills the page with
// the current spec in the same form. ToggleAppearance: no argument.
// AppearanceChanged: the user changed the theme here. It has no argument; the
// host follows with ReadAppearance. SetAppearance never causes one.
[<Literal>]
let MaxAppearanceBytes = 128
[<Literal>]
let CatalogOffset = 48
[<Literal>]
let MaxFrameBytes = 8388608
let nextString offset length = (offset + 4 + length + 3) &&& ~~~3
