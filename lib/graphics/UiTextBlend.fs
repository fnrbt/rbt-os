module UiTextBlend

/// Both the brush and native surface are XRGB. Premultiply the brush by
/// the glyph's 8-bit coverage before the renderer's source-over operation.
let blend (color: int) (background: int) (coverage: int) =
    let inline channel shift = (((color >>> shift) &&& 255) * coverage + 127) / 255
    let source = (coverage <<< 24) ||| (channel 16 <<< 16) ||| (channel 8 <<< 8) ||| channel 0
    int (Rbt.Renderer.PixelRaster.blend (uint32 source) (uint32 background)) &&& 0xffffff
