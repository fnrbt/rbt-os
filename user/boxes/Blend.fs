module Blend

// One premultiplied source pixel over one destination pixel.
let main () =
    let pair = Port.input ()
    int64 (Rbt.Renderer.PixelRaster.blend (uint32 (pair >>> 32)) (uint32 pair)) &&& 0xFFFFFFFFL
