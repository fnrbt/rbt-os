/// Pure-F# Direct2D (`d2d1.dll`) inside `rbt_nt.dll`, backed by
/// `Rbt.Renderer.PixelRaster` and off-heap `EnvironmentBuffers` (`EnvBuf.BufRef`).
///
/// Architectural guarantees:
/// 1. 100% pure F# compiled directly by pinned `rbtc` into `rbt_nt.dll`.
/// 2. ALL render target & bitmap pixel buffers live OFF-HEAP in `EnvBuf.BufRef`
///    (premultiplied BGRA32, zero pixel bytes on the moving GC heap), reclaimed
///    deterministically on COM `Release()` with cleaner-first safety.
/// 3. `ID2D1RenderTarget::DrawTextLayout` reads `Rbt.Nt.DWrite.tryGetManagedTextLayout`
///    DIRECTLY in the unified `rbt_nt.dll` heap with zero marshaling or copies!
module Rbt.Nt.D2D1

open System
open System.Runtime.InteropServices
open EnvironmentBuffers
open Rbt.Renderer.PixelRaster
open Rbt.Nt.D2dNativeMem
open Rbt.Nt.DWrite
#if RBT_NT
open Rbt.Stdlib.Trig
#endif

// ---- Direct2D IIDs (exact d2d1.h GUIDs) -------------------------------------

let IID_ID2D1Resource               = makeGuid 0x2cd90691u 0x12e2us 0x11dcus 0x9fuy 0xeduy 0x00uy 0x11uy 0x43uy 0xa0uy 0x55uy 0xf9uy
let IID_ID2D1Image                  = makeGuid 0x65019f75u 0x8da2us 0x497cus 0xb3uy 0x2cuy 0xdfuy 0xa3uy 0x4euy 0x48uy 0xeduy 0xe6uy
let IID_ID2D1Bitmap                 = makeGuid 0xa2296057u 0xea42us 0x4099us 0x98uy 0x3buy 0x53uy 0x9fuy 0xb6uy 0x50uy 0x54uy 0x26uy
let IID_ID2D1Brush                  = makeGuid 0x2cd906a8u 0x12e2us 0x11dcus 0x9fuy 0xeduy 0x00uy 0x11uy 0x43uy 0xa0uy 0x55uy 0xf9uy
let IID_ID2D1SolidColorBrush        = makeGuid 0x2cd906a9u 0x12e2us 0x11dcus 0x9fuy 0xeduy 0x00uy 0x11uy 0x43uy 0xa0uy 0x55uy 0xf9uy
let IID_ID2D1GradientStopCollection = makeGuid 0x2cd906a7u 0x12e2us 0x11dcus 0x9fuy 0xeduy 0x00uy 0x11uy 0x43uy 0xa0uy 0x55uy 0xf9uy
let IID_ID2D1LinearGradientBrush    = makeGuid 0x2cd906abu 0x12e2us 0x11dcus 0x9fuy 0xeduy 0x00uy 0x11uy 0x43uy 0xa0uy 0x55uy 0xf9uy
let IID_ID2D1RenderTarget           = makeGuid 0x2cd90694u 0x12e2us 0x11dcus 0x9fuy 0xeduy 0x00uy 0x11uy 0x43uy 0xa0uy 0x55uy 0xf9uy
let IID_ID2D1BitmapRenderTarget     = makeGuid 0x2cd90695u 0x12e2us 0x11dcus 0x9fuy 0xeduy 0x00uy 0x11uy 0x43uy 0xa0uy 0x55uy 0xf9uy
let IID_ID2D1HwndRenderTarget       = makeGuid 0x2cd90698u 0x12e2us 0x11dcus 0x9fuy 0xeduy 0x00uy 0x11uy 0x43uy 0xa0uy 0x55uy 0xf9uy
let IID_ID2D1Geometry               = makeGuid 0x2cd906a1u 0x12e2us 0x11dcus 0x9fuy 0xeduy 0x00uy 0x11uy 0x43uy 0xa0uy 0x55uy 0xf9uy
let IID_ID2D1RectangleGeometry      = makeGuid 0x2cd906a2u 0x12e2us 0x11dcus 0x9fuy 0xeduy 0x00uy 0x11uy 0x43uy 0xa0uy 0x55uy 0xf9uy
let IID_ID2D1RoundedRectangleGeometry = makeGuid 0x2cd906a3u 0x12e2us 0x11dcus 0x9fuy 0xeduy 0x00uy 0x11uy 0x43uy 0xa0uy 0x55uy 0xf9uy
let IID_ID2D1EllipseGeometry        = makeGuid 0x2cd906a4u 0x12e2us 0x11dcus 0x9fuy 0xeduy 0x00uy 0x11uy 0x43uy 0xa0uy 0x55uy 0xf9uy
let IID_ID2D1Factory                = makeGuid 0x06152247u 0x6f50us 0x465aus 0x92uy 0x45uy 0x11uy 0x8buy 0xfduy 0x3buy 0x60uy 0x07uy

let [<Literal>] DXGI_FORMAT_B8G8R8A8_UNORM = 87u
let [<Literal>] D2D1_ALPHA_MODE_PREMULTIPLIED = 1u
let [<Literal>] D2D1_EXTEND_MODE_CLAMP = 0
let [<Literal>] D2D1_EXTEND_MODE_WRAP = 1
let [<Literal>] D2D1_EXTEND_MODE_MIRROR = 2

// ---- Math & Geometry Types --------------------------------------------------

type ColorF = { R: float; G: float; B: float; A: float }

type Matrix3x2 =
    { M11: float; M12: float
      M21: float; M22: float
      Dx: float;  Dy: float }

let identityMatrix : Matrix3x2 =
    { M11 = 1.0; M12 = 0.0; M21 = 0.0; M22 = 1.0; Dx = 0.0; Dy = 0.0 }

let inline transformPt (m: Matrix3x2) (x: float) (y: float) : float * float =
    (x * m.M11 + y * m.M21 + m.Dx, x * m.M12 + y * m.M22 + m.Dy)

let matrixDet (m: Matrix3x2) : float = m.M11 * m.M22 - m.M12 * m.M21

let tryInvertMatrix (m: Matrix3x2) : Matrix3x2 option =
    let det = matrixDet m
    if abs det < 1e-12 then None
    else
        let inv = 1.0 / det
        Some { M11 =  m.M22 * inv
               M12 = -m.M12 * inv
               M21 = -m.M21 * inv
               M22 =  m.M11 * inv
               Dx  = (m.M21 * m.Dy - m.M22 * m.Dx) * inv
               Dy  = (m.M12 * m.Dx - m.M11 * m.Dy) * inv }

let isIdentity (m: Matrix3x2) : bool =
    m.M11 = 1.0 && m.M12 = 0.0 && m.M21 = 0.0 && m.M22 = 1.0 && m.Dx = 0.0 && m.Dy = 0.0

let private readColorF (addr: int64) : ColorF =
    { R = readF32 addr
      G = readF32 (addr + 4L)
      B = readF32 (addr + 8L)
      A = readF32 (addr + 12L) }

let private writeColorF (addr: int64) (c: ColorF) : unit =
    writeF32 addr c.R
    writeF32 (addr + 4L) c.G
    writeF32 (addr + 8L) c.B
    writeF32 (addr + 12L) c.A

let private readMatrix3x2 (addr: int64) : Matrix3x2 =
    { M11 = readF32 addr
      M12 = readF32 (addr + 4L)
      M21 = readF32 (addr + 8L)
      M22 = readF32 (addr + 12L)
      Dx  = readF32 (addr + 16L)
      Dy  = readF32 (addr + 20L) }

let private writeMatrix3x2 (addr: int64) (m: Matrix3x2) : unit =
    writeF32 addr m.M11
    writeF32 (addr + 4L) m.M12
    writeF32 (addr + 8L) m.M21
    writeF32 (addr + 12L) m.M22
    writeF32 (addr + 16L) m.Dx
    writeF32 (addr + 20L) m.Dy

let inline private clamp01 (v: float) : float =
    if v < 0.0 then 0.0 elif v > 1.0 then 1.0 else v

let inline private toByte (v: float) : uint32 =
    let c = clamp01 v
    uint32 (int (round (c * 255.0)))

/// Pack straight ColorF + brush opacity into premultiplied BGRA32 uint32 (`Rbt.Renderer.PixelRaster` format).
let colorToPremulBgra (c: ColorF) (opacity: float) : uint32 =
    let a = clamp01 (c.A * opacity)
    let b = toByte (c.B * a)
    let g = toByte (c.G * a)
    let r = toByte (c.R * a)
    let ab = toByte a
    b ||| (g <<< 8) ||| (r <<< 16) ||| (ab <<< 24)

// ---- Managed D2D1 State Objects ---------------------------------------------

type GradientStop = { Position: float; Color: ColorF }

type GradientStopsState =
    { Stops: GradientStop[]
      Gamma: int
      ExtendMode: int }

type BrushKind =
    | BrushSolid of ColorF
    | BrushLinearGradient of startX: float * startY: float * endX: float * endY: float * stops: GradientStopsState

type BrushState =
    { mutable Opacity: float
      mutable Transform: Matrix3x2
      mutable Kind: BrushKind
      mutable StopsComPtr: int64 }

type BitmapState =
    { Width: int
      Height: int
      Stride: int
      mutable DpiX: float
      mutable DpiY: float
      Pixels: BufRef }

type ClipRect = { Left: int; Top: int; Right: int; Bottom: int }

type RenderTargetState =
    { Width: int
      Height: int
      Stride: int
      Pixels: BufRef
      Hwnd: int64
      IsBitmapTarget: bool
      mutable DpiX: float
      mutable DpiY: float
      mutable Transform: Matrix3x2
      mutable AntialiasMode: int
      mutable TextAntialiasMode: int
      mutable Tag1: int64
      mutable Tag2: int64
      mutable InDraw: bool
      ClipStack: ResizeArray<ClipRect> }

type GeometryKind =
    | GeomRect of left: float * top: float * right: float * bottom: float
    | GeomRoundedRect of left: float * top: float * right: float * bottom: float * rx: float * ry: float
    | GeomEllipse of cx: float * cy: float * rx: float * ry: float

// ---- Brush Evaluation -------------------------------------------------------

let private evalGradientAt (stops: GradientStopsState) (tRaw: float) : ColorF =
    let arr = stops.Stops
    if arr.Length = 0 then { R = 0.0; G = 0.0; B = 0.0; A = 0.0 }
    elif arr.Length = 1 then arr.[0].Color
    else
        let t =
            match stops.ExtendMode with
            | D2D1_EXTEND_MODE_WRAP ->
                let f = tRaw - floor tRaw
                if f < 0.0 then f + 1.0 else f
            | D2D1_EXTEND_MODE_MIRROR ->
                let p = tRaw - 2.0 * floor (tRaw * 0.5)
                if p > 1.0 then 2.0 - p else p
            | _ -> clamp01 tRaw
        if t <= arr.[0].Position then arr.[0].Color
        elif t >= arr.[arr.Length - 1].Position then arr.[arr.Length - 1].Color
        else
            let mutable idx = 0
            while idx < arr.Length - 2 && t > arr.[idx + 1].Position do
                idx <- idx + 1
            let s0 = arr.[idx]
            let s1 = arr.[idx + 1]
            let span = s1.Position - s0.Position
            let f = if span > 1e-9 then clamp01 ((t - s0.Position) / span) else 0.0
            { R = s0.Color.R + (s1.Color.R - s0.Color.R) * f
              G = s0.Color.G + (s1.Color.G - s0.Color.G) * f
              B = s0.Color.B + (s1.Color.B - s0.Color.B) * f
              A = s0.Color.A + (s1.Color.A - s0.Color.A) * f }

let private sampleBrush (brush: BrushState) (localX: float) (localY: float) : uint32 =
    match brush.Kind with
    | BrushSolid c -> colorToPremulBgra c brush.Opacity
    | BrushLinearGradient (sx, sy, ex, ey, stops) ->
        let dx = ex - sx
        let dy = ey - sy
        let len2 = dx * dx + dy * dy
        let t = if len2 < 1e-12 then 0.0 else ((localX - sx) * dx + (localY - sy) * dy) / len2
        let c = evalGradientAt stops t
        colorToPremulBgra c brush.Opacity

// ---- Off-Heap Pixel Surface Rasterization (Rbt.Renderer.PixelRaster + EnvBuf)

let private currentClip (rt: RenderTargetState) : ClipRect =
    if rt.ClipStack.Count > 0 then rt.ClipStack.[rt.ClipStack.Count - 1]
    else { Left = 0; Top = 0; Right = rt.Width; Bottom = rt.Height }

let inline private blendPixelRaw (baseAddr: int64) (stride: int) (x: int) (y: int) (srcPx: uint32) (cov: byte) : unit =
    if cov > 0uy then
        let tinted = tint srcPx cov
        if tinted <> 0u then
            let off = baseAddr + int64 y * int64 stride + int64 x * 4L
            let dstPx = readU32 off
            let outPx = blend tinted dstPx
            write32 off (int outPx)

let inline private covFromSdf (sd: float) : byte =
    // Exact linear 1-pixel AA ramp around signed distance 0 (negative = inside)
    let a = clamp01 (0.5 - sd)
    byte (int (round (a * 255.0)))

let private computeScreenBounds (rt: RenderTargetState) (x0: float) (y0: float) (x1: float) (y1: float) (pad: float) : ClipRect =
    let clip = currentClip rt
    let m = rt.Transform
    let p0x, p0y = transformPt m (x0 - pad) (y0 - pad)
    let p1x, p1y = transformPt m (x1 + pad) (y0 - pad)
    let p2x, p2y = transformPt m (x0 - pad) (y1 + pad)
    let p3x, p3y = transformPt m (x1 + pad) (y1 + pad)
    let minX = min (min p0x p1x) (min p2x p3x)
    let maxX = max (max p0x p1x) (max p2x p3x)
    let minY = min (min p0y p1y) (min p2y p3y)
    let maxY = max (max p0y p1y) (max p2y p3y)
    { Left = max clip.Left (int (floor minX))
      Top = max clip.Top (int (floor minY))
      Right = min clip.Right (int (ceil maxX))
      Bottom = min clip.Bottom (int (ceil maxY)) }

let private rasterizeSdf (rt: RenderTargetState) (brush: BrushState)
                         (x0: float) (y0: float) (x1: float) (y1: float) (pad: float)
                         (sdf: float -> float -> float) : unit =
    let baseAddr = EnvironmentBuffers.addr rt.Pixels
    if baseAddr <> 0L then
        let bounds = computeScreenBounds rt x0 y0 x1 y1 pad
        if bounds.Left < bounds.Right && bounds.Top < bounds.Bottom then
            match tryInvertMatrix rt.Transform with
            | None -> ()
            | Some inv ->
                let id = isIdentity rt.Transform
                let isSolid, solidPx =
                    match brush.Kind with
                    | BrushSolid c -> (true, colorToPremulBgra c brush.Opacity)
                    | _ -> (false, 0u)
                let stride = rt.Stride
                for py in bounds.Top .. bounds.Bottom - 1 do
                    let sy = float py + 0.5
                    for px in bounds.Left .. bounds.Right - 1 do
                        let sx = float px + 0.5
                        let lx, ly = if id then (sx, sy) else transformPt inv sx sy
                        let d = sdf lx ly
                        if d < 0.5 then
                            let cov = covFromSdf d
                            if cov > 0uy then
                                let src = if isSolid then solidPx else sampleBrush brush lx ly
                                blendPixelRaw baseAddr stride px py src cov

let private clearSurface (rt: RenderTargetState) (c: ColorF) : unit =
    let baseAddr = EnvironmentBuffers.addr rt.Pixels
    if baseAddr <> 0L then
        let px = int (colorToPremulBgra c 1.0)
        let total = rt.Width * rt.Height
        let px64 = (int64 px &&& 0xFFFFFFFFL) ||| ((int64 px &&& 0xFFFFFFFFL) <<< 32)
        let mutable i = 0
        while i + 2 <= total do
            write64 (baseAddr + int64 i * 4L) px64
            i <- i + 2
        if i < total then
            write32 (baseAddr + int64 i * 4L) px

let private sdfRect (l: float) (t: float) (r: float) (b: float) (x: float) (y: float) : float =
    let cx = (l + r) * 0.5
    let cy = (t + b) * 0.5
    let hx = (r - l) * 0.5
    let hy = (b - t) * 0.5
    let qx = abs (x - cx) - hx
    let qy = abs (y - cy) - hy
    let ox = max qx 0.0
    let oy = max qy 0.0
    sqrt (ox * ox + oy * oy) + min (max qx qy) 0.0

let private sdfRoundedRect (l: float) (t: float) (r: float) (b: float) (rxRaw: float) (ryRaw: float) (x: float) (y: float) : float =
    let hx = max 0.0 ((r - l) * 0.5)
    let hy = max 0.0 ((b - t) * 0.5)
    let rad = min (min rxRaw ryRaw) (min hx hy)
    if rad <= 0.001 then sdfRect l t r b x y
    else
        let cx = (l + r) * 0.5
        let cy = (t + b) * 0.5
        let qx = abs (x - cx) - (hx - rad)
        let qy = abs (y - cy) - (hy - rad)
        let ox = max qx 0.0
        let oy = max qy 0.0
        sqrt (ox * ox + oy * oy) + min (max qx qy) 0.0 - rad

let private sdfEllipse (cx: float) (cy: float) (rx: float) (ry: float) (x: float) (y: float) : float =
    if rx <= 1e-6 || ry <= 1e-6 then 1e6
    else
        let px = x - cx
        let py = y - cy
        let nx = px / rx
        let ny = py / ry
        let k0 = sqrt (nx * nx + ny * ny)
        if k0 < 1e-9 then -(min rx ry)
        else
            let gx = px / (rx * rx)
            let gy = py / (ry * ry)
            let k1 = sqrt (gx * gx + gy * gy)
            k0 * (k0 - 1.0) / k1

let private sdfSegment (x0: float) (y0: float) (x1: float) (y1: float) (x: float) (y: float) : float =
    let pax = x - x0
    let pay = y - y0
    let bax = x1 - x0
    let bay = y1 - y0
    let denom = bax * bax + bay * bay
    let h = if denom < 1e-12 then 0.0 else clamp01 ((pax * bax + pay * bay) / denom)
    let dx = pax - bax * h
    let dy = pay - bay * h
    sqrt (dx * dx + dy * dy)

let private fillRectangleImpl (rt: RenderTargetState) (brush: BrushState) (l: float) (t: float) (r: float) (b: float) : unit =
    let x0 = min l r
    let x1 = max l r
    let y0 = min t b
    let y1 = max t b
    if x1 > x0 && y1 > y0 then
        rasterizeSdf rt brush x0 y0 x1 y1 1.5 (sdfRect x0 y0 x1 y1)

let private drawRectangleImpl (rt: RenderTargetState) (brush: BrushState) (l: float) (t: float) (r: float) (b: float) (strokeW: float) : unit =
    let x0 = min l r
    let x1 = max l r
    let y0 = min t b
    let y1 = max t b
    let half = max 0.5 (strokeW * 0.5)
    if x1 >= x0 && y1 >= y0 then
        rasterizeSdf rt brush x0 y0 x1 y1 (half + 1.5) (fun x y -> abs (sdfRect x0 y0 x1 y1 x y) - half)

let private fillRoundedRectImpl (rt: RenderTargetState) (brush: BrushState) (l: float) (t: float) (r: float) (b: float) (rx: float) (ry: float) : unit =
    let x0 = min l r
    let x1 = max l r
    let y0 = min t b
    let y1 = max t b
    if x1 > x0 && y1 > y0 then
        rasterizeSdf rt brush x0 y0 x1 y1 1.5 (sdfRoundedRect x0 y0 x1 y1 rx ry)

let private drawRoundedRectImpl (rt: RenderTargetState) (brush: BrushState) (l: float) (t: float) (r: float) (b: float) (rx: float) (ry: float) (strokeW: float) : unit =
    let x0 = min l r
    let x1 = max l r
    let y0 = min t b
    let y1 = max t b
    let half = max 0.5 (strokeW * 0.5)
    if x1 > x0 && y1 > y0 then
        rasterizeSdf rt brush x0 y0 x1 y1 (half + 1.5) (fun x y -> abs (sdfRoundedRect x0 y0 x1 y1 rx ry x y) - half)

let private fillEllipseImpl (rt: RenderTargetState) (brush: BrushState) (cx: float) (cy: float) (rx: float) (ry: float) : unit =
    if rx > 0.0 && ry > 0.0 then
        rasterizeSdf rt brush (cx - rx) (cy - ry) (cx + rx) (cy + ry) 1.5 (sdfEllipse cx cy rx ry)

let private drawEllipseImpl (rt: RenderTargetState) (brush: BrushState) (cx: float) (cy: float) (rx: float) (ry: float) (strokeW: float) : unit =
    let half = max 0.5 (strokeW * 0.5)
    if rx > 0.0 && ry > 0.0 then
        rasterizeSdf rt brush (cx - rx) (cy - ry) (cx + rx) (cy + ry) (half + 1.5) (fun x y -> abs (sdfEllipse cx cy rx ry x y) - half)

let private drawLineImpl (rt: RenderTargetState) (brush: BrushState) (x0: float) (y0: float) (x1: float) (y1: float) (strokeW: float) : unit =
    let half = max 0.5 (strokeW * 0.5)
    let minX = min x0 x1
    let maxX = max x0 x1
    let minY = min y0 y1
    let maxY = max y0 y1
    // Fast path for axis-aligned or integer solid lines with identity transform via PixelRaster.lineAA,
    // general path via exact SDF for arbitrary transforms / gradients / fractional stroke widths!
    let baseAddr = EnvironmentBuffers.addr rt.Pixels
    if baseAddr <> 0L then
        match brush.Kind with
        | BrushSolid c when isIdentity rt.Transform && abs (strokeW - round strokeW) < 0.05 && strokeW >= 1.0 ->
            let clip = currentClip rt
            let pxCol = colorToPremulBgra c brush.Opacity
            let stride = rt.Stride
            lineAA (int (round x0)) (int (round y0)) (int (round x1)) (int (round y1)) (int (round strokeW)) (fun px py cov ->
                if px >= clip.Left && px < clip.Right && py >= clip.Top && py < clip.Bottom then
                    blendPixelRaw baseAddr stride px py pxCol cov)
        | _ ->
            rasterizeSdf rt brush minX minY maxX maxY (half + 1.5) (fun x y -> sdfSegment x0 y0 x1 y1 x y - half)

let private drawBitmapImpl (rt: RenderTargetState) (bmp: BitmapState)
                           (dstL: float) (dstT: float) (dstR: float) (dstB: float)
                           (srcL: float) (srcT: float) (srcR: float) (srcB: float)
                           (opacity: float) : unit =
    let dstAddr = EnvironmentBuffers.addr rt.Pixels
    let srcAddr = EnvironmentBuffers.addr bmp.Pixels
    if dstAddr <> 0L && srcAddr <> 0L && dstR > dstL && dstB > dstT && srcR > srcL && srcB > srcT then
        let bounds = computeScreenBounds rt dstL dstT dstR dstB 0.5
        match tryInvertMatrix rt.Transform with
        | None -> ()
        | Some inv ->
            let id = isIdentity rt.Transform
            let opByte = byte (int (round (clamp01 opacity * 255.0)))
            let dstW = dstR - dstL
            let dstH = dstB - dstT
            let srcW = srcR - srcL
            let srcH = srcB - srcT
            for py in bounds.Top .. bounds.Bottom - 1 do
                let sy = float py + 0.5
                for px in bounds.Left .. bounds.Right - 1 do
                    let sx = float px + 0.5
                    let lx, ly = if id then (sx, sy) else transformPt inv sx sy
                    if lx >= dstL && lx < dstR && ly >= dstT && ly < dstB then
                        let u = (lx - dstL) / dstW
                        let v = (ly - dstT) / dstH
                        let bx = max 0 (min (bmp.Width - 1) (int (floor (srcL + u * srcW))))
                        let by = max 0 (min (bmp.Height - 1) (int (floor (srcT + v * srcH))))
                        let spx = readU32 (srcAddr + int64 by * int64 bmp.Stride + int64 bx * 4L)
                        blendPixelRaw dstAddr rt.Stride px py spx opByte

/// Directly renders a managed `Rbt.Nt.DWrite.TextLayoutState` into the off-heap `EnvBuf` target!
let drawManagedTextLayout (rt: RenderTargetState) (originX: float) (originY: float)
                          (layout: TextLayoutState) (defaultBrush: BrushState) : unit =
    let baseAddr = EnvironmentBuffers.addr rt.Pixels
    if baseAddr <> 0L then
        computeLayout layout
        let clip = currentClip rt
        let m = rt.Transform
        let stride = rt.Stride
        let isSolid, solidPx =
            match defaultBrush.Kind with
            | BrushSolid c -> (true, colorToPremulBgra c defaultBrush.Opacity)
            | _ -> (false, 0u)

        for li in 0 .. layout.Lines.Length - 1 do
            let ln = layout.Lines.[li]
            let lineX = originX + ln.Left
            let baselineY = originY + ln.Top + ln.Baseline
            let scale = ln.FontSize / float ln.Face.UnitsPerEm
            let mutable underStart = -1.0
            let mutable strikeStart = -1.0

            let flushDecorations (endX: float) =
                if underStart >= 0.0 then
                    let uY = baselineY - float ln.Face.UnderlinePosition * scale
                    let uH = max 1.0 (float ln.Face.UnderlineThickness * scale)
                    fillRectangleImpl rt defaultBrush underStart uY endX (uY + uH)
                    underStart <- -1.0
                if strikeStart >= 0.0 then
                    let sY = baselineY - float ln.Face.StrikethroughPosition * scale
                    let sH = max 1.0 (float ln.Face.StrikethroughThickness * scale)
                    fillRectangleImpl rt defaultBrush strikeStart sY endX (sY + sH)
                    strikeStart <- -1.0

            for ci in 0 .. ln.Clusters.Length - 1 do
                let cl = ln.Clusters.[ci]
                let gx = lineX + cl.X
                let hasU = hasUnderlineAt layout cl.CharIndex
                let hasS = hasStrikethroughAt layout cl.CharIndex
                if hasU && underStart < 0.0 then underStart <- gx
                elif not hasU && underStart >= 0.0 then
                    let uY = baselineY - float ln.Face.UnderlinePosition * scale
                    let uH = max 1.0 (float ln.Face.UnderlineThickness * scale)
                    fillRectangleImpl rt defaultBrush underStart uY gx (uY + uH)
                    underStart <- -1.0
                if hasS && strikeStart < 0.0 then strikeStart <- gx
                elif not hasS && strikeStart >= 0.0 then
                    let sY = baselineY - float ln.Face.StrikethroughPosition * scale
                    let sH = max 1.0 (float ln.Face.StrikethroughThickness * scale)
                    fillRectangleImpl rt defaultBrush strikeStart sY gx (sY + sH)
                    strikeStart <- -1.0

                if not cl.IsWhitespace && not cl.IsNewline then
                    let bmp = rasterizeGlyph ln.Face cl.GlyphId ln.FontSize
                    if bmp.Width > 0 && bmp.Height > 0 then
                        let penX, penY = transformPt m gx baselineY
                        let dstX0 = int (round penX) + bmp.BearingX
                        let dstY0 = int (round penY) - bmp.BearingY
                        for gy in 0 .. bmp.Height - 1 do
                            let py = dstY0 + gy
                            if py >= clip.Top && py < clip.Bottom then
                                let rowOff = gy * bmp.Width
                                for gxi in 0 .. bmp.Width - 1 do
                                    let cov = bmp.Alpha.[rowOff + gxi]
                                    if cov > 0uy then
                                        let px = dstX0 + gxi
                                        if px >= clip.Left && px < clip.Right then
                                            let srcPx =
                                                if isSolid then solidPx
                                                else sampleBrush defaultBrush (gx + float (bmp.BearingX + gxi)) (baselineY - float bmp.BearingY + float gy)
                                            blendPixelRaw baseAddr stride px py srcPx cov
            flushDecorations (lineX + ln.Width)

// ---- Direct2D COM Object Registry -------------------------------------------

let [<Literal>] private KindFactory = 201
let [<Literal>] private KindRenderTarget = 202
let [<Literal>] private KindBitmapRenderTarget = 203
let [<Literal>] private KindHwndRenderTarget = 204
let [<Literal>] private KindSolidBrush = 205
let [<Literal>] private KindGradStops = 206
let [<Literal>] private KindLinearBrush = 207
let [<Literal>] private KindBitmap = 208
let [<Literal>] private KindGeometry = 209

type private D2dObj =
    | D2dFactory
    | D2dRenderTarget of RenderTargetState
    | D2dBrush of BrushState
    | D2dGradStops of GradientStopsState
    | D2dBitmap of BitmapState
    | D2dGeometry of GeometryKind

type private D2dSlot =
    { mutable Alive: bool
      mutable RefCount: int
      mutable ComPtr: int64
      mutable Kind: int
      mutable Obj: D2dObj }

let private d2dSlots = ResizeArray<D2dSlot>()
let private d2dFreeSlots = ResizeArray<int>()

let mutable private vtblFactory = 0L
let mutable private vtblRenderTarget = 0L
let mutable private vtblBitmapRenderTarget = 0L
let mutable private vtblHwndRenderTarget = 0L
let mutable private vtblSolidBrush = 0L
let mutable private vtblGradStops = 0L
let mutable private vtblLinearBrush = 0L
let mutable private vtblBitmap = 0L
let mutable private vtblGeometry = 0L

let mutable private d2dLiveComCount = 0L
let getD2dLiveComCount () : int64 = d2dLiveComCount

let private allocD2dObject (vtbl: int64) (kind: int) (obj: D2dObj) : int64 =
    let slotId =
        if d2dFreeSlots.Count > 0 then
            let last = d2dFreeSlots.Count - 1
            let idx = d2dFreeSlots.[last]
            d2dFreeSlots.RemoveAt(last)
            idx
        else
            d2dSlots.Add({ Alive = false; RefCount = 0; ComPtr = 0L; Kind = 0; Obj = D2dFactory })
            d2dSlots.Count
    let comPtr = allocComHeader vtbl slotId kind
    if comPtr = 0L then
        d2dFreeSlots.Add(slotId)
        0L
    else
        let s = d2dSlots.[slotId - 1]
        s.Alive <- true
        s.RefCount <- 1
        s.ComPtr <- comPtr
        s.Kind <- kind
        s.Obj <- obj
        d2dLiveComCount <- d2dLiveComCount + 1L
        comPtr

let private tryGetD2dSlot (self: int64) : D2dSlot option =
    let sid = comHeaderSlot self
    if sid <= 0 || sid > d2dSlots.Count then None
    else
        let s = d2dSlots.[sid - 1]
        if s.Alive && s.ComPtr = self then Some s else None

let rec private releaseD2dComPtr (self: int64) : uint32 =
    match tryGetD2dSlot self with
    | None -> 0u
    | Some s ->
        s.RefCount <- s.RefCount - 1
        if s.RefCount <= 0 then
            let obj = s.Obj
            let sid = comHeaderSlot self
            s.Alive <- false
            s.ComPtr <- 0L
            s.Obj <- D2dFactory
            freeComHeader self
            d2dFreeSlots.Add(sid)
            d2dLiveComCount <- d2dLiveComCount - 1L
            match obj with
            | D2dRenderTarget rt -> EnvironmentBuffers.release rt.Pixels
            | D2dBitmap bmp -> EnvironmentBuffers.release bmp.Pixels
            | D2dBrush b when b.StopsComPtr <> 0L -> let _ = releaseD2dComPtr b.StopsComPtr in ()
            | _ -> ()
            0u
        else
            uint32 s.RefCount

// ---- Shared IUnknown + ID2D1Resource ----------------------------------------

[<NativeCallable>]
let private d2dQueryInterface (self: int64) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        write64 ppv 0L
        match tryGetD2dSlot self with
        | None -> E_INVALIDARG
        | Some s ->
            let matched =
                if guidEquals riid IID_IUnknown then true
                else
                    match s.Kind with
                    | KindFactory -> guidEquals riid IID_ID2D1Factory
                    | KindRenderTarget ->
                        guidEquals riid IID_ID2D1RenderTarget || guidEquals riid IID_ID2D1Resource
                    | KindBitmapRenderTarget ->
                        guidEquals riid IID_ID2D1BitmapRenderTarget || guidEquals riid IID_ID2D1RenderTarget || guidEquals riid IID_ID2D1Resource
                    | KindHwndRenderTarget ->
                        guidEquals riid IID_ID2D1HwndRenderTarget || guidEquals riid IID_ID2D1RenderTarget || guidEquals riid IID_ID2D1Resource
                    | KindSolidBrush ->
                        guidEquals riid IID_ID2D1SolidColorBrush || guidEquals riid IID_ID2D1Brush || guidEquals riid IID_ID2D1Resource
                    | KindGradStops ->
                        guidEquals riid IID_ID2D1GradientStopCollection || guidEquals riid IID_ID2D1Resource
                    | KindLinearBrush ->
                        guidEquals riid IID_ID2D1LinearGradientBrush || guidEquals riid IID_ID2D1Brush || guidEquals riid IID_ID2D1Resource
                    | KindBitmap ->
                        guidEquals riid IID_ID2D1Bitmap || guidEquals riid IID_ID2D1Image || guidEquals riid IID_ID2D1Resource
                    | KindGeometry ->
                        guidEquals riid IID_ID2D1Geometry || guidEquals riid IID_ID2D1RectangleGeometry
                        || guidEquals riid IID_ID2D1RoundedRectangleGeometry || guidEquals riid IID_ID2D1EllipseGeometry
                        || guidEquals riid IID_ID2D1Resource
                    | _ -> false
            if matched then
                s.RefCount <- s.RefCount + 1
                write64 ppv self
                S_OK
            else
                E_NOINTERFACE

[<NativeCallable>]
let private d2dAddRef (self: int64) : uint32 =
    match tryGetD2dSlot self with
    | Some s -> s.RefCount <- s.RefCount + 1; uint32 s.RefCount
    | None -> 0u

[<NativeCallable>]
let private d2dRelease (self: int64) : uint32 = releaseD2dComPtr self

[<NativeCallable>]
let private d2dStubNotImpl (_self: int64) : int = E_NOTIMPL

[<NativeCallable>]
let private d2dStubVoid (_self: int64) : unit = ()

[<NativeCallable>]
let private resGetFactory (_self: int64) (ppFactory: int64) : unit =
    if ppFactory <> 0L then
        let p = allocD2dObject vtblFactory KindFactory D2dFactory
        write64 ppFactory p

// ---- ID2D1Brush / ID2D1SolidColorBrush / ID2D1LinearGradientBrush -----------

[<NativeCallable>]
let private brushSetOpacity (self: int64) (opacity: float32) : unit =
    match tryGetD2dSlot self with
    | Some { Obj = D2dBrush b } -> b.Opacity <- clamp01 (float opacity)
    | _ -> ()

[<NativeCallable>]
let private brushSetTransform (self: int64) (pMat: int64) : unit =
    if pMat <> 0L then
        match tryGetD2dSlot self with
        | Some { Obj = D2dBrush b } -> b.Transform <- readMatrix3x2 pMat
        | _ -> ()

[<NativeCallable>]
let private brushGetOpacity (self: int64) : float32 =
    match tryGetD2dSlot self with
    | Some { Obj = D2dBrush b } -> float32 b.Opacity
    | _ -> 1.0f

[<NativeCallable>]
let private brushGetTransform (self: int64) (pMat: int64) : unit =
    if pMat <> 0L then
        match tryGetD2dSlot self with
        | Some { Obj = D2dBrush b } -> writeMatrix3x2 pMat b.Transform
        | _ -> ()

[<NativeCallable>]
let private solidBrushSetColor (self: int64) (pColor: int64) : unit =
    if pColor <> 0L then
        match tryGetD2dSlot self with
        | Some { Obj = D2dBrush b } -> b.Kind <- BrushSolid (readColorF pColor)
        | _ -> ()

/// Win64 C ABI: 16-byte struct return `D2D1_COLOR_F` passes hidden sret in RCX, `This` in RDX, returns sret in RAX.
[<NativeCallable>]
let private solidBrushGetColor (retPtr: int64) (self: int64) : int64 =
    if retPtr <> 0L then
        match tryGetD2dSlot self with
        | Some { Obj = D2dBrush { Kind = BrushSolid c } } -> writeColorF retPtr c
        | _ -> writeColorF retPtr { R = 0.0; G = 0.0; B = 0.0; A = 0.0 }
    retPtr

[<NativeCallable>]
let private gradStopsGetCount (self: int64) : uint32 =
    match tryGetD2dSlot self with
    | Some { Obj = D2dGradStops gs } -> uint32 gs.Stops.Length
    | _ -> 0u

[<NativeCallable>]
let private gradStopsGetStops (self: int64) (pStops: int64) (count: uint32) : unit =
    if pStops <> 0L then
        match tryGetD2dSlot self with
        | Some { Obj = D2dGradStops gs } ->
            let n = min (int count) gs.Stops.Length
            for i in 0 .. n - 1 do
                let off = pStops + int64 i * 20L
                writeF32 off gs.Stops.[i].Position
                writeColorF (off + 4L) gs.Stops.[i].Color
        | _ -> ()

[<NativeCallable>]
let private gradStopsGetGamma (self: int64) : int =
    match tryGetD2dSlot self with Some { Obj = D2dGradStops gs } -> gs.Gamma | _ -> 0

[<NativeCallable>]
let private gradStopsGetExtendMode (self: int64) : int =
    match tryGetD2dSlot self with Some { Obj = D2dGradStops gs } -> gs.ExtendMode | _ -> 0

[<NativeCallable>]
let private linBrushSetStartPoint (self: int64) (ptPacked: int64) : unit =
    let sx, sy = unpackF32Pair ptPacked
    match tryGetD2dSlot self with
    | Some { Obj = D2dBrush b } ->
        match b.Kind with
        | BrushLinearGradient (_, _, ex, ey, gs) -> b.Kind <- BrushLinearGradient (sx, sy, ex, ey, gs)
        | _ -> ()
    | _ -> ()

[<NativeCallable>]
let private linBrushSetEndPoint (self: int64) (ptPacked: int64) : unit =
    let ex, ey = unpackF32Pair ptPacked
    match tryGetD2dSlot self with
    | Some { Obj = D2dBrush b } ->
        match b.Kind with
        | BrushLinearGradient (sx, sy, _, _, gs) -> b.Kind <- BrushLinearGradient (sx, sy, ex, ey, gs)
        | _ -> ()
    | _ -> ()

[<NativeCallable>]
let private linBrushGetStartPoint (self: int64) : int64 =
    match tryGetD2dSlot self with
    | Some { Obj = D2dBrush { Kind = BrushLinearGradient (sx, sy, _, _, _) } } -> packF32Pair sx sy
    | _ -> 0L

[<NativeCallable>]
let private linBrushGetEndPoint (self: int64) : int64 =
    match tryGetD2dSlot self with
    | Some { Obj = D2dBrush { Kind = BrushLinearGradient (_, _, ex, ey, _) } } -> packF32Pair ex ey
    | _ -> 0L

[<NativeCallable>]
let private linBrushGetStops (self: int64) (ppStops: int64) : unit =
    if ppStops <> 0L then
        match tryGetD2dSlot self with
        | Some { Obj = D2dBrush b } when b.StopsComPtr <> 0L ->
            let _ = d2dAddRef b.StopsComPtr
            write64 ppStops b.StopsComPtr
        | _ -> write64 ppStops 0L

// ---- ID2D1Bitmap (11 slots) -------------------------------------------------

[<NativeCallable>]
let private bmpGetSize (self: int64) : int64 =
    match tryGetD2dSlot self with
    | Some { Obj = D2dBitmap b } ->
        packF32Pair (float b.Width * 96.0 / b.DpiX) (float b.Height * 96.0 / b.DpiY)
    | _ -> 0L

[<NativeCallable>]
let private bmpGetPixelSize (self: int64) : int64 =
    match tryGetD2dSlot self with
    | Some { Obj = D2dBitmap b } -> packU32Pair (uint32 b.Width) (uint32 b.Height)
    | _ -> 0L

[<NativeCallable>]
let private bmpGetPixelFormat (_self: int64) : int64 =
    packU32Pair DXGI_FORMAT_B8G8R8A8_UNORM D2D1_ALPHA_MODE_PREMULTIPLIED

[<NativeCallable>]
let private bmpGetDpi (self: int64) (pX: int64) (pY: int64) : unit =
    match tryGetD2dSlot self with
    | Some { Obj = D2dBitmap b } ->
        if pX <> 0L then writeF32 pX b.DpiX
        if pY <> 0L then writeF32 pY b.DpiY
    | _ -> ()

[<NativeCallable>]
let private bmpCopyFromMemory (self: int64) (pDstRect: int64) (srcData: int64) (pitch: uint32) : int =
    if srcData = 0L then E_INVALIDARG
    else
        match tryGetD2dSlot self with
        | Some { Obj = D2dBitmap b } ->
            let dstAddr = EnvironmentBuffers.addr b.Pixels
            if dstAddr = 0L then E_FAIL
            else
                let x0, y0, x1, y1 =
                    if pDstRect = 0L then (0, 0, b.Width, b.Height)
                    else (read32 pDstRect, read32 (pDstRect + 4L), read32 (pDstRect + 8L), read32 (pDstRect + 12L))
                if x0 < 0 || y0 < 0 || x1 > b.Width || y1 > b.Height || x1 < x0 || y1 < y0 then E_INVALIDARG
                else
                    let rowBytes = int64 (x1 - x0) * 4L
                    for row in 0 .. (y1 - y0) - 1 do
                        let d = dstAddr + int64 (y0 + row) * int64 b.Stride + int64 x0 * 4L
                        let s = srcData + int64 row * int64 pitch
                        copyMem d s rowBytes
                    S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private bmpCopyFromBitmap (self: int64) (pDstPt: int64) (srcBmpPtr: int64) (pSrcRect: int64) : int =
    match tryGetD2dSlot self, tryGetD2dSlot srcBmpPtr with
    | Some { Obj = D2dBitmap dst }, Some { Obj = D2dBitmap src } ->
        let dx = if pDstPt = 0L then 0 else read32 pDstPt
        let dy = if pDstPt = 0L then 0 else read32 (pDstPt + 4L)
        let sx0, sy0, sx1, sy1 =
            if pSrcRect = 0L then (0, 0, src.Width, src.Height)
            else (read32 pSrcRect, read32 (pSrcRect + 4L), read32 (pSrcRect + 8L), read32 (pSrcRect + 12L))
        let w = min (sx1 - sx0) (dst.Width - dx)
        let h = min (sy1 - sy0) (dst.Height - dy)
        if w > 0 && h > 0 then
            let dAddr = EnvironmentBuffers.addr dst.Pixels
            let sAddr = EnvironmentBuffers.addr src.Pixels
            for row in 0 .. h - 1 do
                copyMem (dAddr + int64 (dy + row) * int64 dst.Stride + int64 dx * 4L)
                        (sAddr + int64 (sy0 + row) * int64 src.Stride + int64 sx0 * 4L)
                        (int64 w * 4L)
        S_OK
    | _ -> E_INVALIDARG

[<NativeCallable>]
let private bmpCopyFromRenderTarget (self: int64) (pDstPt: int64) (rtPtr: int64) (pSrcRect: int64) : int =
    match tryGetD2dSlot self, tryGetD2dSlot rtPtr with
    | Some { Obj = D2dBitmap dst }, Some { Obj = D2dRenderTarget src } ->
        let dx = if pDstPt = 0L then 0 else read32 pDstPt
        let dy = if pDstPt = 0L then 0 else read32 (pDstPt + 4L)
        let sx0, sy0, sx1, sy1 =
            if pSrcRect = 0L then (0, 0, src.Width, src.Height)
            else (read32 pSrcRect, read32 (pSrcRect + 4L), read32 (pSrcRect + 8L), read32 (pSrcRect + 12L))
        let w = min (sx1 - sx0) (dst.Width - dx)
        let h = min (sy1 - sy0) (dst.Height - dy)
        if w > 0 && h > 0 then
            let dAddr = EnvironmentBuffers.addr dst.Pixels
            let sAddr = EnvironmentBuffers.addr src.Pixels
            for row in 0 .. h - 1 do
                copyMem (dAddr + int64 (dy + row) * int64 dst.Stride + int64 dx * 4L)
                        (sAddr + int64 (sy0 + row) * int64 src.Stride + int64 sx0 * 4L)
                        (int64 w * 4L)
        S_OK
    | _ -> E_INVALIDARG

// ---- ID2D1RenderTarget (slots 4..56) ----------------------------------------

let private tryGetRt (self: int64) : RenderTargetState option =
    match tryGetD2dSlot self with
    | Some { Obj = D2dRenderTarget rt } -> Some rt
    | _ -> None

let private tryGetBrush (ptr: int64) : BrushState option =
    match tryGetD2dSlot ptr with
    | Some { Obj = D2dBrush b } -> Some b
    | _ -> None

let private createOffscreenRenderTarget (w: int) (h: int) (hwnd: int64) (isBitmapTarget: bool) : Result<int64, int> =
    if w <= 0 || h <= 0 || w > 16384 || h > 16384 then Error E_INVALIDARG
    else
        let stride = w * 4
        let bytes = int64 stride * int64 h
        match EnvironmentBuffers.allocRaw bytes with
        | None -> Error E_OUTOFMEMORY
        | Some buf ->
            let rt : RenderTargetState =
                { Width = w
                  Height = h
                  Stride = stride
                  Pixels = buf
                  Hwnd = hwnd
                  IsBitmapTarget = isBitmapTarget
                  DpiX = 96.0
                  DpiY = 96.0
                  Transform = identityMatrix
                  AntialiasMode = 0
                  TextAntialiasMode = 0
                  Tag1 = 0L
                  Tag2 = 0L
                  InDraw = false
                  ClipStack = ResizeArray<ClipRect>() }
            let vtbl, kind =
                if isBitmapTarget then (vtblBitmapRenderTarget, KindBitmapRenderTarget)
                elif hwnd <> 0L then (vtblHwndRenderTarget, KindHwndRenderTarget)
                else (vtblRenderTarget, KindRenderTarget)
            let p = allocD2dObject vtbl kind (D2dRenderTarget rt)
            if p = 0L then
                EnvironmentBuffers.release buf
                Error E_OUTOFMEMORY
            else Ok p

[<NativeCallable>]
let private rtCreateBitmap (_self: int64) (sizePacked: int64) (srcData: int64) (pitch: uint32)
                           (_pProps: int64) (ppBitmap: int64) : int =
    if ppBitmap = 0L then E_POINTER
    else
        write64 ppBitmap 0L
        let wU, hU = unpackU32Pair sizePacked
        let w = int wU
        let h = int hU
        if w <= 0 || h <= 0 || w > 16384 || h > 16384 then E_INVALIDARG
        else
            let stride = w * 4
            match EnvironmentBuffers.allocRaw (int64 stride * int64 h) with
            | None -> E_OUTOFMEMORY
            | Some buf ->
                if srcData <> 0L && pitch > 0u then
                    let dstAddr = EnvironmentBuffers.addr buf
                    let rowBytes = int64 stride
                    for row in 0 .. h - 1 do
                        copyMem (dstAddr + int64 row * rowBytes) (srcData + int64 row * int64 pitch) rowBytes
                let bmp : BitmapState = { Width = w; Height = h; Stride = stride; DpiX = 96.0; DpiY = 96.0; Pixels = buf }
                let p = allocD2dObject vtblBitmap KindBitmap (D2dBitmap bmp)
                if p = 0L then EnvironmentBuffers.release buf; E_OUTOFMEMORY
                else write64 ppBitmap p; S_OK

[<NativeCallable>]
let private rtCreateSolidColorBrush (_self: int64) (pColor: int64) (pBrushProps: int64) (ppBrush: int64) : int =
    if ppBrush = 0L then E_POINTER
    else
        write64 ppBrush 0L
        if pColor = 0L then E_INVALIDARG
        else
            let c = readColorF pColor
            let opacity = if pBrushProps <> 0L then clamp01 (readF32 pBrushProps) else 1.0
            let mat = if pBrushProps <> 0L then readMatrix3x2 (pBrushProps + 4L) else identityMatrix
            let b : BrushState = { Opacity = opacity; Transform = mat; Kind = BrushSolid c; StopsComPtr = 0L }
            let p = allocD2dObject vtblSolidBrush KindSolidBrush (D2dBrush b)
            if p = 0L then E_OUTOFMEMORY else write64 ppBrush p; S_OK

[<NativeCallable>]
let private rtCreateGradientStopCollection (_self: int64) (pStops: int64) (count: uint32)
                                           (gamma: int) (extendMode: int) (ppStops: int64) : int =
    if ppStops = 0L then E_POINTER
    else
        write64 ppStops 0L
        if pStops = 0L || count = 0u then E_INVALIDARG
        else
            let n = int count
            let stops = Array.zeroCreate<GradientStop> n
            for i in 0 .. n - 1 do
                let off = pStops + int64 i * 20L
                stops.[i] <- { Position = readF32 off; Color = readColorF (off + 4L) }
            // Sort by position for clean interpolation
            for i in 1 .. n - 1 do
                let key = stops.[i]
                let mutable j = i - 1
                while j >= 0 && stops.[j].Position > key.Position do
                    stops.[j + 1] <- stops.[j]
                    j <- j - 1
                stops.[j + 1] <- key
            let gs : GradientStopsState = { Stops = stops; Gamma = gamma; ExtendMode = extendMode }
            let p = allocD2dObject vtblGradStops KindGradStops (D2dGradStops gs)
            if p = 0L then E_OUTOFMEMORY else write64 ppStops p; S_OK

[<NativeCallable>]
let private rtCreateLinearGradientBrush (_self: int64) (pLinProps: int64) (pBrushProps: int64)
                                        (stopsPtr: int64) (ppBrush: int64) : int =
    if ppBrush = 0L then E_POINTER
    else
        write64 ppBrush 0L
        if pLinProps = 0L || stopsPtr = 0L then E_INVALIDARG
        else
            match tryGetD2dSlot stopsPtr with
            | Some { Obj = D2dGradStops gs } ->
                let sx = readF32 pLinProps
                let sy = readF32 (pLinProps + 4L)
                let ex = readF32 (pLinProps + 8L)
                let ey = readF32 (pLinProps + 12L)
                let opacity = if pBrushProps <> 0L then clamp01 (readF32 pBrushProps) else 1.0
                let mat = if pBrushProps <> 0L then readMatrix3x2 (pBrushProps + 4L) else identityMatrix
                let _ = d2dAddRef stopsPtr
                let b : BrushState =
                    { Opacity = opacity
                      Transform = mat
                      Kind = BrushLinearGradient (sx, sy, ex, ey, gs)
                      StopsComPtr = stopsPtr }
                let p = allocD2dObject vtblLinearBrush KindLinearBrush (D2dBrush b)
                if p = 0L then let _ = releaseD2dComPtr stopsPtr in E_OUTOFMEMORY
                else write64 ppBrush p; S_OK
            | _ -> E_INVALIDARG

[<NativeCallable>]
let private rtCreateCompatibleRenderTarget (self: int64) (pDesiredSize: int64) (pDesiredPxSize: int64)
                                           (_pFmt: int64) (_opts: int) (ppTarget: int64) : int =
    if ppTarget = 0L then E_POINTER
    else
        write64 ppTarget 0L
        match tryGetRt self with
        | None -> E_INVALIDARG
        | Some parent ->
            let w, h =
                if pDesiredPxSize <> 0L then (read32 pDesiredPxSize, read32 (pDesiredPxSize + 4L))
                elif pDesiredSize <> 0L then
                    (max 1 (int (round (readF32 pDesiredSize))), max 1 (int (round (readF32 (pDesiredSize + 4L)))))
                else (parent.Width, parent.Height)
            match createOffscreenRenderTarget w h 0L true with
            | Ok p -> write64 ppTarget p; S_OK
            | Error hr -> hr

[<NativeCallable>]
let private rtDrawLine (self: int64) (pt0Packed: int64) (pt1Packed: int64) (brushPtr: int64)
                       (strokeWidth: float32) (_strokeStyle: int64) : unit =
    match tryGetRt self, tryGetBrush brushPtr with
    | Some rt, Some b ->
        let x0, y0 = unpackF32Pair pt0Packed
        let x1, y1 = unpackF32Pair pt1Packed
        drawLineImpl rt b x0 y0 x1 y1 (float strokeWidth)
    | _ -> ()

[<NativeCallable>]
let private rtDrawRectangle (self: int64) (pRect: int64) (brushPtr: int64)
                            (strokeWidth: float32) (_strokeStyle: int64) : unit =
    if pRect <> 0L then
        match tryGetRt self, tryGetBrush brushPtr with
        | Some rt, Some b ->
            drawRectangleImpl rt b (readF32 pRect) (readF32 (pRect + 4L)) (readF32 (pRect + 8L)) (readF32 (pRect + 12L)) (float strokeWidth)
        | _ -> ()

[<NativeCallable>]
let private rtFillRectangle (self: int64) (pRect: int64) (brushPtr: int64) : unit =
    if pRect <> 0L then
        match tryGetRt self, tryGetBrush brushPtr with
        | Some rt, Some b ->
            fillRectangleImpl rt b (readF32 pRect) (readF32 (pRect + 4L)) (readF32 (pRect + 8L)) (readF32 (pRect + 12L))
        | _ -> ()

[<NativeCallable>]
let private rtDrawRoundedRectangle (self: int64) (pRR: int64) (brushPtr: int64)
                                   (strokeWidth: float32) (_strokeStyle: int64) : unit =
    if pRR <> 0L then
        match tryGetRt self, tryGetBrush brushPtr with
        | Some rt, Some b ->
            drawRoundedRectImpl rt b (readF32 pRR) (readF32 (pRR + 4L)) (readF32 (pRR + 8L)) (readF32 (pRR + 12L))
                                     (readF32 (pRR + 16L)) (readF32 (pRR + 20L)) (float strokeWidth)
        | _ -> ()

[<NativeCallable>]
let private rtFillRoundedRectangle (self: int64) (pRR: int64) (brushPtr: int64) : unit =
    if pRR <> 0L then
        match tryGetRt self, tryGetBrush brushPtr with
        | Some rt, Some b ->
            fillRoundedRectImpl rt b (readF32 pRR) (readF32 (pRR + 4L)) (readF32 (pRR + 8L)) (readF32 (pRR + 12L))
                                     (readF32 (pRR + 16L)) (readF32 (pRR + 20L))
        | _ -> ()

[<NativeCallable>]
let private rtDrawEllipse (self: int64) (pEl: int64) (brushPtr: int64)
                          (strokeWidth: float32) (_strokeStyle: int64) : unit =
    if pEl <> 0L then
        match tryGetRt self, tryGetBrush brushPtr with
        | Some rt, Some b ->
            drawEllipseImpl rt b (readF32 pEl) (readF32 (pEl + 4L)) (readF32 (pEl + 8L)) (readF32 (pEl + 12L)) (float strokeWidth)
        | _ -> ()

[<NativeCallable>]
let private rtFillEllipse (self: int64) (pEl: int64) (brushPtr: int64) : unit =
    if pEl <> 0L then
        match tryGetRt self, tryGetBrush brushPtr with
        | Some rt, Some b ->
            fillEllipseImpl rt b (readF32 pEl) (readF32 (pEl + 4L)) (readF32 (pEl + 8L)) (readF32 (pEl + 12L))
        | _ -> ()

[<NativeCallable>]
let private rtDrawGeometry (self: int64) (geomPtr: int64) (brushPtr: int64)
                           (strokeWidth: float32) (_strokeStyle: int64) : unit =
    match tryGetRt self, tryGetD2dSlot geomPtr, tryGetBrush brushPtr with
    | Some rt, Some { Obj = D2dGeometry g }, Some b ->
        match g with
        | GeomRect (l, t, r, bot) -> drawRectangleImpl rt b l t r bot (float strokeWidth)
        | GeomRoundedRect (l, t, r, bot, rx, ry) -> drawRoundedRectImpl rt b l t r bot rx ry (float strokeWidth)
        | GeomEllipse (cx, cy, rx, ry) -> drawEllipseImpl rt b cx cy rx ry (float strokeWidth)
    | _ -> ()

[<NativeCallable>]
let private rtFillGeometry (self: int64) (geomPtr: int64) (brushPtr: int64) (_opacityBrush: int64) : unit =
    match tryGetRt self, tryGetD2dSlot geomPtr, tryGetBrush brushPtr with
    | Some rt, Some { Obj = D2dGeometry g }, Some b ->
        match g with
        | GeomRect (l, t, r, bot) -> fillRectangleImpl rt b l t r bot
        | GeomRoundedRect (l, t, r, bot, rx, ry) -> fillRoundedRectImpl rt b l t r bot rx ry
        | GeomEllipse (cx, cy, rx, ry) -> fillEllipseImpl rt b cx cy rx ry
    | _ -> ()

[<NativeCallable>]
let private rtDrawBitmap (self: int64) (bmpPtr: int64) (pDstRect: int64) (opacity: float32)
                         (_interp: int) (pSrcRect: int64) : unit =
    match tryGetRt self, tryGetD2dSlot bmpPtr with
    | Some rt, Some { Obj = D2dBitmap bmp } ->
        let dl, dt, dr, db =
            if pDstRect = 0L then (0.0, 0.0, float bmp.Width, float bmp.Height)
            else (readF32 pDstRect, readF32 (pDstRect + 4L), readF32 (pDstRect + 8L), readF32 (pDstRect + 12L))
        let sl, st, sr, sb =
            if pSrcRect = 0L then (0.0, 0.0, float bmp.Width, float bmp.Height)
            else (readF32 pSrcRect, readF32 (pSrcRect + 4L), readF32 (pSrcRect + 8L), readF32 (pSrcRect + 12L))
        drawBitmapImpl rt bmp dl dt dr db sl st sr sb (float opacity)
    | _ -> ()

[<NativeCallable>]
let private rtDrawText (self: int64) (strPtr: int64) (strLen: uint32) (fmtPtr: int64)
                       (pLayoutRect: int64) (brushPtr: int64) (_options: int) (_measMode: int) : unit =
    if pLayoutRect <> 0L then
        match tryGetRt self, tryGetManagedTextFormat fmtPtr, tryGetBrush brushPtr with
        | Some rt, Some tf, Some b ->
            let l = readF32 pLayoutRect
            let t = readF32 (pLayoutRect + 4L)
            let r = readF32 (pLayoutRect + 8L)
            let bot = readF32 (pLayoutRect + 12L)
            let text = readWideStringLen strPtr (int strLen)
            let layout = createManagedTextLayout text tf (max 0.0 (r - l)) (max 0.0 (bot - t))
            drawManagedTextLayout rt l t layout b
        | _ -> ()

/// Direct zero-marshaling DrawTextLayout reading `IDWriteTextLayout` directly in unified `rbt_nt.dll` heap!
[<NativeCallable>]
let private rtDrawTextLayout (self: int64) (originPacked: int64) (layoutPtr: int64)
                             (brushPtr: int64) (_options: int) : unit =
    match tryGetRt self, tryGetManagedTextLayout layoutPtr, tryGetBrush brushPtr with
    | Some rt, Some layout, Some b ->
        let ox, oy = unpackF32Pair originPacked
        drawManagedTextLayout rt ox oy layout b
    | _ -> ()

[<NativeCallable>]
let private rtSetTransform (self: int64) (pMat: int64) : unit =
    if pMat <> 0L then
        match tryGetRt self with
        | Some rt -> rt.Transform <- readMatrix3x2 pMat
        | None -> ()

[<NativeCallable>]
let private rtGetTransform (self: int64) (pMat: int64) : unit =
    if pMat <> 0L then
        match tryGetRt self with
        | Some rt -> writeMatrix3x2 pMat rt.Transform
        | None -> ()

[<NativeCallable>]
let private rtSetAntialiasMode (self: int64) (mode: int) : unit =
    match tryGetRt self with Some rt -> rt.AntialiasMode <- mode | None -> ()

[<NativeCallable>]
let private rtGetAntialiasMode (self: int64) : int =
    match tryGetRt self with Some rt -> rt.AntialiasMode | None -> 0

[<NativeCallable>]
let private rtSetTextAntialiasMode (self: int64) (mode: int) : unit =
    match tryGetRt self with Some rt -> rt.TextAntialiasMode <- mode | None -> ()

[<NativeCallable>]
let private rtGetTextAntialiasMode (self: int64) : int =
    match tryGetRt self with Some rt -> rt.TextAntialiasMode | None -> 0

[<NativeCallable>]
let private rtSetTags (self: int64) (t1: int64) (t2: int64) : unit =
    match tryGetRt self with Some rt -> rt.Tag1 <- t1; rt.Tag2 <- t2 | None -> ()

[<NativeCallable>]
let private rtGetTags (self: int64) (pT1: int64) (pT2: int64) : unit =
    match tryGetRt self with
    | Some rt ->
        if pT1 <> 0L then write64 pT1 rt.Tag1
        if pT2 <> 0L then write64 pT2 rt.Tag2
    | None -> ()

[<NativeCallable>]
let private rtFlush (self: int64) (pT1: int64) (pT2: int64) : int =
    match tryGetRt self with
    | Some rt ->
        if pT1 <> 0L then write64 pT1 rt.Tag1
        if pT2 <> 0L then write64 pT2 rt.Tag2
        S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private rtPushAxisAlignedClip (self: int64) (pClipRect: int64) (_aaMode: int) : unit =
    if pClipRect <> 0L then
        match tryGetRt self with
        | Some rt ->
            let l = readF32 pClipRect
            let t = readF32 (pClipRect + 4L)
            let r = readF32 (pClipRect + 8L)
            let b = readF32 (pClipRect + 12L)
            let p0x, p0y = transformPt rt.Transform l t
            let p1x, p1y = transformPt rt.Transform r b
            let prev = currentClip rt
            let next : ClipRect =
                { Left = max prev.Left (int (floor (min p0x p1x)))
                  Top = max prev.Top (int (floor (min p0y p1y)))
                  Right = min prev.Right (int (ceil (max p0x p1x)))
                  Bottom = min prev.Bottom (int (ceil (max p0y p1y))) }
            rt.ClipStack.Add(next)
        | None -> ()

[<NativeCallable>]
let private rtPopAxisAlignedClip (self: int64) : unit =
    match tryGetRt self with
    | Some rt when rt.ClipStack.Count > 0 ->
        rt.ClipStack.RemoveAt(rt.ClipStack.Count - 1)
    | _ -> ()

[<NativeCallable>]
let private rtClear (self: int64) (pColor: int64) : unit =
    match tryGetRt self with
    | Some rt ->
        let c = if pColor <> 0L then readColorF pColor else { R = 0.0; G = 0.0; B = 0.0; A = 0.0 }
        clearSurface rt c
    | None -> ()

[<NativeCallable>]
let private rtBeginDraw (self: int64) : unit =
    match tryGetRt self with Some rt -> rt.InDraw <- true | None -> ()

[<NativeCallable>]
let private rtEndDraw (self: int64) (pT1: int64) (pT2: int64) : int =
    match tryGetRt self with
    | Some rt ->
        rt.InDraw <- false
        if pT1 <> 0L then write64 pT1 rt.Tag1
        if pT2 <> 0L then write64 pT2 rt.Tag2
        S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private rtGetPixelFormat (_self: int64) : int64 =
    packU32Pair DXGI_FORMAT_B8G8R8A8_UNORM D2D1_ALPHA_MODE_PREMULTIPLIED

[<NativeCallable>]
let private rtSetDpi (self: int64) (dpiX: float32) (dpiY: float32) : unit =
    match tryGetRt self with
    | Some rt ->
        rt.DpiX <- if float dpiX > 0.0 then float dpiX else 96.0
        rt.DpiY <- if float dpiY > 0.0 then float dpiY else 96.0
    | None -> ()

[<NativeCallable>]
let private rtGetDpi (self: int64) (pX: int64) (pY: int64) : unit =
    match tryGetRt self with
    | Some rt ->
        if pX <> 0L then writeF32 pX rt.DpiX
        if pY <> 0L then writeF32 pY rt.DpiY
    | None -> ()

[<NativeCallable>]
let private rtGetSize (self: int64) : int64 =
    match tryGetRt self with
    | Some rt -> packF32Pair (float rt.Width * 96.0 / rt.DpiX) (float rt.Height * 96.0 / rt.DpiY)
    | None -> 0L

[<NativeCallable>]
let private rtGetPixelSize (self: int64) : int64 =
    match tryGetRt self with
    | Some rt -> packU32Pair (uint32 rt.Width) (uint32 rt.Height)
    | None -> 0L

[<NativeCallable>]
let private rtGetMaximumBitmapSize (_self: int64) : uint32 = 16384u

[<NativeCallable>]
let private rtIsSupported (_self: int64) (_pProps: int64) : int = 1

// ---- ID2D1BitmapRenderTarget (slot 57) --------------------------------------

[<NativeCallable>]
let private brtGetBitmap (self: int64) (ppBitmap: int64) : int =
    if ppBitmap = 0L then E_POINTER
    else
        write64 ppBitmap 0L
        match tryGetRt self with
        | None -> E_INVALIDARG
        | Some rt ->
            // Zero-copy share of the exact same off-heap EnvBuf via refcounted retain!
            let sharedBuf = EnvironmentBuffers.retain rt.Pixels
            let bmp : BitmapState =
                { Width = rt.Width; Height = rt.Height; Stride = rt.Stride
                  DpiX = rt.DpiX; DpiY = rt.DpiY; Pixels = sharedBuf }
            let p = allocD2dObject vtblBitmap KindBitmap (D2dBitmap bmp)
            if p = 0L then EnvironmentBuffers.release sharedBuf; E_OUTOFMEMORY
            else write64 ppBitmap p; S_OK

// ---- ID2D1HwndRenderTarget (slots 57..59) -----------------------------------

[<NativeCallable>]
let private hrtCheckWindowState (_self: int64) : int = 0 // D2D1_WINDOW_STATE_NONE

[<NativeCallable>]
let private hrtResize (self: int64) (pSize: int64) : int =
    if pSize = 0L then E_INVALIDARG
    else
        match tryGetD2dSlot self with
        | Some s ->
            match s.Obj with
            | D2dRenderTarget oldRt ->
                let w = read32 pSize
                let h = read32 (pSize + 4L)
                if w <= 0 || h <= 0 || w > 16384 || h > 16384 then E_INVALIDARG
                else
                    let stride = w * 4
                    match EnvironmentBuffers.allocRaw (int64 stride * int64 h) with
                    | None -> E_OUTOFMEMORY
                    | Some newBuf ->
                        EnvironmentBuffers.release oldRt.Pixels
                        s.Obj <- D2dRenderTarget { oldRt with Width = w; Height = h; Stride = stride; Pixels = newBuf }
                        S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private hrtGetHwnd (self: int64) : int64 =
    match tryGetRt self with Some rt -> rt.Hwnd | None -> 0L

// ---- ID2D1Factory (17 slots) ------------------------------------------------

[<NativeCallable>]
let private facReloadSystemMetrics (_self: int64) : int = S_OK

[<NativeCallable>]
let private facGetDesktopDpi (_self: int64) (pX: int64) (pY: int64) : unit =
    if pX <> 0L then writeF32 pX 96.0
    if pY <> 0L then writeF32 pY 96.0

[<NativeCallable>]
let private facCreateRectGeometry (_self: int64) (pRect: int64) (ppGeom: int64) : int =
    if ppGeom = 0L then E_POINTER
    elif pRect = 0L then write64 ppGeom 0L; E_INVALIDARG
    else
        let g = GeomRect (readF32 pRect, readF32 (pRect + 4L), readF32 (pRect + 8L), readF32 (pRect + 12L))
        let p = allocD2dObject vtblGeometry KindGeometry (D2dGeometry g)
        if p = 0L then write64 ppGeom 0L; E_OUTOFMEMORY else write64 ppGeom p; S_OK

[<NativeCallable>]
let private facCreateRoundedRectGeometry (_self: int64) (pRR: int64) (ppGeom: int64) : int =
    if ppGeom = 0L then E_POINTER
    elif pRR = 0L then write64 ppGeom 0L; E_INVALIDARG
    else
        let g = GeomRoundedRect (readF32 pRR, readF32 (pRR + 4L), readF32 (pRR + 8L), readF32 (pRR + 12L),
                                 readF32 (pRR + 16L), readF32 (pRR + 20L))
        let p = allocD2dObject vtblGeometry KindGeometry (D2dGeometry g)
        if p = 0L then write64 ppGeom 0L; E_OUTOFMEMORY else write64 ppGeom p; S_OK

[<NativeCallable>]
let private facCreateEllipseGeometry (_self: int64) (pEl: int64) (ppGeom: int64) : int =
    if ppGeom = 0L then E_POINTER
    elif pEl = 0L then write64 ppGeom 0L; E_INVALIDARG
    else
        let g = GeomEllipse (readF32 pEl, readF32 (pEl + 4L), readF32 (pEl + 8L), readF32 (pEl + 12L))
        let p = allocD2dObject vtblGeometry KindGeometry (D2dGeometry g)
        if p = 0L then write64 ppGeom 0L; E_OUTOFMEMORY else write64 ppGeom p; S_OK

[<NativeCallable>]
let private facCreateHwndRenderTarget (_self: int64) (_pRtProps: int64) (pHwndProps: int64) (ppTarget: int64) : int =
    if ppTarget = 0L then E_POINTER
    else
        write64 ppTarget 0L
        if pHwndProps = 0L then E_INVALIDARG
        else
            let hwnd = read64 pHwndProps
            let w = read32 (pHwndProps + 8L)
            let h = read32 (pHwndProps + 12L)
            let actualW = if w > 0 then w else 640
            let actualH = if h > 0 then h else 480
            match createOffscreenRenderTarget actualW actualH (if hwnd <> 0L then hwnd else 1L) false with
            | Ok p -> write64 ppTarget p; S_OK
            | Error hr -> hr

[<NativeCallable>]
let private facCreateDcRenderTarget (_self: int64) (_pRtProps: int64) (ppTarget: int64) : int =
    if ppTarget = 0L then E_POINTER
    else
        write64 ppTarget 0L
        match createOffscreenRenderTarget 640 480 0L false with
        | Ok p -> write64 ppTarget p; S_OK
        | Error hr -> hr

// ---- Lazy Vtable Initialization (100% Pure F# via nativeFunctionPointer) ----

let ensureD2dVtables () : unit =
    if vtblFactory = 0L then
        let page = allocNativePages 8192L
        if page <> 0L then
            let qi = nativeFnPtr d2dQueryInterface
            let ar = nativeFnPtr d2dAddRef
            let rl = nativeFnPtr d2dRelease
            let stub = nativeFnPtr d2dStubNotImpl
            let vstub = nativeFnPtr d2dStubVoid
            let getFac = nativeFnPtr resGetFactory

            let mutable cursor = page
            let allocVtbl slots =
                let v = cursor
                cursor <- cursor + int64 slots * 8L
                for i in 0 .. slots - 1 do setVtblSlot v i stub
                setVtblSlot v 0 qi
                setVtblSlot v 1 ar
                setVtblSlot v 2 rl
                v

            // 1. ID2D1Factory (17 slots)
            let vf = allocVtbl 17
            setVtblSlot vf 3 (nativeFnPtr facReloadSystemMetrics)
            setVtblSlot vf 4 (nativeFnPtr facGetDesktopDpi)
            setVtblSlot vf 5 (nativeFnPtr facCreateRectGeometry)
            setVtblSlot vf 6 (nativeFnPtr facCreateRoundedRectGeometry)
            setVtblSlot vf 7 (nativeFnPtr facCreateEllipseGeometry)
            setVtblSlot vf 14 (nativeFnPtr facCreateHwndRenderTarget)
            setVtblSlot vf 16 (nativeFnPtr facCreateDcRenderTarget)
            vtblFactory <- vf

            // Helper to populate ID2D1RenderTarget slots 3..56
            let populateRtSlots v =
                setVtblSlot v 3 getFac
                setVtblSlot v 4 (nativeFnPtr rtCreateBitmap)
                setVtblSlot v 8 (nativeFnPtr rtCreateSolidColorBrush)
                setVtblSlot v 9 (nativeFnPtr rtCreateGradientStopCollection)
                setVtblSlot v 10 (nativeFnPtr rtCreateLinearGradientBrush)
                setVtblSlot v 12 (nativeFnPtr rtCreateCompatibleRenderTarget)
                setVtblSlot v 15 (nativeFnPtr rtDrawLine)
                setVtblSlot v 16 (nativeFnPtr rtDrawRectangle)
                setVtblSlot v 17 (nativeFnPtr rtFillRectangle)
                setVtblSlot v 18 (nativeFnPtr rtDrawRoundedRectangle)
                setVtblSlot v 19 (nativeFnPtr rtFillRoundedRectangle)
                setVtblSlot v 20 (nativeFnPtr rtDrawEllipse)
                setVtblSlot v 21 (nativeFnPtr rtFillEllipse)
                setVtblSlot v 22 (nativeFnPtr rtDrawGeometry)
                setVtblSlot v 23 (nativeFnPtr rtFillGeometry)
                setVtblSlot v 24 vstub // FillMesh
                setVtblSlot v 25 vstub // FillOpacityMask
                setVtblSlot v 26 (nativeFnPtr rtDrawBitmap)
                setVtblSlot v 27 (nativeFnPtr rtDrawText)
                setVtblSlot v 28 (nativeFnPtr rtDrawTextLayout)
                setVtblSlot v 29 vstub // DrawGlyphRun
                setVtblSlot v 30 (nativeFnPtr rtSetTransform)
                setVtblSlot v 31 (nativeFnPtr rtGetTransform)
                setVtblSlot v 32 (nativeFnPtr rtSetAntialiasMode)
                setVtblSlot v 33 (nativeFnPtr rtGetAntialiasMode)
                setVtblSlot v 34 (nativeFnPtr rtSetTextAntialiasMode)
                setVtblSlot v 35 (nativeFnPtr rtGetTextAntialiasMode)
                setVtblSlot v 36 vstub // SetTextRenderingParams
                setVtblSlot v 37 vstub // GetTextRenderingParams
                setVtblSlot v 38 (nativeFnPtr rtSetTags)
                setVtblSlot v 39 (nativeFnPtr rtGetTags)
                setVtblSlot v 40 vstub // PushLayer
                setVtblSlot v 41 vstub // PopLayer
                setVtblSlot v 42 (nativeFnPtr rtFlush)
                setVtblSlot v 43 vstub // SaveDrawingState
                setVtblSlot v 44 vstub // RestoreDrawingState
                setVtblSlot v 45 (nativeFnPtr rtPushAxisAlignedClip)
                setVtblSlot v 46 (nativeFnPtr rtPopAxisAlignedClip)
                setVtblSlot v 47 (nativeFnPtr rtClear)
                setVtblSlot v 48 (nativeFnPtr rtBeginDraw)
                setVtblSlot v 49 (nativeFnPtr rtEndDraw)
                setVtblSlot v 50 (nativeFnPtr rtGetPixelFormat)
                setVtblSlot v 51 (nativeFnPtr rtSetDpi)
                setVtblSlot v 52 (nativeFnPtr rtGetDpi)
                setVtblSlot v 53 (nativeFnPtr rtGetSize)
                setVtblSlot v 54 (nativeFnPtr rtGetPixelSize)
                setVtblSlot v 55 (nativeFnPtr rtGetMaximumBitmapSize)
                setVtblSlot v 56 (nativeFnPtr rtIsSupported)

            // 2. ID2D1RenderTarget (57 slots)
            let vrt = allocVtbl 57
            populateRtSlots vrt
            vtblRenderTarget <- vrt

            // 3. ID2D1BitmapRenderTarget (58 slots)
            let vbrt = allocVtbl 58
            populateRtSlots vbrt
            setVtblSlot vbrt 57 (nativeFnPtr brtGetBitmap)
            vtblBitmapRenderTarget <- vbrt

            // 4. ID2D1HwndRenderTarget (60 slots)
            let vhrt = allocVtbl 60
            populateRtSlots vhrt
            setVtblSlot vhrt 57 (nativeFnPtr hrtCheckWindowState)
            setVtblSlot vhrt 58 (nativeFnPtr hrtResize)
            setVtblSlot vhrt 59 (nativeFnPtr hrtGetHwnd)
            vtblHwndRenderTarget <- vhrt

            // 5. ID2D1SolidColorBrush (10 slots)
            let vsb = allocVtbl 10
            setVtblSlot vsb 3 getFac
            setVtblSlot vsb 4 (nativeFnPtr brushSetOpacity)
            setVtblSlot vsb 5 (nativeFnPtr brushSetTransform)
            setVtblSlot vsb 6 (nativeFnPtr brushGetOpacity)
            setVtblSlot vsb 7 (nativeFnPtr brushGetTransform)
            setVtblSlot vsb 8 (nativeFnPtr solidBrushSetColor)
            setVtblSlot vsb 9 (nativeFnPtr solidBrushGetColor)
            vtblSolidBrush <- vsb

            // 6. ID2D1GradientStopCollection (8 slots)
            let vgs = allocVtbl 8
            setVtblSlot vgs 3 getFac
            setVtblSlot vgs 4 (nativeFnPtr gradStopsGetCount)
            setVtblSlot vgs 5 (nativeFnPtr gradStopsGetStops)
            setVtblSlot vgs 6 (nativeFnPtr gradStopsGetGamma)
            setVtblSlot vgs 7 (nativeFnPtr gradStopsGetExtendMode)
            vtblGradStops <- vgs

            // 7. ID2D1LinearGradientBrush (13 slots)
            let vlb = allocVtbl 13
            setVtblSlot vlb 3 getFac
            setVtblSlot vlb 4 (nativeFnPtr brushSetOpacity)
            setVtblSlot vlb 5 (nativeFnPtr brushSetTransform)
            setVtblSlot vlb 6 (nativeFnPtr brushGetOpacity)
            setVtblSlot vlb 7 (nativeFnPtr brushGetTransform)
            setVtblSlot vlb 8 (nativeFnPtr linBrushSetStartPoint)
            setVtblSlot vlb 9 (nativeFnPtr linBrushSetEndPoint)
            setVtblSlot vlb 10 (nativeFnPtr linBrushGetStartPoint)
            setVtblSlot vlb 11 (nativeFnPtr linBrushGetEndPoint)
            setVtblSlot vlb 12 (nativeFnPtr linBrushGetStops)
            vtblLinearBrush <- vlb

            // 8. ID2D1Bitmap (11 slots)
            let vbmp = allocVtbl 11
            setVtblSlot vbmp 3 getFac
            setVtblSlot vbmp 4 (nativeFnPtr bmpGetSize)
            setVtblSlot vbmp 5 (nativeFnPtr bmpGetPixelSize)
            setVtblSlot vbmp 6 (nativeFnPtr bmpGetPixelFormat)
            setVtblSlot vbmp 7 (nativeFnPtr bmpGetDpi)
            setVtblSlot vbmp 8 (nativeFnPtr bmpCopyFromBitmap)
            setVtblSlot vbmp 9 (nativeFnPtr bmpCopyFromRenderTarget)
            setVtblSlot vbmp 10 (nativeFnPtr bmpCopyFromMemory)
            vtblBitmap <- vbmp

            // 9. ID2D1Geometry (18 slots)
            let vgeo = allocVtbl 18
            setVtblSlot vgeo 3 getFac
            vtblGeometry <- vgeo

// ---- Public DLL Exports (d2d1.dll -> rbt_nt.dll) ----------------------------

let d2d1CreateFactoryImpl (factoryType: int) (riid: int64) (_pOptions: int64) (ppFactory: int64) : int =
    if ppFactory = 0L then E_POINTER
    else
        write64 ppFactory 0L
        if factoryType <> 0 && factoryType <> 1 then E_INVALIDARG
        elif riid <> 0L && not (guidEquals riid IID_ID2D1Factory || guidEquals riid IID_IUnknown) then E_NOINTERFACE
        else
            ensureD2dVtables ()
            let p = allocD2dObject vtblFactory KindFactory D2dFactory
            if p = 0L then E_OUTOFMEMORY else write64 ppFactory p; S_OK

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_D2D1CreateFactory")>]
#endif
let D2D1CreateFactory (factoryType: int) (riid: int64) (pOptions: int64) (ppFactory: int64) : int =
    d2d1CreateFactoryImpl factoryType riid pOptions ppFactory

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_D2D1MakeRotateMatrix")>]
#endif
let D2D1MakeRotateMatrix (angleDeg: float32) (centerPacked: int64) (pMatrix: int64) : unit =
    if pMatrix <> 0L then
        let cx, cy = unpackF32Pair centerPacked
        let rad = float angleDeg * 3.141592653589793 / 180.0
        let c = cos rad
        let s = sin rad
        writeMatrix3x2 pMatrix
            { M11 = c; M12 = s; M21 = -s; M22 = c
              Dx = cx - cx * c + cy * s
              Dy = cy - cx * s - cy * c }

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_D2D1MakeSkewMatrix")>]
#endif
let D2D1MakeSkewMatrix (angleX: float32) (angleY: float32) (centerPacked: int64) (pMatrix: int64) : unit =
    if pMatrix <> 0L then
        let cx, cy = unpackF32Pair centerPacked
        let rx = float angleX * 3.141592653589793 / 180.0
        let ry = float angleY * 3.141592653589793 / 180.0
        let cx0 = cos rx
        let cy0 = cos ry
        let tx = if abs cx0 > 1e-9 then sin rx / cx0 else 0.0
        let ty = if abs cy0 > 1e-9 then sin ry / cy0 else 0.0
        writeMatrix3x2 pMatrix
            { M11 = 1.0; M12 = ty; M21 = tx; M22 = 1.0
              Dx = -cy * tx; Dy = -cx * ty }

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_D2D1IsMatrixInvertible")>]
#endif
let D2D1IsMatrixInvertible (pMatrix: int64) : int =
    if pMatrix = 0L then 0
    else
        let m = readMatrix3x2 pMatrix
        if abs (matrixDet m) >= 1e-12 then 1 else 0

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_D2D1InvertMatrix")>]
#endif
let D2D1InvertMatrix (pMatrix: int64) : int =
    if pMatrix = 0L then 0
    else
        match tryInvertMatrix (readMatrix3x2 pMatrix) with
        | Some inv -> writeMatrix3x2 pMatrix inv; 1
        | None -> 0

// ---- Private Diagnostic & Off-Heap Target Helpers on rbt_nt.dll -------------

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtD2dCreateOffscreenTarget")>]
#endif
let RbtD2dCreateOffscreenTarget (width: int) (height: int) (ppRenderTarget: int64) : int =
    if ppRenderTarget = 0L then E_POINTER
    else
        write64 ppRenderTarget 0L
        ensureD2dVtables ()
        match createOffscreenRenderTarget width height 0L true with
        | Ok p -> write64 ppRenderTarget p; S_OK
        | Error hr -> hr

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtD2dGetTargetPixels")>]
#endif
let RbtD2dGetTargetPixels (rtPtr: int64) (ppData: int64) (pWidth: int64) (pHeight: int64) (pStride: int64) : int =
    match tryGetRt rtPtr with
    | None -> E_INVALIDARG
    | Some rt ->
        let ptr = EnvironmentBuffers.addr rt.Pixels
        if ptr = 0L then E_FAIL
        else
            if ppData <> 0L then write64 ppData ptr
            if pWidth <> 0L then write32 pWidth rt.Width
            if pHeight <> 0L then write32 pHeight rt.Height
            if pStride <> 0L then write32 pStride rt.Stride
            S_OK

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtD2dEnvBufLiveBuffers")>]
#endif
let RbtD2dEnvBufLiveBuffers () : int64 = envBufLiveBuffers ()

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtD2dEnvBufLiveBytes")>]
#endif
let RbtD2dEnvBufLiveBytes () : int64 = envBufLiveBytes ()

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtD2dEnvBufDrainCleaners")>]
#endif
let RbtD2dEnvBufDrainCleaners () : int64 = envBufDrainCleaners ()

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtD2dLiveComCount")>]
#endif
let RbtD2dLiveComCount () : int64 = d2dLiveComCount
