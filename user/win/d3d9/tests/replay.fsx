// dotnet fsi tests/replay.fsx [constants] <frames>
//
// Executes the frames that pipeline.c submitted, each a uint32 length and that many
// bytes, in the real Render session on the software device. Every one must succeed,
// and the two it presents must have the pixels that pipeline.c describes. With
// `constants`, the frames and pixels are those of shader-constants.c.
#load "../../../../../rbt-gpu/src/Core/RbtCompat.fs" "../../../../../rbt-gpu/src/Core/Ir.fs" "../../../../../rbt-gpu/src/Core/IrBinary.fs" "../../../../../rbt-gpu/src/Core/Device.fs"
#load "../../../../../rbt-gpu/src/Frontends/DxbcFormat.fs" "../../../../../rbt-gpu/src/Frontends/DxbcAlu.fs" "../../../../../rbt-gpu/src/Frontends/DxbcReader.fs"
#load "../../../../../rbt-gpu/src/Frontends/D3D9Format.fs" "../../../../../rbt-gpu/src/Frontends/D3D9Alu.fs" "../../../../../rbt-gpu/src/Frontends/D3D9Reader.fs"
#load "../../../../../rbt-gpu/src/Software/Memory.fs" "../../../../../rbt-gpu/src/Software/Shader.fs" "../../../../../rbt-gpu/src/Software/Execution.fs" "../../../../../rbt-gpu/src/Software/Raster.fs" "../../../../../rbt-gpu/src/Software/SoftwareDevice.fs"
#load "../../../../../rbt-gpu/src/Render/Protocol.fs" "../../../../../rbt-gpu/src/Render/Codec.fs" "../../../../../rbt-gpu/src/Render/Client.fs" "../../../../../rbt-gpu/src/Render/Provider.fs" "../../../../../rbt-gpu/src/Render/Service.fs"
#load "../../../../services/graphics/DirectDxbc.fs"

open System
open System.IO
open Rbt.Gpu.Render

let unwrap label = function Ok value -> value | Error message -> failwithf "%s: %s" label message

let readFrames (path: string) : byte[] list =
    use stream = File.OpenRead path
    use reader = new BinaryReader(stream)
    [ while stream.Position < stream.Length do
        let length = reader.ReadUInt32()
        if uint64 length > uint64 Service.MaxFrameBytes then failwithf "Frame of %u bytes is too large" length
        let frame = reader.ReadBytes(int length)
        if frame.Length <> int length then failwith "Truncated frame"
        yield frame ]

/// The pixels of each presented frame, in order.
let replay (frames: byte[] list) : byte[] list =
    let device = Rbt.Gpu.Software.SoftwareDevice.create () |> unwrap "software device"
    // The worker's decoder: D3D9Reader, then D3D's +Y up turned to the devices' +Y down.
    use session = new Service.Session(device, None, decodeDxbc = DirectDxbc.decode)
    frames
    |> List.mapi (fun i frame ->
        let serial = uint64 (i + 1)
        let label = sprintf "frame %d" serial
        let struct (_, presentId) = Service.decode serial frame frame.Length |> unwrap label
        match session.Submit(serial, frame, frame.Length) |> unwrap label with
        | Service.Bytes pixels when presentId <> 0UL -> Some pixels
        | Service.Image _ -> failwithf "%s: unexpected exported image" label
        | _ -> None) // Completed without presenting; Bytes is then a buffer readback.
    |> List.choose id

/// expected gives the color of a pixel, or None where either neighbor is right.
let check name width height (expected: int -> int -> uint32 option) (pixels: byte[]) =
    if pixels.Length <> width * height * 4 then
        failwithf "%s: %d bytes is not %dx%d" name pixels.Length width height
    for y in 0 .. height - 1 do
        for x in 0 .. width - 1 do
            let actual = BitConverter.ToUInt32(pixels, (y * width + x) * 4) &&& 0xffffffu // X8R8G8B8
            match expected x y with
            | Some color when color <> actual ->
                failwithf "%s: pixel (%d,%d) is %06x, expected %06x" name x y actual color
            | _ -> ()

let textured x y =
    let quadrant topLeft topRight bottomLeft bottomRight =
        // The quads share a center, where sampling sits exactly between two texels.
        if x = 159 || x = 160 || y = 99 || y = 100 then None
        elif y < 100 then Some(if x < 160 then topLeft else topRight)
        else Some(if x < 160 then bottomLeft else bottomRight)
    if x >= 80 && x < 240 && y >= 50 && y < 150 then quadrant 0xff0000u 0x009900u 0x0000ccu 0xff99ccu
    elif x >= 40 && x < 280 && y >= 25 && y < 175 then quadrant 0x330000u 0x006600u 0x000099u 0x336699u
    else Some 0x102030u

/// The cells of shader-constants.c, from cell 0. All other pixels are clear.
let cells (clear: uint32) (colors: uint32[]) x y =
    let column, row = x / 80, y / 64
    let left, top = x % 80, y % 64
    let cell = row * 4 + column
    if left >= 8 && left < 72 && top >= 8 && top < 57 && cell < colors.Length then Some colors[cell]
    else Some clear

/// Worked out by hand from the levels that shader-constants.c lists.
let constantCells =
    [| 0x00201fu  // all zero
       0x2a201fu  // vertex i3: 2 + 8 + 32
       0x54201fu  // vertex i3, negative step: 64 + 16 + 4
       0x54401fu  // vertex b5
       0x54501fu  // pixel b5
       0x54505fu  // pixel i3: two iterations
       0x54555fu  // pixel i4: five iterations
       0x00355fu  // vertex i3 and b5 back to zero
       0xff55ffu  // after the rejected draws
       0xff4034u |] // the shader's own i3

match fsi.CommandLineArgs with
| [| _; "constants"; path |] ->
    let frames = readFrames path
    match replay frames with
    | [ first; second ] ->
        check "present 1" 320 200 (cells 0x102030u constantCells) first
        check "present 2" 320 200 (cells 0x302010u [| 0x00201fu; 0x002034u |]) second
        printfn "PASS: %d frames replayed, both presents have the expected shader constants" frames.Length
    | presents -> failwithf "Expected 2 presents, got %d" presents.Length
| [| _; path |] ->
    let frames = readFrames path
    match replay frames with
    | [ first; second ] ->
        check "present 1" 320 200 textured first
        check "present 2" 256 144 (fun _ _ -> Some 0x336699u) second
        printfn "PASS: %d frames replayed, both presents have the expected pixels" frames.Length
    | presents -> failwithf "Expected 2 presents, got %d" presents.Length
| _ ->
    eprintfn "usage: dotnet fsi tests/replay.fsx [constants] <frames>"
    exit 2
