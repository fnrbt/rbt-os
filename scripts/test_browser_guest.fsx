#load "../../rbt-compiler/stdlib/BitConverter.fs"
#load "../../rbt-composit/src/ScenePolicy.fs"
#load "../../rbt-renderer/PixelRaster.fs"
#load "../../rbt-renderer/RectScene.fs"
#load "../user/browser/BrowserPaint.fs"
#load "../user/browser/GuestJs.fs"
#load "../user/browser/SceneChecks.fs"
#load "../user/browser/GuestChecks.fs"

open System
open System.IO

let dir = fsi.CommandLineArgs.[1]
let image = File.ReadAllBytes(Path.Combine(dir, "tile.rbj"))
let variant = File.ReadAllBytes(Path.Combine(dir, "variant.rbj"))
let result = GuestChecks.check image variant
if result <> 42 then failwithf "guest JS check %d" result

let reject label data =
    if GuestJs.validate data then failwithf "Accepted %s" label
let word off = BitConverter.ToInt32(image, off)
let mutable p = 8
for _ = 1 to word 4 do p <- p + 8 + word p
let relocate (off: int) value =
    let bad = Array.copy image
    BitConverter.TryWriteBytes(bad.AsSpan(off), (value: int)) |> ignore
    bad
reject "misbound callback" (relocate p (word (p+4)))
reject "invalid slot count" (relocate 4 Int32.MaxValue)
reject "invalid key length" (relocate 8 -1)
let imports = GuestJs.eventImports ()
let name = Text.Encoding.ASCII.GetString(image).IndexOf(imports.[0], StringComparison.Ordinal)
let badName = Array.copy image
badName.[name] <- 0uy
reject "missing required callback" badName
let header = p + 4 * imports.Length
let code = header + 28 + 28 * word (header+8)
reject "impossible rule count" (relocate (header+8) Int32.MaxValue)
reject "negative variable" (relocate code (GuestJs.Op.Read ||| (-1 <<< 8)))
reject "backward branch" (relocate code (GuestJs.Op.Jump ||| (-1 <<< 8)))
reject "branch past end" (relocate code (GuestJs.Op.Jump ||| (10000 <<< 8)))
reject "invalid opcode" (relocate code 255)
reject "stack underflow" (relocate code GuestJs.Op.Drop)
reject "mismatched stack heights" (relocate (code+12) (GuestJs.Op.Or ||| (2 <<< 8)))
for len = 0 to image.Length-1 do reject "truncated document" image.[0..len-1]

// Feed these same images to freestanding rbtc, without a file API.
let generate () =
    use output = File.CreateText(Path.Combine(dir, "Probe.fs"))
    output.WriteLine("module Probe\nlet main () =")
    let literal name (data: byte[]) =
        let body = data |> Array.map (fun b -> string b + "uy") |> String.concat ";"
        output.WriteLine($"    let {name} = [|{body}|]")
    literal "image" image
    literal "variant" variant
    output.WriteLine("    GuestChecks.check image variant")
generate ()
printfn "PASS: guest JS frames, profiles, keydown/up, instance isolation, rejected image corruption"
