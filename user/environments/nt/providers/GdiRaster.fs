/// Pure-F# GDI32 rasterization, blitting, clipping, region algebra, DIB/DDB, shape,
/// and text rendering engine for unified single-heap rbt_nt.dll.
///
/// Design invariants:
/// - 100% pure F#, zero C dependencies, compiles with both `rbtc --define RBT_NT` and .NET host tests.
/// - ALL bitmap pixel operations read/write directly to off-heap `GdiBitmap.Bits` (zero GC pixel arrays!).
/// - Exact Y-X band region boolean algebra (AND/OR/XOR/DIFF/COPY) — no bounding-box shortcuts.
/// - AlphaBlend matches Rbt.Renderer.PixelRaster premultiplied BGRA AC_SRC_OVER math.
/// - Capability hygiene: IsolatedDisplayDC refuses all pixel reads / screen scrapes.
module RbtGdiRaster

open RbtGdiMem
open RbtGdiTypes
open RbtGdiFont

// ---- Math & Integer Helpers ----

let inline private minI (a: int) (b: int) = if a < b then a else b
let inline private maxI (a: int) (b: int) = if a > b then a else b
let inline private absI (a: int) = if a < 0 then -a else a

let private isqrt64 (value: int64) : int64 =
    if value <= 0L then 0L
    else
        let mutable bit = 1L <<< 62
        while bit > value do bit <- bit >>> 2
        let mutable rest = value
        let mutable root = 0L
        while bit <> 0L do
            if rest >= root + bit then
                rest <- rest - root - bit
                root <- (root >>> 1) + bit
            else
                root <- root >>> 1
            bit <- bit >>> 2
        root

let private sortInts (arr: int[]) (count: int) : unit =
    // Insertion sort (region band coordinates & polygon edge crossings are small).
    let mutable i = 1
    while i < count do
        let key = arr.[i]
        let mutable j = i - 1
        while j >= 0 && arr.[j] > key do
            arr.[j + 1] <- arr.[j]
            j <- j - 1
        arr.[j + 1] <- key
        i <- i + 1

let private dedupSortedInts (arr: int[]) (count: int) : int =
    if count <= 0 then 0
    else
        let mutable outCount = 1
        let mutable i = 1
        while i < count do
            if arr.[i] <> arr.[outCount - 1] then
                arr.[outCount] <- arr.[i]
                outCount <- outCount + 1
            i <- i + 1
        outCount

// ---- Exact Y-X Band Region Algebra ----

let emptyRects : GdiRect[] = Array.zeroCreate 0

let rgnComplexity (rects: GdiRect[]) : int =
    if rects.Length = 0 then NULLREGION
    elif rects.Length = 1 then SIMPLEREGION
    else COMPLEXREGION

let rgnBounds (rects: GdiRect[]) : GdiRect =
    if rects.Length = 0 then
        { Left = 0; Top = 0; Right = 0; Bottom = 0 }
    else
        let mutable l = rects.[0].Left
        let mutable t = rects.[0].Top
        let mutable r = rects.[0].Right
        let mutable b = rects.[0].Bottom
        let mutable i = 1
        while i < rects.Length do
            let cur = rects.[i]
            if cur.Left < l then l <- cur.Left
            if cur.Top < t then t <- cur.Top
            if cur.Right > r then r <- cur.Right
            if cur.Bottom > b then b <- cur.Bottom
            i <- i + 1
        { Left = l; Top = t; Right = r; Bottom = b }

let rgnRect (l: int) (t: int) (r: int) (b: int) : GdiRect[] =
    let x0 = minI l r
    let y0 = minI t b
    let x1 = maxI l r
    let y1 = maxI t b
    if x0 >= x1 || y0 >= y1 then emptyRects
    else [| { Left = x0; Top = y0; Right = x1; Bottom = y1 } |]

let rgnPtIn (rects: GdiRect[]) (x: int) (y: int) : bool =
    let mutable i = 0
    let mutable hit = false
    while i < rects.Length && not hit do
        let r = rects.[i]
        if x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom then
            hit <- true
        i <- i + 1
    hit

let rgnRectIntersects (rects: GdiRect[]) (rc: GdiRect) : bool =
    if rc.Left >= rc.Right || rc.Top >= rc.Bottom then false
    else
        let mutable i = 0
        let mutable hit = false
        while i < rects.Length && not hit do
            let r = rects.[i]
            if r.Left < rc.Right && r.Right > rc.Left && r.Top < rc.Bottom && r.Bottom > rc.Top then
                hit <- true
            i <- i + 1
        hit

let rgnOffset (rects: GdiRect[]) (dx: int) (dy: int) : GdiRect[] =
    let out : GdiRect[] = Array.zeroCreate rects.Length
    let mutable i = 0
    while i < rects.Length do
        let r = rects.[i]
        out.[i] <- { Left = r.Left + dx; Top = r.Top + dy; Right = r.Right + dx; Bottom = r.Bottom + dy }
        i <- i + 1
    out

let private pointInRects (rects: GdiRect[]) (x: int) (y: int) : bool =
    rgnPtIn rects x y

/// Exact boolean region algebra over sorted non-overlapping Y-X bands.
/// Evaluates every elementary cell (x_k..x_{k+1}, y_j..y_{j+1}), coalesces adjacent
/// horizontal runs, and coalesces identical consecutive vertical bands.
let rgnCombineRects (a: GdiRect[]) (b: GdiRect[]) (mode: int) : GdiRect[] =
    if mode = RGN_COPY then
        cloneRects a
    elif a.Length = 0 && b.Length = 0 then
        emptyRects
    elif mode = RGN_AND && (a.Length = 0 || b.Length = 0) then
        emptyRects
    elif mode = RGN_DIFF && a.Length = 0 then
        emptyRects
    elif mode = RGN_DIFF && b.Length = 0 then
        cloneRects a
    elif (mode = RGN_OR || mode = RGN_XOR) && a.Length = 0 then
        cloneRects b
    elif (mode = RGN_OR || mode = RGN_XOR) && b.Length = 0 then
        cloneRects a
    else
        let total = a.Length + b.Length
        let ys : int[] = Array.zeroCreate (total * 2)
        let xs : int[] = Array.zeroCreate (total * 2)
        let mutable yi = 0
        let mutable xi = 0
        let mutable i = 0
        while i < a.Length do
            let r = a.[i]
            ys.[yi] <- r.Top; ys.[yi + 1] <- r.Bottom; yi <- yi + 2
            xs.[xi] <- r.Left; xs.[xi + 1] <- r.Right; xi <- xi + 2
            i <- i + 1
        i <- 0
        while i < b.Length do
            let r = b.[i]
            ys.[yi] <- r.Top; ys.[yi + 1] <- r.Bottom; yi <- yi + 2
            xs.[xi] <- r.Left; xs.[xi + 1] <- r.Right; xi <- xi + 2
            i <- i + 1
        sortInts ys yi
        sortInts xs xi
        let ny = dedupSortedInts ys yi
        let nx = dedupSortedInts xs xi
        if ny < 2 || nx < 2 then
            emptyRects
        else
            let maxCells = (ny - 1) * (nx - 1)
            let cap = if maxCells > 4096 then 4096 else maxCells
            let tmp : GdiRect[] = Array.zeroCreate cap
            let mutable outCount = 0
            let mutable yIdx = 0
            while yIdx < ny - 1 do
                let y0 = ys.[yIdx]
                let y1 = ys.[yIdx + 1]
                let bandStart = outCount
                let mutable runActive = false
                let mutable runL = 0
                let mutable runR = 0
                let mutable xIdx = 0
                while xIdx < nx - 1 do
                    let x0 = xs.[xIdx]
                    let x1 = xs.[xIdx + 1]
                    let inA = pointInRects a x0 y0
                    let inB = pointInRects b x0 y0
                    let keep =
                        if mode = RGN_AND then inA && inB
                        elif mode = RGN_OR then inA || inB
                        elif mode = RGN_XOR then inA <> inB
                        elif mode = RGN_DIFF then inA && not inB
                        else inA
                    if keep then
                        if not runActive then
                            runActive <- true
                            runL <- x0
                            runR <- x1
                        elif runR = x0 then
                            runR <- x1
                        else
                            if outCount < cap then
                                tmp.[outCount] <- { Left = runL; Top = y0; Right = runR; Bottom = y1 }
                                outCount <- outCount + 1
                            runL <- x0
                            runR <- x1
                    else
                        if runActive then
                            if outCount < cap then
                                tmp.[outCount] <- { Left = runL; Top = y0; Right = runR; Bottom = y1 }
                                outCount <- outCount + 1
                            runActive <- false
                    xIdx <- xIdx + 1
                if runActive && outCount < cap then
                    tmp.[outCount] <- { Left = runL; Top = y0; Right = runR; Bottom = y1 }
                    outCount <- outCount + 1

                // Coalesce this horizontal band with the immediately preceding band if spans match.
                let bandLen = outCount - bandStart
                if bandLen > 0 && bandStart >= bandLen then
                    let prevStart = bandStart - bandLen
                    if tmp.[prevStart].Bottom = y0 then
                        let mutable same = true
                        let mutable k = 0
                        while k < bandLen && same do
                            if tmp.[prevStart + k].Left <> tmp.[bandStart + k].Left
                               || tmp.[prevStart + k].Right <> tmp.[bandStart + k].Right
                               || tmp.[prevStart + k].Bottom <> y0 then
                                same <- false
                            k <- k + 1
                        if same then
                            k <- 0
                            while k < bandLen do
                                let p = tmp.[prevStart + k]
                                tmp.[prevStart + k] <- { p with Bottom = y1 }
                                k <- k + 1
                            outCount <- bandStart
                yIdx <- yIdx + 1

            let res : GdiRect[] = Array.zeroCreate outCount
            let mutable k = 0
            while k < outCount do
                res.[k] <- tmp.[k]
                k <- k + 1
            res

let rgnEqual (a: GdiRect[]) (b: GdiRect[]) : bool =
    let diff = rgnCombineRects a b RGN_XOR
    diff.Length = 0

// ---- Coordinate Transforms (LP <-> DP) ----

let lpToDp (st: DCState) (x: int) (y: int) : int * int =
    let wx, wy =
        if st.GraphicsMode = GM_ADVANCED then
            let fx = float32 x * st.WorldTransform.M11 + float32 y * st.WorldTransform.M21 + st.WorldTransform.Dx
            let fy = float32 x * st.WorldTransform.M12 + float32 y * st.WorldTransform.M22 + st.WorldTransform.Dy
            let rx = if fx >= 0.0f then int (fx + 0.5f) else int (fx - 0.5f)
            let ry = if fy >= 0.0f then int (fy + 0.5f) else int (fy - 0.5f)
            rx, ry
        else
            x, y
    let dx =
        if st.WindowExtX = st.ViewportExtX then
            (wx - st.WindowOrgX) + st.ViewportOrgX
        elif st.WindowExtX <> 0 then
            ((wx - st.WindowOrgX) * st.ViewportExtX) / st.WindowExtX + st.ViewportOrgX
        else
            wx + st.ViewportOrgX
    let dy =
        if st.WindowExtY = st.ViewportExtY then
            (wy - st.WindowOrgY) + st.ViewportOrgY
        elif st.WindowExtY <> 0 then
            ((wy - st.WindowOrgY) * st.ViewportExtY) / st.WindowExtY + st.ViewportOrgY
        else
            wy + st.ViewportOrgY
    dx, dy

let dpToLp (st: DCState) (dx: int) (dy: int) : int * int =
    let wx =
        if st.ViewportExtX = st.WindowExtX then
            (dx - st.ViewportOrgX) + st.WindowOrgX
        elif st.ViewportExtX <> 0 then
            ((dx - st.ViewportOrgX) * st.WindowExtX) / st.ViewportExtX + st.WindowOrgX
        else
            dx - st.ViewportOrgX
    let wy =
        if st.ViewportExtY = st.WindowExtY then
            (dy - st.ViewportOrgY) + st.WindowOrgY
        elif st.ViewportExtY <> 0 then
            ((dy - st.ViewportOrgY) * st.WindowExtY) / st.ViewportExtY + st.WindowOrgY
        else
            dy - st.ViewportOrgY
    if st.GraphicsMode = GM_ADVANCED then
        let m = st.WorldTransform
        let det = m.M11 * m.M22 - m.M12 * m.M21
        if det <> 0.0f then
            let rx = float32 wx - m.Dx
            let ry = float32 wy - m.Dy
            let lx = (rx * m.M22 - ry * m.M21) / det
            let ly = (ry * m.M11 - rx * m.M12) / det
            let ix = if lx >= 0.0f then int (lx + 0.5f) else int (lx - 0.5f)
            let iy = if ly >= 0.0f then int (ly + 0.5f) else int (ly - 0.5f)
            ix, iy
        else
            wx, wy
    else
        wx, wy

let private dcClipAllow (dc: GdiDC) (bm: GdiBitmap) (x: int) (y: int) : bool =
    if x < 0 || y < 0 || x >= bm.Width || y >= bm.Height then
        false
    else
        match dc.State.ClipRects with
        | None -> true
        | Some rects -> rgnPtIn rects x y

// ---- Off-Heap Pixel I/O (1/4/8/16/24/32 bpp, top-down & bottom-up) ----

let inline private rowAddr (bm: GdiBitmap) (y: int) : int64 =
    let storageY = if bm.TopDown then y else (bm.Height - 1 - y)
    bm.Bits + int64 storageY * int64 bm.Stride

/// Read a pixel at (x, y) as internal BGRA32 (0xAARRGGBB).
let readPixelBgra (bm: GdiBitmap) (x: int) (y: int) : uint32 =
    if bm.Bits = 0L || x < 0 || y < 0 || x >= bm.Width || y >= bm.Height then
        0xFF000000u
    else
        let row = rowAddr bm y
        let bpp = bm.Bpp
        if bpp = 32 then
            ptrReadU32 (row + int64 x * 4L)
        elif bpp = 24 then
            let off = row + int64 x * 3L
            let b = uint32 (ptrRead8 off)
            let g = uint32 (ptrRead8 (off + 1L))
            let r = uint32 (ptrRead8 (off + 2L))
            0xFF000000u ||| (r <<< 16) ||| (g <<< 8) ||| b
        elif bpp = 16 then
            let v = ptrRead16 (row + int64 x * 2L)
            let r5 = (v >>> 10) &&& 0x1F
            let g5 = (v >>> 5) &&& 0x1F
            let b5 = v &&& 0x1F
            let r = uint32 ((r5 <<< 3) ||| (r5 >>> 2))
            let g = uint32 ((g5 <<< 3) ||| (g5 >>> 2))
            let b = uint32 ((b5 <<< 3) ||| (b5 >>> 2))
            0xFF000000u ||| (r <<< 16) ||| (g <<< 8) ||| b
        elif bpp = 8 then
            let idx = ptrRead8 (row + int64 x)
            if idx < bm.Palette.Length then bm.Palette.[idx] else 0xFF000000u
        elif bpp = 4 then
            let byteVal = ptrRead8 (row + int64 (x >>> 1))
            let idx = if (x &&& 1) = 0 then (byteVal >>> 4) &&& 0xF else byteVal &&& 0xF
            if idx < bm.Palette.Length then bm.Palette.[idx] else 0xFF000000u
        elif bpp = 1 then
            let byteVal = ptrRead8 (row + int64 (x >>> 3))
            let idx = (byteVal >>> (7 - (x &&& 7))) &&& 1
            if idx < bm.Palette.Length then bm.Palette.[idx] else 0xFF000000u
        else
            0xFF000000u

let private nearestPaletteIdx (pal: uint32[]) (bgra: uint32) : int =
    if pal.Length = 0 then 0
    else
        let r = int ((bgra >>> 16) &&& 0xFFu)
        let g = int ((bgra >>> 8) &&& 0xFFu)
        let b = int (bgra &&& 0xFFu)
        let mutable bestIdx = 0
        let mutable bestDist = 0x7FFFFFFF
        let mutable i = 0
        while i < pal.Length do
            let p = pal.[i]
            let dr = r - int ((p >>> 16) &&& 0xFFu)
            let dg = g - int ((p >>> 8) &&& 0xFFu)
            let db = b - int (p &&& 0xFFu)
            let dist = dr * dr + dg * dg + db * db
            if dist < bestDist then
                bestDist <- dist
                bestIdx <- i
            i <- i + 1
        bestIdx

/// Write a pixel at (x, y) from internal BGRA32 (0xAARRGGBB).
let writePixelBgra (bm: GdiBitmap) (x: int) (y: int) (bgra: uint32) : unit =
    if bm.Bits <> 0L && x >= 0 && y >= 0 && x < bm.Width && y < bm.Height then
        let row = rowAddr bm y
        let bpp = bm.Bpp
        if bpp = 32 then
            ptrWriteU32 (row + int64 x * 4L) bgra
        elif bpp = 24 then
            let off = row + int64 x * 3L
            ptrWrite8 off (int (bgra &&& 0xFFu))
            ptrWrite8 (off + 1L) (int ((bgra >>> 8) &&& 0xFFu))
            ptrWrite8 (off + 2L) (int ((bgra >>> 16) &&& 0xFFu))
        elif bpp = 16 then
            let b5 = int ((bgra >>> 3) &&& 0x1Fu)
            let g5 = int ((bgra >>> 11) &&& 0x1Fu)
            let r5 = int ((bgra >>> 19) &&& 0x1Fu)
            ptrWrite16 (row + int64 x * 2L) ((r5 <<< 10) ||| (g5 <<< 5) ||| b5)
        elif bpp = 8 then
            let idx = nearestPaletteIdx bm.Palette bgra
            ptrWrite8 (row + int64 x) idx
        elif bpp = 4 then
            let idx = nearestPaletteIdx bm.Palette bgra &&& 0xF
            let off = row + int64 (x >>> 1)
            let cur = ptrRead8 off
            let next = if (x &&& 1) = 0 then (cur &&& 0x0F) ||| (idx <<< 4) else (cur &&& 0xF0) ||| idx
            ptrWrite8 off next
        elif bpp = 1 then
            let idx = nearestPaletteIdx bm.Palette bgra &&& 1
            let off = row + int64 (x >>> 3)
            let mask = 1 <<< (7 - (x &&& 7))
            let cur = ptrRead8 off
            let next = if idx <> 0 then cur ||| mask else cur &&& (~~~mask)
            ptrWrite8 off next

// ---- ROP2, ROP3, Brush Sampling, and Premultiplied Alpha Blend ----

let applyRop2 (rop2: int) (penBgra: uint32) (dstBgra: uint32) : uint32 =
    let p = penBgra &&& 0x00FFFFFFu
    let d = dstBgra &&& 0x00FFFFFFu
    let rgb =
        if rop2 = R2_COPYPEN then p
        elif rop2 = R2_BLACK then 0u
        elif rop2 = R2_WHITE then 0x00FFFFFFu
        elif rop2 = R2_NOP then d
        elif rop2 = R2_NOT then (~~~d) &&& 0x00FFFFFFu
        elif rop2 = R2_XORPEN then p ^^^ d
        elif rop2 = R2_NOTCOPYPEN then (~~~p) &&& 0x00FFFFFFu
        elif rop2 = R2_MASKPEN then p &&& d
        elif rop2 = R2_MERGEPEN then p ||| d
        elif rop2 = R2_NOTMERGEPEN then (~~~(p ||| d)) &&& 0x00FFFFFFu
        elif rop2 = R2_MASKNOTPEN then ((~~~p) &&& d) &&& 0x00FFFFFFu
        elif rop2 = R2_MASKPENNOT then (p &&& (~~~d)) &&& 0x00FFFFFFu
        elif rop2 = R2_NOTMASKPEN then (~~~(p &&& d)) &&& 0x00FFFFFFu
        elif rop2 = R2_NOTXORPEN then (~~~(p ^^^ d)) &&& 0x00FFFFFFu
        elif rop2 = R2_MERGENOTPEN then ((~~~p) ||| d) &&& 0x00FFFFFFu
        elif rop2 = R2_MERGEPENNOT then (p ||| (~~~d)) &&& 0x00FFFFFFu
        else p
    0xFF000000u ||| rgb

/// General Win32 ternary ROP3 evaluator (fast paths for common codes + exact 8-bit truth table).
let applyRop3 (rop: uint32) (pat: uint32) (src: uint32) (dst: uint32) : uint32 =
    if rop = SRCCOPY then src
    elif rop = PATCOPY then pat
    elif rop = BLACKNESS then 0xFF000000u
    elif rop = WHITENESS then 0xFFFFFFFFu
    elif rop = SRCAND then (src &&& dst) ||| 0xFF000000u
    elif rop = SRCPAINT then (src ||| dst) ||| 0xFF000000u
    elif rop = SRCINVERT then ((src ^^^ dst) &&& 0x00FFFFFFu) ||| 0xFF000000u
    elif rop = NOTSRCCOPY then ((~~~src) &&& 0x00FFFFFFu) ||| 0xFF000000u
    elif rop = DSTINVERT then ((~~~dst) &&& 0x00FFFFFFu) ||| 0xFF000000u
    elif rop = PATINVERT then ((pat ^^^ dst) &&& 0x00FFFFFFu) ||| 0xFF000000u
    elif rop = MERGECOPY then (src &&& pat) ||| 0xFF000000u
    elif rop = MERGEPAINT then (((~~~src) ||| dst) &&& 0x00FFFFFFu) ||| 0xFF000000u
    elif rop = SRCERASE then (src &&& (~~~dst)) ||| 0xFF000000u
    elif rop = NOTSRCERASE then ((~~~(src ||| dst)) &&& 0x00FFFFFFu) ||| 0xFF000000u
    elif rop = PATPAINT then ((pat ||| (~~~src) ||| dst) &&& 0x00FFFFFFu) ||| 0xFF000000u
    else
        let code = int ((rop >>> 16) &&& 0xFFu)
        let p = pat &&& 0x00FFFFFFu
        let s = src &&& 0x00FFFFFFu
        let d = dst &&& 0x00FFFFFFu
        let np = (~~~p) &&& 0x00FFFFFFu
        let ns = (~~~s) &&& 0x00FFFFFFu
        let nd = (~~~d) &&& 0x00FFFFFFu
        let mutable res = 0u
        if (code &&& 0x01) <> 0 then res <- res ||| (np &&& ns &&& nd)
        if (code &&& 0x02) <> 0 then res <- res ||| (np &&& ns &&& d)
        if (code &&& 0x04) <> 0 then res <- res ||| (np &&& s &&& nd)
        if (code &&& 0x08) <> 0 then res <- res ||| (np &&& s &&& d)
        if (code &&& 0x10) <> 0 then res <- res ||| (p &&& ns &&& nd)
        if (code &&& 0x20) <> 0 then res <- res ||| (p &&& ns &&& d)
        if (code &&& 0x40) <> 0 then res <- res ||| (p &&& s &&& nd)
        if (code &&& 0x80) <> 0 then res <- res ||| (p &&& s &&& d)
        0xFF000000u ||| res

let private ropUsesSrc (rop: uint32) : bool =
    let code = int ((rop >>> 16) &&& 0xFFu)
    ((code &&& 0xCC) >>> 2) <> (code &&& 0x33)

/// Sample a brush at device coordinates (x, y). Returns None if transparent/null.
let sampleBrush (dc: GdiDC) (brush: GdiBrush) (x: int) (y: int) : uint32 option =
    if brush.Style = BS_NULL then
        None
    elif brush.Style = BS_SOLID then
        Some (colorRefToBgra brush.Color)
    elif brush.Style = BS_HATCHED then
        let bx = ((x - dc.State.BrushOrgX) &&& 7)
        let by = ((y - dc.State.BrushOrgY) &&& 7)
        let hit =
            if brush.Hatch = HS_HORIZONTAL then by = 3
            elif brush.Hatch = HS_VERTICAL then bx = 3
            elif brush.Hatch = HS_FDIAGONAL then bx = by
            elif brush.Hatch = HS_BDIAGONAL then (bx + by) = 7
            elif brush.Hatch = HS_CROSS then bx = 3 || by = 3
            elif brush.Hatch = HS_DIAGCROSS then bx = by || (bx + by) = 7
            else false
        if hit then
            Some (colorRefToBgra brush.Color)
        elif dc.State.BkMode = OPAQUE then
            Some (colorRefToBgra dc.State.BkColor)
        else
            None
    elif brush.Style = BS_PATTERN then
        match brush.Pattern with
        | None -> Some (colorRefToBgra brush.Color)
        | Some pat ->
            if pat.Width <= 0 || pat.Height <= 0 then
                Some (colorRefToBgra brush.Color)
            else
                let mutable px = (x - dc.State.BrushOrgX) % pat.Width
                let mutable py = (y - dc.State.BrushOrgY) % pat.Height
                if px < 0 then px <- px + pat.Width
                if py < 0 then py <- py + pat.Height
                Some (readPixelBgra pat px py)
    else
        Some (colorRefToBgra brush.Color)

/// Premultiplied BGRA source over destination (exact Rbt.Renderer.PixelRaster.blend math).
let inline blendPremulBgra (src: uint32) (dst: uint32) : uint32 =
    let sa = src >>> 24
    if sa = 255u then src
    elif sa = 0u then dst
    else
        let inv = 255u - sa
        let inline scale pair =
            let biased = pair * inv + 0x00800080u
            ((biased + ((biased >>> 8) &&& 0x00FF00FFu)) >>> 8) &&& 0x00FF00FFu
        let rb = (src &&& 0x00FF00FFu) + scale (dst &&& 0x00FF00FFu)
        let ag = ((src >>> 8) &&& 0x00FF00FFu) + scale ((dst >>> 8) &&& 0x00FF00FFu)
        rb ||| (ag <<< 8)

let private plotClippedRop2 (dc: GdiDC) (bm: GdiBitmap) (x: int) (y: int) (bgra: uint32) : unit =
    if dcClipAllow dc bm x y then
        if dc.State.Rop2 = R2_COPYPEN then
            writePixelBgra bm x y bgra
        else
            let dst = readPixelBgra bm x y
            writePixelBgra bm x y (applyRop2 dc.State.Rop2 bgra dst)

let private fillBrushPixel (dc: GdiDC) (bm: GdiBitmap) (brush: GdiBrush) (x: int) (y: int) : unit =
    if dcClipAllow dc bm x y then
        match sampleBrush dc brush x y with
        | Some bgra ->
            if dc.State.Rop2 = R2_COPYPEN then
                writePixelBgra bm x y bgra
            else
                let dst = readPixelBgra bm x y
                writePixelBgra bm x y (applyRop2 dc.State.Rop2 bgra dst)
        | None -> ()

// ---- DC & Object Creation / Selection ----

let createCompatibleDC (hdc: int64) : int64 =
    let w, h =
        match lookupDC hdc with
        | Some dc -> dc.Width, dc.Height
        | None -> 1024, 768
    allocDC MemoryDC w h

/// Capability-gated display DC creation (CreateDCW("DISPLAY", ...) / GetDC(NULL)).
/// NEVER binds to host framebuffer! Always returns an IsolatedDisplayDC.
let createIsolatedDisplayDC () : int64 =
    allocDC IsolatedDisplayDC 1024 768

/// Explicitly capability-granted surface DC wrapping a known off-heap surface buffer.
let createSurfaceDC (w: int) (h: int) (stride: int) (bits: int64) (topDown: bool) : int64 =
    match wrapExternalSurface w h stride bits topDown with
    | None -> 0L
    | Some bm -> allocDC (SurfaceDC bm) w h

let createBitmapObj (w: int) (h: int) (bpp: int) (topDown: bool) (isDib: bool) : int64 =
    let normBpp =
        if bpp <= 1 then 1
        elif bpp <= 4 then 4
        elif bpp <= 8 then 8
        elif bpp <= 16 then 16
        elif bpp <= 24 then 24
        else 32
    match allocBitmapRecord w h normBpp topDown isDib false with
    | None -> 0L
    | Some bm ->
        let handle = allocObj (ObjBitmap bm)
        if handle = 0L then
            releaseBitmapMemory bm
            0L
        else
            handle

let createCompatibleBitmap (hdc: int64) (w: int) (h: int) : int64 =
    if w <= 0 || h <= 0 then
        0L
    else
        let bpp =
            match lookupDC hdc with
            | Some dc ->
                match dc.Kind with
                | MemoryDC ->
                    match getDCTargetBitmap dc with
                    | Some bm -> bm.Bpp
                    | None -> 32
                | SurfaceDC bm -> bm.Bpp
                | IsolatedDisplayDC -> 32
            | None -> 32
        createBitmapObj w h bpp true false

let createSolidBrush (color: uint32) : int64 =
    allocObj (ObjBrush { Style = BS_SOLID; Color = color &&& 0x00FFFFFFu; Hatch = 0; Pattern = None; IsStock = false; IsDCBrush = false; SelectedCount = 0 })

let createHatchBrush (hatch: int) (color: uint32) : int64 =
    allocObj (ObjBrush { Style = BS_HATCHED; Color = color &&& 0x00FFFFFFu; Hatch = hatch; Pattern = None; IsStock = false; IsDCBrush = false; SelectedCount = 0 })

let createPatternBrush (hbmp: int64) : int64 =
    match lookupObj hbmp with
    | Some (ObjBitmap bm) ->
        match cloneBitmapOffHeap bm with
        | None -> 0L
        | Some copy ->
            let h = allocObj (ObjBrush { Style = BS_PATTERN; Color = 0u; Hatch = 0; Pattern = Some copy; IsStock = false; IsDCBrush = false; SelectedCount = 0 })
            if h = 0L then releaseBitmapMemory copy
            h
    | _ -> 0L

let createBrushIndirect (style: int) (color: uint32) (hatch: int) : int64 =
    if style = BS_NULL then
        allocObj (ObjBrush { Style = BS_NULL; Color = 0u; Hatch = 0; Pattern = None; IsStock = false; IsDCBrush = false; SelectedCount = 0 })
    elif style = BS_HATCHED then
        createHatchBrush hatch color
    else
        createSolidBrush color

let createPen (style: int) (width: int) (color: uint32) (isExt: bool) : int64 =
    let w = if width < 1 then 1 else width
    allocObj (ObjPen { Style = style &&& 0xF; Width = w; Color = color &&& 0x00FFFFFFu; IsExtPen = isExt; IsStock = false; IsDCPen = false; SelectedCount = 0 })

let createFontObj (height: int) (width: int) (escapement: int) (orientation: int) (weight: int)
                  (italic: bool) (underline: bool) (strikeOut: bool) (charSet: int)
                  (outPrec: int) (clipPrec: int) (quality: int) (pitchAndFamily: int)
                  (faceChars: int[]) : int64 =
    let isFixed =
        ((pitchAndFamily &&& 3) = 1)
        || equalsAsciiIgnoreCase faceChars "Courier"
        || equalsAsciiIgnoreCase faceChars "Courier New"
        || equalsAsciiIgnoreCase faceChars "Consolas"
        || equalsAsciiIgnoreCase faceChars "Fixedsys"
        || equalsAsciiIgnoreCase faceChars "Terminal"
        || equalsAsciiIgnoreCase faceChars "Lucida Console"
    let f : GdiFont =
        { Height = height
          Width = width
          Escapement = escapement
          Orientation = orientation
          Weight = weight
          Italic = italic
          Underline = underline
          StrikeOut = strikeOut
          CharSet = charSet
          OutPrecision = outPrec
          ClipPrecision = clipPrec
          Quality = quality
          PitchAndFamily = pitchAndFamily
          FaceChars = faceChars
          PixelHeight = resolvePixelHeight height
          IsFixedPitch = isFixed
          IsStock = false
          SelectedCount = 0 }
    allocObj (ObjFont f)

let createRectRgn (l: int) (t: int) (r: int) (b: int) : int64 =
    allocObj (ObjRegion { Rects = rgnRect l t r b })

let createEllipticRgn (l: int) (t: int) (r: int) (b: int) : int64 =
    let x0 = minI l r
    let y0 = minI t b
    let x1 = maxI l r
    let y1 = maxI t b
    let w = x1 - x0
    let h = y1 - y0
    if w <= 0 || h <= 0 then
        allocObj (ObjRegion { Rects = emptyRects })
    else
        let tmp : GdiRect[] = Array.zeroCreate h
        let mutable count = 0
        let rx2 = int64 w * int64 w
        let ry2 = int64 h * int64 h
        let mutable dy = 0
        while dy < h do
            let cy = int64 (2 * dy + 1 - h)
            let rem = (ry2 - cy * cy) * rx2
            if rem > 0L then
                let halfX = int (isqrt64 (rem / ry2))
                let sx = x0 + (w - halfX) / 2
                let ex = x0 + (w + halfX + 1) / 2
                let cl = maxI x0 sx
                let cr = minI x1 ex
                if cl < cr then
                    tmp.[count] <- { Left = cl; Top = y0 + dy; Right = cr; Bottom = y0 + dy + 1 }
                    count <- count + 1
            dy <- dy + 1
        let rects : GdiRect[] = Array.zeroCreate count
        for i = 0 to count - 1 do rects.[i] <- tmp.[i]
        allocObj (ObjRegion { Rects = rects })

let createRoundRectRgn (l: int) (t: int) (r: int) (b: int) (ew: int) (eh: int) : int64 =
    let x0 = minI l r
    let y0 = minI t b
    let x1 = maxI l r
    let y1 = maxI t b
    let w = x1 - x0
    let h = y1 - y0
    if w <= 0 || h <= 0 then
        allocObj (ObjRegion { Rects = emptyRects })
    else
        let rx = minI (absI ew / 2) (w / 2)
        let ry = minI (absI eh / 2) (h / 2)
        if rx <= 0 || ry <= 0 then
            createRectRgn x0 y0 x1 y1
        else
            let tmp : GdiRect[] = Array.zeroCreate h
            let mutable count = 0
            let mutable dy = 0
            while dy < h do
                let inset =
                    if dy < ry then
                        let ny = int64 (ry - dy)
                        let rem = int64 (ry * ry) - ny * ny
                        let dx = int (isqrt64 ((rem * int64 (rx * rx)) / int64 (ry * ry)))
                        maxI 0 (rx - dx)
                    elif dy >= h - ry then
                        let ny = int64 (dy - (h - 1 - ry))
                        let rem = int64 (ry * ry) - ny * ny
                        let dx = int (isqrt64 ((rem * int64 (rx * rx)) / int64 (ry * ry)))
                        maxI 0 (rx - dx)
                    else
                        0
                let cl = x0 + inset
                let cr = x1 - inset
                if cl < cr then
                    if count > 0 && tmp.[count - 1].Left = cl && tmp.[count - 1].Right = cr && tmp.[count - 1].Bottom = y0 + dy then
                        let prev = tmp.[count - 1]
                        tmp.[count - 1] <- { prev with Bottom = y0 + dy + 1 }
                    else
                        tmp.[count] <- { Left = cl; Top = y0 + dy; Right = cr; Bottom = y0 + dy + 1 }
                        count <- count + 1
                dy <- dy + 1
            let rects : GdiRect[] = Array.zeroCreate count
            for i = 0 to count - 1 do rects.[i] <- tmp.[i]
            allocObj (ObjRegion { Rects = rects })

/// Win32 SelectObject: returns previous handle for Bitmap/Pen/Brush/Font,
/// or region complexity (NULLREGION/SIMPLEREGION/COMPLEXREGION) for Region!
let selectObject (hdc: int64) (hobj: int64) : int64 =
    match lookupDC hdc with
    | None -> 0L
    | Some dc ->
        match lookupObj hobj with
        | None -> 0L
        | Some (ObjBitmap bm) ->
            match dc.Kind with
            | MemoryDC ->
                // A non-stock bitmap cannot be simultaneously selected into two different DCs.
                if not bm.IsStock && bm.SelectedCount > 0 && dc.State.BitmapH <> hobj then
                    0L
                else
                    let prev = dc.State.BitmapH
                    if prev <> hobj then
                        adjustSelectedCount prev -1
                        adjustSelectedCount hobj 1
                        dc.State.BitmapH <- hobj
                    prev
            | _ -> 0L
        | Some (ObjPen _) ->
            let prev = dc.State.PenH
            if prev <> hobj then
                adjustSelectedCount prev -1
                adjustSelectedCount hobj 1
                dc.State.PenH <- hobj
            prev
        | Some (ObjBrush _) ->
            let prev = dc.State.BrushH
            if prev <> hobj then
                adjustSelectedCount prev -1
                adjustSelectedCount hobj 1
                dc.State.BrushH <- hobj
            prev
        | Some (ObjFont _) ->
            let prev = dc.State.FontH
            if prev <> hobj then
                adjustSelectedCount prev -1
                adjustSelectedCount hobj 1
                dc.State.FontH <- hobj
            prev
        | Some (ObjRegion rgn) ->
            let copy = cloneRects rgn.Rects
            dc.State.ClipRects <- Some copy
            int64 (rgnComplexity copy)
        | Some (ObjPalette _) ->
            // Win32 SelectObject rejects palettes (use SelectPalette)
            0L

let selectPalette (hdc: int64) (hpal: int64) : int64 =
    match lookupDC hdc, lookupObj hpal with
    | Some dc, Some (ObjPalette _) ->
        let prev = dc.State.PaletteH
        if prev <> hpal then
            adjustSelectedCount prev -1
            adjustSelectedCount hpal 1
            dc.State.PaletteH <- hpal
        prev
    | _ -> 0L

// ---- Clipping & Region Operations ----

let combineRgn (hrgnDst: int64) (hrgnSrc1: int64) (hrgnSrc2: int64) (mode: int) : int =
    match lookupObj hrgnDst, lookupObj hrgnSrc1 with
    | Some (ObjRegion dst), Some (ObjRegion src1) ->
        if mode = RGN_COPY then
            dst.Rects <- cloneRects src1.Rects
            rgnComplexity dst.Rects
        else
            match lookupObj hrgnSrc2 with
            | Some (ObjRegion src2) ->
                let res = rgnCombineRects src1.Rects src2.Rects mode
                dst.Rects <- res
                rgnComplexity res
            | _ -> RGN_ERROR
    | _ -> RGN_ERROR

let selectClipRgn (hdc: int64) (hrgn: int64) : int =
    match lookupDC hdc with
    | None -> RGN_ERROR
    | Some dc ->
        if hrgn = 0L then
            dc.State.ClipRects <- None
            SIMPLEREGION
        else
            match lookupObj hrgn with
            | Some (ObjRegion rgn) ->
                let copy = cloneRects rgn.Rects
                dc.State.ClipRects <- Some copy
                rgnComplexity copy
            | _ -> RGN_ERROR

let private dcSurfaceRects (dc: GdiDC) : GdiRect[] =
    match getDCTargetBitmap dc with
    | Some bm -> rgnRect 0 0 bm.Width bm.Height
    | None -> rgnRect 0 0 dc.Width dc.Height

let intersectClipRect (hdc: int64) (l: int) (t: int) (r: int) (b: int) : int =
    match lookupDC hdc with
    | None -> RGN_ERROR
    | Some dc ->
        let x0, y0 = lpToDp dc.State l t
        let x1, y1 = lpToDp dc.State r b
        let rc = rgnRect x0 y0 x1 y1
        let cur =
            match dc.State.ClipRects with
            | None -> dcSurfaceRects dc
            | Some existing -> existing
        let next = rgnCombineRects cur rc RGN_AND
        dc.State.ClipRects <- Some next
        rgnComplexity next

let excludeClipRect (hdc: int64) (l: int) (t: int) (r: int) (b: int) : int =
    match lookupDC hdc with
    | None -> RGN_ERROR
    | Some dc ->
        let x0, y0 = lpToDp dc.State l t
        let x1, y1 = lpToDp dc.State r b
        let rc = rgnRect x0 y0 x1 y1
        let cur =
            match dc.State.ClipRects with
            | None -> dcSurfaceRects dc
            | Some existing -> existing
        let next = rgnCombineRects cur rc RGN_DIFF
        dc.State.ClipRects <- Some next
        rgnComplexity next

let getClipBox (hdc: int64) : int * GdiRect =
    match lookupDC hdc with
    | None -> RGN_ERROR, { Left = 0; Top = 0; Right = 0; Bottom = 0 }
    | Some dc ->
        let rects =
            match dc.State.ClipRects with
            | None -> dcSurfaceRects dc
            | Some existing ->
                rgnCombineRects existing (dcSurfaceRects dc) RGN_AND
        let c = rgnComplexity rects
        if c = NULLREGION then
            NULLREGION, { Left = 0; Top = 0; Right = 0; Bottom = 0 }
        else
            let bb = rgnBounds rects
            let lx0, ly0 = dpToLp dc.State bb.Left bb.Top
            let lx1, ly1 = dpToLp dc.State bb.Right bb.Bottom
            c, { Left = minI lx0 lx1; Top = minI ly0 ly1; Right = maxI lx0 lx1; Bottom = maxI ly0 ly1 }

let getClipRgn (hdc: int64) (hrgn: int64) : int =
    match lookupDC hdc, lookupObj hrgn with
    | Some dc, Some (ObjRegion rgn) ->
        match dc.State.ClipRects with
        | None -> 0 // No application-defined clip region
        | Some rects ->
            rgn.Rects <- cloneRects rects
            1
    | _ -> -1

let offsetRgn (hrgn: int64) (dx: int) (dy: int) : int =
    match lookupObj hrgn with
    | Some (ObjRegion rgn) ->
        rgn.Rects <- rgnOffset rgn.Rects dx dy
        rgnComplexity rgn.Rects
    | _ -> RGN_ERROR

let setRectRgn (hrgn: int64) (l: int) (t: int) (r: int) (b: int) : bool =
    match lookupObj hrgn with
    | Some (ObjRegion rgn) ->
        rgn.Rects <- rgnRect l t r b
        true
    | _ -> false

let ptInRegion (hrgn: int64) (x: int) (y: int) : bool =
    match lookupObj hrgn with
    | Some (ObjRegion rgn) -> rgnPtIn rgn.Rects x y
    | _ -> false

let rectVisible (hdc: int64) (l: int) (t: int) (r: int) (b: int) : bool =
    match lookupDC hdc with
    | None -> false
    | Some dc ->
        let x0, y0 = lpToDp dc.State l t
        let x1, y1 = lpToDp dc.State r b
        let rc = { Left = minI x0 x1; Top = minI y0 y1; Right = maxI x0 x1; Bottom = maxI y0 y1 }
        let rects =
            match dc.State.ClipRects with
            | None -> dcSurfaceRects dc
            | Some existing -> rgnCombineRects existing (dcSurfaceRects dc) RGN_AND
        rgnRectIntersects rects rc

// ---- Blitting Engine ----

let setPixel (hdc: int64) (x: int) (y: int) (cr: uint32) : uint32 =
    match lookupDC hdc with
    | None -> CLR_INVALID
    | Some dc ->
        match getDCTargetBitmap dc with
        | None -> CLR_INVALID
        | Some bm ->
            let dx, dy = lpToDp dc.State x y
            if not (dcClipAllow dc bm dx dy) then
                CLR_INVALID
            else
                let bgra = colorRefToBgra cr
                writePixelBgra bm dx dy bgra
                bgraToColorRef (readPixelBgra bm dx dy)

let getPixel (hdc: int64) (x: int) (y: int) : uint32 =
    match lookupDC hdc with
    | None -> CLR_INVALID
    | Some dc ->
        if isIsolatedDisplayDC dc then
            CLR_INVALID // Capability gate: NEVER scrape screen!
        else
            match getDCTargetBitmap dc with
            | None -> CLR_INVALID
            | Some bm ->
                let dx, dy = lpToDp dc.State x y
                if dx < 0 || dy < 0 || dx >= bm.Width || dy >= bm.Height then
                    CLR_INVALID
                else
                    bgraToColorRef (readPixelBgra bm dx dy)

let patBlt (hdc: int64) (x: int) (y: int) (w: int) (h: int) (rop: uint32) : bool =
    match lookupDC hdc with
    | None -> false
    | Some dc ->
        if isIsolatedDisplayDC dc then
            true // Isolated display writes are benign no-ops (no host leak)
        else
            match getDCTargetBitmap dc with
            | None -> false
            | Some bm ->
                let x0, y0 = lpToDp dc.State x y
                let x1, y1 = lpToDp dc.State (x + w) (y + h)
                let left = maxI 0 (minI x0 x1)
                let top = maxI 0 (minI y0 y1)
                let right = minI bm.Width (maxI x0 x1)
                let bottom = minI bm.Height (maxI y0 y1)
                let brushOpt = getDCBrush dc
                let mutable py = top
                while py < bottom do
                    let mutable px = left
                    while px < right do
                        if dcClipAllow dc bm px py then
                            let patBgra =
                                match brushOpt with
                                | Some br ->
                                    match sampleBrush dc br px py with
                                    | Some c -> c
                                    | None -> 0xFFFFFFFFu
                                | None -> 0xFFFFFFFFu
                            let dstBgra = if rop = PATCOPY || rop = BLACKNESS || rop = WHITENESS then 0u else readPixelBgra bm px py
                            writePixelBgra bm px py (applyRop3 rop patBgra 0u dstBgra)
                        px <- px + 1
                    py <- py + 1
                true


let bitBlt (hdcDst: int64) (xDst: int) (yDst: int) (w: int) (h: int)
           (hdcSrc: int64) (xSrc: int) (ySrc: int) (rop: uint32) : bool =
    if w <= 0 || h <= 0 then
        true
    elif not (ropUsesSrc rop) then
        patBlt hdcDst xDst yDst w h rop
    else
        match lookupDC hdcDst, lookupDC hdcSrc with
        | Some dstDC, Some srcDC ->
            // Capability gate: reading from an IsolatedDisplayDC is strictly denied!
            if isIsolatedDisplayDC srcDC then
                false
            elif isIsolatedDisplayDC dstDC then
                true
            else
                match getDCTargetBitmap dstDC, getDCTargetBitmap srcDC with
                | Some dstBm, Some srcBm ->
                    let dx0, dy0 = lpToDp dstDC.State xDst yDst
                    let sx0, sy0 = lpToDp srcDC.State xSrc ySrc
                    let brushOpt = getDCBrush dstDC
                    let sameBits = dstBm.Bits <> 0L && dstBm.Bits = srcBm.Bits
                    // Overlap-safe iteration order when blitting within the same bitmap!
                    let yStart, yEnd, yStep =
                        if sameBits && dy0 > sy0 then (h - 1, -1, -1) else (0, h, 1)
                    let xStart, xEnd, xStep =
                        if sameBits && dx0 > sx0 then (w - 1, -1, -1) else (0, w, 1)
                    let mutable row = yStart
                    while row <> yEnd do
                        let py = dy0 + row
                        let sy = sy0 + row
                        if py >= 0 && py < dstBm.Height && sy >= 0 && sy < srcBm.Height then
                            let mutable col = xStart
                            while col <> xEnd do
                                let px = dx0 + col
                                let sx = sx0 + col
                                if sx >= 0 && sx < srcBm.Width && dcClipAllow dstDC dstBm px py then
                                    let sBgra = readPixelBgra srcBm sx sy
                                    if rop = SRCCOPY then
                                        writePixelBgra dstBm px py sBgra
                                    else
                                        let dBgra = readPixelBgra dstBm px py
                                        let pBgra =
                                            match brushOpt with
                                            | Some br ->
                                                match sampleBrush dstDC br px py with
                                                | Some c -> c
                                                | None -> 0xFFFFFFFFu
                                            | None -> 0xFFFFFFFFu
                                        writePixelBgra dstBm px py (applyRop3 rop pBgra sBgra dBgra)
                                col <- col + xStep
                        row <- row + yStep
                    true
                | _ -> false
        | _ -> false

let private sampleBilinear (bm: GdiBitmap) (fxFixed: int) (fyFixed: int) : uint32 =
    // Fixed-point 16.8 coordinates
    let x0 = fxFixed >>> 8
    let y0 = fyFixed >>> 8
    let tx = fxFixed &&& 0xFF
    let ty = fyFixed &&& 0xFF
    let cx0 = maxI 0 (minI (bm.Width - 1) x0)
    let cy0 = maxI 0 (minI (bm.Height - 1) y0)
    let cx1 = maxI 0 (minI (bm.Width - 1) (x0 + 1))
    let cy1 = maxI 0 (minI (bm.Height - 1) (y0 + 1))
    let p00 = readPixelBgra bm cx0 cy0
    let p10 = readPixelBgra bm cx1 cy0
    let p01 = readPixelBgra bm cx0 cy1
    let p11 = readPixelBgra bm cx1 cy1
    let w00 = (256 - tx) * (256 - ty)
    let w10 = tx * (256 - ty)
    let w01 = (256 - tx) * ty
    let w11 = tx * ty
    let inline interp shift =
        let c00 = int ((p00 >>> shift) &&& 0xFFu)
        let c10 = int ((p10 >>> shift) &&& 0xFFu)
        let c01 = int ((p01 >>> shift) &&& 0xFFu)
        let c11 = int ((p11 >>> shift) &&& 0xFFu)
        uint32 ((c00 * w00 + c10 * w10 + c01 * w01 + c11 * w11 + 32768) >>> 16)
    (interp 24 <<< 24) ||| (interp 16 <<< 16) ||| (interp 8 <<< 8) ||| interp 0

let stretchBlt (hdcDst: int64) (xDst: int) (yDst: int) (wDst: int) (hDst: int)
               (hdcSrc: int64) (xSrc: int) (ySrc: int) (wSrc: int) (hSrc: int) (rop: uint32) : bool =
    if wDst = 0 || hDst = 0 || wSrc = 0 || hSrc = 0 then
        true
    elif not (ropUsesSrc rop) then
        patBlt hdcDst xDst yDst wDst hDst rop
    else
        match lookupDC hdcDst, lookupDC hdcSrc with
        | Some dstDC, Some srcDC ->
            if isIsolatedDisplayDC srcDC then
                false
            elif isIsolatedDisplayDC dstDC then
                true
            else
                match getDCTargetBitmap dstDC, getDCTargetBitmap srcDC with
                | Some dstBm, Some srcBm ->
                    // If self-blitting with scaling, snapshot source off-heap so reads never see overwritten rows.
                    let sameBits = dstBm.Bits <> 0L && dstBm.Bits = srcBm.Bits
                    let effectiveSrc, tempOwned =
                        if sameBits then
                            match cloneBitmapOffHeap srcBm with
                            | Some snap -> snap, true
                            | None -> srcBm, false
                        else
                            srcBm, false
                    let dx0, dy0 = lpToDp dstDC.State xDst yDst
                    let sx0, sy0 = lpToDp srcDC.State xSrc ySrc
                    let absDW = absI wDst
                    let absDH = absI hDst
                    let dstOriginX = if wDst < 0 then dx0 + wDst else dx0
                    let dstOriginY = if hDst < 0 then dy0 + hDst else dy0
                    let flipX = (wDst < 0) <> (wSrc < 0)
                    let flipY = (hDst < 0) <> (hSrc < 0)
                    let absSW = absI wSrc
                    let absSH = absI hSrc
                    let srcOriginX = if wSrc < 0 then sx0 + wSrc else sx0
                    let srcOriginY = if hSrc < 0 then sy0 + hSrc else sy0
                    let bilinear = dstDC.State.StretchMode = HALFTONE
                    let brushOpt = getDCBrush dstDC
                    let mutable row = 0
                    while row < absDH do
                        let py = dstOriginY + row
                        if py >= 0 && py < dstBm.Height then
                            let sampleRow = if flipY then (absDH - 1 - row) else row
                            let fyFixed =
                                if absDH = 1 then (srcOriginY <<< 8)
                                else (srcOriginY <<< 8) + ((sampleRow * absSH * 256) / absDH)
                            let syNearest = srcOriginY + (sampleRow * absSH) / absDH
                            let mutable col = 0
                            while col < absDW do
                                let px = dstOriginX + col
                                if dcClipAllow dstDC dstBm px py then
                                    let sampleCol = if flipX then (absDW - 1 - col) else col
                                    let sBgra =
                                        if bilinear then
                                            let fxFixed =
                                                if absDW = 1 then (srcOriginX <<< 8)
                                                else (srcOriginX <<< 8) + ((sampleCol * absSW * 256) / absDW)
                                            sampleBilinear effectiveSrc fxFixed fyFixed
                                        else
                                            let sxNearest = srcOriginX + (sampleCol * absSW) / absDW
                                            readPixelBgra effectiveSrc sxNearest syNearest
                                    if rop = SRCCOPY then
                                        writePixelBgra dstBm px py sBgra
                                    else
                                        let dBgra = readPixelBgra dstBm px py
                                        let pBgra =
                                            match brushOpt with
                                            | Some br ->
                                                match sampleBrush dstDC br px py with
                                                | Some c -> c
                                                | None -> 0xFFFFFFFFu
                                            | None -> 0xFFFFFFFFu
                                        writePixelBgra dstBm px py (applyRop3 rop pBgra sBgra dBgra)
                                col <- col + 1
                        row <- row + 1
                    if tempOwned then releaseBitmapMemory effectiveSrc
                    true
                | _ -> false
        | _ -> false

/// Win32 GdiAlphaBlend / msimg32 AlphaBlend (AC_SRC_OVER with premultiplied source + SourceConstantAlpha).
let alphaBlend (hdcDst: int64) (xDst: int) (yDst: int) (wDst: int) (hDst: int)
               (hdcSrc: int64) (xSrc: int) (ySrc: int) (wSrc: int) (hSrc: int)
               (blendOp: int) (srcConstAlpha: int) (alphaFormat: int) : bool =
    if blendOp <> 0 || wDst <= 0 || hDst <= 0 || wSrc <= 0 || hSrc <= 0 then
        false
    else
        match lookupDC hdcDst, lookupDC hdcSrc with
        | Some dstDC, Some srcDC ->
            if isIsolatedDisplayDC srcDC then
                false
            elif isIsolatedDisplayDC dstDC then
                true
            else
                match getDCTargetBitmap dstDC, getDCTargetBitmap srcDC with
                | Some dstBm, Some srcBm ->
                    let dx0, dy0 = lpToDp dstDC.State xDst yDst
                    let sx0, sy0 = lpToDp srcDC.State xSrc ySrc
                    let sca = uint32 (srcConstAlpha &&& 0xFF)
                    let useSrcAlpha = (alphaFormat &&& 1) <> 0 // AC_SRC_ALPHA
                    let mutable row = 0
                    while row < hDst do
                        let py = dy0 + row
                        let sy = sy0 + (row * hSrc) / hDst
                        if py >= 0 && py < dstBm.Height && sy >= 0 && sy < srcBm.Height then
                            let mutable col = 0
                            while col < wDst do
                                let px = dx0 + col
                                let sx = sx0 + (col * wSrc) / wDst
                                if sx >= 0 && sx < srcBm.Width && dcClipAllow dstDC dstBm px py then
                                    let sRaw = readPixelBgra srcBm sx sy
                                    let dRaw = readPixelBgra dstBm px py
                                    let sr = (sRaw >>> 16) &&& 0xFFu
                                    let sg = (sRaw >>> 8) &&& 0xFFu
                                    let sb = sRaw &&& 0xFFu
                                    let sa = if useSrcAlpha then (sRaw >>> 24) &&& 0xFFu else 255u
                                    // Scale premultiplied source by SourceConstantAlpha (exact Win32 GdiAlphaBlend spec).
                                    let premulSrc =
                                        if sca = 255u then
                                            (sa <<< 24) ||| (sr <<< 16) ||| (sg <<< 8) ||| sb
                                        else
                                            let er = (sr * sca + 127u) / 255u
                                            let eg = (sg * sca + 127u) / 255u
                                            let eb = (sb * sca + 127u) / 255u
                                            let ea = (sa * sca + 127u) / 255u
                                            (ea <<< 24) ||| (er <<< 16) ||| (eg <<< 8) ||| eb
                                    writePixelBgra dstBm px py (blendPremulBgra premulSrc dRaw)
                                col <- col + 1
                        row <- row + 1
                    true
                | _ -> false
        | _ -> false

/// Win32 GdiTransparentBlt / msimg32 TransparentBlt (chroma-key blitting with scaling).
let transparentBlt (hdcDst: int64) (xDst: int) (yDst: int) (wDst: int) (hDst: int)
                   (hdcSrc: int64) (xSrc: int) (ySrc: int) (wSrc: int) (hSrc: int)
                   (crTransparent: uint32) : bool =
    if wDst <= 0 || hDst <= 0 || wSrc <= 0 || hSrc <= 0 then
        false
    else
        match lookupDC hdcDst, lookupDC hdcSrc with
        | Some dstDC, Some srcDC ->
            if isIsolatedDisplayDC srcDC then
                false
            elif isIsolatedDisplayDC dstDC then
                true
            else
                match getDCTargetBitmap dstDC, getDCTargetBitmap srcDC with
                | Some dstBm, Some srcBm ->
                    let dx0, dy0 = lpToDp dstDC.State xDst yDst
                    let sx0, sy0 = lpToDp srcDC.State xSrc ySrc
                    let keyRgb = colorRefToBgra crTransparent &&& 0x00FFFFFFu
                    let mutable row = 0
                    while row < hDst do
                        let py = dy0 + row
                        let sy = sy0 + (row * hSrc) / hDst
                        if py >= 0 && py < dstBm.Height && sy >= 0 && sy < srcBm.Height then
                            let mutable col = 0
                            while col < wDst do
                                let px = dx0 + col
                                let sx = sx0 + (col * wSrc) / wDst
                                if sx >= 0 && sx < srcBm.Width && dcClipAllow dstDC dstBm px py then
                                    let sRaw = readPixelBgra srcBm sx sy
                                    if (sRaw &&& 0x00FFFFFFu) <> keyRgb then
                                        writePixelBgra dstBm px py sRaw
                                col <- col + 1
                        row <- row + 1
                    true
                | _ -> false
        | _ -> false

// ---- Line & Shape Rasterization ----

let private penDashOn (style: int) (step: int) : bool =
    if style = PS_SOLID || style = PS_INSIDEFRAME then true
    elif style = PS_NULL then false
    elif style = PS_DASH then (step % 12) < 8
    elif style = PS_DOT then (step % 4) < 2
    elif style = PS_DASHDOT then
        let m = step % 16
        m < 8 || (m >= 11 && m < 13)
    elif style = PS_DASHDOTDOT then
        let m = step % 20
        m < 8 || (m >= 11 && m < 13) || (m >= 15 && m < 17)
    else true

let private drawLineCore (dc: GdiDC) (bm: GdiBitmap) (pen: GdiPen)
                         (x0: int) (y0: int) (x1: int) (y1: int) (includeEnd: bool) : unit =
    if pen.Style <> PS_NULL then
        let bgra = colorRefToBgra pen.Color
        let halfW = (pen.Width - 1) / 2
        let dx = absI (x1 - x0)
        let dy = -(absI (y1 - y0))
        let sx = if x0 < x1 then 1 else -1
        let sy = if y0 < y1 then 1 else -1
        let mutable x = x0
        let mutable y = y0
        let mutable err = dx + dy
        let mutable step = 0
        let mutable active = true
        while active do
            let isLast = (x = x1 && y = y1)
            if (not isLast || includeEnd) && penDashOn pen.Style step then
                if halfW = 0 then
                    plotClippedRop2 dc bm x y bgra
                else
                    let mutable oy = -halfW
                    while oy <= halfW do
                        let mutable ox = -halfW
                        while ox <= halfW do
                            plotClippedRop2 dc bm (x + ox) (y + oy) bgra
                            ox <- ox + 1
                        oy <- oy + 1
            if isLast then
                active <- false
            else
                let e2 = 2 * err
                if e2 >= dy then
                    err <- err + dy
                    x <- x + sx
                if e2 <= dx then
                    err <- err + dx
                    y <- y + sy
                step <- step + 1

let private pathPushPoint (dc: GdiDC) (x: int) (y: int) (newSub: bool) : unit =
    if dc.PathPts.Length = 0 then
        dc.PathPts <- Array.zeroCreate 256
        dc.PathSubStarts <- Array.zeroCreate 64
    if dc.PathCount >= dc.PathPts.Length then
        let grown : GdiPoint[] = Array.zeroCreate (dc.PathPts.Length * 2)
        for i = 0 to dc.PathCount - 1 do grown.[i] <- dc.PathPts.[i]
        dc.PathPts <- grown
    if newSub || dc.PathSubCount = 0 then
        if dc.PathSubCount >= dc.PathSubStarts.Length then
            let grown : int[] = Array.zeroCreate (dc.PathSubStarts.Length * 2)
            for i = 0 to dc.PathSubCount - 1 do grown.[i] <- dc.PathSubStarts.[i]
            dc.PathSubStarts <- grown
        dc.PathSubStarts.[dc.PathSubCount] <- dc.PathCount
        dc.PathSubCount <- dc.PathSubCount + 1
    dc.PathPts.[dc.PathCount] <- { X = x; Y = y }
    dc.PathCount <- dc.PathCount + 1

let moveToEx (hdc: int64) (x: int) (y: int) : (int * int) option =
    match lookupDC hdc with
    | None -> None
    | Some dc ->
        let prev = dc.State.PenX, dc.State.PenY
        dc.State.PenX <- x
        dc.State.PenY <- y
        if dc.PathOpen then
            pathPushPoint dc x y true
        Some prev

let lineTo (hdc: int64) (x: int) (y: int) : bool =
    match lookupDC hdc with
    | None -> false
    | Some dc ->
        let prevX, prevY = dc.State.PenX, dc.State.PenY
        dc.State.PenX <- x
        dc.State.PenY <- y
        if dc.PathOpen then
            if dc.PathCount = 0 then pathPushPoint dc prevX prevY true
            pathPushPoint dc x y false
            true
        elif isIsolatedDisplayDC dc then true
        else
            let x0, y0 = lpToDp dc.State prevX prevY
            let x1, y1 = lpToDp dc.State x y
            match getDCTargetBitmap dc, getDCPen dc with
            | Some bm, Some pen ->
                drawLineCore dc bm pen x0 y0 x1 y1 false
                true
            | _ -> false

let polyline (hdc: int64) (pts: GdiPoint[]) : bool =
    if pts.Length < 2 then false
    else
        match lookupDC hdc with
        | None -> false
        | Some dc ->
            if isIsolatedDisplayDC dc then true
            else
                match getDCTargetBitmap dc, getDCPen dc with
                | Some bm, Some pen ->
                    let mutable i = 0
                    while i < pts.Length - 1 do
                        let x0, y0 = lpToDp dc.State pts.[i].X pts.[i].Y
                        let x1, y1 = lpToDp dc.State pts.[i + 1].X pts.[i + 1].Y
                        drawLineCore dc bm pen x0 y0 x1 y1 (i = pts.Length - 2)
                        i <- i + 1
                    true
                | _ -> false

let rectangle (hdc: int64) (l: int) (t: int) (r: int) (b: int) : bool =
    match lookupDC hdc with
    | None -> false
    | Some dc ->
        if isIsolatedDisplayDC dc then true
        else
            match getDCTargetBitmap dc with
            | None -> false
            | Some bm ->
                let px0, py0 = lpToDp dc.State l t
                let px1, py1 = lpToDp dc.State r b
                let x0 = minI px0 px1
                let y0 = minI py0 py1
                let x1 = maxI px0 px1
                let y1 = maxI py0 py1
                if x0 < x1 && y0 < y1 then
                    match getDCBrush dc with
                    | Some br when br.Style <> BS_NULL ->
                        let fl = maxI 0 x0
                        let ft = maxI 0 y0
                        let fr = minI bm.Width (x1 - 1)
                        let fb = minI bm.Height (y1 - 1)
                        let mutable y = ft
                        while y < fb do
                            let mutable x = fl
                            while x < fr do
                                fillBrushPixel dc bm br x y
                                x <- x + 1
                            y <- y + 1
                    | _ -> ()
                    match getDCPen dc with
                    | Some pen when pen.Style <> PS_NULL ->
                        let rx1 = x1 - 1
                        let ry1 = y1 - 1
                        drawLineCore dc bm pen x0 y0 rx1 y0 true
                        drawLineCore dc bm pen rx1 y0 rx1 ry1 true
                        drawLineCore dc bm pen rx1 ry1 x0 ry1 true
                        drawLineCore dc bm pen x0 ry1 x0 y0 true
                    | _ -> ()
                true

let roundRect (hdc: int64) (l: int) (t: int) (r: int) (b: int) (ew: int) (eh: int) : bool =
    match lookupDC hdc with
    | None -> false
    | Some dc ->
        if isIsolatedDisplayDC dc then true
        else
            match getDCTargetBitmap dc with
            | None -> false
            | Some bm ->
                let px0, py0 = lpToDp dc.State l t
                let px1, py1 = lpToDp dc.State r b
                let x0 = minI px0 px1
                let y0 = minI py0 py1
                let x1 = maxI px0 px1
                let y1 = maxI py0 py1
                let w = x1 - x0
                let h = y1 - y0
                if w > 0 && h > 0 then
                    let rx = minI (absI ew / 2) (w / 2)
                    let ry = minI (absI eh / 2) (h / 2)
                    if rx <= 0 || ry <= 0 then
                        rectangle hdc l t r b
                    else
                        let brushOpt = getDCBrush dc
                        let penOpt = getDCPen dc
                        let penW = match penOpt with Some p when p.Style <> PS_NULL -> p.Width | _ -> 0
                        let penBgra = match penOpt with Some p -> colorRefToBgra p.Color | None -> 0xFF000000u
                        let mutable dy = 0
                        while dy < h do
                            let inset =
                                if dy < ry then
                                    let ny = int64 (ry - dy)
                                    let rem = int64 (ry * ry) - ny * ny
                                    let dx = int (isqrt64 ((rem * int64 (rx * rx)) / int64 (ry * ry)))
                                    maxI 0 (rx - dx)
                                elif dy >= h - ry then
                                    let ny = int64 (dy - (h - 1 - ry))
                                    let rem = int64 (ry * ry) - ny * ny
                                    let dx = int (isqrt64 ((rem * int64 (rx * rx)) / int64 (ry * ry)))
                                    maxI 0 (rx - dx)
                                else 0
                            let spanL = x0 + inset
                            let spanR = x1 - 1 - inset
                            let py = y0 + dy
                            if spanL <= spanR then
                                // Fill interior
                                match brushOpt with
                                | Some br when br.Style <> BS_NULL ->
                                    let mutable x = spanL
                                    while x <= spanR do
                                        fillBrushPixel dc bm br x py
                                        x <- x + 1
                                | _ -> ()
                                // Draw border
                                if penW > 0 then
                                    let isTopOrBot = dy < penW || dy >= h - penW
                                    if isTopOrBot then
                                        let mutable x = spanL
                                        while x <= spanR do
                                            plotClippedRop2 dc bm x py penBgra
                                            x <- x + 1
                                    else
                                        let mutable k = 0
                                        while k < penW do
                                            plotClippedRop2 dc bm (spanL + k) py penBgra
                                            plotClippedRop2 dc bm (spanR - k) py penBgra
                                            k <- k + 1
                            dy <- dy + 1
                        true
                else
                    true

let ellipse (hdc: int64) (l: int) (t: int) (r: int) (b: int) : bool =
    match lookupDC hdc with
    | None -> false
    | Some dc ->
        if isIsolatedDisplayDC dc then true
        else
            match getDCTargetBitmap dc with
            | None -> false
            | Some bm ->
                let px0, py0 = lpToDp dc.State l t
                let px1, py1 = lpToDp dc.State r b
                let x0 = minI px0 px1
                let y0 = minI py0 py1
                let x1 = maxI px0 px1
                let y1 = maxI py0 py1
                let w = x1 - x0
                let h = y1 - y0
                if w > 0 && h > 0 then
                    let brushOpt = getDCBrush dc
                    let penOpt = getDCPen dc
                    let penW = match penOpt with Some p when p.Style <> PS_NULL -> p.Width | _ -> 0
                    let penBgra = match penOpt with Some p -> colorRefToBgra p.Color | None -> 0xFF000000u
                    let rx2 = int64 w * int64 w
                    let ry2 = int64 h * int64 h
                    let innerW = maxI 0 (w - 2 * penW)
                    let innerH = maxI 0 (h - 2 * penW)
                    let irx2 = int64 innerW * int64 innerW
                    let iry2 = int64 innerH * int64 innerH
                    let mutable dy = 0
                    while dy < h do
                        let py = y0 + dy
                        if py >= 0 && py < bm.Height then
                            let cy = int64 (2 * dy + 1 - h)
                            let rem = (ry2 - cy * cy) * rx2
                            if rem > 0L then
                                let halfX = int (isqrt64 (rem / ry2))
                                let spanL = maxI x0 (x0 + (w - halfX) / 2)
                                let spanR = minI (x1 - 1) (x0 + (w + halfX) / 2)
                                // Compute inner span for outline thickness
                                let hasInner, inL, inR =
                                    if penW > 0 && innerW > 0 && innerH > 0 && dy >= penW && dy < h - penW then
                                        let icy = int64 (2 * (dy - penW) + 1 - innerH)
                                        let irem = (iry2 - icy * icy) * irx2
                                        if irem > 0L then
                                            let ihx = int (isqrt64 (irem / iry2))
                                            true, x0 + penW + (innerW - ihx) / 2, x0 + penW + (innerW + ihx) / 2
                                        else false, 0, 0
                                    else false, 0, 0
                                let mutable x = spanL
                                while x <= spanR do
                                    let isBorder = penW > 0 && (not hasInner || x < inL || x > inR)
                                    if isBorder then
                                        plotClippedRop2 dc bm x py penBgra
                                    else
                                        match brushOpt with
                                        | Some br when br.Style <> BS_NULL -> fillBrushPixel dc bm br x py
                                        | _ -> ()
                                    x <- x + 1
                        dy <- dy + 1
                true

/// Scanline polygon fill supporting both ALTERNATE (odd-even) and WINDING (non-zero) rules.
let polygon (hdc: int64) (pts: GdiPoint[]) : bool =
    if pts.Length < 3 then false
    else
        match lookupDC hdc with
        | None -> false
        | Some dc ->
            if isIsolatedDisplayDC dc then true
            else
                match getDCTargetBitmap dc with
                | None -> false
                | Some bm ->
                    let n = pts.Length
                    let dxs : int[] = Array.zeroCreate n
                    let dys : int[] = Array.zeroCreate n
                    let mutable minY = 0x7FFFFFFF
                    let mutable maxY = -0x7FFFFFFF
                    let mutable i = 0
                    while i < n do
                        let dx, dy = lpToDp dc.State pts.[i].X pts.[i].Y
                        dxs.[i] <- dx
                        dys.[i] <- dy
                        if dy < minY then minY <- dy
                        if dy > maxY then maxY <- dy
                        i <- i + 1
                    // Fill interior with active brush
                    match getDCBrush dc with
                    | Some br when br.Style <> BS_NULL ->
                        let yStart = maxI 0 minY
                        let yEnd = minI (bm.Height - 1) maxY
                        let crossX : int[] = Array.zeroCreate n
                        let crossDir : int[] = Array.zeroCreate n
                        let winding = dc.State.PolyFillMode = WINDING
                        let mutable y = yStart
                        while y <= yEnd do
                            let mutable count = 0
                            let mutable e = 0
                            while e < n do
                                let next = if e + 1 < n then e + 1 else 0
                                let y0 = dys.[e]
                                let y1 = dys.[next]
                                if (y0 <= y && y1 > y) || (y1 <= y && y0 > y) then
                                    let x0 = dxs.[e]
                                    let x1 = dxs.[next]
                                    let ix = x0 + ((y - y0) * (x1 - x0)) / (y1 - y0)
                                    crossX.[count] <- ix
                                    crossDir.[count] <- if y1 > y0 then 1 else -1
                                    count <- count + 1
                                e <- e + 1
                            // Sort crossings by X (carrying direction for winding rule)
                            let mutable a = 1
                            while a < count do
                                let kx = crossX.[a]
                                let kd = crossDir.[a]
                                let mutable b = a - 1
                                while b >= 0 && crossX.[b] > kx do
                                    crossX.[b + 1] <- crossX.[b]
                                    crossDir.[b + 1] <- crossDir.[b]
                                    b <- b - 1
                                crossX.[b + 1] <- kx
                                crossDir.[b + 1] <- kd
                                a <- a + 1
                            if not winding then
                                let mutable k = 0
                                while k + 1 < count do
                                    let xl = maxI 0 crossX.[k]
                                    let xr = minI (bm.Width - 1) crossX.[k + 1]
                                    let mutable x = xl
                                    while x <= xr do
                                        fillBrushPixel dc bm br x y
                                        x <- x + 1
                                    k <- k + 2
                            else
                                let mutable wSum = 0
                                let mutable k = 0
                                while k + 1 < count do
                                    wSum <- wSum + crossDir.[k]
                                    if wSum <> 0 then
                                        let xl = maxI 0 crossX.[k]
                                        let xr = minI (bm.Width - 1) crossX.[k + 1]
                                        let mutable x = xl
                                        while x <= xr do
                                            fillBrushPixel dc bm br x y
                                            x <- x + 1
                                    k <- k + 1
                            y <- y + 1
                    | _ -> ()
                    // Stroke polygon outline with active pen
                    match getDCPen dc with
                    | Some pen when pen.Style <> PS_NULL ->
                        let mutable e = 0
                        while e < n do
                            let next = if e + 1 < n then e + 1 else 0
                            drawLineCore dc bm pen dxs.[e] dys.[e] dxs.[next] dys.[next] true
                            e <- e + 1
                    | _ -> ()
                    true

let createPolygonRgn (pts: GdiPoint[]) (fillMode: int) : int64 =
    if pts.Length < 3 then
        allocObj (ObjRegion { Rects = emptyRects })
    else
        let n = pts.Length
        let mutable minY = pts.[0].Y
        let mutable maxY = pts.[0].Y
        for i = 1 to n - 1 do
            if pts.[i].Y < minY then minY <- pts.[i].Y
            if pts.[i].Y > maxY then maxY <- pts.[i].Y
        let cap = maxI 64 ((maxY - minY + 1) * 4)
        let tmp : GdiRect[] = Array.zeroCreate (minI cap 4096)
        let mutable outCount = 0
        let crossX : int[] = Array.zeroCreate n
        let crossDir : int[] = Array.zeroCreate n
        let winding = fillMode = WINDING
        let mutable y = minY
        while y <= maxY && outCount < tmp.Length do
            let mutable count = 0
            let mutable e = 0
            while e < n do
                let next = if e + 1 < n then e + 1 else 0
                let y0 = pts.[e].Y
                let y1 = pts.[next].Y
                if (y0 <= y && y1 > y) || (y1 <= y && y0 > y) then
                    let ix = pts.[e].X + ((y - y0) * (pts.[next].X - pts.[e].X)) / (y1 - y0)
                    crossX.[count] <- ix
                    crossDir.[count] <- if y1 > y0 then 1 else -1
                    count <- count + 1
                e <- e + 1
            let mutable a = 1
            while a < count do
                let kx = crossX.[a]
                let kd = crossDir.[a]
                let mutable b = a - 1
                while b >= 0 && crossX.[b] > kx do
                    crossX.[b + 1] <- crossX.[b]
                    crossDir.[b + 1] <- crossDir.[b]
                    b <- b - 1
                crossX.[b + 1] <- kx
                crossDir.[b + 1] <- kd
                a <- a + 1
            if not winding then
                let mutable k = 0
                while k + 1 < count && outCount < tmp.Length do
                    if crossX.[k] < crossX.[k + 1] then
                        tmp.[outCount] <- { Left = crossX.[k]; Top = y; Right = crossX.[k + 1]; Bottom = y + 1 }
                        outCount <- outCount + 1
                    k <- k + 2
            else
                let mutable wSum = 0
                let mutable k = 0
                while k + 1 < count && outCount < tmp.Length do
                    wSum <- wSum + crossDir.[k]
                    if wSum <> 0 && crossX.[k] < crossX.[k + 1] then
                        tmp.[outCount] <- { Left = crossX.[k]; Top = y; Right = crossX.[k + 1]; Bottom = y + 1 }
                        outCount <- outCount + 1
                    k <- k + 1
            y <- y + 1
        let rects : GdiRect[] = Array.zeroCreate outCount
        for i = 0 to outCount - 1 do rects.[i] <- tmp.[i]
        allocObj (ObjRegion { Rects = rects })

// ---- Rect & Region Fill / Frame / Invert Helpers ----

let fillRectWithBrush (hdc: int64) (l: int) (t: int) (r: int) (b: int) (hbr: int64) : bool =
    match lookupDC hdc, lookupObj hbr with
    | Some dc, Some (ObjBrush br) ->
        if isIsolatedDisplayDC dc then true
        else
            match getDCTargetBitmap dc with
            | None -> false
            | Some bm ->
                let px0, py0 = lpToDp dc.State l t
                let px1, py1 = lpToDp dc.State r b
                let x0 = maxI 0 (minI px0 px1)
                let y0 = maxI 0 (minI py0 py1)
                let x1 = minI bm.Width (maxI px0 px1)
                let y1 = minI bm.Height (maxI py0 py1)
                let mutable y = y0
                while y < y1 do
                    let mutable x = x0
                    while x < x1 do
                        fillBrushPixel dc bm br x y
                        x <- x + 1
                    y <- y + 1
                true
    | _ -> false

let frameRectWithBrush (hdc: int64) (l: int) (t: int) (r: int) (b: int) (hbr: int64) : bool =
    match lookupDC hdc, lookupObj hbr with
    | Some dc, Some (ObjBrush br) ->
        if isIsolatedDisplayDC dc then true
        else
            match getDCTargetBitmap dc with
            | None -> false
            | Some bm ->
                let px0, py0 = lpToDp dc.State l t
                let px1, py1 = lpToDp dc.State r b
                let x0 = minI px0 px1
                let y0 = minI py0 py1
                let x1 = maxI px0 px1
                let y1 = maxI py0 py1
                if x0 < x1 && y0 < y1 then
                    let mutable x = x0
                    while x < x1 do
                        fillBrushPixel dc bm br x y0
                        fillBrushPixel dc bm br x (y1 - 1)
                        x <- x + 1
                    let mutable y = y0 + 1
                    while y < y1 - 1 do
                        fillBrushPixel dc bm br x0 y
                        fillBrushPixel dc bm br (x1 - 1) y
                        y <- y + 1
                true
    | _ -> false

let invertRect (hdc: int64) (l: int) (t: int) (r: int) (b: int) : bool =
    match lookupDC hdc with
    | None -> false
    | Some dc ->
        if isIsolatedDisplayDC dc then true
        else
            match getDCTargetBitmap dc with
            | None -> false
            | Some bm ->
                let px0, py0 = lpToDp dc.State l t
                let px1, py1 = lpToDp dc.State r b
                let x0 = maxI 0 (minI px0 px1)
                let y0 = maxI 0 (minI py0 py1)
                let x1 = minI bm.Width (maxI px0 px1)
                let y1 = minI bm.Height (maxI py0 py1)
                let mutable y = y0
                while y < y1 do
                    let mutable x = x0
                    while x < x1 do
                        if dcClipAllow dc bm x y then
                            let d = readPixelBgra bm x y
                            writePixelBgra bm x y (((~~~d) &&& 0x00FFFFFFu) ||| 0xFF000000u)
                        x <- x + 1
                    y <- y + 1
                true

let fillRgn (hdc: int64) (hrgn: int64) (hbr: int64) : bool =
    match lookupDC hdc, lookupObj hrgn, lookupObj hbr with
    | Some dc, Some (ObjRegion rgn), Some (ObjBrush br) ->
        if isIsolatedDisplayDC dc then true
        else
            match getDCTargetBitmap dc with
            | None -> false
            | Some bm ->
                let mutable i = 0
                while i < rgn.Rects.Length do
                    let rc = rgn.Rects.[i]
                    let mutable y = maxI 0 rc.Top
                    let yEnd = minI bm.Height rc.Bottom
                    while y < yEnd do
                        let mutable x = maxI 0 rc.Left
                        let xEnd = minI bm.Width rc.Right
                        while x < xEnd do
                            fillBrushPixel dc bm br x y
                            x <- x + 1
                        y <- y + 1
                    i <- i + 1
                true
    | _ -> false

let frameRgn (hdc: int64) (hrgn: int64) (hbr: int64) (w: int) (h: int) : bool =
    match lookupObj hrgn with
    | Some (ObjRegion rgn) ->
        let bb = rgnBounds rgn.Rects
        if bb.Left >= bb.Right || bb.Top >= bb.Bottom then true
        else
            let bw = maxI 1 (absI w)
            let bh = maxI 1 (absI h)
            let ok1 = fillRectWithBrush hdc bb.Left bb.Top bb.Right (minI bb.Bottom (bb.Top + bh)) hbr
            let ok2 = fillRectWithBrush hdc bb.Left (maxI bb.Top (bb.Bottom - bh)) bb.Right bb.Bottom hbr
            let ok3 = fillRectWithBrush hdc bb.Left bb.Top (minI bb.Right (bb.Left + bw)) bb.Bottom hbr
            let ok4 = fillRectWithBrush hdc (maxI bb.Left (bb.Right - bw)) bb.Top bb.Right bb.Bottom hbr
            ok1 && ok2 && ok3 && ok4
    | _ -> false

let invertRgn (hdc: int64) (hrgn: int64) : bool =
    match lookupDC hdc, lookupObj hrgn with
    | Some dc, Some (ObjRegion rgn) ->
        if isIsolatedDisplayDC dc then true
        else
            match getDCTargetBitmap dc with
            | None -> false
            | Some bm ->
                let mutable i = 0
                while i < rgn.Rects.Length do
                    let rc = rgn.Rects.[i]
                    let mutable y = maxI 0 rc.Top
                    let yEnd = minI bm.Height rc.Bottom
                    while y < yEnd do
                        let mutable x = maxI 0 rc.Left
                        let xEnd = minI bm.Width rc.Right
                        while x < xEnd do
                            if dcClipAllow dc bm x y then
                                let d = readPixelBgra bm x y
                                writePixelBgra bm x y (((~~~d) &&& 0x00FFFFFFu) ||| 0xFF000000u)
                            x <- x + 1
                        y <- y + 1
                    i <- i + 1
                true
    | _ -> false

// ---- Text Rendering & Metrics ----

let extTextOut (hdc: int64) (x: int) (y: int) (options: int)
               (rectOpt: GdiRect option) (chars: int[]) (dxOpt: int[] option) : bool =
    match lookupDC hdc with
    | None -> false
    | Some dc ->
        if isIsolatedDisplayDC dc then true
        else
            match getDCTargetBitmap dc, getDCFont dc with
            | Some bm, Some font ->
                let metrics = getFontMetrics font
                let textW, textH = measureCodeUnits font chars
                let align = dc.State.TextAlign
                let useCP = (align &&& TA_UPDATECP) <> 0
                let baseLX = if useCP then dc.State.PenX else x
                let baseLY = if useCP then dc.State.PenY else y
                let startDX, startDY = lpToDp dc.State baseLX baseLY

                let alignedX =
                    let hAlign = align &&& 6
                    if hAlign = TA_CENTER then startDX - textW / 2
                    elif hAlign = TA_RIGHT then startDX - textW
                    else startDX
                let alignedY =
                    let vAlign = align &&& 24
                    if vAlign = TA_BASELINE then startDY - metrics.Ascent
                    elif vAlign = TA_BOTTOM then startDY - textH
                    else startDY

                let clipRectOpt =
                    match rectOpt with
                    | Some r ->
                        let rx0, ry0 = lpToDp dc.State r.Left r.Top
                        let rx1, ry1 = lpToDp dc.State r.Right r.Bottom
                        Some { Left = minI rx0 rx1; Top = minI ry0 ry1; Right = maxI rx0 rx1; Bottom = maxI ry0 ry1 }
                    | None -> None

                let bkBgra = colorRefToBgra dc.State.BkColor
                let fgBgra = colorRefToBgra dc.State.TextColor

                let allowed px py =
                    if not (dcClipAllow dc bm px py) then false
                    elif (options &&& ETO_CLIPPED) <> 0 then
                        match clipRectOpt with
                        | Some cr -> px >= cr.Left && px < cr.Right && py >= cr.Top && py < cr.Bottom
                        | None -> true
                    else true

                // ETO_OPAQUE fills the provided rectangle with BkColor first.
                if (options &&& ETO_OPAQUE) <> 0 then
                    match clipRectOpt with
                    | Some cr ->
                        let mutable py = maxI 0 cr.Top
                        let yEnd = minI bm.Height cr.Bottom
                        while py < yEnd do
                            let mutable px = maxI 0 cr.Left
                            let xEnd = minI bm.Width cr.Right
                            while px < xEnd do
                                if dcClipAllow dc bm px py then
                                    writePixelBgra bm px py bkBgra
                                px <- px + 1
                            py <- py + 1
                    | None -> ()

                // OPAQUE BkMode fills the character cell rectangle before glyphs.
                if dc.State.BkMode = OPAQUE && chars.Length > 0 then
                    let mutable py = maxI 0 alignedY
                    let yEnd = minI bm.Height (alignedY + textH)
                    while py < yEnd do
                        let mutable px = maxI 0 alignedX
                        let xEnd = minI bm.Width (alignedX + textW)
                        while px < xEnd do
                            if allowed px py then
                                writePixelBgra bm px py bkBgra
                            px <- px + 1
                        py <- py + 1

                // Rasterize each glyph
                let mutable penX = alignedX
                let mutable i = 0
                while i < chars.Length do
                    let adv =
                        rasterizeGlyph font chars.[i] penX alignedY (fun px py ->
                            if allowed px py then
                                writePixelBgra bm px py fgBgra)
                    let step =
                        match dxOpt with
                        | Some dxs when i < dxs.Length -> dxs.[i]
                        | _ -> adv
                    penX <- penX + step
                    i <- i + 1

                if useCP then
                    let newLX, newLY = dpToLp dc.State penX startDY
                    dc.State.PenX <- newLX
                    dc.State.PenY <- newLY
                true
            | _ -> false

let getTextExtentPoint32 (hdc: int64) (chars: int[]) : (int * int) option =
    match lookupDC hdc with
    | None -> None
    | Some dc ->
        match getDCFont dc with
        | None -> None
        | Some font -> Some (measureCodeUnits font chars)

let getTextMetricsDC (hdc: int64) : GdiTextMetrics option =
    match lookupDC hdc with
    | None -> None
    | Some dc ->
        match getDCFont dc with
        | None -> None
        | Some font -> Some (getFontMetrics font)

// ---- Device Caps ----

let getDeviceCaps (hdc: int64) (index: int) : int =
    match lookupDC hdc with
    | None -> 0
    | Some dc ->
        let w, h, bpp =
            match getDCTargetBitmap dc with
            | Some bm -> bm.Width, bm.Height, bm.Bpp
            | None -> dc.Width, dc.Height, 32
        if index = DRIVERVERSION then 0x4000
        elif index = TECHNOLOGY then 1 // DT_RASDISPLAY
        elif index = HORZSIZE then (w * 254) / 960
        elif index = VERTSIZE then (h * 254) / 960
        elif index = HORZRES then w
        elif index = VERTRES then h
        elif index = BITSPIXEL then bpp
        elif index = PLANES then 1
        elif index = NUMBRUSHES then -1
        elif index = NUMPENS then -1
        elif index = NUMFONTS then 0
        elif index = NUMCOLORS then -1
        elif index = RASTERCAPS then 0x7E99 // RC_BITBLT | RC_STRETCHBLT | RC_DI_BITMAP | RC_DIBTODEV | RC_STRETCHDIB
        elif index = ASPECTX then 36
        elif index = ASPECTY then 36
        elif index = ASPECTXY then 51
        elif index = LOGPIXELSX then 96
        elif index = LOGPIXELSY then 96
        elif index = SIZEPALETTE then 0
        elif index = NUMRESERVED then 20
        elif index = COLORRES then 24
        elif index = SHADEBLENDCAPS then 3 // SB_CONST_ALPHA | SB_PIXEL_ALPHA
        else 0

// ---- GradientFill (Horizontal & Vertical Rectangles) ----

let gradientFillRect (hdc: int64) (x0: int) (y0: int) (x1: int) (y1: int)
                     (r0: int) (g0: int) (b0: int) (r1: int) (g1: int) (b1: int)
                     (vertical: bool) : bool =
    match lookupDC hdc with
    | None -> false
    | Some dc ->
        if isIsolatedDisplayDC dc then true
        else
            match getDCTargetBitmap dc with
            | None -> false
            | Some bm ->
                let px0, py0 = lpToDp dc.State x0 y0
                let px1, py1 = lpToDp dc.State x1 y1
                let left = minI px0 px1
                let top = minI py0 py1
                let right = maxI px0 px1
                let bottom = maxI py0 py1
                let spanW = maxI 1 (right - left)
                let spanH = maxI 1 (bottom - top)
                let mutable py = maxI 0 top
                let yEnd = minI bm.Height bottom
                while py < yEnd do
                    let mutable px = maxI 0 left
                    let xEnd = minI bm.Width right
                    while px < xEnd do
                        if dcClipAllow dc bm px py then
                            let num, den =
                                if vertical then (py - top), spanH
                                else (px - left), spanW
                            let rr = r0 + ((r1 - r0) * num) / den
                            let gg = g0 + ((g1 - g0) * num) / den
                            let bb = b0 + ((b1 - b0) * num) / den
                            let bgra = 0xFF000000u ||| (uint32 (rr &&& 0xFF) <<< 16) ||| (uint32 (gg &&& 0xFF) <<< 8) ||| uint32 (bb &&& 0xFF)
                            writePixelBgra bm px py bgra
                        px <- px + 1
                    py <- py + 1
                true

// ---- Milestone 2 GDI32: Paths, Cubic Beziers, Arc / Pie / Chord & EMF Playback ----

let beginPath (hdc: int64) : bool =
    match lookupDC hdc with
    | None -> false
    | Some dc ->
        dc.PathOpen <- true
        dc.PathClosed <- false
        dc.PathCount <- 0
        dc.PathSubCount <- 0
        true

let endPath (hdc: int64) : bool =
    match lookupDC hdc with
    | None -> false
    | Some dc ->
        if not dc.PathOpen then false
        else
            dc.PathOpen <- false
            dc.PathClosed <- true
            true

let private executePath (hdc: int64) (doFill: bool) (doStroke: bool) : bool =
    match lookupDC hdc with
    | None -> false
    | Some dc ->
        if not dc.PathClosed || dc.PathCount = 0 then
            dc.PathClosed <- false
            dc.PathCount <- 0
            dc.PathSubCount <- 0
            false
        else
            let mutable s = 0
            while s < dc.PathSubCount do
                let startIdx = dc.PathSubStarts.[s]
                let endIdx = if s + 1 < dc.PathSubCount then dc.PathSubStarts.[s + 1] else dc.PathCount
                let len = endIdx - startIdx
                if len >= 2 then
                    let pts : GdiPoint[] = Array.zeroCreate len
                    for i = 0 to len - 1 do pts.[i] <- dc.PathPts.[startIdx + i]
                    if doFill && len >= 3 then
                        if doStroke then
                            let _ = polygon hdc pts
                            ()
                        else
                            let savedPen = dc.State.PenH
                            dc.State.PenH <- stockHandle NULL_PEN
                            let _ = polygon hdc pts
                            dc.State.PenH <- savedPen
                    elif doStroke then
                        let _ = polyline hdc pts
                        ()
                s <- s + 1
            dc.PathClosed <- false
            dc.PathCount <- 0
            dc.PathSubCount <- 0
            true

let strokePath (hdc: int64) : bool = executePath hdc false true
let fillPath (hdc: int64) : bool = executePath hdc true false
let strokeAndFillPath (hdc: int64) : bool = executePath hdc true true

let polyBezier (hdc: int64) (pts: GdiPoint[]) : bool =
    if pts.Length < 4 || ((pts.Length - 1) % 3) <> 0 then false
    else
        match lookupDC hdc with
        | None -> false
        | Some dc ->
            let segments = (pts.Length - 1) / 3
            let steps = 20
            let out : GdiPoint[] = Array.zeroCreate (segments * steps + 1)
            out.[0] <- pts.[0]
            let mutable outIdx = 1
            let mutable seg = 0
            while seg < segments do
                let b = seg * 3
                let p0x = float32 pts.[b].X
                let p0y = float32 pts.[b].Y
                let p1x = float32 pts.[b + 1].X
                let p1y = float32 pts.[b + 1].Y
                let p2x = float32 pts.[b + 2].X
                let p2y = float32 pts.[b + 2].Y
                let p3x = float32 pts.[b + 3].X
                let p3y = float32 pts.[b + 3].Y
                let mutable k = 1
                while k <= steps do
                    let t = float32 k / float32 steps
                    let u = 1.0f - t
                    let u2 = u * u
                    let t2 = t * t
                    let w0 = u2 * u
                    let w1 = 3.0f * u2 * t
                    let w2 = 3.0f * u * t2
                    let w3 = t2 * t
                    let fx = w0 * p0x + w1 * p1x + w2 * p2x + w3 * p3x
                    let fy = w0 * p0y + w1 * p1y + w2 * p2y + w3 * p3y
                    out.[outIdx] <- { X = int (fx + 0.5f); Y = int (fy + 0.5f) }
                    outIdx <- outIdx + 1
                    k <- k + 1
                seg <- seg + 1
            if dc.PathOpen then
                pathPushPoint dc out.[0].X out.[0].Y true
                for i = 1 to out.Length - 1 do
                    pathPushPoint dc out.[i].X out.[i].Y false
                true
            else
                polyline hdc out

// Approximate angle in [0, 4) monotone around the unit circle (diamond angle — zero trig imports!)
let private diamondAngle (dx: float32) (dy: float32) : float32 =
    let ax = if dx < 0.0f then -dx else dx
    let ay = if dy < 0.0f then -dy else dy
    let sum = ax + ay
    if sum = 0.0f then 0.0f
    else
        let t = dx / sum
        if dy >= 0.0f then 1.0f - t // Q1: [0..1], Q2: [1..2]
        else 3.0f + t               // Q3: [2..3], Q4: [3..4]

let private inArcSweep (a: float32) (aStart: float32) (aEnd: float32) : bool =
    if aStart <= aEnd then a >= aStart && a <= aEnd
    else a >= aStart || a <= aEnd

/// Shared Arc / Pie / Chord rasterizer (kind: 0 = Arc, 1 = Pie, 2 = Chord).
let private drawArcKind (hdc: int64) (l: int) (t: int) (r: int) (b: int)
                        (xR1: int) (yR1: int) (xR2: int) (yR2: int) (kind: int) : bool =
    match lookupDC hdc with
    | None -> false
    | Some dc ->
        if isIsolatedDisplayDC dc then true
        else
            match getDCTargetBitmap dc with
            | None -> false
            | Some bm ->
                let px0, py0 = lpToDp dc.State l t
                let px1, py1 = lpToDp dc.State r b
                let x0 = minI px0 px1
                let y0 = minI py0 py1
                let x1 = maxI px0 px1
                let y1 = maxI py0 py1
                let w = x1 - x0
                let h = y1 - y0
                if w <= 1 || h <= 1 then true
                else
                    let rx = float32 w * 0.5f
                    let ry = float32 h * 0.5f
                    let cx = float32 x0 + rx
                    let cy = float32 y0 + ry
                    let sr1x, sr1y = lpToDp dc.State xR1 yR1
                    let sr2x, sr2y = lpToDp dc.State xR2 yR2
                    // Win32 screen Y goes down, CCW angle has inverted Y
                    let aStart = diamondAngle (float32 sr1x - cx) (-(float32 sr1y - cy))
                    let aEnd = diamondAngle (float32 sr2x - cx) (-(float32 sr2y - cy))
                    let fullCircle = (sr1x = sr2x && sr1y = sr2y)
                    // Build sampled arc polyline around ellipse boundary (64 steps around perimeter)
                    let steps = 64
                    let arcPts : GdiPoint[] = Array.zeroCreate (steps + 4)
                    let mutable arcCount = 0
                    // Walk angle from aStart to aEnd in CCW order
                    let sweep =
                        if fullCircle then 4.0f
                        elif aEnd >= aStart then aEnd - aStart
                        else (4.0f - aStart) + aEnd
                    let mutable k = 0
                    while k <= steps do
                        let mutable ang = aStart + (sweep * float32 k) / float32 steps
                        if ang >= 4.0f then ang <- ang - 4.0f
                        // Convert diamond angle [0..4) back to unit direction (vx, vy)
                        let dx, dy =
                            if ang < 1.0f then (1.0f - ang), ang
                            elif ang < 2.0f then -(ang - 1.0f), (2.0f - ang)
                            elif ang < 3.0f then -(3.0f - ang), -(ang - 2.0f)
                            else (ang - 3.0f), -(4.0f - ang)
                        let norm = float32 (isqrt64 (int64 ((dx * dx + dy * dy) * 16777216.0f))) / 4096.0f
                        let ux = if norm > 0.0f then dx / norm else 1.0f
                        let uy = if norm > 0.0f then dy / norm else 0.0f
                        let ex = int (cx + ux * rx)
                        let ey = int (cy - uy * ry)
                        if arcCount = 0 || arcPts.[arcCount - 1].X <> ex || arcPts.[arcCount - 1].Y <> ey then
                            arcPts.[arcCount] <- { X = ex; Y = ey }
                            arcCount <- arcCount + 1
                        k <- k + 1
                    if kind = 0 then
                        // Arc: stroke open polyline directly in device coords
                        match getDCPen dc with
                        | Some pen when pen.Style <> PS_NULL ->
                            let mutable i = 0
                            while i < arcCount - 1 do
                                drawLineCore dc bm pen arcPts.[i].X arcPts.[i].Y arcPts.[i + 1].X arcPts.[i + 1].Y true
                                i <- i + 1
                        | _ -> ()
                        true
                    else
                        // Pie (kind=1) appends center; Chord (kind=2) closes directly between arc ends
                        let extra = if kind = 1 then 1 else 0
                        let poly : GdiPoint[] = Array.zeroCreate (arcCount + extra)
                        for i = 0 to arcCount - 1 do
                            let lx, ly = dpToLp dc.State arcPts.[i].X arcPts.[i].Y
                            poly.[i] <- { X = lx; Y = ly }
                        if kind = 1 then
                            let clx, cly = dpToLp dc.State (int cx) (int cy)
                            poly.[arcCount] <- { X = clx; Y = cly }
                        if poly.Length >= 3 then polygon hdc poly else true

let arc (hdc: int64) (l: int) (t: int) (r: int) (b: int) (x1: int) (y1: int) (x2: int) (y2: int) : bool =
    drawArcKind hdc l t r b x1 y1 x2 y2 0

let pie (hdc: int64) (l: int) (t: int) (r: int) (b: int) (x1: int) (y1: int) (x2: int) (y2: int) : bool =
    drawArcKind hdc l t r b x1 y1 x2 y2 1

let chord (hdc: int64) (l: int) (t: int) (r: int) (b: int) (x1: int) (y1: int) (x2: int) (y2: int) : bool =
    drawArcKind hdc l t r b x1 y1 x2 y2 2

/// PlayEnhMetaFile: parse and replay standard Enhanced Metafile (EMF) records into `hdc`.
/// Supports core GDI EMR records (HEADER, EOF, SETBKMODE, SETTEXTCOLOR, SETBKCOLOR,
/// MOVETOEX, SELECTOBJECT, CREATEPEN, CREATEBRUSHINDIRECT, DELETEOBJECT, ELLIPSE, RECTANGLE,
/// ROUNDRECT, LINETO) with a local EMF object table mapped cleanly into `targetRect`.
let playEnhMetaFile (hdc: int64) (hemfPtr: int64) (targetRectOpt: GdiRect option) : bool =
    if hdc = 0L || not (validRange hemfPtr 88L) then false
    else
        match lookupDC hdc with
        | None -> false
        | Some _ ->
            let recType = ptrRead32 hemfPtr
            let headerSize = ptrRead32 (hemfPtr + 4L)
            let emfSig = ptrReadU32 (hemfPtr + 40L)
            let totalBytes = ptrRead32 (hemfPtr + 48L)
            if recType <> 1 || emfSig <> 0x464D4520u || headerSize < 88 || totalBytes < headerSize
               || not (validRange hemfPtr (int64 totalBytes)) then
                false
            else
                let saved = saveDC hdc
                match targetRectOpt with
                | Some rc ->
                    let _ = intersectClipRect hdc rc.Left rc.Top rc.Right rc.Bottom
                    ()
                | None -> ()
                let objTable : int64[] = Array.zeroCreate 256
                let mutable pos = headerSize
                let mutable doneFlag = false
                while pos + 8 <= totalBytes && not doneFlag do
                    let rAddr = hemfPtr + int64 pos
                    let rType = ptrRead32 rAddr
                    let rSize = ptrRead32 (rAddr + 4L)
                    if rSize < 8 || pos + rSize > totalBytes then
                        doneFlag <- true
                    else
                        if rType = 14 then // EMR_EOF
                            doneFlag <- true
                        elif rType = 18 && rSize >= 12 then // EMR_SETBKMODE
                            match lookupDC hdc with
                            | Some dc -> dc.State.BkMode <- ptrRead32 (rAddr + 8L)
                            | None -> ()
                        elif rType = 24 && rSize >= 12 then // EMR_SETTEXTCOLOR
                            match lookupDC hdc with
                            | Some dc -> dc.State.TextColor <- ptrReadU32 (rAddr + 8L) &&& 0x00FFFFFFu
                            | None -> ()
                        elif rType = 25 && rSize >= 12 then // EMR_SETBKCOLOR
                            match lookupDC hdc with
                            | Some dc -> dc.State.BkColor <- ptrReadU32 (rAddr + 8L) &&& 0x00FFFFFFu
                            | None -> ()
                        elif rType = 27 && rSize >= 16 then // EMR_MOVETOEX
                            let _ = moveToEx hdc (ptrRead32 (rAddr + 8L)) (ptrRead32 (rAddr + 12L))
                            ()
                        elif rType = 37 && rSize >= 12 then // EMR_SELECTOBJECT
                            let ih = ptrReadU32 (rAddr + 8L)
                            if (ih &&& 0x80000000u) <> 0u then
                                let _ = selectObject hdc (stockHandle (int (ih &&& 0xFFu)))
                                ()
                            elif int ih < objTable.Length && objTable.[int ih] <> 0L then
                                let _ = selectObject hdc objTable.[int ih]
                                ()
                        elif rType = 38 && rSize >= 28 then // EMR_CREATEPEN
                            let ih = ptrRead32 (rAddr + 8L)
                            if ih >= 0 && ih < objTable.Length then
                                objTable.[ih] <- createPen (ptrRead32 (rAddr + 12L)) (ptrRead32 (rAddr + 16L)) (ptrReadU32 (rAddr + 24L)) false
                        elif rType = 39 && rSize >= 24 then // EMR_CREATEBRUSHINDIRECT
                            let ih = ptrRead32 (rAddr + 8L)
                            if ih >= 0 && ih < objTable.Length then
                                objTable.[ih] <- createBrushIndirect (ptrRead32 (rAddr + 12L)) (ptrReadU32 (rAddr + 16L)) (ptrRead32 (rAddr + 20L))
                        elif rType = 40 && rSize >= 12 then // EMR_DELETEOBJECT
                            let ih = ptrRead32 (rAddr + 8L)
                            if ih >= 0 && ih < objTable.Length && objTable.[ih] <> 0L then
                                let _ = deleteObject objTable.[ih]
                                objTable.[ih] <- 0L
                        elif rType = 42 && rSize >= 24 then // EMR_ELLIPSE
                            let _ = ellipse hdc (ptrRead32 (rAddr + 8L)) (ptrRead32 (rAddr + 12L)) (ptrRead32 (rAddr + 16L)) (ptrRead32 (rAddr + 20L))
                            ()
                        elif rType = 43 && rSize >= 24 then // EMR_RECTANGLE
                            let _ = rectangle hdc (ptrRead32 (rAddr + 8L)) (ptrRead32 (rAddr + 12L)) (ptrRead32 (rAddr + 16L)) (ptrRead32 (rAddr + 20L))
                            ()
                        elif rType = 44 && rSize >= 32 then // EMR_ROUNDRECT
                            let _ = roundRect hdc (ptrRead32 (rAddr + 8L)) (ptrRead32 (rAddr + 12L)) (ptrRead32 (rAddr + 16L)) (ptrRead32 (rAddr + 20L))
                                                  (ptrRead32 (rAddr + 24L)) (ptrRead32 (rAddr + 28L))
                            ()
                        elif rType = 54 && rSize >= 16 then // EMR_LINETO
                            let _ = lineTo hdc (ptrRead32 (rAddr + 8L)) (ptrRead32 (rAddr + 12L))
                            ()
                        pos <- pos + rSize
                if saved > 0 then
                    let _ = restoreDC hdc saved
                    ()
                for i = 0 to objTable.Length - 1 do
                    if objTable.[i] <> 0L then
                        let _ = deleteObject objTable.[i]
                        objTable.[i] <- 0L
                true
