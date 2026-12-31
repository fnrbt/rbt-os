// dotnet fsi tests/texture-replay.fsx <trace>
//
// Replays the Render/1 frames recorded by the native D3D9 texture consumer against
// the real Render session and software device. Trace records, little-endian to EOF:
//   uint32 length > 0, then length bytes: one frame
//   uint32 0, uint64 view, uint64 sampler, uint32 AARRGGBB, uint32 firstProbeId:
//     sampling the recorded handles at this point must give exactly this solid color,
//     alpha included
//   uint32 0xffffffff, uint64 colorView, uint64 commandBufferId, uint32 AARRGGBB:
//     clear this render target to this color, without presenting
//
// Everything runs in trace order in one session. The provider requires handles to
// increase over a session, so the consumer reserves nine consecutive ones for each
// check, starting at firstProbeId, and the probe draw creates its objects with those.
// Likewise it reserves the command buffer of each clear.
#load "../../../../../rbt-gpu/src/Core/RbtCompat.fs" "../../../../../rbt-gpu/src/Core/Ir.fs" "../../../../../rbt-gpu/src/Core/IrBinary.fs" "../../../../../rbt-gpu/src/Core/Device.fs" "../../../../../rbt-gpu/src/Core/ColorPass.fs"
#load "../../../../../rbt-gpu/src/Software/Memory.fs" "../../../../../rbt-gpu/src/Software/Shader.fs" "../../../../../rbt-gpu/src/Software/Execution.fs" "../../../../../rbt-gpu/src/Software/Raster.fs" "../../../../../rbt-gpu/src/Software/SoftwareDevice.fs"
#load "../../../../../rbt-gpu/src/Render/Protocol.fs" "../../../../../rbt-gpu/src/Render/Codec.fs" "../../../../../rbt-gpu/src/Render/Client.fs" "../../../../../rbt-gpu/src/Render/Provider.fs" "../../../../../rbt-gpu/src/Render/Service.fs"

open System
open System.IO
open Gpu.Ir
open Rbt.Gpu.Device
open Rbt.Gpu.Render

// Device.CullMode.None shadows Option.None, so options are always qualified here.
type Cmd = Protocol.Command

let unwrap label = function Ok value -> value | Error message -> failwithf "%s: %s" label message

// --- probe draw ---------------------------------------------------------------

let vec n = Vec(F32, n)
let input index n name : InputDecl = { Index = index; Ty = vec n; Name = name }
let output n name : OutputDecl = { Index = 0; Ty = vec n; Name = name }

let vertexKernel : Kernel =
    { Name = "probe_vs"; Stage = Stage.Vertex
      Inputs = [ input 0 4 "pos"; input 1 2 "uv" ]; Outputs = [ output 2 "uv" ]
      Textures = []; Uniforms = []; Buffers = []; SharedBytes = 0; NextId = 2
      Body = { Instrs = [ Instr.LoadInput(0, vec 4, 0); Instr.LoadInput(1, vec 2, 1)
                          Instr.StoreBuiltin(Builtin.Position, 0); Instr.StoreOutput(0, 1); Instr.Return ] } }

let sampledTexture : TextureDecl = { Binding = 0; Name = "tex" }
let fragmentKernel : Kernel =
    { vertexKernel with
        Name = "probe_ps"; Stage = Stage.Fragment
        Inputs = [ input 0 2 "uv" ]; Outputs = [ output 4 "color" ]
        Textures = [ sampledTexture ]
        Body = { Instrs = [ Instr.LoadInput(0, vec 2, 0); Instr.SampleTexture(1, vec 4, 0, 0)
                            Instr.StoreOutput(0, 1); Instr.Return ] } }

/// One triangle covering the target, as position then UV. UV spans 0..1 across it.
let vertices : byte[] =
    let values =
        Array.concat
            [| [| -1.f; -1.f; 0.f; 1.f; 0.f; 0.f |]
               [| 3.f; -1.f; 0.f; 1.f; 2.f; 0.f |]
               [| -1.f; 3.f; 0.f; 1.f; 0.f; 2.f |] |]
    let bytes = Array.zeroCreate<byte> (values.Length * 4)
    Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length)
    bytes

[<Literal>]
let Size = 4u

/// A frame that draws the recorded view and sampler to a new target and presents it.
let probe view sampler (expected: uint32) (firstProbeId: uint32) : byte[] =
    // Creation order below must match the handle order. The consumer reserves exactly
    // these nine handles: keep its ProbeHandles equal to their number.
    let id (n: uint32) = uint64 firstProbeId + uint64 n
    let vertexBuffer : GpuBuffer = { Id = id 0u }
    let vertexShader : GpuShaderModule = { Id = id 1u }
    let fragmentShader : GpuShaderModule = { Id = id 2u }
    let layout : GpuBindGroupLayout = { Id = id 3u }
    let pipeline : GpuRenderPipeline = { Id = id 4u }
    let group : GpuBindGroup = { Id = id 5u }
    let target : GpuTexture = { Id = id 6u }
    let targetView : GpuTextureView = { Id = id 7u }
    let commandBuffer : GpuCommandBuffer = { Id = id 8u }

    let shader (kernel: Kernel) : ShaderModuleDescriptor = { Source = IrKernel kernel; Label = kernel.Name }
    let layoutEntry : BindGroupLayoutEntry =
        { Binding = 0u; Visibility = ShaderStage.Fragment; Type = BindingType.CombinedImageSampler }
    let layoutDesc : BindGroupLayoutDescriptor = { Entries = [| layoutEntry |]; Label = "probe" }
    let position : VertexAttribute = { Format = VertexFormat.Float32x4; Offset = 0UL; ShaderLocation = 0u }
    let uv : VertexAttribute = { Format = VertexFormat.Float32x2; Offset = 16UL; ShaderLocation = 1u }
    let vertexLayout : VertexBufferLayout =
        { ArrayStride = 24UL; StepMode = VertexStepMode.Vertex; Attributes = [| position; uv |] }
    let colorTarget : ColorTargetState =
        { Format = TextureFormat.BGRA8Unorm; Blend = Option.None; WriteMask = ColorWriteMask.All }
    let pipelineDesc : RenderPipelineDescriptor =
        { BindGroupLayouts = [| layout |]
          VertexShader = vertexShader; VertexEntryPoint = "main"; VertexBuffers = [| vertexLayout |]
          FragmentShader = Some fragmentShader; FragmentEntryPoint = "main"; Targets = [| colorTarget |]
          Primitive = { Topology = PrimitiveTopology.TriangleList; FrontFace = FrontFace.CCW; CullMode = CullMode.None }
          DepthStencil = Option.None; Label = "probe" }
    let groupEntry : BindGroupEntry =
        { Binding = 0u
          Resource = BindGroupResource.CombinedImageSamplerBinding(({ Id = view } : GpuTextureView), ({ Id = sampler } : GpuSampler)) }
    let groupDesc : BindGroupDescriptor = { Layout = layout; Entries = [| groupEntry |]; Label = "probe" }
    let targetDesc : TextureDescriptor =
        { Width = Size; Height = Size; DepthOrArrayLayers = 1u; MipLevelCount = 1u
          Dimension = TextureDimension.D2; Format = TextureFormat.BGRA8Unorm
          Usage = TextureUsage.RenderAttachment ||| TextureUsage.CopySrc; Label = "probe" }
    let viewDesc : TextureViewDescriptor =
        { Format = Option.None; BaseMipLevel = 0u; MipLevelCount = 1u; BaseArrayLayer = 0u; ArrayLayerCount = 1u }
    // Clear every channel far from the expected color, so an uncovered pixel cannot pass.
    let away shift = if (expected >>> shift) &&& 0xffu >= 128u then 0.f else 1.f
    let clear : Color4 = { R = away 16; G = away 8; B = away 0; A = away 24 }
    let attachment : RenderPassColorAttachment =
        { View = targetView; LoadOp = LoadOp.Clear; StoreOp = StoreOp.Store; ClearValue = clear }
    let passDesc : RenderPassDescriptor =
        { ColorAttachments = [| attachment |]; DepthStencilAttachment = Option.None; Label = "probe" }

    let commands =
        [| Cmd.CreateBuffer(
               vertexBuffer,
               { Size = uint64 vertices.Length; Usage = BufferUsage.Vertex ||| BufferUsage.CopyDst; Label = "probe" })
           Cmd.WriteBuffer(vertexBuffer, 0UL, 0)
           Cmd.CreateShaderModule(vertexShader, shader vertexKernel)
           Cmd.CreateShaderModule(fragmentShader, shader fragmentKernel)
           Cmd.CreateBindGroupLayout(layout, layoutDesc)
           Cmd.CreateRenderPipeline(pipeline, pipelineDesc)
           Cmd.CreateBindGroup(group, groupDesc)
           Cmd.CreateTexture(target, targetDesc)
           Cmd.CreateTextureView(targetView, target, viewDesc)
           Cmd.BeginEncoder
           Cmd.BeginRenderPass passDesc
           Cmd.SetRenderPipeline pipeline
           Cmd.SetBindGroup(0u, group)
           Cmd.SetVertexBuffer(0u, vertexBuffer, 0UL)
           Cmd.Draw(3u, 1u, 0u, 0u)
           Cmd.EndRenderPass
           Cmd.Finish commandBuffer
           Cmd.Submit [| commandBuffer |] |]
    // Service.encode takes the serial from the submission, not from the batch.
    let batch : Protocol.Batch =
        { Serial = 1UL; Commands = Codec.encode commands |> unwrap "probe commands"; Grants = [| vertices |] }
    Service.encode batch (uint32 target.Id) |> unwrap "probe frame"

/// A frame that clears the recorded color view to an AARRGGBB color and presents nothing.
let clearTarget (colorView: uint64) (commandBufferId: uint64) (argb: uint32) : byte[] =
    let commandBuffer : GpuCommandBuffer = { Id = commandBufferId }
    let channel shift = float32 ((argb >>> shift) &&& 0xffu) / 255.f
    let color : Color4 = { R = channel 16; G = channel 8; B = channel 0; A = channel 24 }
    let attachment : RenderPassColorAttachment =
        { View = { Id = colorView }; LoadOp = LoadOp.Clear; StoreOp = StoreOp.Store; ClearValue = color }
    let passDesc : RenderPassDescriptor =
        { ColorAttachments = [| attachment |]; DepthStencilAttachment = Option.None; Label = "clear" }
    let commands =
        [| Cmd.BeginEncoder
           Cmd.BeginRenderPass passDesc
           Cmd.EndRenderPass
           Cmd.Finish commandBuffer
           Cmd.Submit [| commandBuffer |] |]
    let batch : Protocol.Batch =
        { Serial = 1UL; Commands = Codec.encode commands |> unwrap "clear commands"; Grants = [||] }
    Service.encode batch 0u |> unwrap "clear frame" // 0: nothing to present

// --- replay -------------------------------------------------------------------

let runCheck (session: Service.Session) (serial: uint64) (number: int) (view: uint64) (sampler: uint64) (expected: uint32) firstProbeId =
    let label = sprintf "check %d (view %d, sampler %d)" number view sampler
    let frame = probe view sampler expected firstProbeId
    match session.Submit(serial, frame, frame.Length) |> unwrap (label + ": probe") with
    | Service.Bytes pixels ->
        if pixels.Length <> int (Size * Size * 4u) then failwithf "%s: got %d bytes" label pixels.Length
        for i in 0 .. pixels.Length / 4 - 1 do
            // BGRA bytes read as a little-endian word are AARRGGBB.
            let actual = BitConverter.ToUInt32(pixels, i * 4)
            if actual <> expected then
                failwithf "%s: pixel (%d,%d) is %08x, expected %08x" label (i % int Size) (i / int Size) actual expected
    | other -> failwithf "%s: expected pixels, got %A" label other

let run (path: string) =
    use stream = File.OpenRead path
    use reader = new BinaryReader(stream)
    let device = Rbt.Gpu.Software.SoftwareDevice.create () |> unwrap "software device"
    use session = new Service.Session(device, Option.None)
    let mutable serial = 1UL // Frames and probes share the session's serials.
    let mutable frames = 0
    let mutable checks = 0
    let mutable clears = 0
    while stream.Position < stream.Length do
        let at = stream.Position
        let length = reader.ReadUInt32()
        if length = 0u then
            let view = reader.ReadUInt64()
            let sampler = reader.ReadUInt64()
            let expected = reader.ReadUInt32()
            let firstProbeId = reader.ReadUInt32()
            checks <- checks + 1
            runCheck session serial checks view sampler expected firstProbeId
        elif length = UInt32.MaxValue then
            let colorView = reader.ReadUInt64()
            let commandBufferId = reader.ReadUInt64()
            let argb = reader.ReadUInt32()
            clears <- clears + 1
            let frame = clearTarget colorView commandBufferId argb
            session.Submit(serial, frame, frame.Length)
            |> unwrap (sprintf "clear %d (view %d) at offset %d" clears colorView at)
            |> ignore
        else
            if uint64 length > uint64 Service.MaxFrameBytes then failwithf "Frame at offset %d: length %u is too large" at length
            let bytes = reader.ReadBytes(int length)
            if bytes.Length <> int length then failwithf "Frame at offset %d: truncated" at
            frames <- frames + 1
            session.Submit(serial, bytes, bytes.Length) |> unwrap (sprintf "frame %d at offset %d" frames at) |> ignore
        serial <- serial + 1UL
    if frames = 0 then failwith "Trace has no frames"
    if checks = 0 then failwith "Trace has no checks"
    if clears = 0 then failwith "Trace has no target clears"
    printfn "PASS: %d frames, %d target clears, %d texture checks" frames clears checks

match fsi.CommandLineArgs with
| [| _; path |] -> run path
| _ ->
    eprintfn "usage: dotnet fsi tests/texture-replay.fsx <trace>"
    exit 2
