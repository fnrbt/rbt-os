// Check the Orbit scene through Render/1 and libvirglrenderer.so.1, no EFI or KVM.
// VirglHost.fsx lists the assemblies to build first.
// EGL_PLATFORM=surfaceless dotnet fsi --exec scripts/test_orbit.fsx [OUTPUT-DIRECTORY]
//
// With a directory, writes each checked frame there as orbit-SERIAL.bgra: 960x620 BGRA8,
// tightly packed from the top. For example, to look at one:
//   magick -size 960x620 -depth 8 bgra:orbit-1.bgra orbit-1.png
#load "VirglHost.fsx"
#load "../../rbt-gpu/src/Render/Portable.fs"
#load "../user/apps/pkg_orbit/OrbitScene.fs"

open System
open System.IO
open Rbt.Gpu.Device
open Rbt.Gpu.Render
open Rbt.Gpu.Virgl
open Rbt.Gpu.VirglGpu1
open VirglHost

// Device.CullMode.None shadows Option.None, so options are always qualified here.
type Cmd = Protocol.Command

let width, height = 960, 620
let ensure label condition = if not condition then failwith label

let outputDirectory =
    match fsi.CommandLineArgs with
    | [| _ |] -> Option.None
    | [| _; path |] -> Some (Directory.CreateDirectory(path).FullName)
    | _ -> failwith "usage: dotnet fsi --exec scripts/test_orbit.fsx [OUTPUT-DIRECTORY]"

// --- envelopes ------------------------------------------------------------------

/// Rotation, yaw and pitch of each frame. The last repeats the first, to show that the
/// buffers it reuses are intact.
let views = [ 0, 0, 0; 40, 0, 0; 40, 60, 0; 40, 60, -30; 0, 0, 0 ]
let encodeViews views =
    views |> List.mapi (fun i (rotation, yaw, pitch) -> OrbitScene.frame (i+1) width height rotation yaw pitch)
let envelopes = encodeViews views

let decode serial (envelope: byte[]) =
    let struct (batch, presentId) = Service.decode (uint64 serial) envelope envelope.Length |> unwrap
    batch, Codec.decode batch.Commands |> unwrap, presentId

let checkEnvelope i (envelope: byte[]) =
    let serial = i + 1
    let label text = sprintf "Frame %d: %s" serial text
    let batch, commands, presentId = decode serial envelope
    let count predicate = commands |> Array.filter predicate |> Array.length
    ensure (label "wrong present id") (presentId = 1UL)
    ensure (label "expected one indexed draw") (count (function Cmd.DrawIndexed _ -> true | _ -> false) = 1)
    ensure (label "unexpected draw or readback") (count (function Cmd.Draw _ | Cmd.ReadBuffer _ | Cmd.CopyTextureToBuffer _ -> true | _ -> false) = 0)
    ensure (label "expected a cleared depth attachment")
        (commands |> Array.exists (function
            | Cmd.BeginRenderPass { DepthStencilAttachment = Some depth } -> depth.DepthLoadOp = Clear && depth.DepthClearValue = 1.f
            | _ -> false))
    let creates =
        count (function
            | Cmd.CreateBuffer _ | Cmd.CreateTexture _ | Cmd.CreateTextureView _ | Cmd.CreateShaderModule _
            | Cmd.CreateBindGroupLayout _ | Cmd.CreateBindGroup _ | Cmd.CreateRenderPipeline _ -> true
            | _ -> false)
    if serial = 1 then
        ensure (label "64 KiB or more") (envelope.Length < 65536)
        ensure (label "expected mesh and uniform grants") (batch.Grants.Length = 3)
        ensure (label "expected depth testing")
            (commands |> Array.exists (function
                | Cmd.CreateRenderPipeline(_, d) ->
                    d.DepthStencil = Some { Format = Depth32Float; DepthWriteEnabled = true; DepthCompare = Less }
                | _ -> false))
        ensure (label "expected a presentable color texture")
            (commands |> Array.exists (function
                | Cmd.CreateTexture(h, d) ->
                    h.Id = presentId && d.Format = BGRA8Unorm && d.Usage = (TextureUsage.RenderAttachment ||| TextureUsage.CopySrc)
                | _ -> false))
        // Every index names a vertex, and every vertex is used.
        let vertices = batch.Grants.[0].Length / 20
        let indices = Array.init (batch.Grants.[1].Length / 2) (fun k -> int (BitConverter.ToUInt16(batch.Grants.[1], 2*k)))
        ensure (label "bad indices") (Array.distinct indices |> Array.sort = [| 0 .. vertices - 1 |])
        // The camera's safe distance and occlusion assume these bounds and unit normals.
        for v in 0 .. vertices - 1 do
            let at k = float (BitConverter.ToSingle(batch.Grants.[0], 20*v + 4*k))
            let normal k = float batch.Grants.[0].[20*v + 12 + k] / 127.5 - 1.0
            let length f = sqrt (Seq.sumBy (fun k -> f k * f k) [0..2])
            ensure (label "vertex outside the bounding sphere") (length at <= 3.5201)
            ensure (label "normal is not a unit vector") (abs (length normal - 1.0) < 0.02)
        printfn "PASS: frame 1 has %d vertices and %d triangles in %d bytes" vertices (indices.Length / 3) envelope.Length
    else
        ensure (label "1 KiB or more") (envelope.Length < 1024)
        ensure (label "created resources again") (creates = 0)
        ensure (label "expected only uniforms") (batch.Grants.Length = 1 && batch.Grants.[0].Length = 48)

List.iteri checkEnvelope envelopes
printfn "PASS: later frames reuse everything and take %d bytes" (List.last envelopes).Length

/// The same frame without a working depth test.
let withoutDepth (envelope: byte[]) =
    let batch, commands, presentId = decode 1 envelope
    let changed =
        commands |> Array.map (function
            | Cmd.CreateRenderPipeline(h, d) ->
                Cmd.CreateRenderPipeline(h, { d with DepthStencil = d.DepthStencil |> Option.map (fun s -> { s with DepthCompare = Always }) })
            | command -> command)
    let edited : Protocol.Batch = { Serial = 1UL; Commands = Codec.encode changed |> unwrap; Grants = batch.Grants }
    Service.encode64 edited presentId |> unwrap

// --- rendering ------------------------------------------------------------------

/// Render envelopes on one lane, as gpu-worker does, then read back the exported images.
let render (envelopes: byte[] list) : byte[] list =
    let device = new VirglDevice(Gpu1Transport(submitImage, submit, releaseTexture))
    let exportImage (texture: GpuTexture) (descriptor: TextureDescriptor) (_: uint64) : Result<uint64, string> =
        try
            if descriptor.Format <> BGRA8Unorm || int descriptor.Width <> width || int descriptor.Height <> height then
                failwithf "Unexpected image: %A" descriptor
            Ok(uint64 (device.ExportImage texture))
        with e -> Error e.Message
    let readsBefore = reads.Count
    let ids =
        use session = new Service.Session(device, Some exportImage, maxLiveBytes = 268435456UL)
        envelopes |> List.mapi (fun i envelope ->
            match session.Submit(uint64 (i+1), envelope, envelope.Length) with
            | Ok(Service.Image ticket) -> images.[int ticket]
            | Ok other -> failwithf "Frame %d: expected a GPU image, got %A" (i+1) other
            | Error message -> failwithf "Frame %d: %s" (i+1) message)
    ensure "Rendering read back resources" (reads.Count = readsBefore)
    ids |> List.map (fun id ->
        let bytes = Array.zeroCreate<byte> (width*height*4)
        transfer false 0 id width height bytes
        bytes)

// --- pixels ---------------------------------------------------------------------

let channel (pixels: byte[]) i c = int pixels.[4*i + c] // 0 blue, 1 green, 2 red, 3 alpha
let isBackground pixels i =
    abs (channel pixels i 0 - 46) <= 1 && abs (channel pixels i 1 - 19) <= 1 && abs (channel pixels i 2 - 10) <= 1

/// Pixels in which some channel differs by more than `tolerance`.
let difference tolerance (a: byte[]) (b: byte[]) =
    Seq.init (width*height) id
    |> Seq.filter (fun i -> Seq.exists (fun c -> abs (channel a i c - channel b i c) > tolerance) [0..3])
    |> Seq.length

/// Left, top, right and bottom of the object, inclusive.
let bounds label pixels =
    let drawn = [| for i in 0 .. width*height - 1 do if not (isBackground pixels i) then yield i |]
    ensure (label + ": nothing was drawn") (drawn.Length > 0)
    let columns = drawn |> Array.map (fun i -> i % width)
    Array.min columns, drawn.[0] / width, Array.max columns, drawn.[drawn.Length-1] / width

let checkInside label pixels =
    let left, top, right, bottom = bounds label pixels
    ensure (sprintf "%s: the object is cut off: %d,%d..%d,%d" label left top right bottom)
        (left > 0 && top > 0 && right < width-1 && bottom < height-1)
    100 * (bottom - top + 1) / height

let checkPicture label leastShare (pixels: byte[]) =
    let share = checkInside label pixels
    ensure (sprintf "%s: the object covers %d%% of the height" label share) (share >= leastShare && share <= 94)
    let count predicate =
        Seq.init (width*height) id
        |> Seq.filter (fun i -> predicate (channel pixels i 2) (channel pixels i 1) (channel pixels i 0))
        |> Seq.length
    ensure (label + ": the image is not opaque") (Seq.forall (fun i -> channel pixels i 3 = 255) (seq { 0 .. width*height - 1 }))
    let enough name predicate =
        let n = count predicate
        ensure (sprintf "%s: only %d %s pixels" label n name) (n >= 500)
    enough "teal" (fun r g b -> g > r + 60 && b > r + 60)
    enough "amber" (fun r g b -> r > b + 80 && r > g + 20)
    enough "ivory" (fun r g b -> r > 150 && g > 130 && b > 100 && r >= b && r - b < 90)
    // Shading gives many more colors than the materials have.
    let colors = Array.init (width*height) (fun i -> BitConverter.ToInt32(pixels, 4*i)) |> Array.distinct
    ensure (sprintf "%s: only %d colors" label colors.Length) (colors.Length >= 1000)
    printfn "PASS: %s covers %d%% of the height, in %d colors" label share colors.Length

let save i (pixels: byte[]) =
    match outputDirectory with
    | Some directory ->
        let path = Path.Combine(directory, sprintf "orbit-%d.bgra" (i+1))
        File.WriteAllBytes(path, pixels)
        printfn "Wrote %s" path
    | Option.None -> ()

let percent n = width * height * n / 100

try
    withRenderer (fun () ->
        let frames = render envelopes
        // Save first, so that a failed check can be looked at.
        List.iteri save frames
        // Seen edge-on, the object is lower than in the first view.
        frames |> List.iteri (fun i pixels -> checkPicture (sprintf "frame %d" (i+1)) (if i = 0 then 70 else 50) pixels)

        for name, a, b in [ "rotation", 0, 1; "yaw", 1, 2; "pitch", 2, 3 ] do
            let changed = difference 8 frames.[a] frames.[b]
            ensure (sprintf "%s changed only %d pixels" name changed) (changed > percent 5)
            printfn "PASS: %s changes the picture" name
        ensure "The first view did not render the same again" (difference 1 frames.[0] frames.[4] = 0)
        printfn "PASS: the first view renders the same again from reused buffers"

        // Triangles must cross in depth: without the test, later ones cover nearer ones.
        let flat = render [ withoutDepth envelopes.[0] ] |> List.head
        let hidden = difference 8 frames.[0] flat
        ensure (sprintf "The depth test affects only %d pixels" hidden) (hidden > percent 1)
        printfn "PASS: the depth test decides %d pixels" hidden)

    // A renderer per camera position limits how many images are alive.
    for yaw, pitch in [ -70, -35; -70, 35; 0, 0; 70, -35; 70, 35 ] do
        withRenderer (fun () ->
            [ for rotation in 0 .. 45 .. 315 -> rotation, yaw, pitch ]
            |> encodeViews
            |> render
            |> List.iteri (fun i pixels ->
                checkInside (sprintf "rotation %d, yaw %d, pitch %d" (45*i) yaw pitch) pixels |> ignore))
    printfn "PASS: the object stays inside the frame at the limits of the camera"
finally callbacks.Free()
