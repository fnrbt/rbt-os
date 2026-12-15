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
