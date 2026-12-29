#load "../../rbt-renderer/PixelRaster.fs"
#load "../../rbt-wisp/Checkbox.fs"
#load "../user/boxes/Widget.fs"

open System
open System.IO
open Wisp

// Compare the portable F# caller's XRGB raster against every pixel returned
// to native Dinah. No reference capture, checksum or tolerance is involved.
let compareFrames (rows: string seq) frames =
    use input = rows.GetEnumerator()
    let mutable count = 0
    for scale, level in frames do
        let side = Checkbox.side scale
        let surface = Array.create (side * side) 0x192333
        Widget.paint scale level (fun x y color ->
            if not (Checkbox.hitTest scale x y) then failwithf "plot outside square: %d,%d" x y
            // Background, fill and mark are ordered by brightness. No stroke
            // may take away coverage which an earlier one left at the join.
            if color >>> 16 < surface.[y * side + x] >>> 16 then
                failwithf "coverage lost at %dx level %d: %d,%d" scale level x y
            surface.[y * side + x] <- color)
        let face = surface.[2 * scale * side + 8 * scale]
        let point i = i * scale + scale / 2
        let at x y = surface.[y * side + x]
        // A 2px diagonal misses 1/255 of the pixel at its start. Wider ones cover it.
        let ink (coverage: byte) =
            int (Rbt.Renderer.PixelRaster.blend (Rbt.Renderer.PixelRaster.tint 0xFFF8FAFDu coverage)
                     (0xFF000000u ||| uint32 face)) &&& 0xFFFFFF
        let mark = at (point 3) (point 8)
        // The outer corners stay binary: untouched background or solid fill.
        if surface.[0] <> 0x192333 || surface.[side - 1] <> 0x192333 ||
           surface.[3 * scale] <> face ||
           (level = 0 && (face <> 0x2C2E34 || mark <> face)) ||
           (level > 0 && mark <> ink (if scale = 1 then 254uy else 255uy)) ||
           (level > 0 && level < Checkbox.full && (face = 0x2C2E34 || face = 0x5C9AE8)) ||
           (level = Checkbox.full && face <> 0x5C9AE8) then
            failwithf "incorrect checkbox appearance at %dx level %d" scale level
        if level = Checkbox.full then
            let partial = surface |> Array.filter (fun c -> c >>> 16 > 0x5C && c >>> 16 < 0xF8)
            if partial.Length = 0 then failwithf "aliased mark at %dx" scale
            if scale = 1 && (at 6 11 <> ink 253uy || at 9 7 <> 0xF8FAFD) then failwith "incorrect 1x mark"
            if scale > 1 && at (point 6) (point 11 + 2) = face then failwithf "notched join at %dx" scale
        for y = 0 to side - 1 do
            if not (input.MoveNext()) then failwithf "missing row %d at %dx level %d" y scale level
            let fields = input.Current.Split(' ')
            if fields.Length <> 4 + side || int fields.[1] <> scale || int fields.[2] <> level || int fields.[3] <> y then
                failwithf "unexpected row %s at %dx level %d y=%d" input.Current scale level y
            for x = 0 to side - 1 do
                let expected = surface.[y * side + x]
                let actual = int fields.[4 + x]
                if expected <> actual then
                    failwithf "%dx level %d (%d,%d): F# %06X Dinah %06X" scale level x y expected actual
            count <- count + side
    if input.MoveNext() then failwithf "extra row: %s" input.Current
    printfn "WIDGET: %d identical XRGB pixels" count

let frames =
    [ for scale in 1..3 do
          for ms in [0;40;80;120;160] do
              yield scale, Checkbox.transition 0 true ms
          let mid = Checkbox.transition Checkbox.full false 80
          yield scale, mid
          yield scale, Checkbox.transition mid true 80 ]

let capture, expected =
    match fsi.CommandLineArgs with
    | [| _; path |] -> path, frames
    | [| _; path; "guest" |] -> path, [2,0; 2,Checkbox.full; 2,0]
    | _ -> failwith "usage: dotnet fsi --exec scripts/test_widget.fsx CAPTURE [guest]"

let rows = File.ReadLines(capture) |> Seq.filter (fun line -> line.StartsWith("WIDGET ", StringComparison.Ordinal))
compareFrames rows expected
