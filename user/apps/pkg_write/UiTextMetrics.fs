/// Body metrics of the packaged Write app, measured from the face its host delivered.
/// Same contract as lib/graphics/UiTextMetrics.fs, which describes the host's strikes.
module UiTextMetrics

open Rbt.Renderer

[<Literal>]
let lineHeight = 24
[<Literal>]
let baseline = 17
[<Literal>]
let size = 16.0

[<RcAttrs.PerProc>]
let mutable private face: Text.FontData option = None
// Advance + 1 for each BMP scalar, 0 until measured: a rewrap allocates nothing.
[<RcAttrs.PerProc>]
let mutable private advances: byte[] = [||]

/// Must precede the first widget, which measures its tab stops when constructed.
let install font =
    face <- Some font
    advances <- Array.zeroCreate<byte> 0x10000

let font () : Text.FontData = face.Value

/// Whether the face lacks this scalar, so that the host draws it from its own atlas.
let hosted scalar =
    match (font ()).Face with
    | Text.ScalableFace sf -> (sf.Lookup scalar).IsNone
    | Text.BitmapFace _ -> false

/// Baseline of the host's 16px strikes, from the top of their row.
[<Literal>]
let hostBaseline = 14

// The host's advances for the scripts that need it: full width, except for halfwidth
// katakana and the combining marks of kana.
let private hostAdvance scalar =
    if scalar >= 0xff61 && scalar <= 0xff9f then 8
    elif scalar = 0x3099 || scalar = 0x309a || (scalar >= 0x302a && scalar <= 0x302d) then 0
    else 16

let glyph scalar =
    match (font ()).Face with
    | Text.ScalableFace sf ->
        match sf.Lookup scalar with
        | Some id -> id
        | None -> Option.defaultValue 0 sf.DefaultGlyph
    | Text.BitmapFace pcf -> Pcf.glyphIndexOrDefault pcf scalar |> Option.defaultValue 0

let private measure scalar =
    if hosted scalar then hostAdvance scalar
    else
        let id = glyph scalar
        let width =
            match (font ()).Face with
            | Text.ScalableFace sf -> sf.Advance id size
            | Text.BitmapFace pcf -> float (Pcf.glyphAdvance pcf id) * size / Text.unitsPerEm (font ())
        max 0 (min 254 (int (floor (width + 0.5))))

let advance scalar =
    if scalar < 0 || scalar > 0xffff then measure scalar
    else
        let known = int advances.[scalar]
        if known > 0 then known - 1
        else
            let width = measure scalar
            advances.[scalar] <- byte (width + 1)
            width
