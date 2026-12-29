/// A drawing session is local to one display. All coordinates are signed
/// 32-bit pixels and boxes are half-open. No address, buffer or device ID.
module DrawWire


// Set one field on a projected surface. Zero extent means no retained image.
[<Literal>]
let X = 1
[<Literal>]
let Y = 2
[<Literal>]
let Width = 3
[<Literal>]
let Height = 4
[<Literal>]
let BackedWidth = 5
[<Literal>]
let BackedHeight = 6
[<Literal>]
let Flags = 7
[<Literal>]
let Window = 1
[<Literal>]
let Decorated = 2
[<Literal>]
let Opaque = 4

// Scene selection and drawing share the same damage box and projection.
[<Literal>]
let Left = 8
[<Literal>]
let Top = 9
[<Literal>]
let Right = 10
[<Literal>]
let Bottom = 11
[<Literal>]
let Preserve = 16
[<Literal>]
let Background = 1
[<Literal>]
let Alpha = 2
[<Literal>]
let Panel = 4
[<Literal>]
let Pointer = 8
[<Literal>]
let PointerHidden = 32
[<Literal>]
let ShellLayer = 64
[<Literal>]
let ApplicationDesktop = 128
[<Literal>]
let Reservations = 256

// Next advances the command stream after scene paint. Origin and End
// read the current instruction's rectangle without advancing the stream.
[<Literal>]
let Next = 13
[<Literal>]
let Origin = 14
[<Literal>]
let End = 15

// A copy-only pass excludes translucent tiles. Its iterator survives
// nested Paint calls, which use the same actor to draw each opaque box.
[<Literal>]
let Reserve = 16
[<Literal>]
let Partition = 17
[<Literal>]
let OpaqueOrigin = 18
[<Literal>]
let OpaqueEnd = 19

// Damage uses the same four signed coordinates as Paint. Observe actual
// raster metrics before expanding a frame (including an old location).
[<Literal>]
let Margin = 20
[<Literal>]
let InsetLeft = 21
[<Literal>]
let InsetTop = 22
[<Literal>]
let InsetBorder = 23
[<Literal>]
let ClipX = 24
[<Literal>]
let ClipY = 25
[<Literal>]
let Invalidate = 26
[<Literal>]
let StartFlush = 27
[<Literal>]
let Submit = 28
[<Literal>]
let Scanout = 29
[<Literal>]
let CompletePass = 30
[<Literal>]
let Readback = 31

// Target facts; hosted damage must reach the parent, not physical scanout.
[<Literal>]
let Framed = 1
[<Literal>]
let Hosted = 2
[<Literal>]
let CanQueue = 4
[<Literal>]
let Dirty = 8
[<Literal>]
let CanBlend = 16
[<Literal>]
let PageFull = 32
[<Literal>]
let Verify = 64

// Invalidate, Submit and Scanout effects.
[<Literal>]
let PaintNow = 1L
[<Literal>]
let Queue = 2L
[<Literal>]
let PaintParent = 3L
[<Literal>]
let PresentParent = 4L
[<Literal>]
let PresentDisplay = 5L
[<Literal>]
let Repair = 6L
[<Literal>]
let Render = 7L
[<Literal>]
let Split = 8L
[<Literal>]
let Snapshot = 9L
[<Literal>]
let Upload = 16L
[<Literal>]
let Compare = 32L

// Paint instructions. Clear and Matte carry RGB in the low word.
[<Literal>]
let Clear = 1
[<Literal>]
let Matte = 2
[<Literal>]
let Copy = 3
[<Literal>]
let Chrome = 4
[<Literal>]
let Overlay = 5
[<Literal>]
let Cursor = 6
[<Literal>]
let ThemeClear = 7
[<Literal>]
let ShellBlit = 8

let request op slot value = CompositWire.request (CompositWire.DrawBase + op) value slot
let instruction op slot = CompositWire.request op 0 slot
let opcode (word: int64) = int (word >>> 56)
let index (word: int64) = int (word >>> 32) &&& 0xffffff
let pair (x: int) (y: int) = (int64 y <<< 32) ||| (int64 x &&& 0xffffffffL)
let high (word: int64) = int (word >>> 32)
