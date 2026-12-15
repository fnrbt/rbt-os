/// H.264 (AVC) macroblock encoder for the VDBox model: what the VDEnc (mode
/// decision, motion search) + MFX PAK (transform, quantisation, entropy
/// coding, reconstruction, in-loop deblocking) pair computes for one slice.
///
/// The bitstream syntax, the reconstruction and the deblocking follow ITU-T
/// H.264 (clauses 7, 8.3-8.7, 9) exactly, so the reconstructed reference the
/// model writes is bit-identical to what any conforming decoder produces from
/// the emitted stream (the PAK's recon output is the decoder's picture).
/// Encoder *decisions* (mode choice, motion vectors, quantiser rounding) are
/// the model's own: Intel's exact VDEnc heuristics are not public.  What the
/// commands program is honoured: slice type, QP, entropy mode, cabac_init_idc,
/// deblocking control, chroma QP offsets, number of active references,
/// constrained intra prediction, transform_8x8_mode (flag coded as 0).
///
/// Macroblock types produced: I_16x16 (all four prediction modes), P_L0_16x16
/// (quarter-pel motion vectors), P_Skip; intra MBs inside P slices.
module FakeGpu.Media.AvcEnc

open System
open FakeGpu.Media.AvcTables
open FakeGpu.Media.AvcBits

/// Planar 4:2:0 picture, dimensions multiples of 16.
type Pic(w: int, h: int) =
    member _.W = w
    member _.H = h
    member val Y = Array.zeroCreate<byte> (w * h)
    member val Cb = Array.zeroCreate<byte> (w * h / 4)
    member val Cr = Array.zeroCreate<byte> (w * h / 4)
    /// Identity of the picture for deblocking's "different reference pictures".
    member val Id = 0 with get, set

type SliceKind =
    | SliceI
    | SliceP

/// What the slice-level commands program (MFX_AVC_IMG_STATE + MFX_AVC_SLICE_STATE).
type SliceCfg =
    { Kind: SliceKind
      Qp: int
      FirstMb: int
      /// One past the last MB of the slice.
      EndMb: int
      Cabac: bool
      CabacInitIdc: int
      /// disable_deblocking_filter_idc (0 on, 1 off, 2 not across slices)
      DisableDbk: int
      AlphaOffsetDiv2: int
      BetaOffsetDiv2: int
      NumRefL0: int
      ChromaQpOffset: int
      ChromaQpOffset2: int
      Transform8x8Mode: bool
      ConstrainedIntra: bool
      /// MB-type controls: intra 16x16 allowed in P slices / inter allowed.
      AllowIntraInP: bool }

// MB types
let MB_NONE = 0
let MB_I16 = 1
let MB_P16 = 2
let MB_PSKIP = 3

let inline private clip1 (v: int) = if v < 0 then 0 elif v > 255 then 255 else v
let inline private clip3 lo hi (v: int) = if v < lo then lo elif v > hi then hi else v

let zigzag = [| 0; 1; 4; 8; 5; 2; 3; 6; 9; 12; 13; 10; 7; 11; 14; 15 |]
/// luma4x4BlkIdx -> raster 4x4 index (x + 4y) within the MB.
let blkRaster = Array.init 16 (fun i -> let b8, b4 = i / 4, i % 4 in ((b8 % 2) * 2 + b4 % 2) + 4 * ((b8 / 2) * 2 + b4 / 2))
let private normAdjust = [| [| 10; 16; 13 |]; [| 11; 18; 14 |]; [| 13; 20; 16 |]; [| 14; 23; 18 |]; [| 16; 25; 20 |]; [| 18; 29; 23 |] |]
let private quantMf = [| [| 13107; 5243; 8066 |]; [| 11916; 4660; 7490 |]; [| 10082; 4194; 6554 |]
                         [| 9362; 3647; 5825 |]; [| 8192; 3355; 5243 |]; [| 7282; 2893; 4559 |] |]
let inline private posClass (r: int) = let x, y = r % 4, r / 4 in if x % 2 = 0 && y % 2 = 0 then 0 elif x % 2 = 1 && y % 2 = 1 then 1 else 2
let private qpcTab = [| 29; 30; 31; 32; 32; 33; 34; 34; 35; 35; 36; 36; 37; 37; 37; 38; 38; 38; 39; 39; 39; 39 |]
/// QPc from QPY and the chroma offset (8.5.8, 8-bit).
let chromaQp (qpy: int) (off: int) = let q = clip3 0 51 (qpy + off) in if q < 30 then q else qpcTab.[q - 30]

// ------------------------------------------------------------ transforms ----

/// Forward 4x4 core transform of residual r (raster) into w (raster).
let fwd4 (r: int[]) (w: int[]) =
    let t = Array.zeroCreate<int> 16
    for y in 0 .. 3 do
        let a = r.[4 * y] + r.[4 * y + 3]
        let b = r.[4 * y + 1] + r.[4 * y + 2]
        let c = r.[4 * y + 1] - r.[4 * y + 2]
        let d = r.[4 * y] - r.[4 * y + 3]
        t.[4 * y] <- a + b
        t.[4 * y + 1] <- 2 * d + c
        t.[4 * y + 2] <- a - b
        t.[4 * y + 3] <- d - 2 * c
    for x in 0 .. 3 do
        let a = t.[x] + t.[12 + x]
        let b = t.[4 + x] + t.[8 + x]
        let c = t.[4 + x] - t.[8 + x]
        let d = t.[x] - t.[12 + x]
        w.[x] <- a + b
        w.[4 + x] <- 2 * d + c
        w.[8 + x] <- a - b
        w.[12 + x] <- d - 2 * c

/// Inverse 4x4 transform (8.5.12.2): d (raster, row-major) -> residual r.
let inv4 (d: int[]) (r: int[]) =
    let f = Array.zeroCreate<int> 16
    for i in 0 .. 3 do
        let d0, d1, d2, d3 = d.[4 * i], d.[4 * i + 1], d.[4 * i + 2], d.[4 * i + 3]
        let e0 = d0 + d2
        let e1 = d0 - d2
        let e2 = (d1 >>> 1) - d3
        let e3 = d1 + (d3 >>> 1)
        f.[4 * i] <- e0 + e3
        f.[4 * i + 1] <- e1 + e2
        f.[4 * i + 2] <- e1 - e2
        f.[4 * i + 3] <- e0 - e3
    for j in 0 .. 3 do
        let f0, f1, f2, f3 = f.[j], f.[4 + j], f.[8 + j], f.[12 + j]
        let g0 = f0 + f2
        let g1 = f0 - f2
        let g2 = (f1 >>> 1) - f3
        let g3 = f1 + (f3 >>> 1)
        r.[j] <- (g0 + g3 + 32) >>> 6
        r.[4 + j] <- (g1 + g2 + 32) >>> 6
        r.[8 + j] <- (g1 - g2 + 32) >>> 6
        r.[12 + j] <- (g0 - g3 + 32) >>> 6

/// 4x4 Hadamard (luma DC): out = H * m * H.
let had4 (m: int[]) (o: int[]) =
    let t = Array.zeroCreate<int> 16
    for y in 0 .. 3 do
        let a, b, c, d = m.[4 * y], m.[4 * y + 1], m.[4 * y + 2], m.[4 * y + 3]
        t.[4 * y] <- a + b + c + d
        t.[4 * y + 1] <- a + b - c - d
        t.[4 * y + 2] <- a - b - c + d
        t.[4 * y + 3] <- a - b + c - d
    for x in 0 .. 3 do
        let a, b, c, d = t.[x], t.[4 + x], t.[8 + x], t.[12 + x]
        o.[x] <- a + b + c + d
        o.[4 + x] <- a + b - c - d
        o.[8 + x] <- a - b - c + d
        o.[12 + x] <- a - b + c - d

/// Quantise one coefficient (forward; encoder choice of rounding).
let inline private quant (w: int) (mf: int) (f: int) (qbits: int) =
    if w >= 0 then (w * mf + f) >>> qbits else -((-w * mf + f) >>> qbits)

/// Dequantise a 4x4 block's levels (scan order, from `start`) into d
/// (raster), flat scaling (Flat_4x4_16), qp; d[0] left for the caller when start = 1.
let dequant4 (lev: int[]) (start: int) (qp: int) (d: int[]) =
    Array.Clear(d, 0, 16)
    let q6, m = qp / 6, qp % 6
    for k in start .. 15 do
        let l = lev.[k]
        if l <> 0 then
            let r = zigzag.[k]
            d.[r] <- (l * normAdjust.[m].[posClass r]) <<< q6

// ------------------------------------------------------------ per-frame state ----

/// Per-macroblock decoded state the neighbours, the entropy coders and the
/// deblocking filter need.
type FrameState(wMb: int, hMb: int) =
    let n = wMb * hMb
    member _.WMb = wMb
    member _.HMb = hMb
    member _.N = n
    member val MbType = Array.zeroCreate<int> n
    member val Slice = Array.create n -1
    member val Qp = Array.zeroCreate<int> n
    member val Cbp = Array.zeroCreate<int> n
    /// Luma total coefficients per 4x4 block (raster x+4y); for I_16x16 the AC count.
    member val NzY = Array.zeroCreate<int> (n * 16)
    /// Chroma AC total coefficients: [mb*8 + comp*4 + raster 2x2].
    member val NzC = Array.zeroCreate<int> (n * 8)
    /// DC coded_block_flag: [mb*3 + (0 luma, 1 Cb, 2 Cr)].
    member val CbfDc = Array.zeroCreate<int> (n * 3)
    member val Mvx = Array.zeroCreate<int> n
    member val Mvy = Array.zeroCreate<int> n
    member val Ref = Array.create n -1
    member val RefPicId = Array.create n -1
    member val Mvdx = Array.zeroCreate<int> n
    member val Mvdy = Array.zeroCreate<int> n
    member val ChromaMode = Array.zeroCreate<int> n
    member val I16Mode = Array.zeroCreate<int> n
    /// Deblocking control of the MB's slice.
    member val DbkIdc = Array.zeroCreate<int> n
    member val DbkA = Array.zeroCreate<int> n
    member val DbkB = Array.zeroCreate<int> n
    member val ChromaOff = Array.zeroCreate<int> n
    member val ChromaOff2 = Array.zeroCreate<int> n

/// Statistics the PAK reports (MFC status registers / PAK stream-out).
type SliceStats =
    { mutable IntraMbs: int
      mutable InterMbs: int
      mutable SkipMbs: int
      mutable Bins: int }

// ------------------------------------------------------------ prediction ----

/// Luma sample of a reference with edge replication (8.4.2.2.1 xInt/yInt clipping).
let inline private refY (p: Pic) (x: int) (y: int) = int p.Y.[(clip3 0 (p.H - 1) y) * p.W + clip3 0 (p.W - 1) x]

let inline private tap6 a b c d e f = a - 5 * b + 20 * c + 20 * d - 5 * e + f

/// Quarter-sample luma interpolation (8.4.2.2.1, Table 8-12) at integer
/// position (xi, yi) with fractional (xf, yf).
let lumaQpel (p: Pic) (xi: int) (yi: int) (xf: int) (yf: int) =
    let G x y = refY p x y
    let b1 x y = tap6 (G (x - 2) y) (G (x - 1) y) (G x y) (G (x + 1) y) (G (x + 2) y) (G (x + 3) y)
    let h1 x y = tap6 (G x (y - 2)) (G x (y - 1)) (G x y) (G x (y + 1)) (G x (y + 2)) (G x (y + 3))
    let b x y = clip1 ((b1 x y + 16) >>> 5)
    let h x y = clip1 ((h1 x y + 16) >>> 5)
    let j x y =
        let j1 = tap6 (b1 x (y - 2)) (b1 x (y - 1)) (b1 x y) (b1 x (y + 1)) (b1 x (y + 2)) (b1 x (y + 3))
        clip1 ((j1 + 512) >>> 10)
    let x, y = xi, yi
    match xf, yf with
    | 0, 0 -> G x y
    | 0, 1 -> (G x y + h x y + 1) >>> 1
    | 0, 2 -> h x y
    | 0, 3 -> (G x (y + 1) + h x y + 1) >>> 1
    | 1, 0 -> (G x y + b x y + 1) >>> 1
    | 1, 1 -> (b x y + h x y + 1) >>> 1
    | 1, 2 -> (h x y + j x y + 1) >>> 1
    | 1, 3 -> (h x y + b x (y + 1) + 1) >>> 1
    | 2, 0 -> b x y
    | 2, 1 -> (b x y + j x y + 1) >>> 1
    | 2, 2 -> j x y
    | 2, 3 -> (j x y + b x (y + 1) + 1) >>> 1
    | 3, 0 -> (G (x + 1) y + b x y + 1) >>> 1
    | 3, 1 -> (b x y + h (x + 1) y + 1) >>> 1
    | 3, 2 -> (j x y + h (x + 1) y + 1) >>> 1
    | _ -> (h (x + 1) y + b x (y + 1) + 1) >>> 1

/// 16x16 luma inter prediction for MB at (mx, my) pixels with mv in quarter samples.
let predLuma16 (p: Pic) (mx: int) (my: int) (mvx: int) (mvy: int) (dst: int[]) =
    let xf, yf = mvx &&& 3, mvy &&& 3
    let bx, by = mx + (mvx >>> 2), my + (mvy >>> 2)
    if xf = 0 && yf = 0 then
        for y in 0 .. 15 do
            for x in 0 .. 15 do dst.[16 * y + x] <- refY p (bx + x) (by + y)
    else
        for y in 0 .. 15 do
            for x in 0 .. 15 do dst.[16 * y + x] <- lumaQpel p (bx + x) (by + y) xf yf

/// 8x8 chroma inter prediction (8.4.2.2.2, 4:2:0 frame: 1/8 sample).
let predChroma8 (p: Pic) (plane: byte[]) (cx: int) (cy: int) (mvx: int) (mvy: int) (dst: int[]) =
    let w, h = p.W / 2, p.H / 2
    let xf, yf = mvx &&& 7, mvy &&& 7
    let bx, by = cx + (mvx >>> 3), cy + (mvy >>> 3)
    let s x y = int plane.[(clip3 0 (h - 1) y) * w + clip3 0 (w - 1) x]
    for y in 0 .. 7 do
        for x in 0 .. 7 do
            let xa, ya = bx + x, by + y
            dst.[8 * y + x] <-
                ((8 - xf) * (8 - yf) * s xa ya + xf * (8 - yf) * s (xa + 1) ya
                 + (8 - xf) * yf * s xa (ya + 1) + xf * yf * s (xa + 1) (ya + 1) + 32) >>> 6

// ------------------------------------------------------------ the slice encoder ----

/// One macroblock's coded data.
type private MbData() =
    member val Type = MB_NONE with get, set
    member val I16Mode = 0 with get, set
    member val ChromaMode = 0 with get, set
    member val Cbp = 0 with get, set
    member val Mvx = 0 with get, set
    member val Mvy = 0 with get, set
    member val Mvdx = 0 with get, set
    member val Mvdy = 0 with get, set
    /// Luma DC levels (scan order, I_16x16).
    member val Dc = Array.zeroCreate<int> 16
    /// Luma levels per raster 4x4 block, scan order: [raster*16 + k].
    member val Ac = Array.zeroCreate<int> 256
    /// Chroma DC [comp*4 + k] and AC [(comp*4 + raster2x2)*16 + k].
    member val CDc = Array.zeroCreate<int> 8
    member val CAc = Array.zeroCreate<int> 128
    member this.Clear() =
        Array.Clear this.Dc
        Array.Clear this.Ac
        Array.Clear this.CDc
        Array.Clear this.CAc

type Encoder(fs: FrameState, src: Pic, recon: Pic, refs: Pic[], cfg: SliceCfg, sliceId: int, w: BitWriter) =
    let wMb = fs.WMb
    let W = src.W
    let CW = W / 2
    let qp = cfg.Qp
    let stats = { IntraMbs = 0; InterMbs = 0; SkipMbs = 0; Bins = 0 }
    let md = MbData()
    // scratch
    let pred = Array.zeroCreate<int> 256
    let predCb = Array.zeroCreate<int> 64
    let predCr = Array.zeroCreate<int> 64
    let tmp16 = Array.zeroCreate<int> 16
    let tmpW = Array.zeroCreate<int> 16
    let tmpD = Array.zeroCreate<int> 16
    let tmpR = Array.zeroCreate<int> 16
    let cabacCtx = CabacCtx()
    let mutable cabac : CabacEnc = Unchecked.defaultof<_>
    let mutable skipRun = 0
    // lambda for SAD-domain decisions (approximation of the HM/JM lambda)
    let lambda = max 1 (int (0.85 * Math.Pow(2.0, float (qp - 12) / 6.0) + 0.5))

    let avail (cur: int) (nb: int) = nb >= 0 && fs.Slice.[nb] = sliceId
    let mbLeft (m: int) = if m % wMb > 0 then m - 1 else -1
    let mbTop (m: int) = if m >= wMb then m - wMb else -1
    let mbTopRight (m: int) = if m >= wMb && m % wMb < wMb - 1 then m - wMb + 1 else -1
    let mbTopLeft (m: int) = if m >= wMb && m % wMb > 0 then m - wMb - 1 else -1
    let isInter (m: int) = let t = fs.MbType.[m] in t = MB_P16 || t = MB_PSKIP
    let availIntra (cur: int) (nb: int) = avail cur nb && not (cfg.ConstrainedIntra && isInter nb)

    // ---------------------------------------------------- intra prediction
    let i16Pred (m: int) (mode: int) (dst: int[]) =
        let mx, my = (m % wMb) * 16, (m / wMb) * 16
        let top x = int recon.Y.[(my - 1) * W + mx + x]
        let left y = int recon.Y.[(my + y) * W + mx - 1]
        let aT, aL = availIntra m (mbTop m), availIntra m (mbLeft m)
        match mode with
        | 0 -> if not aT then false else (for y in 0 .. 15 do (for x in 0 .. 15 do dst.[16 * y + x] <- top x)); true
        | 1 -> if not aL then false else (for y in 0 .. 15 do (for x in 0 .. 15 do dst.[16 * y + x] <- left y)); true
        | 2 ->
            let v =
                if aT && aL then ((Seq.sum (Seq.init 16 top)) + (Seq.sum (Seq.init 16 left)) + 16) >>> 5
                elif aL then (Seq.sum (Seq.init 16 left) + 8) >>> 4
                elif aT then (Seq.sum (Seq.init 16 top) + 8) >>> 4
                else 128
            Array.Fill(dst, v)
            true
        | _ ->
            if not (aT && aL && availIntra m (mbTopLeft m)) then false
            else
                let tl = int recon.Y.[(my - 1) * W + mx - 1]
                let t x = if x < 0 then tl else top x
                let l y = if y < 0 then tl else left y
                let mutable hh = 0
                let mutable vv = 0
                for i in 0 .. 7 do
                    hh <- hh + (i + 1) * (t (8 + i) - t (6 - i))
                    vv <- vv + (i + 1) * (l (8 + i) - l (6 - i))
                let a = 16 * (l 15 + t 15)
                let b = (5 * hh + 32) >>> 6
                let c = (5 * vv + 32) >>> 6
                for y in 0 .. 15 do
                    for x in 0 .. 15 do dst.[16 * y + x] <- clip1 ((a + b * (x - 7) + c * (y - 7) + 16) >>> 5)
                true

    let chromaPred (m: int) (plane: byte[]) (mode: int) (dst: int[]) =
        let cx, cy = (m % wMb) * 8, (m / wMb) * 8
        let top x = int plane.[(cy - 1) * CW + cx + x]
        let left y = int plane.[(cy + y) * CW + cx - 1]
        let aT, aL = availIntra m (mbTop m), availIntra m (mbLeft m)
        match mode with
        | 0 ->
            for b in 0 .. 3 do
                let xo, yo = (b % 2) * 4, (b / 2) * 4
                let sT () = top xo + top (xo + 1) + top (xo + 2) + top (xo + 3)
                let sL () = left yo + left (yo + 1) + left (yo + 2) + left (yo + 3)
                let v =
                    if (xo = 0 && yo = 0) || (xo > 0 && yo > 0) then
                        if aT && aL then (sT () + sL () + 4) >>> 3
                        elif aL then (sL () + 2) >>> 2
                        elif aT then (sT () + 2) >>> 2
                        else 128
                    elif xo > 0 then
                        if aT then (sT () + 2) >>> 2 elif aL then (sL () + 2) >>> 2 else 128
                    else
                        if aL then (sL () + 2) >>> 2 elif aT then (sT () + 2) >>> 2 else 128
                for y in 0 .. 3 do
                    for x in 0 .. 3 do dst.[8 * (yo + y) + xo + x] <- v
            true
        | 1 -> if not aL then false else (for y in 0 .. 7 do (for x in 0 .. 7 do dst.[8 * y + x] <- left y)); true
        | 2 -> if not aT then false else (for y in 0 .. 7 do (for x in 0 .. 7 do dst.[8 * y + x] <- top x)); true
        | _ ->
            if not (aT && aL && availIntra m (mbTopLeft m)) then false
            else
                let tl = int plane.[(cy - 1) * CW + cx - 1]
                let t x = if x < 0 then tl else top x
                let l y = if y < 0 then tl else left y
                let mutable hh = 0
                let mutable vv = 0
                for i in 0 .. 3 do
                    hh <- hh + (i + 1) * (t (4 + i) - t (2 - i))
                    vv <- vv + (i + 1) * (l (4 + i) - l (2 - i))
                let a = 16 * (l 7 + t 7)
                let b = (34 * hh + 32) >>> 6
                let c = (34 * vv + 32) >>> 6
                for y in 0 .. 7 do
                    for x in 0 .. 7 do dst.[8 * y + x] <- clip1 ((a + b * (x - 3) + c * (y - 3) + 16) >>> 5)
                true

    let sadLuma (m: int) (p: int[]) =
        let mx, my = (m % wMb) * 16, (m / wMb) * 16
        let mutable s = 0
        for y in 0 .. 15 do
            let row = (my + y) * W + mx
            for x in 0 .. 15 do s <- s + abs (int src.Y.[row + x] - p.[16 * y + x])
        s

    // ---------------------------------------------------- residual coding
    /// Luma residual of a 16x16 MB, I_16x16 style (DC Hadamard) or inter
    /// (16 4x4 blocks).  Writes levels into md and reconstruction into recon.
    let codeLuma (m: int) (intra16: bool) =
        let mx, my = (m % wMb) * 16, (m / wMb) * 16
        let q6 = qp / 6
        let qbits = 15 + q6
        let f = if intra16 then (1 <<< qbits) / 3 else (1 <<< qbits) / 6
        let mf = quantMf.[qp % 6]
        let wAll = Array.zeroCreate<int> 256
        for r in 0 .. 15 do
            let bx, by = (r % 4) * 4, (r / 4) * 4
            for y in 0 .. 3 do
                for x in 0 .. 3 do
                    tmp16.[4 * y + x] <- int src.Y.[(my + by + y) * W + mx + bx + x] - pred.[16 * (by + y) + bx + x]
            fwd4 tmp16 tmpW
            Array.blit tmpW 0 wAll (16 * r) 16
            let start = if intra16 then 1 else 0
            for k in start .. 15 do
                let rr = zigzag.[k]
                md.Ac.[16 * r + k] <- quant tmpW.[rr] mf.[posClass rr] f qbits
        // DC
        let dcRec = Array.zeroCreate<int> 16
        if intra16 then
            for r in 0 .. 15 do tmp16.[r] <- wAll.[16 * r]
            had4 tmp16 tmpW
            for k in 0 .. 15 do
                let v = tmpW.[zigzag.[k]] / 2
                md.Dc.[k] <- quant v mf.[0] (2 * f) (qbits + 1)
            // decoder: inverse Hadamard + DC scaling (8.5.10)
            Array.Clear tmp16
            for k in 0 .. 15 do tmp16.[zigzag.[k]] <- md.Dc.[k]
            had4 tmp16 tmpW
            let ls = 16 * normAdjust.[qp % 6].[0]
            for r in 0 .. 15 do
                dcRec.[r] <-
                    if qp >= 36 then (tmpW.[r] * ls) <<< (q6 - 6)
                    else (tmpW.[r] * ls + (1 <<< (5 - q6))) >>> (6 - q6)
        // cbp + total coeff
        let nz r = let mutable c = 0 in (for k in 0 .. 15 do if md.Ac.[16 * r + k] <> 0 then c <- c + 1); c
        let mutable cbpL = 0
        if intra16 then
            let any = Seq.exists (fun r -> nz r > 0) (seq { 0 .. 15 })
            cbpL <- if any then 15 else 0
        else
            for b8 in 0 .. 3 do
                let rs = [| 0; 1; 4; 5 |] |> Array.map (fun o -> o + (b8 % 2) * 2 + (b8 / 2) * 8)
                // drop an 8x8 holding only a few +-1 levels (cost not worth it)
                let cnt = rs |> Array.sumBy nz
                let big = rs |> Array.exists (fun r -> Seq.exists (fun k -> abs md.Ac.[16 * r + k] > 1) (seq { 0 .. 15 }))
                if cnt > 0 && (big || cnt > 3) then cbpL <- cbpL ||| (1 <<< b8)
                else for r in rs do Array.Clear(md.Ac, 16 * r, 16)
        if intra16 && cbpL = 0 then
            for r in 0 .. 15 do Array.Clear(md.Ac, 16 * r + 1, 15)
        // reconstruct
        for r in 0 .. 15 do
            let bx, by = (r % 4) * 4, (r / 4) * 4
            let lev = Array.sub md.Ac (16 * r) 16
            dequant4 lev (if intra16 then 1 else 0) qp tmpD
            if intra16 then tmpD.[0] <- dcRec.[r]
            inv4 tmpD tmpR
            for y in 0 .. 3 do
                for x in 0 .. 3 do
                    recon.Y.[(my + by + y) * W + mx + bx + x] <- byte (clip1 (pred.[16 * (by + y) + bx + x] + tmpR.[4 * y + x]))
            fs.NzY.[16 * m + r] <- nz r
        cbpL

    /// Chroma residual (both components); returns CodedBlockPatternChroma.
    let codeChroma (m: int) (intra: bool) =
        let cx, cy = (m % wMb) * 8, (m / wMb) * 8
        let mutable anyDc = false
        let mutable anyAc = false
        let recDc = Array.zeroCreate<int> 8
        for comp in 0 .. 1 do
            let plane, pr, recP = if comp = 0 then src.Cb, predCb, recon.Cb else src.Cr, predCr, recon.Cr
            let qpc = chromaQp qp (if comp = 0 then cfg.ChromaQpOffset else cfg.ChromaQpOffset2)
            let qbits = 15 + qpc / 6
            let f = if intra then (1 <<< qbits) / 3 else (1 <<< qbits) / 6
            let mf = quantMf.[qpc % 6]
            let dcW = Array.zeroCreate<int> 4
            for b in 0 .. 3 do
                let bx, by = (b % 2) * 4, (b / 2) * 4
                for y in 0 .. 3 do
                    for x in 0 .. 3 do
                        tmp16.[4 * y + x] <- int plane.[(cy + by + y) * CW + cx + bx + x] - pr.[8 * (by + y) + bx + x]
                fwd4 tmp16 tmpW
                dcW.[b] <- tmpW.[0]
                for k in 1 .. 15 do
                    let rr = zigzag.[k]
                    let l = quant tmpW.[rr] mf.[posClass rr] f qbits
                    md.CAc.[(comp * 4 + b) * 16 + k] <- l
                    if l <> 0 then anyAc <- true
            // 2x2 DC Hadamard
            let c0 = dcW.[0] + dcW.[1] + dcW.[2] + dcW.[3]
            let c1 = dcW.[0] - dcW.[1] + dcW.[2] - dcW.[3]
            let c2 = dcW.[0] + dcW.[1] - dcW.[2] - dcW.[3]
            let c3 = dcW.[0] - dcW.[1] - dcW.[2] + dcW.[3]
            let lv = [| c0; c1; c2; c3 |] |> Array.map (fun v -> quant v mf.[0] (2 * f) (qbits + 1))
            for k in 0 .. 3 do
                md.CDc.[comp * 4 + k] <- lv.[k]
                if lv.[k] <> 0 then anyDc <- true
            // decoder DC (8.5.11)
            let f0 = lv.[0] + lv.[1] + lv.[2] + lv.[3]
            let f1 = lv.[0] - lv.[1] + lv.[2] - lv.[3]
            let f2 = lv.[0] + lv.[1] - lv.[2] - lv.[3]
            let f3 = lv.[0] - lv.[1] - lv.[2] + lv.[3]
            let ls = 16 * normAdjust.[qpc % 6].[0]
            let dq v = ((v * ls) <<< (qpc / 6)) >>> 5
            recDc.[comp * 4] <- dq f0
            recDc.[comp * 4 + 1] <- dq f1
            recDc.[comp * 4 + 2] <- dq f2
            recDc.[comp * 4 + 3] <- dq f3
        let cbpC = if anyAc then 2 elif anyDc then 1 else 0
        if cbpC < 2 then Array.Clear md.CAc
        if cbpC = 0 then
            Array.Clear md.CDc
            Array.Clear recDc
        for comp in 0 .. 1 do
            let pr, recP = if comp = 0 then predCb, recon.Cb else predCr, recon.Cr
            let qpc = chromaQp qp (if comp = 0 then cfg.ChromaQpOffset else cfg.ChromaQpOffset2)
            for b in 0 .. 3 do
                let bx, by = (b % 2) * 4, (b / 2) * 4
                let lev = Array.sub md.CAc ((comp * 4 + b) * 16) 16
                dequant4 lev 1 qpc tmpD
                tmpD.[0] <- recDc.[comp * 4 + b]
                inv4 tmpD tmpR
                for y in 0 .. 3 do
                    for x in 0 .. 3 do
                        recP.[(cy + by + y) * CW + cx + bx + x] <- byte (clip1 (pr.[8 * (by + y) + bx + x] + tmpR.[4 * y + x]))
                let mutable c = 0
                for k in 1 .. 15 do if lev.[k] <> 0 then c <- c + 1
                fs.NzC.[8 * m + comp * 4 + b] <- c
            let mutable dcnz = 0
            for k in 0 .. 3 do if md.CDc.[comp * 4 + k] <> 0 then dcnz <- 1
            fs.CbfDc.[3 * m + 1 + comp] <- dcnz
        cbpC

    // ---------------------------------------------------- motion vector prediction
    /// (available, refIdx, mvx, mvy) of a neighbouring MB for mv prediction.
    let mvNb (cur: int) (nb: int) =
        if not (avail cur nb) then struct (false, -1, 0, 0)
        elif not (isInter nb) then struct (true, -1, 0, 0)
        else struct (true, fs.Ref.[nb], fs.Mvx.[nb], fs.Mvy.[nb])
    /// 16x16 mv predictor for refIdx (8.4.1.3).
    let mvPred (m: int) (refIdx: int) =
        let struct (aA, rA, xA, yA) = mvNb m (mbLeft m)
        let struct (aB, rB, xB, yB) = mvNb m (mbTop m)
        let struct (aC0, rC0, xC0, yC0) = mvNb m (mbTopRight m)
        let struct (aC, rC, xC, yC) = if aC0 then struct (aC0, rC0, xC0, yC0) else mvNb m (mbTopLeft m)
        if not aB && not aC && aA then struct (xA, yA)
        else
            let n = (if rA = refIdx then 1 else 0) + (if rB = refIdx then 1 else 0) + (if rC = refIdx then 1 else 0)
            if n = 1 then
                if rA = refIdx then struct (xA, yA) elif rB = refIdx then struct (xB, yB) else struct (xC, yC)
            else
                let med a b c = max (min a b) (min (max a b) c)
                struct (med xA xB xC, med yA yB yC)
    /// P_Skip motion vector (8.4.1.1).
    let mvSkip (m: int) =
        let l, t = mbLeft m, mbTop m
        if not (avail m l) || not (avail m t) then struct (0, 0)
        else
            let struct (_, rA, xA, yA) = mvNb m l
            let struct (_, rB, xB, yB) = mvNb m t
            if (rA = 0 && xA = 0 && yA = 0) || (rB = 0 && xB = 0 && yB = 0) then struct (0, 0)
            else mvPred m 0

    // ---------------------------------------------------- entropy: CAVLC
    let nzLumaNb (m: int) (r: int) (dir: int) =
        // dir 0 = left, 1 = top; returns (available, count)
        let x, y = r % 4, r / 4
        if dir = 0 then
            if x > 0 then struct (true, fs.NzY.[16 * m + r - 1])
            else let nb = mbLeft m in if avail m nb then struct (true, (if fs.MbType.[nb] = MB_PSKIP then 0 else fs.NzY.[16 * nb + r + 3])) else struct (false, 0)
        else
            if y > 0 then struct (true, fs.NzY.[16 * m + r - 4])
            else let nb = mbTop m in if avail m nb then struct (true, (if fs.MbType.[nb] = MB_PSKIP then 0 else fs.NzY.[16 * nb + r + 12])) else struct (false, 0)
    let nzChromaNb (m: int) (comp: int) (b: int) (dir: int) =
        let x, y = b % 2, b / 2
        if dir = 0 then
            if x > 0 then struct (true, fs.NzC.[8 * m + comp * 4 + b - 1])
            else let nb = mbLeft m in if avail m nb then struct (true, (if fs.MbType.[nb] = MB_PSKIP then 0 else fs.NzC.[8 * nb + comp * 4 + b + 1])) else struct (false, 0)
        else
            if y > 0 then struct (true, fs.NzC.[8 * m + comp * 4 + b - 2])
            else let nb = mbTop m in if avail m nb then struct (true, (if fs.MbType.[nb] = MB_PSKIP then 0 else fs.NzC.[8 * nb + comp * 4 + b + 2])) else struct (false, 0)
    let nC (struct (aA: bool, nA: int)) (struct (aB: bool, nB: int)) =
        if aA && aB then (nA + nB + 1) >>> 1 elif aA then nA elif aB then nB else 0

    /// residual_block_cavlc for levels coeff[0..maxNum-1] (scan order).
    let cavlcBlock (coeff: int[]) (off: int) (maxNum: int) (nc: int) =
        let mutable total = 0
        let mutable last = -1
        for i in 0 .. maxNum - 1 do
            if coeff.[off + i] <> 0 then
                total <- total + 1
                last <- i
        // levels in reverse scan order
        let lv = Array.zeroCreate<int> total
        let pos = Array.zeroCreate<int> total
        let mutable j = 0
        for i in maxNum - 1 .. -1 .. 0 do
            if coeff.[off + i] <> 0 then
                lv.[j] <- coeff.[off + i]
                pos.[j] <- i
                j <- j + 1
        let mutable t1 = 0
        while t1 < total && t1 < 3 && abs lv.[t1] = 1 do t1 <- t1 + 1
        if nc = -1 then
            w.U(chromaDcCoeffTokenLen.[4 * total + t1], uint32 chromaDcCoeffTokenBits.[4 * total + t1])
        else
            let tab = if nc < 2 then 0 elif nc < 4 then 1 elif nc < 8 then 2 else 3
            w.U(coeffTokenLen.[tab * 68 + 4 * total + t1], uint32 coeffTokenBits.[tab * 68 + 4 * total + t1])
        if total > 0 then
            for i in 0 .. t1 - 1 do w.Bit(if lv.[i] < 0 then 1 else 0)
            let mutable sl = if total > 10 && t1 < 3 then 1 else 0
            for i in t1 .. total - 1 do
                let l = lv.[i]
                let mutable code = if l > 0 then 2 * l - 2 else -2 * l - 1
                if i = t1 && t1 < 3 then code <- code - 2
                let escape (v: int) =
                    // levelCode beyond prefix 15's range: prefix >= 16 (8-bit allows up to 15)
                    let mutable p = 16
                    while v - ((1 <<< (p - 3)) - 4096) >= (1 <<< (p - 3)) do p <- p + 1
                    w.U(p, 0u)
                    w.Bit 1
                    w.U(p - 3, uint32 (v - ((1 <<< (p - 3)) - 4096)))
                if sl = 0 then
                    if code < 14 then
                        w.U(code, 0u); w.Bit 1
                    elif code < 30 then
                        w.U(14, 0u); w.Bit 1; w.U(4, uint32 (code - 14))
                    else
                        let v = code - 30
                        if v < 4096 then (w.U(15, 0u); w.Bit 1; w.U(12, uint32 v)) else escape v
                else
                    if code < (15 <<< sl) then
                        w.U(code >>> sl, 0u); w.Bit 1; w.U(sl, uint32 (code &&& ((1 <<< sl) - 1)))
                    else
                        let v = code - (15 <<< sl)
                        if v < 4096 then (w.U(15, 0u); w.Bit 1; w.U(12, uint32 v)) else escape v
                if sl = 0 then sl <- 1
                if abs l > (3 <<< (sl - 1)) && sl < 6 then sl <- sl + 1
            if total < maxNum then
                let tz = last + 1 - total
                if nc = -1 then
                    w.U(chromaDcTotalZerosLen.[4 * (total - 1) + tz], uint32 chromaDcTotalZerosBits.[4 * (total - 1) + tz])
                else
                    w.U(totalZerosLen.[16 * (total - 1) + tz], uint32 totalZerosBits.[16 * (total - 1) + tz])
                let mutable zl = tz
                for i in 0 .. total - 2 do
                    if zl > 0 then
                        let run = pos.[i] - pos.[i + 1] - 1
                        let ti = 16 * (min zl 7 - 1) + run
                        w.U(runLen.[ti], uint32 runBits.[ti])
                        zl <- zl - run
        total

    let cavlcResidual (m: int) =
        let i16 = md.Type = MB_I16
        if i16 then
            cavlcBlock md.Dc 0 16 (nC (nzLumaNb m 0 0) (nzLumaNb m 0 1)) |> ignore
        for b8 in 0 .. 3 do
            if md.Cbp &&& (1 <<< b8) <> 0 then
                for b4 in 0 .. 3 do
                    let r = blkRaster.[b8 * 4 + b4]
                    let nc = nC (nzLumaNb m r 0) (nzLumaNb m r 1)
                    if i16 then cavlcBlock md.Ac (16 * r + 1) 15 nc |> ignore
                    else cavlcBlock md.Ac (16 * r) 16 nc |> ignore
        let cbpC = md.Cbp >>> 4
        if cbpC > 0 then
            for comp in 0 .. 1 do cavlcBlock md.CDc (comp * 4) 4 -1 |> ignore
        if cbpC = 2 then
            for comp in 0 .. 1 do
                for b in 0 .. 3 do
                    let nc = nC (nzChromaNb m comp b 0) (nzChromaNb m comp b 1)
                    cavlcBlock md.CAc ((comp * 4 + b) * 16 + 1) 15 nc |> ignore

    let cavlcMb (m: int) =
        if cfg.Kind = SliceP then
            w.Ue skipRun
            skipRun <- 0
        match md.Type with
        | t when t = MB_I16 ->
            let cbpL = if md.Cbp &&& 15 <> 0 then 1 else 0
            let mbType = 1 + md.I16Mode + 4 * (md.Cbp >>> 4) + 12 * cbpL
            w.Ue(if cfg.Kind = SliceP then 5 + mbType else mbType)
            w.Ue md.ChromaMode
            w.Se 0                                          // mb_qp_delta
            cavlcResidual m
        | _ ->
            w.Ue 0                                          // P_L0_16x16
            if cfg.NumRefL0 > 1 then
                if cfg.NumRefL0 = 2 then w.Bit 1 else w.Ue 0 // ref_idx_l0 = 0, te(v)
            w.Se md.Mvdx
            w.Se md.Mvdy
            w.Ue cbpInterCode.[md.Cbp]
            if md.Cbp &&& 15 <> 0 && cfg.Transform8x8Mode then w.Bit 0
            if md.Cbp <> 0 then
                w.Se 0
                cavlcResidual m

    // ---------------------------------------------------- entropy: CABAC
    let cbfLuma (m: int) (r: int) (dir: int) (curIntra: bool) =
        let x, y = r % 4, r / 4
        let inMb = if dir = 0 then x > 0 else y > 0
        if inMb then
            let rn = if dir = 0 then r - 1 else r - 4
            let b8n = (rn % 4) / 2 + 2 * ((rn / 4) / 2)
            if md.Cbp &&& (1 <<< b8n) = 0 then 0 else (if fs.NzY.[16 * m + rn] > 0 then 1 else 0)
        else
            let nb = if dir = 0 then mbLeft m else mbTop m
            if not (avail m nb) then (if curIntra then 1 else 0)
            elif fs.MbType.[nb] = MB_PSKIP then 0
            else
                let rn = if dir = 0 then r + 3 else r + 12
                let b8n = (rn % 4) / 2 + 2 * ((rn / 4) / 2)
                if fs.Cbp.[nb] &&& (1 <<< b8n) = 0 then 0 else (if fs.NzY.[16 * nb + rn] > 0 then 1 else 0)
    let cbfChromaAc (m: int) (comp: int) (b: int) (dir: int) (curIntra: bool) =
        let x, y = b % 2, b / 2
        let inMb = if dir = 0 then x > 0 else y > 0
        if inMb then (if fs.NzC.[8 * m + comp * 4 + (if dir = 0 then b - 1 else b - 2)] > 0 then 1 else 0)
        else
            let nb = if dir = 0 then mbLeft m else mbTop m
            if not (avail m nb) then (if curIntra then 1 else 0)
            elif fs.MbType.[nb] = MB_PSKIP || (fs.Cbp.[nb] >>> 4) <> 2 then 0
            else (if fs.NzC.[8 * nb + comp * 4 + (if dir = 0 then b + 1 else b + 2)] > 0 then 1 else 0)
    let cbfDcNb (m: int) (idx: int) (dir: int) (curIntra: bool) =
        let nb = if dir = 0 then mbLeft m else mbTop m
        if not (avail m nb) then (if curIntra then 1 else 0)
        elif idx = 0 then (if fs.MbType.[nb] = MB_I16 then fs.CbfDc.[3 * nb] else 0)
        elif fs.MbType.[nb] = MB_PSKIP || (fs.Cbp.[nb] >>> 4) = 0 then 0
        else fs.CbfDc.[3 * nb + idx]

    let cbfOff = [| 0; 4; 8; 12; 16 |]
    let sigOff = [| 0; 15; 29; 44; 47 |]
    let absOff = [| 0; 10; 20; 30; 39 |]
    let cabacBlock (coeff: int[]) (off: int) (maxNum: int) (cat: int) (cbfInc: int) =
        let mutable last = -1
        for i in 0 .. maxNum - 1 do if coeff.[off + i] <> 0 then last <- i
        cabac.Decision(85 + cbfOff.[cat] + cbfInc, (if last >= 0 then 1 else 0))
        if last >= 0 then
            let mutable i = 0
            let mutable fin = false
            while not fin && i < maxNum - 1 do
                let inc = if cat = 3 then min i 2 else i
                let sigf = if coeff.[off + i] <> 0 then 1 else 0
                cabac.Decision(105 + sigOff.[cat] + inc, sigf)
                if sigf = 1 then
                    let isLast = if i = last then 1 else 0
                    cabac.Decision(166 + sigOff.[cat] + inc, isLast)
                    if isLast = 1 then fin <- true
                i <- i + 1
            let mutable eq1 = 0
            let mutable gt1 = 0
            let c3 = if cat = 3 then 1 else 0
            for k in last .. -1 .. 0 do
                let l = coeff.[off + k]
                if l <> 0 then
                    let a = abs l - 1
                    let b = 227 + absOff.[cat]
                    cabac.Decision(b + (if gt1 <> 0 then 0 else min 4 (1 + eq1)), (if a > 0 then 1 else 0))
                    if a > 0 then
                        let ctx2 = b + 5 + min (4 - c3) gt1
                        let pre = min a 14
                        for _ in 2 .. pre do cabac.Decision(ctx2, 1)
                        if a < 14 then cabac.Decision(ctx2, 0)
                        else
                            // UEG0 suffix, bypass
                            let mutable v = a - 14
                            let mutable kk = 0
                            while v >= (1 <<< kk) do
                                cabac.Bypass 1
                                v <- v - (1 <<< kk)
                                kk <- kk + 1
                            cabac.Bypass 0
                            for bit in kk - 1 .. -1 .. 0 do cabac.Bypass((v >>> bit) &&& 1)
                    cabac.Bypass(if l < 0 then 1 else 0)
                    if a = 0 then eq1 <- eq1 + 1 else gt1 <- gt1 + 1

    let cabacResidual (m: int) =
        let intra = md.Type = MB_I16
        if intra then
            cabacBlock md.Dc 0 16 0 (cbfDcNb m 0 0 true + 2 * cbfDcNb m 0 1 true)
        for b8 in 0 .. 3 do
            if md.Cbp &&& (1 <<< b8) <> 0 then
                for b4 in 0 .. 3 do
                    let r = blkRaster.[b8 * 4 + b4]
                    let inc = cbfLuma m r 0 intra + 2 * cbfLuma m r 1 intra
                    if intra then cabacBlock md.Ac (16 * r + 1) 15 1 inc
                    else cabacBlock md.Ac (16 * r) 16 2 inc
        let cbpC = md.Cbp >>> 4
        if cbpC > 0 then
            for comp in 0 .. 1 do
                cabacBlock md.CDc (comp * 4) 4 3 (cbfDcNb m (1 + comp) 0 intra + 2 * cbfDcNb m (1 + comp) 1 intra)
        if cbpC = 2 then
            for comp in 0 .. 1 do
                for b in 0 .. 3 do
                    let inc = cbfChromaAc m comp b 0 intra + 2 * cbfChromaAc m comp b 1 intra
                    cabacBlock md.CAc ((comp * 4 + b) * 16 + 1) 15 4 inc

    let cabacMvd (ctxBase: int) (v: int) (sumAbs: int) =
        let a = abs v
        let inc0 = if sumAbs < 3 then 0 elif sumAbs > 32 then 2 else 1
        let pre = min a 9
        // TU prefix, cMax 9: ctxIdxInc 0 (by neighbours), then 3,4,5,6,6,...
        for i in 0 .. pre - 1 do
            let inc = if i = 0 then inc0 else min 6 (i + 2)
            cabac.Decision(ctxBase + inc, 1)
        if pre < 9 then
            let inc = if pre = 0 then inc0 else min 6 (pre + 2)
            cabac.Decision(ctxBase + inc, 0)
        else
            let mutable s = a - 9
            let mutable k = 3
            while s >= (1 <<< k) do
                cabac.Bypass 1
                s <- s - (1 <<< k)
                k <- k + 1
            cabac.Bypass 0
            for bit in k - 1 .. -1 .. 0 do cabac.Bypass((s >>> bit) &&& 1)
        if a <> 0 then cabac.Bypass(if v < 0 then 1 else 0)

    let cabacCbp (m: int) =
        let cbp = md.Cbp
        let lumaBitOf (nb: int) (b8: int) =
            // condTermFlagN for the luma prefix (9.3.3.1.1.4)
            if nb < 0 then 0
            elif nb = m then (if cbp &&& (1 <<< b8) <> 0 then 0 else 1)
            elif not (avail m nb) then 0
            elif fs.MbType.[nb] <> MB_PSKIP && fs.Cbp.[nb] &&& (1 <<< b8) <> 0 then 0
            else 1
        for b8 in 0 .. 3 do
            let bx, by = b8 % 2, b8 / 2
            let condA = if bx > 0 then lumaBitOf m (b8 - 1) else lumaBitOf (mbLeft m) (b8 + 1)
            let condB = if by > 0 then lumaBitOf m (b8 - 2) else lumaBitOf (mbTop m) (b8 + 2)
            cabac.Decision(73 + condA + 2 * condB, (cbp >>> b8) &&& 1)
        let cc = cbp >>> 4
        let chromaCond (nb: int) (two: bool) =
            if not (avail m nb) then 0
            elif fs.MbType.[nb] = MB_PSKIP then 0
            else let c = fs.Cbp.[nb] >>> 4 in if (if two then c = 2 else c <> 0) then 1 else 0
        let a0 = chromaCond (mbLeft m) false
        let b0 = chromaCond (mbTop m) false
        cabac.Decision(77 + a0 + 2 * b0, (if cc > 0 then 1 else 0))
        if cc > 0 then
            let a1 = chromaCond (mbLeft m) true
            let b1 = chromaCond (mbTop m) true
            cabac.Decision(77 + 4 + a1 + 2 * b1, (if cc = 2 then 1 else 0))

    let cabacI16Type (m: int) (inP: bool) =
        let cbpL = if md.Cbp &&& 15 <> 0 then 1 else 0
        let cc = md.Cbp >>> 4
        let pm = md.I16Mode
        if not inP then
            let cond nb = if avail m nb && fs.MbType.[nb] = MB_I16 then 1 else 0   // != I_NxN
            cabac.Decision(3 + cond (mbLeft m) + cond (mbTop m), 1)
            cabac.Terminate 0
            cabac.Decision(3 + 3, cbpL)
            cabac.Decision(3 + 4, (if cc <> 0 then 1 else 0))
            if cc <> 0 then cabac.Decision(3 + 5, (if cc = 2 then 1 else 0))
            cabac.Decision(3 + 6, pm >>> 1)
            cabac.Decision(3 + 7, pm &&& 1)
        else
            cabac.Decision(14, 1)                         // prefix: intra
            cabac.Decision(17, 1)                         // suffix b0: not I_NxN
            cabac.Terminate 0
            cabac.Decision(17 + 1, cbpL)
            cabac.Decision(17 + 2, (if cc <> 0 then 1 else 0))
            if cc <> 0 then cabac.Decision(17 + 2, (if cc = 2 then 1 else 0))
            cabac.Decision(17 + 3, pm >>> 1)
            cabac.Decision(17 + 3, pm &&& 1)

    let cabacSkipFlag (m: int) (skip: int) =
        let cond nb = if avail m nb && fs.MbType.[nb] <> MB_PSKIP then 1 else 0
        cabac.Decision(11 + cond (mbLeft m) + cond (mbTop m), skip)

    let cabacMb (m: int) =
        if cfg.Kind = SliceP then cabacSkipFlag m 0
        match md.Type with
        | t when t = MB_I16 ->
            cabacI16Type m (cfg.Kind = SliceP)
            // intra_chroma_pred_mode, TU cMax 3
            let cond nb = if avail m nb && fs.MbType.[nb] = MB_I16 && fs.ChromaMode.[nb] <> 0 then 1 else 0
            let cm = md.ChromaMode
            cabac.Decision(64 + cond (mbLeft m) + cond (mbTop m), (if cm > 0 then 1 else 0))
            if cm > 0 then
                cabac.Decision(64 + 3, (if cm > 1 then 1 else 0))
                if cm > 1 then cabac.Decision(64 + 3, (if cm > 2 then 1 else 0))
            cabac.Decision(60, 0)                         // mb_qp_delta = 0
            cabacResidual m
        | _ ->
            cabac.Decision(14, 0)                         // P_L0_16x16: 0 0 0
            cabac.Decision(15, 0)
            cabac.Decision(16, 0)
            if cfg.NumRefL0 > 1 then cabac.Decision(54, 0) // ref_idx_l0 = 0 (neighbours never > 0)
            let absN (arr: int[]) nb = if avail m nb && fs.MbType.[nb] = MB_P16 then abs arr.[nb] else 0
            cabacMvd 40 md.Mvdx (absN fs.Mvdx (mbLeft m) + absN fs.Mvdx (mbTop m))
            cabacMvd 47 md.Mvdy (absN fs.Mvdy (mbLeft m) + absN fs.Mvdy (mbTop m))
            cabacCbp m
            if md.Cbp &&& 15 <> 0 && cfg.Transform8x8Mode then cabac.Decision(399, 0)
            if md.Cbp <> 0 then
                cabac.Decision(60, 0)
                cabacResidual m

    // ---------------------------------------------------- decisions
    let commit (m: int) =
        fs.MbType.[m] <- md.Type
        fs.Qp.[m] <- qp
        fs.Cbp.[m] <- md.Cbp
        fs.I16Mode.[m] <- md.I16Mode
        fs.ChromaMode.[m] <- md.ChromaMode
        let inter = md.Type = MB_P16 || md.Type = MB_PSKIP
        fs.Mvx.[m] <- (if inter then md.Mvx else 0)
        fs.Mvy.[m] <- (if inter then md.Mvy else 0)
        fs.Ref.[m] <- (if inter then 0 else -1)
        fs.RefPicId.[m] <- (if inter then refs.[0].Id else -1)
        fs.Mvdx.[m] <- (if md.Type = MB_P16 then md.Mvdx else 0)
        fs.Mvdy.[m] <- (if md.Type = MB_P16 then md.Mvdy else 0)
        fs.CbfDc.[3 * m] <- (if md.Type = MB_I16 && Array.exists ((<>) 0) md.Dc then 1 else 0)
        if md.Type = MB_PSKIP then
            Array.Clear(fs.NzY, 16 * m, 16)
            Array.Clear(fs.NzC, 8 * m, 8)
            fs.CbfDc.[3 * m + 1] <- 0
            fs.CbfDc.[3 * m + 2] <- 0

    /// Best I_16x16 luma mode by SAD; leaves its prediction in `pred`.
    let pickI16 (m: int) =
        let mutable best = -1
        let mutable bestSad = Int32.MaxValue
        let tmp = Array.zeroCreate<int> 256
        for mode in [ 2; 0; 1; 3 ] do
            if i16Pred m mode tmp then
                let s = sadLuma m tmp
                if s < bestSad then
                    bestSad <- s
                    best <- mode
        i16Pred m best pred |> ignore
        struct (best, bestSad)

    let codeIntraMb (m: int) (mode: int) =
        md.Clear()
        i16Pred m mode pred |> ignore
        md.Type <- MB_I16
        md.I16Mode <- mode
        fs.MbType.[m] <- MB_I16          // so availability of this MB is "intra" for chroma pred decisions
        let cbpL = codeLuma m true
        // chroma mode by SAD over both components
        let cx, cy = (m % wMb) * 8, (m / wMb) * 8
        let mutable bestC = 0
        let mutable bestS = Int32.MaxValue
        let tb = Array.zeroCreate<int> 64
        let tr = Array.zeroCreate<int> 64
        for cm in 0 .. 3 do
            if chromaPred m recon.Cb cm tb && chromaPred m recon.Cr cm tr then
                let mutable s = 0
                for y in 0 .. 7 do
                    for x in 0 .. 7 do
                        s <- s + abs (int src.Cb.[(cy + y) * CW + cx + x] - tb.[8 * y + x])
                             + abs (int src.Cr.[(cy + y) * CW + cx + x] - tr.[8 * y + x])
                if s < bestS then
                    bestS <- s
                    bestC <- cm
        chromaPred m recon.Cb bestC predCb |> ignore
        chromaPred m recon.Cr bestC predCr |> ignore
        md.ChromaMode <- bestC
        let cbpC = codeChroma m true
        md.Cbp <- cbpL ||| (cbpC <<< 4)

    let sadMv (m: int) (mvx: int) (mvy: int) (limit: int) =
        let mx, my = (m % wMb) * 16, (m / wMb) * 16
        let r = refs.[0]
        let xf, yf = mvx &&& 3, mvy &&& 3
        let bx, by = mx + (mvx >>> 2), my + (mvy >>> 2)
        let mutable s = 0
        let mutable y = 0
        while y < 16 && s < limit do
            let row = (my + y) * W + mx
            for x in 0 .. 15 do
                let p = if xf = 0 && yf = 0 then refY r (bx + x) (by + y) else lumaQpel r (bx + x) (by + y) xf yf
                s <- s + abs (int src.Y.[row + x] - p)
            y <- y + 1
        s

    let seBits (v: int) = let x = uint32 (if v > 0 then 2 * v - 1 else -2 * v) + 1u in 2 * (32 - Numerics.BitOperations.LeadingZeroCount x) - 1

    /// Motion search: predictor candidates + small diamond at full pel, then
    /// half- and quarter-pel refinement.  Cost = SAD + lambda * mvd bits.
    let motionSearch (m: int) (struct (px: int, py: int)) =
        let mx, my = (m % wMb) * 16, (m / wMb) * 16
        let range = 64 * 4                                   // +-64 full pels
        let clampMv (v: int) (pos: int) (size: int) = clip3 (-(pos + 16 + 32) * 4) ((size - pos + 32) * 4) v
        let cost (x: int) (y: int) best =
            let c = lambda * (seBits (x - px) + seBits (y - py))
            if c >= best then Int32.MaxValue else c + sadMv m x y (best - c)
        let bxr, byr = ref 0, ref 0
        let bcr = ref (cost 0 0 Int32.MaxValue)
        let tryMv x y =
            let x = clampMv (clip3 (-range) range x) mx W
            let y = clampMv (clip3 (-range) range y) my src.H
            let c = cost x y bcr.Value
            if c < bcr.Value then
                bcr.Value <- c
                bxr.Value <- x
                byr.Value <- y
                true
            else false
        tryMv ((px + 2) &&& ~~~3) ((py + 2) &&& ~~~3) |> ignore
        let nb = [ mbLeft m; mbTop m; mbTopRight m ]
        for n in nb do
            if avail m n && isInter n then tryMv ((fs.Mvx.[n] + 2) &&& ~~~3) ((fs.Mvy.[n] + 2) &&& ~~~3) |> ignore
        // diamond at full pel
        let mutable step = 8
        while step >= 1 do
            let mutable moved = true
            let mutable iters = 0
            while moved && iters < 16 do
                moved <- false
                let cx, cy = bxr.Value, byr.Value
                for (dx, dy) in [ (step, 0); (-step, 0); (0, step); (0, -step) ] do
                    if tryMv (cx + 4 * dx) (cy + 4 * dy) then moved <- true
                iters <- iters + 1
            step <- step / 2
        // sub-pel
        for s in [ 2; 1 ] do
            let cx, cy = bxr.Value, byr.Value
            for dy in -1 .. 1 do
                for dx in -1 .. 1 do
                    if dx <> 0 || dy <> 0 then tryMv (cx + s * dx) (cy + s * dy) |> ignore
        struct (bxr.Value, byr.Value, bcr.Value)

    let codeInterMb (m: int) (mvx: int) (mvy: int) (struct (px: int, py: int)) =
        md.Clear()
        let mx, my = (m % wMb) * 16, (m / wMb) * 16
        predLuma16 refs.[0] mx my mvx mvy pred
        predChroma8 refs.[0] refs.[0].Cb (mx / 2) (my / 2) mvx mvy predCb
        predChroma8 refs.[0] refs.[0].Cr (mx / 2) (my / 2) mvx mvy predCr
        md.Type <- MB_P16
        md.Mvx <- mvx
        md.Mvy <- mvy
        md.Mvdx <- mvx - px
        md.Mvdy <- mvy - py
        let cbpL = codeLuma m false
        let cbpC = codeChroma m false
        md.Cbp <- cbpL ||| (cbpC <<< 4)

    member _.Stats = stats

    /// Encode MBs cfg.FirstMb .. cfg.EndMb-1 as slice_data (after the slice
    /// header bits already in the writer).
    member this.Run() =
        if cfg.Cabac then
            w.AlignOne()                                    // cabac_alignment_one_bit
            cabacCtx.Init(qp, (if cfg.Kind = SliceI then -1 else cfg.CabacInitIdc))
            cabac <- CabacEnc(w, cabacCtx)
        for m in cfg.FirstMb .. cfg.EndMb - 1 do
            fs.Slice.[m] <- sliceId
            fs.Qp.[m] <- qp
            fs.DbkIdc.[m] <- cfg.DisableDbk
            fs.DbkA.[m] <- cfg.AlphaOffsetDiv2 * 2
            fs.DbkB.[m] <- cfg.BetaOffsetDiv2 * 2
            fs.ChromaOff.[m] <- cfg.ChromaQpOffset
            fs.ChromaOff2.[m] <- cfg.ChromaQpOffset2
            let mutable skip = false
            match cfg.Kind with
            | SliceI ->
                let struct (mode, _) = pickI16 m
                codeIntraMb m mode
                stats.IntraMbs <- stats.IntraMbs + 1
            | SliceP ->
                let mvp = mvPred m 0
                let struct (sx, sy) = mvSkip m
                // P_Skip if the skip prediction leaves nothing to code
                md.Clear()
                fs.MbType.[m] <- MB_P16
                codeInterMb m sx sy mvp
                if md.Cbp = 0 && md.Mvx = sx && md.Mvy = sy then
                    md.Type <- MB_PSKIP
                    skip <- true
                else
                    let struct (bx, by, bc) = motionSearch m mvp
                    let struct (imode, isad) = if cfg.AllowIntraInP then pickI16 m else struct (-1, Int32.MaxValue)
                    if imode >= 0 && isad + 6 * lambda < bc then
                        codeIntraMb m imode
                    else
                        codeInterMb m bx by mvp
                        if md.Cbp = 0 && bx = sx && by = sy then
                            md.Type <- MB_PSKIP
                            skip <- true
                if skip then
                    // reconstruct as P_Skip: prediction only
                    let mx, my = (m % wMb) * 16, (m / wMb) * 16
                    predLuma16 refs.[0] mx my sx sy pred
                    predChroma8 refs.[0] refs.[0].Cb (mx / 2) (my / 2) sx sy predCb
                    predChroma8 refs.[0] refs.[0].Cr (mx / 2) (my / 2) sx sy predCr
                    for y in 0 .. 15 do
                        for x in 0 .. 15 do recon.Y.[(my + y) * W + mx + x] <- byte pred.[16 * y + x]
                    for y in 0 .. 7 do
                        for x in 0 .. 7 do
                            recon.Cb.[(my / 2 + y) * CW + mx / 2 + x] <- byte predCb.[8 * y + x]
                            recon.Cr.[(my / 2 + y) * CW + mx / 2 + x] <- byte predCr.[8 * y + x]
                    md.Mvx <- sx
                    md.Mvy <- sy
                    md.Cbp <- 0
                    stats.SkipMbs <- stats.SkipMbs + 1
                elif md.Type = MB_I16 then stats.IntraMbs <- stats.IntraMbs + 1
                else stats.InterMbs <- stats.InterMbs + 1
            commit m
            // entropy
            if cfg.Cabac then
                if skip then cabacSkipFlag m 1 else cabacMb m
                cabac.Terminate(if m = cfg.EndMb - 1 then 1 else 0)
            else
                if skip then skipRun <- skipRun + 1 else cavlcMb m
        if cfg.Cabac then
            stats.Bins <- cabac.Bins
            w.AlignZero()                                   // after the stop bit written by the flush
        else
            if skipRun > 0 then w.Ue skipRun
            w.Trailing()

// ------------------------------------------------------------ deblocking (8.7) ----

let private bsOf (fs: FrameState) (mp: int) (rp: int) (mq: int) (rq: int) (mbEdge: bool) =
    if fs.MbType.[mp] = MB_I16 || fs.MbType.[mq] = MB_I16 then (if mbEdge then 4 else 3)
    elif fs.NzY.[16 * mp + rp] > 0 || fs.NzY.[16 * mq + rq] > 0 then 2
    elif fs.RefPicId.[mp] <> fs.RefPicId.[mq] then 1
    elif abs (fs.Mvx.[mp] - fs.Mvx.[mq]) >= 4 || abs (fs.Mvy.[mp] - fs.Mvy.[mq]) >= 4 then 1
    else 0

/// Filter one line of samples across an edge: q0 at index q, step between samples.
let private filterLine (a: byte[]) (q: int) (step: int) (bS: int) (alpha: int) (beta: int) (indexA: int) (chroma: bool) =
    let p0 = int a.[q - step]
    let p1 = int a.[q - 2 * step]
    let q0 = int a.[q]
    let q1 = int a.[q + step]
    if bS > 0 && abs (p0 - q0) < alpha && abs (p1 - p0) < beta && abs (q1 - q0) < beta then
        if bS < 4 then
            let tc0 = tc0Tab.[4 * indexA + bS]
            if chroma then
                let tc = tc0 + 1
                let delta = clip3 -tc tc ((((q0 - p0) <<< 2) + (p1 - q1) + 4) >>> 3)
                a.[q - step] <- byte (clip1 (p0 + delta))
                a.[q] <- byte (clip1 (q0 - delta))
            else
                let p2 = int a.[q - 3 * step]
                let q2 = int a.[q + 2 * step]
                let ap = abs (p2 - p0)
                let aq = abs (q2 - q0)
                let tc = tc0 + (if ap < beta then 1 else 0) + (if aq < beta then 1 else 0)
                let delta = clip3 -tc tc ((((q0 - p0) <<< 2) + (p1 - q1) + 4) >>> 3)
                a.[q - step] <- byte (clip1 (p0 + delta))
                a.[q] <- byte (clip1 (q0 - delta))
                if ap < beta then a.[q - 2 * step] <- byte (p1 + clip3 -tc0 tc0 ((p2 + ((p0 + q0 + 1) >>> 1) - (p1 <<< 1)) >>> 1))
                if aq < beta then a.[q + step] <- byte (q1 + clip3 -tc0 tc0 ((q2 + ((p0 + q0 + 1) >>> 1) - (q1 <<< 1)) >>> 1))
        else
            if chroma then
                a.[q - step] <- byte ((2 * p1 + p0 + q1 + 2) >>> 2)
                a.[q] <- byte ((2 * q1 + q0 + p1 + 2) >>> 2)
            else
                let p2 = int a.[q - 3 * step]
                let q2 = int a.[q + 2 * step]
                let p3 = int a.[q - 4 * step]
                let q3 = int a.[q + 3 * step]
                let ap = abs (p2 - p0)
                let aq = abs (q2 - q0)
                let strong = abs (p0 - q0) < ((alpha >>> 2) + 2)
                if ap < beta && strong then
                    a.[q - step] <- byte ((p2 + 2 * p1 + 2 * p0 + 2 * q0 + q1 + 4) >>> 3)
                    a.[q - 2 * step] <- byte ((p2 + p1 + p0 + q0 + 2) >>> 2)
                    a.[q - 3 * step] <- byte ((2 * p3 + 3 * p2 + p1 + p0 + q0 + 4) >>> 3)
                else a.[q - step] <- byte ((2 * p1 + p0 + q1 + 2) >>> 2)
                if aq < beta && strong then
                    a.[q] <- byte ((p1 + 2 * p0 + 2 * q0 + 2 * q1 + q2 + 4) >>> 3)
                    a.[q + step] <- byte ((p0 + q0 + q1 + q2 + 2) >>> 2)
                    a.[q + 2 * step] <- byte ((2 * q3 + 3 * q2 + q1 + q0 + p0 + 4) >>> 3)
                else a.[q] <- byte ((2 * q1 + q0 + p1 + 2) >>> 2)

/// In-loop deblocking of a whole picture (8.7), MBs in raster order, using
/// each MB's slice deblocking controls.  Run after every slice is reconstructed.
let deblock (fs: FrameState) (pic: Pic) =
    let wMb = fs.WMb
    let W = pic.W
    let CW = W / 2
    for m in 0 .. fs.N - 1 do
        if fs.Slice.[m] >= 0 && fs.DbkIdc.[m] <> 1 then
            let mbx, mby = m % wMb, m / wMb
            let left = if mbx > 0 then m - 1 else -1
            let top = if mby > 0 then m - wMb else -1
            let edgeOk nb = nb >= 0 && fs.Slice.[nb] >= 0 && (fs.DbkIdc.[m] <> 2 || fs.Slice.[nb] = fs.Slice.[m])
            let filtL, filtT = edgeOk left, edgeOk top
            let qpOf mb = fs.Qp.[mb]
            let offA, offB = fs.DbkA.[m], fs.DbkB.[m]
            // bS per (edge, block along the edge): vertical edges dir 0, horizontal dir 1
            let bs = Array.zeroCreate<int> 32
            for dir in 0 .. 1 do
                for e in 0 .. 3 do
                    for k in 0 .. 3 do
                        let rq = if dir = 0 then e + 4 * k else k + 4 * e
                        let v =
                            if e = 0 then
                                let nb = if dir = 0 then left else top
                                if (dir = 0 && not filtL) || (dir = 1 && not filtT) then 0
                                else bsOf fs nb (if dir = 0 then rq + 3 else rq + 12) m rq true
                            else bsOf fs m (if dir = 0 then rq - 1 else rq - 4) m rq false
                        bs.[16 * dir + 4 * e + k] <- v
            // luma
            for dir in 0 .. 1 do
                for e in 0 .. 3 do
                    let mp = if e = 0 then (if dir = 0 then left else top) else m
                    if not (e = 0 && mp < 0) then
                        let qpav = (qpOf (if mp < 0 then m else mp) + qpOf m + 1) >>> 1
                        let indexA = clip3 0 51 (qpav + offA)
                        let indexB = clip3 0 51 (qpav + offB)
                        let alpha, beta = alphaTab.[indexA], betaTab.[indexB]
                        for i in 0 .. 15 do
                            let b = bs.[16 * dir + 4 * e + i / 4]
                            if b > 0 then
                                if dir = 0 then
                                    let q = (mby * 16 + i) * W + mbx * 16 + 4 * e
                                    filterLine pic.Y q 1 b alpha beta indexA false
                                else
                                    let q = (mby * 16 + 4 * e) * W + mbx * 16 + i
                                    filterLine pic.Y q W b alpha beta indexA false
            // chroma: edges 0 and 2 of luma -> chroma edges at 0 and 4
            for comp in 0 .. 1 do
                let plane = if comp = 0 then pic.Cb else pic.Cr
                let off nb = if comp = 0 then fs.ChromaOff.[nb] else fs.ChromaOff2.[nb]
                for dir in 0 .. 1 do
                    for ce in 0 .. 1 do
                        let e = 2 * ce
                        let mp = if e = 0 then (if dir = 0 then left else top) else m
                        if not (e = 0 && mp < 0) then
                            let qpp = chromaQp (qpOf (if mp < 0 then m else mp)) (off m)
                            let qpq = chromaQp (qpOf m) (off m)
                            let qpav = (qpp + qpq + 1) >>> 1
                            let indexA = clip3 0 51 (qpav + offA)
                            let indexB = clip3 0 51 (qpav + offB)
                            let alpha, beta = alphaTab.[indexA], betaTab.[indexB]
                            for i in 0 .. 7 do
                                let b = bs.[16 * dir + 4 * e + i / 2]
                                if b > 0 then
                                    if dir = 0 then
                                        let q = (mby * 8 + i) * CW + mbx * 8 + 4 * ce
                                        filterLine plane q 1 b alpha beta indexA true
                                    else
                                        let q = (mby * 8 + 4 * ce) * CW + mbx * 8 + i
                                        filterLine plane q CW b alpha beta indexA true
