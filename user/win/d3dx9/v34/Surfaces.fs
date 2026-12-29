/// Copying, converting and scaling rectangles of texels for d3dx9_34.dll, without a heap or state.
///
/// surfaces.c locks the surfaces, checks every rectangle and format, and passes a struct Transfer. Colors
/// are 8 bits per channel, as A8R8G8B8 values in an int64. The source and the target do not overlap.
///
/// Weights are exact integers: positions are scaled by twice the size of the target, so that nothing has to
/// be divided before the end. Division by an integer variable could raise, which needs a heap.
module Surfaces

open System.Runtime.InteropServices
open D3dx934
open Disassembly

[<CompilerIntrinsic("ptr_read16")>]
let ptrRead16 (address: int64) : int = 0

// --- struct Transfer, all int64 (surfaces.c asserts the layout) ------------------------------

[<Literal>]
let SourceBits = 0L
[<Literal>]
let SourcePitch = 1L
[<Literal>]
let SourceFormat = 2L
[<Literal>]
let SourceWidth = 3L
[<Literal>]
let SourceHeight = 4L
[<Literal>]
let TargetBits = 5L
[<Literal>]
let TargetPitch = 6L
[<Literal>]
let TargetFormat = 7L
[<Literal>]
let TargetWidth = 8L
[<Literal>]
let TargetHeight = 9L
[<Literal>]
let TransferFilter = 10L
/// The color that becomes transparent black, or 0
[<Literal>]
let TransferKey = 11L

// D3DX_FILTER (surfaces.c asserts the values)
[<Literal>]
let FilterNone = 1L
[<Literal>]
let FilterPoint = 2L
[<Literal>]
let FilterTriangle = 4L
[<Literal>]
let FilterBox = 5L
[<Literal>]
let FilterMirrorU = 0x10000L
[<Literal>]
let FilterMirrorV = 0x20000L
[<Literal>]
let FilterDither = 0x80000L

// --- formats, besides those of D3dx934.fs (surfaces.c asserts the values) -----------------------

[<Literal>]
let R8G8B8 = 20L
[<Literal>]
let A8 = 28L
[<Literal>]
let Dxt1 = 0x31545844L
[<Literal>]
let Dxt3 = 0x33545844L
[<Literal>]
let Dxt5 = 0x35545844L

[<Literal>]
let OpaqueBlack = 0xFF000000L

/// Bytes per texel, or per 4x4 block of a compressed format; 0 if the format is unsupported
[<UnmanagedCallersOnly(EntryPoint = "DxSurfaceUnit")>]
let surfaceUnit (format: int64) : int64 =
    if format = A8R8G8B8 || format = X8R8G8B8 || format = A8B8G8R8 || format = X8B8G8R8 then 4L
    elif format = R8G8B8 then 3L
    elif format = R5G6B5 || format = X1R5G5B5 || format = A1R5G5B5 || format = A4R4G4B4 ||
         format = X4R4G4B4 then 2L
    elif format = A8 then 1L
    elif format = Dxt1 then 8L
    elif format = Dxt3 || format = Dxt5 then 16L
    else 0L

/// Expand the lowest `bits` bits, 1, 4, 5 or 6, to 8 by repeating them.
let widen (code: int64) (bits: int64) : int64 =
    if bits = 5L then ((code &&& 31L) <<< 3) ||| ((code &&& 31L) >>> 2)
    elif bits = 6L then ((code &&& 63L) <<< 2) ||| ((code &&& 63L) >>> 4)
    elif bits = 4L then (code &&& 15L) * 17L
    else (code &&& 1L) * 255L

/// Reduce an 8-bit channel to its highest `bits` bits. With a threshold of 0 to 15 instead of -1, choose
/// between the two codes around the value, so that it is their mean over all thresholds. A value that
/// `widen` returns always gets its own code back.
let narrow (value: int64) (bits: int64) (threshold: int64) : int64 =
    let code = value >>> int (8L - bits)
    if threshold < 0L then code
    else
        let low = if widen code bits > value then code - 1L else code
        let below = value - widen low bits
        if below = 0L then low
        elif below * 16L > threshold * (widen (low + 1L) bits - widen low bits) then low + 1L
        else low

/// A 4x4 ordered dither threshold: the interleaved bits of x xor y and of y, from the lowest one
let ditherThreshold (x: int64) (y: int64) : int64 =
    let mixed = x ^^^ y
    ((mixed &&& 1L) <<< 3) ||| ((y &&& 1L) <<< 2) ||| (mixed &&& 2L) ||| ((y >>> 1) &&& 1L)

/// Exchange red and blue.
let swapEnds (color: int64) : int64 =
    (color &&& 0xFF00FF00L) ||| ((color >>> 16) &&& 255L) ||| ((color &&& 255L) <<< 16)

let packColor (a: int64) (r: int64) (g: int64) (b: int64) : int64 = (a <<< 24) ||| (r <<< 16) ||| (g <<< 8) ||| b

let readByte (address: int64) : int64 = int64 (ptrRead8 address) &&& 255L

/// Without an alpha channel, texels are opaque. The color of A8 is black.
let loadColor (format: int64) (at: int64) : int64 =
    if format = A8R8G8B8 then read32 at
    elif format = X8R8G8B8 then read32 at ||| OpaqueBlack
    elif format = A8B8G8R8 then swapEnds (read32 at)
    elif format = X8B8G8R8 then swapEnds (read32 at) ||| OpaqueBlack
    elif format = R8G8B8 then packColor 255L (readByte (at + 2L)) (readByte (at + 1L)) (readByte at)
    elif format = A8 then readByte at <<< 24
    else
        let texel = int64 (ptrRead16 at) &&& 0xFFFFL
        if format = R5G6B5 then packColor 255L (widen (texel >>> 11) 5L) (widen (texel >>> 5) 6L) (widen texel 5L)
        elif format = A4R4G4B4 || format = X4R4G4B4 then
            let alpha = if format = X4R4G4B4 then 255L else widen (texel >>> 12) 4L
            packColor alpha (widen (texel >>> 8) 4L) (widen (texel >>> 4) 4L) (widen texel 4L)
        else
            let alpha = if format = X1R5G5B5 then 255L else widen (texel >>> 15) 1L
            packColor alpha (widen (texel >>> 10) 5L) (widen (texel >>> 5) 5L) (widen texel 5L)

/// Store a color. Unused bits become 1, which is opaque. `threshold` is that of `narrow`.
let storeColor (format: int64) (at: int64) (color: int64) (threshold: int64) : unit =
    if format = A8R8G8B8 then ptrWrite32 at (int color)
    elif format = X8R8G8B8 then ptrWrite32 at (int (color ||| OpaqueBlack))
    elif format = A8B8G8R8 then ptrWrite32 at (int (swapEnds color))
    elif format = X8B8G8R8 then ptrWrite32 at (int (swapEnds color ||| OpaqueBlack))
    elif format = R8G8B8 then
        ptrWrite8 at (int (color &&& 255L))
        ptrWrite8 (at + 1L) (int ((color >>> 8) &&& 255L))
        ptrWrite8 (at + 2L) (int ((color >>> 16) &&& 255L))
    elif format = A8 then ptrWrite8 at (int (color >>> 24))
    else
        let a = color >>> 24
        let r = (color >>> 16) &&& 255L
        let g = (color >>> 8) &&& 255L
        let b = color &&& 255L
        if format = R5G6B5 then
            ptrWrite16 at
                (int ((narrow r 5L threshold <<< 11) ||| (narrow g 6L threshold <<< 5) ||| narrow b 5L threshold))
        elif format = A4R4G4B4 || format = X4R4G4B4 then
            let alpha = if format = X4R4G4B4 then 15L else narrow a 4L threshold
            ptrWrite16 at
                (int ((alpha <<< 12) ||| (narrow r 4L threshold <<< 8) |||
                      (narrow g 4L threshold <<< 4) ||| narrow b 4L threshold))
        else
            let alpha = if format = X1R5G5B5 then 1L else narrow a 1L threshold
            ptrWrite16 at
                (int ((alpha <<< 15) ||| (narrow r 5L threshold <<< 10) ||| (narrow g 5L threshold <<< 5) |||
                      narrow b 5L threshold))

/// Load a color, and replace the color key.
let loadKeyed (format: int64) (key: int64) (at: int64) : int64 =
    let color = loadColor format at
    if color = key then 0L else color // A key of 0 changes nothing.

// --- without scaling --------------------------------------------------------------------------

/// Copy rows between buffers that do not overlap. Bytes between rows are left alone.
[<UnmanagedCallersOnly(EntryPoint = "DxCopyRows")>]
let copyRows (target: int64) (targetPitch: int64) (source: int64) (sourcePitch: int64) (rowBytes: int64)
             (rows: int64) : unit =
    let mutable y = 0L
    while y < rows do
        let into = target + y * targetPitch
        let from = source + y * sourcePitch
        let mutable i = 0L
        while i + 8L <= rowBytes do
            ptrWrite64 (into + i) (ptrRead64 (from + i))
            i <- i + 8L
        while i < rowBytes do
            ptrWrite8 (into + i) (ptrRead8 (from + i))
            i <- i + 1L
        y <- y + 1L

let isDithered (s: int64) : bool = (field s TransferFilter &&& FilterDither) <> 0L

/// Convert the texels that both sides have, from the top left.
let convertTexels (s: int64) (columns: int64) (rows: int64) : unit =
    let sourceFormat = field s SourceFormat
    let targetFormat = field s TargetFormat
    let sourceBytes = surfaceUnit sourceFormat
    let targetBytes = surfaceUnit targetFormat
    let key = field s TransferKey
    let dithered = isDithered s
    let mutable y = 0L
    while y < rows do
        let from = field s SourceBits + y * field s SourcePitch
        let into = field s TargetBits + y * field s TargetPitch
        let mutable x = 0L
        while x < columns do
            storeColor targetFormat (into + x * targetBytes) (loadKeyed sourceFormat key (from + x * sourceBytes))
                (if dithered then ditherThreshold x y else -1L)
            x <- x + 1L
        y <- y + 1L

/// Make the texels right of `columns` and below `rows` transparent black.
let clearRest (s: int64) (columns: int64) (rows: int64) : unit =
    let format = field s TargetFormat
    let bytes = surfaceUnit format
    let width = field s TargetWidth
    let height = field s TargetHeight
    let mutable y = if columns < width then 0L else rows
    while y < height do
        let into = field s TargetBits + y * field s TargetPitch
        let mutable x = if y < rows then columns else 0L
        while x < width do
            storeColor format (into + x * bytes) 0L (-1L)
            x <- x + 1L
        y <- y + 1L

/// Copy, crop and pad.
let placeTexels (s: int64) : unit =
    let columns = smaller (field s SourceWidth) (field s TargetWidth)
    let rows = smaller (field s SourceHeight) (field s TargetHeight)
    let format = field s SourceFormat
    if format = field s TargetFormat && field s TransferKey = 0L then
        copyRows (field s TargetBits) (field s TargetPitch) (field s SourceBits) (field s SourcePitch)
            (columns * surfaceUnit format) rows
    else convertTexels s columns rows
    clearRest s columns rows

// --- halving -------------------------------------------------------------------------------------

/// The mean of four colors, rounded to nearest with ties up, two channels at a time
let meanColor (a: int64) (b: int64) (c: int64) (d: int64) : int64 =
    let mask = 0xFF00FFL
    let even = (a &&& mask) + (b &&& mask) + (c &&& mask) + (d &&& mask) + 0x20002L
    let odd =
        ((a >>> 8) &&& mask) + ((b >>> 8) &&& mask) + ((c >>> 8) &&& mask) + ((d >>> 8) &&& mask) + 0x20002L
    ((even >>> 2) &&& mask) ||| (((odd >>> 2) &&& mask) <<< 8)

/// The box filter for the usual mipmaps: each side is either halved or stays the same.
let halveTexels (s: int64) : unit =
    let sourceFormat = field s SourceFormat
    let targetFormat = field s TargetFormat
    let sourceBytes = surfaceUnit sourceFormat
    let targetBytes = surfaceUnit targetFormat
    let sourcePitch = field s SourcePitch
    let key = field s TransferKey
    let dithered = isDithered s
    let width = field s TargetWidth
    let height = field s TargetHeight
    // To the other column and row of a box, or 0 if there is none
    let right = if field s SourceWidth > width then sourceBytes else 0L
    let down = if field s SourceHeight > height then sourcePitch else 0L
    let mutable y = 0L
    while y < height do
        let from = field s SourceBits + y * (sourcePitch + down)
        let into = field s TargetBits + y * field s TargetPitch
        let mutable x = 0L
        while x < width do
            let at = from + x * (sourceBytes + right)
            let color =
                meanColor (loadKeyed sourceFormat key at) (loadKeyed sourceFormat key (at + right))
                    (loadKeyed sourceFormat key (at + down)) (loadKeyed sourceFormat key (at + down + right))
            storeColor targetFormat (into + x * targetBytes) color (if dithered then ditherThreshold x y else -1L)
            x <- x + 1L
        y <- y + 1L

// --- scaling ----------------------------------------------------------------------------------------

/// a / b rounded down, for b > 0. The estimate is within one of it as long as it is below 2^50.
let floorDivide (a: int64) (b: int64) : int64 =
    let mutable quotient = int64 (float a / float b)
    while quotient * b > a do
        quotient <- quotient - 1L
    while (quotient + 1L) * b <= a do
        quotient <- quotient + 1L
    quotient

/// For one axis: how far the tent around the center of a target texel reaches, in units of 1 / (2 * target)
/// source texels, or 0 for the box filter. LINEAR reaches the next texel's center. So does TRIANGLE, unless
/// it shrinks: then it reaches the next target texel's center.
let reachOf (mode: int64) (source: int64) (target: int64) : int64 =
    if mode = FilterBox then 0L
    elif mode = FilterTriangle then 2L * larger source target
    else 2L * target

/// The weight of source texel `i`, which may be outside of the image, in target texel `x`. It is
/// positive for a contiguous range only.
let weightOf (reach: int64) (source: int64) (target: int64) (x: int64) (i: int64) : int64 =
    if reach = 0L then
        // The common length, in units of 1 / target source texels
        smaller ((x + 1L) * source) ((i + 1L) * target) - larger (x * source) (i * target)
    else
        let distance = (2L * i + 1L) * target - (2L * x + 1L) * source
        reach - (if distance < 0L then 0L - distance else distance)

/// The first source texel with a positive weight
let firstOf (reach: int64) (source: int64) (target: int64) (x: int64) : int64 =
    if reach = 0L then floorDivide (x * source) target
    else floorDivide ((2L * x + 1L) * source - reach - target) (2L * target) + 1L

/// Wrap or mirror a position outside of the image. A tent never reaches further than one more image.
let insideOf (mirrored: bool) (size: int64) (i: int64) : int64 =
    if i < 0L then (if mirrored then -1L - i else i + size)
    elif i >= size then (if mirrored then 2L * size - 1L - i else i - size)
    else i

/// sum / total, rounded to nearest with ties up. It is exact while total is below 2^44, which only a
/// TRIANGLE that shrinks thousands of texels to a few exceeds.
let roundedMean (sum: float) (total: float) : int64 = int64 ((2.0 * sum + total) / (2.0 * total))

let weightedColor (s: int64) (mode: int64) (x: int64) (y: int64) : int64 =
    let format = field s SourceFormat
    let bytes = surfaceUnit format
    let key = field s TransferKey
    let filter = field s TransferFilter
    let mirrorU = (filter &&& FilterMirrorU) <> 0L
    let mirrorV = (filter &&& FilterMirrorV) <> 0L
    let width = field s SourceWidth
    let height = field s SourceHeight
    let columns = field s TargetWidth
    let rows = field s TargetHeight
    let reachU = reachOf mode width columns
    let reachV = reachOf mode height rows
    let first = firstOf reachU width columns x
    let mutable sumA = 0.0
    let mutable sumR = 0.0
    let mutable sumG = 0.0
    let mutable sumB = 0.0
    let mutable totalU = 0L
    let mutable totalV = 0L
    let mutable j = firstOf reachV height rows y
    let mutable weightV = weightOf reachV height rows y j
    while weightV > 0L do
        let row = field s SourceBits + insideOf mirrorV height j * field s SourcePitch
        // Below 2^42 each, and below 2^59 with weightV
        let mutable a = 0L
        let mutable r = 0L
        let mutable g = 0L
        let mutable b = 0L
        let mutable i = first
        let mutable weightU = weightOf reachU width columns x i
        totalU <- 0L
        while weightU > 0L do
            let color = loadKeyed format key (row + insideOf mirrorU width i * bytes)
            a <- a + weightU * (color >>> 24)
            r <- r + weightU * ((color >>> 16) &&& 255L)
            g <- g + weightU * ((color >>> 8) &&& 255L)
            b <- b + weightU * (color &&& 255L)
            totalU <- totalU + weightU
            i <- i + 1L
            weightU <- weightOf reachU width columns x i
        sumA <- sumA + float (weightV * a)
        sumR <- sumR + float (weightV * r)
        sumG <- sumG + float (weightV * g)
        sumB <- sumB + float (weightV * b)
        totalV <- totalV + weightV
        j <- j + 1L
        weightV <- weightOf reachV height rows y j
    let total = float totalU * float totalV
    packColor (roundedMean sumA total) (roundedMean sumR total) (roundedMean sumG total) (roundedMean sumB total)

/// The source texel at the center of a target texel
let nearestColor (s: int64) (x: int64) (y: int64) : int64 =
    let format = field s SourceFormat
    let i = floorDivide ((2L * x + 1L) * field s SourceWidth) (2L * field s TargetWidth)
    let j = floorDivide ((2L * y + 1L) * field s SourceHeight) (2L * field s TargetHeight)
    loadKeyed format (field s TransferKey) (field s SourceBits + j * field s SourcePitch + i * surfaceUnit format)

let scaleTexels (s: int64) (mode: int64) : unit =
    let format = field s TargetFormat
    let bytes = surfaceUnit format
    let width = field s TargetWidth
    let height = field s TargetHeight
    let dithered = isDithered s
    let mutable y = 0L
    while y < height do
        let into = field s TargetBits + y * field s TargetPitch
        let mutable x = 0L
        while x < width do
            let color = if mode = FilterPoint then nearestColor s x y else weightedColor s mode x y
            storeColor format (into + x * bytes) color (if dithered then ditherThreshold x y else -1L)
            x <- x + 1L
        y <- y + 1L

/// Whether `target` is `source` or half of it
let isHalved (source: int64) (target: int64) : bool = source = target || source = 2L * target

/// Fill the target from the source. Neither format is compressed, both are supported, and sizes are 1 to
/// 65536.
[<UnmanagedCallersOnly(EntryPoint = "DxTransfer")>]
let transfer (s: int64) : unit =
    let mode = field s TransferFilter &&& 0xFFFFL
    let sourceWidth = field s SourceWidth
    let sourceHeight = field s SourceHeight
    let width = field s TargetWidth
    let height = field s TargetHeight
    // Every filter keeps the texels if the size stays the same.
    if mode = FilterNone || (sourceWidth = width && sourceHeight = height) then placeTexels s
    elif mode = FilterBox && isHalved sourceWidth width && isHalved sourceHeight height then halveTexels s
    else scaleTexels s mode
