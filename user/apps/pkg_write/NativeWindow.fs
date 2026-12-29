/// Wisp's glyph primitives over the shared glyph cache. y is the top of the row.
module Rbt.Platform.NativeWindow

open Rbt.Renderer

let advance scalar = UiTextMetrics.advance scalar

let glyph canvas x y color scalar =
    if UiTextMetrics.hosted scalar then
        // Both strikes share a baseline, not the top of their rows.
        Window.Canvas.hostGlyph canvas x (y + UiTextMetrics.baseline - UiTextMetrics.hostBaseline) color scalar
    else
        match Raster.getCachedGlyphBitmap (UiTextMetrics.font ()) (UiTextMetrics.glyph scalar) UiTextMetrics.size 0 0 4 with
        | Some bitmap -> Window.Canvas.glyph canvas x (y + UiTextMetrics.baseline) color bitmap
        | None -> ()
