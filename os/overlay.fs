module Overlay

open Rbt.Renderer

// Renderer surfaces are premultiplied; scanout and parent grants are XRGB.
// Only this call borrows the raw destination, never a managed array address.
let blit (target: int64) stride bx0 by0 bx1 by1 x y (src: Framebuffer) =
    let x0 = max bx0 x
    let x1 = min bx1 (x + src.W)
    let y0 = max by0 y
    let y1 = min by1 (y + src.H)
    if x0 < x1 && y0 < y1 then
        for row = y0 to y1 - 1 do
            let start = (row - y) * src.W - x
            let dst = kAdd (kptrOf target) (row * stride * 1<bytes>)
            for col = x0 to x1 - 1 do
                let p = src.Px.[start + col]
                if p <> 0u then
                    let offset = col * 4<bytes>
                    let value = if p >>> 24 = 255u then p else PixelRaster.blend p (uint32 (kRd32 dst offset))
                    kWr32 dst offset (int value)
