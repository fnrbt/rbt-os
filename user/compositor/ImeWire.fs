/// Private, synchronous protocol between one native window adapter and its
/// input method. No window IDs, keycodes, document contents or heap pointers.
module ImeWire

let select (source: int) = -10L - int64 source
let next = -1L
let reset = -2L
// Hard bounds of a panel request, in device pixels.
let panelTag = 31
let maxWidth = 1280
let maxHeight = 600
let panel (scale: int) (maxWidth: int) (maxHeight: int) : int64 =
    WindowWire.rect panelTag scale 0 maxWidth maxHeight
let ignored = 9L
let fault = -1L

// A consumed key returns whether the private panel needs painting. Drain
// the text snapshot with next until zero: preedit prefix (0), active
// segment (1), preedit suffix (2), commit (3). Empty runs are omitted.
let scalar (field: int) (value: int) = (int64 (field + 1) <<< 32) ||| int64 value
let field (word: int64) = int (word >>> 32) - 1
