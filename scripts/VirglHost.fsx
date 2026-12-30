// Runs Gpu/1 submissions on the host's virglrenderer, through the OS's own resource
// policy. Shared by test_virgl.fsx and test_virgl_gpu1.fsx, as module VirglHost.
// Requires Rbt.Gpu.Core and Render (Debug) and libvirglrenderer.so.1. No VM required.
#r "../../rbt-gpu/src/Core/bin/Debug/net10.0/Rbt.Gpu.Core.dll"
#r "../../rbt-gpu/src/Render/bin/Debug/net10.0/Rbt.Gpu.Render.dll"
#load "../../rbt-gpu/src/Backends/Virgl.fs"
#load "../../rbt-gpu/src/Backends/VirglDevice.fs"
#load "../../rbt-gpu/src/Backends/VirglGpu1.fs"
#load "../services/graphics/gpu_render_seam.fs"

open System
open System.Runtime.InteropServices
open Gpu.Ir
open GpuRenderSeam
open Rbt.Gpu.Device
open Rbt.Gpu.Render
open Rbt.Gpu.Virgl
open Rbt.Gpu.VirglGpu1

[<Literal>]
let lib ="libvirglrenderer.so.1"
[<DllImport(lib)>]
extern int virgl_renderer_init(nativeint cookie, int flags, nativeint callbacks)
[<DllImport(lib)>]
extern void virgl_renderer_cleanup(nativeint cookie)
[<DllImport("libGL.so.1")>]
extern nativeint glGetString(uint32 name)
[<DllImport(lib)>]
extern int virgl_renderer_context_create(int id, int length, string name)
[<DllImport(lib)>]
extern void virgl_renderer_context_destroy(int id)
[<DllImport(lib)>]
extern int virgl_renderer_resource_create(int[] args, nativeint iov, int count)
[<DllImport(lib)>]
extern void virgl_renderer_resource_unref(int id)
[<DllImport(lib)>]
extern void virgl_renderer_ctx_attach_resource(int ctx, int id)
[<DllImport(lib)>]
extern int virgl_renderer_submit_cmd(int[] words, int context, int length)
[<DllImport(lib)>]
extern int virgl_renderer_transfer_write_iov(int id, int ctx, int level, int stride, int layer, int[] box, int64 offset, nativeint[] iov, int count)
[<DllImport(lib)>]
extern int virgl_renderer_transfer_read_iov(int id, int ctx, int level, int stride, int layer, int[] box, int64 offset, nativeint[] iov, int count)

let check label status = if status <> 0 then failwithf "%s: %d" label status

// Every resource read back to the CPU, in order.
let reads = ResizeArray<int>()
let transfer write context id width height (data: byte[]) =
    let pin = GCHandle.Alloc(data, GCHandleType.Pinned)
    try
        let box = [|0;0;0;width;height;1|]
        let iov = [|pin.AddrOfPinnedObject(); nativeint data.Length|]
        let stride = data.Length / height
        if write then virgl_renderer_transfer_write_iov(id, context, 0, stride, data.Length, box, 0L, iov, 1) |> check "upload"
        else
            reads.Add id
            virgl_renderer_transfer_read_iov(id, context, 0, stride, data.Length, box, 0L, iov, 1) |> check "readback"
    finally pin.Free()

// Upload a cube's six packed faces. A cube is never read back.
let uploadCube context id side (data: byte[]) =
    let stride = side * 4
    let layerStride = side * stride
    if int64 data.Length <> 6L * int64 layerStride then failwith "invalid cube upload length"
    let pin = GCHandle.Alloc(data, GCHandleType.Pinned)
    try
        let iov = [|pin.AddrOfPinnedObject(); nativeint data.Length|]
        for face = 0 to 5 do
            let box = [|0;0;face;side;side;1|]
            virgl_renderer_transfer_write_iov(id, context, 0, stride, layerStride, box, int64 face * int64 layerStride, iov, 1) |> check "cube upload"
    finally pin.Free()

// Device resource IDs are never reused. The presentation test's desktop is 100.
let mutable lastDeviceId = 100
let newDeviceId () =
    lastDeviceId <- lastDeviceId + 1
    lastDeviceId

// The driver's own table of persistent textures and leased buffers, which outlive
// the context of the submission that creates them, for one worker.
let seam = renderTableCreate 1
renderGrantCache seam 0 |> check "grant persistent textures"
renderGrantContext seam 0 |> check "grant buffer leases"
let livePersistent () = renderCacheLive seam 0
let liveLeases () = renderLeaseLive seam 0
// Vertex-buffer uploads that virglrenderer completed since withRenderer began.
let mutable vertexUploadBytes = 0L
let mutable vertexUploadWrites = 0
// Submissions that reached the driver, whether or not it accepted them.
let mutable submissions = 0
let mutable rendererReported = false

// Use the production OS resource policy and command rewriter before asking
// virglrenderer to execute the actual packet, including uploads and readback.
// Without a readback array, a nonnegative index keeps that resource alive after
// its context is destroyed and returns its ID, as the guest driver does for
// image submissions. Otherwise the result is zero.
let submitNative (desc: uint32[]) (stream: uint32[]) (uploads: byte[][]) index (result: byte[] option) =
    submissions <- submissions + 1
    let count = uploads.Length
    let word i k = int desc.[9*i+k]
    if desc.Length <> 9*count then failwith "invalid resource count"
    let resources =
        Array.init count (fun i ->
            { ClientResId = word i 0; Target = word i 1; Format = word i 2; Bind = word i 3; Width = word i 4; Height = word i 5
              ByteSize = word i 6; UploadOffset = word i 7; UploadBytes = word i 8 } : RenderUser3dResource)
    // Uploads are packed in order. The seam checks everything else.
    let mutable offset = 0
    for i = 0 to count-1 do
        let r = resources.[i]
        if r.UploadBytes <> uploads.[i].Length || (r.UploadOffset >= 0 && r.UploadOffset <> offset) then failwith "invalid upload span"
        offset <- offset + r.UploadBytes
    let retains = result.IsNone && index >= 0
    let struct (planned, _) =
        renderPlanUser3d seam 0 resources (int64 offset) (if retains then -1 else index) (if retains then index else -1) (Array.create count -1)
    planned |> check "OS submission plan"

    let known = resources |> Array.map (fun r -> renderCacheDevice seam 0 (renderCacheKey r))
    // Persistent textures and leased buffers that this submission creates.
    let fresh = Array.init count (fun i -> renderCacheKey resources.[i] <> 0 && known.[i] = 0)
    // A new lease is never cleared, so its upload must cover the whole buffer.
    for i = 0 to count-1 do
        let r = resources.[i]
        if fresh.[i] && r.Target = RENDER_TARGET_BUFFER && (r.UploadBytes <> r.Width || r.UploadBytes <> r.ByteSize) then
            failwith "incomplete upload of a new buffer lease"
    let deviceIds = known |> Array.map (fun id -> if id <> 0 then id else newDeviceId ())
    let commands = Array.zeroCreate stream.Length
    renderValidateAndRewriteStream (Array.map int stream) resources deviceIds commands |> check "OS packet validation"
    virgl_renderer_context_create(1, 3, "RBT") |> check "create context"
    let transfer write i data = transfer write 1 deviceIds.[i] (word i 4) (word i 5) data
    // Everything created here is destroyed again, unless the call succeeds and
    // the resource is persistent or the image output.
    let created = ResizeArray<int>()
    let mutable retained = 0
    try
        for i = 0 to count-1 do
            let r = resources.[i]
            let id = deviceIds.[i]
            if known.[i] = 0 then
                // As in the driver, the compositor can sample an image output.
                // It also clears a new persistent cube's faces as render targets.
                let cube = r.Target = RENDER_TARGET_CUBE
                let bind =
                    if retains && i = index then r.Bind ||| RENDER_BIND_SAMPLER_VIEW
                    elif cube && fresh.[i] then r.Bind ||| RENDER_BIND_RENDER_TARGET
                    else r.Bind
                let layers = if cube then 6 else 1
                let args = [| id; r.Target; renderVirglFormat r.Format; bind; r.Width; r.Height; 1;layers;0;0;0 |]
                virgl_renderer_resource_create(args, 0n, 0) |> check "create resource"
                created.Add id
            virgl_renderer_ctx_attach_resource(1, id)
            if uploads.[i].Length > 0 then
                if r.Target = RENDER_TARGET_CUBE then uploadCube 1 id r.Width uploads.[i]
                else transfer true i uploads.[i]
                if r.Target = RENDER_TARGET_BUFFER && (r.Bind &&& RENDER_BIND_VERTEX_BUFFER) <> 0 then
                    vertexUploadBytes <- vertexUploadBytes + int64 uploads.[i].Length
                    vertexUploadWrites <- vertexUploadWrites + 1
        // The driver zeroes every new texture that outlives this submission.
        for i = 0 to count-1 do
            if (fresh.[i] && resources.[i].Target <> RENDER_TARGET_BUFFER) || (retains && i = index) then
                let clear = renderInitialResourceClear deviceIds.[i] resources.[i]
                virgl_renderer_submit_cmd(clear, 1, clear.Length) |> check "initial clear"
        virgl_renderer_submit_cmd(commands, 1, commands.Length) |> check "submit"
        // Report the renderer of virglrenderer's current context, not the
        // system default. Hardware proof runs can require a specific renderer.
        let renderer = Marshal.PtrToStringAnsi(glGetString(0x1F01u))
        if not rendererReported then
            rendererReported <- true
            printfn "VirGL renderer: %s" renderer
        let expected = Environment.GetEnvironmentVariable("VIRGL_REQUIRE_RENDERER")
        if not (String.IsNullOrEmpty expected) && (isNull renderer || not (renderer.Contains(expected, StringComparison.OrdinalIgnoreCase))) then
            failwithf "Expected renderer containing %s" expected
        match result with
        | Some pixels -> transfer false index pixels
        | _ -> ()
        if retains then
            retained <- deviceIds.[index]
            created.Remove retained |> ignore
        for i = 0 to count-1 do
            if fresh.[i] then
                renderCacheCommit seam 0 resources.[i] deviceIds.[i] |> check "commit persistent resource"
                created.Remove deviceIds.[i] |> ignore
    finally
        virgl_renderer_context_destroy(1)
        for id in created do virgl_renderer_resource_unref id
    retained

let submit = Gpu1Submit(fun desc stream uploads rbIndex result ->
    submitNative desc stream uploads rbIndex (Some result) |> ignore)

// Ticket -> retained resource.
let images = System.Collections.Generic.Dictionary<int, int>()
let submitImage = Gpu1SubmitImage(fun desc stream uploads index ->
    let id = submitNative desc stream uploads index Option.None
    if index < 0 then 0
    else
        let ticket = 1001 + images.Count
        images.Add(ticket, id)
        ticket)

// Set to make the driver refuse the next release, leaving the texture intact.
let mutable refuseRelease = false
let mutable refusedKey = 0u
let releaseTexture = Gpu1ReleaseTexture(fun key ->
    if refuseRelease then
        refuseRelease <- false
        refusedKey <- key
        RENDER_ERR_FENCE_BUSY
    else renderCacheRelease seam 0 (int key) (fun id -> virgl_renderer_resource_unref id))

let callbacks = GCHandle.Alloc([|1n;0n;0n;0n;0n|], GCHandleType.Pinned)

// EGL contexts are thread-affine, and submissions arrive on the ring's worker.
// Gpu/1 keeps no renderer state between calls, so each call owns the renderer.
let submitOnWorker = Gpu1Submit(fun desc stream uploads rbIndex result ->
    virgl_renderer_init(1n,9,callbacks.AddrOfPinnedObject()) |> check "renderer init"
    try submit.Invoke(desc, stream, uploads, rbIndex, result)
    finally virgl_renderer_cleanup(1n))

/// Run an image-mode test in one renderer session, on this thread. Every device
/// must have released its persistent textures and buffer leases by the end of the test.
let withRenderer test =
    reads.Clear()
    vertexUploadBytes <- 0L
    vertexUploadWrites <- 0
    virgl_renderer_init(1n,9,callbacks.AddrOfPinnedObject()) |> check "renderer init"
    try
        test ()
        if livePersistent () <> 0 then failwithf "%d persistent textures were not released" (livePersistent ())
        if liveLeases () <> 0 then failwithf "%d buffer leases were not released" (liveLeases ())
    finally
        for id in images.Values do virgl_renderer_resource_unref id
        images.Clear()
        renderCacheDrop seam 0 (fun id -> virgl_renderer_resource_unref id) |> ignore
        virgl_renderer_cleanup(1n)

let unwrap = function Ok x -> x | Error e -> failwith e
