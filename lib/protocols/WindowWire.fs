/// One actor instance per Window. Only values cross heaps, never a surface
/// id, endpoint, framebuffer address, font pointer or managed string.
module WindowWire

let tag (word: int64) = int (word >>> 56)
let message (kind: int) (value: int) = (int64 kind <<< 56) ||| (int64 value &&& 0xffffffffL)
let maxExtent = 16383
let rect kind (x: int) (y: int) (w: int) (h: int) =
    (int64 kind <<< 56) ||| (int64 x <<< 42) ||| (int64 y <<< 28) ||| (int64 w <<< 14) ||| int64 h
let x (word: int64) = int (word >>> 42) &&& 16383
let y (word: int64) = int (word >>> 28) &&& 16383
let width (word: int64) = int (word >>> 14) &&& 16383
let height (word: int64) = int word &&& 16383

// The host serializes config + geometry without interleaving any events.
let configure (serial: int) = message 1 serial
let geometry (w: int) (h: int) states = message 2 states ||| (int64 w <<< 42) ||| (int64 h <<< 28)
let states (word: int64) = int word &&& 0xfffffff
let input kind (code: int) (value: int) mods = message kind mods ||| (int64 code <<< 40) ||| (int64 value <<< 32)
let code (word: int64) = int (word >>> 40) &&& 65535
let value (word: int64) = int (word >>> 32) &&& 255
let key code value mods = input 3 code value mods
let button code value = input 4 code value 0
// Signed local pixels include motion outside the frame during a grab.
let pair kind (a: int) (b: int) tail =
    message kind tail ||| ((int64 a &&& 0xffffL) <<< 40) ||| ((int64 b &&& 0xffffL) <<< 24)
let first (word: int64) = int (word <<< 8 >>> 48)
let second (word: int64) = int (word <<< 24 >>> 48)
let pointer x y buttons = pair 5 x y (buttons &&& 0xffffff)
let axis wheel horizontal = pair 6 wheel horizontal 0
let focus inside = message 7 inside
let released accepted = message 8 (if accepted then 1 else 0)
let presented serial = message 9 serial
let close = 0x0a00000000000000L
let disconnected = 0x0b00000000000000L
let beginFrame = 0x0c00000000000000L
let next = 0x0d00000000000000L
let bind gpu = message 14 (if gpu then 1 else 0)
let bindText gpu = bind gpu ||| 2L

// A query returns idle (legacy keys), textInactive (no keys), or a local
// caret. Only the adapter routes the focused control's composition.
let caretTag = 25
let textTarget = 0x1a00000000000000L
let textInactive = 4L
// Atomic UTF-8 snapshot: preedit then commit. Empty fields are omitted.
// Two 12-bit offsets delimit the active preedit segment in bytes (each
// field is <= 1024 bytes). Zero/zero places the caret at the end.
// The low 32 bits are reserved and must be zero. The host's input source is
// not part of the contract. An empty snapshot cancels any composition.
let textByte kind octet = input 27 kind 0 octet
let textDone = 0x1c00000000000000L
let textRange (first:int) (last:int) =
    textDone ||| (int64 first <<< 44) ||| (int64 last <<< 32)
let edit key = message 29 key
// Disjoint from IME commands 0x110001..0x110008.
let editLeft = 0x110010
let editRight = 0x110011
let editHome = 0x110012
let editEnd = 0x110013
let editTab = 0x110014
let editUp = 0x110015
let editDown = 0x110016
// Signed pixel origin of the text row, followed by one Unicode scalar.
// The host owns glyph selection, raster data and the destination surface.
let textGlyphTag = 30
let validScalar (scalar: int) =
    scalar >= 0 && scalar <= 0x10ffff && (scalar < 0xd800 || scalar > 0xdfff)
let gpuFrame clear count = message 21 clear ||| (int64 count <<< 32)
let gpuCount (word: int64) = int (word >>> 32) &&& 255
let gpuFill x0 y0 x1 y1 = rect 22 x0 y0 x1 y1
let gpuTriangle x0 y0 x1 y1 = rect 23 x0 y0 x1 y1
let gpuEnd x y rgb = pair 24 x y rgb

// A paint opportunity returns damage, then a bounded command stream.
let idle = 0L
let redraw = 1L
let stop = 2L
let fault = -1L
let submit = 3L
let damageTag = 16
let brushTag = 17
let fillTag = 18
let glyphTag = 19
let clipTag = 20
let maxCommands = 16384
// A premultiplied foreground over an opaque XRGB solid. The host may
// delegate this operation to a supplied renderer instead of its CPU path.
let brush (foreground: uint32) (background: int) =
    (int64 brushTag <<< 56) ||| (int64 foreground <<< 24) ||| (int64 background &&& 0xffffffL)
let glyph left top character = pair glyphTag left top character
