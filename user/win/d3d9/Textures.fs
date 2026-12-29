/// Direct3D 9 texture formats: storage layout, lock regions and conversion to RGBA8; copies,
/// scaling and fills of 32-bit surfaces.
///
/// Nothing here allocates or keeps state. Every C argument arrives as int64, as in D3d9.fs.
/// Converted texels are R, G, B, A bytes in memory. Channels that a format lacks read as one,
/// except that the color of A8 is black, as Direct3D 9 specifies.
module Textures

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let ptrRead8 (address: int64) : int = 0
[<CompilerIntrinsic("ptr_write8")>]
let ptrWrite8 (address: int64) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read16")>]
let ptrRead16 (address: int64) : int = 0
[<CompilerIntrinsic("ptr_read32")>]
let ptrRead32 (address: int64) : int = 0
[<CompilerIntrinsic("ptr_write32")>]
let ptrWrite32 (address: int64) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read64")>]
let ptrRead64 (address: int64) : int64 = 0L
[<CompilerIntrinsic("ptr_write64")>]
let ptrWrite64 (address: int64) (value: int64) : unit = ()

// --- D3DFORMAT ---------------------------------------------------------------

[<Literal>]
let R8G8B8 = 20L
[<Literal>]
let A8R8G8B8 = 21L
[<Literal>]
let X8R8G8B8 = 22L
[<Literal>]
let R5G6B5 = 23L
[<Literal>]
let X1R5G5B5 = 24L
[<Literal>]
let A1R5G5B5 = 25L
[<Literal>]
let A4R4G4B4 = 26L
[<Literal>]
let A8 = 28L
[<Literal>]
let X4R4G4B4 = 30L
[<Literal>]
let A2B10G10R10 = 31L
[<Literal>]
let A8B8G8R8 = 32L
[<Literal>]
let X8B8G8R8 = 33L
[<Literal>]
let G16R16 = 34L
[<Literal>]
let A2R10G10B10 = 35L
[<Literal>]
let L8 = 50L
[<Literal>]
let A8L8 = 51L
[<Literal>]
let A4L4 = 52L
[<Literal>]
let V8U8 = 60L
[<Literal>]
let Q8W8V8U8 = 63L
[<Literal>]
let V16U16 = 64L
[<Literal>]
let L16 = 81L
[<Literal>]
let Dxt1 = 0x31545844L
[<Literal>]
let Dxt3 = 0x33545844L
[<Literal>]
let Dxt5 = 0x35545844L

/// Larger sizes are refused, which also keeps every size computation far from overflow.
[<Literal>]
let MaxExtent = 65536L
[<Literal>]
let Opaque = 0xFF000000L

let read32 (address: int64) : int64 = int64 (ptrRead32 address) &&& 0xFFFFFFFFL
let signedRead32 (address: int64) : int64 = (read32 address <<< 32) >>> 32

/// The mode of BlockCompression.decode, or 0 if the format is not block compressed.
let blockMode (format: int64) : int64 =
    if format = Dxt1 then 1L
    elif format = Dxt3 then 2L
    elif format = Dxt5 then 3L
    else 0L

/// Bytes per texel, or per 4x4 block of a compressed format; 0 if unsupported.
let unitBytes (format: int64) : int64 =
    if format = A8R8G8B8 || format = X8R8G8B8 || format = A8B8G8R8 || format = X8B8G8R8 ||
       format = G16R16 || format = A2B10G10R10 || format = A2R10G10B10 ||
       format = Q8W8V8U8 || format = V16U16 then 4L
    elif format = Dxt1 then 8L
    elif format = Dxt3 || format = Dxt5 then 16L
    elif format = R5G6B5 || format = X1R5G5B5 || format = A1R5G5B5 || format = A4R4G4B4 ||
         format = X4R4G4B4 || format = A8L8 || format = L16 || format = V8U8 then 2L
    elif format = A8 || format = L8 || format = A4L4 then 1L
    elif format = R8G8B8 then 3L
    else 0L

let validExtent (width: int64) (height: int64) : bool =
    width > 0L && height > 0L && width <= MaxExtent && height <= MaxExtent

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="TexUnit")>]
let texUnit (format: int64) : int64 = unitBytes format

/// Write row pitch, storage rows (block rows if compressed) and total bytes to `desc`, and
/// return the total. If the format or size is unsupported, return 0 and write nothing.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="TexLayout")>]
let texLayout (format: int64) (width: int64) (height: int64) (desc: int64) : int64 =
    let size = unitBytes format
    if size = 0L || not (validExtent width height) then 0L
    else
        let blocks = blockMode format <> 0L
        let columns = if blocks then (width + 3L) >>> 2 else width
        let rows = if blocks then (height + 3L) >>> 2 else height
        let pitch = (columns * size + 3L) &&& -4L
        let total = pitch * rows
        ptrWrite64 desc pitch
        ptrWrite64 (desc + 8L) rows
        ptrWrite64 (desc + 16L) total
        total

/// Byte offset of a RECT in a mip level of this size, or -1 if it is empty, reversed, out of
/// bounds, or splits a block other than at the level's right or bottom edge.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="TexRegion")>]
let texRegion (format: int64) (width: int64) (height: int64) (pitch: int64) (rect: int64) : int64 =
    let size = unitBytes format
    if size = 0L || not (validExtent width height) then -1L
    elif rect = 0L then 0L
    else
        let left = signedRead32 rect
        let top = signedRead32 (rect + 4L)
        let right = signedRead32 (rect + 8L)
        let bottom = signedRead32 (rect + 12L)
        if left < 0L || top < 0L || left >= right || top >= bottom || right > width || bottom > height then -1L
        elif blockMode format = 0L then top * pitch + left * size
        elif (left &&& 3L) <> 0L || (top &&& 3L) <> 0L ||
             ((right &&& 3L) <> 0L && right <> width) ||
             ((bottom &&& 3L) <> 0L && bottom <> height) then -1L
        else (top >>> 2) * pitch + (left >>> 2) * size

// --- channels, rounded to nearest --------------------------------------------

let expand5 (value: int64) : int64 = ((value &&& 31L) * 255L + 15L) / 31L
let expand6 (value: int64) : int64 = ((value &&& 63L) * 255L + 31L) / 63L
let narrow10 (value: int64) : int64 = ((value &&& 1023L) * 255L + 511L) / 1023L
let narrow16 (value: int64) : int64 = ((value &&& 0xFFFFL) * 255L + 32767L) / 65535L

/// Signed channels map -1 .. 1 to 0 .. 255, and zero to 128. Both of the lowest two codes
/// mean -1.
let bias8 (value: int64) : int64 =
    let signed = (value <<< 56) >>> 56
    let clamped = if signed < -127L then -127L else signed
    ((clamped + 127L) * 255L + 127L) / 254L

let bias16 (value: int64) : int64 =
    let signed = (value <<< 48) >>> 48
    let clamped = if signed < -32767L then -32767L else signed
    ((clamped + 32767L) * 255L + 32767L) / 65534L

let pack (r: int64) (g: int64) (b: int64) (a: int64) : int64 =
    r ||| (g <<< 8) ||| (b <<< 16) ||| (a <<< 24)

let gray (l: int64) (a: int64) : int64 = pack l l l a

/// Exchange the first and third bytes, and keep the others.
let swapRedBlue (value: int64) : int64 =
    (value &&& 0xFF00FF00L) ||| ((value >>> 16) &&& 255L) ||| ((value &&& 255L) <<< 16)

/// Convert one texel, given as its little-endian value, to RGBA8.
let convertTexel (format: int64) (v: int64) : int64 =
    if format = A8R8G8B8 then swapRedBlue v
    elif format = X8R8G8B8 || format = R8G8B8 then swapRedBlue v ||| Opaque
    elif format = A8B8G8R8 then v
    elif format = X8B8G8R8 then v ||| Opaque
    elif format = R5G6B5 then pack (expand5 (v >>> 11)) (expand6 (v >>> 5)) (expand5 v) 255L
    elif format = X1R5G5B5 then pack (expand5 (v >>> 10)) (expand5 (v >>> 5)) (expand5 v) 255L
    elif format = A1R5G5B5 then
        pack (expand5 (v >>> 10)) (expand5 (v >>> 5)) (expand5 v) (((v >>> 15) &&& 1L) * 255L)
    elif format = A4R4G4B4 || format = X4R4G4B4 then
        let a = if format = X4R4G4B4 then 255L else ((v >>> 12) &&& 15L) * 17L
        pack (((v >>> 8) &&& 15L) * 17L) (((v >>> 4) &&& 15L) * 17L) ((v &&& 15L) * 17L) a
    elif format = A8 then v <<< 24
    elif format = L8 then gray v 255L
    elif format = L16 then gray (narrow16 v) 255L
    elif format = A8L8 then gray (v &&& 255L) ((v >>> 8) &&& 255L)
    elif format = A4L4 then gray ((v &&& 15L) * 17L) (((v >>> 4) &&& 15L) * 17L)
    elif format = G16R16 then pack (narrow16 v) (narrow16 (v >>> 16)) 255L 255L
    elif format = A2B10G10R10 then
        pack (narrow10 v) (narrow10 (v >>> 10)) (narrow10 (v >>> 20)) (((v >>> 30) &&& 3L) * 85L)
    elif format = A2R10G10B10 then
        pack (narrow10 (v >>> 20)) (narrow10 (v >>> 10)) (narrow10 v) (((v >>> 30) &&& 3L) * 85L)
    elif format = V8U8 then pack (bias8 v) (bias8 (v >>> 8)) 255L 255L
    elif format = V16U16 then pack (bias16 v) (bias16 (v >>> 16)) 255L 255L
    elif format = Q8W8V8U8 then pack (bias8 v) (bias8 (v >>> 8)) (bias8 (v >>> 16)) (bias8 (v >>> 24))
    else 0L

let loadTexel (address: int64) (size: int64) : int64 =
    if size = 4L then read32 address
    elif size = 2L then int64 (ptrRead16 address) &&& 0xFFFFL
    elif size = 1L then int64 (ptrRead8 address) &&& 255L
    else
        (int64 (ptrRead8 address) &&& 255L) |||
        ((int64 (ptrRead8 (address + 1L)) &&& 255L) <<< 8) |||
        ((int64 (ptrRead8 (address + 2L)) &&& 255L) <<< 16)

let convertRow (format: int64) (size: int64) (src: int64) (width: int64) (dst: int64) : unit =
    let mutable x = 0L
    while x < width do
        ptrWrite32 (dst + x * 4L) (int (convertTexel format (loadTexel (src + x * size) size)))
        x <- x + 1L

/// Convert texel row `line` (0 .. 3) of a row of blocks.
let convertBlockRow (mode: int64) (size: int64) (src: int64) (line: int64) (width: int64) (dst: int64) : unit =
    let mutable x = 0L
    while x < width do
        let block = src + (x >>> 2) * size
        let color = if mode = 1L then ptrRead64 block else ptrRead64 (block + 8L)
        let alpha = if mode = 1L then 0L else ptrRead64 block
        let finish = if x + 4L < width then x + 4L else width
        while x < finish do
            let texel = Rbt.Gpu.BlockCompression.decode mode color alpha (line * 4L + (x &&& 3L))
            ptrWrite32 (dst + x * 4L) (int texel)
            x <- x + 1L

/// Convert texel rows firstRow .. firstRow + rowCount - 1 of the mip level at `src` to tightly
/// packed RGBA8. Rows count texels in compressed formats too, and need not be block aligned.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="TexConvert")>]
let texConvert (format: int64) (src: int64) (pitch: int64) (width: int64) (firstRow: int64) (rowCount: int64)
               (dst: int64) : unit =
    let size = unitBytes format
    let mode = blockMode format
    if size <> 0L then
        let mutable i = 0L
        while i < rowCount do
            let row = firstRow + i
            let target = dst + i * width * 4L
            if mode = 0L then convertRow format size (src + row * pitch) width target
            else convertBlockRow mode size (src + (row >>> 2) * pitch) (row &&& 3L) width target
            i <- i + 1L

/// Copy rows between buffers that do not overlap. Bytes between rows are left alone.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="TexCopyRows")>]
let texCopyRows (dst: int64) (dstPitch: int64) (src: int64) (srcPitch: int64) (rowBytes: int64) (rows: int64) : unit =
    let mutable row = 0L
    while row < rows do
        let target = dst + row * dstPitch
        let source = src + row * srcPitch
        let mutable i = 0L
        while i + 8L <= rowBytes do
            ptrWrite64 (target + i) (ptrRead64 (source + i))
            i <- i + 8L
        while i < rowBytes do
            ptrWrite8 (target + i) (ptrRead8 (source + i))
            i <- i + 1L
        row <- row + 1L

// --- 32-bit surfaces ----------------------------------------------------------

/// Position of the center of target pixel `i` on a source axis, in units of 1 / (2 * target)
/// of a source pixel.
let stretchCenter (i: int64) (source: int64) : int64 = (2L * i + 1L) * source

/// a / b rounded down, for a >= 0 and b > 0, without an integer division that could throw. Exact
/// because surface coordinates stay far below 2^50, so rounding cannot reach the next integer.
let floorDivide (a: int64) (b: int64) : int64 = int64 (float a / float b)

/// remainder / unit in 256ths, rounded to nearest; `unit` is even.
let stretchWeight (remainder: int64) (unit: int64) : int64 =
    floorDivide (remainder * 256L + (unit >>> 1)) unit

/// Interpolate one byte of four pixels. The weights are of the right and lower ones, of 256.
let bilinearByte (shift: int) (a: int64) (b: int64) (c: int64) (d: int64) (right: int64) (lower: int64) : int64 =
    let upperRow = ((a >>> shift) &&& 255L) * (256L - right) + ((b >>> shift) &&& 255L) * right
    let lowerRow = ((c >>> shift) &&& 255L) * (256L - right) + ((d >>> shift) &&& 255L) * right
    ((upperRow * (256L - lower) + lowerRow * lower + 32768L) >>> 16) <<< shift

/// Scale 32-bit pixels, sampling at pixel centers and clamping to the source rectangle. `linear`
/// selects bilinear filtering over the nearest pixel. `fill` is a mask of bits to set. The
/// buffers may only overlap if they are the same, with equal sizes and pitches.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="TexStretch")>]
let texStretch (dst: int64) (dstPitch: int64) (dstWidth: int64) (dstHeight: int64)
               (src: int64) (srcPitch: int64) (srcWidth: int64) (srcHeight: int64)
               (linear: int64) (fill: int64) : unit =
    let unitX = 2L * dstWidth
    let unitY = 2L * dstHeight
    let same = dstWidth = srcWidth && dstHeight = srcHeight
    let mutable y = 0L
    while y < dstHeight do
        let target = dst + y * dstPitch
        let centerY = stretchCenter y srcHeight
        if same || linear = 0L then
            let row = src + floorDivide centerY unitY * srcPitch
            let mutable x = 0L
            while x < dstWidth do
                let column = if same then x else floorDivide (stretchCenter x srcWidth) unitX
                ptrWrite32 (target + x * 4L) (int (read32 (row + column * 4L) ||| fill))
                x <- x + 1L
        else
            // Interpolation is between centers, which lie half a pixel in.
            let fromY = if centerY > dstHeight then centerY - dstHeight else 0L
            let top = floorDivide fromY unitY
            let lower = stretchWeight (fromY - top * unitY) unitY
            let upperRow = src + top * srcPitch
            let lowerRow = if top + 1L < srcHeight then upperRow + srcPitch else upperRow
            let mutable x = 0L
            while x < dstWidth do
                let centerX = stretchCenter x srcWidth
                let fromX = if centerX > dstWidth then centerX - dstWidth else 0L
                let left = floorDivide fromX unitX
                let weight = stretchWeight (fromX - left * unitX) unitX
                let next = if left + 1L < srcWidth then left + 1L else left
                let a = read32 (upperRow + left * 4L)
                let b = read32 (upperRow + next * 4L)
                let c = read32 (lowerRow + left * 4L)
                let d = read32 (lowerRow + next * 4L)
                let value =
                    bilinearByte 0 a b c d weight lower ||| bilinearByte 8 a b c d weight lower |||
                    bilinearByte 16 a b c d weight lower ||| bilinearByte 24 a b c d weight lower
                ptrWrite32 (target + x * 4L) (int (value ||| fill))
                x <- x + 1L
        y <- y + 1L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="TexFill")>]
let texFill (dst: int64) (pitch: int64) (width: int64) (height: int64) (value: int64) : unit =
    let mutable y = 0L
    while y < height do
        let mutable x = 0L
        while x < width do
            ptrWrite32 (dst + y * pitch + x * 4L) (int value)
            x <- x + 1L
        y <- y + 1L
