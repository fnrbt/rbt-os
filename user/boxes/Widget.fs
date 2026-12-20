/// Immediate XRGB backend shared by the surface provider and managed scenes.
/// The caller supplies a square of Checkbox.side scale pixels, already cleared.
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

// Composite a premultiplied accent over the resting surface once per frame.
let private face level =
    let alpha = (level * 255 + Checkbox.full / 2) / Checkbox.full
    let channel n = (n * alpha + 127) / 255
    let src = (uint32 alpha <<< 24) ||| (uint32 (channel 0x5C) <<< 16) |||
              (uint32 (channel 0x9A) <<< 8) ||| uint32 (channel 0xE8)
    int (PixelRaster.blend src 0xFF2C2E34u &&& 0xFFFFFFu)

let paint scale level (plot: int -> int -> int -> unit) =
    let fill side radius progress =
        let color = face progress
        // Pixel centers in doubled coordinates; no floating point required.
        let distance p = max 0 (2 * (radius - min p (side - 1 - p)) - 1)
        let limit = 4 * radius * radius
        for y = 0 to side - 1 do
            let dy = distance y
            for x = 0 to side - 1 do
                let dx = distance x
                if dx * dx + dy * dy <= limit then plot x y color
    let stroke x0 y0 x1 y1 width () =
        PixelRaster.line x0 y0 x1 y1 (width / 2) (fun x y -> plot x y 0xF8FAFD)
    Checkbox.paintAt scale level fill stroke
