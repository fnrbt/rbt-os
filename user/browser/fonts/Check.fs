open System.IO
open Rbt.Renderer
open Rbt.OpenType

let args = System.Environment.GetCommandLineArgs()
let data = File.ReadAllBytes args.[1]
let font = Font.load data
let codes = [ 'A'; 'g'; 'é'; 'Å'; 'œ'; ' ' ]
let id font c = Font.glyphId font (int c)
let subset, _ = Subset.subsetCompact data (codes |> List.map (id font) |> Set.ofList)
let compact = Font.load subset

// Compile the same scene once with the Linux renderer and once with RBT.
// Use explicit design advances to isolate rasterization from shaping.
let render () =
#if RBT
    let registry = WebFont.create ()
    let face = WebFont.scalableFace registry (WebFont.register registry data) |> Option.get
#else
    let face = Text.loadFont data
#endif
    let labels = [| 10.0; 11.0; 11.5; 12.0; 12.5; 13.0; 14.0; 16.0 |]
    let fb = Framebuffer.create 336 (labels.Length * 24) Color.white
    for i = 0 to labels.Length - 1 do
        let size = labels.[i]
        let mutable x = 0.0
        let glyphs =
            "Applications  Wi-Fi  11:38  Ångström" |> Seq.map (fun c ->
                let gid = id font c
                let adv = Text.measureWidth face size (string c)
                let g: Text.PositionedGlyph = { GlyphId = gid; X = x; Y = 0.0; XAdv = adv }
                x <- x + adv
                g) |> Seq.toArray
        let run: Text.GlyphRun =
            { Font = face; FontSize = size; Glyphs = glyphs
#if !RBT
              Direction = Rbt.Shaper.Shaper.LeftToRight
#endif
            }
        Raster.dispatch fb (DrawGlyphs(vec2 (5.0 + float (i % 4) * 0.25) (17.0 + float i * 24.25), [run], Solid Color.black))
    let bytes = Array.init (fb.W * fb.H) (fun i -> byte fb.Pixels.[i])
#if RBT
    let reference = File.ReadAllBytes args.[3]
    let pair = Array.zeroCreate<byte> (2 * bytes.Length)
    for row = 0 to fb.H - 1 do
        Array.blit reference (row * fb.W) pair (2 * row * fb.W) fb.W
        Array.blit bytes (row * fb.W) pair ((2 * row + 1) * fb.W) fb.W
    use image = File.Create args.[4]
    image.Write(System.Text.Encoding.ASCII.GetBytes($"P5\n{2 * fb.W} {fb.H}\n255\n"))
    image.Write pair
    let mutable worst = 0
    let mutable delta = 0
    Array.iter2 (fun a b ->
        let diff = abs (int a - int b)
        worst <- max worst diff
        delta <- delta + diff) reference bytes
    printfn "Linux left / RBT right: %d pixels, max delta %d, total delta %d" bytes.Length worst delta
    if worst > 2 || delta > 128 || not (Array.contains 0uy bytes) then failwith "renderer pixel mismatch"
#else
    File.WriteAllBytes(args.[2], bytes)
#endif
render ()

// Compare a real rbtc-rendered compact face to Linux, including coverage
// conversion, subpixel bearings and a cache collision between nearby sizes.
let probeCases = [ ('A', 11.5, 1, 2); ('g', 12.5, 3, 1); ('é', 12.0, 0, 3); ('A', 11.501, 1, 2) ]
#if !RBT
let small = Text.loadFont subset
let pixels = Framebuffer.create 64 20 Color.white
probeCases |> List.iteri (fun i (c, size, sx, sy) ->
    let bmp = Raster.getCachedGlyphBitmap small (id compact c) size sx sy 4 |> Option.get
    Raster.blitGlyphSolid pixels bmp (16*i + 2) 14 Color.black)
File.WriteAllBytes(args.[3], Array.init (64*20) (fun i -> byte pixels.Pixels.[i]))
#else
// Fix an origin outside the native glyph's own bbox so the comparison also
// catches wrong bearings, a reflected baseline or a missing descender.
let oracle (font: Font.Font) index ppem =
    let s = float ppem / float font.Head.UnitsPerEm
    let point x y = vec2 (12.0+x*s) (64.0-y*s)
    let path =
        [ for command in Font.outline font index do
            match command with
            | Outline.MoveTo(x,y) -> yield MoveTo(point x y)
            | Outline.LineTo(x,y) -> yield LineTo(point x y)
            | Outline.QuadTo(cx,cy,x,y) -> yield QuadTo(point cx cy, point x y)
            | Outline.Close -> yield Close
            | _ -> failwith "not a TrueType outline" ]
    Raster.buildClipMaskAA 96 96 (Raster.flattenPath path |> Raster.darkenGlyph (float ppem)) 4 NonZero

let check bytes font =
    let registry = WebFont.create ()
    let handle = WebFont.register registry bytes
    let mutable checks = []
    for c in codes do
        let index = id font c
        if index <= 0 || index >= WebFont.glyphCount registry handle then failwithf "missing %c" c
        for size in [17; 51] do
            let face = WebFont.face registry handle |> Option.get
            let bitmap = Raster.getCachedGlyphBitmap face index (float size) 0 0 4
            let reference = oracle font index size
            let actual = Array.zeroCreate<byte> (96*96)
            match bitmap with
            | None when c = ' ' -> ()
            | None -> failwithf "no bitmap for %c" c
            | Some b ->
                for y = 0 to b.H-1 do
                    Array.blit b.Alpha (y*b.W) actual ((64+b.BearingY+y)*96 + 12+b.BearingX) b.W
            Array.iteri (fun i value ->
                if abs (int value - int reference.[i]) > 1 then
                    failwithf "mismatch: %c glyph %d ppem %d pixel %d" c index size i) actual
            let moment = reference |> Array.mapi (fun i alpha -> ((i%96)+3*(i/96))*int alpha) |> Array.sum
            checks <- (index, size, moment) :: checks
    checks

check data font |> ignore
let checks = check subset compact

// Corrupt a single component without changing the sfnt directory. A cyclic
// glyph and a simple glyph whose contours run off its slice must fail closed.
let broken c mutate =
    let bytes = Array.copy subset
    let index = id compact c
    match compact.Outlines with
    | Font.TrueTypeOutlines(start, offsets) -> mutate bytes (start+offsets.[index]) index
    | _ -> failwith "expected glyf"
    let r = WebFont.create ()
    let h = WebFont.register r bytes
    match WebFont.face r h with
    | Some face when (Text.tryGlyphBitmap face index 24).IsSome -> failwithf "accepted corrupt %c" c
    | _ -> ()
broken 'é' (fun bytes p index ->
    if bytes.[p] <> 255uy then failwith "expected composite"
    bytes.[p+12] <- byte (index >>> 8)
    bytes.[p+13] <- byte index)
broken 'A' (fun bytes p _ -> bytes.[p] <- 127uy)
if WebFont.register (WebFont.create ()) subset.[0..subset.Length/2] <> -1 then failwith "accepted truncated font"

// Use the compacted sfnt with its renumbered indices on the freestanding
// compiler. Compare an ink moment in baseline coordinates, allowing rounding.
let emit () =
    use writer = File.CreateText args.[2]
    writer.WriteLine("module Probe\nopen Rbt.Renderer\nlet main () =")
    writer.WriteLine("    let data = [|" + (subset |> Array.map (fun b -> string b + "uy") |> String.concat ";") + "|]")
    writer.WriteLine("    let cases = [|" + (checks |> List.map (fun (i,s,m) -> $"({i},{s},{m})") |> String.concat ";") + "|]")
    let pixels = File.ReadAllBytes args.[5]
    writer.WriteLine("    let expectedPixels = [|" + (pixels |> Array.map (fun b -> string b + "uy") |> String.concat ";") + "|]")
    let cases = probeCases |> List.map (fun (c, size, sx, sy) -> sprintf "(%d,%.6f,%d,%d)" (id compact c) size sx sy)
    writer.WriteLine("    let pixelCases = [|" + String.concat ";" cases + "|]")
    writer.WriteLine("""    let registry = WebFont.create ()
    let handle = WebFont.register registry data
    let mutable result = 42
    for index, size, expected in cases do
        match WebFont.face registry handle with
        | None -> result <- -1
        | Some face ->
            match Raster.getCachedGlyphBitmap face index (float size) 0 0 4 with
            | None -> if expected <> 0 then result <- -2
            | Some b ->
                let mutable moment = 0
                for y = 0 to b.H-1 do
                    for x = 0 to b.W-1 do
                        moment <- moment + (12+x+b.BearingX+3*(64+y+b.BearingY))*int b.Alpha.[y*b.W+x]
                if abs (moment-expected) > 2048 then result <- -3
    match WebFont.face registry handle with
    | None -> result <- -4
    | Some face ->
        let fb = Framebuffer.create 64 20 Color.white
        let mutable left = 2
        for gid, size, sx, sy in pixelCases do
            match Raster.getCachedGlyphBitmap face gid size sx sy 4 with
            | Some bmp -> Raster.blitGlyphSolid fb bmp left 14 Color.black
            | None -> result <- -5
            left <- left + 16
        for i = 0 to expectedPixels.Length - 1 do
            if abs (int (byte fb.Pixels.[i]) - int expectedPixels.[i]) > 2 then result <- -6
    result""")
emit ()
printfn "PASS: RBT strikes vs OpenType outlines, two sizes, full and subset Noto Sans, malformed fonts"
#endif
