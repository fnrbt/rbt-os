// dotnet fsi --exec Replay.fsx FRAMES OUTDIR
//
// Replays captured Render/1 frames (each a uint32 length and that many bytes) in two
// persistent sessions: the software device, and VirglDevice over Gpu1Transport in the
// production image mode, with the host's libvirglrenderer.so.1 behind the OS seam's
// validation. Only exported images are read back. Writes to OUTDIR:
//   N.software.bgra, N.virgl.bgra   the session's bytes for zero-based present N
//   index.tsv                       present, serial, end offset in FRAMES, width, height
//   renderer.txt                    the host's GL_RENDERER
#load "../../../rbt-gpu/src/Core/Ir.fs" "../../../rbt-gpu/src/Core/IrBinary.fs" "../../../rbt-gpu/src/Core/Device.fs"
#load "../../../rbt-gpu/src/Frontends/DxbcFormat.fs" "../../../rbt-gpu/src/Frontends/DxbcAlu.fs" "../../../rbt-gpu/src/Frontends/DxbcReader.fs"
#load "../../../rbt-gpu/src/Frontends/D3D9Format.fs" "../../../rbt-gpu/src/Frontends/D3D9Alu.fs" "../../../rbt-gpu/src/Frontends/D3D9Reader.fs"
#load "../../../rbt-gpu/src/Software/Memory.fs" "../../../rbt-gpu/src/Software/Shader.fs" "../../../rbt-gpu/src/Software/Execution.fs" "../../../rbt-gpu/src/Software/Raster.fs" "../../../rbt-gpu/src/Software/SoftwareDevice.fs"
#load "../../../rbt-gpu/src/Render/Protocol.fs" "../../../rbt-gpu/src/Render/Codec.fs" "../../../rbt-gpu/src/Render/Client.fs" "../../../rbt-gpu/src/Render/Provider.fs" "../../../rbt-gpu/src/Render/Service.fs"
#load "../../../rbt-gpu/src/Backends/Virgl.fs" "../../../rbt-gpu/src/Backends/VirglDevice.fs" "../../../rbt-gpu/src/Backends/VirglGpu1.fs"
#load "../../services/graphics/DirectDxbc.fs" "../../services/graphics/gpu_render_seam.fs"

open System
open System.IO
open System.Runtime.InteropServices
open GpuRenderSeam
open Rbt.Gpu.Device // CullMode.None shadows Option.None.
open Rbt.Gpu.Render
open Rbt.Gpu.Virgl
open Rbt.Gpu.VirglGpu1

[<Literal>]
let lib = "libvirglrenderer.so.1"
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
let unwrap = function Ok value -> value | Error message -> failwith message

let transfer write id width height (data: byte[]) =
    let pin = GCHandle.Alloc(data, GCHandleType.Pinned)
    try
        let box = [| 0; 0; 0; width; height; 1 |]
        let iov = [| pin.AddrOfPinnedObject(); nativeint data.Length |]
        let stride = data.Length / height
        if write then virgl_renderer_transfer_write_iov(id, 1, 0, stride, data.Length, box, 0L, iov, 1) |> check "upload"
        else virgl_renderer_transfer_read_iov(id, 1, 0, stride, data.Length, box, 0L, iov, 1) |> check "readback"
    finally pin.Free()

/// Upload a cube's six packed faces. A cube is never read back.
let uploadCube id side (data: byte[]) =
    let stride = side * 4
    let layerStride = side * stride
    if int64 data.Length <> 6L * int64 layerStride then failwith "Invalid cube upload length"
    let pin = GCHandle.Alloc(data, GCHandleType.Pinned)
    try
        let iov = [| pin.AddrOfPinnedObject(); nativeint data.Length |]
        for face in 0 .. 5 do
            let box = [| 0; 0; face; side; side; 1 |]
            virgl_renderer_transfer_write_iov(id, 1, 0, stride, layerStride, box, int64 face * int64 layerStride, iov, 1) |> check "cube upload"
    finally pin.Free()

/// The driver's side of Gpu/1 image mode: planning, stream rewriting and persistent
/// textures by the OS seam, then virglrenderer. A ticket is the retained image's
/// device ID, which the caller must unref. EGL contexts are thread-affine, so this
/// must run on the thread that initialized the renderer. reportRenderer is called
/// while the submission's context is current.
let createTransport (reportRenderer: string -> unit) =
    let thread = Environment.CurrentManagedThreadId
    let table = renderTableCreate 1
    renderGrantCache table 0 |> check "grant persistent textures"
    let lastDeviceId = ref 0
    let nextDeviceId () =
        lastDeviceId.Value <- lastDeviceId.Value + 1
        lastDeviceId.Value
    let submit = Gpu1SubmitImage(fun desc stream uploads imageIndex ->
        if Environment.CurrentManagedThreadId <> thread then failwith "VirGL submission left the renderer's thread"
        let count = uploads.Length
        if desc.Length <> 9 * count then failwith "Invalid descriptor count"
        let resources =
            Array.init count (fun i ->
                let word k = int desc.[9 * i + k]
                let resource: RenderUser3dResource =
                    { ClientResId = word 0; Target = word 1; Format = word 2; Bind = word 3; Width = word 4
                      Height = word 5; ByteSize = word 6; UploadOffset = word 7; UploadBytes = word 8 }
                if resource.UploadBytes <> uploads.[i].Length then failwith "Invalid upload length"
                resource)
        let uploadLength = uploads |> Array.sumBy (fun data -> int64 data.Length)
        let struct (status, _) =
            renderPlanUser3d table 0 resources uploadLength (-1) imageIndex (Array.zeroCreate count)
        check "OS resource validation" status
        // Persistent textures keep their device resource across contexts.
        let known = resources |> Array.map (fun r -> renderCacheDevice table 0 (renderCacheKey r))
        let fresh = Array.init count (fun i -> known.[i] = 0 && renderCacheKey resources.[i] <> 0)
        let deviceIds = known |> Array.map (fun id -> if id <> 0 then id else nextDeviceId ())
        let commands = Array.zeroCreate<int> stream.Length
        renderValidateAndRewriteStream (Array.map int stream) resources deviceIds commands |> check "OS packet validation"

        virgl_renderer_context_create(1, 3, "RBT") |> check "create context"
        // Destroyed with the context, except what a successful submission keeps.
        let temporary = ResizeArray<int>()
        try
            for i in 0 .. count - 1 do
                let r = resources.[i]
                let id = deviceIds.[i]
                if known.[i] = 0 then
                    // As in the driver, the compositor can sample an exported image.
                    // It also clears a new persistent cube's faces as render targets.
                    let cube = r.Target = RENDER_TARGET_CUBE
                    let bind =
                        if i = imageIndex then r.Bind ||| RENDER_BIND_SAMPLER_VIEW
                        elif cube && fresh.[i] then r.Bind ||| RENDER_BIND_RENDER_TARGET
                        else r.Bind
                    let layers = if cube then 6 else 1
                    let args = [| id; r.Target; renderVirglFormat r.Format; bind; r.Width; r.Height; 1; layers; 0; 0; 0 |]
                    virgl_renderer_resource_create(args, 0n, 0) |> check "create resource"
                    temporary.Add id
                virgl_renderer_ctx_attach_resource(1, id)
                if uploads.[i].Length > 0 then
                    if r.Target = RENDER_TARGET_CUBE then uploadCube id r.Width uploads.[i]
                    else transfer true id r.Width r.Height uploads.[i]
            // The driver zeroes every new texture that outlives its submission.
            for i in 0 .. count - 1 do
                if fresh.[i] || i = imageIndex then
                    let clear = renderInitialResourceClear deviceIds.[i] resources.[i]
                    virgl_renderer_submit_cmd(clear, 1, clear.Length) |> check "initial clear"
            virgl_renderer_submit_cmd(commands, 1, commands.Length) |> check "submit"
            reportRenderer (Marshal.PtrToStringAnsi(glGetString 0x1F01u))
            for i in 0 .. count - 1 do
                if fresh.[i] then
                    renderCacheCommit table 0 resources.[i] deviceIds.[i] |> check "keep persistent texture"
                    temporary.Remove deviceIds.[i] |> ignore
            if imageIndex < 0 then 0
            else
                temporary.Remove deviceIds.[imageIndex] |> ignore
                deviceIds.[imageIndex]
        finally
            virgl_renderer_context_destroy(1)
            for id in temporary do virgl_renderer_resource_unref id)
    let release = Gpu1ReleaseTexture(fun key ->
        renderCacheRelease table 0 (int key) (fun id -> virgl_renderer_resource_unref id))
    Gpu1Transport(submit, release)

/// Read an exported image as top-down BGRA8, in a context of its own, and free it.
let readImage (image: int) (d: TextureDescriptor) : byte[] =
    try
        let swapRedBlue =
            match d.Format with
            | BGRA8Unorm | BGRA8UnormSrgb -> false
            | RGBA8Unorm | RGBA8UnormSrgb -> true
            | format -> failwithf "Cannot read back a presented %A texture" format
        let pixels = Array.zeroCreate<byte> (int d.Width * int d.Height * 4)
        virgl_renderer_context_create(1, 3, "RBT") |> check "create readback context"
        try
            virgl_renderer_ctx_attach_resource(1, image)
            transfer false image (int d.Width) (int d.Height) pixels
        finally virgl_renderer_context_destroy(1)
        if swapRedBlue then
            for i in 0 .. 4 .. pixels.Length - 4 do Array.Reverse(pixels, i, 3)
        pixels
    finally virgl_renderer_resource_unref image

/// Returns the number of frames and presents.
let replay (stream: FileStream) (outDir: string) (index: StreamWriter) =
    let rendererPath = Path.Combine(outDir, "renderer.txt")
    File.Delete rendererPath // From an earlier run.
    let renderer = ref ""
    let reportRenderer name =
        if renderer.Value = "" then
            if String.IsNullOrEmpty name then failwith "The host reported no GL_RENDERER"
            renderer.Value <- name
            let line = "host GL_RENDERER: " + name
            printfn "%s" line
            File.WriteAllText(rendererPath, line + "\n")

    use software =
        new Service.Session(unwrap (Rbt.Gpu.Software.SoftwareDevice.create ()), Option.None, decodeDxbc = DirectDxbc.decode)
    // The last exported image's pixels, width and height.
    let exported = ref (struct (Array.empty<byte>, 0u, 0u))
    let device = new VirglDevice(createTransport reportRenderer)
    let exportImage (texture: GpuTexture) (descriptor: TextureDescriptor) (_: uint64) : Result<uint64, string> =
        try
            let image = device.ExportImage texture
            exported.Value <- struct (readImage image descriptor, descriptor.Width, descriptor.Height)
            Ok(uint64 image)
        with error -> Error error.Message
    use virgl = new Service.Session(device, Some exportImage, decodeDxbc = DirectDxbc.decode)
    use reader = new BinaryReader(stream, Text.Encoding.UTF8, true)
    let mutable serial = 0UL
    let mutable presents = 0

    while stream.Position < stream.Length do
        serial <- serial + 1UL
        let start = stream.Position
        let mutable stage = "input"
        let mutable presenting = false
        try
            let length = reader.ReadUInt32()
            if uint64 length > uint64 Service.MaxFrameBytes then failwithf "Frame of %u bytes is too large" length
            let frame = reader.ReadBytes(int length)
            if frame.Length <> int length then failwith "Truncated frame"
            let struct (_, presentId) = Service.decode serial frame frame.Length |> unwrap
            presenting <- presentId <> 0UL
            let prefix = Path.Combine(outDir, string presents)
            let write name (pixels: byte[]) = File.WriteAllBytes(prefix + "." + name + ".bgra", pixels)

            // Without a present, Bytes is a buffer readback, which is not compared.
            stage <- "software"
            let struct (output, width, height) = software.SubmitWithExtent(serial, frame, frame.Length) |> unwrap
            match output with
            | Service.Bytes pixels when presenting -> write "software" pixels
            | Service.Image _ -> failwith "Unexpected exported image"
            | Service.Done when presenting -> failwith "Present returned no pixels"
            | _ -> ()

            stage <- "virgl"
            match virgl.Submit(serial, frame, frame.Length) |> unwrap with
            | Service.Image _ when presenting ->
                let struct (pixels, w, h) = exported.Value
                if w <> width || h <> height then failwithf "Presented %ux%u, but software presented %ux%u" w h width height
                write "virgl" pixels
            | Service.Image _ -> failwith "Unexpected exported image"
            | _ when presenting -> failwith "Present exported no image"
            | _ -> ()

            if presenting then
                stage <- "output"
                index.Write(sprintf "%d\t%d\t%d\t%d\t%d\n" presents serial stream.Position width height)
                index.Flush()
                presents <- presents + 1
        with error ->
            let present = (if presenting then "present " else "before present ") + string presents
            raise (Exception(sprintf "%s: serial %d, frame offset %d, %s: %s" stage serial start present error.Message, error))

    if presents = 0 then failwithf "No presents in %d frames" serial
    if renderer.Value = "" then failwith "No frame reached the VirGL renderer"
    serial, presents

let run (framesPath: string) (outDir: string) =
    use stream = File.OpenRead framesPath
    Directory.CreateDirectory outDir |> ignore
    use index = new StreamWriter(Path.Combine(outDir, "index.tsv"))
    // Version 1 callbacks without fence or GL context hooks; flags are EGL | surfaceless.
    let callbacks = GCHandle.Alloc([| 1n; 0n; 0n; 0n; 0n |], GCHandleType.Pinned)
    try
        virgl_renderer_init(1n, 9, callbacks.AddrOfPinnedObject()) |> check "renderer init"
        // One renderer for the whole replay. Both sessions close before its cleanup.
        try replay stream outDir index
        finally virgl_renderer_cleanup(1n)
    finally callbacks.Free()

match fsi.CommandLineArgs with
| [| _; framesPath; outDir |] ->
    try
        let frames, presents = run framesPath outDir
        printfn "Replayed %d frames, %d presents, on software and virgl" frames presents
    with error ->
        eprintfn "FAIL: %s" error.Message
        exit 1
| _ ->
    eprintfn "usage: dotnet fsi --exec Replay.fsx FRAMES OUTDIR"
    exit 2
