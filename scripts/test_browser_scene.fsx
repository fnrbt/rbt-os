#load "../../rbt-compiler/stdlib/BitConverter.fs"
#load "../../rbt-composit/src/ScenePolicy.fs"
#load "../../rbt-renderer/PixelRaster.fs"
#load "../../rbt-renderer/RectScene.fs"
#load "../lib/graphics/app_canvas.fs"
#load "../user/apps/PdfScene.fs"
#load "RetainedSceneChecks.fs"
#load "../user/browser/BrowserPaint.fs"
#load "../user/browser/SceneChecks.fs"

open System
open System.IO

let proof = RetainedSceneChecks.main ()
if proof <> 42 then failwithf "retained scene/PDF controls: %d" proof

let work = fsi.CommandLineArgs.[1]
let load mode =
    use stream = File.OpenRead(Path.Combine(work, mode + ".wire"))
    use reader = new BinaryReader(stream)
    let frames = Array.init 7 (fun i ->
        let header = reader.ReadInt32()
        let right = (mode = "right") <> (i = 2 || i >= 5)
        let tag = if mode = "legacy" then 0 elif right then 129 else 128
        if header >>> 24 &&& 255 <> tag then failwithf "%s: wrong profile tag on frame %d" mode i
        let size = header &&& 0xFFFFFF
        if size < 4 || size > 4096 then failwithf "invalid frame size %d" size
        Array.append (BitConverter.GetBytes header) (reader.ReadBytes size))
    if stream.Position <> stream.Length then failwith "unexpected trailing frame data"
    let result = SceneChecks.check (mode = "right") frames
    if result <> 42 then failwithf "%s: scene check %d" mode result
    frames

let legacy = load "legacy"
let left = load "left"
let right = load "right"
if Array.exists2 (fun (a: byte[]) (b: byte[]) -> a.[4..] <> b.[4..]) legacy left then
    failwith "legacy and profiled left produced different draw ops"

// Never persist or publish even a valid prefix of an invalid frame.
let display = BrowserPaint.create 4
let reject data size =
    if BrowserPaint.update display data size (fun () -> failwith "saved") (fun _ _ -> failwith "presented") then
        failwith "invalid frame accepted"
let sample = legacy.[4]
for n = 0 to sample.Length - 1 do
    reject sample n
    if n >= 4 then
        let truncated = Array.copy sample
        BitConverter.GetBytes(n - 4).CopyTo(truncated, 0)
        reject truncated n
reject sample (sample.Length + 1)
reject (Array.append sample [| 0uy |]) (sample.Length + 1)
let unsupported = Array.copy sample
unsupported.[sample.Length - 33] <- 18uy
reject unsupported unsupported.Length
for invalid in [Double.NaN; Double.PositiveInfinity; 0.25; -65536.; 65536.] do
    let bad = Array.copy sample
    BitConverter.GetBytes(invalid).CopyTo(bad, bad.Length - 32)
    reject bad bad.Length

// Pass the actual VM bytes to freestanding code without adding a file API.
let literals (frame: byte[]) = frame |> Array.map (fun b -> string b + "uy") |> String.concat ";"
let emit (writer: StreamWriter) name frames =
    let bodies = frames |> Array.map (fun f -> "[|" + literals f + "|]") |> String.concat ";"
    writer.WriteLine($"    let {name} = [|{bodies}|]")
let generate () =
    use writer = File.CreateText(Path.Combine(work, "Probe.fs"))
    writer.WriteLine("module Probe\nlet main () =")
    emit writer "left" left
    emit writer "right" right
    writer.WriteLine("    let n = SceneChecks.check false left\n    if n = 42 then SceneChecks.check true right else n")
generate ()
printfn "PASS: retained paths, images, glyphs, PDF controls, host VM frames, profile tags, incremental damage, alternating buffers, invalid frames"
