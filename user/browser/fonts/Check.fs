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
    Raster.buildClipMaskAA 96 96 (Raster.flattenPath path) 4 NonZero

let check bytes font =
    let registry = WebFont.create ()
    let handle = WebFont.register registry bytes
    let mutable checks = []
    for c in codes do
        let index = id font c
        if index <= 0 || index >= WebFont.glyphCount registry handle then failwithf "missing %c" c
        for size in [17; 51] do
            let face = WebFont.face registry handle size |> Option.get
            let bitmap = Raster.getCachedGlyphBitmap face index size 0 0 4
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
    match WebFont.face r h 24 with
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
    writer.WriteLine("""    let registry = WebFont.create ()
    let handle = WebFont.register registry data
    let mutable result = 42
    for index, size, expected in cases do
        match WebFont.face registry handle size with
        | None -> result <- -1
        | Some face ->
            match Raster.getCachedGlyphBitmap face index size 0 0 4 with
            | None -> if expected <> 0 then result <- -2
            | Some b ->
                let mutable moment = 0
                for y = 0 to b.H-1 do
                    for x = 0 to b.W-1 do
                        moment <- moment + (12+x+b.BearingX+3*(64+y+b.BearingY))*int b.Alpha.[y*b.W+x]
                if abs (moment-expected) > 2048 then result <- -3
    result""")
emit ()
printfn "PASS: RBT strikes vs OpenType outlines, two sizes, full and subset Noto Sans, malformed fonts"
