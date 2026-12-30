/// Draws one triangle with the unmodified Khronos cube shaders and checks its pixels.
/// Any refusal or mismatch raises. Nothing here opens a device or falls back to another.
///
/// The caller loads Rbt.Gpu.Core, Rbt.Gpu.Render and SpirV.fs first, then:
///   #load "Cube.fsx"
///   Cube.run send "<directory of cube.vert.inc and cube.frag.inc>"
/// send passes a serial and a frame to GpuWorker.dispatch, on a new accelerated session
/// that has had no request yet. It returns the readback, or no bytes on plain success.
module Cube

open System
open System.IO
open System.Text.RegularExpressions
open Rbt.Gpu.Device // CullMode.None shadows Option.None.
open Rbt.Gpu.Render

module P = Rbt.Gpu.Render.Portable
type private Cmd = Protocol.Command

let private ok label = function Ok x -> x | Error e -> failwithf "cube %s: %s" label e

let private size = 16
let private pixelBytes = 4 * size * size

/// The words of a glslang .inc file, as little-endian bytes.
let private readInc dir name : byte[] =
    [| for word in Regex.Matches(File.ReadAllText(Path.Combine(dir, name)), @"\b0x[0-9a-fA-F]{8}\b") do
           let value = Convert.ToUInt32(word.Value, 16)
           for shift in 0 .. 8 .. 24 -> byte (value >>> shift) |]

/// Every instruction of a block, including those in nested blocks.
let rec private allInstrs (block: Gpu.Ir.Block) : Gpu.Ir.Instr list =
    [ for instr in block.Instrs do
          yield instr
          match instr with
          | Gpu.Ir.Instr.If(_, thenBlock, elseBlock) ->
              yield! allInstrs thenBlock
              yield! allInstrs elseBlock
          | Gpu.Ir.Instr.Loop body -> yield! allInstrs body
          | _ -> () ]

let private isMatrixOp = function
    | Gpu.Ir.Instr.MatrixTimesVector _ -> true
    | _ -> false

/// mat4 * vec4, with one operand per column.
let private isMat4Op = function
    | Gpu.Ir.Instr.MatrixTimesVector(_, Gpu.Ir.Ty.Vec(Gpu.Ir.ScalarTy.F32, 4), columns, _) -> Seq.length columns = 4
    | _ -> false

/// The module's canonical RGIR, once its stage and matrix ops are checked. All of its
/// matrix ops must be mat4 * vec4 in the top-level body, and there must be matrixOps of them.
let private checkedIr label stage matrixOps (desc: ShaderModuleDescriptor) : byte[] =
    let kernel =
        match desc.Source with
        | ShaderModuleSource.IrKernel kernel -> kernel
        | ShaderModuleSource.IrBytes _ -> failwithf "cube %s: not decoded" label
    if kernel.Stage <> stage then failwithf "cube %s: decoded as %A" label kernel.Stage
    let total = allInstrs kernel.Body |> List.filter isMatrixOp |> List.length
    let topLevel = kernel.Body.Instrs |> Seq.filter isMat4Op |> Seq.length
    if total <> matrixOps || topLevel <> matrixOps then
        failwithf "cube %s: %d matrix ops, %d of them top-level mat4 * vec4; expected %d" label total topLevel matrixOps
    Gpu.IrBinary.encode kernel

/// The canonical RGIR of shaderFrame's two modules, in order.
let private shaderIr label (commands: Protocol.Command[]) : byte[] * byte[] =
    match commands with
    | [| Cmd.CreateShaderModule(v, vertex); Cmd.CreateShaderModule(f, fragment) |] when v.Id = 1UL && f.Id = 2UL ->
        checkedIr (label + " vertex") Gpu.Ir.Stage.Vertex 1 vertex,
        checkedIr (label + " fragment") Gpu.Ir.Stage.Fragment 0 fragment
    | _ -> failwithf "cube %s: expected vertex module 1, then fragment module 2" label

/// Decodes a shader frame as the worker does, then passes the result through the strict,
/// RGIR-only codec, which must keep both kernels byte for byte. Only reads the frame.
let private requireShaders (shaders: byte[]) =
    let struct (batch, _) = Service.decode 1UL shaders shaders.Length |> ok "shader frame"
    let decoded = Codec.decodeWithShaders Option.None (Some SpirV.decode) batch.Commands |> ok "SPIR-V decode"
    let strict = Codec.encode decoded |> Result.bind Codec.decode |> ok "strict roundtrip"
    let vertex, fragment = shaderIr "SPIR-V" decoded
    let strictVertex, strictFragment = shaderIr "strict" strict
    if strictVertex <> vertex then failwith "cube vertex: RGIR changed in the strict roundtrip"
    if strictFragment <> fragment then failwith "cube fragment: RGIR changed in the strict roundtrip"

let private frame (serial: uint32) commands grants : byte[] =
    let batch: Protocol.Batch = { Serial = uint64 serial; Commands = commands; Grants = grants }
    Service.encode batch 0u |> ok "frame"

/// Raw SPIR-V, as shaders 1 and 2. Codec.encode would accept only RGIR.
let private shaderFrame vertex fragment =
    let write data =
        let w = P.newWriter data
        P.beginCommands w 2
        P.createShader w 1L vertex
        P.createShader w 2L fragment
        w
    let length = (write [||]).At // The first pass only measures.
    frame 1u (write (Array.zeroCreate length)).Data [||]

/// Render binds a fixed, bounded window, vec4<u32>[256], for a runtime-indexed Uniform.
/// The buffer and its binding must cover all of it, however short the shader's block is.
let private uniformWindow = 4096

/// std140: mat4 MVP at float 0, vec4 position[36] at 16, vec4 attr[36] at 160.
/// These 1216 bytes are followed by zeros up to uniformWindow.
let private uniforms : byte[] =
    let floats = Array.zeroCreate<float32> 304
    for i in 0 .. 3 do floats[5 * i] <- 1f // Identity
    [ -0.75f, -0.75f; 0.75f, -0.75f; 0f, 0.75f ]
    |> List.iteri (fun i (x, y) ->
        Array.blit [| x; y; 0.25f; 1f |] 0 floats (16 + 4 * i) 4
        Array.blit [| 0.5f; 0.5f; 0f; 0f |] 0 floats (160 + 4 * i) 4)
    let bytes = Array.zeroCreate<byte> uniformWindow
    Buffer.BlockCopy(floats, 0, bytes, 0, 4 * floats.Length)
    bytes

let private texel = [| 220uy; 64uy; 0uy; 255uy |] // RGBA

let private drawFrame () =
    // From shaderFrame. New handles ascend in creation order after them.
    let vertexShader: GpuShaderModule = { Id = 1UL }
    let fragmentShader: GpuShaderModule = { Id = 2UL }
    let ubo: GpuBuffer = { Id = 3UL }
    let staging: GpuBuffer = { Id = 4UL }
    let image: GpuTexture = { Id = 5UL }
    let target: GpuTexture = { Id = 6UL }
    let imageView: GpuTextureView = { Id = 7UL }
    let targetView: GpuTextureView = { Id = 8UL }
    let sampler: GpuSampler = { Id = 9UL }
    let layout: GpuBindGroupLayout = { Id = 10UL }
    let group: GpuBindGroup = { Id = 11UL }
    let pipeline: GpuRenderPipeline = { Id = 12UL }
    let commandBuffer: GpuCommandBuffer = { Id = 13UL }

    let side = uint32 size
    let buffer handle bytes usage = Cmd.CreateBuffer(handle, { Size = uint64 (bytes: int); Usage = usage; Label = "" })
    let texture handle extent format usage =
        Cmd.CreateTexture(
            handle,
            { Width = extent; Height = extent; DepthOrArrayLayers = 1u; MipLevelCount = 1u
              Dimension = D2; Format = format; Usage = usage; Label = "" })
    let view handle source =
        Cmd.CreateTextureView(
            handle, source,
            { Format = Option.None; BaseMipLevel = 0u; MipLevelCount = 1u; BaseArrayLayer = 0u; ArrayLayerCount = 1u })
    let samplerDesc: SamplerDescriptor =
        { AddressModeU = ClampToEdge; AddressModeV = ClampToEdge; AddressModeW = ClampToEdge
          MagFilter = Nearest; MinFilter = Nearest; MipmapFilter = Nearest
          MaxAnisotropy = 1f; Compare = Option.None }
    let layoutDesc: BindGroupLayoutDescriptor =
        { Label = ""
          Entries =
            [| { Binding = 0u; Visibility = ShaderStage.Vertex; Type = UniformBuffer }
               { Binding = 1u; Visibility = ShaderStage.Fragment; Type = CombinedImageSampler } |] }
    let groupDesc: BindGroupDescriptor =
        { Layout = layout; Label = ""
          Entries =
            [| { Binding = 0u; Resource = BufferBinding(ubo, 0UL, uint64 uniforms.Length) }
               { Binding = 1u; Resource = CombinedImageSamplerBinding(imageView, sampler) } |] }
    let colorTarget: ColorTargetState = { Format = BGRA8Unorm; Blend = Option.None; WriteMask = ColorWriteMask.All }
    let pipelineDesc: RenderPipelineDescriptor =
        { BindGroupLayouts = [| layout |]
          VertexShader = vertexShader; VertexEntryPoint = "main"; VertexBuffers = [||]
          FragmentShader = Some fragmentShader; FragmentEntryPoint = "main"; Targets = [| colorTarget |]
          Primitive = { Topology = TriangleList; FrontFace = CCW; CullMode = CullMode.None }
          DepthStencil = Option.None; Label = "" }
    let attachment: RenderPassColorAttachment =
        { View = targetView; LoadOp = Clear; StoreOp = Store; ClearValue = { R = 0f; G = 0f; B = 1f; A = 1f } }
    let passDesc: RenderPassDescriptor =
        { ColorAttachments = [| attachment |]; DepthStencilAttachment = Option.None; Label = "" }

    let commands: Protocol.Command[] =
        [| buffer ubo uniforms.Length (BufferUsage.Uniform ||| BufferUsage.CopyDst)
           buffer staging pixelBytes BufferUsage.CopyDst
           texture image 1u RGBA8Unorm (TextureUsage.TextureBinding ||| TextureUsage.CopyDst)
           texture target side BGRA8Unorm (TextureUsage.RenderAttachment ||| TextureUsage.CopySrc)
           view imageView image
           view targetView target
           Cmd.CreateSampler(sampler, samplerDesc)
           Cmd.CreateBindGroupLayout(layout, layoutDesc)
           Cmd.CreateBindGroup(group, groupDesc)
           Cmd.CreateRenderPipeline(pipeline, pipelineDesc)
           Cmd.WriteBuffer(ubo, 0UL, 0) // Grant 0
           Cmd.WriteTexture(image, 1, 4u, 1u, 1u) // Grant 1
           Cmd.BeginEncoder
           Cmd.PrepareSampledTexture image
           Cmd.BeginRenderPass passDesc
           Cmd.SetRenderPipeline pipeline
           Cmd.SetBindGroup(0u, group)
           Cmd.SetViewport(0f, 0f, float32 size, float32 size, 0f, 1f)
           Cmd.SetScissorRect(0u, 0u, side, side)
           Cmd.Draw(3u, 1u, 0u, 0u)
           Cmd.EndRenderPass
           Cmd.CopyTextureToBuffer(target, 0u, 0u, side, side, staging, 0UL, 4u * side)
           Cmd.Finish commandBuffer
           Cmd.Submit [| commandBuffer |]
           Cmd.ReadBuffer(staging, 0UL, pixelBytes) |]
    frame 2u (Codec.encode commands |> ok "commands") [| uniforms; texel |]

/// cube.frag, worked out here for the triangle's BGRA. +Y is down and Z is constant, so
/// cross(dFdx, dFdy) points to +Z and the light is lightDir.z. It scales alpha as well,
/// which stays linear. The result is about 0, 117, 205, 180.
let private lit : int[] =
    let linear i = 0.707 * float texel[i] / 255.0
    let srgb x = if x <= 0.0031308 then x * 12.92 else 1.055 * Math.Pow(x, 1.0 / 2.4) - 0.055
    [| srgb (linear 2); srgb (linear 1); srgb (linear 0); linear 3 |]
    |> Array.map (fun x -> int (Math.Round(255.0 * x)))

let private blue = [| 255; 0; 0; 255 |] // BGRA

let private checkPixels (data: byte[]) =
    if data.Length <> pixelBytes then failwithf "cube draw: %d readback bytes, expected %d" data.Length pixelBytes
    let check label x y tolerance (expected: int[]) =
        let actual = Array.init 4 (fun i -> int data[4 * (y * size + x) + i])
        if Array.exists2 (fun a e -> abs (a - e) > tolerance) actual expected then
            failwithf "cube %s (%d, %d): BGRA %A, expected %A within %d" label x y actual expected tolerance
    check "center" (size / 2) (size / 2) 2 lit
    // The border, and both sides of the apex, which are inside only if Y is flipped.
    let last = size - 1
    for i in 0 .. last do
        for x, y in [ i, 0; i, last; 0, i; last, i ] do check "exterior" x y 0 blue
    for x in [ 2; 13 ] do check "exterior" x 13 0 blue

/// Requests 1 and 2 of the session: the shaders, then everything else and the readback.
let run (send: uint32 -> byte[] -> byte[]) (dir: string) : unit =
    let vertex, fragment = readInc dir "cube.vert.inc", readInc dir "cube.frag.inc"
    let shaders = shaderFrame vertex fragment
    requireShaders shaders
    let created = send 1u shaders // Still the original SPIR-V.
    if created.Length <> 0 then failwithf "cube shaders: unexpected %d byte readback" created.Length
    send 2u (drawFrame ()) |> checkPixels
