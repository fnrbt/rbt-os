/// Pure-F# DirectWrite (`dwrite.dll`) inside `rbt_nt.dll`, backed directly by
/// `Rbt.OpenType` (`Binary`, `Tables`, `Cmap`, `Glyf`, `Outline`) for real OpenType
/// font parsing, glyph metrics, pair kerning, shaping, word wrapping, hit testing,
/// and analytic anti-aliased TrueType outline rasterization.
///
/// Direct unified-heap integration: `D2D1.fs` calls `tryGetManagedTextLayout` and
/// `tryGetManagedTextFormat` to read `IDWriteTextLayout` / `IDWriteTextFormat`
/// directly inside `rbt_nt.dll` with zero serialization or marshaling!
module Rbt.Nt.DWrite

open System
open System.Runtime.InteropServices
open Rbt.OpenType.Binary
open Rbt.OpenType.Tables
open Rbt.OpenType.Cmap
open Rbt.OpenType.Glyf
open Rbt.OpenType.Outline
open Rbt.Nt.D2dNativeMem

// ---- DirectWrite IIDs (exact dwrite.h GUIDs) --------------------------------

let IID_IDWriteFactory          = makeGuid 0xb859ee5au 0xd838us 0x4b5bus 0xa2uy 0xe8uy 0x1auy 0xdcuy 0x7duy 0x93uy 0xdbuy 0x48uy
let IID_IDWriteFontCollection   = makeGuid 0xa84cee02u 0x3eeaus 0x4eeeus 0xa8uy 0x27uy 0x87uy 0xc1uy 0xa0uy 0x2auy 0x0fuy 0xccuy
let IID_IDWriteFontList         = makeGuid 0x1a0d8438u 0x1d97us 0x4ec1us 0xaeuy 0xf9uy 0xa2uy 0xfbuy 0x86uy 0xeduy 0x6auy 0xcbuy
let IID_IDWriteFontFamily       = makeGuid 0xda20d8efu 0x812aus 0x4c43us 0x98uy 0x02uy 0x62uy 0xecuy 0x4auy 0xbduy 0x7auy 0xdduy
let IID_IDWriteLocalizedStrings = makeGuid 0x08256209u 0x099aus 0x4b34us 0xb8uy 0x6duy 0xc2uy 0x2buy 0x11uy 0x0euy 0x77uy 0x71uy
let IID_IDWriteFont             = makeGuid 0xacd16696u 0x8c14us 0x4f5dus 0x87uy 0x7euy 0xfeuy 0x3fuy 0xc1uy 0xd3uy 0x27uy 0x37uy
let IID_IDWriteFontFace         = makeGuid 0x5f49804du 0x7024us 0x4d43us 0xbfuy 0xa9uy 0xd2uy 0x59uy 0x84uy 0xf5uy 0x38uy 0x49uy
let IID_IDWriteFontFile         = makeGuid 0x739d886au 0xcef5us 0x47dcus 0x87uy 0x69uy 0x1auy 0x8buy 0x41uy 0xbeuy 0xbbuy 0xb0uy
let IID_IDWriteTextFormat       = makeGuid 0x9c906818u 0x31d7us 0x4fd3us 0xa1uy 0x51uy 0x7cuy 0x5euy 0x22uy 0x5duy 0xb5uy 0x5auy
let IID_IDWriteTextLayout       = makeGuid 0x53737037u 0x6d14us 0x410bus 0x9buy 0xfeuy 0x0buy 0x18uy 0x2buy 0xb7uy 0x09uy 0x61uy
let IID_IDWriteFontFileStream   = makeGuid 0x6d4865feu 0x0ab8us 0x4d91us 0x8fuy 0x62uy 0x5duy 0xd6uy 0xbeuy 0x34uy 0xa3uy 0xe0uy
let IID_IDWriteFontFileLoader   = makeGuid 0x727cad4eu 0xd6afus 0x4c9eus 0x8auy 0x08uy 0xd6uy 0x95uy 0xb1uy 0x1cuy 0xaauy 0x49uy
let IID_IDWriteLocalFontFileLoader = makeGuid 0xb2d9f3ecu 0xc9feus 0x4a11us 0xa2uy 0xecuy 0xd8uy 0x62uy 0x08uy 0xf7uy 0xc0uy 0xa2uy
let IID_IDWriteRenderingParams  = makeGuid 0x2f0da53au 0x2addus 0x47cdus 0x82uy 0xeeuy 0xd9uy 0xecuy 0x34uy 0x68uy 0x8euy 0x75uy
let IID_IDWriteGlyphRunAnalysis = makeGuid 0x7d97dbf7u 0xe085us 0x42d4us 0x81uy 0xe3uy 0x6auy 0x88uy 0x3buy 0xdeuy 0xd1uy 0x18uy

#if RBT_NT
[<CompilerIntrinsic("call_raw1")>]
let private dwCallRaw1 (fn: int64) (a: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("call_raw2")>]
let private dwCallRaw2 (fn: int64) (a: int64) (b: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("call_raw4")>]
let private dwCallRaw4 (fn: int64) (a: int64) (b: int64) (c: int64) (d: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("call_raw5")>]
let private dwCallRaw5 (fn: int64) (a: int64) (b: int64) (c: int64) (d: int64) (e: int64) : int64 = failwith "intrinsic"
#else
let private dwCallRaw1 (_fn: int64) (_a: int64) : int64 = 0L
let private dwCallRaw2 (_fn: int64) (_a: int64) (_b: int64) : int64 = 0L
let private dwCallRaw4 (_fn: int64) (_a: int64) (_b: int64) (_c: int64) (_d: int64) : int64 = 0L
let private dwCallRaw5 (_fn: int64) (_a: int64) (_b: int64) (_c: int64) (_d: int64) (_e: int64) : int64 = 0L
#endif

let [<Literal>] DWRITE_TEXTURE_ALIASED_1x1 = 0
let [<Literal>] DWRITE_TEXTURE_CLEARTYPE_3x1 = 1
let [<Literal>] DWRITE_PIXEL_GEOMETRY_RGB = 1
let [<Literal>] DWRITE_RENDERING_MODE_NATURAL_SYMMETRIC = 5

// ---- DirectWrite Enums ------------------------------------------------------

let [<Literal>] DWRITE_FONT_WEIGHT_NORMAL = 400
let [<Literal>] DWRITE_FONT_WEIGHT_BOLD = 700
let [<Literal>] DWRITE_FONT_STYLE_NORMAL = 0
let [<Literal>] DWRITE_FONT_STYLE_OBLIQUE = 1
let [<Literal>] DWRITE_FONT_STYLE_ITALIC = 2
let [<Literal>] DWRITE_FONT_STRETCH_NORMAL = 5

let [<Literal>] DWRITE_TEXT_ALIGNMENT_LEADING = 0
let [<Literal>] DWRITE_TEXT_ALIGNMENT_TRAILING = 1
let [<Literal>] DWRITE_TEXT_ALIGNMENT_CENTER = 2
let [<Literal>] DWRITE_TEXT_ALIGNMENT_JUSTIFIED = 3

let [<Literal>] DWRITE_PARAGRAPH_ALIGNMENT_NEAR = 0
let [<Literal>] DWRITE_PARAGRAPH_ALIGNMENT_FAR = 1
let [<Literal>] DWRITE_PARAGRAPH_ALIGNMENT_CENTER = 2

let [<Literal>] DWRITE_WORD_WRAPPING_WRAP = 0
let [<Literal>] DWRITE_WORD_WRAPPING_NO_WRAP = 1
let [<Literal>] DWRITE_WORD_WRAPPING_EMERGENCY_BREAK = 2
let [<Literal>] DWRITE_WORD_WRAPPING_WHOLE_WORD = 3
let [<Literal>] DWRITE_WORD_WRAPPING_CHARACTER = 4

let [<Literal>] DWRITE_FONT_FACE_TYPE_TRUETYPE = 1

// ---- Built-in Crisp 8x12 Fallback Bitmap (used only when no .ttf loaded) ----

let private fallbackGlyph8x12 : byte[] =
    [|
        // 32 ' '
        0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
        // 33 '!'
        0x00uy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x00uy; 0x18uy; 0x18uy; 0x00uy; 0x00uy
        // 34 '"'
        0x00uy; 0x66uy; 0x66uy; 0x66uy; 0x24uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
        // 35 '#'
        0x00uy; 0x36uy; 0x36uy; 0x7Fuy; 0x36uy; 0x36uy; 0x7Fuy; 0x36uy; 0x36uy; 0x00uy; 0x00uy; 0x00uy
        // 36 '$'
        0x18uy; 0x3Euy; 0x60uy; 0x60uy; 0x3Cuy; 0x06uy; 0x06uy; 0x7Cuy; 0x18uy; 0x18uy; 0x00uy; 0x00uy
        // 37 '%'
        0x00uy; 0x62uy; 0x64uy; 0x08uy; 0x10uy; 0x20uy; 0x4Cuy; 0x8Cuy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
        // 38 '&'
        0x00uy; 0x38uy; 0x6Cuy; 0x6Cuy; 0x38uy; 0x76uy; 0xDCuy; 0xCCuy; 0x76uy; 0x00uy; 0x00uy; 0x00uy
        // 39 '\''
        0x00uy; 0x18uy; 0x18uy; 0x30uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
        // 40 '('
        0x00uy; 0x0Cuy; 0x18uy; 0x30uy; 0x30uy; 0x30uy; 0x30uy; 0x18uy; 0x0Cuy; 0x00uy; 0x00uy; 0x00uy
        // 41 ')'
        0x00uy; 0x30uy; 0x18uy; 0x0Cuy; 0x0Cuy; 0x0Cuy; 0x0Cuy; 0x18uy; 0x30uy; 0x00uy; 0x00uy; 0x00uy
        // 42 '*'
        0x00uy; 0x00uy; 0x66uy; 0x3Cuy; 0xFFuy; 0x3Cuy; 0x66uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
        // 43 '+'
        0x00uy; 0x00uy; 0x18uy; 0x18uy; 0x7Euy; 0x18uy; 0x18uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
        // 44 ','
        0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x18uy; 0x18uy; 0x30uy; 0x00uy; 0x00uy
        // 45 '-'
        0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x7Euy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
        // 46 '.'
        0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x18uy; 0x18uy; 0x00uy; 0x00uy; 0x00uy
        // 47 '/'
        0x00uy; 0x02uy; 0x04uy; 0x08uy; 0x10uy; 0x20uy; 0x40uy; 0x80uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
        // 48..57 '0'..'9'
        0x00uy; 0x3Cuy; 0x66uy; 0x6Euy; 0x76uy; 0x66uy; 0x66uy; 0x66uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x18uy; 0x38uy; 0x78uy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x7Euy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x3Cuy; 0x66uy; 0x06uy; 0x0Cuy; 0x18uy; 0x30uy; 0x60uy; 0x7Euy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x3Cuy; 0x66uy; 0x06uy; 0x1Cuy; 0x06uy; 0x06uy; 0x66uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x0Cuy; 0x1Cuy; 0x3Cuy; 0x6Cuy; 0xCCuy; 0xFEuy; 0x0Cuy; 0x0Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x7Euy; 0x60uy; 0x60uy; 0x7Cuy; 0x06uy; 0x06uy; 0x66uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x3Cuy; 0x60uy; 0x60uy; 0x7Cuy; 0x66uy; 0x66uy; 0x66uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x7Euy; 0x66uy; 0x0Cuy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x3Cuy; 0x66uy; 0x66uy; 0x3Cuy; 0x66uy; 0x66uy; 0x66uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x3Cuy; 0x66uy; 0x66uy; 0x3Euy; 0x06uy; 0x06uy; 0x66uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        // 58..64
        0x00uy; 0x00uy; 0x00uy; 0x18uy; 0x18uy; 0x00uy; 0x00uy; 0x18uy; 0x18uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x18uy; 0x18uy; 0x00uy; 0x00uy; 0x18uy; 0x18uy; 0x30uy; 0x00uy; 0x00uy
        0x00uy; 0x06uy; 0x0Cuy; 0x18uy; 0x30uy; 0x60uy; 0x30uy; 0x18uy; 0x0Cuy; 0x06uy; 0x00uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x7Euy; 0x00uy; 0x00uy; 0x7Euy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x60uy; 0x30uy; 0x18uy; 0x0Cuy; 0x06uy; 0x0Cuy; 0x18uy; 0x30uy; 0x60uy; 0x00uy; 0x00uy
        0x00uy; 0x3Cuy; 0x66uy; 0x06uy; 0x0Cuy; 0x18uy; 0x18uy; 0x00uy; 0x18uy; 0x18uy; 0x00uy; 0x00uy
        0x00uy; 0x3Cuy; 0x66uy; 0x6Euy; 0x6Auy; 0x6Euy; 0x60uy; 0x62uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        // 65..90 'A'..'Z'
        0x00uy; 0x18uy; 0x3Cuy; 0x66uy; 0x66uy; 0x7Euy; 0x66uy; 0x66uy; 0x66uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x7Cuy; 0x66uy; 0x66uy; 0x7Cuy; 0x66uy; 0x66uy; 0x66uy; 0x7Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x3Cuy; 0x66uy; 0x60uy; 0x60uy; 0x60uy; 0x60uy; 0x66uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x78uy; 0x6Cuy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x6Cuy; 0x78uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x7Euy; 0x60uy; 0x60uy; 0x7Cuy; 0x60uy; 0x60uy; 0x60uy; 0x7Euy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x7Euy; 0x60uy; 0x60uy; 0x7Cuy; 0x60uy; 0x60uy; 0x60uy; 0x60uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x3Cuy; 0x66uy; 0x60uy; 0x60uy; 0x6Euy; 0x66uy; 0x66uy; 0x3Euy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x66uy; 0x66uy; 0x66uy; 0x7Euy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x3Cuy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x1Euy; 0x0Cuy; 0x0Cuy; 0x0Cuy; 0x0Cuy; 0x6Cuy; 0x6Cuy; 0x38uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x66uy; 0x6Cuy; 0x78uy; 0x70uy; 0x78uy; 0x6Cuy; 0x66uy; 0x66uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x60uy; 0x60uy; 0x60uy; 0x60uy; 0x60uy; 0x60uy; 0x60uy; 0x7Euy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x63uy; 0x77uy; 0x7Fuy; 0x6Buy; 0x63uy; 0x63uy; 0x63uy; 0x63uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x66uy; 0x76uy; 0x7Euy; 0x7Euy; 0x6Euy; 0x66uy; 0x66uy; 0x66uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x3Cuy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x7Cuy; 0x66uy; 0x66uy; 0x7Cuy; 0x60uy; 0x60uy; 0x60uy; 0x60uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x3Cuy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x6Auy; 0x6Cuy; 0x36uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x7Cuy; 0x66uy; 0x66uy; 0x7Cuy; 0x6Cuy; 0x66uy; 0x66uy; 0x66uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x3Cuy; 0x66uy; 0x60uy; 0x3Cuy; 0x06uy; 0x06uy; 0x66uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x7Euy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x3Cuy; 0x18uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x63uy; 0x63uy; 0x63uy; 0x63uy; 0x6Buy; 0x7Fuy; 0x77uy; 0x63uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x66uy; 0x66uy; 0x3Cuy; 0x18uy; 0x3Cuy; 0x66uy; 0x66uy; 0x66uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x66uy; 0x66uy; 0x66uy; 0x3Cuy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x7Euy; 0x06uy; 0x0Cuy; 0x18uy; 0x30uy; 0x60uy; 0x60uy; 0x7Euy; 0x00uy; 0x00uy; 0x00uy
        // 91..96
        0x00uy; 0x3Cuy; 0x30uy; 0x30uy; 0x30uy; 0x30uy; 0x30uy; 0x30uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x80uy; 0x40uy; 0x20uy; 0x10uy; 0x08uy; 0x04uy; 0x02uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x3Cuy; 0x0Cuy; 0x0Cuy; 0x0Cuy; 0x0Cuy; 0x0Cuy; 0x0Cuy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x18uy; 0x3Cuy; 0x66uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0xFFuy; 0x00uy; 0x00uy
        0x00uy; 0x30uy; 0x18uy; 0x0Cuy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
        // 97..122 'a'..'z'
        0x00uy; 0x00uy; 0x00uy; 0x3Cuy; 0x06uy; 0x3Euy; 0x66uy; 0x66uy; 0x3Euy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x60uy; 0x60uy; 0x7Cuy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x7Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x3Cuy; 0x66uy; 0x60uy; 0x60uy; 0x66uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x06uy; 0x06uy; 0x3Euy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x3Euy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x3Cuy; 0x66uy; 0x7Euy; 0x60uy; 0x66uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x1Cuy; 0x30uy; 0x7Cuy; 0x30uy; 0x30uy; 0x30uy; 0x30uy; 0x30uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x3Euy; 0x66uy; 0x66uy; 0x66uy; 0x3Euy; 0x06uy; 0x66uy; 0x3Cuy; 0x00uy
        0x00uy; 0x60uy; 0x60uy; 0x7Cuy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x18uy; 0x00uy; 0x38uy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x0Cuy; 0x00uy; 0x1Cuy; 0x0Cuy; 0x0Cuy; 0x0Cuy; 0x0Cuy; 0x6Cuy; 0x6Cuy; 0x38uy; 0x00uy
        0x00uy; 0x60uy; 0x60uy; 0x66uy; 0x6Cuy; 0x78uy; 0x6Cuy; 0x66uy; 0x66uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x38uy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x76uy; 0x7Fuy; 0x6Buy; 0x6Buy; 0x63uy; 0x63uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x7Cuy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x3Cuy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x7Cuy; 0x66uy; 0x66uy; 0x66uy; 0x7Cuy; 0x60uy; 0x60uy; 0x60uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x3Euy; 0x66uy; 0x66uy; 0x66uy; 0x3Euy; 0x06uy; 0x06uy; 0x06uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x7Cuy; 0x66uy; 0x60uy; 0x60uy; 0x60uy; 0x60uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x3Euy; 0x60uy; 0x3Cuy; 0x06uy; 0x66uy; 0x3Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x30uy; 0x30uy; 0x7Cuy; 0x30uy; 0x30uy; 0x30uy; 0x36uy; 0x1Cuy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x3Euy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x3Cuy; 0x18uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x63uy; 0x63uy; 0x6Buy; 0x6Buy; 0x7Fuy; 0x36uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x66uy; 0x3Cuy; 0x18uy; 0x3Cuy; 0x66uy; 0x66uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x66uy; 0x66uy; 0x66uy; 0x66uy; 0x3Euy; 0x06uy; 0x66uy; 0x3Cuy; 0x00uy
        0x00uy; 0x00uy; 0x00uy; 0x7Euy; 0x0Cuy; 0x18uy; 0x30uy; 0x60uy; 0x7Euy; 0x00uy; 0x00uy; 0x00uy
        // 123..126
        0x00uy; 0x0Euy; 0x18uy; 0x18uy; 0x70uy; 0x18uy; 0x18uy; 0x18uy; 0x0Euy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x18uy; 0x18uy; 0x18uy; 0x00uy; 0x18uy; 0x18uy; 0x18uy; 0x18uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x70uy; 0x18uy; 0x18uy; 0x0Euy; 0x18uy; 0x18uy; 0x18uy; 0x70uy; 0x00uy; 0x00uy; 0x00uy
        0x00uy; 0x76uy; 0xDCuy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy
    |]

// ---- OpenType Font Representation (Rbt.OpenType backed) ---------------------

type LoadedFontFace =
    { FaceId: int
      FamilyName: string
      SubfamilyName: string
      FilePath: string
      Weight: int
      Style: int
      Stretch: int
      IsSymbol: bool
      IsOpenType: bool
      Data: byte[]
      Tables: TableRecord[]
      UnitsPerEm: int
      Ascent: int
      Descent: int
      LineGap: int
      CapHeight: int
      XHeight: int
      UnderlinePosition: int
      UnderlineThickness: int
      StrikethroughPosition: int
      StrikethroughThickness: int
      NumGlyphs: int
      Hmtx: HmtxEntry[]
      Cmap: CmapSubtable
      GlyfOffset: int
      Loca: int[]
      Kern: KernTable option }

type FontFamilyEntry =
    { FamilyName: string
      Faces: ResizeArray<LoadedFontFace> }

type GlyphAlphaBitmap =
    { Width: int
      Height: int
      BearingX: int
      BearingY: int
      Alpha: byte[] }

let mutable private nextFaceId = 1
let private systemFamilies = ResizeArray<FontFamilyEntry>()
let private allFaces = ResizeArray<LoadedFontFace>()

let private asciiLower (s: string) : string =
    let chars = Array.zeroCreate<char> s.Length
    for i in 0 .. s.Length - 1 do
        let c = s.[i]
        chars.[i] <- if c >= 'A' && c <= 'Z' then char (int c + 32) else c
    String(chars)

let private equalsIgnoreCase (a: string) (b: string) : bool =
    if a.Length <> b.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while i < a.Length && ok do
            let ca = a.[i]
            let cb = b.[i]
            let la = if ca >= 'A' && ca <= 'Z' then int ca + 32 else int ca
            let lb = if cb >= 'A' && cb <= 'Z' then int cb + 32 else int cb
            if la <> lb then ok <- false
            i <- i + 1
        ok

let private makeBuiltinFallbackFace () : LoadedFontFace =
    let id = nextFaceId
    nextFaceId <- nextFaceId + 1
    { FaceId = id
      FamilyName = "RBT Sans"
      SubfamilyName = "Regular"
      FilePath = ""
      Weight = DWRITE_FONT_WEIGHT_NORMAL
      Style = DWRITE_FONT_STYLE_NORMAL
      Stretch = DWRITE_FONT_STRETCH_NORMAL
      IsSymbol = false
      IsOpenType = false
      Data = [||]
      Tables = [||]
      UnitsPerEm = 1000
      Ascent = 820
      Descent = 220
      LineGap = 120
      CapHeight = 720
      XHeight = 520
      UnderlinePosition = -100
      UnderlineThickness = 60
      StrikethroughPosition = 300
      StrikethroughThickness = 55
      NumGlyphs = 128
      Hmtx = [||]
      Cmap = Unsupported -1
      GlyfOffset = 0
      Loca = [||]
      Kern = None }

let private addFaceToCollection (face: LoadedFontFace) : unit =
    allFaces.Add(face)
    let mutable famIdx = -1
    for i in 0 .. systemFamilies.Count - 1 do
        if equalsIgnoreCase systemFamilies.[i].FamilyName face.FamilyName then
            famIdx <- i
    if famIdx >= 0 then
        systemFamilies.[famIdx].Faces.Add(face)
    else
        let faces = ResizeArray<LoadedFontFace>()
        faces.Add(face)
        systemFamilies.Add({ FamilyName = face.FamilyName; Faces = faces })

let private findTableRec (tables: TableRecord[]) (tag: string) : TableRecord option =
    let mutable found = None
    let mutable i = 0
    while i < tables.Length && found.IsNone do
        if tables.[i].Tag = tag then found <- Some tables.[i]
        i <- i + 1
    found

/// Parse a real OpenType / TrueType `.ttf` buffer directly via `Rbt.OpenType`.
let parseOpenTypeFont (data: byte[]) : Result<LoadedFontFace, string> =
    if data.Length < 12 then Error "font data too short"
    else
        try
            let baseOffset =
                if data.[0] = byte 't' && data.[1] = byte 't' && data.[2] = byte 'c' && data.[3] = byte 'f' then
                    let ttc = parseTtcHeader (R(data, 4))
                    if ttc.Offsets.Length > 0 then ttc.Offsets.[0] else 0
                else 0
            let r = R(data, baseOffset)
            let tables = parseTableDirectory r
            let tableR tag =
                match findTableRec tables tag with
                | Some t when t.Offset >= 0 && t.Offset + t.Length <= data.Length -> Some (R(data, t.Offset))
                | _ -> None
            match tableR "head", tableR "maxp", tableR "hhea", tableR "hmtx" with
            | Some headR, Some maxpR, Some hheaR, Some hmtxR ->
                let head = parseHead headR
                let maxp = parseMaxp maxpR
                let hhea = parseHhea hheaR
                let hmtx = parseHmtx hmtxR hhea.NumberOfHMetrics maxp.NumGlyphs
                let os2 = tableR "OS/2" |> Option.map parseOS2
                let post = tableR "post" |> Option.map parsePost
                let names = tableR "name" |> Option.map parseName |> Option.defaultValue [||]
                let cmapSub =
                    match tableR "cmap" with
                    | Some cr ->
                        let sub, _ = parseCmap cr
                        sub
                    | None -> Unsupported -1
                let glyfOff, loca =
                    match findTableRec tables "glyf", tableR "loca" with
                    | Some g, Some lr -> (g.Offset, parseLoca lr maxp.NumGlyphs head.IndexToLocFormat)
                    | _ -> (0, [||])
                let kern = tableR "kern" |> Option.map parseKern

                let findName nameId =
                    let mutable res = ""
                    for n in names do
                        if n.NameID = nameId && res.Length = 0 && n.Value.Length > 0 then
                            res <- n.Value
                    res

                let famPref = findName 16
                let famStd = findName 1
                let familyName =
                    if famPref.Length > 0 then famPref
                    elif famStd.Length > 0 then famStd
                    else "OpenType Font"
                let subPref = findName 17
                let subStd = findName 2
                let subName =
                    if subPref.Length > 0 then subPref
                    elif subStd.Length > 0 then subStd
                    else "Regular"

                let weight =
                    match os2 with
                    | Some o when o.WeightClass > 0 -> o.WeightClass
                    | _ ->
                        let ls = asciiLower subName
                        if ls.Contains("bold") then 700
                        elif ls.Contains("semibold") || ls.Contains("demibold") then 600
                        elif ls.Contains("light") then 300
                        else 400
                let style =
                    match os2 with
                    | Some o when (o.FsSelection &&& 1us) <> 0us -> DWRITE_FONT_STYLE_ITALIC
                    | Some o when (o.FsSelection &&& 512us) <> 0us -> DWRITE_FONT_STYLE_OBLIQUE
                    | _ ->
                        let ls = asciiLower subName
                        if ls.Contains("italic") then DWRITE_FONT_STYLE_ITALIC
                        elif ls.Contains("oblique") then DWRITE_FONT_STYLE_OBLIQUE
                        else DWRITE_FONT_STYLE_NORMAL
                let stretch =
                    match os2 with
                    | Some o when o.WidthClass >= 1 && o.WidthClass <= 9 -> o.WidthClass
                    | _ -> DWRITE_FONT_STRETCH_NORMAL

                let ascent =
                    match os2 with
                    | Some o when o.WinAscent > 0us -> int o.WinAscent
                    | _ -> max 1 (int hhea.Ascender)
                let descent =
                    match os2 with
                    | Some o when o.WinDescent > 0us -> int o.WinDescent
                    | _ -> max 0 (-int hhea.Descender)
                let lineGap =
                    match os2 with
                    | Some o -> int o.TypoLineGap
                    | None -> int hhea.LineGap
                let upem = max 1 head.UnitsPerEm
                let uPos, uThick =
                    match post with
                    | Some p -> (int p.UnderlinePosition, max 1 (int p.UnderlineThickness))
                    | None -> (-upem / 10, max 1 (upem / 18))

                let id = nextFaceId
                nextFaceId <- nextFaceId + 1
                Ok { FaceId = id
                     FamilyName = familyName
                     SubfamilyName = subName
                     FilePath = ""
                     Weight = weight
                     Style = style
                     Stretch = stretch
                     IsSymbol = false
                     IsOpenType = true
                     Data = data
                     Tables = tables
                     UnitsPerEm = upem
                     Ascent = ascent
                     Descent = descent
                     LineGap = lineGap
                     CapHeight = (ascent * 7) / 10
                     XHeight = (ascent * 5) / 10
                     UnderlinePosition = uPos
                     UnderlineThickness = uThick
                     StrikethroughPosition = (ascent * 3) / 10
                     StrikethroughThickness = uThick
                     NumGlyphs = maxp.NumGlyphs
                     Hmtx = hmtx
                     Cmap = cmapSub
                     GlyfOffset = glyfOff
                     Loca = loca
                     Kern = kern }
            | _ -> Error "missing required OpenType tables (head/maxp/hhea/hmtx)"
        with ex ->
            Error ex.Message

let private addFaceAlias (aliasFamily: string) (face: LoadedFontFace) : unit =
    let aliased = { face with FamilyName = aliasFamily }
    addFaceToCollection aliased

let private tryLoadFontFromPath (path: string) : LoadedFontFace option =
    let scratch = allocNativePages 4096L
    if scratch = 0L then None
    else
        let _ = writeWideString scratch 1024 path
        let bytesOpt = readNativeFileBytes scratch
        freeNativePages scratch
        match bytesOpt with
        | None -> None
        | Some bytes ->
            match parseOpenTypeFont bytes with
            | Ok face -> Some { face with FilePath = path }
            | Error _ -> None

let mutable private systemFontsProbed = false

let private ensureBuiltinFont () : unit =
    if not systemFontsProbed then
        systemFontsProbed <- true
        let tryFirst (paths: string[]) : LoadedFontFace option =
            let mutable res = None
            let mutable i = 0
            while i < paths.Length && res.IsNone do
                res <- tryLoadFontFromPath paths.[i]
                i <- i + 1
            res

        let sansReg =
            tryFirst [|
                "C:\\windows\\Fonts\\inter.ttf"
                "C:\\windows\\Fonts\\LiberationSans-Regular.ttf"
                "C:\\windows\\Fonts\\NotoSans-Regular.ttf"
                "C:\\windows\\Fonts\\arial.ttf"
                "C:\\windows\\Fonts\\segoeui.ttf"
            |]
        let sansBold =
            tryFirst [|
                "C:\\windows\\Fonts\\LiberationSans-Bold.ttf"
                "C:\\windows\\Fonts\\arialbd.ttf"
            |]
        let sansItalic =
            tryFirst [|
                "C:\\windows\\Fonts\\LiberationSans-Italic.ttf"
                "C:\\windows\\Fonts\\ariali.ttf"
            |]
        let monoReg =
            tryFirst [|
                "C:\\windows\\Fonts\\LiberationMono-Regular.ttf"
                "C:\\windows\\Fonts\\consola.ttf"
            |]
        let serifReg =
            tryFirst [|
                "C:\\windows\\Fonts\\LiberationSerif-Regular.ttf"
                "C:\\windows\\Fonts\\times.ttf"
            |]

        match sansReg with
        | Some f ->
            addFaceToCollection f
            let sansAliases = [| "Arial"; "Segoe UI"; "Inter"; "RbtInter"; "Liberation Sans"; "Noto Sans"; "Helvetica"; "Tahoma"; "Verdana"; "Microsoft Sans Serif"; "MS Shell Dlg"; "MS Shell Dlg 2" |]
            for a in sansAliases do
                addFaceAlias a f
                match sansBold with Some b -> addFaceAlias a { b with Weight = DWRITE_FONT_WEIGHT_BOLD } | None -> ()
                match sansItalic with Some it -> addFaceAlias a { it with Style = DWRITE_FONT_STYLE_ITALIC } | None -> ()
        | None -> ()

        match sansBold with Some b -> addFaceToCollection b | None -> ()
        match sansItalic with Some it -> addFaceToCollection it | None -> ()

        match monoReg with
        | Some m ->
            addFaceToCollection m
            for a in [| "Consolas"; "Courier New"; "Liberation Mono"; "DejaVu Sans Mono" |] do
                addFaceAlias a m
        | None -> ()

        match serifReg with
        | Some s ->
            addFaceToCollection s
            for a in [| "Times New Roman"; "Georgia"; "Liberation Serif" |] do
                addFaceAlias a s
        | None -> ()

    if systemFamilies.Count = 0 then
        addFaceToCollection (makeBuiltinFallbackFace ())

let registerFontBytes (data: byte[]) : Result<LoadedFontFace, string> =
    ensureBuiltinFont ()
    match parseOpenTypeFont data with
    | Ok face ->
        addFaceToCollection face
        Ok face
    | Error e -> Error e

let getSystemFontFamilies () : FontFamilyEntry[] =
    ensureBuiltinFont ()
    systemFamilies.ToArray()

let findFontFace (familyName: string) (weight: int) (style: int) : LoadedFontFace =
    ensureBuiltinFont ()
    let mutable bestFamily : FontFamilyEntry option = None
    for i in 0 .. systemFamilies.Count - 1 do
        if equalsIgnoreCase systemFamilies.[i].FamilyName familyName then
            bestFamily <- Some systemFamilies.[i]
    // Prefer a real loaded OpenType font over the built-in fallback when family isn't matched
    let fam =
        match bestFamily with
        | Some f -> f
        | None ->
            let mutable firstOt : FontFamilyEntry option = None
            for i in 0 .. systemFamilies.Count - 1 do
                if firstOt.IsNone && systemFamilies.[i].Faces.Count > 0 && systemFamilies.[i].Faces.[0].IsOpenType then
                    firstOt <- Some systemFamilies.[i]
            match firstOt with
            | Some f -> f
            | None -> systemFamilies.[0]
    let mutable bestFace = fam.Faces.[0]
    let mutable bestScore = 1000000
    for i in 0 .. fam.Faces.Count - 1 do
        let f = fam.Faces.[i]
        let stylePenalty = if f.Style = style then 0 else 500
        let weightPenalty = abs (f.Weight - weight)
        let score = stylePenalty + weightPenalty
        if score < bestScore then
            bestScore <- score
            bestFace <- f
    bestFace

// ---- Glyph Metrics, Kerning & Outline Extraction ----------------------------

let mapCodepointToGlyph (face: LoadedFontFace) (cp: int) : int =
    if face.IsOpenType then
        Rbt.OpenType.Cmap.lookup face.Cmap cp
    else
        if cp >= 32 && cp <= 126 then cp else 0

let getGlyphAdvanceUnits (face: LoadedFontFace) (gid: int) : int =
    if face.IsOpenType then
        if gid >= 0 && gid < face.Hmtx.Length then int face.Hmtx.[gid].AdvanceWidth
        else face.UnitsPerEm / 2
    else
        if gid = 32 then 420
        elif gid = int 'i' || gid = int 'l' || gid = int '!' || gid = int '.' || gid = int ',' || gid = int ':' || gid = int ';' then 340
        elif gid = int 'm' || gid = int 'w' || gid = int 'M' || gid = int 'W' then 760
        else 560

let getGlyphLsbUnits (face: LoadedFontFace) (gid: int) : int =
    if face.IsOpenType && gid >= 0 && gid < face.Hmtx.Length then
        int face.Hmtx.[gid].LeftSideBearing
    else 40

let getKernUnits (face: LoadedFontFace) (leftGid: int) (rightGid: int) : int =
    match face.Kern with
    | None -> 0
    | Some kt ->
        let mutable v = 0
        let pairs = kt.Pairs
        let mutable i = 0
        while i < pairs.Length do
            let p = pairs.[i]
            if p.Left = leftGid && p.Right = rightGid then
                v <- int p.Value
                i <- pairs.Length
            else
                i <- i + 1
        v

let rec private extractGlyphPathRec (face: LoadedFontFace) (gid: int) (depth: int) : PathCmd[] =
    if not face.IsOpenType || depth > 8 || face.Loca.Length = 0 then [||]
    else
        match parseGlyph face.GlyfOffset face.Loca gid face.Data with
        | Empty -> [||]
        | Simple (endPts, pts) -> simpleToPath endPts pts
        | Compound comps ->
            let acc = ResizeArray<PathCmd>()
            for c in comps do
                let sub = extractGlyphPathRec face c.GlyphIndex (depth + 1)
                let tx x y = c.XX * x + c.XY * y + float c.XOffset
                let ty x y = c.YX * x + c.YY * y + float c.YOffset
                for cmd in sub do
                    match cmd with
                    | MoveTo (x, y) -> acc.Add(MoveTo (tx x y, ty x y))
                    | LineTo (x, y) -> acc.Add(LineTo (tx x y, ty x y))
                    | QuadTo (cx, cy, x, y) -> acc.Add(QuadTo (tx cx cy, ty cx cy, tx x y, ty x y))
                    | CubicTo (c1x, c1y, c2x, c2y, x, y) ->
                        acc.Add(CubicTo (tx c1x c1y, ty c1x c1y, tx c2x c2y, ty c2x c2y, tx x y, ty x y))
                    | Close -> acc.Add(Close)
            acc.ToArray()

// ---- Analytic Anti-Aliased TrueType Glyph Outline Rasterizer ----------------

type private EdgeSeg =
    { X0: float
      Y0: float
      X1: float
      Y1: float
      Dir: int } // +1 downward, -1 upward

let private glyphCacheKeys = ResizeArray<int64>()
let private glyphCacheVals = ResizeArray<GlyphAlphaBitmap>()

let private makeGlyphCacheKey (faceId: int) (gid: int) (sizeTenths: int) : int64 =
    (int64 faceId <<< 40) ||| ((int64 gid &&& 0xFFFFFL) <<< 20) ||| (int64 sizeTenths &&& 0xFFFFFL)

let private flattenEdges (cmds: PathCmd[]) (scale: float) (offX: float) (offY: float) : EdgeSeg[] =
    let segs = ResizeArray<EdgeSeg>()
    let addLine x0 y0 x1 y1 =
        if abs (y1 - y0) > 1e-6 then
            if y0 < y1 then segs.Add({ X0 = x0; Y0 = y0; X1 = x1; Y1 = y1; Dir = 1 })
            else segs.Add({ X0 = x1; Y0 = y1; X1 = x0; Y1 = y0; Dir = -1 })

    let mutable sx = 0.0
    let mutable sy = 0.0
    let mutable cx = 0.0
    let mutable cy = 0.0
    let mutable hasOpen = false

    let mapX x = x * scale + offX
    let mapY y = -y * scale + offY // TrueType is Y-up, screen is Y-down

    for i in 0 .. cmds.Length - 1 do
        match cmds.[i] with
        | MoveTo (x, y) ->
            if hasOpen then addLine cx cy sx sy
            sx <- mapX x; sy <- mapY y
            cx <- sx; cy <- sy
            hasOpen <- true
        | LineTo (x, y) ->
            let nx = mapX x
            let ny = mapY y
            addLine cx cy nx ny
            cx <- nx; cy <- ny
        | QuadTo (qx, qy, x, y) ->
            let p1x = mapX qx
            let p1y = mapY qy
            let p2x = mapX x
            let p2y = mapY y
            // Subdivide quadratic Bezier into crisp segments based on flatness
            let dx = p1x - 0.5 * (cx + p2x)
            let dy = p1y - 0.5 * (cy + p2y)
            let dist = sqrt (dx * dx + dy * dy)
            let steps = max 2 (min 24 (int (ceil (sqrt (dist * 4.0) + 1.0))))
            let mutable px = cx
            let mutable py = cy
            for s in 1 .. steps do
                let t = float s / float steps
                let mt = 1.0 - t
                let nx = mt * mt * cx + 2.0 * mt * t * p1x + t * t * p2x
                let ny = mt * mt * cy + 2.0 * mt * t * p1y + t * t * p2y
                addLine px py nx ny
                px <- nx; py <- ny
            cx <- p2x; cy <- p2y
        | CubicTo (c1x, c1y, c2x, c2y, x, y) ->
            let p1x = mapX c1x
            let p1y = mapY c1y
            let p2x = mapX c2x
            let p2y = mapY c2y
            let p3x = mapX x
            let p3y = mapY y
            let steps = 12
            let mutable px = cx
            let mutable py = cy
            for s in 1 .. steps do
                let t = float s / float steps
                let mt = 1.0 - t
                let nx = mt*mt*mt*cx + 3.0*mt*mt*t*p1x + 3.0*mt*t*t*p2x + t*t*t*p3x
                let ny = mt*mt*mt*cy + 3.0*mt*mt*t*p1y + 3.0*mt*t*t*p2y + t*t*t*p3y
                addLine px py nx ny
                px <- nx; py <- ny
            cx <- p3x; cy <- p3y
        | Close ->
            if hasOpen then
                addLine cx cy sx sy
                cx <- sx; cy <- sy
                hasOpen <- false
    if hasOpen then addLine cx cy sx sy
    segs.ToArray()

let private rasterizeFallbackGlyph (gid: int) (fontSize: float) : GlyphAlphaBitmap =
    if gid < 33 || gid > 126 then
        { Width = 0; Height = 0; BearingX = 0; BearingY = 0; Alpha = [||] }
    else
        let scale = max 0.5 (fontSize / 12.0)
        let w = max 1 (int (ceil (8.0 * scale)))
        let h = max 1 (int (ceil (12.0 * scale)))
        let alpha = Array.zeroCreate<byte> (w * h)
        let baseIdx = (gid - 32) * 12
        // 2x2 supersampled bilinear resample for smooth edges
        for py in 0 .. h - 1 do
            for px in 0 .. w - 1 do
                let mutable hits = 0
                for sy in 0 .. 1 do
                    for sx in 0 .. 1 do
                        let fx = (float px + (float sx + 0.5) * 0.5) / scale
                        let fy = (float py + (float sy + 0.5) * 0.5) / scale
                        let gx = int (floor fx)
                        let gy = int (floor fy)
                        if gx >= 0 && gx < 8 && gy >= 0 && gy < 12 then
                            let rowBits = int fallbackGlyph8x12.[baseIdx + gy]
                            if (rowBits &&& (1 <<< (7 - gx))) <> 0 then
                                hits <- hits + 1
                alpha.[py * w + px] <- byte ((hits * 255 + 2) / 4)
        let bearingY = int (round (10.0 * scale))
        { Width = w; Height = h; BearingX = 0; BearingY = bearingY; Alpha = alpha }

/// Rasterize any glyph of `face` at `fontSize` (in DIPs/px) into an anti-aliased
/// 8-bit alpha coverage bitmap (4x vertical x 4x horizontal analytic coverage).
let rasterizeGlyph (face: LoadedFontFace) (gid: int) (fontSize: float) : GlyphAlphaBitmap =
    let sizeTenths = max 10 (int (round (fontSize * 10.0)))
    let key = makeGlyphCacheKey face.FaceId gid sizeTenths
    let mutable foundIdx = -1
    let mutable ci = 0
    while ci < glyphCacheKeys.Count && foundIdx < 0 do
        if glyphCacheKeys.[ci] = key then foundIdx <- ci
        ci <- ci + 1
    if foundIdx >= 0 then
        glyphCacheVals.[foundIdx]
    else
        let bmp =
            if not face.IsOpenType then
                rasterizeFallbackGlyph gid fontSize
            else
                let cmds = extractGlyphPathRec face gid 0
                if cmds.Length = 0 then
                    { Width = 0; Height = 0; BearingX = 0; BearingY = 0; Alpha = [||] }
                else
                    let scale = fontSize / float face.UnitsPerEm
                    // Compute screen-space bbox
                    let mutable minX = 1e9
                    let mutable minY = 1e9
                    let mutable maxX = -1e9
                    let mutable maxY = -1e9
                    let touch x y =
                        let sx = x * scale
                        let sy = -y * scale
                        if sx < minX then minX <- sx
                        if sx > maxX then maxX <- sx
                        if sy < minY then minY <- sy
                        if sy > maxY then maxY <- sy
                    for cmd in cmds do
                        match cmd with
                        | MoveTo (x, y) | LineTo (x, y) -> touch x y
                        | QuadTo (cx, cy, x, y) -> touch cx cy; touch x y
                        | CubicTo (c1x, c1y, c2x, c2y, x, y) -> touch c1x c1y; touch c2x c2y; touch x y
                        | Close -> ()
                    if minX >= maxX || minY >= maxY then
                        { Width = 0; Height = 0; BearingX = 0; BearingY = 0; Alpha = [||] }
                    else
                        let x0 = int (floor minX) - 1
                        let y0 = int (floor minY) - 1
                        let x1 = int (ceil maxX) + 1
                        let y1 = int (ceil maxY) + 1
                        let w = min 512 (max 1 (x1 - x0))
                        let h = min 512 (max 1 (y1 - y0))
                        let edges = flattenEdges cmds scale (float -x0) (float -y0)
                        let alpha = Array.zeroCreate<byte> (w * h)
                        // 4x vertical scanline supersampling + exact analytic horizontal winding!
                        let xs = Array.zeroCreate<float> 64
                        let dirs = Array.zeroCreate<int> 64
                        let rowCov = Array.zeroCreate<float> w
                        for py in 0 .. h - 1 do
                            for i in 0 .. w - 1 do rowCov.[i] <- 0.0
                            for sub in 0 .. 3 do
                                let sy = float py + (float sub + 0.5) * 0.25
                                let mutable cnt = 0
                                for e in 0 .. edges.Length - 1 do
                                    let seg = edges.[e]
                                    if sy >= seg.Y0 && sy < seg.Y1 && cnt < 64 then
                                        let t = (sy - seg.Y0) / (seg.Y1 - seg.Y0)
                                        xs.[cnt] <- seg.X0 + t * (seg.X1 - seg.X0)
                                        dirs.[cnt] <- seg.Dir
                                        cnt <- cnt + 1
                                // Insertion sort intersections by x
                                for i in 1 .. cnt - 1 do
                                    let kx = xs.[i]
                                    let kd = dirs.[i]
                                    let mutable j = i - 1
                                    while j >= 0 && xs.[j] > kx do
                                        xs.[j + 1] <- xs.[j]
                                        dirs.[j + 1] <- dirs.[j]
                                        j <- j - 1
                                    xs.[j + 1] <- kx
                                    dirs.[j + 1] <- kd
                                // Fill non-zero winding spans analytically into pixel row
                                let mutable winding = 0
                                let mutable spanStart = 0.0
                                for i in 0 .. cnt - 1 do
                                    let prevW = winding
                                    winding <- winding + dirs.[i]
                                    if prevW = 0 && winding <> 0 then
                                        spanStart <- xs.[i]
                                    elif prevW <> 0 && winding = 0 then
                                        let spanEnd = xs.[i]
                                        if spanEnd > spanStart then
                                            let pStart = max 0 (int (floor spanStart))
                                            let pEnd = min (w - 1) (int (floor spanEnd))
                                            for px in pStart .. pEnd do
                                                let a = max (float px) spanStart
                                                let b = min (float (px + 1)) spanEnd
                                                if b > a then
                                                    rowCov.[px] <- rowCov.[px] + (b - a) * 0.25
                            let rowOff = py * w
                            for px in 0 .. w - 1 do
                                let c = rowCov.[px]
                                let v = if c <= 0.0 then 0 elif c >= 1.0 then 255 else int (round (c * 255.0))
                                alpha.[rowOff + px] <- byte v
                        { Width = w; Height = h; BearingX = x0; BearingY = -y0; Alpha = alpha }
        if glyphCacheKeys.Count < 4096 then
            glyphCacheKeys.Add(key)
            glyphCacheVals.Add(bmp)
        bmp

// ---- TextFormat & TextLayout Managed State (shared directly with D2D1.fs!) --

type TextFormatState =
    { mutable FamilyName: string
      mutable LocaleName: string
      mutable Weight: int
      mutable Style: int
      mutable Stretch: int
      mutable FontSize: float
      mutable TextAlignment: int
      mutable ParagraphAlignment: int
      mutable WordWrapping: int
      mutable ReadingDirection: int
      mutable FlowDirection: int
      mutable IncrementalTabStop: float
      mutable LineSpacingMethod: int
      mutable LineSpacing: float
      mutable Baseline: float
      mutable FontCollectionPtr: int64 }

type ShapedCluster =
    { CharIndex: int
      GlyphId: int
      Advance: float
      X: float
      IsWhitespace: bool
      IsNewline: bool }

type ShapedLine =
    { StartChar: int
      Length: int
      TrailingWhitespaceLength: int
      NewlineLength: int
      Left: float
      Top: float
      Width: float
      WidthIncludingTrailingWhitespace: float
      Height: float
      Baseline: float
      Face: LoadedFontFace
      FontSize: float
      Clusters: ShapedCluster[] }

type RangeFormatting =
    { Start: int
      Length: int
      FontSize: float option
      Weight: int option
      Style: int option
      Underline: bool option
      Strikethrough: bool option
      DrawingEffectPtr: int64 }

type TextLayoutState =
    { Text: string
      Format: TextFormatState
      mutable MaxWidth: float
      mutable MaxHeight: float
      RangeFormats: ResizeArray<RangeFormatting>
      mutable Dirty: bool
      mutable Lines: ShapedLine[]
      mutable MetricsLeft: float
      mutable MetricsTop: float
      mutable MetricsWidth: float
      mutable MetricsWidthWithTrailing: float
      mutable MetricsHeight: float }

let private effectiveFontForRange (layout: TextLayoutState) : LoadedFontFace * float =
    // Use base format plus any full-or-first range overrides for weight/style/size
    let mutable weight = layout.Format.Weight
    let mutable style = layout.Format.Style
    let mutable fsize = layout.Format.FontSize
    for i in 0 .. layout.RangeFormats.Count - 1 do
        let rf = layout.RangeFormats.[i]
        if rf.Start = 0 && rf.Length >= layout.Text.Length then
            match rf.Weight with Some w -> weight <- w | None -> ()
            match rf.Style with Some s -> style <- s | None -> ()
            match rf.FontSize with Some sz -> fsize <- sz | None -> ()
    (findFontFace layout.Format.FamilyName weight style, max 1.0 fsize)

let hasUnderlineAt (layout: TextLayoutState) (pos: int) : bool =
    let mutable u = false
    for i in 0 .. layout.RangeFormats.Count - 1 do
        let rf = layout.RangeFormats.[i]
        if pos >= rf.Start && pos < rf.Start + rf.Length then
            match rf.Underline with Some v -> u <- v | None -> ()
    u

let hasStrikethroughAt (layout: TextLayoutState) (pos: int) : bool =
    let mutable st = false
    for i in 0 .. layout.RangeFormats.Count - 1 do
        let rf = layout.RangeFormats.[i]
        if pos >= rf.Start && pos < rf.Start + rf.Length then
            match rf.Strikethrough with Some v -> st <- v | None -> ()
    st

let computeLayout (layout: TextLayoutState) : unit =
    if not layout.Dirty then ()
    else
        let face, fontSize = effectiveFontForRange layout
        let scale = fontSize / float face.UnitsPerEm
        let lineAscent = float face.Ascent * scale
        let lineDescent = float face.Descent * scale
        let lineGap = max 0.0 (float face.LineGap * scale)
        let defaultLineHeight = max fontSize (lineAscent + lineDescent + lineGap)
        let lineHeight =
            if layout.Format.LineSpacingMethod = 1 && layout.Format.LineSpacing > 0.0 then
                layout.Format.LineSpacing
            else defaultLineHeight
        let baseline =
            if layout.Format.LineSpacingMethod = 1 && layout.Format.Baseline > 0.0 then
                layout.Format.Baseline
            else lineAscent

        let text = layout.Text
        let n = text.Length
        let maxW = if layout.MaxWidth > 0.0 then layout.MaxWidth else 1e9
        let doWrap = layout.Format.WordWrapping <> DWRITE_WORD_WRAPPING_NO_WRAP

        // Pre-shape every UTF-16 code unit into glyph + advance (with OpenType kern!)
        let gids = Array.zeroCreate<int> n
        let advs = Array.zeroCreate<float> n
        let isWs = Array.zeroCreate<bool> n
        let isNl = Array.zeroCreate<bool> n
        for i in 0 .. n - 1 do
            let ch = text.[i]
            if ch = '\n' || ch = '\r' then
                gids.[i] <- 0
                advs.[i] <- 0.0
                isWs.[i] <- true
                isNl.[i] <- true
            else
                let cp = int ch
                let gid = mapCodepointToGlyph face cp
                gids.[i] <- gid
                let advU = getGlyphAdvanceUnits face gid
                let kernU = if i > 0 && not isNl.[i - 1] then getKernUnits face gids.[i - 1] gid else 0
                advs.[i] <- float (advU + kernU) * scale
                isWs.[i] <- (ch = ' ' || ch = '\t')
                isNl.[i] <- false

        let lines = ResizeArray<ShapedLine>()
        let emitLine (startIdx: int) (endIdx: int) (nlLen: int) =
            let len = endIdx - startIdx + nlLen
            let mutable visibleEnd = endIdx
            while visibleEnd > startIdx && isWs.[visibleEnd - 1] do
                visibleEnd <- visibleEnd - 1
            let trailWs = (endIdx - visibleEnd) + nlLen
            let mutable wVisible = 0.0
            let mutable wTotal = 0.0
            let clusters = Array.zeroCreate<ShapedCluster> (endIdx - startIdx)
            for i in startIdx .. endIdx - 1 do
                let a = advs.[i]
                clusters.[i - startIdx] <-
                    { CharIndex = i
                      GlyphId = gids.[i]
                      Advance = a
                      X = wTotal
                      IsWhitespace = isWs.[i]
                      IsNewline = isNl.[i] }
                wTotal <- wTotal + a
                if i < visibleEnd then wVisible <- wVisible + a
            let leftOff =
                match layout.Format.TextAlignment with
                | DWRITE_TEXT_ALIGNMENT_CENTER -> max 0.0 ((layout.MaxWidth - wVisible) * 0.5)
                | DWRITE_TEXT_ALIGNMENT_TRAILING -> max 0.0 (layout.MaxWidth - wVisible)
                | _ -> 0.0
            lines.Add(
                { StartChar = startIdx
                  Length = len
                  TrailingWhitespaceLength = trailWs
                  NewlineLength = nlLen
                  Left = leftOff
                  Top = 0.0
                  Width = wVisible
                  WidthIncludingTrailingWhitespace = wTotal
                  Height = lineHeight
                  Baseline = baseline
                  Face = face
                  FontSize = fontSize
                  Clusters = clusters })

        if n = 0 then
            emitLine 0 0 0
        else
            let mutable pos = 0
            while pos < n do
                // Find hard line break or wrap boundary
                let mutable cur = pos
                let mutable accW = 0.0
                let mutable lastBreakIdx = -1
                let mutable doneLine = false
                let mutable nlLen = 0
                while cur < n && not doneLine do
                    if text.[cur] = '\r' then
                        nlLen <- if cur + 1 < n && text.[cur + 1] = '\n' then 2 else 1
                        doneLine <- true
                    elif text.[cur] = '\n' then
                        nlLen <- 1
                        doneLine <- true
                    else
                        let w = advs.[cur]
                        if doWrap && cur > pos && not isWs.[cur] && accW + w > maxW then
                            if lastBreakIdx > pos then
                                cur <- lastBreakIdx
                                doneLine <- true
                            else
                                // Emergency break inside long word
                                doneLine <- true
                        else
                            accW <- accW + w
                            cur <- cur + 1
                            if isWs.[cur - 1] then lastBreakIdx <- cur
                emitLine pos cur nlLen
                pos <- cur + nlLen
                // If text ended with a newline, emit final empty line
                if pos = n && nlLen > 0 then
                    emitLine n n 0

        let totalH = float lines.Count * lineHeight
        let topOff =
            match layout.Format.ParagraphAlignment with
            | DWRITE_PARAGRAPH_ALIGNMENT_CENTER -> max 0.0 ((layout.MaxHeight - totalH) * 0.5)
            | DWRITE_PARAGRAPH_ALIGNMENT_FAR -> max 0.0 (layout.MaxHeight - totalH)
            | _ -> 0.0

        let mutable minLeft = 1e9
        let mutable maxWVis = 0.0
        let mutable maxWTot = 0.0
        let finalLines = Array.zeroCreate<ShapedLine> lines.Count
        for i in 0 .. lines.Count - 1 do
            let ln = { lines.[i] with Top = topOff + float i * lineHeight }
            finalLines.[i] <- ln
            if ln.Left < minLeft then minLeft <- ln.Left
            if ln.Width > maxWVis then maxWVis <- ln.Width
            if ln.WidthIncludingTrailingWhitespace > maxWTot then maxWTot <- ln.WidthIncludingTrailingWhitespace

        layout.Lines <- finalLines
        layout.MetricsLeft <- if finalLines.Length > 0 then minLeft else 0.0
        layout.MetricsTop <- topOff
        layout.MetricsWidth <- maxWVis
        layout.MetricsWidthWithTrailing <- maxWTot
        layout.MetricsHeight <- totalH
        layout.Dirty <- false

// ---- DirectWrite COM Object Registry ----------------------------------------

let [<Literal>] private KindFactory = 101
let [<Literal>] private KindCollection = 102
let [<Literal>] private KindFamily = 103
let [<Literal>] private KindLocStrings = 104
let [<Literal>] private KindFont = 105
let [<Literal>] private KindFontFace = 106
let [<Literal>] private KindFontFile = 107
let [<Literal>] private KindTextFormat = 108
let [<Literal>] private KindTextLayout = 109
let [<Literal>] private KindFontFileLoader = 110
let [<Literal>] private KindFontFileStream = 111
let [<Literal>] private KindRenderingParams = 112
let [<Literal>] private KindGlyphRunAnalysis = 113

type private RenderingParamsState =
    { Gamma: float
      EnhancedContrast: float
      ClearTypeLevel: float
      PixelGeometry: int
      RenderingMode: int }

type private GlyphRunAnalysisState =
    { Left: int
      Top: int
      Right: int
      Bottom: int
      Alpha1x1: byte[]
      Alpha3x1: byte[]
      RenderingMode: int }

type private DwObj =
    | ObjFactory
    | ObjCollection
    | ObjCustomCollection of FontFamilyEntry[]
    | ObjFamily of FontFamilyEntry
    | ObjLocStrings of string[] * string[] // locales, strings
    | ObjFont of LoadedFontFace
    | ObjFontFace of LoadedFontFace
    | ObjFontFile of int * string * byte[] // fileId (1-based), name, bytes
    | ObjFontFileLoader
    | ObjFontFileStream of byte[] * int64
    | ObjRenderingParams of RenderingParamsState
    | ObjGlyphRunAnalysis of GlyphRunAnalysisState
    | ObjTextFormat of TextFormatState
    | ObjTextLayout of TextLayoutState

type private DwSlot =
    { mutable Alive: bool
      mutable RefCount: int
      mutable ComPtr: int64
      mutable Kind: int
      mutable Obj: DwObj }

let private dwSlots = ResizeArray<DwSlot>()
let private dwFreeSlots = ResizeArray<int>()

let mutable private vtblFactory = 0L
let mutable private vtblCollection = 0L
let mutable private vtblFamily = 0L
let mutable private vtblLocStrings = 0L
let mutable private vtblFont = 0L
let mutable private vtblFontFace = 0L
let mutable private vtblFontFile = 0L
let mutable private vtblFontFileLoader = 0L
let mutable private vtblFontFileStream = 0L
let mutable private vtblRenderingParams = 0L
let mutable private vtblGlyphRunAnalysis = 0L
let mutable private dwFontKeySlab = 0L
let mutable private dwFontKeyNext = 0
let mutable private glyphRunAnalysisCount = 0L

type private FontNativeCacheEntry =
    { Bytes: byte[]
      Ptr: int64 }

let private fontNativeCache = ResizeArray<FontNativeCacheEntry>()
let private fontFileStore = ResizeArray<string * byte[]>()

let private registerFontFileEntry (name: string) (data: byte[]) : int =
    // Deduplicate identical byte[] buffers so repeated GetFiles calls reuse fileId
    let mutable found = -1
    let mutable i = 0
    while i < fontFileStore.Count && found < 0 do
        let _, b = fontFileStore.[i]
        if obj.ReferenceEquals(b, data) then found <- i + 1
        i <- i + 1
    if found > 0 then found
    else
        fontFileStore.Add((name, data))
        fontFileStore.Count

let private ensureNativeFontBytes (data: byte[]) : int64 =
    if data.Length = 0 then 0L
    else
        let mutable foundPtr = 0L
        let mutable i = 0
        while i < fontNativeCache.Count && foundPtr = 0L do
            let e = fontNativeCache.[i]
            if obj.ReferenceEquals(e.Bytes, data) then foundPtr <- e.Ptr
            i <- i + 1
        if foundPtr <> 0L then foundPtr
        else
            let sz = int64 (((data.Length + 4095) / 4096) * 4096)
            let p = allocNativePages sz
            if p <> 0L then
                for k in 0 .. data.Length - 1 do
                    write8 (p + int64 k) (int data.[k])
                fontNativeCache.Add({ Bytes = data; Ptr = p })
            p
let mutable private vtblTextFormat = 0L
let mutable private vtblTextLayout = 0L

let mutable private liveComCount = 0L
let getDWriteLiveComCount () : int64 = liveComCount

let private allocDwObject (vtbl: int64) (kind: int) (obj: DwObj) : int64 =
    let slotId =
        if dwFreeSlots.Count > 0 then
            let last = dwFreeSlots.Count - 1
            let idx = dwFreeSlots.[last]
            dwFreeSlots.RemoveAt(last)
            idx
        else
            dwSlots.Add({ Alive = false; RefCount = 0; ComPtr = 0L; Kind = 0; Obj = ObjFactory })
            dwSlots.Count // 1-based
    let comPtr = allocComHeader vtbl slotId kind
    if comPtr = 0L then
        dwFreeSlots.Add(slotId)
        0L
    else
        let s = dwSlots.[slotId - 1]
        s.Alive <- true
        s.RefCount <- 1
        s.ComPtr <- comPtr
        s.Kind <- kind
        s.Obj <- obj
        liveComCount <- liveComCount + 1L
        comPtr

let private tryGetDwSlot (self: int64) : DwSlot option =
    let sid = comHeaderSlot self
    if sid <= 0 || sid > dwSlots.Count then None
    else
        let s = dwSlots.[sid - 1]
        if s.Alive && s.ComPtr = self then Some s else None

/// Direct unified-heap access for `D2D1.fs` to read `IDWriteTextLayout` with ZERO marshaling!
let tryGetManagedTextLayout (comPtr: int64) : TextLayoutState option =
    match tryGetDwSlot comPtr with
    | Some s ->
        match s.Obj with
        | ObjTextLayout tl -> computeLayout tl; Some tl
        | _ -> None
    | None -> None

/// Direct unified-heap access for `D2D1.fs` to read `IDWriteTextFormat` with ZERO marshaling!
let tryGetManagedTextFormat (comPtr: int64) : TextFormatState option =
    match tryGetDwSlot comPtr with
    | Some s ->
        match s.Obj with
        | ObjTextFormat tf -> Some tf
        | ObjTextLayout tl -> Some tl.Format
        | _ -> None
    | None -> None

// ---- Shared IUnknown Methods ------------------------------------------------

[<NativeCallable>]
let private dwQueryInterface (self: int64) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        write64 ppv 0L
        match tryGetDwSlot self with
        | None -> E_INVALIDARG
        | Some s ->
            let matched =
                if guidEquals riid IID_IUnknown then true
                else
                    match s.Kind with
                    | KindFactory -> guidEquals riid IID_IDWriteFactory
                    | KindCollection -> guidEquals riid IID_IDWriteFontCollection
                    | KindFamily -> guidEquals riid IID_IDWriteFontFamily || guidEquals riid IID_IDWriteFontList
                    | KindLocStrings -> guidEquals riid IID_IDWriteLocalizedStrings
                    | KindFont -> guidEquals riid IID_IDWriteFont
                    | KindFontFace -> guidEquals riid IID_IDWriteFontFace
                    | KindFontFile -> guidEquals riid IID_IDWriteFontFile
                    | KindFontFileLoader -> guidEquals riid IID_IDWriteFontFileLoader || guidEquals riid IID_IDWriteLocalFontFileLoader
                    | KindFontFileStream -> guidEquals riid IID_IDWriteFontFileStream
                    | KindRenderingParams -> guidEquals riid IID_IDWriteRenderingParams
                    | KindGlyphRunAnalysis -> guidEquals riid IID_IDWriteGlyphRunAnalysis
                    | KindTextFormat -> guidEquals riid IID_IDWriteTextFormat
                    | KindTextLayout ->
                        guidEquals riid IID_IDWriteTextLayout || guidEquals riid IID_IDWriteTextFormat
                    | _ -> false
            if matched then
                s.RefCount <- s.RefCount + 1
                write64 ppv self
                S_OK
            else
                E_NOINTERFACE

[<NativeCallable>]
let private dwAddRef (self: int64) : uint32 =
    match tryGetDwSlot self with
    | Some s -> s.RefCount <- s.RefCount + 1; uint32 s.RefCount
    | None -> 0u

[<NativeCallable>]
let private dwRelease (self: int64) : uint32 =
    match tryGetDwSlot self with
    | None -> 0u
    | Some s ->
        s.RefCount <- s.RefCount - 1
        if s.RefCount <= 0 then
            let sid = comHeaderSlot self
            s.Alive <- false
            s.ComPtr <- 0L
            s.Obj <- ObjFactory
            freeComHeader self
            dwFreeSlots.Add(sid)
            liveComCount <- liveComCount - 1L
            0u
        else
            uint32 s.RefCount

[<NativeCallable>]
let private dwStubNotImpl (_self: int64) : int = E_NOTIMPL

[<NativeCallable>]
let private dwStubVoid (_self: int64) : unit = ()

// ---- IDWriteLocalizedStrings (9 slots) --------------------------------------

[<NativeCallable>]
let private lsGetCount (self: int64) : uint32 =
    match tryGetDwSlot self with
    | Some { Obj = ObjLocStrings (_, strs) } -> uint32 strs.Length
    | _ -> 0u

[<NativeCallable>]
let private lsFindLocaleName (self: int64) (localePtr: int64) (pIndex: int64) (pExists: int64) : int =
    if pIndex = 0L || pExists = 0L then E_POINTER
    else
        match tryGetDwSlot self with
        | Some { Obj = ObjLocStrings (locs, _) } ->
            let wanted = readWideString localePtr 128
            let mutable idx = -1
            for i in 0 .. locs.Length - 1 do
                if idx < 0 && equalsIgnoreCase locs.[i] wanted then idx <- i
            if idx >= 0 then
                write32 pIndex idx
                write32 pExists 1
            else
                write32 pIndex 0
                write32 pExists 0
            S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private lsGetLocaleNameLength (self: int64) (index: uint32) (pLen: int64) : int =
    if pLen = 0L then E_POINTER
    else
        match tryGetDwSlot self with
        | Some { Obj = ObjLocStrings (locs, _) } when int index < locs.Length ->
            write32 pLen locs.[int index].Length
            S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private lsGetLocaleName (self: int64) (index: uint32) (buf: int64) (size: uint32) : int =
    if buf = 0L || size = 0u then E_INVALIDARG
    else
        match tryGetDwSlot self with
        | Some { Obj = ObjLocStrings (locs, _) } when int index < locs.Length ->
            let _ = writeWideString buf (int size) locs.[int index]
            S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private lsGetStringLength (self: int64) (index: uint32) (pLen: int64) : int =
    if pLen = 0L then E_POINTER
    else
        match tryGetDwSlot self with
        | Some { Obj = ObjLocStrings (_, strs) } when int index < strs.Length ->
            write32 pLen strs.[int index].Length
            S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private lsGetString (self: int64) (index: uint32) (buf: int64) (size: uint32) : int =
    if buf = 0L || size = 0u then E_INVALIDARG
    else
        match tryGetDwSlot self with
        | Some { Obj = ObjLocStrings (_, strs) } when int index < strs.Length ->
            let _ = writeWideString buf (int size) strs.[int index]
            S_OK
        | _ -> E_INVALIDARG

// ---- Helpers to write DWRITE_FONT_METRICS -----------------------------------

let private writeFontMetrics (dst: int64) (face: LoadedFontFace) : unit =
    if dst <> 0L then
        write16 (dst + 0L) face.UnitsPerEm
        write16 (dst + 2L) face.Ascent
        write16 (dst + 4L) face.Descent
        write16 (dst + 6L) face.LineGap
        write16 (dst + 8L) face.CapHeight
        write16 (dst + 10L) face.XHeight
        write16 (dst + 12L) face.UnderlinePosition
        write16 (dst + 14L) face.UnderlineThickness
        write16 (dst + 16L) face.StrikethroughPosition
        write16 (dst + 18L) face.StrikethroughThickness

// ---- IDWriteFontFace (18 slots) ---------------------------------------------

[<NativeCallable>]
let private ffGetType (_self: int64) : int = DWRITE_FONT_FACE_TYPE_TRUETYPE

[<NativeCallable>]
let private ffGetFiles (self: int64) (pNum: int64) (ppFiles: int64) : int =
    if pNum = 0L then E_POINTER
    else
        match tryGetDwSlot self with
        | Some { Obj = ObjFontFace f } ->
            if ppFiles = 0L then
                write32 pNum 1
                S_OK
            else
                let n = read32 pNum
                if n < 1 then
                    write32 pNum 1
                    E_INVALIDARG
                else
                    let fpath = if f.FilePath.Length > 0 then f.FilePath else f.FamilyName
                    let fid = registerFontFileEntry fpath f.Data
                    let p = allocDwObject vtblFontFile KindFontFile (ObjFontFile (fid, fpath, f.Data))
                    if p = 0L then E_OUTOFMEMORY
                    else
                        write32 pNum 1
                        write64 ppFiles p
                        S_OK
        | _ -> write32 pNum 0; S_OK

[<NativeCallable>]
let private ffTryGetFontTable (self: int64) (tag: uint32) (ppData: int64) (pSize: int64) (ppCtx: int64) (pExists: int64) : int =
    if ppData <> 0L then write64 ppData 0L
    if pSize <> 0L then write32 pSize 0
    if ppCtx <> 0L then write64 ppCtx 0L
    if pExists <> 0L then write32 pExists 0
    match tryGetDwSlot self with
    | Some { Obj = ObjFontFace f } when f.Data.Length > 0 ->
        let cs = [| char (int (tag &&& 0xFFu)); char (int ((tag >>> 8) &&& 0xFFu));
                    char (int ((tag >>> 16) &&& 0xFFu)); char (int ((tag >>> 24) &&& 0xFFu)) |]
        let tagStr = System.String(cs)
        match findTableRec f.Tables tagStr with
        | Some tr when tr.Offset >= 0 && tr.Offset + tr.Length <= f.Data.Length ->
            let basePtr = ensureNativeFontBytes f.Data
            if basePtr <> 0L then
                if ppData <> 0L then write64 ppData (basePtr + int64 tr.Offset)
                if pSize <> 0L then write32 pSize tr.Length
                if ppCtx <> 0L then write64 ppCtx 1L
                if pExists <> 0L then write32 pExists 1
            S_OK
        | _ -> S_OK
    | _ -> S_OK

[<NativeCallable>]
let private flGetReferenceKey (self: int64) (ppKey: int64) (pKeySize: int64) : int =
    if ppKey = 0L || pKeySize = 0L then E_POINTER
    else
        if dwFontKeySlab = 0L then dwFontKeySlab <- allocNativePages 4096L
        let slotIdx = dwFontKeyNext &&& 255
        dwFontKeyNext <- dwFontKeyNext + 1
        let keyAddr = dwFontKeySlab + int64 (slotIdx * 16)
        let keyVal =
            match tryGetDwSlot self with
            | Some { Obj = ObjFontFile (fid, _, data) } ->
                let _ = ensureNativeFontBytes data
                int64 fid
            | _ -> 0L
        write64 keyAddr keyVal
        write64 ppKey keyAddr
        write32 pKeySize 8
        S_OK

[<NativeCallable>]
let private flGetLoader (_self: int64) (ppLoader: int64) : int =
    if ppLoader = 0L then E_POINTER
    else
        let p = allocDwObject vtblFontFileLoader KindFontFileLoader ObjFontFileLoader
        if p = 0L then E_OUTOFMEMORY else write64 ppLoader p; S_OK

[<NativeCallable>]
let private flAnalyze (self: int64) (pSupp: int64) (pFileType: int64) (pFaceType: int64) (pNumFaces: int64) : int =
    let hasBytes =
        match tryGetDwSlot self with
        | Some { Obj = ObjFontFile (_, _, bytes) } -> bytes.Length >= 12
        | _ -> false
    if pSupp <> 0L then write32 pSupp (if hasBytes then 1 else 0)
    if pFileType <> 0L then write32 pFileType (if hasBytes then 2 else 0) // DWRITE_FONT_FILE_TYPE_TRUETYPE
    if pFaceType <> 0L then write32 pFaceType (if hasBytes then DWRITE_FONT_FACE_TYPE_TRUETYPE else 7)
    if pNumFaces <> 0L then write32 pNumFaces (if hasBytes then 1 else 0)
    S_OK

[<NativeCallable>]
let private flStreamReadFragment (self: int64) (ppFragStart: int64) (fileOff: int64) (fragSize: int64) (ppFragCtx: int64) : int =
    if ppFragStart = 0L || ppFragCtx = 0L then E_POINTER
    else
        write64 ppFragStart 0L
        write64 ppFragCtx 0L
        match tryGetDwSlot self with
        | Some { Obj = ObjFontFileStream (bytes, basePtr) } when basePtr <> 0L && fileOff >= 0L && fragSize >= 0L && fileOff + fragSize <= int64 bytes.Length ->
            write64 ppFragStart (basePtr + fileOff)
            write64 ppFragCtx 1L
            S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private flStreamReleaseFragment (_self: int64) (_ctx: int64) : unit = ()

[<NativeCallable>]
let private flStreamGetFileSize (self: int64) (pSize: int64) : int =
    if pSize = 0L then E_POINTER
    else
        match tryGetDwSlot self with
        | Some { Obj = ObjFontFileStream (bytes, _) } -> write64 pSize (int64 bytes.Length); S_OK
        | _ -> write64 pSize 0L; E_INVALIDARG

[<NativeCallable>]
let private flStreamGetLastWriteTime (_self: int64) (pTime: int64) : int =
    if pTime = 0L then E_POINTER
    else write64 pTime 133500000000000000L; S_OK

[<NativeCallable>]
let private flLoaderCreateStream (_self: int64) (keyPtr: int64) (keySize: uint32) (ppStream: int64) : int =
    if ppStream = 0L then E_POINTER
    else
        write64 ppStream 0L
        if keyPtr = 0L || keySize < 8u then E_INVALIDARG
        else
            let fid = int (read64 keyPtr)
            if fid <= 0 || fid > fontFileStore.Count then DWRITE_E_FILENOTFOUND
            else
                let _, bytes = fontFileStore.[fid - 1]
                let nativePtr = ensureNativeFontBytes bytes
                if nativePtr = 0L then E_OUTOFMEMORY
                else
                    let p = allocDwObject vtblFontFileStream KindFontFileStream (ObjFontFileStream (bytes, nativePtr))
                    if p = 0L then E_OUTOFMEMORY
                    else
                        write64 ppStream p
                        S_OK

[<NativeCallable>]
let private flLocalGetFilePathLengthFromKey (_self: int64) (keyPtr: int64) (keySize: uint32) (pLen: int64) : int =
    if pLen = 0L then E_POINTER
    else
        write32 pLen 0
        if keyPtr = 0L || keySize < 8u then E_INVALIDARG
        else
            let fid = int (read64 keyPtr)
            if fid <= 0 || fid > fontFileStore.Count then DWRITE_E_FILENOTFOUND
            else
                let path, _ = fontFileStore.[fid - 1]
                write32 pLen path.Length
                S_OK

[<NativeCallable>]
let private flLocalGetFilePathFromKey (_self: int64) (keyPtr: int64) (keySize: uint32) (buf: int64) (bufSize: uint32) : int =
    if buf = 0L || bufSize = 0u then E_INVALIDARG
    else
        if keyPtr = 0L || keySize < 8u then E_INVALIDARG
        else
            let fid = int (read64 keyPtr)
            if fid <= 0 || fid > fontFileStore.Count then DWRITE_E_FILENOTFOUND
            else
                let path, _ = fontFileStore.[fid - 1]
                if int bufSize <= path.Length then E_INVALIDARG
                else
                    let _ = writeWideString buf (int bufSize) path
                    S_OK

[<NativeCallable>]
let private flLocalGetLastWriteTimeFromKey (_self: int64) (_keyPtr: int64) (_keySize: uint32) (pTime: int64) : int =
    if pTime = 0L then E_POINTER
    else
        write64 pTime 133500000000000000L
        S_OK

[<NativeCallable>]
let private ffGetIndex (_self: int64) : uint32 = 0u

[<NativeCallable>]
let private ffGetSimulations (_self: int64) : int = 0

[<NativeCallable>]
let private ffIsSymbolFont (self: int64) : int =
    match tryGetDwSlot self with
    | Some { Obj = ObjFontFace f } -> if f.IsSymbol then 1 else 0
    | _ -> 0

[<NativeCallable>]
let private ffGetMetrics (self: int64) (pMetrics: int64) : unit =
    match tryGetDwSlot self with
    | Some { Obj = ObjFontFace f } -> writeFontMetrics pMetrics f
    | _ -> ()

[<NativeCallable>]
let private ffGetGlyphCount (self: int64) : uint16 =
    match tryGetDwSlot self with
    | Some { Obj = ObjFontFace f } -> uint16 (min 65535 f.NumGlyphs)
    | _ -> 0us

[<NativeCallable>]
let private ffGetDesignGlyphMetrics (self: int64) (pGids: int64) (count: uint32) (pMetrics: int64) (_isSideways: int) : int =
    if pGids = 0L || pMetrics = 0L then E_INVALIDARG
    else
        match tryGetDwSlot self with
        | Some { Obj = ObjFontFace f } ->
            let n = int count
            for i in 0 .. n - 1 do
                let gid = readU16 (pGids + int64 i * 2L)
                let adv = getGlyphAdvanceUnits f gid
                let lsb = getGlyphLsbUnits f gid
                let xMin, yMin, xMax, yMax =
                    if f.IsOpenType && f.Loca.Length > 0 then
                        match parseGlyphBBox f.GlyfOffset f.Loca gid f.Data with
                        | Some bb -> bb
                        | None -> (0, 0, adv, f.Ascent)
                    else (lsb, 0, max lsb (adv - 40), f.CapHeight)
                let rsb = adv - lsb - (xMax - xMin)
                let advH = f.Ascent + f.Descent
                let tsb = f.Ascent - yMax
                let bsb = yMin + f.Descent
                let mOff = pMetrics + int64 i * 28L
                write32 (mOff + 0L) lsb
                write32 (mOff + 4L) adv
                write32 (mOff + 8L) rsb
                write32 (mOff + 12L) tsb
                write32 (mOff + 16L) advH
                write32 (mOff + 20L) bsb
                write32 (mOff + 24L) f.Ascent
            S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private ffGetGlyphIndices (self: int64) (pCodepoints: int64) (count: uint32) (pGids: int64) : int =
    if pCodepoints = 0L || pGids = 0L then E_INVALIDARG
    else
        match tryGetDwSlot self with
        | Some { Obj = ObjFontFace f } ->
            for i in 0 .. int count - 1 do
                let cp = int (readU32 (pCodepoints + int64 i * 4L))
                let gid = mapCodepointToGlyph f cp
                write16 (pGids + int64 i * 2L) gid
            S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private ffGetRecommendedRenderingMode (_self: int64) (_emSize: float32) (_pixelsPerDip: float32)
                                          (_measuringMode: int) (_renderingParams: int64)
                                          (pRenderingMode: int64) : int =
    if pRenderingMode = 0L then E_POINTER
    else
        write32 pRenderingMode DWRITE_RENDERING_MODE_NATURAL_SYMMETRIC
        S_OK

[<NativeCallable>]
let private ffGetGdiCompatibleMetrics (self: int64) (_emSize: float32) (_pixelsPerDip: float32)
                                      (_transform: int64) (pMetrics: int64) : int =
    if pMetrics = 0L then E_POINTER
    else
        match tryGetDwSlot self with
        | Some { Obj = ObjFontFace f } ->
            writeFontMetrics pMetrics f
            S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private ffGetGdiCompatibleGlyphMetrics (self: int64) (_emSize: float32) (_pixelsPerDip: float32)
                                           (_transform: int64) (_useGdiNatural: int)
                                           (pGids: int64) (count: uint32) (pMetrics: int64) (isSideways: int) : int =
    ffGetDesignGlyphMetrics self pGids count pMetrics isSideways

// ---- IDWriteRenderingParams (8 slots) ---------------------------------------

[<NativeCallable>]
let private rpGetGamma (self: int64) : float32 =
    match tryGetDwSlot self with
    | Some { Obj = ObjRenderingParams rp } -> float32 rp.Gamma
    | _ -> 2.2f

[<NativeCallable>]
let private rpGetEnhancedContrast (self: int64) : float32 =
    match tryGetDwSlot self with
    | Some { Obj = ObjRenderingParams rp } -> float32 rp.EnhancedContrast
    | _ -> 0.5f

[<NativeCallable>]
let private rpGetClearTypeLevel (self: int64) : float32 =
    match tryGetDwSlot self with
    | Some { Obj = ObjRenderingParams rp } -> float32 rp.ClearTypeLevel
    | _ -> 0.5f

[<NativeCallable>]
let private rpGetPixelGeometry (self: int64) : int =
    match tryGetDwSlot self with
    | Some { Obj = ObjRenderingParams rp } -> rp.PixelGeometry
    | _ -> DWRITE_PIXEL_GEOMETRY_RGB

[<NativeCallable>]
let private rpGetRenderingMode (self: int64) : int =
    match tryGetDwSlot self with
    | Some { Obj = ObjRenderingParams rp } -> rp.RenderingMode
    | _ -> DWRITE_RENDERING_MODE_NATURAL_SYMMETRIC

// ---- IDWriteGlyphRunAnalysis (6 slots) + Affine Analytic Coverage Rasterizer -

let private flattenEdgesAffine (cmds: PathCmd[]) (emScale: float) (penX: float) (penY: float)
                               (m11: float) (m12: float) (m21: float) (m22: float)
                               (dx: float) (dy: float) (ppd: float)
                               (segs: ResizeArray<EdgeSeg>)
                               (minXRef: float ref) (minYRef: float ref)
                               (maxXRef: float ref) (maxYRef: float ref) : unit =
    let touch sx sy =
        if sx < minXRef.Value then minXRef.Value <- sx
        if sx > maxXRef.Value then maxXRef.Value <- sx
        if sy < minYRef.Value then minYRef.Value <- sy
        if sy > maxYRef.Value then maxYRef.Value <- sy

    let mapPt fx fy =
        let dipX = penX + fx * emScale
        let dipY = penY - fy * emScale // TrueType Y-up -> DirectWrite Y-down
        let devX = (m11 * dipX + m21 * dipY + dx) * ppd
        let devY = (m12 * dipX + m22 * dipY + dy) * ppd
        touch devX devY
        (devX, devY)

    let addLine x0 y0 x1 y1 =
        if abs (y1 - y0) > 1e-6 then
            if y0 < y1 then segs.Add({ X0 = x0; Y0 = y0; X1 = x1; Y1 = y1; Dir = 1 })
            else segs.Add({ X0 = x1; Y0 = y1; X1 = x0; Y1 = y0; Dir = -1 })

    let mutable sx = 0.0
    let mutable sy = 0.0
    let mutable cx = 0.0
    let mutable cy = 0.0
    let mutable hasOpen = false

    for i in 0 .. cmds.Length - 1 do
        match cmds.[i] with
        | MoveTo (x, y) ->
            if hasOpen then addLine cx cy sx sy
            let mx, my = mapPt x y
            sx <- mx; sy <- my
            cx <- mx; cy <- my
            hasOpen <- true
        | LineTo (x, y) ->
            let nx, ny = mapPt x y
            addLine cx cy nx ny
            cx <- nx; cy <- ny
        | QuadTo (qx, qy, x, y) ->
            let p1x, p1y = mapPt qx qy
            let p2x, p2y = mapPt x y
            let ddx = p1x - 0.5 * (cx + p2x)
            let ddy = p1y - 0.5 * (cy + p2y)
            let dist = sqrt (ddx * ddx + ddy * ddy)
            let steps = max 2 (min 24 (int (ceil (sqrt (dist * 4.0) + 1.0))))
            let mutable px = cx
            let mutable py = cy
            for s in 1 .. steps do
                let t = float s / float steps
                let mt = 1.0 - t
                let nx = mt * mt * cx + 2.0 * mt * t * p1x + t * t * p2x
                let ny = mt * mt * cy + 2.0 * mt * t * p1y + t * t * p2y
                touch nx ny
                addLine px py nx ny
                px <- nx; py <- ny
            cx <- p2x; cy <- p2y
        | CubicTo (c1x, c1y, c2x, c2y, x, y) ->
            let p1x, p1y = mapPt c1x c1y
            let p2x, p2y = mapPt c2x c2y
            let p3x, p3y = mapPt x y
            let steps = 12
            let mutable px = cx
            let mutable py = cy
            for s in 1 .. steps do
                let t = float s / float steps
                let mt = 1.0 - t
                let nx = mt*mt*mt*cx + 3.0*mt*mt*t*p1x + 3.0*mt*t*t*p2x + t*t*t*p3x
                let ny = mt*mt*mt*cy + 3.0*mt*mt*t*p1y + 3.0*mt*t*t*p2y + t*t*t*p3y
                touch nx ny
                addLine px py nx ny
                px <- nx; py <- ny
            cx <- p3x; cy <- p3y
        | Close ->
            if hasOpen then
                addLine cx cy sx sy
                cx <- sx; cy <- sy
                hasOpen <- false
    if hasOpen then addLine cx cy sx sy

let private rasterizeGlyphRunState
    (face: LoadedFontFace) (emSize: float) (gids: int[]) (advs: float[] option) (offs: (float * float)[] option)
    (ppd: float) (m11: float) (m12: float) (m21: float) (m22: float) (dx: float) (dy: float)
    (baseX: float) (baseY: float) (renderingMode: int) : GlyphRunAnalysisState =
    let empty =
        { Left = 0; Top = 0; Right = 0; Bottom = 0
          Alpha1x1 = [||]; Alpha3x1 = [||]; RenderingMode = renderingMode }
    if gids.Length = 0 || emSize <= 0.0 then empty
    else
        let effPpd = if ppd > 0.0 then ppd else 1.0
        let emScale = emSize / float face.UnitsPerEm
        if not face.IsOpenType then
            // Fallback 8x12 bitmap path when no OpenType SFNT is loaded
            let bmp = rasterizeFallbackGlyph gids.[0] (emSize * effPpd)
            if bmp.Width <= 0 || bmp.Height <= 0 then empty
            else
                let left = int (floor ((m11 * baseX + m21 * baseY + dx) * effPpd)) + bmp.BearingX
                let top = int (floor ((m12 * baseX + m22 * baseY + dy) * effPpd)) - bmp.BearingY
                let a3 = Array.zeroCreate<byte> (bmp.Width * bmp.Height * 3)
                for i in 0 .. bmp.Alpha.Length - 1 do
                    let v = bmp.Alpha.[i]
                    a3.[i * 3 + 0] <- v
                    a3.[i * 3 + 1] <- v
                    a3.[i * 3 + 2] <- v
                { Left = left; Top = top; Right = left + bmp.Width; Bottom = top + bmp.Height
                  Alpha1x1 = bmp.Alpha; Alpha3x1 = a3; RenderingMode = renderingMode }
        else
            let segs = ResizeArray<EdgeSeg>()
            let minX = ref 1e9
            let minY = ref 1e9
            let maxX = ref -1e9
            let maxY = ref -1e9
            let mutable penX = baseX
            let penY = baseY
            for i in 0 .. gids.Length - 1 do
                let gid = gids.[i]
                let advOff, ascOff =
                    match offs with
                    | Some arr when i < arr.Length -> arr.[i]
                    | _ -> (0.0, 0.0)
                let cmds = extractGlyphPathRec face gid 0
                if cmds.Length > 0 then
                    flattenEdgesAffine cmds emScale (penX + advOff) (penY - ascOff)
                                       m11 m12 m21 m22 dx dy effPpd segs minX minY maxX maxY
                let stepAdv =
                    match advs with
                    | Some arr when i < arr.Length -> arr.[i]
                    | _ -> float (getGlyphAdvanceUnits face gid) * emScale
                penX <- penX + stepAdv

            if segs.Count = 0 || minX.Value >= maxX.Value || minY.Value >= maxY.Value then empty
            else
                let left = int (floor minX.Value) - 1
                let top = int (floor minY.Value) - 1
                let right = min (left + 2048) (int (ceil maxX.Value) + 1)
                let bottom = min (top + 512) (int (ceil maxY.Value) + 1)
                let w = right - left
                let h = bottom - top
                if w <= 0 || h <= 0 then empty
                else
                    let edges = segs.ToArray()
                    let alpha1 = Array.zeroCreate<byte> (w * h)
                    let alpha3 = Array.zeroCreate<byte> (w * h * 3)
                    let xs = Array.zeroCreate<float> 128
                    let dirs = Array.zeroCreate<int> 128
                    let row1 = Array.zeroCreate<float> w
                    let rowSub = Array.zeroCreate<float> (w * 3)
                    let fLeft = float left
                    let fTop = float top
                    for py in 0 .. h - 1 do
                        for i in 0 .. w - 1 do row1.[i] <- 0.0
                        for i in 0 .. w * 3 - 1 do rowSub.[i] <- 0.0
                        for sub in 0 .. 3 do
                            let sy = fTop + float py + (float sub + 0.5) * 0.25
                            let mutable cnt = 0
                            for e in 0 .. edges.Length - 1 do
                                let seg = edges.[e]
                                if sy >= seg.Y0 && sy < seg.Y1 && cnt < 128 then
                                    let t = (sy - seg.Y0) / (seg.Y1 - seg.Y0)
                                    xs.[cnt] <- seg.X0 + t * (seg.X1 - seg.X0) - fLeft
                                    dirs.[cnt] <- seg.Dir
                                    cnt <- cnt + 1
                            // Insertion sort intersections by x
                            for i in 1 .. cnt - 1 do
                                let kx = xs.[i]
                                let kd = dirs.[i]
                                let mutable j = i - 1
                                while j >= 0 && xs.[j] > kx do
                                    xs.[j + 1] <- xs.[j]
                                    dirs.[j + 1] <- dirs.[j]
                                    j <- j - 1
                                xs.[j + 1] <- kx
                                dirs.[j + 1] <- kd
                            // Non-zero winding spans -> 1x1 pixel coverage + 3x1 subpixel coverage
                            let mutable winding = 0
                            let mutable spanStart = 0.0
                            for i in 0 .. cnt - 1 do
                                let prevW = winding
                                winding <- winding + dirs.[i]
                                if prevW = 0 && winding <> 0 then
                                    spanStart <- xs.[i]
                                elif prevW <> 0 && winding = 0 then
                                    let spanEnd = xs.[i]
                                    if spanEnd > spanStart then
                                        // 1x1 analytic coverage
                                        let pStart = max 0 (int (floor spanStart))
                                        let pEnd = min (w - 1) (int (floor spanEnd))
                                        for px in pStart .. pEnd do
                                            let a = max (float px) spanStart
                                            let b = min (float (px + 1)) spanEnd
                                            if b > a then
                                                row1.[px] <- row1.[px] + (b - a) * 0.25
                                        // 3x1 subpixel analytic coverage (scale x by 3)
                                        let sStartF = spanStart * 3.0
                                        let sEndF = spanEnd * 3.0
                                        let sStart = max 0 (int (floor sStartF))
                                        let sEnd = min (w * 3 - 1) (int (floor sEndF))
                                        for spx in sStart .. sEnd do
                                            let a = max (float spx) sStartF
                                            let b = min (float (spx + 1)) sEndF
                                            if b > a then
                                                rowSub.[spx] <- rowSub.[spx] + (b - a) * 0.25
                        let off1 = py * w
                        for px in 0 .. w - 1 do
                            let c = row1.[px]
                            let v = if c <= 0.0 then 0 elif c >= 1.0 then 255 else int (round (c * 255.0))
                            alpha1.[off1 + px] <- byte v
                        // Apply mild 3-tap LCD FIR filter (0.25, 0.50, 0.25) for crisp fringe-free ClearType 3x1
                        let off3 = py * w * 3
                        let nSub = w * 3
                        for spx in 0 .. nSub - 1 do
                            let cPrev = if spx > 0 then rowSub.[spx - 1] else 0.0
                            let cCur = rowSub.[spx]
                            let cNext = if spx + 1 < nSub then rowSub.[spx + 1] else 0.0
                            let f = 0.25 * cPrev + 0.50 * cCur + 0.25 * cNext
                            let v = if f <= 0.0 then 0 elif f >= 1.0 then 255 else int (round (f * 255.0))
                            alpha3.[off3 + spx] <- byte v
                    { Left = left; Top = top; Right = right; Bottom = bottom
                      Alpha1x1 = alpha1; Alpha3x1 = alpha3; RenderingMode = renderingMode }

[<NativeCallable>]
let private graGetAlphaTextureBounds (self: int64) (_textureType: int) (pBounds: int64) : int =
    if pBounds = 0L then E_POINTER
    else
        match tryGetDwSlot self with
        | Some { Obj = ObjGlyphRunAnalysis st } ->
            write32 (pBounds + 0L) st.Left
            write32 (pBounds + 4L) st.Top
            write32 (pBounds + 8L) st.Right
            write32 (pBounds + 12L) st.Bottom
            S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private graCreateAlphaTexture (self: int64) (textureType: int) (pBounds: int64)
                                  (pAlphaValues: int64) (bufferSize: uint32) : int =
    if pBounds = 0L || pAlphaValues = 0L then E_POINTER
    else
        match tryGetDwSlot self with
        | Some { Obj = ObjGlyphRunAnalysis st } ->
            let reqL = read32 (pBounds + 0L)
            let reqT = read32 (pBounds + 4L)
            let reqR = read32 (pBounds + 8L)
            let reqB = read32 (pBounds + 12L)
            let bw = reqR - reqL
            let bh = reqB - reqT
            if bw <= 0 || bh <= 0 then S_OK
            else
                let bpp = if textureType = DWRITE_TEXTURE_CLEARTYPE_3x1 then 3 else 1
                let needed = int64 bw * int64 bh * int64 bpp
                if int64 bufferSize < needed then E_INVALIDARG
                else
                    zeroMem pAlphaValues needed
                    let srcW = st.Right - st.Left
                    let srcH = st.Bottom - st.Top
                    let srcArr = if bpp = 3 then st.Alpha3x1 else st.Alpha1x1
                    if srcW > 0 && srcH > 0 && srcArr.Length >= srcW * srcH * bpp then
                        let xStart = max reqL st.Left
                        let xEnd = min reqR st.Right
                        let yStart = max reqT st.Top
                        let yEnd = min reqB st.Bottom
                        for y in yStart .. yEnd - 1 do
                            let sy = y - st.Top
                            let dy = y - reqT
                            for x in xStart .. xEnd - 1 do
                                let sx = x - st.Left
                                let dx = x - reqL
                                let sBase = (sy * srcW + sx) * bpp
                                let dBase = int64 ((dy * bw + dx) * bpp)
                                for c in 0 .. bpp - 1 do
                                    write8 (pAlphaValues + dBase + int64 c) (int srcArr.[sBase + c])
                    S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private graGetAlphaBlendParams (_self: int64) (renderingParamsPtr: int64)
                                   (pGamma: int64) (pContrast: int64) (pClearType: int64) : int =
    let gamma, contrast, ct =
        match tryGetDwSlot renderingParamsPtr with
        | Some { Obj = ObjRenderingParams rp } -> (rp.Gamma, rp.EnhancedContrast, rp.ClearTypeLevel)
        | _ -> (2.2, 0.5, 0.5)
    if pGamma <> 0L then writeF32 pGamma gamma
    if pContrast <> 0L then writeF32 pContrast contrast
    if pClearType <> 0L then writeF32 pClearType ct
    S_OK

// ---- IDWriteFont (14 slots) -------------------------------------------------

[<NativeCallable>]
let private fontGetFontFamily (self: int64) (ppFam: int64) : int =
    if ppFam = 0L then E_POINTER
    else
        write64 ppFam 0L
        match tryGetDwSlot self with
        | Some { Obj = ObjFont f } ->
            ensureBuiltinFont ()
            let mutable fam = systemFamilies.[0]
            for i in 0 .. systemFamilies.Count - 1 do
                if equalsIgnoreCase systemFamilies.[i].FamilyName f.FamilyName then fam <- systemFamilies.[i]
            let p = allocDwObject vtblFamily KindFamily (ObjFamily fam)
            if p = 0L then E_OUTOFMEMORY else write64 ppFam p; S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private fontGetWeight (self: int64) : int =
    match tryGetDwSlot self with
    | Some { Obj = ObjFont f } -> f.Weight
    | _ -> DWRITE_FONT_WEIGHT_NORMAL

[<NativeCallable>]
let private fontGetStretch (self: int64) : int =
    match tryGetDwSlot self with
    | Some { Obj = ObjFont f } -> f.Stretch
    | _ -> DWRITE_FONT_STRETCH_NORMAL

[<NativeCallable>]
let private fontGetStyle (self: int64) : int =
    match tryGetDwSlot self with
    | Some { Obj = ObjFont f } -> f.Style
    | _ -> DWRITE_FONT_STYLE_NORMAL

[<NativeCallable>]
let private fontIsSymbolFont (self: int64) : int =
    match tryGetDwSlot self with
    | Some { Obj = ObjFont f } -> if f.IsSymbol then 1 else 0
    | _ -> 0

[<NativeCallable>]
let private fontGetFaceNames (self: int64) (ppNames: int64) : int =
    if ppNames = 0L then E_POINTER
    else
        write64 ppNames 0L
        match tryGetDwSlot self with
        | Some { Obj = ObjFont f } ->
            let p = allocDwObject vtblLocStrings KindLocStrings (ObjLocStrings ([| "en-us" |], [| f.SubfamilyName |]))
            if p = 0L then E_OUTOFMEMORY else write64 ppNames p; S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private fontGetInfoStrings (self: int64) (strId: int) (ppStrs: int64) (pExists: int64) : int =
    if ppStrs <> 0L then write64 ppStrs 0L
    if pExists <> 0L then write32 pExists 0
    match tryGetDwSlot self with
    | Some { Obj = ObjFont f } ->
        let txt =
            match strId with
            | 1 | 2 | 12 -> f.FamilyName
            | 4 -> if f.SubfamilyName.Length > 0 && not (equalsIgnoreCase f.SubfamilyName "Regular") then f.FamilyName + " " + f.SubfamilyName else f.FamilyName
            | 6 -> f.FamilyName + "-" + f.SubfamilyName
            | _ -> ""
        if txt.Length > 0 && ppStrs <> 0L then
            let p = allocDwObject vtblLocStrings KindLocStrings (ObjLocStrings ([| "en-us" |], [| txt |]))
            if p <> 0L then
                write64 ppStrs p
                if pExists <> 0L then write32 pExists 1
        S_OK
    | _ -> S_OK

[<NativeCallable>]
let private fontGetSimulations (_self: int64) : int = 0

[<NativeCallable>]
let private fontGetMetrics (self: int64) (pMetrics: int64) : unit =
    match tryGetDwSlot self with
    | Some { Obj = ObjFont f } -> writeFontMetrics pMetrics f
    | _ -> ()

[<NativeCallable>]
let private fontHasCharacter (self: int64) (cp: uint32) (pExists: int64) : int =
    if pExists = 0L then E_POINTER
    else
        match tryGetDwSlot self with
        | Some { Obj = ObjFont f } ->
            let gid = mapCodepointToGlyph f (int cp)
            write32 pExists (if gid <> 0 then 1 else 0)
            S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private fontCreateFontFace (self: int64) (ppFace: int64) : int =
    if ppFace = 0L then E_POINTER
    else
        write64 ppFace 0L
        match tryGetDwSlot self with
        | Some { Obj = ObjFont f } ->
            let p = allocDwObject vtblFontFace KindFontFace (ObjFontFace f)
            if p = 0L then E_OUTOFMEMORY else write64 ppFace p; S_OK
        | _ -> E_INVALIDARG

// ---- IDWriteFontFamily (9 slots) --------------------------------------------

[<NativeCallable>]
let private famGetFontCollection (_self: int64) (ppCol: int64) : int =
    if ppCol = 0L then E_POINTER
    else
        let p = allocDwObject vtblCollection KindCollection ObjCollection
        if p = 0L then E_OUTOFMEMORY else write64 ppCol p; S_OK

[<NativeCallable>]
let private famGetFontCount (self: int64) : uint32 =
    match tryGetDwSlot self with
    | Some { Obj = ObjFamily fam } -> uint32 fam.Faces.Count
    | _ -> 0u

[<NativeCallable>]
let private famGetFont (self: int64) (index: uint32) (ppFont: int64) : int =
    if ppFont = 0L then E_POINTER
    else
        write64 ppFont 0L
        match tryGetDwSlot self with
        | Some { Obj = ObjFamily fam } when int index < fam.Faces.Count ->
            let p = allocDwObject vtblFont KindFont (ObjFont fam.Faces.[int index])
            if p = 0L then E_OUTOFMEMORY else write64 ppFont p; S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private famGetFamilyNames (self: int64) (ppNames: int64) : int =
    if ppNames = 0L then E_POINTER
    else
        write64 ppNames 0L
        match tryGetDwSlot self with
        | Some { Obj = ObjFamily fam } ->
            let p = allocDwObject vtblLocStrings KindLocStrings (ObjLocStrings ([| "en-us" |], [| fam.FamilyName |]))
            if p = 0L then E_OUTOFMEMORY else write64 ppNames p; S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private famGetFirstMatchingFont (self: int64) (weight: int) (_stretch: int) (style: int) (ppFont: int64) : int =
    if ppFont = 0L then E_POINTER
    else
        write64 ppFont 0L
        match tryGetDwSlot self with
        | Some { Obj = ObjFamily fam } when fam.Faces.Count > 0 ->
            let mutable best = fam.Faces.[0]
            let mutable bestScore = 1000000
            for i in 0 .. fam.Faces.Count - 1 do
                let f = fam.Faces.[i]
                let sc = (if f.Style = style then 0 else 500) + abs (f.Weight - weight)
                if sc < bestScore then
                    bestScore <- sc
                    best <- f
            let p = allocDwObject vtblFont KindFont (ObjFont best)
            if p = 0L then E_OUTOFMEMORY else write64 ppFont p; S_OK
        | _ -> E_INVALIDARG

[<NativeCallable>]
let private famGetMatchingFonts (self: int64) (_weight: int) (_stretch: int) (_style: int) (ppList: int64) : int =
    if ppList = 0L then E_POINTER
    else
        write64 ppList 0L
        match tryGetDwSlot self with
        | Some { Obj = ObjFamily fam } ->
            let p = allocDwObject vtblFamily KindFamily (ObjFamily fam)
            if p = 0L then E_OUTOFMEMORY else write64 ppList p; S_OK
        | _ -> E_INVALIDARG

// ---- IDWriteFontCollection (7 slots) ----------------------------------------

let private collectionFamiliesOf (self: int64) : FontFamilyEntry[] =
    match tryGetDwSlot self with
    | Some { Obj = ObjCustomCollection fams } -> fams
    | _ ->
        ensureBuiltinFont ()
        systemFamilies.ToArray()

[<NativeCallable>]
let private colGetFontFamilyCount (self: int64) : uint32 =
    uint32 (collectionFamiliesOf self).Length

[<NativeCallable>]
let private colGetFontFamily (self: int64) (index: uint32) (ppFam: int64) : int =
    if ppFam = 0L then E_POINTER
    else
        write64 ppFam 0L
        let fams = collectionFamiliesOf self
        if int index >= fams.Length then E_INVALIDARG
        else
            let p = allocDwObject vtblFamily KindFamily (ObjFamily fams.[int index])
            if p = 0L then E_OUTOFMEMORY else write64 ppFam p; S_OK

[<NativeCallable>]
let private colFindFamilyName (self: int64) (namePtr: int64) (pIndex: int64) (pExists: int64) : int =
    if namePtr = 0L || pIndex = 0L || pExists = 0L then E_POINTER
    else
        let fams = collectionFamiliesOf self
        let wanted = readWideString namePtr 256
        let mutable found = -1
        for i in 0 .. fams.Length - 1 do
            if found < 0 && equalsIgnoreCase fams.[i].FamilyName wanted then found <- i
        if found >= 0 then
            write32 pIndex found
            write32 pExists 1
        else
            write32 pIndex -1
            write32 pExists 0
        S_OK

[<NativeCallable>]
let private colGetFontFromFontFace (_self: int64) (facePtr: int64) (ppFont: int64) : int =
    if ppFont = 0L then E_POINTER
    else
        write64 ppFont 0L
        match tryGetDwSlot facePtr with
        | Some { Obj = ObjFontFace f } ->
            let p = allocDwObject vtblFont KindFont (ObjFont f)
            if p = 0L then E_OUTOFMEMORY else write64 ppFont p; S_OK
        | _ -> DWRITE_E_NOFONT

// ---- IDWriteTextFormat (28 slots, also base of IDWriteTextLayout!) ----------

let private getFormatAndMarkDirty (self: int64) (mutatesLayout: bool) : TextFormatState option =
    match tryGetDwSlot self with
    | Some { Obj = ObjTextFormat tf } -> Some tf
    | Some { Obj = ObjTextLayout tl } ->
        if mutatesLayout then tl.Dirty <- true
        Some tl.Format
    | _ -> None

[<NativeCallable>]
let private tfSetTextAlignment (self: int64) (align: int) : int =
    match getFormatAndMarkDirty self true with
    | Some tf -> tf.TextAlignment <- align; S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private tfSetParagraphAlignment (self: int64) (align: int) : int =
    match getFormatAndMarkDirty self true with
    | Some tf -> tf.ParagraphAlignment <- align; S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private tfSetWordWrapping (self: int64) (wrap: int) : int =
    match getFormatAndMarkDirty self true with
    | Some tf -> tf.WordWrapping <- wrap; S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private tfSetReadingDirection (self: int64) (dir: int) : int =
    match getFormatAndMarkDirty self true with
    | Some tf -> tf.ReadingDirection <- dir; S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private tfSetFlowDirection (self: int64) (dir: int) : int =
    match getFormatAndMarkDirty self true with
    | Some tf -> tf.FlowDirection <- dir; S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private tfSetIncrementalTabStop (self: int64) (tabStop: float32) : int =
    match getFormatAndMarkDirty self true with
    | Some tf -> tf.IncrementalTabStop <- float tabStop; S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private tfSetTrimming (_self: int64) (_pTrim: int64) (_pSign: int64) : int = S_OK

[<NativeCallable>]
let private tfSetLineSpacing (self: int64) (method': int) (spacing: float32) (baseline: float32) : int =
    match getFormatAndMarkDirty self true with
    | Some tf ->
        tf.LineSpacingMethod <- method'
        tf.LineSpacing <- float spacing
        tf.Baseline <- float baseline
        S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private tfGetTextAlignment (self: int64) : int =
    match getFormatAndMarkDirty self false with Some tf -> tf.TextAlignment | None -> 0

[<NativeCallable>]
let private tfGetParagraphAlignment (self: int64) : int =
    match getFormatAndMarkDirty self false with Some tf -> tf.ParagraphAlignment | None -> 0

[<NativeCallable>]
let private tfGetWordWrapping (self: int64) : int =
    match getFormatAndMarkDirty self false with Some tf -> tf.WordWrapping | None -> 0

[<NativeCallable>]
let private tfGetReadingDirection (self: int64) : int =
    match getFormatAndMarkDirty self false with Some tf -> tf.ReadingDirection | None -> 0

[<NativeCallable>]
let private tfGetFlowDirection (self: int64) : int =
    match getFormatAndMarkDirty self false with Some tf -> tf.FlowDirection | None -> 0

[<NativeCallable>]
let private tfGetIncrementalTabStop (self: int64) : float32 =
    match getFormatAndMarkDirty self false with Some tf -> float32 tf.IncrementalTabStop | None -> 0.0f

[<NativeCallable>]
let private tfGetTrimming (_self: int64) (pTrim: int64) (ppSign: int64) : int =
    if pTrim <> 0L then zeroMem pTrim 12L
    if ppSign <> 0L then write64 ppSign 0L
    S_OK

[<NativeCallable>]
let private tfGetLineSpacing (self: int64) (pMethod: int64) (pSpacing: int64) (pBaseline: int64) : int =
    match getFormatAndMarkDirty self false with
    | Some tf ->
        if pMethod <> 0L then write32 pMethod tf.LineSpacingMethod
        if pSpacing <> 0L then writeF32 pSpacing tf.LineSpacing
        if pBaseline <> 0L then writeF32 pBaseline tf.Baseline
        S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private tfGetFontCollection (_self: int64) (ppCol: int64) : int =
    if ppCol = 0L then E_POINTER
    else
        let p = allocDwObject vtblCollection KindCollection ObjCollection
        if p = 0L then E_OUTOFMEMORY else write64 ppCol p; S_OK

[<NativeCallable>]
let private tfGetFontFamilyNameLength (self: int64) : uint32 =
    match getFormatAndMarkDirty self false with Some tf -> uint32 tf.FamilyName.Length | None -> 0u

[<NativeCallable>]
let private tfGetFontFamilyName (self: int64) (buf: int64) (size: uint32) : int =
    if buf = 0L || size = 0u then E_INVALIDARG
    else
        match getFormatAndMarkDirty self false with
        | Some tf -> let _ = writeWideString buf (int size) tf.FamilyName in S_OK
        | None -> E_INVALIDARG

[<NativeCallable>]
let private tfGetFontWeight (self: int64) : int =
    match getFormatAndMarkDirty self false with Some tf -> tf.Weight | None -> DWRITE_FONT_WEIGHT_NORMAL

[<NativeCallable>]
let private tfGetFontStyle (self: int64) : int =
    match getFormatAndMarkDirty self false with Some tf -> tf.Style | None -> DWRITE_FONT_STYLE_NORMAL

[<NativeCallable>]
let private tfGetFontStretch (self: int64) : int =
    match getFormatAndMarkDirty self false with Some tf -> tf.Stretch | None -> DWRITE_FONT_STRETCH_NORMAL

[<NativeCallable>]
let private tfGetFontSize (self: int64) : float32 =
    match getFormatAndMarkDirty self false with Some tf -> float32 tf.FontSize | None -> 0.0f

[<NativeCallable>]
let private tfGetLocaleNameLength (self: int64) : uint32 =
    match getFormatAndMarkDirty self false with Some tf -> uint32 tf.LocaleName.Length | None -> 0u

[<NativeCallable>]
let private tfGetLocaleName (self: int64) (buf: int64) (size: uint32) : int =
    if buf = 0L || size = 0u then E_INVALIDARG
    else
        match getFormatAndMarkDirty self false with
        | Some tf -> let _ = writeWideString buf (int size) tf.LocaleName in S_OK
        | None -> E_INVALIDARG

// ---- IDWriteTextLayout (slots 28..66) ---------------------------------------

let private tryGetLayout (self: int64) : TextLayoutState option =
    match tryGetDwSlot self with
    | Some { Obj = ObjTextLayout tl } -> Some tl
    | _ -> None

let private unpackTextRange (packed: int64) : int * int =
    let s, l = unpackU32Pair packed
    (int s, int l)

[<NativeCallable>]
let private tlSetMaxWidth (self: int64) (maxWidth: float32) : int =
    match tryGetLayout self with
    | Some tl -> tl.MaxWidth <- float maxWidth; tl.Dirty <- true; S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private tlSetMaxHeight (self: int64) (maxHeight: float32) : int =
    match tryGetLayout self with
    | Some tl -> tl.MaxHeight <- float maxHeight; tl.Dirty <- true; S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private tlSetFontWeight (self: int64) (weight: int) (rangePacked: int64) : int =
    match tryGetLayout self with
    | Some tl ->
        let st, ln = unpackTextRange rangePacked
        tl.RangeFormats.Add({ Start = st; Length = ln; FontSize = None; Weight = Some weight; Style = None; Underline = None; Strikethrough = None; DrawingEffectPtr = 0L })
        tl.Dirty <- true
        S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private tlSetFontStyle (self: int64) (style: int) (rangePacked: int64) : int =
    match tryGetLayout self with
    | Some tl ->
        let st, ln = unpackTextRange rangePacked
        tl.RangeFormats.Add({ Start = st; Length = ln; FontSize = None; Weight = None; Style = Some style; Underline = None; Strikethrough = None; DrawingEffectPtr = 0L })
        tl.Dirty <- true
        S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private tlSetFontSize (self: int64) (size: float32) (rangePacked: int64) : int =
    match tryGetLayout self with
    | Some tl ->
        let st, ln = unpackTextRange rangePacked
        tl.RangeFormats.Add({ Start = st; Length = ln; FontSize = Some (float size); Weight = None; Style = None; Underline = None; Strikethrough = None; DrawingEffectPtr = 0L })
        tl.Dirty <- true
        S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private tlSetUnderline (self: int64) (hasUnderline: int) (rangePacked: int64) : int =
    match tryGetLayout self with
    | Some tl ->
        let st, ln = unpackTextRange rangePacked
        tl.RangeFormats.Add({ Start = st; Length = ln; FontSize = None; Weight = None; Style = None; Underline = Some (hasUnderline <> 0); Strikethrough = None; DrawingEffectPtr = 0L })
        S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private tlSetStrikethrough (self: int64) (hasStrike: int) (rangePacked: int64) : int =
    match tryGetLayout self with
    | Some tl ->
        let st, ln = unpackTextRange rangePacked
        tl.RangeFormats.Add({ Start = st; Length = ln; FontSize = None; Weight = None; Style = None; Underline = None; Strikethrough = Some (hasStrike <> 0); DrawingEffectPtr = 0L })
        S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private tlSetDrawingEffect (self: int64) (effectPtr: int64) (rangePacked: int64) : int =
    match tryGetLayout self with
    | Some tl ->
        let st, ln = unpackTextRange rangePacked
        tl.RangeFormats.Add({ Start = st; Length = ln; FontSize = None; Weight = None; Style = None; Underline = None; Strikethrough = None; DrawingEffectPtr = effectPtr })
        S_OK
    | None -> E_INVALIDARG

[<NativeCallable>]
let private tlSetRangeNoop (_self: int64) (_arg: int64) (_rangePacked: int64) : int = S_OK

[<NativeCallable>]
let private tlGetMaxWidth (self: int64) : float32 =
    match tryGetLayout self with Some tl -> float32 tl.MaxWidth | None -> 0.0f

[<NativeCallable>]
let private tlGetMaxHeight (self: int64) : float32 =
    match tryGetLayout self with Some tl -> float32 tl.MaxHeight | None -> 0.0f

[<NativeCallable>]
let private tlGetUnderline (self: int64) (pos: uint32) (pHas: int64) (pRange: int64) : int =
    if pHas = 0L then E_POINTER
    else
        match tryGetLayout self with
        | Some tl ->
            write32 pHas (if hasUnderlineAt tl (int pos) then 1 else 0)
            if pRange <> 0L then write32 pRange (int pos); write32 (pRange + 4L) 1
            S_OK
        | None -> E_INVALIDARG

[<NativeCallable>]
let private tlGetStrikethrough (self: int64) (pos: uint32) (pHas: int64) (pRange: int64) : int =
    if pHas = 0L then E_POINTER
    else
        match tryGetLayout self with
        | Some tl ->
            write32 pHas (if hasStrikethroughAt tl (int pos) then 1 else 0)
            if pRange <> 0L then write32 pRange (int pos); write32 (pRange + 4L) 1
            S_OK
        | None -> E_INVALIDARG

[<NativeCallable>]
let private tlGetLineMetrics (self: int64) (pMetrics: int64) (maxCount: uint32) (pActual: int64) : int =
    if pActual = 0L then E_POINTER
    else
        match tryGetLayout self with
        | None -> E_INVALIDARG
        | Some tl ->
            computeLayout tl
            let count = tl.Lines.Length
            write32 pActual count
            if pMetrics = 0L || int maxCount < count then
                ERROR_INSUFFICIENT_BUFFER_HR
            else
                for i in 0 .. count - 1 do
                    let ln = tl.Lines.[i]
                    let off = pMetrics + int64 i * 24L
                    write32 (off + 0L) ln.Length
                    write32 (off + 4L) ln.TrailingWhitespaceLength
                    write32 (off + 8L) ln.NewlineLength
                    writeF32 (off + 12L) ln.Height
                    writeF32 (off + 16L) ln.Baseline
                    write32 (off + 20L) 0 // isTrimmed
                S_OK

[<NativeCallable>]
let private tlGetMetrics (self: int64) (pMetrics: int64) : int =
    if pMetrics = 0L then E_POINTER
    else
        match tryGetLayout self with
        | None -> E_INVALIDARG
        | Some tl ->
            computeLayout tl
            writeF32 (pMetrics + 0L) tl.MetricsLeft
            writeF32 (pMetrics + 4L) tl.MetricsTop
            writeF32 (pMetrics + 8L) tl.MetricsWidth
            writeF32 (pMetrics + 12L) tl.MetricsWidthWithTrailing
            writeF32 (pMetrics + 16L) tl.MetricsHeight
            writeF32 (pMetrics + 20L) tl.MaxWidth
            writeF32 (pMetrics + 24L) tl.MaxHeight
            write32 (pMetrics + 28L) 1 // maxBidiReorderingDepth
            write32 (pMetrics + 32L) tl.Lines.Length
            S_OK

[<NativeCallable>]
let private tlGetOverhangMetrics (_self: int64) (pOverhang: int64) : int =
    if pOverhang = 0L then E_POINTER
    else
        writeF32 (pOverhang + 0L) 0.0
        writeF32 (pOverhang + 4L) 0.0
        writeF32 (pOverhang + 8L) 0.0
        writeF32 (pOverhang + 12L) 0.0
        S_OK

[<NativeCallable>]
let private tlGetClusterMetrics (self: int64) (pMetrics: int64) (maxCount: uint32) (pActual: int64) : int =
    if pActual = 0L then E_POINTER
    else
        match tryGetLayout self with
        | None -> E_INVALIDARG
        | Some tl ->
            computeLayout tl
            let mutable total = 0
            for ln in tl.Lines do total <- total + ln.Clusters.Length
            write32 pActual total
            if pMetrics = 0L || int maxCount < total then
                ERROR_INSUFFICIENT_BUFFER_HR
            else
                let mutable idx = 0
                for ln in tl.Lines do
                    for cl in ln.Clusters do
                        let off = pMetrics + int64 idx * 8L
                        writeF32 (off + 0L) cl.Advance
                        write16 (off + 4L) 1 // length
                        let flags =
                            (if cl.IsWhitespace then 0x03 else 0)
                            ||| (if cl.IsNewline then 0x04 else 0)
                        write16 (off + 6L) flags
                        idx <- idx + 1
                S_OK

[<NativeCallable>]
let private tlDetermineMinWidth (self: int64) (pMinWidth: int64) : int =
    if pMinWidth = 0L then E_POINTER
    else
        match tryGetLayout self with
        | None -> E_INVALIDARG
        | Some tl ->
            computeLayout tl
            let mutable maxWord = 0.0
            let mutable curWord = 0.0
            for ln in tl.Lines do
                for cl in ln.Clusters do
                    if cl.IsWhitespace || cl.IsNewline then
                        if curWord > maxWord then maxWord <- curWord
                        curWord <- 0.0
                    else
                        curWord <- curWord + cl.Advance
                if curWord > maxWord then maxWord <- curWord
                curWord <- 0.0
            writeF32 pMinWidth maxWord
            S_OK

let private writeHitTestMetrics (dst: int64) (textPos: int) (len: int)
                                (left: float) (top: float) (width: float) (height: float) (isText: bool) : unit =
    if dst <> 0L then
        write32 (dst + 0L) textPos
        write32 (dst + 4L) len
        writeF32 (dst + 8L) left
        writeF32 (dst + 12L) top
        writeF32 (dst + 16L) width
        writeF32 (dst + 20L) height
        write32 (dst + 24L) 0 // bidiLevel
        write32 (dst + 28L) (if isText then 1 else 0)
        write32 (dst + 32L) 0 // isTrimmed

[<NativeCallable>]
let private tlHitTestPoint (self: int64) (pointX: float32) (pointY: float32)
                           (pTrailing: int64) (pInside: int64) (pMetrics: int64) : int =
    if pTrailing = 0L || pInside = 0L || pMetrics = 0L then E_POINTER
    else
        match tryGetLayout self with
        | None -> E_INVALIDARG
        | Some tl ->
            computeLayout tl
            let px = float pointX
            let py = float pointY
            if tl.Lines.Length = 0 then
                write32 pTrailing 0
                write32 pInside 0
                writeHitTestMetrics pMetrics 0 0 0.0 0.0 0.0 0.0 false
                S_OK
            else
                // Find target line vertically
                let mutable lineIdx = 0
                let mutable insideY = false
                if py < tl.Lines.[0].Top then
                    lineIdx <- 0
                    insideY <- false
                elif py >= tl.Lines.[tl.Lines.Length - 1].Top + tl.Lines.[tl.Lines.Length - 1].Height then
                    lineIdx <- tl.Lines.Length - 1
                    insideY <- false
                else
                    insideY <- true
                    for i in 0 .. tl.Lines.Length - 1 do
                        let ln = tl.Lines.[i]
                        if py >= ln.Top && py < ln.Top + ln.Height then
                            lineIdx <- i
                let ln = tl.Lines.[lineIdx]
                if ln.Clusters.Length = 0 then
                    write32 pTrailing 0
                    write32 pInside 0
                    writeHitTestMetrics pMetrics ln.StartChar 0 ln.Left ln.Top 0.0 ln.Height false
                    S_OK
                else
                    let relX = px - ln.Left
                    if relX < 0.0 then
                        let cl = ln.Clusters.[0]
                        write32 pTrailing 0
                        write32 pInside 0
                        writeHitTestMetrics pMetrics cl.CharIndex 1 (ln.Left + cl.X) ln.Top cl.Advance ln.Height true
                        S_OK
                    else
                        let mutable hitIdx = -1
                        for i in 0 .. ln.Clusters.Length - 1 do
                            let cl = ln.Clusters.[i]
                            if hitIdx < 0 && relX < cl.X + cl.Advance then
                                hitIdx <- i
                        if hitIdx >= 0 then
                            let cl = ln.Clusters.[hitIdx]
                            let isTrailing = (relX - cl.X) >= (cl.Advance * 0.5)
                            write32 pTrailing (if isTrailing then 1 else 0)
                            write32 pInside (if insideY then 1 else 0)
                            writeHitTestMetrics pMetrics cl.CharIndex 1 (ln.Left + cl.X) ln.Top cl.Advance ln.Height true
                            S_OK
                        else
                            let cl = ln.Clusters.[ln.Clusters.Length - 1]
                            write32 pTrailing 1
                            write32 pInside 0
                            writeHitTestMetrics pMetrics cl.CharIndex 1 (ln.Left + cl.X) ln.Top cl.Advance ln.Height true
                            S_OK

[<NativeCallable>]
let private tlHitTestTextPosition (self: int64) (textPos: uint32) (isTrailing: int)
                                  (pPointX: int64) (pPointY: int64) (pMetrics: int64) : int =
    if pPointX = 0L || pPointY = 0L || pMetrics = 0L then E_POINTER
    else
        match tryGetLayout self with
        | None -> E_INVALIDARG
        | Some tl ->
            computeLayout tl
            let pos = int textPos
            let mutable found = false
            let mutable outX = tl.MetricsLeft
            let mutable outY = tl.MetricsTop
            for li in 0 .. tl.Lines.Length - 1 do
                if not found then
                    let ln = tl.Lines.[li]
                    for ci in 0 .. ln.Clusters.Length - 1 do
                        let cl = ln.Clusters.[ci]
                        if not found && cl.CharIndex = pos then
                            found <- true
                            let cx = ln.Left + cl.X
                            outX <- if isTrailing <> 0 then cx + cl.Advance else cx
                            outY <- ln.Top
                            writeF32 pPointX outX
                            writeF32 pPointY outY
                            writeHitTestMetrics pMetrics cl.CharIndex 1 cx ln.Top cl.Advance ln.Height true
            if not found then
                let ln = tl.Lines.[tl.Lines.Length - 1]
                let endX = ln.Left + ln.WidthIncludingTrailingWhitespace
                writeF32 pPointX endX
                writeF32 pPointY ln.Top
                writeHitTestMetrics pMetrics tl.Text.Length 0 endX ln.Top 0.0 ln.Height false
            S_OK

[<NativeCallable>]
let private tlHitTestTextRange (self: int64) (textPos: uint32) (textLen: uint32)
                               (originX: float32) (originY: float32)
                               (pMetrics: int64) (maxCount: uint32) (pActual: int64) : int =
    if pActual = 0L then E_POINTER
    else
        match tryGetLayout self with
        | None -> E_INVALIDARG
        | Some tl ->
            computeLayout tl
            let rStart = int textPos
            let rEnd = rStart + int textLen
            let hits = ResizeArray<int * int * float * float * float * float>()
            for ln in tl.Lines do
                let mutable firstIdx = -1
                let mutable lastIdx = -1
                for ci in 0 .. ln.Clusters.Length - 1 do
                    let cp = ln.Clusters.[ci].CharIndex
                    if cp >= rStart && cp < rEnd then
                        if firstIdx < 0 then firstIdx <- ci
                        lastIdx <- ci
                if firstIdx >= 0 then
                    let c0 = ln.Clusters.[firstIdx]
                    let c1 = ln.Clusters.[lastIdx]
                    let left = float originX + ln.Left + c0.X
                    let width = (c1.X + c1.Advance) - c0.X
                    let top = float originY + ln.Top
                    hits.Add((c0.CharIndex, lastIdx - firstIdx + 1, left, top, width, ln.Height))
            write32 pActual hits.Count
            if pMetrics = 0L || int maxCount < hits.Count then
                ERROR_INSUFFICIENT_BUFFER_HR
            else
                for i in 0 .. hits.Count - 1 do
                    let tp, ln, l, t, w, h = hits.[i]
                    writeHitTestMetrics (pMetrics + int64 i * 36L) tp ln l t w h true
                S_OK

// ---- IDWriteFactory (24 slots) ----------------------------------------------

[<NativeCallable>]
let private facGetSystemFontCollection (_self: int64) (ppCol: int64) (_checkUpdates: int) : int =
    if ppCol = 0L then E_POINTER
    else
        ensureBuiltinFont ()
        let p = allocDwObject vtblCollection KindCollection ObjCollection
        if p = 0L then E_OUTOFMEMORY else write64 ppCol p; S_OK

[<NativeCallable>]
let private facCreateFontFileReference (_self: int64) (pathPtr: int64) (_pWriteTime: int64) (ppFile: int64) : int =
    if ppFile = 0L then E_POINTER
    else
        write64 ppFile 0L
        if pathPtr = 0L then E_INVALIDARG
        else
            match readNativeFileBytes pathPtr with
            | None -> DWRITE_E_FILENOTFOUND
            | Some bytes ->
                let path = readWideString pathPtr 512
                let fid = registerFontFileEntry path bytes
                let p = allocDwObject vtblFontFile KindFontFile (ObjFontFile (fid, path, bytes))
                if p = 0L then E_OUTOFMEMORY else write64 ppFile p; S_OK

[<NativeCallable>]
let private facCreateCustomFontFileReference (_self: int64) (refKey: int64) (keySize: uint32)
                                             (loaderPtr: int64) (ppFile: int64) : int =
    if ppFile = 0L then E_POINTER
    else
        write64 ppFile 0L
        if loaderPtr = 0L then E_INVALIDARG
        else
            let scratch = allocNativePages 4096L
            if scratch = 0L then E_OUTOFMEMORY
            else
                // Call loader->CreateStreamFromKey(loader, refKey, keySize, &stream) (vtbl slot 3)
                let loaderVtbl = read64 loaderPtr
                let createStreamFn = if loaderVtbl <> 0L then read64 (loaderVtbl + 24L) else 0L
                let streamOut = scratch + 0L
                write64 streamOut 0L
                let hr1 = if createStreamFn <> 0L then int (dwCallRaw4 createStreamFn loaderPtr refKey (int64 keySize) streamOut) else E_FAIL
                let streamPtr = read64 streamOut
                if hr1 < 0 || streamPtr = 0L then
                    freeNativePages scratch
                    if hr1 < 0 then hr1 else DWRITE_E_FILEACCESS
                else
                    let strmVtbl = read64 streamPtr
                    let releaseFn = read64 (strmVtbl + 16L)
                    let readFragFn = read64 (strmVtbl + 24L)
                    let relFragFn = read64 (strmVtbl + 32L)
                    let getSizeFn = read64 (strmVtbl + 40L)
                    let sizeOut = scratch + 16L
                    write64 sizeOut 0L
                    let hr2 = int (dwCallRaw2 getSizeFn streamPtr sizeOut)
                    let fSize = read64 sizeOut
                    if hr2 < 0 || fSize <= 12L || fSize > 33554432L then
                        let _ = dwCallRaw1 releaseFn streamPtr
                        freeNativePages scratch
                        DWRITE_E_FILEACCESS
                    else
                        let fragStartOut = scratch + 24L
                        let fragCtxOut = scratch + 32L
                        write64 fragStartOut 0L
                        write64 fragCtxOut 0L
                        let hr3 = int (dwCallRaw5 readFragFn streamPtr fragStartOut 0L fSize fragCtxOut)
                        let fragPtr = read64 fragStartOut
                        let fragCtx = read64 fragCtxOut
                        if hr3 < 0 || fragPtr = 0L then
                            let _ = dwCallRaw1 releaseFn streamPtr
                            freeNativePages scratch
                            DWRITE_E_FILEACCESS
                        else
                            let bytes = Array.zeroCreate<byte> (int fSize)
                            for i in 0 .. int fSize - 1 do
                                bytes.[i] <- byte (readU8 (fragPtr + int64 i))
                            let _ = dwCallRaw2 relFragFn streamPtr fragCtx
                            let _ = dwCallRaw1 releaseFn streamPtr
                            freeNativePages scratch
                            let fid = registerFontFileEntry "custom" bytes
                            let p = allocDwObject vtblFontFile KindFontFile (ObjFontFile (fid, "custom", bytes))
                            if p = 0L then E_OUTOFMEMORY else write64 ppFile p; S_OK

[<NativeCallable>]
let private facRegisterFontFileLoader (_self: int64) (_loader: int64) : int = S_OK

[<NativeCallable>]
let private facUnregisterFontFileLoader (_self: int64) (_loader: int64) : int = S_OK

[<NativeCallable>]
let private facCreateRenderingParams (_self: int64) (ppParams: int64) : int =
    if ppParams = 0L then E_POINTER
    else
        let st : RenderingParamsState =
            { Gamma = 2.2; EnhancedContrast = 0.5; ClearTypeLevel = 0.5
              PixelGeometry = DWRITE_PIXEL_GEOMETRY_RGB; RenderingMode = DWRITE_RENDERING_MODE_NATURAL_SYMMETRIC }
        let p = allocDwObject vtblRenderingParams KindRenderingParams (ObjRenderingParams st)
        if p = 0L then E_OUTOFMEMORY else write64 ppParams p; S_OK

[<NativeCallable>]
let private facCreateMonitorRenderingParams (self: int64) (_hMonitor: int64) (ppParams: int64) : int =
    facCreateRenderingParams self ppParams

[<NativeCallable>]
let private facCreateCustomRenderingParams (_self: int64) (gamma: float32) (contrast: float32) (clearType: float32)
                                           (pixelGeom: int) (rendMode: int) (ppParams: int64) : int =
    if ppParams = 0L then E_POINTER
    else
        let st : RenderingParamsState =
            { Gamma = if float gamma > 0.0 then float gamma else 2.2
              EnhancedContrast = float contrast
              ClearTypeLevel = float clearType
              PixelGeometry = pixelGeom
              RenderingMode = rendMode }
        let p = allocDwObject vtblRenderingParams KindRenderingParams (ObjRenderingParams st)
        if p = 0L then E_OUTOFMEMORY else write64 ppParams p; S_OK

[<NativeCallable>]
let private facCreateFontFace (_self: int64) (_faceType: int) (numFiles: uint32) (ppFiles: int64)
                              (_faceIndex: uint32) (_sims: int) (ppFace: int64) : int =
    if ppFace = 0L then E_POINTER
    else
        write64 ppFace 0L
        if numFiles = 0u || ppFiles = 0L then E_INVALIDARG
        else
            let filePtr = read64 ppFiles
            match tryGetDwSlot filePtr with
            | Some { Obj = ObjFontFile (_, _, bytes) } ->
                match parseOpenTypeFont bytes with
                | Error _ -> DWRITE_E_NOFONT
                | Ok face ->
                    let p = allocDwObject vtblFontFace KindFontFace (ObjFontFace face)
                    if p = 0L then E_OUTOFMEMORY else write64 ppFace p; S_OK
            | _ -> E_INVALIDARG

[<NativeCallable>]
let private facCreateTextFormat (_self: int64) (familyPtr: int64) (collectionPtr: int64)
                                (weight: int) (style: int) (stretch: int) (fontSize: float32)
                                (localePtr: int64) (ppFormat: int64) : int =
    if ppFormat = 0L then E_POINTER
    else
        write64 ppFormat 0L
        if float fontSize <= 0.0 then E_INVALIDARG
        else
            let family = if familyPtr <> 0L then readWideString familyPtr 256 else "RBT Sans"
            let locale = if localePtr <> 0L then readWideString localePtr 128 else "en-us"
            let tf : TextFormatState =
                { FamilyName = family
                  LocaleName = locale
                  Weight = if weight > 0 then weight else DWRITE_FONT_WEIGHT_NORMAL
                  Style = style
                  Stretch = if stretch > 0 then stretch else DWRITE_FONT_STRETCH_NORMAL
                  FontSize = float fontSize
                  TextAlignment = DWRITE_TEXT_ALIGNMENT_LEADING
                  ParagraphAlignment = DWRITE_PARAGRAPH_ALIGNMENT_NEAR
                  WordWrapping = DWRITE_WORD_WRAPPING_WRAP
                  ReadingDirection = 0
                  FlowDirection = 0
                  IncrementalTabStop = float fontSize * 4.0
                  LineSpacingMethod = 0
                  LineSpacing = 0.0
                  Baseline = 0.0
                  FontCollectionPtr = collectionPtr }
            let p = allocDwObject vtblTextFormat KindTextFormat (ObjTextFormat tf)
            if p = 0L then E_OUTOFMEMORY else write64 ppFormat p; S_OK

let private cloneTextFormat (src: TextFormatState) : TextFormatState =
    { FamilyName = src.FamilyName
      LocaleName = src.LocaleName
      Weight = src.Weight
      Style = src.Style
      Stretch = src.Stretch
      FontSize = src.FontSize
      TextAlignment = src.TextAlignment
      ParagraphAlignment = src.ParagraphAlignment
      WordWrapping = src.WordWrapping
      ReadingDirection = src.ReadingDirection
      FlowDirection = src.FlowDirection
      IncrementalTabStop = src.IncrementalTabStop
      LineSpacingMethod = src.LineSpacingMethod
      LineSpacing = src.LineSpacing
      Baseline = src.Baseline
      FontCollectionPtr = src.FontCollectionPtr }

let createManagedTextLayout (text: string) (fmt: TextFormatState) (maxWidth: float) (maxHeight: float) : TextLayoutState =
    let tl : TextLayoutState =
        { Text = text
          Format = cloneTextFormat fmt
          MaxWidth = maxWidth
          MaxHeight = maxHeight
          RangeFormats = ResizeArray<RangeFormatting>()
          Dirty = true
          Lines = [||]
          MetricsLeft = 0.0
          MetricsTop = 0.0
          MetricsWidth = 0.0
          MetricsWidthWithTrailing = 0.0
          MetricsHeight = 0.0 }
    computeLayout tl
    tl

[<NativeCallable>]
let private facCreateTextLayout (_self: int64) (strPtr: int64) (strLen: uint32) (formatPtr: int64)
                                (maxWidth: float32) (maxHeight: float32) (ppLayout: int64) : int =
    if ppLayout = 0L then E_POINTER
    else
        write64 ppLayout 0L
        if formatPtr = 0L then E_INVALIDARG
        else
            match tryGetManagedTextFormat formatPtr with
            | None -> E_INVALIDARG
            | Some tf ->
                let text = readWideStringLen strPtr (int strLen)
                let tl = createManagedTextLayout text tf (float maxWidth) (float maxHeight)
                let p = allocDwObject vtblTextLayout KindTextLayout (ObjTextLayout tl)
                if p = 0L then E_OUTOFMEMORY else write64 ppLayout p; S_OK

[<NativeCallable>]
let private facCreateGdiCompatibleTextLayout (self: int64) (strPtr: int64) (strLen: uint32) (formatPtr: int64)
                                             (layoutWidth: float32) (layoutHeight: float32)
                                             (_pixelsPerDip: float32) (_transform: int64) (_useGdiNatural: int)
                                             (ppLayout: int64) : int =
    facCreateTextLayout self strPtr strLen formatPtr layoutWidth layoutHeight ppLayout

[<NativeCallable>]
let private facCreateGlyphRunAnalysis (_self: int64) (pGlyphRun: int64) (pixelsPerDip: float32) (pTransform: int64)
                                      (renderingMode: int) (_measuringMode: int)
                                      (baselineOriginX: float32) (baselineOriginY: float32)
                                      (ppAnalysis: int64) : int =
    if ppAnalysis = 0L then E_POINTER
    else
        write64 ppAnalysis 0L
        if pGlyphRun = 0L then E_INVALIDARG
        else
            let facePtr = read64 (pGlyphRun + 0L)
            let emSize = readF32 (pGlyphRun + 8L)
            let glyphCount = int (readU32 (pGlyphRun + 12L))
            let pIndices = read64 (pGlyphRun + 16L)
            let pAdvances = read64 (pGlyphRun + 24L)
            let pOffsets = read64 (pGlyphRun + 32L)
            match tryGetDwSlot facePtr with
            | Some { Obj = ObjFontFace face } ->
                let n = max 0 (min 4096 glyphCount)
                let gids =
                    if n = 0 || pIndices = 0L then [||]
                    else Array.init n (fun i -> readU16 (pIndices + int64 i * 2L))
                let advs =
                    if n = 0 || pAdvances = 0L then None
                    else Some (Array.init n (fun i -> readF32 (pAdvances + int64 i * 4L)))
                let offs =
                    if n = 0 || pOffsets = 0L then None
                    else Some (Array.init n (fun i ->
                        (readF32 (pOffsets + int64 i * 8L), readF32 (pOffsets + int64 i * 8L + 4L))))
                let m11, m12, m21, m22, dx, dy =
                    if pTransform <> 0L then
                        (readF32 (pTransform + 0L), readF32 (pTransform + 4L),
                         readF32 (pTransform + 8L), readF32 (pTransform + 12L),
                         readF32 (pTransform + 16L), readF32 (pTransform + 20L))
                    else (1.0, 0.0, 0.0, 1.0, 0.0, 0.0)
                let st =
                    rasterizeGlyphRunState face emSize gids advs offs (float pixelsPerDip)
                                           m11 m12 m21 m22 dx dy
                                           (float baselineOriginX) (float baselineOriginY) renderingMode
                glyphRunAnalysisCount <- glyphRunAnalysisCount + 1L
                let p = allocDwObject vtblGlyphRunAnalysis KindGlyphRunAnalysis (ObjGlyphRunAnalysis st)
                if p = 0L then E_OUTOFMEMORY
                else
                    write64 ppAnalysis p
                    S_OK
            | _ -> E_INVALIDARG

[<NativeCallable>]
let private facRegisterFontCollectionLoader (_self: int64) (_loader: int64) : int = S_OK

[<NativeCallable>]
let private facUnregisterFontCollectionLoader (_self: int64) (_loader: int64) : int = S_OK

[<NativeCallable>]
let private facCreateCustomFontCollection (self: int64) (loaderPtr: int64) (keyPtr: int64) (keySize: uint32) (ppCol: int64) : int =
    if ppCol = 0L then E_POINTER
    else
        write64 ppCol 0L
        if loaderPtr = 0L then E_INVALIDARG
        else
            let scratch = allocNativePages 4096L
            if scratch = 0L then E_OUTOFMEMORY
            else
                let loaderVtbl = read64 loaderPtr
                let createEnumFn = if loaderVtbl <> 0L then read64 (loaderVtbl + 24L) else 0L
                let enumOut = scratch + 0L
                write64 enumOut 0L
                let hr1 = if createEnumFn <> 0L then int (dwCallRaw5 createEnumFn loaderPtr self keyPtr (int64 keySize) enumOut) else E_FAIL
                let enumPtr = read64 enumOut
                if hr1 < 0 || enumPtr = 0L then
                    freeNativePages scratch
                    if hr1 < 0 then hr1 else E_FAIL
                else
                    let eVtbl = read64 enumPtr
                    let relEnumFn = read64 (eVtbl + 16L)
                    let moveNextFn = read64 (eVtbl + 24L)
                    let getCurFn = read64 (eVtbl + 32L)
                    let hasOut = scratch + 16L
                    let fileOut = scratch + 24L
                    let customFams = ResizeArray<FontFamilyEntry>()
                    let mutable keepGoing = true
                    let mutable guard = 0
                    while keepGoing && guard < 256 do
                        guard <- guard + 1
                        write32 hasOut 0
                        let hrM = int (dwCallRaw2 moveNextFn enumPtr hasOut)
                        if hrM < 0 || read32 hasOut = 0 then
                            keepGoing <- false
                        else
                            write64 fileOut 0L
                            let hrG = int (dwCallRaw2 getCurFn enumPtr fileOut)
                            let fPtr = read64 fileOut
                            if hrG >= 0 && fPtr <> 0L then
                                match tryGetDwSlot fPtr with
                                | Some { Obj = ObjFontFile (_, fpath, bytes) } ->
                                    match parseOpenTypeFont bytes with
                                    | Ok parsed ->
                                        let face = { parsed with FilePath = fpath }
                                        let mutable fi = -1
                                        for k in 0 .. customFams.Count - 1 do
                                            if fi < 0 && equalsIgnoreCase customFams.[k].FamilyName face.FamilyName then fi <- k
                                        if fi >= 0 then customFams.[fi].Faces.Add(face)
                                        else
                                            let flist = ResizeArray<LoadedFontFace>()
                                            flist.Add(face)
                                            customFams.Add({ FamilyName = face.FamilyName; Faces = flist })
                                    | Error _ -> ()
                                | _ -> ()
                                let fVtbl = read64 fPtr
                                if fVtbl <> 0L then
                                    let _ = dwCallRaw1 (read64 (fVtbl + 16L)) fPtr
                                    ()
                    let _ = dwCallRaw1 relEnumFn enumPtr
                    freeNativePages scratch
                    let obj =
                        if customFams.Count > 0 then ObjCustomCollection (customFams.ToArray())
                        else
                            ensureBuiltinFont ()
                            ObjCollection
                    let p = allocDwObject vtblCollection KindCollection obj
                    if p = 0L then E_OUTOFMEMORY else write64 ppCol p; S_OK

// ---- Lazy Vtable Initialization (100% Pure F# via nativeFunctionPointer) ----

let ensureDWriteVtables () : unit =
    if vtblFactory = 0L then
        let page = allocNativePages 8192L
        if page <> 0L then
            let qi = nativeFnPtr dwQueryInterface
            let ar = nativeFnPtr dwAddRef
            let rl = nativeFnPtr dwRelease
            let stub = nativeFnPtr dwStubNotImpl
            let vstub = nativeFnPtr dwStubVoid

            let mutable cursor = page
            let allocVtbl slots =
                let v = cursor
                cursor <- cursor + int64 slots * 8L
                for i in 0 .. slots - 1 do setVtblSlot v i stub
                setVtblSlot v 0 qi
                setVtblSlot v 1 ar
                setVtblSlot v 2 rl
                v

            // 1. IDWriteFactory (24 slots)
            let vf = allocVtbl 24
            setVtblSlot vf 3 (nativeFnPtr facGetSystemFontCollection)
            setVtblSlot vf 4 (nativeFnPtr facCreateCustomFontCollection)
            setVtblSlot vf 5 (nativeFnPtr facRegisterFontCollectionLoader)
            setVtblSlot vf 6 (nativeFnPtr facUnregisterFontCollectionLoader)
            setVtblSlot vf 7 (nativeFnPtr facCreateFontFileReference)
            setVtblSlot vf 8 (nativeFnPtr facCreateCustomFontFileReference)
            setVtblSlot vf 9 (nativeFnPtr facCreateFontFace)
            setVtblSlot vf 10 (nativeFnPtr facCreateRenderingParams)
            setVtblSlot vf 11 (nativeFnPtr facCreateMonitorRenderingParams)
            setVtblSlot vf 12 (nativeFnPtr facCreateCustomRenderingParams)
            setVtblSlot vf 13 (nativeFnPtr facRegisterFontFileLoader)
            setVtblSlot vf 14 (nativeFnPtr facUnregisterFontFileLoader)
            setVtblSlot vf 15 (nativeFnPtr facCreateTextFormat)
            setVtblSlot vf 18 (nativeFnPtr facCreateTextLayout)
            setVtblSlot vf 19 (nativeFnPtr facCreateGdiCompatibleTextLayout)
            setVtblSlot vf 23 (nativeFnPtr facCreateGlyphRunAnalysis)
            vtblFactory <- vf

            // 2. IDWriteFontCollection (7 slots)
            let vc = allocVtbl 7
            setVtblSlot vc 3 (nativeFnPtr colGetFontFamilyCount)
            setVtblSlot vc 4 (nativeFnPtr colGetFontFamily)
            setVtblSlot vc 5 (nativeFnPtr colFindFamilyName)
            setVtblSlot vc 6 (nativeFnPtr colGetFontFromFontFace)
            vtblCollection <- vc

            // 3. IDWriteFontFamily (9 slots)
            let vfam = allocVtbl 9
            setVtblSlot vfam 3 (nativeFnPtr famGetFontCollection)
            setVtblSlot vfam 4 (nativeFnPtr famGetFontCount)
            setVtblSlot vfam 5 (nativeFnPtr famGetFont)
            setVtblSlot vfam 6 (nativeFnPtr famGetFamilyNames)
            setVtblSlot vfam 7 (nativeFnPtr famGetFirstMatchingFont)
            setVtblSlot vfam 8 (nativeFnPtr famGetMatchingFonts)
            vtblFamily <- vfam

            // 4. IDWriteLocalizedStrings (9 slots)
            let vls = allocVtbl 9
            setVtblSlot vls 3 (nativeFnPtr lsGetCount)
            setVtblSlot vls 4 (nativeFnPtr lsFindLocaleName)
            setVtblSlot vls 5 (nativeFnPtr lsGetLocaleNameLength)
            setVtblSlot vls 6 (nativeFnPtr lsGetLocaleName)
            setVtblSlot vls 7 (nativeFnPtr lsGetStringLength)
            setVtblSlot vls 8 (nativeFnPtr lsGetString)
            vtblLocStrings <- vls

            // 5. IDWriteFont (14 slots)
            let vfn = allocVtbl 14
            setVtblSlot vfn 3 (nativeFnPtr fontGetFontFamily)
            setVtblSlot vfn 4 (nativeFnPtr fontGetWeight)
            setVtblSlot vfn 5 (nativeFnPtr fontGetStretch)
            setVtblSlot vfn 6 (nativeFnPtr fontGetStyle)
            setVtblSlot vfn 7 (nativeFnPtr fontIsSymbolFont)
            setVtblSlot vfn 8 (nativeFnPtr fontGetFaceNames)
            setVtblSlot vfn 9 (nativeFnPtr fontGetInfoStrings)
            setVtblSlot vfn 10 (nativeFnPtr fontGetSimulations)
            setVtblSlot vfn 11 (nativeFnPtr fontGetMetrics)
            setVtblSlot vfn 12 (nativeFnPtr fontHasCharacter)
            setVtblSlot vfn 13 (nativeFnPtr fontCreateFontFace)
            vtblFont <- vfn

            // 6. IDWriteFontFace (18 slots)
            let vff = allocVtbl 18
            setVtblSlot vff 3 (nativeFnPtr ffGetType)
            setVtblSlot vff 4 (nativeFnPtr ffGetFiles)
            setVtblSlot vff 5 (nativeFnPtr ffGetIndex)
            setVtblSlot vff 6 (nativeFnPtr ffGetSimulations)
            setVtblSlot vff 7 (nativeFnPtr ffIsSymbolFont)
            setVtblSlot vff 8 (nativeFnPtr ffGetMetrics)
            setVtblSlot vff 9 (nativeFnPtr ffGetGlyphCount)
            setVtblSlot vff 10 (nativeFnPtr ffGetDesignGlyphMetrics)
            setVtblSlot vff 11 (nativeFnPtr ffGetGlyphIndices)
            setVtblSlot vff 12 (nativeFnPtr ffTryGetFontTable)
            setVtblSlot vff 13 vstub // ReleaseFontTable
            setVtblSlot vff 15 (nativeFnPtr ffGetRecommendedRenderingMode)
            setVtblSlot vff 16 (nativeFnPtr ffGetGdiCompatibleMetrics)
            setVtblSlot vff 17 (nativeFnPtr ffGetGdiCompatibleGlyphMetrics)
            vtblFontFace <- vff

            // 7. IDWriteFontFile (6 slots)
            let vfl = allocVtbl 6
            setVtblSlot vfl 3 (nativeFnPtr flGetReferenceKey)
            setVtblSlot vfl 4 (nativeFnPtr flGetLoader)
            setVtblSlot vfl 5 (nativeFnPtr flAnalyze)
            vtblFontFile <- vfl

            // 7b. IDWriteFontFileLoader / IDWriteLocalFontFileLoader (7 slots)
            let vflLdr = allocVtbl 7
            setVtblSlot vflLdr 3 (nativeFnPtr flLoaderCreateStream)
            setVtblSlot vflLdr 4 (nativeFnPtr flLocalGetFilePathLengthFromKey)
            setVtblSlot vflLdr 5 (nativeFnPtr flLocalGetFilePathFromKey)
            setVtblSlot vflLdr 6 (nativeFnPtr flLocalGetLastWriteTimeFromKey)
            vtblFontFileLoader <- vflLdr

            // 7c. IDWriteFontFileStream (7 slots)
            let vflStrm = allocVtbl 7
            setVtblSlot vflStrm 3 (nativeFnPtr flStreamReadFragment)
            setVtblSlot vflStrm 4 (nativeFnPtr flStreamReleaseFragment)
            setVtblSlot vflStrm 5 (nativeFnPtr flStreamGetFileSize)
            setVtblSlot vflStrm 6 (nativeFnPtr flStreamGetLastWriteTime)
            vtblFontFileStream <- vflStrm

            // 7d. IDWriteRenderingParams (8 slots)
            let vrp = allocVtbl 8
            setVtblSlot vrp 3 (nativeFnPtr rpGetGamma)
            setVtblSlot vrp 4 (nativeFnPtr rpGetEnhancedContrast)
            setVtblSlot vrp 5 (nativeFnPtr rpGetClearTypeLevel)
            setVtblSlot vrp 6 (nativeFnPtr rpGetPixelGeometry)
            setVtblSlot vrp 7 (nativeFnPtr rpGetRenderingMode)
            vtblRenderingParams <- vrp

            // 7e. IDWriteGlyphRunAnalysis (6 slots)
            let vgra = allocVtbl 6
            setVtblSlot vgra 3 (nativeFnPtr graGetAlphaTextureBounds)
            setVtblSlot vgra 4 (nativeFnPtr graCreateAlphaTexture)
            setVtblSlot vgra 5 (nativeFnPtr graGetAlphaBlendParams)
            vtblGlyphRunAnalysis <- vgra

            // Helper to populate IDWriteTextFormat slots 3..27
            let populateTextFormatSlots v =
                setVtblSlot v 3 (nativeFnPtr tfSetTextAlignment)
                setVtblSlot v 4 (nativeFnPtr tfSetParagraphAlignment)
                setVtblSlot v 5 (nativeFnPtr tfSetWordWrapping)
                setVtblSlot v 6 (nativeFnPtr tfSetReadingDirection)
                setVtblSlot v 7 (nativeFnPtr tfSetFlowDirection)
                setVtblSlot v 8 (nativeFnPtr tfSetIncrementalTabStop)
                setVtblSlot v 9 (nativeFnPtr tfSetTrimming)
                setVtblSlot v 10 (nativeFnPtr tfSetLineSpacing)
                setVtblSlot v 11 (nativeFnPtr tfGetTextAlignment)
                setVtblSlot v 12 (nativeFnPtr tfGetParagraphAlignment)
                setVtblSlot v 13 (nativeFnPtr tfGetWordWrapping)
                setVtblSlot v 14 (nativeFnPtr tfGetReadingDirection)
                setVtblSlot v 15 (nativeFnPtr tfGetFlowDirection)
                setVtblSlot v 16 (nativeFnPtr tfGetIncrementalTabStop)
                setVtblSlot v 17 (nativeFnPtr tfGetTrimming)
                setVtblSlot v 18 (nativeFnPtr tfGetLineSpacing)
                setVtblSlot v 19 (nativeFnPtr tfGetFontCollection)
                setVtblSlot v 20 (nativeFnPtr tfGetFontFamilyNameLength)
                setVtblSlot v 21 (nativeFnPtr tfGetFontFamilyName)
                setVtblSlot v 22 (nativeFnPtr tfGetFontWeight)
                setVtblSlot v 23 (nativeFnPtr tfGetFontStyle)
                setVtblSlot v 24 (nativeFnPtr tfGetFontStretch)
                setVtblSlot v 25 (nativeFnPtr tfGetFontSize)
                setVtblSlot v 26 (nativeFnPtr tfGetLocaleNameLength)
                setVtblSlot v 27 (nativeFnPtr tfGetLocaleName)

            // 8. IDWriteTextFormat (28 slots)
            let vtf = allocVtbl 28
            populateTextFormatSlots vtf
            vtblTextFormat <- vtf

            // 9. IDWriteTextLayout (67 slots)
            let vtl = allocVtbl 67
            populateTextFormatSlots vtl
            setVtblSlot vtl 28 (nativeFnPtr tlSetMaxWidth)
            setVtblSlot vtl 29 (nativeFnPtr tlSetMaxHeight)
            setVtblSlot vtl 30 (nativeFnPtr tlSetRangeNoop) // SetFontCollection
            setVtblSlot vtl 31 (nativeFnPtr tlSetRangeNoop) // SetFontFamilyName
            setVtblSlot vtl 32 (nativeFnPtr tlSetFontWeight)
            setVtblSlot vtl 33 (nativeFnPtr tlSetFontStyle)
            setVtblSlot vtl 34 (nativeFnPtr tlSetRangeNoop) // SetFontStretch
            setVtblSlot vtl 35 (nativeFnPtr tlSetFontSize)
            setVtblSlot vtl 36 (nativeFnPtr tlSetUnderline)
            setVtblSlot vtl 37 (nativeFnPtr tlSetStrikethrough)
            setVtblSlot vtl 38 (nativeFnPtr tlSetDrawingEffect)
            setVtblSlot vtl 39 (nativeFnPtr tlSetRangeNoop) // SetInlineObject
            setVtblSlot vtl 40 (nativeFnPtr tlSetRangeNoop) // SetTypography
            setVtblSlot vtl 41 (nativeFnPtr tlSetRangeNoop) // SetLocaleName
            setVtblSlot vtl 42 (nativeFnPtr tlGetMaxWidth)
            setVtblSlot vtl 43 (nativeFnPtr tlGetMaxHeight)
            setVtblSlot vtl 51 (nativeFnPtr tlGetUnderline)
            setVtblSlot vtl 52 (nativeFnPtr tlGetStrikethrough)
            setVtblSlot vtl 59 (nativeFnPtr tlGetLineMetrics)
            setVtblSlot vtl 60 (nativeFnPtr tlGetMetrics)
            setVtblSlot vtl 61 (nativeFnPtr tlGetOverhangMetrics)
            setVtblSlot vtl 62 (nativeFnPtr tlGetClusterMetrics)
            setVtblSlot vtl 63 (nativeFnPtr tlDetermineMinWidth)
            setVtblSlot vtl 64 (nativeFnPtr tlHitTestPoint)
            setVtblSlot vtl 65 (nativeFnPtr tlHitTestTextPosition)
            setVtblSlot vtl 66 (nativeFnPtr tlHitTestTextRange)
            vtblTextLayout <- vtl

// ---- Public DLL Export: DWriteCreateFactory (dwrite.dll -> rbt_nt.dll) ------

let dwriteCreateFactoryImpl (factoryType: int) (riid: int64) (ppFactory: int64) : int =
    if ppFactory = 0L then E_POINTER
    else
        write64 ppFactory 0L
        if factoryType <> 0 && factoryType <> 1 then E_INVALIDARG
        elif riid <> 0L && not (guidEquals riid IID_IDWriteFactory || guidEquals riid IID_IUnknown) then E_NOINTERFACE
        else
            ensureDWriteVtables ()
            ensureBuiltinFont ()
            let p = allocDwObject vtblFactory KindFactory ObjFactory
            if p = 0L then E_OUTOFMEMORY
            else write64 ppFactory p; S_OK

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_DWriteCreateFactory")>]
#endif
let DWriteCreateFactory (factoryType: int) (riid: int64) (ppFactory: int64) : int =
    dwriteCreateFactoryImpl factoryType riid ppFactory

/// Private test/runtime helper: register a TrueType/OpenType font buffer directly into the system collection.
#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtDWriteRegisterFontMemory")>]
#endif
let RbtDWriteRegisterFontMemory (dataPtr: int64) (byteLen: int) : int =
    if dataPtr = 0L || byteLen <= 12 || byteLen > 33554432 then E_INVALIDARG
    else
        let arr = Array.zeroCreate<byte> byteLen
        for i in 0 .. byteLen - 1 do
            arr.[i] <- byte (readU8 (dataPtr + int64 i))
        match registerFontBytes arr with
        | Ok _ -> S_OK
        | Error _ -> E_FAIL

/// Private test/runtime helper: register a TrueType/OpenType font file into the system collection.
#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtDWriteRegisterFontFile")>]
#endif
let RbtDWriteRegisterFontFile (pathPtr: int64) : int =
    match readNativeFileBytes pathPtr with
    | None -> DWRITE_E_FILENOTFOUND
    | Some bytes ->
        match registerFontBytes bytes with
        | Ok _ -> S_OK
        | Error _ -> E_FAIL

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtDWriteLiveComCount")>]
#endif
let RbtDWriteLiveComCount () : int64 = liveComCount

#if RBT_NT
[<UnmanagedCallersOnly(EntryPoint = "RbtDWriteGlyphRunCount")>]
#endif
let RbtDWriteGlyphRunCount () : int64 = glyphRunAnalysisCount
