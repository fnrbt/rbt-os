// Host only: submits identical Render/1 frames to the software device and a physical Vulkan GPU,
// and compares the readbacks of streams captured from real clients. Loaded by Conformance.fsx.
#load "../../graphics/Hardware.fsx"
#load "Software/Memory.fs" "Software/Shader.fs" "Software/Execution.fs" "Software/Raster.fs" "Software/SoftwareDevice.fs"

open System.Collections.Generic
open System.IO
open Rbt.Gpu.Render

type private Cmd = Protocol.Command

let private ok label = function Ok value -> value | Error message -> failwithf "%s: %s" label message

/// Calls action with a function that submits one frame to both devices and returns their
/// (software, hardware) results, empty when the frame reads nothing back. Both sessions
/// end with the action. The software one accepts only canonical RGIR shaders.
let withDevices (action: (byte[] -> Result<byte[], string> * Result<byte[], string>) -> unit) : unit =
    use hardware = new Hardware.Host()
    let device = Rbt.Gpu.Software.SoftwareDevice.create () |> ok "software device"
    use software = new Service.Session(device, Option.None)
    let serial = ref 0UL
    action (fun frame ->
        serial.Value <- serial.Value + 1UL
        let reference =
            match software.Submit(serial.Value, frame, frame.Length) with
            | Ok Service.Done -> Ok Array.empty
            | Ok(Service.Bytes bytes) -> Ok bytes
            | Ok(Service.Image _) -> Error $"submission {serial.Value}: unexpected image output"
            | Error message -> Error $"submission {serial.Value}: {message}"
        reference, hardware.Submit(frame, frame.Length))

/// The frame to submit and its commands. With RBT_VULKAN, SPIR-V is translated here, once,
/// so that both devices get the same RGIR. Otherwise the frame is the captured one.
let private prepare (label: string) (frame: byte[]) : byte[] * Protocol.Command[] =
    let struct (batch, presentId) = Service.decode 1UL frame frame.Length |> ok label
#if RBT_VULKAN
    let commands = Codec.decodeWithShaders Option.None (Some SpirV.decode) batch.Commands |> ok label
    let normalized: Protocol.Batch = { batch with Commands = Codec.encode commands |> ok label }
    Service.encode64 normalized presentId |> ok label, commands
#else
    ignore presentId
    frame, Codec.decode batch.Commands |> ok label
#endif

/// Returns the largest channel difference, at most 1, and whether the image is nonuniform:
/// by over 2 steps in software, so that the hardware image must be nonuniform as well.
let private compare (label: string) (width: int) (software: byte[]) (hardware: byte[]) : int * bool =
    let mutable largest = 0
    let mutable nonuniform = false
    for offset in 0 .. software.Length - 1 do
        let expected, actual = int (software.[offset]), int (hardware.[offset])
        let delta = abs (actual - expected)
        if delta > 1 then
            let pixel = offset / 4
            failwithf "%s, byte offset %d, pixel (%d,%d) channel %c: software %d, hardware %d"
                label offset (pixel % width) (pixel / width) ("BGRA".[offset % 4]) expected actual
        largest <- max largest delta
        if abs (expected - int (software.[offset % 4])) > 2 then nonuniform <- true
    largest, nonuniform

/// Replays the concatenated RND1 frames in a file on both devices. Fails unless they draw with
/// vertex and fragment shaders and every readback is a BGRA8 image that matches within one step.
let capture (path: string) : unit =
    use input = File.OpenRead path
    withDevices (fun submit ->
        let bgra = HashSet<uint64>()
        let mutable frames = 0
        let mutable vertexShaders = 0
        let mutable fragmentShaders = 0
        let mutable draws = 0
        let mutable copies = 0
        let mutable readbacks = 0
        let mutable nonuniform = 0
        let mutable pixels = 0L
        let mutable largest = 0
        let mutable reading = true
        while reading do
            let start = input.Position
            let label = $"{path}: frame {frames + 1} at file offset {start}"
            match Hardware.readFrame input |> ok label with
            | Option.None -> reading <- false
            | Some captured ->
                frames <- frames + 1
                let frame, commands = prepare label captured
                // The buffer, byte count and width of the last copy, and of the image read from it.
                let mutable copied = struct (0UL, 0UL, 0)
                let mutable image = struct (0, 0)
                for command in commands do
                    match command with
                    | Cmd.CreateShaderModule(_, { Source = Rbt.Gpu.Device.ShaderModuleSource.IrKernel kernel }) ->
                        match kernel.Stage with
                        | Gpu.Ir.Stage.Vertex -> vertexShaders <- vertexShaders + 1
                        | Gpu.Ir.Stage.Fragment -> fragmentShaders <- fragmentShaders + 1
                        | Gpu.Ir.Stage.Compute _ -> ()
                    | Cmd.CreateTexture(texture, descriptor) ->
                        if descriptor.Format = Rbt.Gpu.Device.TextureFormat.BGRA8Unorm then
                            bgra.Add texture.Id |> ignore
                    | Cmd.Draw(count, instances, _, _)
                    | Cmd.DrawIndexed(count, instances, _, _, _) ->
                        if count > 0u && instances > 0u then draws <- draws + 1
                    | Cmd.CopyTextureToBuffer(texture, _, _, width, height, buffer, offset, pitch) ->
                        if not (bgra.Contains texture.Id) then failwith $"{label}: copy from a texture that is not BGRA8"
                        if offset <> 0UL || (pitch <> 0u && pitch <> width * 4u) then
                            failwith $"{label}: copy is not tightly packed at offset 0"
                        copies <- copies + 1
                        copied <- struct (buffer.Id, uint64 width * uint64 height * 4UL, int width)
                    | Cmd.ReadBuffer(buffer, offset, length) ->
                        let struct (target, bytes, width) = copied
                        if length = 0 || offset <> 0UL || buffer.Id <> target || uint64 length <> bytes then
                            failwith $"{label}: {length} byte readback at {offset} is not the image copied in this frame"
                        image <- struct (length, width)
                    | _ -> ()
                let struct (length, width) = image
                match submit frame with
                | Ok software, Ok hardware ->
                    if software.Length <> length || hardware.Length <> length then
                        failwith $"{label}: expected {length} bytes, software returned {software.Length}, hardware {hardware.Length}"
                    if length > 0 then
                        let delta, varied = compare label width software hardware
                        readbacks <- readbacks + 1
                        pixels <- pixels + int64 (length / 4)
                        largest <- max largest delta
                        if varied then nonuniform <- nonuniform + 1
                | software, hardware ->
                    let outcome = function
                        | Ok(bytes: byte[]) -> $"succeeded with {bytes.Length} bytes"
                        | Error message -> message
                    failwith $"{label}: software: {outcome software}; hardware: {outcome hardware}"
        for name, count in
            [ "frames", frames; "vertex shaders", vertexShaders; "fragment shaders", fragmentShaders
              "draws", draws; "texture copies", copies; "readbacks", readbacks; "nonuniform readbacks", nonuniform ] do
            if count = 0 then failwith $"{path}: no {name} in {frames} frames ending at file offset {input.Position}"
        printfn "%s: %d frames, %d vertex and %d fragment shaders, %d draws, %d texture copies; %d readbacks (%d nonuniform), %d pixels, max delta %d"
            path frames vertexShaders fragmentShaders draws copies readbacks nonuniform pixels largest)
