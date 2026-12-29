/// Native raster adapter for the shared candidate widget. Layout and styling
/// belong to Rbt.Ime.CandidateView; this only supplies its three primitives.
module Candidate

let private glyphHeight = 16

// Unpaired surrogates become '?'. Only a valid pair yields >= 0x10000.
let private scalarAt (s: string) (i: int) : int =
    let high = int s.[i]
    if high < 0xd800 || high > 0xdfff then high
    else
        let low = if high <= 0xdbff && i + 1 < s.Length then int s.[i + 1] else 0
        if low >= 0xdc00 && low <= 0xdfff then
            0x10000 + ((high - 0xd800) <<< 10) + (low - 0xdc00)
        else 63

let private units (scalar: int) : int = if scalar >= 0x10000 then 2 else 1

let private textWidth (s: string) : int =
    let mutable i = 0
    let mutable width = 0
    while i < s.Length do
        let scalar = scalarAt s i
        width <- width + UiTextMetrics.advance scalar
        i <- i + units scalar
    width

// Glyph coordinates are unsigned on the wire and a glyph cannot be split, so
// only emit those whose nominal row lies entirely inside the panel.
let private drawText (left: int) (y: int) (maxWidth: int) (maxHeight: int) (rgb: int) (s: string) (glyph: int -> int -> int -> int -> unit) : unit =
    if y >= 0 && y + glyphHeight <= maxHeight then
        let mutable i = 0
        let mutable x = left
        while i < s.Length do
            let scalar = scalarAt s i
            let next = x + UiTextMetrics.advance scalar
            if next > maxWidth then i <- s.Length
            else
                if x >= 0 then glyph x y scalar rgb
                x <- next
                i <- i + units scalar

// Fill coordinates are unsigned on the wire, so clip before emitting.
let private span (x: int) (y: int) (w: int) (h: int) (maxWidth: int) (maxHeight: int) (rgb: int) (fill: int -> int -> int -> int -> int -> unit) : unit =
    let x0 = if x < 0 then 0 else x
    let y0 = if y < 0 then 0 else y
    let x1 = if x + w > maxWidth then maxWidth else x + w
    let y1 = if y + h > maxHeight then maxHeight else y + h
    if x1 > x0 && y1 > y0 then fill x0 y0 (x1 - x0) (y1 - y0) rgb

let private rounded (x: int) (y: int) (w: int) (h: int) (radius: int) (maxWidth: int) (maxHeight: int) (rgb: int) (fill: int -> int -> int -> int -> int -> unit) : unit =
    if w > 0 && h > 0 then
        let half = if w < h then w / 2 else h / 2
        let r = if radius < 0 then 0 elif radius > half then half else radius
        let mutable inset = r
        let mutable row = 0
        // Test pixel centers in half-pixel units; merge rows of equal inset.
        while row < r do
            let start = row
            let dy = 2 * (r - row) - 1
            while inset > 0 && (2 * (r - inset) + 1) * (2 * (r - inset) + 1) + dy * dy <= 4 * r * r do
                inset <- inset - 1
            row <- row + 1
            let mutable same = true
            while same && row < r do
                let dx = 2 * (r - inset) + 1
                let nextDy = 2 * (r - row) - 1
                if inset > 0 && dx * dx + nextDy * nextDy <= 4 * r * r then same <- false
                else row <- row + 1
            span (x + inset) (y + start) (w - 2 * inset) (row - start) maxWidth maxHeight rgb fill
            span (x + inset) (y + h - row) (w - 2 * inset) (row - start) maxWidth maxHeight rgb fill
        span x (y + r) w (h - 2 * r) maxWidth maxHeight rgb fill

/// Paints at the origin in device pixels and returns the panel's size. Pixels
/// outside its rounded corners are left to the caller. Glyphs are emitted as
/// x, y, scalar, rgb, where y is the top of the nominal 16-pixel row.
let draw (items: string[]) (itemCount: int) (selected: int) (reading: string) (maxWidth: int) (maxHeight: int) (fill: int -> int -> int -> int -> int -> unit) (glyph: int -> int -> int -> int -> unit) : struct (int * int) =
    let measure (_size: int) (s: string) : int = textWidth s
    let fillRounded (x: int) (y: int) (w: int) (h: int) (radius: int) (rgb: int) : unit =
        rounded x y w h radius maxWidth maxHeight rgb fill
    let text (x: int) (y: int) (_size: int) (rgb: int) (s: string) : unit =
        drawText x y maxWidth maxHeight rgb s glyph
    Rbt.Ime.CandidateView.paintLocal items itemCount selected reading 1 maxWidth maxHeight measure fillRounded text
