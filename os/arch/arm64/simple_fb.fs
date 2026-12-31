/// FDT `simple-framebuffer` Day-1 Bare-Metal Display Handoff (RK3588 / Pi 5 / M1–M3).
///
/// Discovers the pre-initialized U-Boot / UEFI GOP `simple-framebuffer` node in the FDT and
/// blits dirty XRGB8888 rectangles from `ArmDesktop`'s backbuffer directly to hardware scanout
/// memory (converting `x8r8g8b8`, `x8b8g8r8`, or `r5g6b5` as advertised) with non-coherent
/// ARM64 cache maintenance.
///
/// Descriptor layout (64 bytes, 8-byte aligned):
///   +0  FbBase    (uint64): translated CPU physical address of hardware framebuffer
///   +8  FbSize    (uint64): hardware framebuffer byte size
///   +16 FbWidth   (uint64): width in pixels
///   +24 FbHeight  (uint64): height in pixels
///   +32 FbStride  (uint64): bytes per scanline
///   +40 FbFormat  (uint64): ArmFdtRanges.SimpleFbFmt*
///
/// Freestanding subset: uint64/bool scalars, while/if, direct calls only. Zero heap or globals.
module ArmSimpleFb

[<Literal>]
let DescBase = 0UL
[<Literal>]
let DescSize = 8UL
[<Literal>]
let DescWidth = 16UL
[<Literal>]
let DescHeight = 24UL
[<Literal>]
let DescStride = 32UL
[<Literal>]
let DescFormat = 40UL

let private rd32 (at: uint64) : uint64 =
    uint64 (Addr.kRd32 (Addr.kptrOf (int64 at)) 0<bytes>) &&& 0xFFFFFFFFUL

let private rd64 (at: uint64) : uint64 =
    uint64 (Addr.kRd64 (Addr.kptrOf (int64 at)) 0<bytes>)

let private wr16 (at: uint64) (v: uint64) : unit =
    Addr.kWr16 (Addr.kptrOf (int64 at)) 0<bytes> (int v)

let private wr32 (at: uint64) (v: uint64) : unit =
    Addr.kWr32 (Addr.kptrOf (int64 at)) 0<bytes> (int v)

let private wr64 (at: uint64) (v: uint64) : unit =
    Addr.kWr64 (Addr.kptrOf (int64 at)) 0<bytes> (int64 v)

let bytesPerPixel (fmt: uint64) : uint64 =
    if fmt = ArmFdtRanges.SimpleFbFmtXrgb8888 || fmt = ArmFdtRanges.SimpleFbFmtXbgr8888 then 4UL
    elif fmt = ArmFdtRanges.SimpleFbFmtRgb565 then 2UL
    else 0UL

/// Convert little-endian XRGB8888 (`0xFFRRGGBB`) pixel into the target `simple-framebuffer` format.
let convertPixel (fmt: uint64) (xrgb: uint64) : uint64 =
    if fmt = ArmFdtRanges.SimpleFbFmtXrgb8888 then xrgb
    elif fmt = ArmFdtRanges.SimpleFbFmtXbgr8888 then
        let r = (xrgb >>> 16) &&& 0xFFUL
        let g = (xrgb >>> 8) &&& 0xFFUL
        let b = xrgb &&& 0xFFUL
        0xFF000000UL ||| (b <<< 16) ||| (g <<< 8) ||| r
    elif fmt = ArmFdtRanges.SimpleFbFmtRgb565 then
        let r5 = (xrgb >>> 19) &&& 0x1FUL
        let g6 = (xrgb >>> 10) &&& 0x3FUL
        let b5 = (xrgb >>> 3) &&& 0x1FUL
        (r5 <<< 11) ||| (g6 <<< 5) ||| b5
    else 0UL

/// Validate `simple-framebuffer` geometry and populate 64-byte descriptor at `outDesc`.
let probe (dtb: uint64) (bound: uint64) (outDesc: uint64) : bool =
    if dtb = 0UL || bound = 0UL || outDesc = 0UL then false
    else
        let fbBase = ArmFdtRanges.simpleFbBase dtb bound
        let fbSize = ArmFdtRanges.simpleFbSize dtb bound
        let w = ArmFdtRanges.simpleFbWidth dtb bound
        let h = ArmFdtRanges.simpleFbHeight dtb bound
        let stride = ArmFdtRanges.simpleFbStride dtb bound
        let fmt = ArmFdtRanges.simpleFbFormat dtb bound
        let bpp = bytesPerPixel fmt
        if fbBase = 0UL || bpp = 0UL || w < 320UL || h < 200UL || w > 4096UL || h > 2160UL then false
        elif stride < w * bpp || stride > 65536UL || fbSize < h * stride then false
        else
            wr64 (outDesc + DescBase) fbBase
            wr64 (outDesc + DescSize) fbSize
            wr64 (outDesc + DescWidth) w
            wr64 (outDesc + DescHeight) h
            wr64 (outDesc + DescStride) stride
            wr64 (outDesc + DescFormat) fmt
            true

/// Blit rectangle `(x, y, w, h)` from an XRGB8888 backbuffer (`srcFb`, width `srcW`) to the
/// `simple-framebuffer` described by `desc`, cleaning caches for non-coherent display scanout.
let blitRect
    (desc: uint64) (srcFb: uint64) (srcW: uint64)
    (x: uint64) (y: uint64) (w: uint64) (h: uint64) : bool =
    if desc = 0UL || srcFb = 0UL || srcW = 0UL then false
    else
        let fbBase = rd64 (desc + DescBase)
        let fbW = rd64 (desc + DescWidth)
        let fbH = rd64 (desc + DescHeight)
        let stride = rd64 (desc + DescStride)
        let fmt = rd64 (desc + DescFormat)
        let bpp = bytesPerPixel fmt
        if fbBase = 0UL || bpp = 0UL || fbW = 0UL || fbH = 0UL then false
        elif x >= fbW || y >= fbH || w = 0UL || h = 0UL then true
        else
            let cw = if x + w > fbW then fbW - x else w
            let ch = if y + h > fbH then fbH - y else h
            let srcStride = srcW * 4UL
            let mutable row = 0UL
            while row < ch do
                let sy = y + row
                let srcRow = srcFb + sy * srcStride + x * 4UL
                let dstRow = fbBase + sy * stride + x * bpp
                let mutable col = 0UL
                while col < cw do
                    let px = rd32 (srcRow + col * 4UL)
                    if bpp = 4UL then wr32 (dstRow + col * 4UL) (convertPixel fmt px)
                    else wr16 (dstRow + col * 2UL) (convertPixel fmt px)
                    col <- col + 1UL
                row <- row + 1UL
            Mem.kFlushFence ()
            true
