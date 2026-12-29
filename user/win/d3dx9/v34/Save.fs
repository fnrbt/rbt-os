/// Image files for d3dx9_34.dll, without a heap or state.
///
/// save.c locks the surface, checks the rectangle and the format, and passes a struct Image. The output is
/// zeroed and has the size that saveSize returned, so that padding, reserved fields and the filter bytes of
/// PNG need not be written. For DDS, only the 128 bytes of the header are zeroed.
module Save

open System.Runtime.InteropServices
open D3dx934
open Disassembly
open Surfaces

// --- struct Image, all int64 (save.c asserts the layout) ------------------------------------------
// It starts with the five fields of a struct Side: SourceBits to SourceHeight in Surfaces.fs. The bits are
// those of the whole surface, though, and the size is that of the rectangle.

[<Literal>]
let ImageLeft = 5L
[<Literal>]
let ImageTop = 6L
[<Literal>]
let ImageOut = 7L
/// Room for 256 int32, for the CRC of PNG
[<Literal>]
let ImageTable = 8L
[<Literal>]
let ImageKind = 9L

// D3DXIMAGE_FILEFORMAT (save.c asserts the values)
[<Literal>]
let KindBmp = 0L
[<Literal>]
let KindPng = 3L
[<Literal>]
let KindDib = 6L
[<Literal>]
let KindHdr = 7L
[<Literal>]
let KindPfm = 8L

// --- formats, besides those of the other files (save.c asserts the values) --------------------------

[<Literal>]
let R3G3B2 = 27L
[<Literal>]
let A8R3G3B2 = 29L
[<Literal>]
let A2B10G10R10 = 31L
[<Literal>]
let G16R16 = 34L
[<Literal>]
let A2R10G10B10 = 35L
[<Literal>]
let A16B16G16R16 = 36L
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
let Q16W16V16U16 = 110L
[<Literal>]
let A16B16G16R16F = 113L
[<Literal>]
let Dxt2 = 0x32545844L
[<Literal>]
let Dxt4 = 0x34545844L

/// 1 as a binary32
[<Literal>]
let One = 0x3F800000L

let isFloat (format: int64) : bool = format >= R16F && format <= A32B32G32R32F

/// Signed formats, which are only stored as DDS
let isSigned (format: int64) : bool =
    format = V8U8 || format = Q8W8V8U8 || format = V16U16 || format = Q16W16V16U16

/// Unsigned formats with channels of more than 8 bits, and all with floats
let isWide (format: int64) : bool =
    isFloat format || format = A2B10G10R10 || format = A2R10G10B10 || format = G16R16 ||
    format = A16B16G16R16 || format = L16

/// Bytes per texel, or per 4x4 block, of a format that DDS files can have here; otherwise 0
[<UnmanagedCallersOnly(EntryPoint = "DxSaveUnit")>]
let saveUnit (format: int64) : int64 =
    let known = surfaceUnit format
    if known <> 0L then known
    elif format = Dxt2 || format = Dxt4 then 16L
    elif isFloat format then texelBytes format
    elif format = A16B16G16R16 || format = Q16W16V16U16 then 8L
    elif format = A2B10G10R10 || format = A2R10G10B10 || format = G16R16 || format = Q8W8V8U8 ||
         format = V16U16 then 4L
    elif format = A8R3G3B2 || format = A8L8 || format = L16 || format = V8U8 then 2L
    elif format = R3G3B2 || format = L8 || format = A4L4 then 1L
    else 0L

/// Whether the texels of a format that saveUnit accepts can be converted for the other files. Colors of
/// DXT2 and DXT4 are premultiplied, which straight alpha is not.
[<UnmanagedCallersOnly(EntryPoint = "DxSaveConverts")>]
let saveConverts (format: int64) : int64 =
    if isSigned format || format = Dxt2 || format = Dxt4 then 0L else 1L

let hasAlpha (format: int64) : bool =
    format = A8R8G8B8 || format = A8B8G8R8 || format = A1R5G5B5 || format = A4R4G4B4 || format = A8 ||
    format = A8R3G3B2 || format = A8L8 || format = A4L4 || format = A2B10G10R10 || format = A2R10G10B10 ||
    format = A16B16G16R16 || format = A16B16G16R16F || format = A32B32G32R32F || isBlock format

// --- loading texels -----------------------------------------------------------------------------------

let readWord (address: int64) : int64 = int64 (ptrRead16 address) &&& 0xFFFFL

/// Convert the 16-bit format of `toHalf` to the bits of a binary32, which is exact.
let halfToSingle (half: int64) : int64 =
    let sign = (half &&& 0x8000L) <<< 16
    let magnitude = half &&& 0x7FFFL
    if magnitude = 0L then sign
    elif magnitude >= 0x400L then sign ||| ((magnitude <<< 13) + 0x38000000L)
    else
        let mutable significand = magnitude
        let mutable exponent = 113L
        while significand < 0x400L do
            significand <- significand <<< 1
            exponent <- exponent - 1L
        sign ||| (exponent <<< 23) ||| ((significand &&& 0x3FFL) <<< 13)

/// The bits of the binary32 nearest to value / most, for 0 <= value <= most <= 65535
let unormToSingle (value: int64) (most: int64) : int64 =
    if value = 0L then 0L
    elif value = most then One
    else
        // Scale the quotient to 2^23 .. 2^24.
        let mutable shift = 23L
        while (value <<< int shift) < (most <<< 23) do
            shift <- shift + 1L
        let significand = floorDivide ((value <<< int (shift + 1L)) + most) (2L * most)
        // The implicit bit increments the exponent.
        ((149L - shift) <<< 23) + significand

/// Channel 0 to 3, which is red, green, blue or alpha, of a wide format, as a binary32. As for Direct3D's
/// samplers, missing ones are 1.
let wideChannel (format: int64) (at: int64) (channel: int64) : int64 =
    if format >= R32F && format <= A32B32G32R32F then
        if channel < (1L <<< int (format - R32F)) then read32 (at + channel * 4L) else One
    elif isFloat format then
        if channel < (1L <<< int (format - R16F)) then halfToSingle (readWord (at + channel * 2L)) else One
    elif format = A16B16G16R16 || (format = G16R16 && channel < 2L) then
        unormToSingle (readWord (at + channel * 2L)) 65535L
    elif format = L16 && channel < 3L then unormToSingle (readWord at) 65535L
    elif format = G16R16 || format = L16 then One
    elif channel = 3L then unormToSingle (read32 at >>> 30) 3L
    else
        let shift = if format = A2B10G10R10 then channel * 10L else 20L - channel * 10L
        unormToSingle ((read32 at >>> int shift) &&& 1023L) 1023L

let widenThree (code: int64) : int64 = ((code &&& 7L) * 255L + 3L) / 7L

let lowColor (alpha: int64) (texel: int64) : int64 =
    packColor alpha (widenThree (texel >>> 5)) (widenThree (texel >>> 2)) ((texel &&& 3L) * 85L)

/// Like loadColor, with more formats
let loadNarrow (format: int64) (at: int64) : int64 =
    if format = L8 then packColor 255L (readByte at) (readByte at) (readByte at)
    elif format = A8L8 then packColor (readByte (at + 1L)) (readByte at) (readByte at) (readByte at)
    elif format = A4L4 then
        let light = widen (readByte at) 4L
        packColor (widen (readByte at >>> 4) 4L) light light light
    elif format = R3G3B2 then lowColor 255L (readByte at)
    elif format = A8R3G3B2 then lowColor (readByte (at + 1L)) (readByte at)
    else loadColor format at

/// (a * (parts - part) + b * part) / parts for each color channel, rounded to nearest. `parts` is 2 or 3.
let blendChannel (a: int64) (b: int64) (part: int64) (parts: int64) (shift: int64) : int64 =
    let first = (a >>> int shift) &&& 255L
    let second = (b >>> int shift) &&& 255L
    if parts = 2L then (first + second + 1L) / 2L else (first * (3L - part) + second * part + 1L) / 3L

let blend (a: int64) (b: int64) (part: int64) (parts: int64) : int64 =
    packColor 255L (blendChannel a b part parts 16L) (blendChannel a b part parts 8L) (blendChannel a b part parts 0L)

/// Texel `index`, by rows, of the 8 bytes for color in a block. Only DXT1 has a mode with three colors.
let blockColor (at: int64) (index: int64) (threeColors: bool) : int64 =
    let a = readWord at
    let b = readWord (at + 2L)
    let code = (read32 (at + 4L) >>> int (index * 2L)) &&& 3L
    if code = 0L then loadColor R5G6B5 at
    elif code = 1L then loadColor R5G6B5 (at + 2L)
    elif a > b || not threeColors then
        blend (loadColor R5G6B5 at) (loadColor R5G6B5 (at + 2L)) (code - 1L) 3L
    elif code = 2L then blend (loadColor R5G6B5 at) (loadColor R5G6B5 (at + 2L)) 1L 2L
    else 0L

/// Texel `index` of the 8 bytes for alpha in a DXT5 block
let blockAlpha (at: int64) (index: int64) : int64 =
    let a = readByte at
    let b = readByte (at + 1L)
    let code = (ptrRead64 at >>> int (16L + index * 3L)) &&& 7L
    if code = 0L then a
    elif code = 1L then b
    elif a > b then ((8L - code) * a + (code - 1L) * b + 3L) / 7L
    elif code = 6L then 0L
    elif code = 7L then 255L
    else ((6L - code) * a + (code - 1L) * b + 2L) / 5L

let loadBlock (format: int64) (at: int64) (index: int64) : int64 =
    if format = Dxt1 then blockColor at index true
    else
        let alpha =
            if format = Dxt3 then widen (readByte (at + (index >>> 1)) >>> int ((index &&& 1L) * 4L)) 4L
            else blockAlpha at index
        (blockColor (at + 8L) index false &&& 0xFFFFFFL) ||| (alpha <<< 24)

/// The address of a row of the surface, or of its blocks. Here and in rowColor, positions are those in the
/// whole surface.
let rowAddress (s: int64) (y: int64) : int64 =
    let shift = if isBlock (field s SourceFormat) then 2 else 0
    field s SourceBits + (y >>> shift) * field s SourcePitch

/// A texel as A8R8G8B8, given the rowAddress of `y` and the saveUnit of the format. Wide channels are
/// clamped to 0 .. 1.
let rowColor (format: int64) (unitBytes: int64) (row: int64) (x: int64) (y: int64) : int64 =
    if isBlock format then
        loadBlock format (row + (x >>> 2) * unitBytes) (((y &&& 3L) <<< 2) ||| (x &&& 3L))
    else
        let at = row + x * unitBytes
        if isWide format then
            packColor (toUnorm (wideChannel format at 3L) 255L) (toUnorm (wideChannel format at 0L) 255L)
                (toUnorm (wideChannel format at 1L) 255L) (toUnorm (wideChannel format at 2L) 255L)
        else loadNarrow format at

/// A texel of the rectangle as A8R8G8B8
let texelColor (s: int64) (x: int64) (y: int64) : int64 =
    let format = field s SourceFormat
    let top = field s ImageTop + y
    rowColor format (saveUnit format) (rowAddress s top) (field s ImageLeft + x) top

/// Red, green or blue of an A8R8G8B8 color as a binary32
let colorSingle (color: int64) (channel: int64) : int64 =
    unormToSingle ((color >>> int (16L - channel * 8L)) &&& 255L) 255L

// --- text ---------------------------------------------------------------------------------------------

/// Write the `count` characters in `text`, from the lowest byte up, and return the address after them.
let putText (at: int64) (text: int64) (count: int64) : int64 =
    let mutable i = 0L
    while i < count do
        ptrWrite8 (at + i) (int ((text >>> int (i * 8L)) &&& 255L))
        i <- i + 1L
    at + count

let decimalLength (value: int64) : int64 =
    let mutable rest = value / 10L
    let mutable count = 1L
    while rest > 0L do
        rest <- rest / 10L
        count <- count + 1L
    count

let putDecimal (at: int64) (value: int64) : int64 =
    let count = decimalLength value
    let mutable rest = value
    let mutable i = count
    while i > 0L do
        i <- i - 1L
        ptrWrite8 (at + i) (int (48L + rest % 10L))
        rest <- rest / 10L
    at + count

// --- sizes ----------------------------------------------------------------------------------------------

/// The most bytes in a stored block of deflate
[<Literal>]
let StoredBytes = 65535L
/// What each of them adds to a PNG: an IDAT chunk's length, type and CRC, and the block's header
[<Literal>]
let StoredExtra = 17L
/// The signature, IHDR, and an IDAT chunk with the header of zlib
[<Literal>]
let PngStart = 47L

/// As in Wine 9, R5G6B5 gets an opaque alpha channel.
let pngChannels (format: int64) : int64 = if hasAlpha format || format = R5G6B5 then 4L else 3L

/// Bytes per texel of BMP and DIB
let bmpUnit (format: int64) : int64 =
    if hasAlpha format || format = X8R8G8B8 then 4L elif format = R5G6B5 then 2L else 3L

/// The bytes before the texels: BITMAPV4HEADER with alpha, or else BITMAPINFOHEADER, which three masks follow
/// for R5G6B5
let dibHeader (format: int64) : int64 = if hasAlpha format then 108L elif format = R5G6B5 then 52L else 40L

/// Rows of BMP are padded to 4 bytes.
let bmpPitch (width: int64) (unitBytes: int64) : int64 = (width * unitBytes + 3L) &&& (0L - 4L)

/// The bytes that a PNG compresses: each row has a filter byte.
let pngRaw (width: int64) (height: int64) (channels: int64) : int64 = height * (1L + width * channels)
let pngBlocks (raw: int64) : int64 = (raw + StoredBytes - 1L) / StoredBytes

/// The size of a file, or 0 if the image is too large for its header. Sides are 1 to 65536.
[<UnmanagedCallersOnly(EntryPoint = "DxSaveSize")>]
let saveSize (kind: int64) (format: int64) (width: int64) (height: int64) : int64 =
    let digits = decimalLength width + decimalLength height
    if kind = KindBmp || kind = KindDib then
        let texels = bmpPitch width (bmpUnit format) * height
        let size = (if kind = KindBmp then 14L else 0L) + dibHeader format + texels
        if size > 0xFFFFFFFFL then 0L else size
    elif kind = KindPng then
        let raw = pngRaw width height (pngChannels format)
        PngStart + raw + pngBlocks raw * StoredExtra + 28L // with the checksum's IDAT, and IEND
    elif kind = KindPfm then 10L + digits + width * height * 12L
    elif kind = KindHdr then 43L + digits + width * height * 4L
    else 0L

// --- BMP and DIB ------------------------------------------------------------------------------------------
// https://learn.microsoft.com/en-us/windows/win32/api/wingdi/ns-wingdi-bitmapv4header

/// Whether BMP stores the texels as they are, including the unused byte of X8R8G8B8
let isBmpFormat (format: int64) : bool =
    format = A8R8G8B8 || format = X8R8G8B8 || format = R8G8B8 || format = R5G6B5

/// Copy the rows from the bottom up.
let copyUpward (s: int64) (into: int64) (pitch: int64) : unit =
    let unitBytes = bmpUnit (field s SourceFormat)
    let height = field s SourceHeight
    let last = rowAddress s (field s ImageTop + height - 1L) + field s ImageLeft * unitBytes
    copyRows into pitch last (0L - field s SourcePitch) (field s SourceWidth * unitBytes) height

/// Convert to rows of blue, green, red and maybe alpha, from the bottom up.
let putRows(s: int64) (into: int64) (pitch: int64) (channels: int64) : unit =
    let format = field s SourceFormat
    let unitBytes = saveUnit format
    let left = field s ImageLeft
    let top = field s ImageTop
    let width = field s SourceWidth
    let height = field s SourceHeight
    let mutable y = 0L
    while y < height do
        let row = rowAddress s (top + y)
        let mutable at = into + (height - 1L - y) * pitch
        let mutable x = 0L
        while x < width do
            let color = rowColor format unitBytes row (left + x) (top + y)
            if channels = 4L then ptrWrite32 at (int color)
            else
                ptrWrite16 at (int (color &&& 0xFFFFL))
                ptrWrite8 (at + 2L) (int ((color >>> 16) &&& 255L))
            at <- at + channels
            x <- x + 1L
        y <- y + 1L

/// The header and the rows. BI_RGB would reserve the byte of alpha, so that needs masks.
let putDib (s: int64) (at: int64) : unit =
    let width = field s SourceWidth
    let height = field s SourceHeight
    let format = field s SourceFormat
    let alpha = hasAlpha format
    let unitBytes = bmpUnit format
    let pitch = bmpPitch width unitBytes
    let texels = at + dibHeader format
    ptrWrite32 at (if alpha then 108 else 40)
    ptrWrite32 (at + 4L) (int width)
    ptrWrite32 (at + 8L) (int height)
    ptrWrite16 (at + 12L) 1
    ptrWrite16 (at + 14L) (int (unitBytes * 8L))
    ptrWrite32 (at + 20L) (int (pitch * height))
    if format = R5G6B5 then
        ptrWrite32 (at + 16L) 3 // BI_BITFIELDS
        ptrWrite32 (at + 40L) 0xF800
        ptrWrite32 (at + 44L) 0x7E0
        ptrWrite32 (at + 48L) 0x1F
    elif alpha then
        ptrWrite32 (at + 16L) 3 // BI_BITFIELDS
        ptrWrite32 (at + 40L) 0xFF0000
        ptrWrite32 (at + 44L) 0xFF00
        ptrWrite32 (at + 48L) 0xFF
        ptrWrite32 (at + 52L) (int 0xFF000000L)
        ptrWrite32 (at + 56L) 0x73524742 // LCS_sRGB, which ignores the endpoints and gamma
    if isBmpFormat format then copyUpward s texels pitch else putRows s texels pitch unitBytes

let putBmp (s: int64) (at: int64) : unit =
    let format = field s SourceFormat
    ptrWrite16 at 0x4D42
    ptrWrite32 (at + 2L) (int (saveSize KindBmp format (field s SourceWidth) (field s SourceHeight)))
    ptrWrite32 (at + 10L) (int (14L + dibHeader format))
    putDib s (at + 14L)

// --- PFM and HDR ------------------------------------------------------------------------------------------

/// Little-endian binary32, from the bottom up
let putPfm (s: int64) (start: int64) : unit =
    let format = field s SourceFormat
    let unitBytes = saveUnit format
    let wide = isWide format
    let left = field s ImageLeft
    let top = field s ImageTop
    let width = field s SourceWidth
    let height = field s SourceHeight
    let across = putText (putDecimal (putText start 0x0A4650L 3L) width) 0x20L 1L // PF
    let mutable at = putText (putDecimal across height) 0x0A302E312D0AL 6L // -1.0 on a line of its own
    let mutable y = height - 1L
    while y >= 0L do
        let row = rowAddress s (top + y)
        let mutable x = 0L
        while x < width do
            let texel = row + (left + x) * unitBytes // Only for wide formats, which have no blocks
            let color = if wide then 0L else rowColor format unitBytes row (left + x) (top + y)
            let mutable channel = 0L
            while channel < 3L do
                ptrWrite32 at (int (if wide then wideChannel format texel channel else colorSingle color channel))
                at <- at + 4L
                channel <- channel + 1L
            x <- x + 1L
        y <- y - 1L

/// RGBE has no negative values, and nothing from 2^127 on. NaN becomes 0.
let limitSingle (bits: int64) : int64 =
    if bits > 0x7F800000L then 0L
    elif bits > 0x7EFFFFFFL then 0x7EFFFFFFL
    else bits

/// The mantissa of a channel, given the biased exponent of the largest one
let rgbeMantissa (bits: int64) (exponent: int64) : int =
    let shift = exponent - (bits >>> 23) + 16L
    if shift > 24L then 0 else int (((bits &&& 0x7FFFFFL) ||| 0x800000L) >>> int shift)

let putRgbe (at: int64) (r: int64) (g: int64) (b: int64) : unit =
    let exponent = larger r (larger g b) >>> 23
    // Below 2^-95 everything is 0. The bytes already are.
    if exponent >= 32L then
        ptrWrite8 at (rgbeMantissa r exponent)
        ptrWrite8 (at + 1L) (rgbeMantissa g exponent)
        ptrWrite8 (at + 2L) (rgbeMantissa b exponent)
        ptrWrite8 (at + 3L) (int (exponent + 2L))

/// Radiance with flat pixels. The largest mantissa is at least 128, so that none looks like a run.
let putHdr (s: int64) (start: int64) : unit =
    let format = field s SourceFormat
    let unitBytes = saveUnit format
    let wide = isWide format
    let left = field s ImageLeft
    let top = field s ImageTop
    let width = field s SourceWidth
    let height = field s SourceHeight
    let signed = putText (putText start 0x4E41494441523F23L 8L) 0x0A4543L 3L // #?RADIANCE
    let half = putText (putText signed 0x333D54414D524F46L 8L) 0x6C725F7469622D32L 8L // FORMAT=32-bit_rl
    let upward = putText (putText half 0x0A0A656267725F65L 8L) 0x20592DL 3L // e_rgbe, an empty line, -Y
    let across = putText (putDecimal upward height) 0x20582B20L 4L // +X
    let mutable at = putText (putDecimal across width) 0x0AL 1L
    let mutable y = 0L
    while y < height do
        let row = rowAddress s (top + y)
        let mutable x = 0L
        while x < width do
            if wide then
                let texel = row + (left + x) * unitBytes
                putRgbe at (limitSingle (wideChannel format texel 0L)) (limitSingle (wideChannel format texel 1L))
                    (limitSingle (wideChannel format texel 2L))
            else
                let color = rowColor format unitBytes row (left + x) (top + y)
                putRgbe at (colorSingle color 0L) (colorSingle color 1L) (colorSingle color 2L)
            at <- at + 4L
            x <- x + 1L
        y <- y + 1L

// --- PNG ----------------------------------------------------------------------------------------------------

let putBig32 (at: int64) (value: int64) : unit =
    ptrWrite8 at (int ((value >>> 24) &&& 255L))
    ptrWrite8 (at + 1L) (int ((value >>> 16) &&& 255L))
    ptrWrite8 (at + 2L) (int ((value >>> 8) &&& 255L))
    ptrWrite8 (at + 3L) (int (value &&& 255L))

let fillCrcTable (table: int64) : unit =
    let mutable n = 0L
    while n < 256L do
        let mutable crc = n
        let mutable bit = 0L
        while bit < 8L do
            crc <- if (crc &&& 1L) <> 0L then (crc >>> 1) ^^^ 0xEDB88320L else crc >>> 1
            bit <- bit + 1L
        ptrWrite32 (table + n * 4L) (int crc)
        n <- n + 1L

/// Complete a chunk around the `length` bytes of data at `at` + 8, and return the address after it.
let sealChunk (table: int64) (at: int64) (kind: int64) (length: int64) : int64 =
    putBig32 at length
    ptrWrite32 (at + 4L) (int kind)
    let finish = at + 8L + length
    let mutable crc = 0xFFFFFFFFL
    let mutable from = at + 4L
    while from < finish do
        crc <- read32 (table + ((crc ^^^ readByte from) &&& 255L) * 4L) ^^^ (crc >>> 8)
        from <- from + 1L
    putBig32 finish (crc ^^^ 0xFFFFFFFFL)
    finish + 4L

/// Where byte `index` of the uncompressed data is stored, relative to the file
let storedOffset (index: int64) : int64 = PngStart + 13L + index + index / StoredBytes * StoredExtra

/// The uncompressed data, except for the filter bytes, which are 0
let putStored (s: int64) (out: int64) (channels: int64) : unit =
    let format = field s SourceFormat
    let unitBytes = saveUnit format
    let left = field s ImageLeft
    let top = field s ImageTop
    let width = field s SourceWidth
    let height = field s SourceHeight
    let mutable index = 0L
    let mutable y = 0L
    while y < height do
        let row = rowAddress s (top + y)
        index <- index + 1L
        let mutable x = 0L
        while x < width do
            let color = swapEnds (rowColor format unitBytes row (left + x) (top + y))
            let mutable channel = 0L
            while channel < channels do
                ptrWrite8 (out + storedOffset index) (int ((color >>> int (channel * 8L)) &&& 255L))
                index <- index + 1L
                channel <- channel + 1L
            x <- x + 1L
        y <- y + 1L

/// 8 bits per channel, with straight alpha if pngChannels is 4
let putPng (s: int64) (out: int64) : unit =
    let idat = 0x54414449L
    let table = field s ImageTable
    let channels = pngChannels (field s SourceFormat)
    let raw = pngRaw (field s SourceWidth) (field s SourceHeight) channels
    fillCrcTable table
    ptrWrite64 out 0x0A1A0A0D474E5089L
    putBig32 (out + 16L) (field s SourceWidth)
    putBig32 (out + 20L) (field s SourceHeight)
    ptrWrite8 (out + 24L) 8
    ptrWrite8 (out + 25L) (if channels = 4L then 6 else 2)
    let header = sealChunk table (out + 8L) 0x52444849L 13L // IHDR
    ptrWrite16 (header + 8L) 0x0178
    let mutable at = sealChunk table header idat 2L
    putStored s out channels
    // Adler-32. Within a block, the sums stay below 2^41.
    let mutable low = 1L
    let mutable high = 0L
    let mutable left = raw
    while left > 0L do
        let count = smaller left StoredBytes
        ptrWrite8 (at + 8L) (if left = count then 1 else 0)
        ptrWrite16 (at + 9L) (int count)
        ptrWrite16 (at + 11L) (int (count ^^^ 0xFFFFL))
        let data = at + 13L
        let mutable i = 0L
        while i < count do
            low <- low + readByte (data + i)
            high <- high + low
            i <- i + 1L
        low <- low % 65521L
        high <- high % 65521L
        at <- sealChunk table at idat (count + 5L)
        left <- left - count
    putBig32 (at + 8L) ((high <<< 16) ||| low)
    let last = sealChunk table at idat 4L
    sealChunk table last 0x444E4549L 0L |> ignore // IEND

/// Write a file other than DDS, whose size saveSize has returned.
[<UnmanagedCallersOnly(EntryPoint = "DxSaveImage")>]
let saveImage (s: int64) : unit =
    let kind = field s ImageKind
    let out = field s ImageOut
    if kind = KindBmp then putBmp s out
    elif kind = KindDib then putDib s out
    elif kind = KindPng then putPng s out
    elif kind = KindPfm then putPfm s out
    else putHdr s out

// --- DDS -------------------------------------------------------------------------------------------------------
// https://learn.microsoft.com/en-us/windows/win32/direct3ddds/dx-graphics-dds-pguide

/// The flags and masks of a DDS_PIXELFORMAT
let putMasks (at: int64) (flags: int64) (r: int64) (g: int64) (b: int64) (a: int64) : unit =
    ptrWrite32 (at + 4L) (int flags)
    ptrWrite32 (at + 16L) (int r)
    ptrWrite32 (at + 20L) (int g)
    ptrWrite32 (at + 24L) (int b)
    ptrWrite32 (at + 28L) (int a)

/// Formats without masks have the D3DFORMAT as their FourCC. The masks of the 10-bit formats are the
/// documented ones, not exchanged as some versions of D3DX have them.
let putPixelFormat (at: int64) (format: int64) : unit =
    ptrWrite32 at 32
    if isBlock format || isFloat format || format = A16B16G16R16 || format = Q16W16V16U16 then
        ptrWrite32 (at + 4L) 4
        ptrWrite32 (at + 8L) (int format)
    else
        ptrWrite32 (at + 12L) (int (saveUnit format * 8L))
        if format = A8R8G8B8 then putMasks at 0x41L 0xFF0000L 0xFF00L 0xFFL 0xFF000000L
        elif format = X8R8G8B8 || format = R8G8B8 then putMasks at 0x40L 0xFF0000L 0xFF00L 0xFFL 0L
        elif format = A8B8G8R8 then putMasks at 0x41L 0xFFL 0xFF00L 0xFF0000L 0xFF000000L
        elif format = X8B8G8R8 then putMasks at 0x40L 0xFFL 0xFF00L 0xFF0000L 0L
        elif format = R5G6B5 then putMasks at 0x40L 0xF800L 0x7E0L 0x1FL 0L
        elif format = X1R5G5B5 then putMasks at 0x40L 0x7C00L 0x3E0L 0x1FL 0L
        elif format = A1R5G5B5 then putMasks at 0x41L 0x7C00L 0x3E0L 0x1FL 0x8000L
        elif format = A4R4G4B4 then putMasks at 0x41L 0xF00L 0xF0L 0xFL 0xF000L
        elif format = X4R4G4B4 then putMasks at 0x40L 0xF00L 0xF0L 0xFL 0L
        elif format = R3G3B2 then putMasks at 0x40L 0xE0L 0x1CL 3L 0L
        elif format = A8R3G3B2 then putMasks at 0x41L 0xE0L 0x1CL 3L 0xFF00L
        elif format = A2B10G10R10 then putMasks at 0x41L 0x3FFL 0xFFC00L 0x3FF00000L 0xC0000000L
        elif format = A2R10G10B10 then putMasks at 0x41L 0x3FF00000L 0xFFC00L 0x3FFL 0xC0000000L
        elif format = G16R16 then putMasks at 0x40L 0xFFFFL 0xFFFF0000L 0L 0L
        elif format = A8 then putMasks at 2L 0L 0L 0L 0xFFL
        elif format = L8 then putMasks at 0x20000L 0xFFL 0L 0L 0L
        elif format = L16 then putMasks at 0x20000L 0xFFFFL 0L 0L 0L
        elif format = A8L8 then putMasks at 0x20001L 0xFFL 0L 0L 0xFF00L
        elif format = A4L4 then putMasks at 0x20001L 0xFL 0L 0L 0xF0L
        elif format = V8U8 then putMasks at 0x80000L 0xFFL 0xFF00L 0L 0L
        elif format = V16U16 then putMasks at 0x80000L 0xFFFFL 0xFFFF0000L 0L 0L
        else putMasks at 0x80000L 0xFFL 0xFF00L 0xFF0000L 0xFF000000L // Q8W8V8U8

/// Write the 128 bytes before the texels. `depth` is 0 without one, or -1 for a cube texture.
[<UnmanagedCallersOnly(EntryPoint = "DxSaveDdsHeader")>]
let saveDdsHeader (out: int64) (format: int64) (width: int64) (height: int64) (depth: int64) (levels: int64) : unit =
    let block = isBlock format
    let volume = depth > 0L
    let cube = depth < 0L
    // The linear size is that of the whole first level.
    let extent =
        if block then ((width + 3L) >>> 2) * ((height + 3L) >>> 2) * saveUnit format * (if volume then depth else 1L)
        else width * saveUnit format
    // CAPS, HEIGHT, WIDTH and PIXELFORMAT, then LINEARSIZE or PITCH, MIPMAPCOUNT and DEPTH
    let flags =
        0x1007L ||| (if block then 0x80000L else 8L) ||| (if levels > 1L then 0x20000L else 0L) |||
        (if volume then 0x800000L else 0L)
    // TEXTURE, then MIPMAP and COMPLEX
    let caps =
        0x1000L ||| (if levels > 1L then 0x400000L else 0L) ||| (if levels > 1L || volume || cube then 8L else 0L)
    ptrWrite32 out 0x20534444
    ptrWrite32 (out + 4L) 124
    ptrWrite32 (out + 8L) (int flags)
    ptrWrite32 (out + 12L) (int height)
    ptrWrite32 (out + 16L) (int width)
    ptrWrite32 (out + 20L) (int extent)
    ptrWrite32 (out + 24L) (int (if volume then depth else 0L))
    ptrWrite32 (out + 28L) (int levels)
    putPixelFormat (out + 76L) format
    ptrWrite32 (out + 108L) (int caps)
    // CUBEMAP with all faces, or VOLUME
    ptrWrite32 (out + 112L) (if cube then 0xFE00 elif volume then 0x200000 else 0)
