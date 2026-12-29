/// D3DX math, DDS and BMP validation, and mipmap filtering, without a heap.
///
/// d3dx9.c owns all storage and passes every address as int64. Vectors and matrices arrive as
/// doubles in buffers of its own, so outputs never overlap inputs. Texture layout and row copies
/// come from ../d3d9/Textures.fs.
module D3dx9

open System.Runtime.InteropServices
open Textures

// --- math --------------------------------------------------------------------

let at (address: int64) (index: int64) : float =
    System.BitConverter.Int64BitsToDouble (ptrRead64 (address + index * 8L))

let set (address: int64) (index: int64) (value: float) : unit =
    ptrWrite64 (address + index * 8L) (System.BitConverter.DoubleToInt64Bits value)

/// Round to the nearest binary32, ties to even. Rounding the double result of +, -, *, / or sqrt
/// on binary32 operands gives exactly what the binary32 operation does. The math below matches
/// Wine's bit for bit, so it rounds after every operation and keeps Wine's order of operations.
let round32 (value: float) : float =
    let bits = System.BitConverter.DoubleToInt64Bits value
    let magnitude = bits &&& 0x7FFFFFFFFFFFFFFFL
    let sign = bits ^^^ magnitude
    if magnitude >= 0x7FF0000000000000L then value // Infinity or NaN
    elif magnitude < 0x3810000000000000L then
        // Below 2^-126 the unit is 2^-149, which is also that of a double from 2^-97 to 2^-96.
        let scale = System.BitConverter.Int64BitsToDouble 0x39E0000000000000L
        let rounded = (System.BitConverter.Int64BitsToDouble magnitude + scale) - scale
        System.BitConverter.Int64BitsToDouble (sign ||| System.BitConverter.DoubleToInt64Bits rounded)
    else
        // Drop 29 bits. A carry out of the fraction correctly increments the exponent.
        let rounded = (magnitude + 0xFFFFFFFL + ((magnitude >>> 29) &&& 1L)) &&& -0x20000000L
        // 2^128 and up overflow.
        let finite = rounded < 0x47F0000000000000L
        System.BitConverter.Int64BitsToDouble (sign ||| (if finite then rounded else 0x7FF0000000000000L))

let mul32 (a: float) (b: float) : float = round32 (a * b)

/// Unlike 0.0 - value, this turns 0 into -0.
let negate (value: float) : float = value * -1.0

/// a[0] * b[0] + a[1] * b[stride] + a[2] * b[2 * stride]
let products (a: int64) (b: int64) (stride: int64) : float =
    let first = round32 (mul32 (at a 0L) (at b 0L) + mul32 (at a 1L) (at b stride))
    round32 (first + mul32 (at a 2L) (at b (2L * stride)))

let dot (a: int64) (b: int64) : float = products a b 1L

/// out <- a x b
let cross (out: int64) (a: int64) (b: int64) : unit =
    set out 0L (round32 (mul32 (at a 1L) (at b 2L) - mul32 (at a 2L) (at b 1L)))
    set out 1L (round32 (mul32 (at a 2L) (at b 0L) - mul32 (at a 0L) (at b 2L)))
    set out 2L (round32 (mul32 (at a 0L) (at b 1L) - mul32 (at a 1L) (at b 0L)))

let identity (m: int64) : unit =
    let mutable i = 0L
    while i < 16L do
        set m i (if i = 0L || i = 5L || i = 10L || i = 15L then 1.0 else 0.0)
        i <- i + 1L

/// Scale to unit length in place. If the length is zero, even by underflow, the result is all +0.
[<UnmanagedCallersOnly(EntryPoint = "DxNormalize")>]
let normalize (v: int64) : unit =
    let length = round32 (sqrt (dot v v))
    let mutable i = 0L
    while i < 3L do
        set v i (if length = 0.0 then 0.0 else round32 (at v i / length))
        i <- i + 1L

/// One column of (v, 1) * m
let transformed (v: int64) (m: int64) (column: int64) : float =
    round32 (products v (m + column * 8L) 4L + at m (column + 12L))

/// out <- (v, 1) * m, divided by w
[<UnmanagedCallersOnly(EntryPoint = "DxTransformCoord")>]
let transformCoord (out: int64) (v: int64) (m: int64) : unit =
    let w = transformed v m 3L
    let mutable column = 0L
    while column < 3L do
        set out column (round32 (transformed v m column / w))
        column <- column + 1L

[<UnmanagedCallersOnly(EntryPoint = "DxMultiply")>]
let multiply (out: int64) (a: int64) (b: int64) : unit =
    let mutable i = 0L
    while i < 16L do
        let row = a + (i &&& 12L) * 8L
        let column = b + (i &&& 3L) * 8L
        set out i (round32 (products row column 4L + mul32 (at row 3L) (at column 12L)))
        i <- i + 1L

/// `p` holds the sine and cosine of the angle.
[<UnmanagedCallersOnly(EntryPoint = "DxRotationX")>]
let rotationX (out: int64) (p: int64) : unit =
    let sine = round32 (at p 0L)
    let cosine = round32 (at p 1L)
    identity out
    set out 5L cosine
    set out 6L sine
    set out 9L (negate sine)
    set out 10L cosine

/// `p` holds the sine and cosine of half the vertical field of view, aspect ratio, near and far.
[<UnmanagedCallersOnly(EntryPoint = "DxPerspectiveFovLH")>]
let perspectiveFovLH (out: int64) (p: int64) : unit =
    let tangent = round32 (at p 0L / at p 1L)
    let near = at p 3L
    let far = at p 4L
    identity out
    set out 0L (round32 (1.0 / mul32 (at p 2L) tangent))
    set out 5L (round32 (1.0 / tangent))
    set out 10L (round32 (far / round32 (far - near)))
    set out 11L 1.0
    // Not the negated far - near: if both are equal, the divisor is +0 here as well.
    set out 14L (round32 (mul32 far near / round32 (near - far)))
    set out 15L 0.0

/// `p` holds the eye, target and up vectors, and then room for the x, y and z axes.
[<UnmanagedCallersOnly(EntryPoint = "DxLookAtLH")>]
let lookAtLH (out: int64) (p: int64) : unit =
    let x = p + 72L
    let y = p + 96L
    let z = p + 120L
    let mutable i = 0L
    while i < 3L do
        set z i (round32 (at p (i + 3L) - at p i))
        i <- i + 1L
    normalize z
    cross x (p + 48L) z
    // From x before it is normalized, as in Wine. This affects the last bits.
    cross y z x
    normalize x
    normalize y
    identity out
    i <- 0L
    while i < 3L do
        let axis = x + i * 24L
        set out i (at axis 0L)
        set out (i + 4L) (at axis 1L)
        set out (i + 8L) (at axis 2L)
        set out (i + 12L) (negate (dot axis p))
        i <- i + 1L

// --- struct Image (d3dx9.c asserts every offset) -------------------------------

/// D3DFORMAT of the file's texels: R8G8B8 for a BMP, otherwise a DDS
let [<Literal>] Format = 0L
let [<Literal>] Width = 8L
let [<Literal>] Height = 16L
/// Levels in the file
let [<Literal>] Levels = 24L
/// File offset of the first row of level 0, from the top
let [<Literal>] Offset = 32L
/// BMP only: bytes from one row to the next one down, negative if stored bottom-up
let [<Literal>] Pitch = 40L
/// What TexLayout writes
let [<Literal>] Layout = 48L

/// The side limit of ../d3d9/textures.c
let [<Literal>] MaxSide = 4096L

let validSize (width: int64) (height: int64) : bool =
    width > 0L && height > 0L && width <= MaxSide && height <= MaxSide

let halfSize (size: int64) : int64 = if size > 1L then size >>> 1 else 1L

let describe (image: int64) (format: int64) (width: int64) (height: int64) (levels: int64) (offset: int64)
             (pitch: int64) : unit =
    ptrWrite64 (image + Format) format
    ptrWrite64 (image + Width) width
    ptrWrite64 (image + Height) height
    ptrWrite64 (image + Levels) levels
    ptrWrite64 (image + Offset) offset
    ptrWrite64 (image + Pitch) pitch

// --- DDS -----------------------------------------------------------------------

let [<Literal>] DdsBytes = 128L

/// The format that a DDS_PIXELFORMAT describes, or 0 if it is unsupported.
let ddsFormat (pixel: int64) : int64 =
    let flags = read32 (pixel + 4L)
    // DDPF_ALPHA, PALETTEINDEXED8, YUV or LUMINANCE, or both DDPF_FOURCC and DDPF_RGB
    if (flags &&& 0x20222L) <> 0L || (flags &&& 0x44L) = 0x44L then 0L
    elif (flags &&& 4L) <> 0L then // DDPF_FOURCC
        let code = read32 (pixel + 8L)
        if blockMode code <> 0L then code else 0L
    // DDPF_RGB
    elif (flags &&& 0x40L) = 0L || read32 (pixel + 12L) <> 32L || read32 (pixel + 16L) <> 0xFF0000L ||
         read32 (pixel + 20L) <> 0xFF00L || read32 (pixel + 24L) <> 0xFFL then 0L
    elif (flags &&& 1L) = 0L then // DDPF_ALPHAPIXELS
        if read32 (pixel + 28L) = 0L then X8R8G8B8 else 0L
    elif read32 (pixel + 28L) = 0xFF000000L then A8R8G8B8
    else 0L

/// Bytes of a chain of levels, or -1 if it goes on after the 1x1 level.
let chainBytes (image: int64) (format: int64) (width: int64) (height: int64) (levels: int64) : int64 =
    let mutable w = width
    let mutable h = height
    let mutable level = 0L
    let mutable total = 0L
    while level < levels && total >= 0L do
        total <- total + texLayout format w h (image + Layout)
        level <- level + 1L
        if level < levels && w = 1L && h = 1L then total <- -1L
        w <- halfSize w
        h <- halfSize h
    total

/// Whether the pitch or linear size, if the header has one, is that of a tight level 0.
let validDdsSize (data: int64) (format: int64) (width: int64) (height: int64) (image: int64) : bool =
    let total = texLayout format width height (image + Layout)
    let given = read32 (data + 20L)
    let kind = read32 (data + 8L) &&& 0x80008L
    // DDSD_LINEARSIZE is for compressed formats, and DDSD_PITCH for the others.
    if kind = 0L then true
    elif blockMode format <> 0L then kind = 0x80000L && given = total
    else kind = 8L && given = ptrRead64 (image + Layout)

/// Levels in the file, or 0 if the count contradicts the flags or caps.
let ddsLevels (data: int64) : int64 =
    let count = read32 (data + 28L)
    // Without DDSD_MIPMAPCOUNT there is one level.
    if (read32 (data + 8L) &&& 0x20000L) = 0L then (if count <= 1L then 1L else 0L)
    // More than one needs DDSCAPS_COMPLEX and DDSCAPS_MIPMAP.
    elif count > 1L && (read32 (data + 108L) &&& 0x400008L) <> 0x400008L then 0L
    else count

let parseDds (data: int64) (size: int64) (image: int64) : int64 =
    // The size fields of DDS_HEADER and DDS_PIXELFORMAT
    if size < DdsBytes || read32 (data + 4L) <> 124L || read32 (data + 76L) <> 32L then 0L
    // DDSD_CAPS, HEIGHT, WIDTH and PIXELFORMAT without DDSD_DEPTH, and DDSCAPS_TEXTURE
    elif (read32 (data + 8L) &&& 0x801007L) <> 0x1007L || (read32 (data + 108L) &&& 0x1000L) = 0L then 0L
    // DDSCAPS2_CUBEMAP and its faces, and DDSCAPS2_VOLUME
    elif (read32 (data + 112L) &&& 0x20FE00L) <> 0L then 0L
    else
        let format = ddsFormat (data + 76L)
        let height = read32 (data + 12L)
        let width = read32 (data + 16L)
        let levels = ddsLevels data
        if format = 0L || levels = 0L || not (validSize width height) then 0L
        elif not (validDdsSize data format width height image) then 0L
        else
            let bytes = chainBytes image format width height levels
            if bytes < 0L || bytes > size - DdsBytes then 0L
            else
                describe image format width height levels DdsBytes 0L
                1L

// --- BMP -----------------------------------------------------------------------

/// BITMAPFILEHEADER and BITMAPINFOHEADER, or a later version of the latter. Only the actual size
/// bounds the texels: some files leave the headers out of bfSize.
let parseBmp (data: int64) (size: int64) (image: int64) : int64 =
    if size < 54L then 0L
    else
        let bits = read32 (data + 10L)
        let header = read32 (data + 14L)
        let width = signedRead32 (data + 18L)
        let signedHeight = signedRead32 (data + 22L)
        let height = if signedHeight < 0L then 0L - signedHeight else signedHeight
        // One plane of 24 bits, BI_RGB
        if header < 40L || bits < 14L + header || read32 (data + 26L) <> 0x180001L || read32 (data + 30L) <> 0L ||
           not (validSize width height) then 0L
        else
            let pitch = (width * 3L + 3L) &&& -4L
            if bits + pitch * height > size then 0L
            else
                if signedHeight < 0L then describe image R8G8B8 width height 1L bits pitch
                else describe image R8G8B8 width height 1L (bits + pitch * (height - 1L)) (0L - pitch)
                1L

/// Validate a whole file and describe it in `image`. 0 if it is malformed, truncated or
/// unsupported.
[<UnmanagedCallersOnly(EntryPoint = "DxParse")>]
let parse (data: int64) (size: int64) (image: int64) : int64 =
    if size < 4L then 0L
    elif read32 data = 0x20534444L then parseDds data size image // "DDS "
    elif (read32 data &&& 0xFFFFL) = 0x4D42L then parseBmp data size image // "BM"
    else 0L

// --- texels --------------------------------------------------------------------

/// Expand R8G8B8 to X8R8G8B8 with the unused byte set.
[<UnmanagedCallersOnly(EntryPoint = "DxExpand")>]
let expand (dst: int64) (dstPitch: int64) (src: int64) (srcPitch: int64) (width: int64) (height: int64) : unit =
    let mutable y = 0L
    while y < height do
        let target = dst + y * dstPitch
        let source = src + y * srcPitch
        let mutable x = 0L
        while x < width do
            ptrWrite32 (target + x * 4L) (int (loadTexel (source + x * 3L) 3L ||| Opaque))
            x <- x + 1L
        y <- y + 1L

/// The rounded mean of four texels, two channels at a time.
let mean (a: int64) (b: int64) (c: int64) (d: int64) : int64 =
    let mask = 0xFF00FFL
    let even = (a &&& mask) + (b &&& mask) + (c &&& mask) + (d &&& mask) + 0x20002L
    let odd = ((a >>> 8) &&& mask) + ((b >>> 8) &&& mask) + ((c >>> 8) &&& mask) + ((d >>> 8) &&& mask) + 0x20002L
    ((even >>> 2) &&& mask) ||| (((odd >>> 2) &&& mask) <<< 8)

/// Box filter a level of 32-bit texels, whose size this is, into the next one. The last column
/// or row of an odd size does not contribute, except that a size of one is kept.
[<UnmanagedCallersOnly(EntryPoint = "DxHalve")>]
let halve (dst: int64) (dstPitch: int64) (src: int64) (srcPitch: int64) (width: int64) (height: int64) : unit =
    let right = if width > 1L then 4L else 0L
    let down = if height > 1L then srcPitch else 0L
    let columns = halfSize width
    let rows = halfSize height
    let mutable y = 0L
    while y < rows do
        let target = dst + y * dstPitch
        let source = src + y * 2L * srcPitch
        let mutable x = 0L
        while x < columns do
            let p = source + x * 8L
            ptrWrite32 (target + x * 4L)
                (int (mean (read32 p) (read32 (p + right)) (read32 (p + down)) (read32 (p + down + right))))
            x <- x + 1L
        y <- y + 1L
