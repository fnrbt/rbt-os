// Check the Orbit scene through Render/1 and libvirglrenderer.so.1, no EFI or KVM.
// VirglHost.fsx lists the assemblies to build first.
// EGL_PLATFORM=surfaceless dotnet fsi --exec scripts/test_orbit.fsx [OUTPUT-DIRECTORY [GUEST-FRAMES]]
//
// With a directory, writes each checked frame there as orbit-SERIAL.bgra: 960x620 BGRA8,
// tightly packed from the top. For example, to look at one:
//   magick -size 960x620 -depth 8 bgra:orbit-1.bgra orbit-1.png
//
// GUEST-FRAMES is the output directory of test_orbit_guest.sh. Its envelopes, which the
// linked package wrote on native heaps, are then drawn as well: orbit-a-1.bin to
// orbit-a-10.bin and orbit-b-1.bin to orbit-b-6.bin, each guest as one lane. Their pictures
// are written as orbit-GUEST-SERIAL.bgra.
//
// To also check the device's QA count of depth-tested indexed draws in every exported image:
//   EGL_PLATFORM=surfaceless dotnet fsi --define:RBT_GPU_QA --exec scripts/test_orbit.fsx [OUTPUT-DIRECTORY [GUEST-FRAMES]]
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

let outputDirectory, guestDirectory =
    let create (path: string) = Some (Directory.CreateDirectory(path).FullName)
    match fsi.CommandLineArgs with
    | [| _ |] -> Option.None, Option.None
    | [| _; path |] -> create path, Option.None
    | [| _; path; guestFrames |] -> create path, Some guestFrames
    | _ -> failwith "usage: dotnet fsi --exec scripts/test_orbit.fsx [OUTPUT-DIRECTORY [GUEST-FRAMES]]"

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

let checkEnvelope lane i (envelope: byte[]) =
    let serial = i + 1
    let label text = sprintf "%s frame %d: %s" lane serial text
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
        printfn "PASS: %s frame 1 has %d vertices and %d triangles in %d bytes" lane vertices (indices.Length / 3) envelope.Length
    else
        ensure (label "1 KiB or more") (envelope.Length < 1024)
        ensure (label "created resources again") (creates = 0)
        ensure (label "expected only uniforms") (batch.Grants.Length = 1 && batch.Grants.[0].Length = 48)
    let uniforms = batch.Grants.[batch.Grants.Length - 1]
    ensure (label "a uniform is not finite")
        (uniforms.Length = 48 && Seq.forall (fun k -> Single.IsFinite(BitConverter.ToSingle(uniforms, 4*k))) [0..11])

List.iteri (checkEnvelope "host") envelopes
printfn "PASS: later frames reuse everything and take %d bytes" (List.last envelopes).Length

/// The views that test_orbit_guest.fsx drives each guest to, by serial from 1.
let guestLanes =
    [ "a", [ 0, 0, 0
             45, 0, 0      // 2: tick
             45, 0, 0      // 3: paused
             45, 30, -20   // 4: drag
             45, 340, -35  // 5: drag left and up, to the limit
             45, 340, 35   // 6: drag down, to the limit
             45, 340, 35   // 7: moves after release and focus loss
             63, 340, 35   // 8: resumed
             45, 340, 35   // 9: a whole turn after frame 2
             45, 340, 35 ] // 10: after collections
      "b", [ 0, 0, 0
             0, 0, 0       // 2: only the sibling ticked
             45, 0, 0      // 3: many small ticks
             135, 0, 0     // 4: tick while the sibling is paused
             135, 0, 0     // 5: after the sibling's drags
             135, 0, 0 ] ] // 6: after the sibling's collections

/// The guests' envelopes, or nothing without GUEST-FRAMES. Read before any rendering, so
/// that missing, extra or outdated files fail at once.
let guestEnvelopes : (string * byte[] list) list =
    match guestDirectory with
    | Option.None -> []
    | Some directory ->
        let fileName guest serial = sprintf "orbit-%s-%d.bin" guest serial
        let expected = [| for guest, views in guestLanes do for serial in 1 .. views.Length -> fileName guest serial |]
        let found = Directory.GetFiles(directory, "orbit-*.bin") |> Array.map (fun path -> Path.GetFileName path)
        ensure (sprintf "%s: expected the files %A, found %A" directory (Array.sort expected) (Array.sort found))
            (Array.sort expected = Array.sort found)
        guestLanes |> List.map (fun (guest, views) ->
            let lane = views |> List.mapi (fun i _ -> File.ReadAllBytes(Path.Combine(directory, fileName guest (i+1))))
            List.iteri (checkEnvelope ("guest " + guest)) lane
            List.zip lane (encodeViews views) |> List.iteri (fun i (actual, reference) ->
                ensure (sprintf "%s does not show %A" (fileName guest (i+1)) views.[i]) (actual = reference))
            guest, lane)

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

#if RBT_GPU_QA
/// The kinds of lane, by `depthTested`, whose counters have not been printed yet.
let unprinted = System.Collections.Generic.HashSet<bool>([ true; false ])
#endif

/// Render envelopes on one lane, as gpu-worker does, then read back the exported images.
/// QA builds expect one depth-tested draw of the whole mesh per image, or none if not `depthTested`.
let render (depthTested: bool) (envelopes: byte[] list) : byte[] list =
    let device = new VirglDevice(Gpu1Transport(submitImage, submit, releaseTexture))
#if RBT_GPU_QA
    // The first envelope grants the 16-bit indices that the whole lane draws.
    let expectedDraws =
        if depthTested then
            let batch, _, _ = decode 1 envelopes.Head
            struct (1, uint64 (batch.Grants.[1].Length / 2))
        else struct (0, 0UL)
#endif
    let exportImage (texture: GpuTexture) (descriptor: TextureDescriptor) (_: uint64) : Result<uint64, string> =
        try
            if descriptor.Format <> BGRA8Unorm || int descriptor.Width <> width || int descriptor.Height <> height then
                failwithf "Unexpected image: %A" descriptor
            let ticket = device.ExportImage texture
#if RBT_GPU_QA
            let measured = device.LastExportDraws
            let struct (draws, indices) = measured
            ensure (sprintf "expected the draws and indices %A, measured %A" expectedDraws measured) (measured = expectedDraws)
            if unprinted.Remove depthTested then
                printfn "PASS: QA counters, %s: %d depth-tested indexed draws, %d indices"
                    (if depthTested then "first frame" else "without the depth test") draws indices
#endif
            Ok(uint64 ticket)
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

let save (name: string) (pixels: byte[]) =
    match outputDirectory with
    | Some directory ->
        let path = Path.Combine(directory, sprintf "orbit-%s.bgra" name)
        File.WriteAllBytes(path, pixels)
        printfn "Wrote %s" path
    | Option.None -> ()

let percent n = width * height * n / 100

/// Compare the pictures of what the guests encoded, given the host's picture of 0, 0, 0.
let checkGuests (hostFirst: byte[]) (pictures: Map<string, byte[][]>) =
    let picture (guest, serial) = pictures.[guest].[serial-1]
    let changes what a b =
        let changed = difference 8 (picture a) (picture b)
        ensure (sprintf "%s changed only %d pixels, between %A and %A" what changed a b) (changed > percent 2)
        printfn "PASS: guest pictures: %s changes %d pixels" what changed
    let keeps what a b =
        let changed = difference 1 (picture a) (picture b)
        ensure (sprintf "%s: %d pixels differ between %A and %A" what changed a b) (changed = 0)
        printfn "PASS: guest pictures: %s" what
    for guest in [ "a"; "b" ] do
        let changed = difference 1 hostFirst (picture (guest, 1))
        ensure (sprintf "guest %s frame 1 differs from the host's in %d pixels" guest changed) (changed = 0)
    printfn "PASS: guest pictures: both first frames equal the host's"

    changes "a tick" ("a", 1) ("a", 2)
    keeps "a tick of one guest leaves its sibling alone" ("b", 1) ("b", 2)
    keeps "many small ticks equal a long one" ("a", 2) ("b", 3)
    keeps "a paused guest stands still" ("a", 2) ("a", 3)
    changes "a tick of the sibling meanwhile" ("b", 3) ("b", 4)

    changes "a drag" ("a", 3) ("a", 4)
    changes "a drag to the upper limit" ("a", 4) ("a", 5)
    changes "a drag to the lower limit" ("a", 5) ("a", 6)
    keeps "moves after release and focus loss turn nothing" ("a", 6) ("a", 7)
    keeps "drags leave the sibling's camera alone" ("b", 4) ("b", 5)

    changes "resuming" ("a", 7) ("a", 8)
    keeps "a whole turn returns to the same picture" ("a", 7) ("a", 9)
    // The same rotation as frame 2, so only the camera differs.
    changes "the camera that was kept" ("a", 2) ("a", 9)
    keeps "collections change nothing in guest a" ("a", 9) ("a", 10)
    keeps "collections change nothing in guest b" ("b", 5) ("b", 6)

// The host's picture of the first view, for comparison with the guests'.
let mutable hostFirst : byte[] = Array.empty

try
    withRenderer (fun () ->
        let frames = render true envelopes
        hostFirst <- frames.[0]
        // Save first, so that a failed check can be looked at.
        List.iteri (fun i pixels -> save (string (i+1)) pixels) frames
        // Seen edge-on, the object is lower than in the first view.
        frames |> List.iteri (fun i pixels -> checkPicture (sprintf "frame %d" (i+1)) (if i = 0 then 70 else 50) pixels)

        for name, a, b in [ "rotation", 0, 1; "yaw", 1, 2; "pitch", 2, 3 ] do
            let changed = difference 8 frames.[a] frames.[b]
            ensure (sprintf "%s changed only %d pixels" name changed) (changed > percent 5)
            printfn "PASS: %s changes the picture" name
        ensure "The first view did not render the same again" (difference 1 frames.[0] frames.[4] = 0)
        printfn "PASS: the first view renders the same again from reused buffers"

        // Triangles must cross in depth: without the test, later ones cover nearer ones.
        let flat = render false [ withoutDepth envelopes.[0] ] |> List.head
        let hidden = difference 8 frames.[0] flat
        ensure (sprintf "The depth test affects only %d pixels" hidden) (hidden > percent 1)
        printfn "PASS: the depth test decides %d pixels" hidden)

    // Each guest is a lane of its own, with its own renderer.
    if not guestEnvelopes.IsEmpty then
        let pictures = System.Collections.Generic.Dictionary<string, byte[][]>()
        for guest, lane in guestEnvelopes do
            withRenderer (fun () -> pictures.[guest] <- render true lane |> List.toArray)
            pictures.[guest] |> Array.iteri (fun i pixels -> save (sprintf "%s-%d" guest (i+1)) pixels)
        for guest, lane in guestEnvelopes do
            // Tilted to the limit, the object can be seen nearly edge-on.
            pictures.[guest] |> Array.iteri (fun i pixels -> checkPicture (sprintf "guest %s frame %d" guest (i+1)) 30 pixels)
        checkGuests hostFirst (Map.ofSeq (seq { for entry in pictures -> entry.Key, entry.Value }))
        printfn "PASS: drew all %d guest envelopes" (guestEnvelopes |> List.sumBy (fun (_, lane) -> lane.Length))

    // Dragging turns the camera all the way around, but limits the pitch. This is a finite
    // sample; the bounding sphere checked above covers the angles between.
    // A renderer per camera position limits how many images are alive.
    let cameras = [ yield 0, 0
                    for yaw in 0 .. 72 .. 288 do
                        for pitch in [ -35; 35 ] do yield yaw, pitch ]
    for yaw, pitch in cameras do
        withRenderer (fun () ->
            [ for rotation in 0 .. 45 .. 315 -> rotation, yaw, pitch ]
            |> encodeViews
            |> render true
            |> List.iteri (fun i pixels ->
                checkInside (sprintf "rotation %d, yaw %d, pitch %d" (45*i) yaw pitch) pixels |> ignore))
    printfn "PASS: the object stays inside the frame in %d samples all around, at the limits of the pitch" (8 * cameras.Length)
finally callbacks.Free()
