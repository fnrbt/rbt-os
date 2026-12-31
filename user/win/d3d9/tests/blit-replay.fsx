// dotnet fsi tests/blit-replay.fsx <wine> <program>
//
// Runs the program under Wine and executes the frames that blit-submit.c sends, as they
// arrive, in the real Render session on the software device. A readback is answered with
// its bytes. Fails if any frame or the program does, or if nothing was read or presented.
#load "../../../../../rbt-gpu/src/Core/RbtCompat.fs" "../../../../../rbt-gpu/src/Core/Ir.fs" "../../../../../rbt-gpu/src/Core/IrBinary.fs" "../../../../../rbt-gpu/src/Core/Device.fs"
#load "../../../../../rbt-gpu/src/Frontends/DxbcFormat.fs" "../../../../../rbt-gpu/src/Frontends/DxbcAlu.fs" "../../../../../rbt-gpu/src/Frontends/DxbcReader.fs"
#load "../../../../../rbt-gpu/src/Frontends/D3D9Format.fs" "../../../../../rbt-gpu/src/Frontends/D3D9Alu.fs" "../../../../../rbt-gpu/src/Frontends/D3D9Reader.fs"
#load "../../../../../rbt-gpu/src/Software/Memory.fs" "../../../../../rbt-gpu/src/Software/Shader.fs" "../../../../../rbt-gpu/src/Software/Execution.fs" "../../../../../rbt-gpu/src/Software/Raster.fs" "../../../../../rbt-gpu/src/Software/SoftwareDevice.fs"
#load "../../../../../rbt-gpu/src/Render/Protocol.fs" "../../../../../rbt-gpu/src/Render/Codec.fs" "../../../../../rbt-gpu/src/Render/Client.fs" "../../../../../rbt-gpu/src/Render/Provider.fs" "../../../../../rbt-gpu/src/Render/Service.fs"
#load "../../../../services/graphics/DirectDxbc.fs"

open System
open System.Diagnostics
open System.IO
open Rbt.Gpu.Render

let unwrap label = function Ok value -> value | Error message -> failwithf "%s: %s" label message

/// The next size bytes, or None if the stream ends before the first.
let read (stream: Stream) size : byte[] option =
    let bytes = Array.zeroCreate<byte> size
    let count = stream.ReadAtLeast(Span<byte>(bytes), size, false)
    if count = size then Some bytes
    elif count = 0 then None
    else failwithf "The stream ended after %d of %d bytes" count size

/// Executes every request until the program closes its output.
let serve (requests: Stream) (replies: Stream) =
    let device = Rbt.Gpu.Software.SoftwareDevice.create () |> unwrap "software device"
    use session = new Service.Session(device, None, decodeDxbc = DirectDxbc.decode)
    let mutable serial = 0UL
    let mutable reads = 0
    let mutable presents = 0
    let mutable header = read requests 8
    while header.IsSome do
        serial <- serial + 1UL
        let label = sprintf "frame %d" serial
        let length = BitConverter.ToUInt32(header.Value, 0)
        let wanted = BitConverter.ToUInt32(header.Value, 4)
        // The limits of blit-submit.c.
        let limit = if wanted = 0u then 4194304u else 1024u
        if length < 28u || length > limit || length % 4u <> 0u || wanted > 262144u || wanted % 4u <> 0u then
            failwithf "%s: bad request for %u bytes, reading back %u" label length wanted
        let frame =
            match read requests (int length) with
            | Some bytes -> bytes
            | None -> failwithf "%s: missing" label
        let struct (_, presentId) = Service.decode serial frame frame.Length |> unwrap label
        if wanted <> 0u && presentId <> 0UL then failwithf "%s: a readback cannot present" label
        match session.Submit(serial, frame, frame.Length) |> unwrap label with
        | Service.Bytes pixels when presentId <> 0UL && pixels.Length > 0 -> presents <- presents + 1
        | Service.Bytes data when presentId = 0UL && data.Length = int wanted ->
            if wanted <> 0u then
                replies.Write(data, 0, data.Length)
                replies.Flush()
                reads <- reads + 1
        | Service.Done when presentId = 0UL && wanted = 0u -> ()
        | Service.Bytes data -> failwithf "%s: unexpected %d bytes, %u wanted" label data.Length wanted
        | Service.Done -> failwithf "%s: returned no bytes" label
        | Service.Image _ -> failwithf "%s: unexpected exported image" label
        header <- read requests 8
    struct (serial, reads, presents)

let run (wine: string) (program: string) =
    let start = ProcessStartInfo(wine, RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false)
    start.ArgumentList.Add program
    use child = Process.Start start
    try
        let struct (frames, reads, presents) = serve child.StandardOutput.BaseStream child.StandardInput.BaseStream
        child.WaitForExit()
        if child.ExitCode <> 0 then failwithf "%s exited with status %d" program child.ExitCode
        if reads = 0 then failwith "Nothing was read back"
        if presents = 0 then failwith "Nothing was presented"
        printfn "PASS: %d frames executed, %d readbacks, %d presents" frames reads presents
    finally
        if not child.HasExited then child.Kill true

match fsi.CommandLineArgs with
| [| _; wine; program |] ->
    try run wine program
    with e ->
        eprintfn "blit-replay.fsx: %s" e.Message
        exit 1
| _ ->
    eprintfn "usage: dotnet fsi tests/blit-replay.fsx <wine> <program>"
    exit 2
