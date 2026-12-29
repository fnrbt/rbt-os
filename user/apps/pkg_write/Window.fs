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
/// Behind the active clause of a composition.
[<Literal>]
let Clause = 0xf3d9c9

[<Struct>]
type Rect = { X: int; Y: int; Width: int; Height: int }
let rect x y w h : Rect = { X = x; Y = y; Width = w; Height = h }

let opaque (rgb: int) = uint32 rgb ||| 0xff000000u

/// The glyphs of one frame that the delivered face lacks, as WindowWire brush, clip and
/// textGlyph words. The host fetches them after Paint and draws them over the frame.
module HostText =
    type T =
        { mutable Words: int64[]
          mutable Count: int
          mutable Brush: int64
          mutable Clip: int64 }

    let create () : T = { Words = Array.zeroCreate<int64> 64; Count = 0; Brush = -1L; Clip = -1L }

    let clear (t: T) =
        t.Count <- 0
        t.Brush <- -1L
        t.Clip <- -1L

    let private emit (t: T) (word: int64) =
        if t.Count = t.Words.Length then
            let larger = Array.zeroCreate<int64> (t.Count * 2)
            for i = 0 to t.Count - 1 do larger.[i] <- t.Words.[i]
            t.Words <- larger
        t.Words.[t.Count] <- word
        t.Count <- t.Count + 1

    /// Clip is a clipTag word inside the surface. The host rejects a frame with more than
    /// maxCommands words, so any glyphs beyond that are left out.
    let glyph (t: T) (clip: int64) rgb x y scalar =
        if t.Count + 3 <= WindowWire.maxCommands then
            if clip <> t.Clip then
                t.Clip <- clip
                emit t clip
            let brush = WindowWire.brush 0u rgb
            if brush <> t.Brush then
                t.Brush <- brush
                emit t brush
            let valid = if WindowWire.validScalar scalar then scalar else 0xfffd
            emit t (WindowWire.pair WindowWire.textGlyphTag x y valid)

module Canvas =
    /// Clip edges are in target pixels; Left and Top translate local coordinates.
    type T = { Target: Framebuffer; Host: HostText.T; X0: int; Y0: int; X1: int; Y1: int; Left: int; Top: int }

    let create (target: Framebuffer) (host: HostText.T) : T =
        { Target = target; Host = host; X0 = 0; Y0 = 0; X1 = target.W; Y1 = target.H; Left = 0; Top = 0 }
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
        | 0xc7e1ff -> Clause
        | 0x285b90 -> Caret // the underline of a composition
        | 0 -> Caret
        | _ -> rgb

    let fill (c: T) (r: Rect) rgb =
        let x0 = max c.X0 (c.Left + r.X)
        let x1 = min c.X1 (c.Left + r.X + r.Width)
        if x1 > x0 then
            let color = opaque (themed rgb)
            for y = max c.Y0 (c.Top + r.Y) to min c.Y1 (c.Top + r.Y + r.Height) - 1 do
                Framebuffer.fill c.Target (y * c.Target.W + x0) (x1 - x0) color

    /// Leave a glyph to the host. y is the top of the row of its strike.
    let hostGlyph (c: T) x y rgb scalar =
        if c.X1 > c.X0 && c.Y1 > c.Y0 then
            let clip = WindowWire.rect WindowWire.clipTag c.X0 c.Y0 (c.X1 - c.X0) (c.Y1 - c.Y0)
            HostText.glyph c.Host clip (if rgb = 0 then Ink else rgb) (c.Left + x) (c.Top + y) scalar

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
