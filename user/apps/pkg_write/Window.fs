/// The part of lib/graphics/Window.fs that Wisp's native controls draw on, backed
/// by a framebuffer in this heap instead of a command stream.
module Window

open Rbt.Renderer

[<Literal>]
let Paper = 0xfbf8f1
[<Literal>]
let Ink = 0x2d2923
[<Literal>]
let Caret = 0xb0552f
[<Literal>]
let Selection = 0xecdcbc

[<Struct>]
type Rect = { X: int; Y: int; Width: int; Height: int }
let rect x y w h : Rect = { X = x; Y = y; Width = w; Height = h }

let opaque (rgb: int) = uint32 rgb ||| 0xff000000u

module Canvas =
    /// Clip edges are in target pixels; Left and Top translate local coordinates.
    type T = { Target: Framebuffer; X0: int; Y0: int; X1: int; Y1: int; Left: int; Top: int }

    let create (target: Framebuffer) : T =
        { Target = target; X0 = 0; Y0 = 0; X1 = target.W; Y1 = target.H; Left = 0; Top = 0 }
    let translate (c: T) x y : T = { c with Left = c.Left + x; Top = c.Top + y }
    let clip (c: T) (r: Rect) : T =
        let x = c.Left + r.X
        let y = c.Top + r.Y
        { c with X0 = max c.X0 x; Y0 = max c.Y0 y; X1 = min c.X1 (x + r.Width); Y1 = min c.Y1 (y + r.Height) }

    // The widget paints in Tk's palette. Its only black fill inside the clip is the caret.
    let private themed rgb =
        match rgb with
        | 0xffffff -> Paper
        | 0xc3c3c3 -> Selection
        | 0 -> Caret
        | _ -> rgb

    let fill (c: T) (r: Rect) rgb =
        let x0 = max c.X0 (c.Left + r.X)
        let x1 = min c.X1 (c.Left + r.X + r.Width)
        if x1 > x0 then
            let color = opaque (themed rgb)
            for y = max c.Y0 (c.Top + r.Y) to min c.Y1 (c.Top + r.Y + r.Height) - 1 do
                Framebuffer.fill c.Target (y * c.Target.W + x0) (x1 - x0) color

    /// Same coverage curve and rounding as Raster.blitGlyphSolid, but clipped.
    let glyph (c: T) x y rgb (bmp: Raster.GlyphBitmap) =
        let ink = if rgb = 0 then Ink else rgb
        let color = opaque ink
        let curve = 256 * Raster.TextCoverage.row (Color.rgb (byte (ink >>> 16)) (byte (ink >>> 8)) (byte ink))
        let px = c.Target.Px
        let left = c.Left + x + bmp.BearingX
        let top = c.Top + y + bmp.BearingY
        for row = max 0 (c.Y0 - top) to min bmp.H (c.Y1 - top) - 1 do
            let line = (top + row) * c.Target.W + left
            for col = max 0 (c.X0 - left) to min bmp.W (c.X1 - left) - 1 do
                let a = bmp.Alpha.[row * bmp.W + col]
                if a > 0uy then
                    let source = PixelRaster.tint color (Raster.TextCoverage.alpha curve 255uy a)
                    px.[line + col] <- PixelRaster.blend source px.[line + col]
