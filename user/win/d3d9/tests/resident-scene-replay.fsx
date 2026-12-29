// dotnet fsi --quiet --nologo resident-scene-replay.fsx <wine> <program> <reference directory>
//
// Runs the program under Wine and executes the frames that blit-submit.c sends, as they
// arrive, in the real Render session on the software device. The program must present
// exactly three 320x200 images, each after at least one readback, and their RGB must equal
// 0.bgra, 1.bgra and 2.bgra of the reference directory, which stock Wine produced. The
// images are saved as present-0.bgra to present-2.bgra in the current directory.
//
// Prints what the accepted requests cost, one line for each present and one for the
// teardown after the last. A present's line covers the requests since the previous present,
// up to and including its own:
//   requests, wire_bytes        Render/1 frames and their size, without the pipe's headers
//   async_requests,             requests by the route the program chose: bit 31 of the
//   sync_requests               header's read length marks the asynchronous one. These count
//                               routes, not OS waits: a synchronous request need not block,
//                               an asynchronous one may (for queue space, say), and this
//                               replay executes both alike. A baseline build of blit-submit.c
//                               never sets the bit, so all its requests are synchronous.
//   grant_bytes                 the part of wire_bytes that is grant contents
//   reads, read_bytes           readbacks and the size of their replies
//   draw_requests, draws        requests with any draw, and Draw plus DrawIndexed commands
//   passes, submits, wait_idles BeginRenderPass, Submit and WaitIdle commands
//   software_replay_us          time in Session.SubmitWithExtent on the software device,
//                               including JIT compilation. Not GPU or IPC time.
#load "../../../../../rbt-gpu/src/Core/Ir.fs" "../../../../../rbt-gpu/src/Core/IrBinary.fs" "../../../../../rbt-gpu/src/Core/Device.fs"
#load "../../../../../rbt-gpu/src/Frontends/DxbcFormat.fs" "../../../../../rbt-gpu/src/Frontends/DxbcAlu.fs" "../../../../../rbt-gpu/src/Frontends/DxbcReader.fs"
#load "../../../../../rbt-gpu/src/Frontends/D3D9Format.fs" "../../../../../rbt-gpu/src/Frontends/D3D9Alu.fs" "../../../../../rbt-gpu/src/Frontends/D3D9Reader.fs"
#load "../../../../../rbt-gpu/src/Software/Memory.fs" "../../../../../rbt-gpu/src/Software/Shader.fs" "../../../../../rbt-gpu/src/Software/Execution.fs" "../../../../../rbt-gpu/src/Software/Raster.fs" "../../../../../rbt-gpu/src/Software/SoftwareDevice.fs"
#load "../../../../../rbt-gpu/src/Render/Protocol.fs" "../../../../../rbt-gpu/src/Render/Codec.fs" "../../../../../rbt-gpu/src/Render/Client.fs" "../../../../../rbt-gpu/src/Render/Provider.fs" "../../../../../rbt-gpu/src/Render/Service.fs"
#load "../../../gpu-worker/Dxbc.fs"

open System
open System.Diagnostics
open System.IO
open Rbt.Gpu.Render

let Presents = 3
let Width = 320
let Height = 200
let ImageBytes = Width * Height * 4
/// Set in a request's read length by blit-submit.c, built with -DD3D9_TRACE_ASYNC, if the
/// request took the asynchronous route. Such a request can neither read back nor present.
let AsyncRoute = 0x80000000u

let unwrap label = function Ok value -> value | Error message -> failwithf "%s: %s" label message

/// The next size bytes, or None if the stream ends before the first.
let read (stream: Stream) size : byte[] option =
    let bytes = Array.zeroCreate<byte> size
    let count = stream.ReadAtLeast(Span<byte>(bytes), size, false)
    if count = size then Some bytes
    elif count = 0 then None
    else failwithf "The stream ended after %d of %d bytes" count size

// --- cost -----------------------------------------------------------------------

type Cost() =
    member val Requests = 0 with get, set
    /// Requests sent by the asynchronous route; the rest are synchronous. Not a count of waits.
    member val AsyncRequests = 0 with get, set
    member val WireBytes = 0L with get, set
    member val GrantBytes = 0L with get, set
    member val Reads = 0 with get, set
    member val ReadBytes = 0L with get, set
    member val DrawRequests = 0 with get, set
    member val Draws = 0 with get, set
    member val Passes = 0 with get, set
    member val Submits = 0 with get, set
    member val WaitIdles = 0 with get, set
    member val ReplayTicks = 0L with get, set

    /// Adds one accepted request, of which readBytes were read back.
    member cost.Add(frame: byte[], batch: Protocol.Batch, commands: Protocol.Command[], isAsync: bool, readBytes: int, ticks: int64) =
        let drawsBefore = cost.Draws
        for command in commands do
            match command with
            | Protocol.Command.Draw _ | Protocol.Command.DrawIndexed _ -> cost.Draws <- cost.Draws + 1
            | Protocol.Command.BeginRenderPass _ -> cost.Passes <- cost.Passes + 1
            | Protocol.Command.Submit _ -> cost.Submits <- cost.Submits + 1
            | Protocol.Command.WaitIdle -> cost.WaitIdles <- cost.WaitIdles + 1
            | _ -> ()
        if cost.Draws > drawsBefore then cost.DrawRequests <- cost.DrawRequests + 1
        cost.Requests <- cost.Requests + 1
        if isAsync then cost.AsyncRequests <- cost.AsyncRequests + 1
        cost.WireBytes <- cost.WireBytes + int64 frame.Length
        cost.GrantBytes <- cost.GrantBytes + (batch.Grants |> Array.sumBy (fun grant -> int64 grant.Length))
        if readBytes > 0 then
            cost.Reads <- cost.Reads + 1
            cost.ReadBytes <- cost.ReadBytes + int64 readBytes
        cost.ReplayTicks <- cost.ReplayTicks + ticks

    member cost.Print(name: string) =
        printfn "%s requests=%d async_requests=%d sync_requests=%d wire_bytes=%d grant_bytes=%d reads=%d read_bytes=%d draw_requests=%d draws=%d passes=%d submits=%d wait_idles=%d software_replay_us=%d"
            name cost.Requests cost.AsyncRequests (cost.Requests - cost.AsyncRequests) cost.WireBytes cost.GrantBytes cost.Reads cost.ReadBytes cost.DrawRequests cost.Draws
            cost.Passes cost.Submits cost.WaitIdles (cost.ReplayTicks * 1000000L / Stopwatch.Frequency)

// --- pixels ---------------------------------------------------------------------

let readReference (directory: string) index : byte[] =
    let path = Path.Combine(directory, sprintf "%d.bgra" index)
    let pixels = File.ReadAllBytes path
    if pixels.Length <> ImageBytes then
        failwithf "%s: %d bytes is not a %dx%d BGRA image" path pixels.Length Width Height
    pixels

/// Whether the RGB of every pixel is equal. Reports the first differences and their count if not.
let matches index (expected: byte[]) (actual: byte[]) =
    // BGRA bytes read as a little-endian word are AARRGGBB; the alpha of X8R8G8B8 is undefined.
    let color (pixels: byte[]) i = BitConverter.ToUInt32(pixels, i * 4) &&& 0xffffffu
    let mutable wrong = 0
    for i in 0 .. Width * Height - 1 do
        let want, got = color expected i, color actual i
        if want <> got then
            if wrong < 8 then
                eprintfn "present %d: (%d,%d) is %06x, expected %06x" index (i % Width) (i / Width) got want
            wrong <- wrong + 1
    if wrong > 0 then
        eprintfn "present %d: %d of %d pixels differ from the reference" index wrong (Width * Height)
    wrong = 0

// --- replay ---------------------------------------------------------------------

/// Executes every request until the program closes its output, and calls present with the
/// index and pixels of each image. Returns the number of presents.
let serve (session: Service.Session) (requests: Stream) (replies: Stream) (present: int -> byte[] -> unit) : int =
    let mutable serial = 0UL
    let mutable presents = 0
    let mutable cost = Cost()
    let mutable header = read requests 8
    while header.IsSome do
        serial <- serial + 1UL
        let label = sprintf "frame %d" serial
        let length = BitConverter.ToUInt32(header.Value, 0)
        let route = BitConverter.ToUInt32(header.Value, 4)
        let isAsync = (route &&& AsyncRoute) <> 0u
        let wanted = route &&& ~~~AsyncRoute
        if isAsync && wanted <> 0u then
            failwithf "%s: an asynchronous request cannot read back %u bytes" label wanted
        // The limits of blit-submit.c.
        let limit = if wanted = 0u then 4194304u else 1024u
        if length < 28u || length > limit || length % 4u <> 0u || wanted > 262144u || wanted % 4u <> 0u then
            failwithf "%s: bad request for %u bytes, reading back %u" label length wanted
        let frame =
            match read requests (int length) with
            | Some bytes -> bytes
            | None -> failwithf "%s: missing" label
        let struct (batch, presentId) = Service.decode serial frame frame.Length |> unwrap label
        let commands = Codec.decodeWithDxbc Dxbc.decode batch.Commands |> unwrap label
        if wanted <> 0u && presentId <> 0UL then failwithf "%s: a readback cannot present" label
        if isAsync && presentId <> 0UL then failwithf "%s: an asynchronous request cannot present" label

        let started = Stopwatch.GetTimestamp()
        let result = session.SubmitWithExtent(serial, frame, frame.Length)
        let ticks = Stopwatch.GetTimestamp() - started
        let struct (output, width, height) = unwrap label result
        cost.Add(frame, batch, commands, isAsync, int wanted, ticks)

        match output with
        | Service.Bytes pixels when presentId <> 0UL ->
            if int width <> Width || int height <> Height || pixels.Length <> ImageBytes then
                failwithf "%s: presented %ux%u in %d bytes, expected %dx%d" label width height pixels.Length Width Height
            if presents = Presents then failwithf "%s: more than %d presents" label Presents
            if cost.Reads = 0 then failwithf "%s: nothing was read back before present %d" label presents
            cost.Print(sprintf "present=%d" presents)
            present presents pixels
            presents <- presents + 1
            cost <- Cost()
        | Service.Bytes data when presentId = 0UL && data.Length = int wanted ->
            if wanted <> 0u then
                replies.Write(data, 0, data.Length)
                replies.Flush()
        | Service.Done when presentId = 0UL && wanted = 0u -> ()
        | Service.Bytes data -> failwithf "%s: unexpected %d bytes, %u wanted" label data.Length wanted
        | Service.Done -> failwithf "%s: returned no bytes" label
        | Service.Image _ -> failwithf "%s: unexpected exported image" label
        header <- read requests 8
    // Without every present, these requests were not a teardown.
    cost.Print(if presents = Presents then "teardown" else "incomplete")
    presents

let run (wine: string) (program: string) (referenceDirectory: string) =
    let references = Array.init Presents (readReference referenceDirectory)
    let mismatches = ResizeArray<int>()
    // Differences fail the run only at its end, so that the teardown is still executed.
    let present index (pixels: byte[]) =
        File.WriteAllBytes(sprintf "present-%d.bgra" index, pixels)
        if not (matches index references[index] pixels) then mismatches.Add index

    let device = Rbt.Gpu.Software.SoftwareDevice.create () |> unwrap "software device"
    let session = new Service.Session(device, None, decodeDxbc = Dxbc.decode)
    try
        let start = ProcessStartInfo(wine, RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false)
        start.ArgumentList.Add program
        use child = Process.Start start
        try
            let presents = serve session child.StandardOutput.BaseStream child.StandardInput.BaseStream present
            child.WaitForExit()
            if child.ExitCode <> 0 then failwithf "%s exited with status %d" program child.ExitCode
            if presents <> Presents then failwithf "Expected %d presents, got %d" Presents presents
        finally
            if not child.HasExited then child.Kill true
    finally
        (session :> IDisposable).Dispose()
    if session.CleanupFailed then failwith "The session's cleanup failed"
    if mismatches.Count > 0 then
        failwithf "Presents that differ from the reference: %s" (String.Join(", ", mismatches))
    printfn "PASS: %d presents have exactly the reference's RGB" Presents

match fsi.CommandLineArgs with
| [| _; wine; program; referenceDirectory |] ->
    try run wine program referenceDirectory
    with e ->
        eprintfn "resident-scene-replay.fsx: %s" e.Message
        exit 1
| _ ->
    eprintfn "usage: dotnet fsi resident-scene-replay.fsx <wine> <program> <reference directory>"
    exit 2
