// Host only: submits identical Render/1 frames to the software device and a physical Vulkan GPU,
// and checks every pixel against a barycentric oracle. See test.sh.
#load "Replay.fsx"
#if !RBT_VULKAN
#load "Frontends/SpirVReader.fs"
#endif
#load "Render/Portable.fs" "../../posix/graphics/Shaders.fs"

open System
open System.IO
open Rbt.Gpu.Device
open Rbt.Gpu.Render

// Device.CullMode.None shadows Option.None, so options are always qualified here.
type Cmd = Protocol.Command

let ensure label condition = if not condition then failwith label
let ok label = function Ok value -> value | Error message -> failwithf "%s: %s" label message

// --- shaders ------------------------------------------------------------------

/// A vertex and fragment RGIR pair. YUp is whether clip y = 1 is the top row, as on GL's
/// default surface. VertexUniforms is the content of the vertex block at binding 0, if any.
type Shaders =
    { Name: string
      YUp: bool
      Vertex: byte[]
      Fragment: byte[]
      VertexUniforms: byte[] option }

let vec4 = Gpu.Ir.Ty.Vec(Gpu.Ir.ScalarTy.F32, 4)
let uniformBlock = 0, 0, Gpu.Ir.Ty.Vec(Gpu.Ir.ScalarTy.U32, 4) // Set, binding and type

let checkKernel label stage inputs outputs uniforms (bytes: byte[]) : unit =
    let kernel: Gpu.Ir.Kernel = Gpu.IrBinary.decode bytes |> ok label
    Gpu.Ir.Validate.kernel kernel |> ok label
    ensure $"{label}: wrong stage {kernel.Stage}" (kernel.Stage = stage)
    ensure $"{label}: wrong inputs {kernel.Inputs}" ([ for i in kernel.Inputs -> i.Index, i.Ty ] = inputs)
    ensure $"{label}: wrong outputs {kernel.Outputs}" ([ for o in kernel.Outputs -> o.Index, o.Ty ] = outputs)
    ensure $"{label}: wrong uniforms {kernel.Uniforms}"
        ([ for u in kernel.Uniforms -> u.Set, u.Binding, u.Ty ] = uniforms)
    ensure $"{label}: unexpected resources" (kernel.Buffers.IsEmpty && kernel.Textures.IsEmpty)

/// The attributes are at locations 0 and 1, and the varying links the stages at slot 0.
let checkShaders (shaders: Shaders) : Shaders =
    let uniforms = if shaders.VertexUniforms.IsSome then [ uniformBlock ] else []
    checkKernel $"{shaders.Name} vertex" Gpu.Ir.Stage.Vertex [ 0, vec4; 1, vec4 ] [ 0, vec4 ] uniforms shaders.Vertex
    checkKernel $"{shaders.Name} fragment" Gpu.Ir.Stage.Fragment [ 0, vec4 ] [ 0, vec4 ] [] shaders.Fragment
    shaders

let decodeSpirV (bytes: byte[]) : Result<Gpu.Ir.Kernel, string> =
#if RBT_VULKAN
    SpirV.decode bytes
#else
    if bytes.Length % 4 <> 0 then Error $"{bytes.Length} bytes are not whole words"
    else
        let words: uint32[] = Array.zeroCreate (bytes.Length / 4)
        System.Buffer.BlockCopy(bytes, 0, words, 0, bytes.Length)
        Gpu.SpirVReader.decode words
#endif

/// Loads the triangle.{vert,frag}.{glsl,spv} files written by fixtures.sh.
let loadShaders (directory: string) : Shaders list =
    let path name = Path.Combine(directory, name)
    let compile vertex name =
        match PosixShaders.compile vertex (File.ReadAllText(path name)) with
        | Some code -> code
        | Option.None -> failwithf "%s: GLSL was rejected" name
    let translate name =
        File.ReadAllBytes(path name) |> decodeSpirV |> ok name |> Gpu.IrBinary.encode

    let vertex, fragment = compile true "triangle.vert.glsl", compile false "triangle.frag.glsl"
    ensure $"attributes are {vertex.Position}, {vertex.Color}" (vertex.Position = "aPos" && vertex.Color = "aCol")
    ensure $"varyings are {vertex.Varying}, {fragment.Varying}"
        (vertex.Varying = "vCol" && fragment.Varying = vertex.Varying)
    let uniforms =
        match PosixShaders.linkUniforms vertex fragment with
        | Some uniforms -> uniforms
        | Option.None -> failwith "GLSL uniforms did not link"
    // PosixShaders converts GL clip space to the renderer's; Vulkan SPIR-V is already in it.
    [ for name, framebuffer in [ "GLSL surface", false; "GLSL framebuffer", true ] do
          PosixShaders.orient uniforms framebuffer
          // A copy, because the next orientation changes the words in place.
          let block = uniforms.Vertex |> Array.collect (fun (word: int) -> BitConverter.GetBytes word)
          checkShaders
              { Name = name; YUp = not framebuffer
                Vertex = vertex.Kernel; Fragment = fragment.Kernel; VertexUniforms = Some block }
      checkShaders
          { Name = "SPIR-V"; YUp = false
            Vertex = translate "triangle.vert.spv"; Fragment = translate "triangle.frag.spv"
            VertexUniforms = Option.None } ]

// --- scenes -------------------------------------------------------------------

let size = 64
let stride = size * 4
let background = [| 19uy; 71uy; 169uy; 229uy |] // Different in every channel

/// Clip x, y and color. The first scene is the triangle of host_gpu_c_test.c.
let first =
    [| -0.5f, -0.5f, [| 1f; 0f; 0f; 0.5f |]
       0.5f, -0.5f, [| 0f; 1f; 0f; 0.5f |]
       0.0f, 0.5f, [| 0f; 0f; 1f; 0.5f |] |]
/// Moved by whole pixels, with the colors rotated.
let second =
    first |> Array.mapi (fun i (x, y, _) ->
        let _, _, color = first[(i + 1) % 3]
        x + 0.25f, y + 0.125f, color)

/// Expected RGBA channels in 0..255, unrounded, in top-down rows; and the covered pixel count.
let oracle (yUp: bool) (vertices: (float32 * float32 * float32[])[]) : float[] * int =
    let half = float size / 2.
    let corner i =
        let x, y, color = vertices[i]
        let down = if yUp then -(float y) else float y
        (float x + 1.) * half, (down + 1.) * half, color
    let ax, ay, colorA = corner 0
    let bx, by, colorB = corner 1
    let cx, cy, colorC = corner 2
    let inline edge x0 y0 x1 y1 px py : float = (x1 - x0) * (py - y0) - (y1 - y0) * (px - x0)
    let area = edge ax ay bx by cx cy
    let expected: float[] = Array.zeroCreate (stride * size)
    let mutable covered = 0
    for y in 0 .. size - 1 do
        for x in 0 .. size - 1 do
            let px, py = float x + 0.5, float y + 0.5
            let a = edge bx by cx cy px py / area
            let b = edge cx cy ax ay px py / area
            let c = edge ax ay bx by px py / area
            let least = min a (min b c)
            if abs least <= 1e-6 then failwithf "oracle: edge tie at (%d,%d)" x y
            let inside = least > 0.
            if inside then covered <- covered + 1
            for channel in 0 .. 3 do
                expected[y * stride + x * 4 + channel] <-
                    if inside then
                        255. * (a * float (colorA[channel]) + b * float (colorB[channel]) + c * float (colorC[channel]))
                    else float (background[channel])
    expected, covered

// --- frames -------------------------------------------------------------------

type Case =
    { Name: string
      Draw: byte[]
      Release: byte[]
      Stale: byte[]
      Expected: float[]
      Covered: int }

let frame commands grants : byte[] =
    let batch: Protocol.Batch =
        { Serial = 1UL; Commands = Codec.encode commands |> ok "commands"; Grants = grants }
    Service.encode batch 0u |> ok "frame"

let idle = frame [| Cmd.WaitIdle |] [||]

/// Wire ids increase across every kind of object and all cases of a session.
let mutable lastId = 0UL
let fresh () =
    lastId <- lastId + 1UL
    lastId

/// The vertex uniform block's objects.
type UniformObjects =
    { Size: uint64
      Buffer: GpuBuffer
      GroupLayout: GpuBindGroupLayout
      Group: GpuBindGroup }

let buildCase (shaders: Shaders) scene vertices : Case =
    let name = $"{shaders.Name}, {scene}"
    let expected, covered = oracle shaders.YUp vertices
    ensure $"{name}: the triangle covers nothing" (covered > 0)
    let data =
        vertices
        |> Array.collect (fun (x, y, color) -> Array.append [| x; y; 0f; 1f |] color)
        |> Array.collect (fun (value: float32) -> BitConverter.GetBytes value)
    let side = uint32 size
    let vertexBuffer: GpuBuffer = { Id = fresh () }
    let readback: GpuBuffer = { Id = fresh () }
    let target: GpuTexture = { Id = fresh () }
    let view: GpuTextureView = { Id = fresh () }
    let vertex: GpuShaderModule = { Id = fresh () }
    let fragment: GpuShaderModule = { Id = fresh () }
    /// Zero or one, so that every use below is a loop.
    let uniforms: UniformObjects[] =
        Option.toArray shaders.VertexUniforms
        |> Array.map (fun block ->
            let buffer: GpuBuffer = { Id = fresh () }
            let groupLayout: GpuBindGroupLayout = { Id = fresh () }
            let group: GpuBindGroup = { Id = fresh () }
            { Size = uint64 block.Length; Buffer = buffer; GroupLayout = groupLayout; Group = group })
    let pipeline:GpuRenderPipeline = { Id = fresh () }
    let commandBuffer: GpuCommandBuffer = { Id = fresh () }

    let layout: VertexBufferLayout =
        { ArrayStride = 32UL
          StepMode = VertexStepMode.Vertex
          Attributes =
            [| { Format = VertexFormat.Float32x4; Offset = 0UL; ShaderLocation = 0u }
               { Format = VertexFormat.Float32x4; Offset = 16UL; ShaderLocation = 1u } |] }
    let colorTarget: ColorTargetState =
        { Format = RGBA8Unorm; Blend = Option.None; WriteMask = ColorWriteMask.All }
    let pipelineDesc: RenderPipelineDescriptor =
        { BindGroupLayouts = [| for u in uniforms -> u.GroupLayout |]
          VertexShader = vertex; VertexEntryPoint = "main"; VertexBuffers = [| layout |]
          FragmentShader = Some fragment; FragmentEntryPoint = "main"; Targets = [| colorTarget |]
          Primitive = { Topology = TriangleList; FrontFace = CCW; CullMode = CullMode.None }
          DepthStencil = Option.None; Label = name }
    let clear channel = float32 (background[channel]) / 255f
    let attachment: RenderPassColorAttachment =
        { View = view; LoadOp = Clear; StoreOp = Store
          ClearValue = { R = clear 0; G = clear 1; B = clear 2; A = clear 3 } }
    let pass: RenderPassDescriptor =
        { ColorAttachments = [| attachment |]; DepthStencilAttachment = Option.None; Label = name }

    let draw =
        [| Cmd.CreateBuffer(
               vertexBuffer,
               { Size = uint64 data.Length; Usage = BufferUsage.Vertex ||| BufferUsage.CopyDst; Label = "vertices" })
           Cmd.CreateBuffer(
               readback,
               { Size = uint64 (stride * size); Usage = BufferUsage.CopySrc ||| BufferUsage.CopyDst; Label = "readback" })
           Cmd.CreateTexture(
               target,
               { Width = side; Height = side; DepthOrArrayLayers = 1u; MipLevelCount = 1u; Dimension = D2
                 Format = RGBA8Unorm; Usage = TextureUsage.RenderAttachment ||| TextureUsage.CopySrc; Label = "target" })
           Cmd.CreateTextureView(
               view, target,
               { Format = Option.None; BaseMipLevel = 0u; MipLevelCount = 1u; BaseArrayLayer = 0u; ArrayLayerCount = 1u })
           Cmd.CreateShaderModule(vertex, { Source = IrBytes shaders.Vertex; Label = "vertex" })
           Cmd.CreateShaderModule(fragment, { Source = IrBytes shaders.Fragment; Label = "fragment" })
           for u in uniforms do
               Cmd.CreateBuffer(
                   u.Buffer,
                   { Size = u.Size; Usage = BufferUsage.Uniform ||| BufferUsage.CopyDst; Label = "uniforms" })
               Cmd.CreateBindGroupLayout(
                   u.GroupLayout,
                   { Entries = [| { Binding = 0u; Visibility = ShaderStage.Vertex; Type = UniformBuffer } |]
                     Label = "uniforms" })
               Cmd.CreateBindGroup(
                   u.Group,
                   { Layout = u.GroupLayout
                     Entries = [| { Binding = 0u; Resource = BufferBinding(u.Buffer, 0UL, u.Size) } |]
                     Label = "uniforms" })
           Cmd.CreateRenderPipeline(pipeline, pipelineDesc)
           Cmd.DestroyShaderModule vertex
           Cmd.DestroyShaderModule fragment
           Cmd.WriteBuffer(vertexBuffer, 0UL, 0)
           for u in uniforms do
               Cmd.WriteBuffer(u.Buffer, 0UL, 1)
           Cmd.BeginEncoder
           Cmd.BeginRenderPass pass
           Cmd.SetRenderPipeline pipeline
           for u in uniforms do
               Cmd.SetBindGroup(0u, u.Group)
           Cmd.SetVertexBuffer(0u, vertexBuffer, 0UL)
           Cmd.Draw(3u, 1u, 0u, 0u)
           Cmd.EndRenderPass
           Cmd.CopyTextureToBuffer(target, 0u, 0u, side, side, readback, 0UL, uint32 stride)
           Cmd.Finish commandBuffer
           // Only the recording keeps these alive until it is submitted.
           Cmd.DestroyBuffer vertexBuffer
           Cmd.DestroyRenderPipeline pipeline
           for u in uniforms do
               Cmd.DestroyBindGroup u.Group
               Cmd.DestroyBindGroupLayout u.GroupLayout
               Cmd.DestroyBuffer u.Buffer
           Cmd.DestroyTextureView view
           Cmd.DestroyTexture target
           Cmd.Submit [| commandBuffer |]
           Cmd.ReadBuffer(readback, 0UL, stride * size) |]
    { Name = name
      Draw = frame draw (Array.append [| data |] (Option.toArray shaders.VertexUniforms))
      Release = frame [| Cmd.DestroyBuffer readback |] [||]
      Stale = frame [| Cmd.ReadBuffer(readback, 0UL, 4) |] [||]
      Expected = expected
      Covered = covered }

// --- checks -------------------------------------------------------------------

/// Compares every channel of both images with the oracle and with each other. No difference
/// may exceed one UNORM8 step.
let compare (case: Case) (software: byte[]) (hardware: byte[]) : unit =
    let mutable softwareDelta = 0.
    let mutable hardwareDelta = 0.
    let mutable deviceDelta = 0
    for i in 0 .. case.Expected.Length - 1 do
        let expected, reference, actual = case.Expected[i], int (software[i]), int (hardware[i])
        let bySoftware = abs (float reference - expected)
        let byHardware = abs (float actual - expected)
        let byDevice = abs (actual - reference)
        if bySoftware > 1. || byHardware > 1. || byDevice > 1 then
            failwithf "%s: pixel (%d,%d) channel %c: oracle %.3f, software %d, hardware %d"
                case.Name (i % stride / 4) (i / stride) ("RGBA"[i % 4]) expected reference actual
        softwareDelta <- max softwareDelta bySoftware
        hardwareDelta <- max hardwareDelta byHardware
        deviceDelta <- max deviceDelta byDevice
    printfn "%s: %d pixels, %d covered; max delta software/oracle %.3f, hardware/oracle %.3f, hardware/software %d"
        case.Name (size * size) case.Covered softwareDelta hardwareDelta deviceDelta

/// Runs every case in lockstep in one session per device, ending with a use after destroy.
let run (directory: string) : unit =
    let cases =
        [| for shaders in loadShaders directory do
               buildCase shaders "first draw" first
               buildCase shaders "second draw" second |]
    Replay.withDevices (fun submit ->
        let unexpected label software hardware =
            let outcome = function
                | Ok(bytes: byte[]) -> $"returned {bytes.Length} bytes"
                | Error message -> $"failed: {message}"
            failwithf "%s: software %s; hardware %s" label (outcome software) (outcome hardware)
        /// Both devices accept the frame and return this many bytes.
        let accepted label length bytes =
            match submit bytes with
            | Ok software, Ok hardware when software.Length = length && hardware.Length = length -> software, hardware
            | software, hardware -> unexpected label software hardware
        /// Both devices reject the frame for this reason.
        let refused label (reason: string) bytes =
            match submit bytes with
            | Error software, Error hardware when software.Contains reason && hardware.Contains reason -> ()
            | software, hardware -> unexpected label software hardware
        for case in cases do
            accepted case.Name (stride * size) case.Draw ||> compare case
            accepted $"{case.Name} release" 0 case.Release |> ignore
        accepted "idle" 0 idle |> ignore
        refused "read of a destroyed buffer" "stale" (Array.last cases).Stale
        refused "idle after failure" "session closed" idle)
    printfn "PASS (host only): %d draws on each device, stale read refused, sessions stayed closed" cases.Length

let status =
    try
        match List.ofArray fsi.CommandLineArgs with
        | _ :: "--replay" :: (_ :: _ as paths) -> List.iter Replay.capture paths
        | [ _; directory ] -> run directory
        | _ -> failwith "usage: Conformance.fsx FIXTURES | --replay PATH [PATH ...]"
        0
    with error ->
        eprintfn "FAIL (host only): %O" error
        1

exit status
