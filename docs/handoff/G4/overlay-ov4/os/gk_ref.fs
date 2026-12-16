[<AutoOpen>]
module GkRef

// ============================================================================
// CPU reference for the compositor GPU kernels (track G4, os/gkp_comp.fs).
// The same exact integer formulas as the kernels (see that file's header), so
// a CPU path can match the GT path pixel for pixel.  Surfaces are CPU
// addresses; params are the 32-dword block the GT proc binds at BTI 4.
// Note: fsc hex literals >= 0x80000000 sign-extend; build such masks by shifts.
// ============================================================================

let gkrM32 = (1 <<< 32) - 1
let gkrAOpaque = 255 <<< 24

// byte address of (xBytes, y) in a linear or X-tiled (512 B x 8 rows) surface
let gkrAddr (bas: int) (pitch: int) (fmt: int) (xb: int) (y: int) =
    if ((fmt >>> 8) &&& 15) = 1 then
        bas + (((y >>> 3) * (pitch >>> 9) + (xb >>> 9)) <<< 12) + ((y &&& 7) <<< 9) + (xb &&& 511)
    else bas + y * pitch + xb

let gkrIsX (fmt: int) = if (fmt &&& 255) = 1 then 1 else 0

let gkrRd32 (bas: int) (pitch: int) (fmt: int) (x: int) (y: int) =
    let v = (ptrRead32 (gkrAddr bas pitch fmt (x * 4) y)) &&& gkrM32
    if gkrIsX fmt = 1 then v ||| gkrAOpaque else v

let gkrWr32 (bas: int) (pitch: int) (fmt: int) (x: int) (y: int) (v: int) =
    let w = if gkrIsX fmt = 1 then v ||| gkrAOpaque else v
    ptrWrite32 (gkrAddr bas pitch fmt (x * 4) y) (w &&& gkrM32)

let gkrRd8 (bas: int) (pitch: int) (fmt: int) (xb: int) (y: int) =
    (ptrRead8 (gkrAddr bas pitch fmt xb y)) &&& 255

let gkrDiv255 (x: int) =
    let t = x + 128
    (t + (t >>> 8)) >>> 8

let gkrChan (v: int) (c: int) = (v >>> (8 * c)) &&& 255

let gkrScaleBy (v: int) (a: int) =
    let b = gkrDiv255 (gkrChan v 0 * a)
    let g = gkrDiv255 (gkrChan v 1 * a)
    let r = gkrDiv255 (gkrChan v 2 * a)
    let al = gkrDiv255 (gkrChan v 3 * a)
    b ||| (g <<< 8) ||| (r <<< 16) ||| (al <<< 24)

let gkrOverC (s: int) (d: int) (inv: int) (c: int) =
    let v = gkrChan s c + gkrDiv255 (gkrChan d c * inv)
    if v > 255 then 255 else v

let gkrOver (s: int) (d: int) =
    let inv = 255 - gkrChan s 3
    (gkrOverC s d inv 0) ||| ((gkrOverC s d inv 1) <<< 8) ||| ((gkrOverC s d inv 2) <<< 16) ||| ((gkrOverC s d inv 3) <<< 24)

let gkrClamp (v: int) (lo: int) (hi: int) = if v < lo then lo elif v > hi then hi else v

// signed 32-bit value of a param dword
let gkrS32 (v: int) = (v <<< 32) >>> 32

let gkrBilinC (a: int) (b: int) (c: int) (d: int) (wx: int) (wy: int) (k: int) =
    let top = gkrChan a k * (256 - wx) + gkrChan b k * wx
    let bot = gkrChan c k * (256 - wx) + gkrChan d k * wx
    (top * (256 - wy) + bot * wy + 32768) >>> 16

// Surface table for one run: base, pitch, fmt per surface (params dw4.., dw8..)
let gkrBase : int[] = Array.zeroCreate 4
let gkrPitch : int[] = Array.zeroCreate 4
let gkrFmt : int[] = Array.zeroCreate 4

let gkrSrc32 (s: int) (x: int) (y: int) = gkrRd32 gkrBase.[s] gkrPitch.[s] gkrFmt.[s] x y

let gkrScalePixel (p: int[]) (i: int) (j: int) =
    let fx = gkrS32 (p.[16] + i * p.[18])
    let fy = gkrS32 (p.[17] + j * p.[19])
    let ix = fx >>> 16
    let iy = fy >>> 16
    let x0 = gkrClamp ix p.[20] p.[22]
    let x1 = gkrClamp (ix + 1) p.[20] p.[22]
    let y0 = gkrClamp iy p.[21] p.[23]
    let y1 = gkrClamp (iy + 1) p.[21] p.[23]
    let wx = (fx >>> 8) &&& 255
    let wy = (fy >>> 8) &&& 255
    let a = gkrSrc32 1 x0 y0
    let b = gkrSrc32 1 x1 y0
    let c = gkrSrc32 1 x0 y1
    let d = gkrSrc32 1 x1 y1
    (gkrBilinC a b c d wx wy 0) ||| ((gkrBilinC a b c d wx wy 1) <<< 8) ||| ((gkrBilinC a b c d wx wy 2) <<< 16) ||| ((gkrBilinC a b c d wx wy 3) <<< 24)

let gkrRep5 (v: int) = (v <<< 3) ||| (v >>> 2)

let gkrConvertPixel (p: int[]) (sx: int) (sy: int) =
    let f = gkrFmt.[1] &&& 255
    if f = 3 then
        let a = gkrAddr gkrBase.[1] gkrPitch.[1] gkrFmt.[1] (sx * 2) sy
        let w = (ptrRead16 a) &&& 65535
        let g6 = (w >>> 5) &&& 63
        (gkrRep5 (w &&& 31)) ||| (((g6 <<< 2) ||| (g6 >>> 4)) <<< 8) ||| ((gkrRep5 ((w >>> 11) &&& 31)) <<< 16) ||| gkrAOpaque
    elif f = 4 then gkrScaleBy p.[18] (gkrRd8 gkrBase.[1] gkrPitch.[1] gkrFmt.[1] sx sy)
    else gkrSrc32 1 sx sy

// One destination pixel (i, j) of kernel id.
let gkrPixel (id: int) (p: int[]) (i: int) (j: int) =
    let x = p.[0] + i
    let y = p.[1] + j
    let sx = p.[16] + i
    let sy = p.[17] + j
    let d0 = gkrBase.[0]
    if id = 1 then p.[16] &&& gkrM32
    elif id = 2 then gkrSrc32 1 sx sy
    elif id = 3 then gkrOver (gkrScaleBy (gkrSrc32 1 sx sy) p.[18]) (gkrSrc32 0 x y)
    elif id = 4 then gkrScalePixel p i j
    elif id = 5 then gkrConvertPixel p sx sy
    elif id = 6 then gkrOver (gkrScaleBy p.[18] (gkrRd8 gkrBase.[1] gkrPitch.[1] gkrFmt.[1] sx sy)) (gkrSrc32 0 x y)
    else gkrOver (gkrScaleBy p.[16] p.[17]) (gkrSrc32 0 x y)

// Run kernel id on the CPU: bases = CPU addresses of S0..S3 (already + Off),
// p = the 32-dword params.  Writes S0 inside the rect only.
let gkrRun (id: int) (bases: int[]) (p: int[]) =
    let mutable s = 0
    while s < 4 do
        gkrBase.[s] <- bases.[s]
        gkrPitch.[s] <- p.[4 + s]
        gkrFmt.[s] <- p.[8 + s]
        s <- s + 1
    let mutable j = 0
    while j < p.[3] do
        let mutable i = 0
        while i < p.[2] do
            let v = gkrPixel id p i j
            gkrWr32 gkrBase.[0] gkrPitch.[0] gkrFmt.[0] (p.[0] + i) (p.[1] + j) v
            i <- i + 1
        j <- j + 1

// 8 bgra_nv12 (track E): BT.709 limited range; S2 = BGRA source at
// (P0+i, P1+j), S0 = Y plane (R8), S1 = NV12 UV plane (R8 bytes U,V).
let gkrLuma (r: int) (g: int) (b: int) = ((47 * r + 157 * g + 16 * b + 128) >>> 8) + 16
let gkrCb (r: int) (g: int) (b: int) = ((((0 - 26) * r - 87 * g + 112 * b + 128) >>> 8) + 128) &&& 255
let gkrCr (r: int) (g: int) (b: int) = (((112 * r - 102 * g - 10 * b + 128) >>> 8) + 128) &&& 255

let gkrNv12Y (p: int[]) (i: int) (j: int) =
    let v = gkrSrc32 2 (p.[16] + i) (p.[17] + j)
    let a = gkrAddr gkrBase.[0] gkrPitch.[0] gkrFmt.[0] (p.[0] + i) (p.[1] + j)
    ptrWrite8 a (gkrLuma (gkrChan v 2) (gkrChan v 1) (gkrChan v 0))

// sum of channel c over the 2x2 source block of chroma sample (i, j)
let gkrSum4 (p: int[]) (i: int) (j: int) (c: int) =
    let x = p.[16] + 2 * i
    let y = p.[17] + 2 * j
    gkrChan (gkrSrc32 2 x y) c + gkrChan (gkrSrc32 2 (x + 1) y) c + gkrChan (gkrSrc32 2 x (y + 1)) c + gkrChan (gkrSrc32 2 (x + 1) (y + 1)) c

let gkrNv12UV (p: int[]) (i: int) (j: int) =
    let r = (gkrSum4 p i j 2 + 2) >>> 2
    let g = (gkrSum4 p i j 1 + 2) >>> 2
    let b = (gkrSum4 p i j 0 + 2) >>> 2
    let a = gkrAddr gkrBase.[1] gkrPitch.[1] gkrFmt.[1] (p.[0] + 2 * i) (p.[1] / 2 + j)
    ptrWrite8 a (gkrCb r g b)
    ptrWrite8 (gkrAddr gkrBase.[1] gkrPitch.[1] gkrFmt.[1] (p.[0] + 2 * i + 1) (p.[1] / 2 + j)) (gkrCr r g b)

let gkrSetSurfs (bases: int[]) (p: int[]) =
    let mutable s = 0
    while s < 4 do
        gkrBase.[s] <- bases.[s]
        gkrPitch.[s] <- p.[4 + s]
        gkrFmt.[s] <- p.[8 + s]
        s <- s + 1

let gkrRunNv12 (bases: int[]) (p: int[]) =
    gkrSetSurfs bases p
    let mutable j = 0
    while j < p.[3] do
        let mutable i = 0
        while i < p.[2] do
            gkrNv12Y p i j
            i <- i + 1
        j <- j + 1
    j <- 0
    while j < p.[3] / 2 do
        let mutable i = 0
        while i < p.[2] / 2 do
            gkrNv12UV p i j
            i <- i + 1
        j <- j + 1

// 9 nv12_half (track E): 2:1 box NV12 -> NV12.  S0/S1 = dest Y/UV, S2/S3 =
// source Y/UV; source Y origin (P0, P1).  Each output byte is the rounded
// mean (sum + 2) >> 2 of its 2x2 source samples.
let gkrAvg4 (s: int) (xb: int) (y: int) (dx: int) =
    let b = gkrBase.[s]
    let pt = gkrPitch.[s]
    let f = gkrFmt.[s]
    (gkrRd8 b pt f xb y + gkrRd8 b pt f (xb + dx) y + gkrRd8 b pt f xb (y + 1) + gkrRd8 b pt f (xb + dx) (y + 1) + 2) >>> 2

let gkrRunNv12Half (bases: int[]) (p: int[]) =
    gkrSetSurfs bases p
    let mutable j = 0
    while j < p.[3] do
        let mutable i = 0
        while i < p.[2] do
            ptrWrite8 (gkrAddr gkrBase.[0] gkrPitch.[0] gkrFmt.[0] (p.[0] + i) (p.[1] + j)) (gkrAvg4 2 (p.[16] + 2 * i) (p.[17] + 2 * j) 1)
            i <- i + 1
        j <- j + 1
    j <- 0
    while j < p.[3] / 2 do
        let mutable i = 0
        while i < p.[2] do
            ptrWrite8 (gkrAddr gkrBase.[1] gkrPitch.[1] gkrFmt.[1] (p.[0] + i) (p.[1] / 2 + j)) (gkrAvg4 3 (p.[16] + 2 * (i &&& (0 - 2)) + (i &&& 1)) (p.[17] / 2 + 2 * j) 2)
            i <- i + 1
        j <- j + 1

// 10 rrect_mask (track J decorations): R8 coverage of the rounded rect at
// (P0, P1) (signed) of size P2 x P3, corner radius P4 clamped to
// [0, min(32, w/2, h/2)].  16x16 samples per pixel at (2s+1)/32 px; a sample
// (u, v) in 1/32 px from the origin is inside iff 0 <= u < 32w, 0 <= v < 32h
// and ax^2 + ay^2 <= (32r)^2, ax = max(0, 32r-u, u-(32w-32r)) (ay likewise).
// out = (n*255 + 128) >> 8.  Computed per sample row as an exact inside run
// [lo, hi] in u (integer sqrt), the same as the kernel.
let gkrIsqrt (t: int) =
    let mutable v = t
    let mutable res = 0
    let mutable b = 1 <<< 20
    while b > 0 do
        let c = res + b
        let half = res >>> 1
        if v >= c then
            v <- v - c
            res <- half + b
        else res <- half
        b <- b >>> 2
    res

let gkrRrLo : int[] = Array.zeroCreate 16
let gkrRrHi : int[] = Array.zeroCreate 16

let gkrMin (a: int) (b: int) = if a < b then a else b
let gkrMax (a: int) (b: int) = if a > b then a else b

// inside run of sample row s for mask row y: gkrRrLo/Hi.[s] (lo > hi = empty)
let gkrRrectRow (p: int[]) (y: int) (s: int) =
    let w32 = p.[18] * 32
    let h32 = p.[19] * 32
    let r32 = 32 * gkrMax 0 (gkrMin (gkrMin p.[20] 32) (gkrMin (p.[18] / 2) (p.[19] / 2)))
    let v = 32 * (y - gkrS32 p.[17]) + 2 * s + 1
    let ay = gkrMax 0 (gkrMax (r32 - v) (v - (h32 - r32)))
    let t = r32 * r32 - ay * ay
    if t < 0 || v < 0 || v >= h32 then
        gkrRrLo.[s] <- 1
        gkrRrHi.[s] <- 0
    else
        let l = gkrIsqrt t
        gkrRrLo.[s] <- gkrMax 0 (r32 - l)
        gkrRrHi.[s] <- gkrMin (w32 - 1) (w32 - r32 + l)

// number of samples u = bk + 2k (k = 0..15) in [lo, hi]
let gkrRrCount (bk: int) (lo: int) (hi: int) =
    let kmin = gkrMax 0 ((lo - bk + 1) >>> 1)
    let kmax = gkrMin 15 ((hi - bk) >>> 1)
    gkrMax 0 (kmax - kmin + 1)

let gkrRunRrect (bases: int[]) (p: int[]) =
    gkrSetSurfs bases p
    let mutable j = 0
    while j < p.[3] do
        let y = p.[1] + j
        let mutable s = 0
        while s < 16 do
            gkrRrectRow p y s
            s <- s + 1
        let mutable i = 0
        while i < p.[2] do
            let bk = 32 * (p.[0] + i - gkrS32 p.[16]) + 1
            let mutable n = 0
            s <- 0
            while s < 16 do
                n <- n + gkrRrCount bk gkrRrLo.[s] gkrRrHi.[s]
                s <- s + 1
            ptrWrite8 (gkrAddr gkrBase.[0] gkrPitch.[0] gkrFmt.[0] (p.[0] + i) y) ((n * 255 + 128) >>> 8)
            i <- i + 1
        j <- j + 1

// 11 blur_h_r8 / 12 blur_v_r8: S0 R8 <- S1 R8 at (P0+i, P1+j) convolved with
// the 52-dword table at S2 (w[t+24], t = -24..24), source clamped to S1's
// W x H (dw13); out = min(255, ((acc*P2 + P4) mod 2^32) >> P3).
// gkrBlurTable r tbl writes the squared-tent table (r+1-|t|)^2, |t| <= r
// (r = 0..24) and returns its multiplier P2; P3 = gkrBlurShift, P4 = gkrBlurRound.
let gkrBlurShift = 23
let gkrBlurRound = 1 <<< 22

let gkrBlurTable (r: int) (tbl: int) =
    let mutable sum = 0
    let mutable t = 0
    while t < 52 do
        let d = if t > 24 then t - 24 else 24 - t
        let w = if t < 49 && d <= r then (r + 1 - d) * (r + 1 - d) else 0
        ptrWrite32 (tbl + 4 * t) w
        sum <- sum + w
        t <- t + 1
    ((1 <<< gkrBlurShift) + sum / 2) / sum

let gkrBlurPixel (p: int[]) (vertical: int) (i: int) (j: int) =
    let sw = p.[13] &&& 65535
    let sh = (p.[13] >>> 16) &&& 65535
    let mutable acc = 0
    let mutable t = 0
    while t < 49 do
        let w = ptrRead32 (gkrBase.[2] + 4 * t)
        let x = if vertical = 1 then p.[16] + i else gkrClamp (p.[16] + i + t - 24) 0 (sw - 1)
        let y = if vertical = 1 then gkrClamp (p.[17] + j + t - 24) 0 (sh - 1) else p.[17] + j
        acc <- acc + w * gkrRd8 gkrBase.[1] gkrPitch.[1] gkrFmt.[1] x y
        t <- t + 1
    let v = ((acc * p.[18] + p.[20]) &&& gkrM32) >>> p.[19]
    gkrMin 255 v

let gkrRunBlur (vertical: int) (bases: int[]) (p: int[]) =
    gkrSetSurfs bases p
    let mutable j = 0
    while j < p.[3] do
        let mutable i = 0
        while i < p.[2] do
            ptrWrite8 (gkrAddr gkrBase.[0] gkrPitch.[0] gkrFmt.[0] (p.[0] + i) (p.[1] + j)) (gkrBlurPixel p vertical i j)
            i <- i + 1
        j <- j + 1
