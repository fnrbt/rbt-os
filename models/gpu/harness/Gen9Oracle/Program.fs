module Gen9Oracle

open System
open System.Collections.Generic
open System.IO
open System.Text.RegularExpressions
open Rbt.Gpu.Device
open Rbt.Gpu.Hardware
open Rbt.Gpu.ComputeRaster

type Scene =
    { Name: string          // glprobe scene
      Native: string option // digest label in the GT serial log, if it prints one
      Marker: string        // GT test result
      Width: int
      Height: int
      Expected: int -> int -> uint32 }

// The two fixed-function paths use opposite screen origins. Row zero in
// glReadPixels is also the first row addressed by the native linear target.
let triangle =
    { Name = "native-triangle"
      Native = Some "triangle"
      Marker = "[GT-T] 3DPRIMITIVE triangle (SIMD8 RT write) PASS"
      Width = 64
      Height = 48
      Expected = fun x y -> if x >= 8 && y >= 8 && x + 2*y <= 70 then 0xffff0000u else 0xff0000ffu }

// A translated opaque texture on blue, under half-covered premultiplied red.
let desktop =
    let expected x y =
        let green = if x >= 1 && x < 12 && y >= 2 && y < 10 then uint32 (x + 1 + (y + 1) * 16) else 0u
        if x >= 3 && x < 12 && y >= 1 && y < 9 && (x + y) % 2 = 1 then
            0xff80007fu ||| (((green * 127u + 127u) / 255u) <<< 8)
        else 0xff0000ffu ||| (green <<< 8)
    { Name = "native-desktop"
      Native = Some "desktop"
      Marker = "[GT-T] Gen9 textured desktop quads (premultiplied source-over) PASS"
      Width = 13
      Height = 11
      Expected = expected }

// Indexed, textured, blended and depth-tested triangles over blue. The native
// test checks exact color and bounded depth error itself, except on the edge
// x+y=7, and prints no digest. `edge` supplies the color of those pixels.
let indexed edge =
    { Name = "native-indexed"
      Native = Option.None
      Marker = "[GT-T] indexed texture, interpolation, blend and depth (GPGPU_WALKER) PASS"
      Width = 8
      Height = 8
      Expected = fun x y ->
        if x + y = 7 then edge x y
        elif x + y > 7 then 0xff0000ffu
        elif x < 4 then 0xff80007fu
        else 0xff00807fu }

let checkFrame(scene: Scene) source read =
    let mutable hash = 2166136261u
    for y in 0 .. scene.Height-1 do
        for x in 0 .. scene.Width-1 do
            let pixel = read x y
            let expected = scene.Expected x y
            if pixel <> expected then
                failwithf "%s %s (%d,%d) expected %08x got %08x" source scene.Name x y expected pixel
            for shift in 0 .. 8 .. 24 do
                hash <- (hash ^^^ ((pixel >>> shift) &&& 255u)) * 16777619u
    printfn "%s %s: %dx%d BGRA8 fnv32=0x%08x" source scene.Name scene.Width scene.Height hash
    hash

let compute (device: IGpuDevice) =
    let bg = { R=0.f; G=0.f; B=1.f; A=1.f }
    let fg = { R=1.f; G=0.f; B=0.f; A=1.f }
    let v x y z color : Vertex = { X=x; Y=y; Z=z; W=1.f; Color=color }
    let vertices = [| v -1.f -1.f 0.75f bg; v -1.f 3.f 0.75f bg; v 3.f -1.f 0.75f bg
                      v -0.75f (2.f/3.f) 0.5f fg; v 0.75f (2.f/3.f) 0.5f fg; v -0.75f (-1.f/3.f) 0.5f fg |]
    let data = render device triangle.Width triangle.Height vertices
    checkFrame triangle device.DeviceName (fun x y ->
        let offset = (y * triangle.Width + x) * 20
        let channel i =
            let value = BitConverter.ToSingle(data, offset + 4*i)
            if not (Single.IsFinite value && value >= -0.0001f && value <= 1.0001f) then
                failwithf "%s: invalid channel %g at %d,%d" device.DeviceName value x y
            uint32 (MathF.Round(value * 255.f))
        channel 2 ||| (channel 1 <<< 8) ||| (channel 0 <<< 16) ||| (channel 3 <<< 24))

// glprobe records NUL-terminated names followed by 128x128 RGBA8 frames.
type MesaDump =
    { File: string
      Data: byte[]
      Frames: Dictionary<string, int> }     // scene name -> frame offset

let mesaDump dir filename =
    let data = File.ReadAllBytes(Path.Combine(dir, filename))
    let frames = Dictionary<string, int>()
    let mutable pos = 0
    while pos < data.Length do
        let stop = Array.IndexOf(data, 0uy, pos)
        if stop <= pos || stop - pos >= 32 || data.Length - stop - 1 < 128*128*4 then
            failwithf "%s: malformed scene at byte %d" filename pos
        let name = Text.Encoding.ASCII.GetString(data, pos, stop-pos)
        if not (frames.TryAdd(name, stop + 1)) then failwithf "%s: duplicate %s" filename name
        pos <- stop + 1 + 128*128*4
    { File = filename; Data = data; Frames = frames }

let mesaPixel (dump: MesaDump) name x y =
    if not (dump.Frames.ContainsKey name) then failwithf "%s: missing %s" dump.File name
    let data = dump.Data
    let i = dump.Frames[name] + (y * 128 + x) * 4
    uint32 data[i+2] ||| (uint32 data[i+1] <<< 8) ||| (uint32 data[i] <<< 16) ||| (uint32 data[i+3] <<< 24)

let checkMesa (dump: MesaDump) (scene: Scene) =
    checkFrame scene dump.File (mesaPixel dump scene.Name)

// Require the scene's PASS line and, if the native test prints a digest,
// exactly one, equal to Mesa's.
let checkNative (serial: string) (scene: Scene) hash =
    if not (serial.Contains scene.Marker) then failwithf "native %s did not pass" scene.Name
    match scene.Native with
    | Option.None -> ()
    | Some native ->
        let label = sprintf "[GT-T] gen9 %s %dx%d bgra8 fnv32=" native scene.Width scene.Height
        let matches = Regex.Matches(serial, Regex.Escape label + @"0x([0-9a-fA-F]{8})\b")
        if matches.Count <> 1 || Convert.ToUInt32(matches[0].Groups[1].Value, 16) <> hash then
            failwithf "native %s readback did not match 0x%08x" native hash

let requirePass dir =
    let summary = File.ReadAllLines(Path.Combine(dir, "summary.txt"))
    if not (summary |> Array.exists (fun line -> line.StartsWith "MULTI: PASS")) then failwithf "failed run: %s" dir

[<EntryPoint>]
let main args =
    if args.Length <> 2 then invalidArg "args" "expected Linux Mesa and native GT run directories"
    let linux, native = args[0], args[1]
    requirePass linux
    requirePass native
    let dir = Path.Combine(linux, "linux/mesa")
    use verdict = Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "verdict.json")))
    let root = verdict.RootElement
    if not (root.GetProperty("pass").GetBoolean()) || root.GetProperty("mode").GetString() <> "strict" then
        failwith "strict i915 verdict required"
    let guest = File.ReadAllText(Path.Combine(dir, "guest.log"))
    if not (Regex.IsMatch(guest, @"(?m)^\[mesa-iris\] .*renderer: .*KBL GT2")) then failwith "not Kaby Lake Iris"
    let reference = mesaDump dir "ref.raw"
    let iris = mesaDump dir "iris.raw"
    let serial = File.ReadAllText(Path.Combine(native, "os/serial.log"))
    // Edge pixels of the indexed draw: Iris must agree with llvmpipe.
    let indexed = indexed (mesaPixel reference "native-indexed")
    for scene in [triangle; desktop; indexed] do
        let hash = checkMesa reference scene
        checkMesa iris scene |> ignore
        checkNative serial scene hash
    use cpu = match Rbt.Gpu.Software.SoftwareDevice.create() with Ok d -> d | Error e -> failwith e
    use intel = new IntelGen9Device(Gen9EmuTransport())
    compute cpu |> ignore
    compute intel |> ignore
    printfn "PASS: llvmpipe, Iris/i915 and native RCS agree on triangle and desktop; both Mesa drivers and native compute match the indexed draw off its edge; software and Gen9 compute agree on triangle"
    0
