/// Pure-F# Windows Imaging Component (`windowscodecs.dll`) for RBT-OS `rbt_nt.dll`.
///
/// Architectural guarantees:
/// 1. 100% pure F# compiled directly by pinned `rbtc` into `rbt_nt.dll` (zero C shims).
/// 2. Backed directly by `Rbt.Image` decoders (PNG/APNG, BMP, JPEG, GIF, ICO) and pure-F#
///    PNG/BMP encoders (+ `Rbt.Image` JPEG encoder).
/// 3. ALL large pixel & stream buffers live OFF-HEAP in `VirtualAlloc` memory (`OffHeapBuffer`),
///    never on the moving F# GC heap, and are deterministically freed via `VirtualFree` when
///    COM `Release()` reaches 0. `IWICBitmapLock::GetDataPointer` returns a stable raw pointer.
/// 4. Capability-gated filesystem access: `CreateDecoderFromFilename` and
///    `IWICStream::InitializeFromFilename` default-deny with `E_ACCESSDENIED` unless the path
///    was explicitly granted (e.g. by Powerbox).
module Rbt.Nt.Wic

open System
open System.Runtime.InteropServices
open Rbt.Image
open Rbt.Image.Codecs
open Rbt.Image.Formats
open Rbt.Nt.NativeMem

// ---- WIC HRESULTs -----------------------------------------------------------

let [<Literal>] WINCODEC_ERR_WRONGSTATE = -2003292412                   // 0x88982F04
let [<Literal>] WINCODEC_ERR_VALUEOUTOFRANGE = -2003292411              // 0x88982F05
let [<Literal>] WINCODEC_ERR_UNKNOWNIMAGEFORMAT = -2003292409           // 0x88982F07
let [<Literal>] WINCODEC_ERR_NOTINITIALIZED = -2003292404               // 0x88982F0C
let [<Literal>] WINCODEC_ERR_ALREADYLOCKED = -2003292403                // 0x88982F0D
let [<Literal>] WINCODEC_ERR_PALETTEUNAVAILABLE = -2003292347           // 0x88982F45
let [<Literal>] WINCODEC_ERR_SOURCERECTDOESNOTMATCHDIMENSIONS = -2003292343 // 0x88982F49
let [<Literal>] WINCODEC_ERR_COMPONENTNOTFOUND = -2003292336            // 0x88982F50
let [<Literal>] WINCODEC_ERR_IMAGESIZEOUTOFRANGE = -2003292335          // 0x88982F51
let [<Literal>] WINCODEC_ERR_BADIMAGE = -2003292320                     // 0x88982F60
let [<Literal>] WINCODEC_ERR_BADHEADER = -2003292319                    // 0x88982F61
let [<Literal>] WINCODEC_ERR_FRAMEMISSING = -2003292318                 // 0x88982F62
let [<Literal>] WINCODEC_ERR_BADSTREAMDATA = -2003292304                // 0x88982F70
let [<Literal>] WINCODEC_ERR_STREAMWRITE = -2003292303                  // 0x88982F71
let [<Literal>] WINCODEC_ERR_STREAMREAD = -2003292302                   // 0x88982F72
let [<Literal>] WINCODEC_ERR_UNSUPPORTEDPIXELFORMAT = -2003292288       // 0x88982F80
let [<Literal>] WINCODEC_ERR_UNSUPPORTEDOPERATION = -2003292287         // 0x88982F81
let [<Literal>] WINCODEC_ERR_INSUFFICIENTBUFFER = -2003292276           // 0x88982F8C

let [<Literal>] DefaultDpi96Bits = 0x4058000000000000L // IEEE-754 double 96.0

// ---- WIC CLSIDs, IIDs, Container & Pixel Format GUIDs -----------------------

let CLSID_WICImagingFactory  = makeGuid 0xcacaf262u 0x9370us 0x4615us 0xa1uy 0x3buy 0x9fuy 0x55uy 0x39uy 0xdauy 0x4cuy 0x0auy
let CLSID_WICImagingFactory2 = makeGuid 0x317d06e8u 0x5f24us 0x433dus 0xbduy 0xf7uy 0x79uy 0xceuy 0x68uy 0xd8uy 0xabuy 0xc2uy

let IID_IWICImagingFactory   = makeGuid 0xec5ec8a9u 0xc395us 0x4314us 0x9cuy 0x77uy 0x54uy 0xd7uy 0xa9uy 0x35uy 0xffuy 0x70uy
let IID_IWICImagingFactory2  = makeGuid 0x7b816b45u 0x1996us 0x4476us 0xb1uy 0x32uy 0xdeuy 0x9euy 0x24uy 0x7cuy 0x8auy 0xf0uy
let IID_IWICBitmapDecoder    = makeGuid 0x9edde9e7u 0x8deeus 0x47eaus 0x99uy 0xdfuy 0xe6uy 0xfauy 0xf2uy 0xeduy 0x44uy 0xbfuy
let IID_IWICBitmapFrameDecode= makeGuid 0x3b16811bu 0x6a43us 0x4ec9us 0xa8uy 0x13uy 0x3duy 0x93uy 0x0cuy 0x13uy 0xb9uy 0x40uy
let IID_IWICBitmapSource     = makeGuid 0x00000120u 0xa8f2us 0x4877us 0xbauy 0x0auy 0xfduy 0x2buy 0x66uy 0x45uy 0xfbuy 0x94uy
let IID_IWICFormatConverter  = makeGuid 0x00000301u 0xa8f2us 0x4877us 0xbauy 0x0auy 0xfduy 0x2buy 0x66uy 0x45uy 0xfbuy 0x94uy
let IID_IWICBitmap           = makeGuid 0x00000121u 0xa8f2us 0x4877us 0xbauy 0x0auy 0xfduy 0x2buy 0x66uy 0x45uy 0xfbuy 0x94uy
let IID_IWICBitmapLock       = makeGuid 0x00000123u 0xa8f2us 0x4877us 0xbauy 0x0auy 0xfduy 0x2buy 0x66uy 0x45uy 0xfbuy 0x94uy
let IID_IWICStream           = makeGuid 0x135ff860u 0x22b7us 0x4ddfus 0xb0uy 0xf6uy 0x21uy 0x8fuy 0x4fuy 0x29uy 0x9auy 0x43uy
let IID_IWICBitmapEncoder    = makeGuid 0x00000103u 0xa8f2us 0x4877us 0xbauy 0x0auy 0xfduy 0x2buy 0x66uy 0x45uy 0xfbuy 0x94uy
let IID_IWICBitmapFrameEncode= makeGuid 0x00000105u 0xa8f2us 0x4877us 0xbauy 0x0auy 0xfduy 0x2buy 0x66uy 0x45uy 0xfbuy 0x94uy

let GUID_ContainerFormatPng  = makeGuid 0x1b7cfaf4u 0x713fus 0x473cus 0xbbuy 0xcduy 0x61uy 0x37uy 0x42uy 0x5fuy 0xaeuy 0xafuy
let GUID_ContainerFormatBmp  = makeGuid 0x0af1d87eu 0xfcfeus 0x4188us 0xbduy 0xebuy 0xa7uy 0x90uy 0x64uy 0x71uy 0xcbuy 0xe3uy
let GUID_ContainerFormatJpeg = makeGuid 0x19e4a5aau 0x5662us 0x4fc5us 0xa0uy 0xc0uy 0x17uy 0x58uy 0x02uy 0x8euy 0x10uy 0x57uy
let GUID_ContainerFormatGif  = makeGuid 0x1f8a5601u 0x7d4dus 0x4cbdus 0x9cuy 0x82uy 0x1buy 0xc8uy 0xd4uy 0xeeuy 0xb9uy 0xa5uy
let GUID_ContainerFormatIco  = makeGuid 0xa3a860c4u 0x338fus 0x4c17us 0x91uy 0x9auy 0xfbuy 0xa4uy 0xb5uy 0x62uy 0x8fuy 0x21uy

let GUID_WICPixelFormat32bppBGRA  = makeGuid 0x6fddc324u 0x4e03us 0x4bfeus 0xb1uy 0x85uy 0x3duy 0x77uy 0x76uy 0x8duy 0xc9uy 0x0fuy
let GUID_WICPixelFormat32bppPBGRA = makeGuid 0x6fddc324u 0x4e03us 0x4bfeus 0xb1uy 0x85uy 0x3duy 0x77uy 0x76uy 0x8duy 0xc9uy 0x10uy
let GUID_WICPixelFormat32bppRGBA  = makeGuid 0xf5c7ad2du 0x6a8dus 0x43ddus 0xa7uy 0xa8uy 0xa2uy 0x99uy 0x35uy 0x26uy 0x1auy 0xe9uy
let GUID_WICPixelFormat32bppPRGBA = makeGuid 0x3cc4a650u 0xa527us 0x4d37us 0xa9uy 0x16uy 0x31uy 0x42uy 0xc7uy 0xebuy 0xeduy 0xbauy
let GUID_WICPixelFormat32bppBGR   = makeGuid 0x6fddc324u 0x4e03us 0x4bfeus 0xb1uy 0x85uy 0x3duy 0x77uy 0x76uy 0x8duy 0xc9uy 0x0euy
let GUID_WICPixelFormat24bppRGB   = makeGuid 0x6fddc324u 0x4e03us 0x4bfeus 0xb1uy 0x85uy 0x3duy 0x77uy 0x76uy 0x8duy 0xc9uy 0x0duy
let GUID_WICPixelFormat24bppBGR   = makeGuid 0x6fddc324u 0x4e03us 0x4bfeus 0xb1uy 0x85uy 0x3duy 0x77uy 0x76uy 0x8duy 0xc9uy 0x0cuy
let GUID_WICPixelFormat8bppGray   = makeGuid 0x6fddc324u 0x4e03us 0x4bfeus 0xb1uy 0x85uy 0x3duy 0x77uy 0x76uy 0x8duy 0xc9uy 0x08uy

// ---- Pixel format enum & conversions ----------------------------------------

type WicPixelFormat =
    | Bgra32
    | Pbgra32
    | Rgba32
    | Prgba32
    | Bgr32
    | Rgb24
    | Bgr24
    | Gray8

let bytesPerPixel (fmt: WicPixelFormat) : int =
    match fmt with
    | Bgra32 | Pbgra32 | Rgba32 | Prgba32 | Bgr32 -> 4
    | Rgb24 | Bgr24 -> 3
    | Gray8 -> 1

let pixelFormatToGuid (fmt: WicPixelFormat) : int64 * int64 =
    match fmt with
    | Bgra32  -> GUID_WICPixelFormat32bppBGRA
    | Pbgra32 -> GUID_WICPixelFormat32bppPBGRA
    | Rgba32  -> GUID_WICPixelFormat32bppRGBA
    | Prgba32 -> GUID_WICPixelFormat32bppPRGBA
    | Bgr32   -> GUID_WICPixelFormat32bppBGR
    | Rgb24   -> GUID_WICPixelFormat24bppRGB
    | Bgr24   -> GUID_WICPixelFormat24bppBGR
    | Gray8   -> GUID_WICPixelFormat8bppGray

let tryGuidToPixelFormat (addr: int64) : WicPixelFormat option =
    if guidEquals addr GUID_WICPixelFormat32bppBGRA then Some Bgra32
    elif guidEquals addr GUID_WICPixelFormat32bppPBGRA then Some Pbgra32
    elif guidEquals addr GUID_WICPixelFormat32bppRGBA then Some Rgba32
    elif guidEquals addr GUID_WICPixelFormat32bppPRGBA then Some Prgba32
    elif guidEquals addr GUID_WICPixelFormat32bppBGR then Some Bgr32
    elif guidEquals addr GUID_WICPixelFormat24bppRGB then Some Rgb24
    elif guidEquals addr GUID_WICPixelFormat24bppBGR then Some Bgr24
    elif guidEquals addr GUID_WICPixelFormat8bppGray then Some Gray8
    else None

let inline private premulChan (c: int) (a: int) : int =
    (c * a + 127) / 255

let inline private unpremulChan (c: int) (a: int) : int =
    if a = 0 then 0
    elif a = 255 then c
    else
        let v = (c * 255 + (a >>> 1)) / a
        if v > 255 then 255 else v

/// Read one pixel at `srcAddr` as straight (r, g, b, a) in 0..255.
let readPixelAsStraightRgba (srcAddr: int64) (fmt: WicPixelFormat) : struct (int * int * int * int) =
    match fmt with
    | Bgra32 ->
        let b = readU8 srcAddr
        let g = readU8 (srcAddr + 1L)
        let r = readU8 (srcAddr + 2L)
        let a = readU8 (srcAddr + 3L)
        struct (r, g, b, a)
    | Pbgra32 ->
        let b = readU8 srcAddr
        let g = readU8 (srcAddr + 1L)
        let r = readU8 (srcAddr + 2L)
        let a = readU8 (srcAddr + 3L)
        struct (unpremulChan r a, unpremulChan g a, unpremulChan b a, a)
    | Rgba32 ->
        let r = readU8 srcAddr
        let g = readU8 (srcAddr + 1L)
        let b = readU8 (srcAddr + 2L)
        let a = readU8 (srcAddr + 3L)
        struct (r, g, b, a)
    | Prgba32 ->
        let r = readU8 srcAddr
        let g = readU8 (srcAddr + 1L)
        let b = readU8 (srcAddr + 2L)
        let a = readU8 (srcAddr + 3L)
        struct (unpremulChan r a, unpremulChan g a, unpremulChan b a, a)
    | Bgr32 ->
        let b = readU8 srcAddr
        let g = readU8 (srcAddr + 1L)
        let r = readU8 (srcAddr + 2L)
        struct (r, g, b, 255)
    | Rgb24 ->
        let r = readU8 srcAddr
        let g = readU8 (srcAddr + 1L)
        let b = readU8 (srcAddr + 2L)
        struct (r, g, b, 255)
    | Bgr24 ->
        let b = readU8 srcAddr
        let g = readU8 (srcAddr + 1L)
        let r = readU8 (srcAddr + 2L)
        struct (r, g, b, 255)
    | Gray8 ->
        let y = readU8 srcAddr
        struct (y, y, y, 255)

/// Write straight (r, g, b, a) to `dstAddr` in `dstFmt`.
let writeStraightRgbaAs (dstAddr: int64) (dstFmt: WicPixelFormat) (r: int) (g: int) (b: int) (a: int) : unit =
    match dstFmt with
    | Bgra32 ->
        write8 dstAddr b
        write8 (dstAddr + 1L) g
        write8 (dstAddr + 2L) r
        write8 (dstAddr + 3L) a
    | Pbgra32 ->
        write8 dstAddr (premulChan b a)
        write8 (dstAddr + 1L) (premulChan g a)
        write8 (dstAddr + 2L) (premulChan r a)
        write8 (dstAddr + 3L) a
    | Rgba32 ->
        write8 dstAddr r
        write8 (dstAddr + 1L) g
        write8 (dstAddr + 2L) b
        write8 (dstAddr + 3L) a
    | Prgba32 ->
        write8 dstAddr (premulChan r a)
        write8 (dstAddr + 1L) (premulChan g a)
        write8 (dstAddr + 2L) (premulChan b a)
        write8 (dstAddr + 3L) a
    | Bgr32 ->
        write8 dstAddr b
        write8 (dstAddr + 1L) g
        write8 (dstAddr + 2L) r
        write8 (dstAddr + 3L) 255
    | Rgb24 ->
        write8 dstAddr r
        write8 (dstAddr + 1L) g
        write8 (dstAddr + 2L) b
    | Bgr24 ->
        write8 dstAddr b
        write8 (dstAddr + 1L) g
        write8 (dstAddr + 2L) r
    | Gray8 ->
        let gray = (77 * r + 150 * g + 29 * b + 128) >>> 8
        write8 dstAddr gray

/// Convert a rectangle of pixels directly from raw off-heap `srcPtr` to raw `dstPtr`.
/// Allocates zero heap arrays.
let convertRectRaw (srcPtr: int64) (srcStride: int) (srcFmt: WicPixelFormat)
                   (dstPtr: int64) (dstStride: int) (dstFmt: WicPixelFormat)
                   (x: int) (y: int) (w: int) (h: int) : unit =
    let srcBpp = bytesPerPixel srcFmt
    let dstBpp = bytesPerPixel dstFmt
    if srcFmt = dstFmt then
        let rowBytes = int64 w * int64 srcBpp
        for row in 0 .. h - 1 do
            let sRow = srcPtr + int64 (y + row) * int64 srcStride + int64 x * int64 srcBpp
            let dRow = dstPtr + int64 row * int64 dstStride
            copyMem dRow sRow rowBytes
    else
        for row in 0 .. h - 1 do
            let sRow = srcPtr + int64 (y + row) * int64 srcStride + int64 x * int64 srcBpp
            let dRow = dstPtr + int64 row * int64 dstStride
            for col in 0 .. w - 1 do
                let struct (r, g, b, a) = readPixelAsStraightRgba (sRow + int64 col * int64 srcBpp) srcFmt
                writeStraightRgbaAs (dRow + int64 col * int64 dstBpp) dstFmt r g b a

// ---- Pure-F# PNG & BMP Encoders (off-heap output, zero large GC arrays) -----

let private crc32Table : uint32[] =
    let t = Array.zeroCreate<uint32> 256
    for n in 0 .. 255 do
        let mutable c = uint32 n
        for _ in 0 .. 7 do
            if (c &&& 1u) <> 0u then c <- 0xEDB88320u ^^^ (c >>> 1)
            else c <- c >>> 1
        t.[n] <- c
    t

let private crc32OffHeap (ptr: int64) (len: int64) : uint32 =
    let mutable c = 0xFFFFFFFFu
    let mutable i = 0L
    while i < len do
        let b = uint32 (readU8 (ptr + i))
        c <- crc32Table.[int ((c ^^^ b) &&& 0xFFu)] ^^^ (c >>> 8)
        i <- i + 1L
    c ^^^ 0xFFFFFFFFu

let private writeBE32 (ptr: int64) (v: uint32) : unit =
    write8 ptr (int ((v >>> 24) &&& 0xFFu))
    write8 (ptr + 1L) (int ((v >>> 16) &&& 0xFFu))
    write8 (ptr + 2L) (int ((v >>> 8) &&& 0xFFu))
    write8 (ptr + 3L) (int (v &&& 0xFFu))

let private writeLE16 (ptr: int64) (v: int) : unit =
    write8 ptr (v &&& 0xFF)
    write8 (ptr + 1L) ((v >>> 8) &&& 0xFF)

let private writeLE32 (ptr: int64) (v: int) : unit =
    write8 ptr (v &&& 0xFF)
    write8 (ptr + 1L) ((v >>> 8) &&& 0xFF)
    write8 (ptr + 2L) ((v >>> 16) &&& 0xFF)
    write8 (ptr + 3L) ((v >>> 24) &&& 0xFF)

/// Encode off-heap pixels directly into a compliant RFC 2083 PNG in a new OffHeapBuffer.
/// Uses uncompressed deflate stored blocks (chunked at 65535 bytes) with exact Adler-32 & CRC-32.
let encodePngToOffHeap (srcPtr: int64) (srcStride: int) (width: int) (height: int) (fmt: WicPixelFormat) : OffHeapBuffer =
    if width <= 0 || height <= 0 || srcPtr = 0L then emptyOffHeap ()
    else
        let colorType, outBpp =
            match fmt with
            | Gray8 -> 0, 1
            | Rgb24 | Bgr24 | Bgr32 -> 2, 3
            | Bgra32 | Pbgra32 | Rgba32 | Prgba32 -> 6, 4
        let rawRowBytes = 1L + int64 width * int64 outBpp
        let rawTotal = rawRowBytes * int64 height
        let rawBuf = allocOffHeap rawTotal
        if rawBuf.Ptr = 0L then emptyOffHeap ()
        else
            // Build filtered scanlines (filter 0 = None) off-heap and compute Adler-32.
            let srcBpp = bytesPerPixel fmt
            let mutable s1 = 1u
            let mutable s2 = 0u
            let mutable dstOff = 0L
            let inline addAdler (b: int) =
                s1 <- (s1 + uint32 b) % 65521u
                s2 <- (s2 + s1) % 65521u
            for y in 0 .. height - 1 do
                write8 (rawBuf.Ptr + dstOff) 0
                addAdler 0
                dstOff <- dstOff + 1L
                let sRow = srcPtr + int64 y * int64 srcStride
                for x in 0 .. width - 1 do
                    let struct (r, g, b, a) = readPixelAsStraightRgba (sRow + int64 x * int64 srcBpp) fmt
                    if outBpp = 1 then
                        let gray = (77 * r + 150 * g + 29 * b + 128) >>> 8
                        write8 (rawBuf.Ptr + dstOff) gray
                        addAdler gray
                        dstOff <- dstOff + 1L
                    elif outBpp = 3 then
                        write8 (rawBuf.Ptr + dstOff) r; addAdler r
                        write8 (rawBuf.Ptr + dstOff + 1L) g; addAdler g
                        write8 (rawBuf.Ptr + dstOff + 2L) b; addAdler b
                        dstOff <- dstOff + 3L
                    else
                        write8 (rawBuf.Ptr + dstOff) r; addAdler r
                        write8 (rawBuf.Ptr + dstOff + 1L) g; addAdler g
                        write8 (rawBuf.Ptr + dstOff + 2L) b; addAdler b
                        write8 (rawBuf.Ptr + dstOff + 3L) a; addAdler a
                        dstOff <- dstOff + 4L
            let adler = (s2 <<< 16) ||| s1
            let maxBlock = 65535L
            let numBlocks = if rawTotal = 0L then 1L else (rawTotal + maxBlock - 1L) / maxBlock
            let zlibLen = 2L + numBlocks * 5L + rawTotal + 4L
            // Total PNG size: 8 (sig) + 25 (IHDR) + (12 + zlibLen) (IDAT) + 12 (IEND)
            let totalLen = 8L + 25L + 12L + zlibLen + 12L
            let outBuf = allocOffHeap totalLen
            if outBuf.Ptr = 0L then
                freeOffHeap rawBuf
                emptyOffHeap ()
            else
                let p = outBuf.Ptr
                // PNG signature
                write8 (p + 0L) 0x89; write8 (p + 1L) 0x50; write8 (p + 2L) 0x4E; write8 (p + 3L) 0x47
                write8 (p + 4L) 0x0D; write8 (p + 5L) 0x0A; write8 (p + 6L) 0x1A; write8 (p + 7L) 0x0A
                // IHDR chunk at offset 8
                let ihdr = p + 8L
                writeBE32 ihdr 13u
                write8 (ihdr + 4L) 0x49; write8 (ihdr + 5L) 0x48; write8 (ihdr + 6L) 0x44; write8 (ihdr + 7L) 0x52
                writeBE32 (ihdr + 8L) (uint32 width)
                writeBE32 (ihdr + 12L) (uint32 height)
                write8 (ihdr + 16L) 8          // bit depth
                write8 (ihdr + 17L) colorType  // color type
                write8 (ihdr + 18L) 0          // compression
                write8 (ihdr + 19L) 0          // filter
                write8 (ihdr + 20L) 0          // interlace
                writeBE32 (ihdr + 21L) (crc32OffHeap (ihdr + 4L) 17L)
                // IDAT chunk at offset 33
                let idat = p + 33L
                writeBE32 idat (uint32 zlibLen)
                write8 (idat + 4L) 0x49; write8 (idat + 5L) 0x44; write8 (idat + 6L) 0x41; write8 (idat + 7L) 0x54
                let mutable pos = idat + 8L
                write8 pos 0x78; write8 (pos + 1L) 0x01 // zlib CMF/FLG (no compression, check bits valid)
                pos <- pos + 2L
                let mutable rem = rawTotal
                let mutable srcPos = 0L
                while rem > 0L do
                    let blk = if rem > maxBlock then maxBlock else rem
                    let isFinal = if rem <= maxBlock then 1 else 0
                    write8 pos isFinal
                    let len16 = int blk
                    let nlen16 = (~~~len16) &&& 0xFFFF
                    writeLE16 (pos + 1L) len16
                    writeLE16 (pos + 3L) nlen16
                    pos <- pos + 5L
                    copyMem pos (rawBuf.Ptr + srcPos) blk
                    pos <- pos + blk
                    srcPos <- srcPos + blk
                    rem <- rem - blk
                writeBE32 pos adler
                pos <- pos + 4L
                writeBE32 pos (crc32OffHeap (idat + 4L) (4L + zlibLen))
                pos <- pos + 4L
                // IEND chunk
                writeBE32 pos 0u
                write8 (pos + 4L) 0x49; write8 (pos + 5L) 0x45; write8 (pos + 6L) 0x4E; write8 (pos + 7L) 0x44
                writeBE32 (pos + 8L) (crc32OffHeap (pos + 4L) 4L)
                freeOffHeap rawBuf
                outBuf.Size <- totalLen
                outBuf

/// Encode off-heap pixels directly into a compliant 24-bit or 32-bit bottom-up BMP in a new OffHeapBuffer.
let encodeBmpToOffHeap (srcPtr: int64) (srcStride: int) (width: int) (height: int) (fmt: WicPixelFormat) : OffHeapBuffer =
    if width <= 0 || height <= 0 || srcPtr = 0L then emptyOffHeap ()
    else
        let outBpp =
            match fmt with
            | Bgra32 | Pbgra32 | Rgba32 | Prgba32 -> 4
            | _ -> 3
        let bmpStride = ((width * outBpp) + 3) &&& ~~~3
        let imageBytes = int64 bmpStride * int64 height
        let totalLen = 54L + imageBytes
        let outBuf = allocOffHeap totalLen
        if outBuf.Ptr = 0L then emptyOffHeap ()
        else
            let p = outBuf.Ptr
            // BITMAPFILEHEADER (14 bytes)
            write8 (p + 0L) (int 'B')
            write8 (p + 1L) (int 'M')
            writeLE32 (p + 2L) (int totalLen)
            writeLE32 (p + 6L) 0
            writeLE32 (p + 10L) 54
            // BITMAPINFOHEADER (40 bytes)
            writeLE32 (p + 14L) 40
            writeLE32 (p + 18L) width
            writeLE32 (p + 22L) height // positive = bottom-up
            writeLE16 (p + 26L) 1      // planes
            writeLE16 (p + 28L) (outBpp * 8)
            writeLE32 (p + 30L) 0      // BI_RGB
            writeLE32 (p + 34L) (int imageBytes)
            writeLE32 (p + 38L) 2835
            writeLE32 (p + 42L) 2835
            writeLE32 (p + 46L) 0
            writeLE32 (p + 50L) 0
            let srcBpp = bytesPerPixel fmt
            for y in 0 .. height - 1 do
                let sRow = srcPtr + int64 (height - 1 - y) * int64 srcStride
                let dRow = p + 54L + int64 y * int64 bmpStride
                for x in 0 .. width - 1 do
                    let struct (r, g, b, a) = readPixelAsStraightRgba (sRow + int64 x * int64 srcBpp) fmt
                    let d = dRow + int64 x * int64 outBpp
                    write8 d b
                    write8 (d + 1L) g
                    write8 (d + 2L) r
                    if outBpp = 4 then write8 (d + 3L) a
            outBuf.Size <- totalLen
            outBuf

/// Encode off-heap pixels as JPEG via Rbt.Image.Formats.JpegEncode, returning an OffHeapBuffer.
let encodeJpegToOffHeap (srcPtr: int64) (srcStride: int) (width: int) (height: int) (fmt: WicPixelFormat) : OffHeapBuffer =
    if width <= 0 || height <= 0 || srcPtr = 0L then emptyOffHeap ()
    else
        let srcBpp = bytesPerPixel fmt
        let pixels = Array.zeroCreate<uint32> (width * height)
        for y in 0 .. height - 1 do
            let sRow = srcPtr + int64 y * int64 srcStride
            for x in 0 .. width - 1 do
                let struct (r, g, b, a) = readPixelAsStraightRgba (sRow + int64 x * int64 srcBpp) fmt
                pixels.[y * width + x] <- (uint32 a <<< 24) ||| (uint32 r <<< 16) ||| (uint32 g <<< 8) ||| uint32 b
        let opts = { JpegEncodeOptions.Default with Premultiplied = false }
        match Codec.run (fun () -> JpegEncode.encode width height pixels opts) with
        | Error _ -> emptyOffHeap ()
        | Ok bytes ->
            let outBuf = allocOffHeap (int64 bytes.Length)
            if outBuf.Ptr <> 0L then
                for i in 0 .. bytes.Length - 1 do
                    write8 (outBuf.Ptr + int64 i) (int bytes.[i])
                outBuf.Size <- int64 bytes.Length
            outBuf

// ---- Capability gate for CreateDecoderFromFilename / InitializeFromFilename -

let private grantedFiles = ResizeArray<string>()

let private normalizePathKey (path: string) : string =
    let chars = Array.zeroCreate<char> path.Length
    for i in 0 .. path.Length - 1 do
        let c = path.[i]
        let c2 = if c = '/' then '\\' else c
        chars.[i] <- if c2 >= 'A' && c2 <= 'Z' then char (int c2 + 32) else c2
    String(chars)

let grantWicFilePath (path: string) : unit =
    if not (String.IsNullOrEmpty path) then
        let key = normalizePathKey path
        let mutable exists = false
        for i in 0 .. grantedFiles.Count - 1 do
            if grantedFiles.[i] = key then exists <- true
        if not exists then grantedFiles.Add(key)

let clearWicFileGrants () : unit =
    grantedFiles.Clear()

let isWicFileGranted (path: string) : bool =
    if String.IsNullOrEmpty path then false
    else
        let key = normalizePathKey path
        let mutable found = false
        for i in 0 .. grantedFiles.Count - 1 do
            if grantedFiles.[i] = key then found <- true
        found

// ---- COM Object Kinds & Typed Off-Heap-Backed State -------------------------

let [<Literal>] KindFactory      = 101
let [<Literal>] KindDecoder      = 102
let [<Literal>] KindFrameDecode  = 103
let [<Literal>] KindConverter    = 104
let [<Literal>] KindBitmap       = 105
let [<Literal>] KindBitmapLock   = 106
let [<Literal>] KindStream       = 107
let [<Literal>] KindEncoder      = 108
let [<Literal>] KindFrameEncode  = 109

/// Refcounted off-heap pixel store shared cleanly between a decoder and its frames.
type PixelStore =
    { Width: int
      Height: int
      Stride: int
      Format: WicPixelFormat
      Pixels: OffHeapBuffer
      mutable DpiXBits: int64
      mutable DpiYBits: int64
      mutable RefCount: int }

let private addRefStore (s: PixelStore) : unit =
    s.RefCount <- s.RefCount + 1

let private releaseStore (s: PixelStore) : unit =
    s.RefCount <- s.RefCount - 1
    if s.RefCount <= 0 then
        freeOffHeap s.Pixels

type ContainerKind =
    | ContainerPng
    | ContainerBmp
    | ContainerJpeg
    | ContainerGif
    | ContainerIco
    | ContainerUnknown

let private containerToGuid (c: ContainerKind) : int64 * int64 =
    match c with
    | ContainerPng  -> GUID_ContainerFormatPng
    | ContainerBmp  -> GUID_ContainerFormatBmp
    | ContainerJpeg -> GUID_ContainerFormatJpeg
    | ContainerGif  -> GUID_ContainerFormatGif
    | ContainerIco  -> GUID_ContainerFormatIco
    | ContainerUnknown -> (0L, 0L)

let private tryGuidToContainer (addr: int64) : ContainerKind option =
    if guidEquals addr GUID_ContainerFormatPng then Some ContainerPng
    elif guidEquals addr GUID_ContainerFormatBmp then Some ContainerBmp
    elif guidEquals addr GUID_ContainerFormatJpeg then Some ContainerJpeg
    elif guidEquals addr GUID_ContainerFormatGif then Some ContainerGif
    elif guidEquals addr GUID_ContainerFormatIco then Some ContainerIco
    else None

type DecoderState =
    { mutable Container: ContainerKind
      mutable Initialized: bool
      Frames: ResizeArray<PixelStore> }

type FrameDecodeState =
    { Store: PixelStore }

type ConverterState =
    { mutable Initialized: bool
      mutable SourcePtr: int64      // COM pointer (ours or foreign)
      mutable SourceSlot: int       // non-zero if our own IWICBitmapSource
      mutable DstFormat: WicPixelFormat }

type BitmapState =
    { Store: PixelStore
      mutable ReadLocks: int
      mutable WriteLocked: bool }

type BitmapLockState =
    { BitmapPtr: int64
      BitmapSlot: int
      X: int
      Y: int
      Width: int
      Height: int
      IsWrite: bool }

type StreamState =
    { Buffer: OffHeapBuffer
      mutable Position: int64
      mutable Writable: bool
      mutable ForeignStream: int64 }

type FrameEncodeState =
    { EncoderSlot: int
      mutable Initialized: bool
      mutable Committed: bool
      mutable Width: int
      mutable Height: int
      mutable Format: WicPixelFormat
      mutable DpiXBits: int64
      mutable DpiYBits: int64
      mutable Pixels: OffHeapBuffer
      mutable Stride: int
      mutable LinesWritten: int }

type EncoderState =
    { Container: ContainerKind
      mutable Initialized: bool
      mutable Committed: bool
      mutable StreamPtr: int64
      mutable StreamSlot: int
      mutable EncodedData: OffHeapBuffer }

type WicObjPayload =
    | ObjFactory
    | ObjDecoder of DecoderState
    | ObjFrameDecode of FrameDecodeState
    | ObjConverter of ConverterState
    | ObjBitmap of BitmapState
    | ObjBitmapLock of BitmapLockState
    | ObjStream of StreamState
    | ObjEncoder of EncoderState
    | ObjFrameEncode of FrameEncodeState

type WicComEntry =
    { mutable Alive: bool
      mutable RefCount: int
      mutable ComPtr: int64
      mutable Payload: WicObjPayload }

let private wicObjects = ResizeArray<WicComEntry>()
let private wicFreeSlots = ResizeArray<int>()

let mutable private vtblFactory     = 0L
let mutable private vtblDecoder     = 0L
let mutable private vtblFrameDecode = 0L
let mutable private vtblConverter   = 0L
let mutable private vtblBitmap      = 0L
let mutable private vtblBitmapLock  = 0L
let mutable private vtblStream      = 0L
let mutable private vtblEncoder     = 0L
let mutable private vtblFrameEncode = 0L

let private getEntry (self: int64) : WicComEntry option =
    let slot = comHeaderSlot self
    if slot > 0 && slot <= wicObjects.Count then
        let e = wicObjects.[slot - 1]
        if e.Alive && e.ComPtr = self then Some e else None
    else None

let private getEntryBySlot (slot: int) : WicComEntry option =
    if slot > 0 && slot <= wicObjects.Count then
        let e = wicObjects.[slot - 1]
        if e.Alive then Some e else None
    else None

let private allocObject (vtable: int64) (kind: int) (payload: WicObjPayload) : int64 =
    let slot =
        if wicFreeSlots.Count > 0 then
            let last = wicFreeSlots.Count - 1
            let s = wicFreeSlots.[last]
            wicFreeSlots.RemoveAt(last)
            s
        else
            wicObjects.Add({ Alive = false; RefCount = 0; ComPtr = 0L; Payload = ObjFactory })
            wicObjects.Count
    let ptr = allocComHeader vtable slot kind
    if ptr = 0L then
        wicFreeSlots.Add(slot)
        0L
    else
        let e = wicObjects.[slot - 1]
        e.Alive <- true
        e.RefCount <- 1
        e.ComPtr <- ptr
        e.Payload <- payload
        ptr

// Forward declaration for recursive release (e.g. Lock releasing Bitmap, Converter releasing Source)
let private releaseForeignUnknown (ptr: int64) : unit =
    if ptr <> 0L then
        let vtbl = read64 ptr
        if vtbl <> 0L then
            let relFn = read64 (vtbl + 16L)
            if relFn <> 0L then
                let _ = callRaw1 relFn ptr
                ()

let private addRefForeignUnknown (ptr: int64) : unit =
    if ptr <> 0L then
        let vtbl = read64 ptr
        if vtbl <> 0L then
            let addFn = read64 (vtbl + 8L)
            if addFn <> 0L then
                let _ = callRaw1 addFn ptr
                ()

let rec private releaseEntry (slot: int) : int =
    if slot <= 0 || slot > wicObjects.Count then 0
    else
        let e = wicObjects.[slot - 1]
        if not e.Alive then 0
        else
            e.RefCount <- e.RefCount - 1
            let rc = e.RefCount
            if rc <= 0 then
                let ptr = e.ComPtr
                let payload = e.Payload
                e.Alive <- false
                e.RefCount <- 0
                e.ComPtr <- 0L
                e.Payload <- ObjFactory
                freeComHeader ptr
                wicFreeSlots.Add(slot)
                // Deterministically free off-heap buffers & release held references!
                match payload with
                | ObjFactory -> ()
                | ObjDecoder d ->
                    for i in 0 .. d.Frames.Count - 1 do
                        releaseStore d.Frames.[i]
                    d.Frames.Clear()
                | ObjFrameDecode f ->
                    releaseStore f.Store
                | ObjConverter c ->
                    if c.SourceSlot > 0 then
                        let _ = releaseEntry c.SourceSlot in ()
                    elif c.SourcePtr <> 0L then
                        releaseForeignUnknown c.SourcePtr
                | ObjBitmap b ->
                    releaseStore b.Store
                | ObjBitmapLock lk ->
                    match getEntryBySlot lk.BitmapSlot with
                    | Some be ->
                        match be.Payload with
                        | ObjBitmap bs ->
                            if lk.IsWrite then bs.WriteLocked <- false
                            elif bs.ReadLocks > 0 then bs.ReadLocks <- bs.ReadLocks - 1
                        | _ -> ()
                    | None -> ()
                    let _ = releaseEntry lk.BitmapSlot in ()
                | ObjStream st ->
                    freeOffHeap st.Buffer
                    if st.ForeignStream <> 0L then
                        releaseForeignUnknown st.ForeignStream
                | ObjEncoder enc ->
                    freeOffHeap enc.EncodedData
                    if enc.StreamSlot > 0 then
                        let _ = releaseEntry enc.StreamSlot in ()
                    elif enc.StreamPtr <> 0L then
                        releaseForeignUnknown enc.StreamPtr
                | ObjFrameEncode fe ->
                    freeOffHeap fe.Pixels
                    if fe.EncoderSlot > 0 then
                        let _ = releaseEntry fe.EncoderSlot in ()
                0
            else rc

let private addRefEntry (slot: int) : int =
    if slot <= 0 || slot > wicObjects.Count then 0
    else
        let e = wicObjects.[slot - 1]
        if not e.Alive then 0
        else
            e.RefCount <- e.RefCount + 1
            e.RefCount

// ---- Decoding via Rbt.Image -> immediate transfer into OffHeapBuffer --------

let private detectFormatFromOffHeap (ptr: int64) (len: int64) : ContainerKind =
    if ptr = 0L || len < 6L then ContainerUnknown
    else
        let b0 = readU8 ptr
        let b1 = readU8 (ptr + 1L)
        let b2 = readU8 (ptr + 2L)
        let b3 = readU8 (ptr + 3L)
        if len >= 8L && b0 = 0x89 && b1 = 0x50 && b2 = 0x4E && b3 = 0x47
           && readU8 (ptr + 4L) = 0x0D && readU8 (ptr + 5L) = 0x0A
           && readU8 (ptr + 6L) = 0x1A && readU8 (ptr + 7L) = 0x0A then ContainerPng
        elif b0 = 0xFF && b1 = 0xD8 && b2 = 0xFF then ContainerJpeg
        elif len >= 14L && b0 = 0x42 && b1 = 0x4D then ContainerBmp
        elif b0 = 0x47 && b1 = 0x49 && b2 = 0x46 && b3 = 0x38
             && (readU8 (ptr + 4L) = 0x37 || readU8 (ptr + 4L) = 0x39)
             && readU8 (ptr + 5L) = 0x61 then ContainerGif
        elif b0 = 0 && b1 = 0 && (b2 = 1 || b2 = 2) && b3 = 0
             && (readU8 (ptr + 4L) <> 0 || readU8 (ptr + 5L) <> 0) then ContainerIco
        else ContainerUnknown

/// Decode image bytes from off-heap memory using Rbt.Image, immediately transferring
/// every decoded frame's pixels into off-heap VirtualAlloc buffers so zero large pixel
/// buffers persist on the managed GC heap!
let decodeOffHeapToFrames (ptr: int64) (len: int64) (expected: ContainerKind) : Result<ContainerKind * ResizeArray<PixelStore>, int> =
    if ptr = 0L || len <= 0L || len > 134_217_728L then Error WINCODEC_ERR_BADIMAGE
    else
        let detected = detectFormatFromOffHeap ptr len
        let kind = if expected = ContainerUnknown then detected else expected
        if kind = ContainerUnknown then Error WINCODEC_ERR_UNKNOWNIMAGEFORMAT
        else
            // Transient byte[] input for Rbt.Image decoder — never stored in any COM object!
            let inputLen = int len
            let data = Array.zeroCreate<byte> inputLen
            for i in 0 .. inputLen - 1 do
                data.[i] <- byte (readU8 (ptr + int64 i))
            // Use straight alpha (Premultiply = false) so WIC 32bppBGRA is exact lossless.
            let opts = { DecodeOptions.Default with Animate = true; Premultiply = false; ApplyOrientation = true }
            let ctx = DecodeContext(opts)
            let decodedRes =
                Codec.run (fun () ->
                    match kind with
                    | ContainerPng  -> Png.decode data ctx
                    | ContainerBmp  -> Bmp.decode data ctx
                    | ContainerJpeg -> Jpeg.decode data ctx
                    | ContainerGif  -> Gif.decode data ctx
                    | ContainerIco  -> Ico.decode data ctx
                    | ContainerUnknown -> fail (UnsupportedFormat ImageFormat.Unknown))
            match decodedRes with
            | Error _ -> Error WINCODEC_ERR_BADIMAGE
            | Ok raw ->
                if List.isEmpty raw.Frames || raw.Width <= 0 || raw.Height <= 0 then
                    Error WINCODEC_ERR_BADIMAGE
                else
                    let stores = ResizeArray<PixelStore>()
                    let mutable ok = true
                    let stride = raw.Width * 4
                    let byteCount = int64 stride * int64 raw.Height
                    for frame in raw.Frames do
                        if ok then
                            let px = frame.Pixels
                            if px.Length <> raw.Width * raw.Height then
                                ok <- false
                            else
                                let offBuf = allocOffHeap byteCount
                                if offBuf.Ptr = 0L then
                                    ok <- false
                                else
                                    // Copy uint32 BGRA pixels directly into VirtualAlloc off-heap store.
                                    // Each uint32 is 0xAARRGGBB -> little-endian bytes B, G, R, A.
                                    for i in 0 .. px.Length - 1 do
                                        write32 (offBuf.Ptr + int64 i * 4L) (int px.[i])
                                    offBuf.Size <- byteCount
                                    stores.Add({
                                        Width = raw.Width
                                        Height = raw.Height
                                        Stride = stride
                                        Format = Bgra32
                                        Pixels = offBuf
                                        DpiXBits = DefaultDpi96Bits
                                        DpiYBits = DefaultDpi96Bits
                                        RefCount = 1
                                    })
                    if not ok then
                        for i in 0 .. stores.Count - 1 do releaseStore stores.[i]
                        Error E_OUTOFMEMORY
                    else
                        Ok (kind, stores)

/// Read all bytes from either our own IWICStream or a foreign Win64 IStream into an OffHeapBuffer.
let private readAllFromIStream (pIStream: int64) : Result<OffHeapBuffer, int> =
    if pIStream = 0L then Error E_INVALIDARG
    else
        // Fast path: our own IWICStream (no re-entry, direct off-heap read!)
        if comHeaderVtbl pIStream = vtblStream then
            match getEntry pIStream with
            | Some e ->
                match e.Payload with
                | ObjStream st ->
                    if st.Buffer.Ptr = 0L || st.Buffer.Size <= 0L then Error WINCODEC_ERR_BADSTREAMDATA
                    else
                        let copyBuf = allocOffHeap st.Buffer.Size
                        if copyBuf.Ptr = 0L then Error E_OUTOFMEMORY
                        else
                            copyMem copyBuf.Ptr st.Buffer.Ptr st.Buffer.Size
                            copyBuf.Size <- st.Buffer.Size
                            Ok copyBuf
                | _ -> Error E_INVALIDARG
            | None -> Error E_INVALIDARG
        else
            // Foreign Win64 IStream: Seek to 0 (slot 5), then loop Read (slot 3) into off-heap buffer.
            let vtbl = read64 pIStream
            if vtbl = 0L then Error E_INVALIDARG
            else
                let readFn = read64 (vtbl + 24L)
                let seekFn = read64 (vtbl + 40L)
                if readFn = 0L then Error E_INVALIDARG
                else
                    let scratch = allocOffHeap 8192L
                    if scratch.Ptr = 0L then Error E_OUTOFMEMORY
                    else
                        let cbReadPtr = scratch.Ptr + 4096L
                        let newPosPtr = scratch.Ptr + 4104L
                        if seekFn <> 0L then
                            let _ = callRaw4 seekFn pIStream 0L 0L newPosPtr // STREAM_SEEK_SET = 0
                            ()
                        let outBuf = allocOffHeap 4096L
                        if outBuf.Ptr = 0L then
                            freeOffHeap scratch
                            Error E_OUTOFMEMORY
                        else
                            outBuf.Size <- 0L
                            let mutable running = true
                            let mutable failedHr = S_OK
                            while running do
                                write32 cbReadPtr 0
                                let hr = int (callRaw4 readFn pIStream scratch.Ptr 4096L cbReadPtr)
                                let got = readU32 cbReadPtr
                                if hr < 0 then
                                    failedHr <- WINCODEC_ERR_STREAMREAD
                                    running <- false
                                elif got = 0L then
                                    running <- false
                                else
                                    if not (ensureOffHeapCapacity outBuf (outBuf.Size + got)) then
                                        failedHr <- E_OUTOFMEMORY
                                        running <- false
                                    else
                                        copyMem (outBuf.Ptr + outBuf.Size) scratch.Ptr got
                                        outBuf.Size <- outBuf.Size + got
                                        if got < 4096L && hr = S_FALSE then running <- false
                            freeOffHeap scratch
                            if failedHr <> S_OK then
                                freeOffHeap outBuf
                                Error failedHr
                            elif outBuf.Size = 0L then
                                freeOffHeap outBuf
                                Error WINCODEC_ERR_BADSTREAMDATA
                            else
                                Ok outBuf

/// Write an OffHeapBuffer into either our own IWICStream or a foreign Win64 IStream.
let private writeAllToIStream (pIStream: int64) (src: OffHeapBuffer) : int =
    if pIStream = 0L || src.Ptr = 0L then E_INVALIDARG
    elif comHeaderVtbl pIStream = vtblStream then
        match getEntry pIStream with
        | Some e ->
            match e.Payload with
            | ObjStream st ->
                if not st.Writable then STG_E_ACCESSDENIED
                else
                    let endPos = st.Position + src.Size
                    if not (ensureOffHeapCapacity st.Buffer endPos) then E_OUTOFMEMORY
                    else
                        copyMem (st.Buffer.Ptr + st.Position) src.Ptr src.Size
                        st.Position <- endPos
                        if endPos > st.Buffer.Size then st.Buffer.Size <- endPos
                        S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG
    else
        let vtbl = read64 pIStream
        let writeFn = if vtbl <> 0L then read64 (vtbl + 32L) else 0L
        if writeFn = 0L then WINCODEC_ERR_STREAMWRITE
        else
            let scratch = allocOffHeap 4096L
            if scratch.Ptr = 0L then E_OUTOFMEMORY
            else
                let mutable offset = 0L
                let mutable hr = S_OK
                while hr = S_OK && offset < src.Size do
                    let rem = src.Size - offset
                    let chunk = if rem > 65536L then 65536L else rem
                    write32 scratch.Ptr 0
                    let r = int (callRaw4 writeFn pIStream (src.Ptr + offset) chunk scratch.Ptr)
                    let written = readU32 scratch.Ptr
                    if r < 0 || written = 0L then hr <- WINCODEC_ERR_STREAMWRITE
                    else offset <- offset + written
                freeOffHeap scratch
                hr

/// Read a capability-granted file into an OffHeapBuffer via Win32 CreateFileW/ReadFile.
let private readGrantedFileToOffHeap (pathPtr: int64) : Result<OffHeapBuffer, int> =
    if pathPtr = 0L then Error E_INVALIDARG
    else
        let path = readWideString pathPtr 4096
        if not (isWicFileGranted path) then
            Error E_ACCESSDENIED
        else
            let hFile = winCreateFileW pathPtr 0x80000000L 1L 0L 3L 0x80L 0L // GENERIC_READ, FILE_SHARE_READ, OPEN_EXISTING
            if hFile = -1L || hFile = 0L then Error E_FILENOTFOUND
            else
                let meta = allocOffHeap 4096L
                if meta.Ptr = 0L then
                    let _ = winCloseHandle hFile
                    Error E_OUTOFMEMORY
                else
                    let okSize = winGetFileSizeEx hFile meta.Ptr
                    let fileSize = read64 meta.Ptr
                    if (okSize &&& 0xFFFFFFFFL) = 0L || fileSize <= 0L || fileSize > 134_217_728L then
                        freeOffHeap meta
                        let _ = winCloseHandle hFile
                        Error WINCODEC_ERR_BADIMAGE
                    else
                        let buf = allocOffHeap fileSize
                        if buf.Ptr = 0L then
                            freeOffHeap meta
                            let _ = winCloseHandle hFile
                            Error E_OUTOFMEMORY
                        else
                            let mutable totalRead = 0L
                            let mutable ok = true
                            while ok && totalRead < fileSize do
                                let rem = fileSize - totalRead
                                let chunk = if rem > 65536L then 65536L else rem
                                write32 (meta.Ptr + 8L) 0
                                let r = winReadFile hFile (buf.Ptr + totalRead) chunk (meta.Ptr + 8L) 0L
                                let got = readU32 (meta.Ptr + 8L)
                                if (r &&& 0xFFFFFFFFL) = 0L || got = 0L then ok <- false
                                else totalRead <- totalRead + got
                            freeOffHeap meta
                            let _ = winCloseHandle hFile
                            if not ok || totalRead <> fileSize then
                                freeOffHeap buf
                                Error WINCODEC_ERR_STREAMREAD
                            else
                                buf.Size <- totalRead
                                Ok buf

// ---- Shared IUnknown + Stubs ------------------------------------------------

[<NativeCallable>]
let private wicAddRef (self: int64) : int =
    addRefEntry (comHeaderSlot self)

[<NativeCallable>]
let private wicRelease (self: int64) : int =
    releaseEntry (comHeaderSlot self)

[<NativeCallable>]
let private wicQueryInterface (self: int64) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        write64 ppv 0L
        if riid = 0L then E_INVALIDARG
        else
            match getEntry self with
            | None -> E_NOINTERFACE
            | Some e ->
                let matches =
                    if guidEquals riid IID_IUnknown then true
                    else
                        match e.Payload with
                        | ObjFactory ->
                            guidEquals riid IID_IWICImagingFactory || guidEquals riid IID_IWICImagingFactory2
                        | ObjDecoder _ ->
                            guidEquals riid IID_IWICBitmapDecoder
                        | ObjFrameDecode _ ->
                            guidEquals riid IID_IWICBitmapFrameDecode || guidEquals riid IID_IWICBitmapSource
                        | ObjConverter _ ->
                            guidEquals riid IID_IWICFormatConverter || guidEquals riid IID_IWICBitmapSource
                        | ObjBitmap _ ->
                            guidEquals riid IID_IWICBitmap || guidEquals riid IID_IWICBitmapSource
                        | ObjBitmapLock _ ->
                            guidEquals riid IID_IWICBitmapLock
                        | ObjStream _ ->
                            guidEquals riid IID_IWICStream || guidEquals riid IID_IStream || guidEquals riid IID_ISequentialStream
                        | ObjEncoder _ ->
                            guidEquals riid IID_IWICBitmapEncoder
                        | ObjFrameEncode _ ->
                            guidEquals riid IID_IWICBitmapFrameEncode
                if matches then
                    e.RefCount <- e.RefCount + 1
                    write64 ppv self
                    S_OK
                else E_NOINTERFACE

[<NativeCallable>]
let private stubNotImpl1 (_self: int64) : int = E_NOTIMPL
[<NativeCallable>]
let private stubNotImpl2 (_self: int64) (_a: int64) : int = E_NOTIMPL
[<NativeCallable>]
let private stubNotImpl3 (_self: int64) (_a: int64) (_b: int64) : int = E_NOTIMPL
[<NativeCallable>]
let private stubNotImpl4 (_self: int64) (_a: int64) (_b: int64) (_c: int64) : int = E_NOTIMPL
[<NativeCallable>]
let private stubNotImpl5 (_self: int64) (_a: int64) (_b: int64) (_c: int64) (_d: int64) : int = E_NOTIMPL
[<NativeCallable>]
let private stubNotImpl6 (_self: int64) (_a: int64) (_b: int64) (_c: int64) (_d: int64) (_e: int64) : int = E_NOTIMPL
[<NativeCallable>]
let private stubNotImpl7 (_self: int64) (_a: int64) (_b: int64) (_c: int64) (_d: int64) (_e: int64) (_f: int64) : int = E_NOTIMPL

// ---- Helper: get PixelStore from any of our IWICBitmapSource objects --------

let private tryGetOwnPixelStore (self: int64) : PixelStore option =
    match getEntry self with
    | Some e ->
        match e.Payload with
        | ObjFrameDecode f -> Some f.Store
        | ObjBitmap b -> Some b.Store
        | _ -> None
    | None -> None

let private copyPixelsFromStore (store: PixelStore) (prc: int64) (cbStride: int) (cbBufferSize: int) (pbBuffer: int64) : int =
    if pbBuffer = 0L then E_INVALIDARG
    else
        let rx, ry, rw, rh =
            if prc = 0L then 0, 0, store.Width, store.Height
            else read32 prc, read32 (prc + 4L), read32 (prc + 8L), read32 (prc + 12L)
        if rx < 0 || ry < 0 || rw <= 0 || rh <= 0 || rx + rw > store.Width || ry + rh > store.Height then
            WINCODEC_ERR_SOURCERECTDOESNOTMATCHDIMENSIONS
        else
            let bpp = bytesPerPixel store.Format
            let minRow = int64 rw * int64 bpp
            let stride64 = int64 cbStride
            let bufSize64 = int64 cbBufferSize
            let needed = if rh = 1 then minRow else int64 (rh - 1) * stride64 + minRow
            if stride64 < minRow || bufSize64 < needed then
                WINCODEC_ERR_INSUFFICIENTBUFFER
            else
                convertRectRaw store.Pixels.Ptr store.Stride store.Format pbBuffer cbStride store.Format rx ry rw rh
                S_OK

// ---- IWICBitmapFrameDecode (11 slots) & IWICBitmapSource --------------------

[<NativeCallable>]
let private sourceGetSize (self: int64) (puiWidth: int64) (puiHeight: int64) : int =
    if puiWidth = 0L || puiHeight = 0L then E_INVALIDARG
    else
        match tryGetOwnPixelStore self with
        | Some st ->
            write32 puiWidth st.Width
            write32 puiHeight st.Height
            S_OK
        | None -> E_INVALIDARG

[<NativeCallable>]
let private sourceGetPixelFormat (self: int64) (pPixelFormat: int64) : int =
    if pPixelFormat = 0L then E_INVALIDARG
    else
        match tryGetOwnPixelStore self with
        | Some st ->
            writeGuid pPixelFormat (pixelFormatToGuid st.Format)
            S_OK
        | None -> E_INVALIDARG

[<NativeCallable>]
let private sourceGetResolution (self: int64) (pDpiX: int64) (pDpiY: int64) : int =
    if pDpiX = 0L || pDpiY = 0L then E_INVALIDARG
    else
        match tryGetOwnPixelStore self with
        | Some st ->
            write64 pDpiX st.DpiXBits
            write64 pDpiY st.DpiYBits
            S_OK
        | None -> E_INVALIDARG

[<NativeCallable>]
let private sourceCopyPalette (_self: int64) (_pPalette: int64) : int =
    WINCODEC_ERR_PALETTEUNAVAILABLE

[<NativeCallable>]
let private sourceCopyPixels (self: int64) (prc: int64) (cbStride: uint32) (cbBufferSize: uint32) (pbBuffer: int64) : int =
    match tryGetOwnPixelStore self with
    | Some st -> copyPixelsFromStore st prc (int cbStride) (int cbBufferSize) pbBuffer
    | None -> E_INVALIDARG

[<NativeCallable>]
let private frameDecodeGetColorContexts (_self: int64) (_cCount: uint32) (_ppContexts: int64) (pcActual: int64) : int =
    if pcActual <> 0L then write32 pcActual 0
    S_OK

// ---- IWICBitmapDecoder (14 slots) -------------------------------------------

[<NativeCallable>]
let private decQueryCapability (_self: int64) (_pIStream: int64) (pdwCap: int64) : int =
    if pdwCap = 0L then E_INVALIDARG
    else
        write32 pdwCap 3 // WICBitmapDecoderCapabilityCanDecodeAllImages | SameEncoder
        S_OK

[<NativeCallable>]
let private decInitialize (self: int64) (pIStream: int64) (_cacheOpts: uint32) : int =
    if pIStream = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjDecoder d ->
                match readAllFromIStream pIStream with
                | Error hr -> hr
                | Ok rawBuf ->
                    let res = decodeOffHeapToFrames rawBuf.Ptr rawBuf.Size d.Container
                    freeOffHeap rawBuf
                    match res with
                    | Error hr -> hr
                    | Ok (kind, frames) ->
                        for i in 0 .. d.Frames.Count - 1 do releaseStore d.Frames.[i]
                        d.Frames.Clear()
                        for i in 0 .. frames.Count - 1 do d.Frames.Add(frames.[i])
                        d.Container <- kind
                        d.Initialized <- true
                        S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private decGetContainerFormat (self: int64) (pGuid: int64) : int =
    if pGuid = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjDecoder d ->
                writeGuid pGuid (containerToGuid d.Container)
                S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private decGetFrameCount (self: int64) (pCount: int64) : int =
    if pCount = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjDecoder d ->
                if not d.Initialized then WINCODEC_ERR_NOTINITIALIZED
                else
                    write32 pCount d.Frames.Count
                    S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private decGetFrame (self: int64) (index: uint32) (ppFrame: int64) : int =
    if ppFrame = 0L then E_POINTER
    else
        write64 ppFrame 0L
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjDecoder d ->
                let idx = int index
                if not d.Initialized then WINCODEC_ERR_NOTINITIALIZED
                elif idx < 0 || idx >= d.Frames.Count then WINCODEC_ERR_FRAMEMISSING
                else
                    let store = d.Frames.[idx]
                    addRefStore store
                    let ptr = allocObject vtblFrameDecode KindFrameDecode (ObjFrameDecode { Store = store })
                    if ptr = 0L then
                        releaseStore store
                        E_OUTOFMEMORY
                    else
                        write64 ppFrame ptr
                        S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

// ---- IWICFormatConverter (10 slots) -----------------------------------------

let rec private getSourceMetrics (sourcePtr: int64) (sourceSlot: int) : Result<int * int * WicPixelFormat * int64 * int64, int> =
    if sourceSlot > 0 then
        match getEntryBySlot sourceSlot with
        | Some e ->
            match e.Payload with
            | ObjFrameDecode f -> Ok (f.Store.Width, f.Store.Height, f.Store.Format, f.Store.DpiXBits, f.Store.DpiYBits)
            | ObjBitmap b -> Ok (b.Store.Width, b.Store.Height, b.Store.Format, b.Store.DpiXBits, b.Store.DpiYBits)
            | ObjConverter c ->
                if not c.Initialized then Error WINCODEC_ERR_NOTINITIALIZED
                else
                    match getSourceMetrics c.SourcePtr c.SourceSlot with
                    | Ok (w, h, _, dx, dy) -> Ok (w, h, c.DstFormat, dx, dy)
                    | Error hr -> Error hr
            | _ -> Error E_INVALIDARG
        | None -> Error E_INVALIDARG
    elif sourcePtr <> 0L then
        let vtbl = read64 sourcePtr
        let getSizeFn = read64 (vtbl + 24L)
        let getFmtFn = read64 (vtbl + 32L)
        let scratch = allocOffHeap 4096L
        if scratch.Ptr = 0L then Error E_OUTOFMEMORY
        else
            let hr1 = int (callRaw3 getSizeFn sourcePtr scratch.Ptr (scratch.Ptr + 4L))
            let hr2 = int (callRaw2 getFmtFn sourcePtr (scratch.Ptr + 16L))
            let w = read32 scratch.Ptr
            let h = read32 (scratch.Ptr + 4L)
            let fmtOpt = tryGuidToPixelFormat (scratch.Ptr + 16L)
            freeOffHeap scratch
            if hr1 < 0 then Error hr1
            elif hr2 < 0 then Error hr2
            else
                match fmtOpt with
                | Some fmt -> Ok (w, h, fmt, DefaultDpi96Bits, DefaultDpi96Bits)
                | None -> Error WINCODEC_ERR_UNSUPPORTEDPIXELFORMAT
    else Error WINCODEC_ERR_NOTINITIALIZED

let rec private copySourceAs (sourcePtr: int64) (sourceSlot: int) (dstFmt: WicPixelFormat)
                             (prc: int64) (cbStride: int) (cbBufferSize: int) (pbBuffer: int64) : int =
    if pbBuffer = 0L then E_INVALIDARG
    else
        match getSourceMetrics sourcePtr sourceSlot with
        | Error hr -> hr
        | Ok (sw, sh, srcFmt, _, _) ->
            let rx, ry, rw, rh =
                if prc = 0L then 0, 0, sw, sh
                else read32 prc, read32 (prc + 4L), read32 (prc + 8L), read32 (prc + 12L)
            if rx < 0 || ry < 0 || rw <= 0 || rh <= 0 || rx + rw > sw || ry + rh > sh then
                WINCODEC_ERR_SOURCERECTDOESNOTMATCHDIMENSIONS
            else
                let dstBpp = bytesPerPixel dstFmt
                let minRow = int64 rw * int64 dstBpp
                let stride64 = int64 cbStride
                let needed = if rh = 1 then minRow else int64 (rh - 1) * stride64 + minRow
                if stride64 < minRow || int64 cbBufferSize < needed then
                    WINCODEC_ERR_INSUFFICIENTBUFFER
                else
                    // Fast direct off-heap conversion when source is our own PixelStore!
                    match (if sourceSlot > 0 then getEntryBySlot sourceSlot else None) with
                    | Some e ->
                        match e.Payload with
                        | ObjFrameDecode f ->
                            convertRectRaw f.Store.Pixels.Ptr f.Store.Stride f.Store.Format pbBuffer cbStride dstFmt rx ry rw rh
                            S_OK
                        | ObjBitmap b ->
                            convertRectRaw b.Store.Pixels.Ptr b.Store.Stride b.Store.Format pbBuffer cbStride dstFmt rx ry rw rh
                            S_OK
                        | ObjConverter inner ->
                            copySourceAs inner.SourcePtr inner.SourceSlot dstFmt prc cbStride cbBufferSize pbBuffer
                        | _ -> E_INVALIDARG
                    | None ->
                        // Foreign IWICBitmapSource: pull rect into temporary off-heap buffer, then convert!
                        let srcBpp = bytesPerPixel srcFmt
                        let tmpStride = rw * srcBpp
                        let tmpSize = int64 tmpStride * int64 rh
                        let tmpBuf = allocOffHeap tmpSize
                        if tmpBuf.Ptr = 0L then E_OUTOFMEMORY
                        else
                            let vtbl = read64 sourcePtr
                            let copyFn = read64 (vtbl + 56L) // slot 7 = CopyPixels
                            let hr = int (callRaw5 copyFn sourcePtr prc (int64 tmpStride) tmpSize tmpBuf.Ptr)
                            if hr >= 0 then
                                convertRectRaw tmpBuf.Ptr tmpStride srcFmt pbBuffer cbStride dstFmt 0 0 rw rh
                            freeOffHeap tmpBuf
                            hr

[<NativeCallable>]
let private convGetSize (self: int64) (pW: int64) (pH: int64) : int =
    if pW = 0L || pH = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjConverter c when c.Initialized ->
                match getSourceMetrics c.SourcePtr c.SourceSlot with
                | Ok (w, h, _, _, _) -> write32 pW w; write32 pH h; S_OK
                | Error hr -> hr
            | _ -> WINCODEC_ERR_NOTINITIALIZED
        | None -> E_INVALIDARG

[<NativeCallable>]
let private convGetPixelFormat (self: int64) (pFmt: int64) : int =
    if pFmt = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjConverter c when c.Initialized ->
                writeGuid pFmt (pixelFormatToGuid c.DstFormat)
                S_OK
            | _ -> WINCODEC_ERR_NOTINITIALIZED
        | None -> E_INVALIDARG

[<NativeCallable>]
let private convGetResolution (self: int64) (pDpiX: int64) (pDpiY: int64) : int =
    if pDpiX = 0L || pDpiY = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjConverter c when c.Initialized ->
                match getSourceMetrics c.SourcePtr c.SourceSlot with
                | Ok (_, _, _, dx, dy) -> write64 pDpiX dx; write64 pDpiY dy; S_OK
                | Error hr -> hr
            | _ -> WINCODEC_ERR_NOTINITIALIZED
        | None -> E_INVALIDARG

[<NativeCallable>]
let private convCopyPixels (self: int64) (prc: int64) (cbStride: uint32) (cbBufferSize: uint32) (pbBuffer: int64) : int =
    match getEntry self with
    | Some e ->
        match e.Payload with
        | ObjConverter c when c.Initialized ->
            copySourceAs c.SourcePtr c.SourceSlot c.DstFormat prc (int cbStride) (int cbBufferSize) pbBuffer
        | _ -> WINCODEC_ERR_NOTINITIALIZED
    | None -> E_INVALIDARG

[<NativeCallable>]
let private convInitialize (self: int64) (pISource: int64) (dstFormat: int64) (_dither: int)
                           (_pIPalette: int64) (_alphaThreshold: float) (_paletteTranslate: int) : int =
    if pISource = 0L || dstFormat = 0L then E_INVALIDARG
    else
        match tryGuidToPixelFormat dstFormat with
        | None -> WINCODEC_ERR_UNSUPPORTEDPIXELFORMAT
        | Some fmt ->
            match getEntry self with
            | Some e ->
                match e.Payload with
                | ObjConverter c ->
                    if c.Initialized then WINCODEC_ERR_WRONGSTATE
                    else
                        let v = comHeaderVtbl pISource
                        let isOwn = (v = vtblFrameDecode || v = vtblBitmap || v = vtblConverter)
                        let srcSlot = if isOwn then comHeaderSlot pISource else 0
                        if srcSlot > 0 then let _ = addRefEntry srcSlot in ()
                        else addRefForeignUnknown pISource
                        c.SourcePtr <- pISource
                        c.SourceSlot <- srcSlot
                        c.DstFormat <- fmt
                        c.Initialized <- true
                        S_OK
                | _ -> E_INVALIDARG
            | None -> E_INVALIDARG

[<NativeCallable>]
let private convCanConvert (_self: int64) (srcFmt: int64) (dstFmt: int64) (pfCanConvert: int64) : int =
    if srcFmt = 0L || dstFmt = 0L || pfCanConvert = 0L then E_INVALIDARG
    else
        let ok = (tryGuidToPixelFormat srcFmt).IsSome && (tryGuidToPixelFormat dstFmt).IsSome
        write32 pfCanConvert (if ok then 1 else 0)
        S_OK

// ---- IWICBitmap (11 slots) & IWICBitmapLock (7 slots) -----------------------

[<NativeCallable>]
let private bmpLock (self: int64) (prcLock: int64) (flags: uint32) (ppILock: int64) : int =
    if ppILock = 0L then E_POINTER
    else
        write64 ppILock 0L
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjBitmap b ->
                let isWrite = (flags &&& 2u) <> 0u // WICBitmapLockWrite = 2
                if b.WriteLocked || (isWrite && b.ReadLocks > 0) then
                    WINCODEC_ERR_ALREADYLOCKED
                else
                    let rx, ry, rw, rh =
                        if prcLock = 0L then 0, 0, b.Store.Width, b.Store.Height
                        else read32 prcLock, read32 (prcLock + 4L), read32 (prcLock + 8L), read32 (prcLock + 12L)
                    if rx < 0 || ry < 0 || rw <= 0 || rh <= 0 || rx + rw > b.Store.Width || ry + rh > b.Store.Height then
                        WINCODEC_ERR_SOURCERECTDOESNOTMATCHDIMENSIONS
                    else
                        let bmpSlot = comHeaderSlot self
                        let _ = addRefEntry bmpSlot
                        let lkPtr =
                            allocObject vtblBitmapLock KindBitmapLock
                                (ObjBitmapLock { BitmapPtr = self; BitmapSlot = bmpSlot; X = rx; Y = ry; Width = rw; Height = rh; IsWrite = isWrite })
                        if lkPtr = 0L then
                            let _ = releaseEntry bmpSlot
                            E_OUTOFMEMORY
                        else
                            if isWrite then b.WriteLocked <- true else b.ReadLocks <- b.ReadLocks + 1
                            write64 ppILock lkPtr
                            S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private bmpSetResolution (self: int64) (dpiX: float) (dpiY: float) : int =
    match tryGetOwnPixelStore self with
    | Some st ->
        // Store IEEE-754 double bits directly via BitConverter if available or standard 96dpi fallback
        if dpiX > 0.0 && dpiY > 0.0 then
            st.DpiXBits <- BitConverter.DoubleToInt64Bits(dpiX)
            st.DpiYBits <- BitConverter.DoubleToInt64Bits(dpiY)
            S_OK
        else E_INVALIDARG
    | None -> E_INVALIDARG

[<NativeCallable>]
let private lockGetSize (self: int64) (pW: int64) (pH: int64) : int =
    if pW = 0L || pH = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjBitmapLock lk -> write32 pW lk.Width; write32 pH lk.Height; S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private lockGetStride (self: int64) (pcbStride: int64) : int =
    if pcbStride = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjBitmapLock lk ->
                match getEntryBySlot lk.BitmapSlot with
                | Some be ->
                    match be.Payload with
                    | ObjBitmap b -> write32 pcbStride b.Store.Stride; S_OK
                    | _ -> E_FAIL
                | None -> E_FAIL
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private lockGetDataPointer (self: int64) (pcbBufferSize: int64) (ppbData: int64) : int =
    if pcbBufferSize = 0L || ppbData = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjBitmapLock lk ->
                match getEntryBySlot lk.BitmapSlot with
                | Some be ->
                    match be.Payload with
                    | ObjBitmap b ->
                        let bpp = bytesPerPixel b.Store.Format
                        // Stable off-heap VirtualAlloc pointer — NEVER moves under GC!
                        let dataPtr = b.Store.Pixels.Ptr + int64 lk.Y * int64 b.Store.Stride + int64 lk.X * int64 bpp
                        let avail = int64 (lk.Height - 1) * int64 b.Store.Stride + int64 lk.Width * int64 bpp
                        write32 pcbBufferSize (int avail)
                        write64 ppbData dataPtr
                        S_OK
                    | _ -> E_FAIL
                | None -> E_FAIL
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private lockGetPixelFormat (self: int64) (pFmt: int64) : int =
    if pFmt = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjBitmapLock lk ->
                match getEntryBySlot lk.BitmapSlot with
                | Some be ->
                    match be.Payload with
                    | ObjBitmap b -> writeGuid pFmt (pixelFormatToGuid b.Store.Format); S_OK
                    | _ -> E_FAIL
                | None -> E_FAIL
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

// ---- IWICStream (18 slots, inherits IStream) --------------------------------

[<NativeCallable>]
let private streamRead (self: int64) (pv: int64) (cb: uint32) (pcbRead: int64) : int =
    if pv = 0L && cb > 0u then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjStream st ->
                let avail = if st.Position < st.Buffer.Size then st.Buffer.Size - st.Position else 0L
                let want = int64 cb
                let toRead = if want < avail then want else avail
                if toRead > 0L && st.Buffer.Ptr <> 0L then
                    copyMem pv (st.Buffer.Ptr + st.Position) toRead
                    st.Position <- st.Position + toRead
                if pcbRead <> 0L then write32 pcbRead (int toRead)
                if toRead < want then S_FALSE else S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private streamWrite (self: int64) (pv: int64) (cb: uint32) (pcbWritten: int64) : int =
    if pv = 0L && cb > 0u then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjStream st ->
                if not st.Writable then STG_E_ACCESSDENIED
                else
                    let count = int64 cb
                    let endPos = st.Position + count
                    if count > 0L && not (ensureOffHeapCapacity st.Buffer endPos) then E_OUTOFMEMORY
                    else
                        if count > 0L then
                            copyMem (st.Buffer.Ptr + st.Position) pv count
                            st.Position <- endPos
                            if endPos > st.Buffer.Size then st.Buffer.Size <- endPos
                        if pcbWritten <> 0L then write32 pcbWritten (int count)
                        S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private streamSeek (self: int64) (dlibMove: int64) (dwOrigin: uint32) (plibNewPosition: int64) : int =
    match getEntry self with
    | Some e ->
        match e.Payload with
        | ObjStream st ->
            let basePos =
                if dwOrigin = 0u then 0L             // STREAM_SEEK_SET
                elif dwOrigin = 1u then st.Position  // STREAM_SEEK_CUR
                elif dwOrigin = 2u then st.Buffer.Size // STREAM_SEEK_END
                else -1L
            if basePos < 0L then STG_E_INVALIDFUNCTION
            else
                let next = basePos + dlibMove
                if next < 0L then STG_E_INVALIDFUNCTION
                else
                    st.Position <- next
                    if plibNewPosition <> 0L then write64 plibNewPosition next
                    S_OK
        | _ -> E_INVALIDARG
    | None -> E_INVALIDARG

[<NativeCallable>]
let private streamSetSize (self: int64) (libNewSize: int64) : int =
    if libNewSize < 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjStream st ->
                if not st.Writable then STG_E_ACCESSDENIED
                elif not (ensureOffHeapCapacity st.Buffer libNewSize) then E_OUTOFMEMORY
                else
                    st.Buffer.Size <- libNewSize
                    S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private streamCommit (_self: int64) (_flags: uint32) : int = S_OK

[<NativeCallable>]
let private streamStat (self: int64) (pstatstg: int64) (_grfStatFlag: uint32) : int =
    if pstatstg = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjStream st ->
                zeroMem pstatstg 80L
                write32 (pstatstg + 8L) 2 // STGTY_STREAM = 2
                write64 (pstatstg + 16L) st.Buffer.Size
                S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private streamInitFromIStream (self: int64) (pIStream: int64) : int =
    if pIStream = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjStream st ->
                match readAllFromIStream pIStream with
                | Error hr -> hr
                | Ok buf ->
                    freeOffHeap st.Buffer
                    st.Buffer.Ptr <- buf.Ptr
                    st.Buffer.Size <- buf.Size
                    st.Buffer.Capacity <- buf.Capacity
                    st.Buffer.Owned <- buf.Owned
                    st.Position <- 0L
                    st.Writable <- true
                    S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private streamInitFromFilename (self: int64) (wzFileName: int64) (_dwAccessMode: uint32) : int =
    if wzFileName = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjStream st ->
                match readGrantedFileToOffHeap wzFileName with
                | Error hr -> hr
                | Ok buf ->
                    freeOffHeap st.Buffer
                    st.Buffer.Ptr <- buf.Ptr
                    st.Buffer.Size <- buf.Size
                    st.Buffer.Capacity <- buf.Capacity
                    st.Buffer.Owned <- buf.Owned
                    st.Position <- 0L
                    st.Writable <- false
                    S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private streamInitFromMemory (self: int64) (pbBuffer: int64) (cbBufferSize: uint32) : int =
    if pbBuffer = 0L || cbBufferSize = 0u then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjStream st ->
                freeOffHeap st.Buffer
                // Copy into our own off-heap VirtualAlloc buffer so stream stays valid & writable
                let buf = allocOffHeap (int64 cbBufferSize)
                if buf.Ptr = 0L then E_OUTOFMEMORY
                else
                    copyMem buf.Ptr pbBuffer (int64 cbBufferSize)
                    st.Buffer.Ptr <- buf.Ptr
                    st.Buffer.Size <- int64 cbBufferSize
                    st.Buffer.Capacity <- buf.Capacity
                    st.Buffer.Owned <- true
                    st.Position <- 0L
                    st.Writable <- true
                    S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private streamInitFromRegion (self: int64) (pIStream: int64) (ulOffset: int64) (ulMaxSize: int64) : int =
    if pIStream = 0L || ulOffset < 0L || ulMaxSize <= 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjStream st ->
                match readAllFromIStream pIStream with
                | Error hr -> hr
                | Ok allBuf ->
                    let avail = if ulOffset < allBuf.Size then allBuf.Size - ulOffset else 0L
                    let take = if ulMaxSize < avail then ulMaxSize else avail
                    let slice = allocOffHeap take
                    if slice.Ptr = 0L then
                        freeOffHeap allBuf
                        E_OUTOFMEMORY
                    else
                        if take > 0L then copyMem slice.Ptr (allBuf.Ptr + ulOffset) take
                        freeOffHeap allBuf
                        freeOffHeap st.Buffer
                        st.Buffer.Ptr <- slice.Ptr
                        st.Buffer.Size <- take
                        st.Buffer.Capacity <- slice.Capacity
                        st.Buffer.Owned <- true
                        st.Position <- 0L
                        st.Writable <- false
                        S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

// ---- IWICBitmapEncoder (13 slots) & IWICBitmapFrameEncode (14 slots) --------

[<NativeCallable>]
let private encInitialize (self: int64) (pIStream: int64) (_cacheOption: uint32) : int =
    if pIStream = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjEncoder enc ->
                if enc.Initialized then WINCODEC_ERR_WRONGSTATE
                else
                    let isOwn = comHeaderVtbl pIStream = vtblStream
                    let slot = if isOwn then comHeaderSlot pIStream else 0
                    if slot > 0 then let _ = addRefEntry slot in ()
                    else addRefForeignUnknown pIStream
                    enc.StreamPtr <- pIStream
                    enc.StreamSlot <- slot
                    enc.Initialized <- true
                    S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private encGetContainerFormat (self: int64) (pGuid: int64) : int =
    if pGuid = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjEncoder enc -> writeGuid pGuid (containerToGuid enc.Container); S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private encCreateNewFrame (self: int64) (ppIFrameEncode: int64) (ppIEncoderOptions: int64) : int =
    if ppIFrameEncode = 0L then E_POINTER
    else
        write64 ppIFrameEncode 0L
        if ppIEncoderOptions <> 0L then write64 ppIEncoderOptions 0L
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjEncoder enc ->
                if not enc.Initialized then WINCODEC_ERR_NOTINITIALIZED
                else
                    let encSlot = comHeaderSlot self
                    let _ = addRefEntry encSlot
                    let feState =
                        { EncoderSlot = encSlot
                          Initialized = false
                          Committed = false
                          Width = 0
                          Height = 0
                          Format = Bgra32
                          DpiXBits = DefaultDpi96Bits
                          DpiYBits = DefaultDpi96Bits
                          Pixels = emptyOffHeap ()
                          Stride = 0
                          LinesWritten = 0 }
                    let ptr = allocObject vtblFrameEncode KindFrameEncode (ObjFrameEncode feState)
                    if ptr = 0L then
                        let _ = releaseEntry encSlot
                        E_OUTOFMEMORY
                    else
                        write64 ppIFrameEncode ptr
                        S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private encCommit (self: int64) : int =
    match getEntry self with
    | Some e ->
        match e.Payload with
        | ObjEncoder enc ->
            if not enc.Initialized then WINCODEC_ERR_NOTINITIALIZED
            elif enc.Committed then WINCODEC_ERR_WRONGSTATE
            elif enc.EncodedData.Ptr = 0L || enc.EncodedData.Size <= 0L then WINCODEC_ERR_WRONGSTATE
            else
                let hr = writeAllToIStream enc.StreamPtr enc.EncodedData
                if hr = S_OK then enc.Committed <- true
                hr
        | _ -> E_INVALIDARG
    | None -> E_INVALIDARG

[<NativeCallable>]
let private feInitialize (self: int64) (_pOptions: int64) : int =
    match getEntry self with
    | Some e ->
        match e.Payload with
        | ObjFrameEncode fe ->
            if fe.Initialized then WINCODEC_ERR_WRONGSTATE
            else fe.Initialized <- true; S_OK
        | _ -> E_INVALIDARG
    | None -> E_INVALIDARG

[<NativeCallable>]
let private feSetSize (self: int64) (uiWidth: uint32) (uiHeight: uint32) : int =
    if uiWidth = 0u || uiHeight = 0u || uiWidth > 16384u || uiHeight > 16384u then
        WINCODEC_ERR_IMAGESIZEOUTOFRANGE
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjFrameEncode fe ->
                if not fe.Initialized then WINCODEC_ERR_NOTINITIALIZED
                else
                    fe.Width <- int uiWidth
                    fe.Height <- int uiHeight
                    S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private feSetResolution (self: int64) (dpiX: float) (dpiY: float) : int =
    match getEntry self with
    | Some e ->
        match e.Payload with
        | ObjFrameEncode fe ->
            if dpiX > 0.0 && dpiY > 0.0 then
                fe.DpiXBits <- BitConverter.DoubleToInt64Bits(dpiX)
                fe.DpiYBits <- BitConverter.DoubleToInt64Bits(dpiY)
                S_OK
            else E_INVALIDARG
        | _ -> E_INVALIDARG
    | None -> E_INVALIDARG

[<NativeCallable>]
let private feSetPixelFormat (self: int64) (pPixelFormat: int64) : int =
    if pPixelFormat = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjFrameEncode fe ->
                if not fe.Initialized then WINCODEC_ERR_NOTINITIALIZED
                else
                    let chosen =
                        match tryGuidToPixelFormat pPixelFormat with
                        | Some f -> f
                        | None -> Bgra32 // WIC negotiates closest supported pixel format!
                    fe.Format <- chosen
                    writeGuid pPixelFormat (pixelFormatToGuid chosen)
                    S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

let private ensureFrameEncodeBuffer (fe: FrameEncodeState) : bool =
    if fe.Pixels.Ptr <> 0L then true
    elif fe.Width <= 0 || fe.Height <= 0 then false
    else
        let stride = fe.Width * bytesPerPixel fe.Format
        let bytes = int64 stride * int64 fe.Height
        let buf = allocOffHeap bytes
        if buf.Ptr = 0L then false
        else
            fe.Pixels <- buf
            fe.Stride <- stride
            true

[<NativeCallable>]
let private feWritePixels (self: int64) (lineCount: uint32) (cbStride: uint32) (cbBufferSize: uint32) (pbPixels: int64) : int =
    if pbPixels = 0L || lineCount = 0u then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjFrameEncode fe ->
                let lines = int lineCount
                if not fe.Initialized || fe.Width <= 0 || fe.Height <= 0 then WINCODEC_ERR_NOTINITIALIZED
                elif fe.LinesWritten + lines > fe.Height then WINCODEC_ERR_VALUEOUTOFRANGE
                elif not (ensureFrameEncodeBuffer fe) then E_OUTOFMEMORY
                else
                    let rowBytes = int64 fe.Stride
                    let inStride = int64 cbStride
                    let needed = if lines = 1 then rowBytes else int64 (lines - 1) * inStride + rowBytes
                    if inStride < rowBytes || int64 cbBufferSize < needed then
                        WINCODEC_ERR_INSUFFICIENTBUFFER
                    else
                        for r in 0 .. lines - 1 do
                            let src = pbPixels + int64 r * inStride
                            let dst = fe.Pixels.Ptr + int64 (fe.LinesWritten + r) * rowBytes
                            copyMem dst src rowBytes
                        fe.LinesWritten <- fe.LinesWritten + lines
                        S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private feWriteSource (self: int64) (pIBitmapSource: int64) (prc: int64) : int =
    if pIBitmapSource = 0L then E_INVALIDARG
    else
        match getEntry self with
        | Some e ->
            match e.Payload with
            | ObjFrameEncode fe ->
                if not fe.Initialized then WINCODEC_ERR_NOTINITIALIZED
                else
                    let v = comHeaderVtbl pIBitmapSource
                    let isOwn = (v = vtblFrameDecode || v = vtblBitmap || v = vtblConverter)
                    let srcSlot = if isOwn then comHeaderSlot pIBitmapSource else 0
                    match getSourceMetrics pIBitmapSource srcSlot with
                    | Error hr -> hr
                    | Ok (sw, sh, _, _, _) ->
                        let rw, rh =
                            if prc = 0L then sw, sh else read32 (prc + 8L), read32 (prc + 12L)
                        if fe.Width = 0 || fe.Height = 0 then
                            fe.Width <- rw
                            fe.Height <- rh
                        if not (ensureFrameEncodeBuffer fe) then E_OUTOFMEMORY
                        else
                            let hr = copySourceAs pIBitmapSource srcSlot fe.Format prc fe.Stride (int fe.Pixels.Size) fe.Pixels.Ptr
                            if hr = S_OK then fe.LinesWritten <- fe.Height
                            hr
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private feCommit (self: int64) : int =
    match getEntry self with
    | Some e ->
        match e.Payload with
        | ObjFrameEncode fe ->
            if not fe.Initialized || fe.Pixels.Ptr = 0L || fe.LinesWritten < fe.Height then
                WINCODEC_ERR_WRONGSTATE
            elif fe.Committed then WINCODEC_ERR_WRONGSTATE
            else
                match getEntryBySlot fe.EncoderSlot with
                | Some ee ->
                    match ee.Payload with
                    | ObjEncoder enc ->
                        let encoded =
                            match enc.Container with
                            | ContainerPng -> encodePngToOffHeap fe.Pixels.Ptr fe.Stride fe.Width fe.Height fe.Format
                            | ContainerBmp -> encodeBmpToOffHeap fe.Pixels.Ptr fe.Stride fe.Width fe.Height fe.Format
                            | ContainerJpeg -> encodeJpegToOffHeap fe.Pixels.Ptr fe.Stride fe.Width fe.Height fe.Format
                            | _ -> emptyOffHeap ()
                        if encoded.Ptr = 0L then E_FAIL
                        else
                            freeOffHeap enc.EncodedData
                            enc.EncodedData <- encoded
                            fe.Committed <- true
                            S_OK
                    | _ -> E_FAIL
                | None -> E_FAIL
        | _ -> E_INVALIDARG
    | None -> E_INVALIDARG

// ---- IWICImagingFactory (28 slots) ------------------------------------------

let private createDecoderFromBuffer (rawBuf: OffHeapBuffer) (expected: ContainerKind) (ppDecoder: int64) : int =
    let res = decodeOffHeapToFrames rawBuf.Ptr rawBuf.Size expected
    freeOffHeap rawBuf
    match res with
    | Error hr -> hr
    | Ok (kind, frames) ->
        let state = { Container = kind; Initialized = true; Frames = frames }
        let ptr = allocObject vtblDecoder KindDecoder (ObjDecoder state)
        if ptr = 0L then
            for i in 0 .. frames.Count - 1 do releaseStore frames.[i]
            E_OUTOFMEMORY
        else
            write64 ppDecoder ptr
            S_OK

[<NativeCallable>]
let private facCreateDecoderFromFilename (_self: int64) (wzFilename: int64) (_pVendor: int64)
                                         (_dwAccess: uint32) (_metaOpts: uint32) (ppDecoder: int64) : int =
    if ppDecoder = 0L then E_POINTER
    else
        write64 ppDecoder 0L
        match readGrantedFileToOffHeap wzFilename with
        | Error hr -> hr
        | Ok rawBuf -> createDecoderFromBuffer rawBuf ContainerUnknown ppDecoder

[<NativeCallable>]
let private facCreateDecoderFromStream (_self: int64) (pIStream: int64) (_pVendor: int64)
                                       (_metaOpts: uint32) (ppDecoder: int64) : int =
    if ppDecoder = 0L then E_POINTER
    else
        write64 ppDecoder 0L
        match readAllFromIStream pIStream with
        | Error hr -> hr
        | Ok rawBuf -> createDecoderFromBuffer rawBuf ContainerUnknown ppDecoder

[<NativeCallable>]
let private facCreateDecoder (_self: int64) (guidContainer: int64) (_pVendor: int64) (ppDecoder: int64) : int =
    if ppDecoder = 0L then E_POINTER
    else
        write64 ppDecoder 0L
        match tryGuidToContainer guidContainer with
        | None -> WINCODEC_ERR_COMPONENTNOTFOUND
        | Some kind ->
            let state = { Container = kind; Initialized = false; Frames = ResizeArray<PixelStore>() }
            let ptr = allocObject vtblDecoder KindDecoder (ObjDecoder state)
            if ptr = 0L then E_OUTOFMEMORY
            else write64 ppDecoder ptr; S_OK

[<NativeCallable>]
let private facCreateEncoder (_self: int64) (guidContainer: int64) (_pVendor: int64) (ppEncoder: int64) : int =
    if ppEncoder = 0L then E_POINTER
    else
        write64 ppEncoder 0L
        match tryGuidToContainer guidContainer with
        | Some (ContainerPng as k) | Some (ContainerBmp as k) | Some (ContainerJpeg as k) ->
            let state =
                { Container = k
                  Initialized = false
                  Committed = false
                  StreamPtr = 0L
                  StreamSlot = 0
                  EncodedData = emptyOffHeap () }
            let ptr = allocObject vtblEncoder KindEncoder (ObjEncoder state)
            if ptr = 0L then E_OUTOFMEMORY
            else write64 ppEncoder ptr; S_OK
        | _ -> WINCODEC_ERR_COMPONENTNOTFOUND

[<NativeCallable>]
let private facCreateFormatConverter (_self: int64) (ppConv: int64) : int =
    if ppConv = 0L then E_POINTER
    else
        write64 ppConv 0L
        let state = { Initialized = false; SourcePtr = 0L; SourceSlot = 0; DstFormat = Bgra32 }
        let ptr = allocObject vtblConverter KindConverter (ObjConverter state)
        if ptr = 0L then E_OUTOFMEMORY
        else write64 ppConv ptr; S_OK

[<NativeCallable>]
let private facCreateStream (_self: int64) (ppStream: int64) : int =
    if ppStream = 0L then E_POINTER
    else
        write64 ppStream 0L
        let state = { Buffer = emptyOffHeap (); Position = 0L; Writable = true; ForeignStream = 0L }
        let ptr = allocObject vtblStream KindStream (ObjStream state)
        if ptr = 0L then E_OUTOFMEMORY
        else write64 ppStream ptr; S_OK

[<NativeCallable>]
let private facCreateBitmap (_self: int64) (uiWidth: uint32) (uiHeight: uint32) (pixelFormat: int64)
                            (_option: uint32) (ppBitmap: int64) : int =
    if ppBitmap = 0L then E_POINTER
    else
        write64 ppBitmap 0L
        if uiWidth = 0u || uiHeight = 0u || uiWidth > 16384u || uiHeight > 16384u || pixelFormat = 0L then
            E_INVALIDARG
        else
            match tryGuidToPixelFormat pixelFormat with
            | None -> WINCODEC_ERR_UNSUPPORTEDPIXELFORMAT
            | Some fmt ->
                let w = int uiWidth
                let h = int uiHeight
                let stride = w * bytesPerPixel fmt
                let bytes = int64 stride * int64 h
                let buf = allocOffHeap bytes
                if buf.Ptr = 0L then E_OUTOFMEMORY
                else
                    let store =
                        { Width = w; Height = h; Stride = stride; Format = fmt; Pixels = buf
                          DpiXBits = DefaultDpi96Bits; DpiYBits = DefaultDpi96Bits; RefCount = 1 }
                    let ptr = allocObject vtblBitmap KindBitmap (ObjBitmap { Store = store; ReadLocks = 0; WriteLocked = false })
                    if ptr = 0L then releaseStore store; E_OUTOFMEMORY
                    else write64 ppBitmap ptr; S_OK

[<NativeCallable>]
let private facCreateBitmapFromSource (_self: int64) (piSource: int64) (_option: uint32) (ppBitmap: int64) : int =
    if ppBitmap = 0L then E_POINTER
    else
        write64 ppBitmap 0L
        if piSource = 0L then E_INVALIDARG
        else
            let v = comHeaderVtbl piSource
            let isOwn = (v = vtblFrameDecode || v = vtblBitmap || v = vtblConverter)
            let srcSlot = if isOwn then comHeaderSlot piSource else 0
            match getSourceMetrics piSource srcSlot with
            | Error hr -> hr
            | Ok (w, h, fmt, dx, dy) ->
                let stride = w * bytesPerPixel fmt
                let bytes = int64 stride * int64 h
                let buf = allocOffHeap bytes
                if buf.Ptr = 0L then E_OUTOFMEMORY
                else
                    let hr = copySourceAs piSource srcSlot fmt 0L stride (int bytes) buf.Ptr
                    if hr <> S_OK then freeOffHeap buf; hr
                    else
                        let store =
                            { Width = w; Height = h; Stride = stride; Format = fmt; Pixels = buf
                              DpiXBits = dx; DpiYBits = dy; RefCount = 1 }
                        let ptr = allocObject vtblBitmap KindBitmap (ObjBitmap { Store = store; ReadLocks = 0; WriteLocked = false })
                        if ptr = 0L then releaseStore store; E_OUTOFMEMORY
                        else write64 ppBitmap ptr; S_OK

[<NativeCallable>]
let private facCreateBitmapFromSourceRect (_self: int64) (piSource: int64) (x: uint32) (y: uint32)
                                          (width: uint32) (height: uint32) (ppBitmap: int64) : int =
    if ppBitmap = 0L then E_POINTER
    else
        write64 ppBitmap 0L
        if piSource = 0L || width = 0u || height = 0u then E_INVALIDARG
        else
            let v = comHeaderVtbl piSource
            let isOwn = (v = vtblFrameDecode || v = vtblBitmap || v = vtblConverter)
            let srcSlot = if isOwn then comHeaderSlot piSource else 0
            match getSourceMetrics piSource srcSlot with
            | Error hr -> hr
            | Ok (_, _, fmt, dx, dy) ->
                let w = int width
                let h = int height
                let stride = w * bytesPerPixel fmt
                let bytes = int64 stride * int64 h
                let buf = allocOffHeap bytes
                let rectBuf = allocOffHeap 16L
                if buf.Ptr = 0L || rectBuf.Ptr = 0L then
                    freeOffHeap buf; freeOffHeap rectBuf; E_OUTOFMEMORY
                else
                    write32 rectBuf.Ptr (int x)
                    write32 (rectBuf.Ptr + 4L) (int y)
                    write32 (rectBuf.Ptr + 8L) w
                    write32 (rectBuf.Ptr + 12L) h
                    let hr = copySourceAs piSource srcSlot fmt rectBuf.Ptr stride (int bytes) buf.Ptr
                    freeOffHeap rectBuf
                    if hr <> S_OK then freeOffHeap buf; hr
                    else
                        let store =
                            { Width = w; Height = h; Stride = stride; Format = fmt; Pixels = buf
                              DpiXBits = dx; DpiYBits = dy; RefCount = 1 }
                        let ptr = allocObject vtblBitmap KindBitmap (ObjBitmap { Store = store; ReadLocks = 0; WriteLocked = false })
                        if ptr = 0L then releaseStore store; E_OUTOFMEMORY
                        else write64 ppBitmap ptr; S_OK

[<NativeCallable>]
let private facCreateBitmapFromMemory (_self: int64) (uiWidth: uint32) (uiHeight: uint32) (pixelFormat: int64)
                                      (cbStride: uint32) (cbBufferSize: uint32) (pbBuffer: int64) (ppBitmap: int64) : int =
    if ppBitmap = 0L then E_POINTER
    else
        write64 ppBitmap 0L
        if uiWidth = 0u || uiHeight = 0u || uiWidth > 16384u || uiHeight > 16384u || pixelFormat = 0L || pbBuffer = 0L then
            E_INVALIDARG
        else
            match tryGuidToPixelFormat pixelFormat with
            | None -> WINCODEC_ERR_UNSUPPORTEDPIXELFORMAT
            | Some fmt ->
                let w = int uiWidth
                let h = int uiHeight
                let rowBytes = int64 w * int64 (bytesPerPixel fmt)
                let inStride = int64 cbStride
                let needed = if h = 1 then rowBytes else int64 (h - 1) * inStride + rowBytes
                if inStride < rowBytes || int64 cbBufferSize < needed then
                    WINCODEC_ERR_INSUFFICIENTBUFFER
                else
                    let dstStride = int rowBytes
                    let dstBytes = rowBytes * int64 h
                    let buf = allocOffHeap dstBytes
                    if buf.Ptr = 0L then E_OUTOFMEMORY
                    else
                        for row in 0 .. h - 1 do
                            copyMem (buf.Ptr + int64 row * rowBytes) (pbBuffer + int64 row * inStride) rowBytes
                        let store =
                            { Width = w; Height = h; Stride = dstStride; Format = fmt; Pixels = buf
                              DpiXBits = DefaultDpi96Bits; DpiYBits = DefaultDpi96Bits; RefCount = 1 }
                        let ptr = allocObject vtblBitmap KindBitmap (ObjBitmap { Store = store; ReadLocks = 0; WriteLocked = false })
                        if ptr = 0L then releaseStore store; E_OUTOFMEMORY
                        else write64 ppBitmap ptr; S_OK

// ---- Lazy Vtable Initialization (100% Pure F# via nativeFunctionPointer!) ---

let private setSlot (vtbl: int64) (idx: int) (fnPtr: int64) : unit =
    write64 (vtbl + int64 idx * 8L) fnPtr

let ensureWicVtables () : unit =
    if vtblFactory = 0L then
        let page = allocNativePages 4096L
        if page <> 0L then
            let qi = nativeFnPtr wicQueryInterface
            let ar = nativeFnPtr wicAddRef
            let rl = nativeFnPtr wicRelease
            let s1 = nativeFnPtr stubNotImpl1
            let s2 = nativeFnPtr stubNotImpl2
            let s3 = nativeFnPtr stubNotImpl3
            let s4 = nativeFnPtr stubNotImpl4
            let s5 = nativeFnPtr stubNotImpl5

            // 1. IWICImagingFactory (28 slots = 224 bytes) at +0
            let vf = page
            setSlot vf 0 qi; setSlot vf 1 ar; setSlot vf 2 rl
            setSlot vf 3 (nativeFnPtr facCreateDecoderFromFilename)
            setSlot vf 4 (nativeFnPtr facCreateDecoderFromStream)
            setSlot vf 5 s5 // CreateDecoderFromFileHandle
            setSlot vf 6 s3 // CreateComponentInfo
            setSlot vf 7 (nativeFnPtr facCreateDecoder)
            setSlot vf 8 (nativeFnPtr facCreateEncoder)
            setSlot vf 9 s2 // CreatePalette
            setSlot vf 10 (nativeFnPtr facCreateFormatConverter)
            setSlot vf 11 s2 // CreateBitmapScaler
            setSlot vf 12 s2 // CreateBitmapClipper
            setSlot vf 13 s2 // CreateBitmapFlipRotator
            setSlot vf 14 (nativeFnPtr facCreateStream)
            setSlot vf 15 s2 // CreateColorContext
            setSlot vf 16 s2 // CreateColorTransformer
            setSlot vf 17 (nativeFnPtr facCreateBitmap)
            setSlot vf 18 (nativeFnPtr facCreateBitmapFromSource)
            setSlot vf 19 (nativeFnPtr facCreateBitmapFromSourceRect)
            setSlot vf 20 (nativeFnPtr facCreateBitmapFromMemory)
            setSlot vf 21 s5 // CreateBitmapFromHBITMAP
            setSlot vf 22 s3 // CreateBitmapFromHICON
            setSlot vf 23 s4 // CreateComponentEnumerator
            setSlot vf 24 s3 // CreateFastMetadataEncoderFromDecoder
            setSlot vf 25 s3 // CreateFastMetadataEncoderFromFrameDecode
            setSlot vf 26 s4 // CreateQueryWriter
            setSlot vf 27 s4 // CreateQueryWriterFromReader
            vtblFactory <- vf

            // 2. IWICBitmapDecoder (14 slots = 112 bytes) at +256
            let vd = page + 256L
            setSlot vd 0 qi; setSlot vd 1 ar; setSlot vd 2 rl
            setSlot vd 3 (nativeFnPtr decQueryCapability)
            setSlot vd 4 (nativeFnPtr decInitialize)
            setSlot vd 5 (nativeFnPtr decGetContainerFormat)
            setSlot vd 6 s2 // GetDecoderInfo
            setSlot vd 7 (nativeFnPtr sourceCopyPalette)
            setSlot vd 8 s2 // GetMetadataQueryReader
            setSlot vd 9 s2 // GetPreview
            setSlot vd 10 (nativeFnPtr frameDecodeGetColorContexts)
            setSlot vd 11 s2 // GetThumbnail
            setSlot vd 12 (nativeFnPtr decGetFrameCount)
            setSlot vd 13 (nativeFnPtr decGetFrame)
            vtblDecoder <- vd

            // 3. IWICBitmapFrameDecode (11 slots = 88 bytes) at +384
            let vfd = page + 384L
            setSlot vfd 0 qi; setSlot vfd 1 ar; setSlot vfd 2 rl
            setSlot vfd 3 (nativeFnPtr sourceGetSize)
            setSlot vfd 4 (nativeFnPtr sourceGetPixelFormat)
            setSlot vfd 5 (nativeFnPtr sourceGetResolution)
            setSlot vfd 6 (nativeFnPtr sourceCopyPalette)
            setSlot vfd 7 (nativeFnPtr sourceCopyPixels)
            setSlot vfd 8 s2 // GetMetadataQueryReader
            setSlot vfd 9 (nativeFnPtr frameDecodeGetColorContexts)
            setSlot vfd 10 s2 // GetThumbnail
            vtblFrameDecode <- vfd

            // 4. IWICFormatConverter (10 slots = 80 bytes) at +480
            let vc = page + 480L
            setSlot vc 0 qi; setSlot vc 1 ar; setSlot vc 2 rl
            setSlot vc 3 (nativeFnPtr convGetSize)
            setSlot vc 4 (nativeFnPtr convGetPixelFormat)
            setSlot vc 5 (nativeFnPtr convGetResolution)
            setSlot vc 6 (nativeFnPtr sourceCopyPalette)
            setSlot vc 7 (nativeFnPtr convCopyPixels)
            setSlot vc 8 (nativeFnPtr convInitialize)
            setSlot vc 9 (nativeFnPtr convCanConvert)
            vtblConverter <- vc

            // 5. IWICBitmap (11 slots = 88 bytes) at +576
            let vb = page + 576L
            setSlot vb 0 qi; setSlot vb 1 ar; setSlot vb 2 rl
            setSlot vb 3 (nativeFnPtr sourceGetSize)
            setSlot vb 4 (nativeFnPtr sourceGetPixelFormat)
            setSlot vb 5 (nativeFnPtr sourceGetResolution)
            setSlot vb 6 (nativeFnPtr sourceCopyPalette)
            setSlot vb 7 (nativeFnPtr sourceCopyPixels)
            setSlot vb 8 (nativeFnPtr bmpLock)
            setSlot vb 9 s2 // SetPalette
            setSlot vb 10 (nativeFnPtr bmpSetResolution)
            vtblBitmap <- vb

            // 6. IWICBitmapLock (7 slots = 56 bytes) at +672
            let vl = page + 672L
            setSlot vl 0 qi; setSlot vl 1 ar; setSlot vl 2 rl
            setSlot vl 3 (nativeFnPtr lockGetSize)
            setSlot vl 4 (nativeFnPtr lockGetStride)
            setSlot vl 5 (nativeFnPtr lockGetDataPointer)
            setSlot vl 6 (nativeFnPtr lockGetPixelFormat)
            vtblBitmapLock <- vl

            // 7. IWICStream (18 slots = 144 bytes) at +736
            let vs = page + 736L
            setSlot vs 0 qi; setSlot vs 1 ar; setSlot vs 2 rl
            setSlot vs 3 (nativeFnPtr streamRead)
            setSlot vs 4 (nativeFnPtr streamWrite)
            setSlot vs 5 (nativeFnPtr streamSeek)
            setSlot vs 6 (nativeFnPtr streamSetSize)
            setSlot vs 7 s5 // CopyTo
            setSlot vs 8 (nativeFnPtr streamCommit)
            setSlot vs 9 s1 // Revert
            setSlot vs 10 s4 // LockRegion
            setSlot vs 11 s4 // UnlockRegion
            setSlot vs 12 (nativeFnPtr streamStat)
            setSlot vs 13 s2 // Clone
            setSlot vs 14 (nativeFnPtr streamInitFromIStream)
            setSlot vs 15 (nativeFnPtr streamInitFromFilename)
            setSlot vs 16 (nativeFnPtr streamInitFromMemory)
            setSlot vs 17 (nativeFnPtr streamInitFromRegion)
            vtblStream <- vs

            // 8. IWICBitmapEncoder (13 slots = 104 bytes) at +896
            let ve = page + 896L
            setSlot ve 0 qi; setSlot ve 1 ar; setSlot ve 2 rl
            setSlot ve 3 (nativeFnPtr encInitialize)
            setSlot ve 4 (nativeFnPtr encGetContainerFormat)
            setSlot ve 5 s2 // GetEncoderInfo
            setSlot ve 6 s3 // SetColorContexts
            setSlot ve 7 s2 // SetPalette
            setSlot ve 8 s2 // SetThumbnail
            setSlot ve 9 s2 // SetPreview
            setSlot ve 10 (nativeFnPtr encCreateNewFrame)
            setSlot ve 11 (nativeFnPtr encCommit)
            setSlot ve 12 s2 // GetMetadataQueryWriter
            vtblEncoder <- ve

            // 9. IWICBitmapFrameEncode (14 slots = 112 bytes) at +1024
            let vfe = page + 1024L
            setSlot vfe 0 qi; setSlot vfe 1 ar; setSlot vfe 2 rl
            setSlot vfe 3 (nativeFnPtr feInitialize)
            setSlot vfe 4 (nativeFnPtr feSetSize)
            setSlot vfe 5 (nativeFnPtr feSetResolution)
            setSlot vfe 6 (nativeFnPtr feSetPixelFormat)
            setSlot vfe 7 s3 // SetColorContexts
            setSlot vfe 8 s2 // SetPalette
            setSlot vfe 9 s2 // SetThumbnail
            setSlot vfe 10 (nativeFnPtr feWritePixels)
            setSlot vfe 11 (nativeFnPtr feWriteSource)
            setSlot vfe 12 (nativeFnPtr feCommit)
            setSlot vfe 13 s2 // GetMetadataQueryWriter
            vtblFrameEncode <- vfe

/// Create an IWICImagingFactory COM instance (used by WICCreateImagingFactory_Proxy & DllGetClassObject).
let createWicImagingFactory (riid: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        write64 ppv 0L
        if riid <> 0L
           && not (guidEquals riid IID_IUnknown)
           && not (guidEquals riid IID_IWICImagingFactory)
           && not (guidEquals riid IID_IWICImagingFactory2) then
            E_NOINTERFACE
        else
            ensureWicVtables ()
            if vtblFactory = 0L then E_OUTOFMEMORY
            else
                let ptr = allocObject vtblFactory KindFactory ObjFactory
                if ptr = 0L then E_OUTOFMEMORY
                else
                    write64 ppv ptr
                    S_OK

// ---- Public Win64 DLL Exports -----------------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_WICCreateImagingFactory_Proxy")>]
let wicCreateImagingFactoryProxy (_sdkVersion: uint32) (ppFactory: int64) : int =
    createWicImagingFactory 0L ppFactory

[<UnmanagedCallersOnly(EntryPoint = "RbtWicSetFileGrant")>]
let rbtWicSetFileGrant (pathW: int64) : int =
    if pathW = 0L then E_INVALIDARG
    else
        grantWicFilePath (readWideString pathW 4096)
        S_OK

[<UnmanagedCallersOnly(EntryPoint = "RbtWicClearFileGrants")>]
let rbtWicClearFileGrants () : int =
    clearWicFileGrants ()
    S_OK

[<UnmanagedCallersOnly(EntryPoint = "RbtWicOffHeapLiveCount")>]
let rbtWicOffHeapLiveCount () : int64 =
    getOffHeapLiveCount ()

[<UnmanagedCallersOnly(EntryPoint = "RbtWicOffHeapLiveBytes")>]
let rbtWicOffHeapLiveBytes () : int64 =
    getOffHeapLiveBytes ()
