// Generate the RGCS command templates that d3d9.c holds and D3d9.fs encodes.
// Usage: dotnet fsi generate.fsx OUTPUT
//
// Every byte comes from Codec.encode. Patch offsets and enum tags are found by
// encoding a command again with one field changed, so neither this script nor
// the client knows the wire format.
#load "../../../../rbt-gpu/src/Core/RbtCompat.fs"
#load "../../../../rbt-gpu/src/Core/Ir.fs"
#load "../../../../rbt-gpu/src/Core/IrBinary.fs"
#load "../../../../rbt-gpu/src/Core/Device.fs"
#load "../../../../rbt-gpu/src/Render/Protocol.fs"
#load "../../../../rbt-gpu/src/Render/Codec.fs"

open System
open System.Collections.Generic
open System.IO
open System.Text
open Gpu.Ir
open Rbt.Gpu.Device
open Rbt.Gpu.Render
open Rbt.Gpu.Render.Protocol

let width, height = 320u, 200u
// All vertices of one frame, and the largest vertex buffer the graphics service allows
// (RENDER_MAX_VERTEX_BYTES). D3d9.fs has the same number as VertexCapacity.
let vertexBytes = 65536

// --- shaders: the private passthrough kernels of rbt-gpu/src/Core/ColorPass.fs

let vec4 = Vec(F32, 4)
let input index name : InputDecl = { Index = index; Ty = vec4; Name = name }
let color : OutputDecl = { Index = 0; Ty = vec4; Name = "color" }
let vertex : Kernel =
    { Name = "main"; Stage = Stage.Vertex; Inputs = [input 0 "position"; input 1 "color"]
      Outputs = [color]; Textures = []; Uniforms = []; Buffers = []; SharedBytes = 0; NextId = 4
      // The client has +Y up; the device viewport has row zero at the top.
      Body = { Instrs = [Instr.LoadInput(0, vec4, 0); Instr.LoadInput(1, vec4, 1)
                         Instr.Const(2, vec4, CVec [CF32 1.f; CF32 -1.f; CF32 1.f; CF32 1.f])
                         Instr.Bin(3, vec4, BinOp.Mul, 0, 2); Instr.StoreBuiltin(Builtin.Position, 3)
                         Instr.StoreOutput(0, 1); Instr.Return] } }
let fragment : Kernel =
    { vertex with
        Stage = Stage.Fragment; Inputs = [input 0 "color"]; NextId = 1
        Body = { Instrs = [Instr.LoadInput(0, vec4, 0); Instr.StoreOutput(0, 0); Instr.Return] } }

// --- templates ---------------------------------------------------------------

type Field =
    | Bits64
    | Bits32
    /// Tag table name and case count. The builder receives the case index.
    | Choice of string * int

let encode (commands: Command list) =
    match Codec.encode (List.toArray commands) with
    | Ok bytes -> bytes
    | Error message -> failwith message

let header = encode []
let body commands = (encode commands).[header.Length..]

let changed (a: byte[]) (b: byte[]) =
    if a.Length <> b.Length then failwith "A field changes the encoded length"
    [| for i in 0 .. a.Length - 1 do if a.[i] <> b.[i] then yield i |]

let output = StringBuilder()
let line (text: string) = output.Append(text).Append('\n') |> ignore
let tags = Dictionary<string, byte[]>()

let write name (bytes: byte[]) (patches: struct (int * int * int) list) commands =
    line $"static const BYTE {name}Bytes[] = {{"
    for row in Array.chunkBySize 24 bytes do line ("    " + String.Join(",", row) + ",")
    line "};"
    line $"static const struct Patch {name}Patches[] = {{"
    for struct (offset, argument, size) in patches do line $"    {{{offset}, {argument}, {size}}},"
    line "};"
    line $"enum {{ {name}Commands = {commands} }};"

let template name (fields: Field[]) (build: uint64[] -> Command list) =
    // Every byte of a sample is nonzero and differs from its probe.
    let sample seed field =
        match field with
        | Bits64 -> 0x0101010101010101UL * uint64 (seed: int)
        | Bits32 -> 0x01010101UL * uint64 seed
        | Choice _ -> 0UL
    let baseline = fields |> Array.mapi (fun i field -> sample (i + 1) field)
    let code = body (build baseline)
    let encodeWith i value = body (build (Array.updateAt i value baseline))
    let patches =
        [ for i in 0 .. fields.Length - 1 do
            let size, probe =
                match fields.[i] with
                | Bits64 -> 8, sample (i + 33) Bits64
                | Bits32 -> 4, sample (i + 33) Bits32
                | Choice _ -> 1, 1UL
            let target = encodeWith i probe
            let positions = changed code target
            if positions.Length = 0 || positions.Length % size <> 0 then failwith $"{name}: cannot locate field {i}"
            for run in Array.chunkBySize size positions do
                let at = run.[0]
                if run.[size - 1] <> at + size - 1 then failwith $"{name}: field {i} is not contiguous"
                match fields.[i] with
                | Choice(table, cases) ->
                    if positions.Length <> 1 then failwith $"{name}: choice {i} is not a single tag"
                    let values =
                        [| for case in 0 .. cases - 1 do
                            let encoded = encodeWith i (uint64 case)
                            if changed code encoded |> Array.exists (fun p -> p <> at) then
                                failwith $"{name}: choice {i} changes more than its tag"
                            yield encoded.[at] |]
                    match tags.TryGetValue table with
                    | true, known -> if known <> values then failwith $"{table}: inconsistent tags"
                    | _ -> tags.Add(table, values)
                | _ ->
                    if target.[at .. at + size - 1] <> (BitConverter.GetBytes probe).[.. size - 1] then
                        failwith $"{name}: field {i} is not a little-endian scalar"
                yield struct (at, i, size) ]
    write name code patches (build baseline).Length

let buffer id : GpuBuffer = { Id = id }
let texture id : GpuTexture = { Id = id }
let view id : GpuTextureView = { Id = id }
let shader id : GpuShaderModule = { Id = id }
let pipeline id : GpuRenderPipeline = { Id = id }
let commandBuffer id : GpuCommandBuffer = { Id = id }
let single (bits: uint64) = BitConverter.UInt32BitsToSingle(uint32 bits)

line "// Generated by generate.fsx from Rbt.Gpu.Render.Codec; do not edit."
line $"enum {{ GpuWidth = {width}, GpuHeight = {height}, GpuVertexBytes = {vertexBytes} }};"

// The count field of the stream header.
do
    let count = 257
    let probe = (encode (List.replicate count Command.BeginEncoder)).[.. header.Length - 1]
    let at = Array.head (changed header probe)
    if BitConverter.ToInt32(header, at) <> 0 || BitConverter.ToInt32(probe, at) <> count then
        failwith "Cannot locate the command count"
    write "Header" header [struct (at, 0, 4)] 0

// Handles are consecutive, in creation order.
line "enum { GpuColor, GpuColorView, GpuVertexShader, GpuFragmentShader, GpuHandles };"
let image format usage : TextureDescriptor =
    { Width = width; Height = height; DepthOrArrayLayers = 1u; MipLevelCount = 1u; Dimension = D2
      Format = format; Usage = TextureUsage.RenderAttachment ||| usage; Label = "" }
let whole : TextureViewDescriptor =
    { Format = Option.None; BaseMipLevel = 0u; MipLevelCount = 1u; BaseArrayLayer = 0u; ArrayLayerCount = 1u }
template "Setup" (Array.create 4 Bits64) (fun id ->
    let code kernel : ShaderModuleDescriptor = { Source = IrKernel kernel; Label = "" }
    // The host presents the color texture by copying from it.
    [ Command.CreateTexture(texture id.[0], image BGRA8Unorm TextureUsage.CopySrc)
      Command.CreateTextureView(view id.[1], texture id.[0], whole)
      Command.CreateShaderModule(shader id.[2], code vertex)
      Command.CreateShaderModule(shader id.[3], code fragment) ])

// Only for frames that use depth.
// depth texture, depth view
template "CreateDepth" [| Bits64; Bits64 |] (fun id ->
    [ Command.CreateTexture(texture id.[0], image Depth32Float TextureUsage.None)
      Command.CreateTextureView(view id.[1], texture id.[0], whole) ])

// The vertex buffer is created apart from Setup because it grows.
// vertex buffer, size
template "CreateVertices" [| Bits64; Bits64 |] (fun a ->
    let vertices : BufferDescriptor =
        { Size = a.[1]; Usage = BufferUsage.CopyDst ||| BufferUsage.Vertex; Label = "" }
    [ Command.CreateBuffer(buffer a.[0], vertices) ])
// vertex buffer
template "DestroyVertices" [| Bits64 |] (fun a -> [ Command.DestroyBuffer(buffer a.[0]) ])

// vertex buffer, offset
template "Upload" [| Bits64; Bits64 |] (fun a -> [ Command.WriteBuffer(buffer a.[0], a.[1], 0) ])

// color view, clear color?, R, G, B, A, then with depth: depth view, clear depth?, depth
let plainPassFields = [| Bits64; Choice("Load", 2); Bits32; Bits32; Bits32; Bits32 |]
let passFields = Array.append plainPassFields [| Bits64; Choice("Load", 2); Bits32 |]
let beginPass hasDepth (a: uint64[]) =
    let load value = if value = 0UL then LoadOp.Load else LoadOp.Clear
    let target : RenderPassColorAttachment =
        { View = view a.[0]; LoadOp = load a.[1]; StoreOp = StoreOp.Store
          ClearValue = { R = single a.[2]; G = single a.[3]; B = single a.[4]; A = single a.[5] } }
    let depth () : RenderPassDepthStencilAttachment =
        { View = view a.[6]; DepthLoadOp = load a.[7]; DepthStoreOp = StoreOp.Store; DepthClearValue = single a.[8]
          StencilLoadOp = LoadOp.Load; StencilStoreOp = StoreOp.Discard; StencilClearValue = 0u }
    let pass : RenderPassDescriptor =
        { ColorAttachments = [| target |]
          DepthStencilAttachment = (if hasDepth then Some(depth ()) else Option.None); Label = "" }
    Command.BeginRenderPass pass
template "FirstPass" passFields (fun a -> [ Command.BeginEncoder; beginPass true a ])
template "NextPass" passFields (fun a -> [ Command.EndRenderPass; beginPass true a ])
template "PlainFirstPass" plainPassFields (fun a -> [ Command.BeginEncoder; beginPass false a ])
template "PlainNextPass" plainPassFields (fun a -> [ Command.EndRenderPass; beginPass false a ])

// pipeline, vertex shader, fragment shader, D3DCULL - 1, D3DCOLORWRITEENABLE, then D3DBLEND - 1,
// D3DBLEND - 1, D3DBLENDOP - 1 for color and again for alpha, then with depth: D3DCMP, depth write?.
// Blending is always present: ONE, ZERO, ADD is the same as disabled.
let factors =
    [| BlendFactor.Zero; BlendFactor.One; BlendFactor.Src; BlendFactor.OneMinusSrc
       BlendFactor.SrcAlpha; BlendFactor.OneMinusSrcAlpha
       // The X8R8G8B8 back buffer has no alpha, so destination alpha reads as one.
       BlendFactor.One; BlendFactor.Zero
       BlendFactor.Dst; BlendFactor.OneMinusDst |]
let operations =
    [| BlendOperation.Add; BlendOperation.Subtract; BlendOperation.ReverseSubtract
       BlendOperation.Min; BlendOperation.Max |]
let culls = [| CullMode.None; CullMode.Back; CullMode.Front |]
let comparisons =
    [| CompareFunction.Always; CompareFunction.Never; CompareFunction.Less; CompareFunction.Equal
       CompareFunction.LessEqual; CompareFunction.Greater; CompareFunction.NotEqual
       CompareFunction.GreaterEqual; CompareFunction.Always |]
let plainPipelineFields =
    [| Bits64; Bits64; Bits64; Choice("Cull", culls.Length); Choice("Mask", 16)
       Choice("Factor", factors.Length); Choice("Factor", factors.Length); Choice("Op", operations.Length)
       Choice("Factor", factors.Length); Choice("Factor", factors.Length); Choice("Op", operations.Length) |]
let pipelineFields =
    Array.append plainPipelineFields [| Choice("Compare", comparisons.Length); Choice("Write", 2) |]
let createPipeline hasDepth (a: uint64[]) =
        let equation at : BlendComponent =
            { SrcFactor = factors.[int a.[at]]; DstFactor = factors.[int a.[at + 1]]
              Operation = operations.[int a.[at + 2]] }
        let blend : BlendState = { Color = equation 5; Alpha = equation 8 }
        let mask = LanguagePrimitives.EnumOfValue<uint32, ColorWriteMask>(uint32 a.[4])
        let attribute offset location : VertexAttribute =
            { Format = VertexFormat.Float32x4; Offset = offset; ShaderLocation = location }
        let layout : VertexBufferLayout =
            { ArrayStride = 32UL; StepMode = VertexStepMode.Vertex
              Attributes = [| attribute 0UL 0u; attribute 16UL 1u |] }
        let target : ColorTargetState = { Format = BGRA8Unorm; Blend = Some blend; WriteMask = mask }
        let depth () : DepthStencilState =
            { Format = Depth32Float; DepthCompare = comparisons.[int a.[11]]; DepthWriteEnabled = (a.[12] <> 0UL) }
        let desc : RenderPipelineDescriptor =
            { BindGroupLayouts = [||]; VertexShader = shader a.[1]; VertexEntryPoint = "main"
              VertexBuffers = [| layout |]; FragmentShader = Some (shader a.[2]); FragmentEntryPoint = "main"
              Targets = [| target |]
              Primitive = { Topology = PrimitiveTopology.TriangleList; FrontFace = FrontFace.CCW
                            CullMode = culls.[int a.[3]] }
              DepthStencil = (if hasDepth then Some(depth ()) else Option.None); Label = "" }
        [ Command.CreateRenderPipeline(pipeline a.[0], desc) ]
template "Pipeline" pipelineFields (createPipeline true)
template "PlainPipeline" plainPipelineFields (createPipeline false)

// pipeline, vertex buffer, offset, vertex count, viewport x, y, width, height, near, far
template "Draw"
    [| Bits64; Bits64; Bits64; Bits32; Bits32; Bits32; Bits32; Bits32; Bits32; Bits32 |] (fun a ->
    [ Command.SetRenderPipeline(pipeline a.[0])
      Command.SetVertexBuffer(0u, buffer a.[1], a.[2])
      Command.SetViewport(single a.[4], single a.[5], single a.[6], single a.[7], single a.[8], single a.[9])
      Command.Draw(uint32 a.[3], 1u, 0u, 0u) ])

// Ends the one batch that renders a frame: command buffer. The envelope, not a command, says
// what to present. Batches that only upload have no encoder and do not use this.
template "Flush" [| Bits64 |] (fun a ->
    [ Command.EndRenderPass
      Command.Finish(commandBuffer a.[0])
      Command.Submit [| commandBuffer a.[0] |] ])

for table in tags do
    let values = String.Join(",", table.Value)
    line $"static const BYTE {table.Key}Tags[] = {{{values}}};"

File.WriteAllText(Array.last fsi.CommandLineArgs, output.ToString())
