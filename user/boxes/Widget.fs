/// Immediate XRGB backend shared by the surface provider and managed scenes.
module Widget

open Wisp
open Rbt.Renderer

// Shared Dinah value ABI: initial level : 9, target : 1, elapsed ms : 16.
let transition (word: int64) =
    if word < 0L || (word >>> 17) > int64 Checkbox.full then -1L
    else
        let start = int (word >>> 17)
        let on = word &&& 65536L <> 0L
        int64 (Checkbox.transition start on (int word &&& 65535))

// Composite a premultiplied foreground once per primitive, not per pixel.
let private mix background foreground level =
    if level = 0 then background
    elif level = Motion.full then foreground
    else
        let alpha = (level * 255 + Motion.full / 2) / Motion.full
        let channel shift = uint32 ((((foreground >>> shift) &&& 255) * alpha + 127) / 255) <<< shift
        let src = (uint32 alpha <<< 24) ||| channel 16 ||| channel 8 ||| channel 0
        int (PixelRaster.blend src (0xFF000000u ||| uint32 background) &&& 0xFFFFFFu)

let private rounded plot left top width height radius background foreground level =
    let color = mix background foreground level
    // Pixel centers in doubled coordinates. Both corners of a scanline
    // have the same inset, and interior rows need no distance checks.
    let limit = 4 * radius * radius
    for y = 0 to height - 1 do
        let dy = 2 * (radius - min y (height - 1 - y)) - 1
        let mutable inset = 0
        if dy > 0 then
            let mutable dx = 2 * radius - 1
            while dx * dx + dy * dy > limit do
                inset <- inset + 1
                dx <- dx - 2
        for x = left + inset to left + width - 1 - inset do plot x (top + y) color

let private line plot x0 y0 x1 y1 width () =
    PixelRaster.line x0 y0 x1 y1 (width / 2) (fun x y -> plot x y 0xF8FAFD)

let paint scale level (plot: int -> int -> int -> unit) =
    let fill side radius progress = rounded plot 0 0 side side radius 0x2C2E34 0x5C9AE8 progress
    Checkbox.paintAt scale level fill (line plot)

// The surface port has an 8x16 fixed-pitch font. Text-free controls can
// choose any supported device scale. Metrics: thumb : 8, height : 8, width : 12.
let private validKind kind scale =
    scale > 0 && scale <= 3 && kind >= Controls.label && kind <= Controls.item &&
    (scale = 1 || kind = Controls.checkbox || kind = Controls.slider)

let metrics (request: int64) =
    let scale = int (request >>> 6) &&& 3
    let kind = int (request >>> 8)
    if request < 0L || request >= 2048L || not (validKind kind scale) then -1L
    else
        let struct (w, h) = Controls.measure kind scale ((int request &&& 63) * 8) 16
        let thumb = if kind = Controls.slider then Controls.thumbRadius scale else 0
        int64 ((thumb <<< 20) ||| (h <<< 12) ||| w)

// Slot : 4, kind : 3, scale : 2, height : 8, width : 9, y : 8, x : 9, level : 9.
// Reject out-of-bounds and undersized commands before starting a presentation.
let private kindOf (word: int64) = int (word >>> 45) &&& 7
let private scaleOf (word: int64) = int (word >>> 43) &&& 3
let private heightOf (word: int64) = int (word >>> 35) &&& 255
let private widthOf (word: int64) = int (word >>> 26) &&& 511
let private topOf (word: int64) = int (word >>> 18) &&& 255
let private leftOf (word: int64) = int (word >>> 9) &&& 511
let private levelOf (word: int64) = int word &&& 511

let valid word characters =
    let kind = kindOf word
    let scale = scaleOf word
    let w = widthOf word
    let h = heightOf word
    let struct (minW, minH) = Controls.measure kind scale (characters * 8) 16
    word >= 0L && word < (1L <<< 52) && validKind kind scale && levelOf word <= Motion.full &&
    w > 0 && w >= minW && h >= minH && leftOf word + w <= 320 && topOf word + h <= 144 &&
    (kind <> Controls.checkbox || (w = minW && h = minH))

let control word characters plot ink =
    let x = leftOf word
    let y = topOf word
    let pixel px py color = plot (x + px) (y + py) color
    let text px py color = ink (x + px) (y + py) color
    Controls.paint (kindOf word) (scaleOf word) (widthOf word) (heightOf word) (characters * 8) 16
        (levelOf word) (rounded pixel) (line pixel) text
