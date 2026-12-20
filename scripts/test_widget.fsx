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
            surface.[y * side + x] <- color)
        let face = surface.[2 * scale * side + 8 * scale]
        let mark = surface.[(8 * scale + scale / 2) * side + 3 * scale + scale / 2]
        if surface.[0] <> 0x192333 ||
           (level = 0 && (face <> 0x2C2E34 || mark <> face)) ||
           (level > 0 && mark <> 0xF8FAFD) ||
           (level > 0 && level < Checkbox.full && (face = 0x2C2E34 || face = 0x5C9AE8)) ||
           (level = Checkbox.full && face <> 0x5C9AE8) then
            failwithf "incorrect checkbox appearance at %dx level %d" scale level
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
