// Generate the Render/1 frame for the in-guest 3D probe (opt/fsc/render-scene).
//
//   dotnet fsi scripts/render_probe_3d.fsx OUTPUT
//
// The frame draws two overlapping indexed triangles with a depth buffer and a
// uniform tint, then reads the 320x240 BGRA8 target back through a buffer. It
// presents nothing (id zero). It is written only after the real provider has
// run it on the software device and the result has passed every check below.
#load "../../rbt-gpu/src/Core/Ir.fs" "../../rbt-gpu/src/Core/IrBinary.fs" "../../rbt-gpu/src/Core/Device.fs" "../../rbt-gpu/src/Core/ColorPass.fs"
#load "../../rbt-gpu/src/Software/Memory.fs" "../../rbt-gpu/src/Software/Shader.fs" "../../rbt-gpu/src/Software/Execution.fs" "../../rbt-gpu/src/Software/Raster.fs" "../../rbt-gpu/src/Software/SoftwareDevice.fs"
#load "../../rbt-gpu/src/Render/Protocol.fs" "../../rbt-gpu/src/Render/Codec.fs" "../../rbt-gpu/src/Render/Client.fs" "../../rbt-gpu/src/Render/Provider.fs" "../../rbt-gpu/src/Render/Service.fs"

open System
open System.Collections.Generic
open System.IO
open System.Reflection
open Gpu.Ir
open Rbt.Gpu
open Rbt.Gpu.Device
open Rbt.Gpu.Render

// Device.CullMode.None shadows Option.None, so options are always qualified here.
type Cmd = Protocol.Command

// These three match the consumer, gfxRunVirgl3dProbe in services/graphics/gpu_main.fs.
let width = 320u
let height = 240u
let maxSceneBytes = 65536

let ensure label condition = if not condition then failwith label
let unwrap label = function Ok value -> value | Error message -> failwithf "%s: %s" label message

// --- scene ----------------------------------------------------------------------

let vec n = Vec(F32, n)
let vertexKernel : Kernel =
    { Name = "probe3d_vs"; Stage = Stage.Vertex
      Inputs = [ { Index = 0; Ty = vec 4; Name = "position" }; { Index = 1; Ty = vec 4; Name = "color" } ]
      Outputs = [ { Index = 0; Ty = vec 4; Name = "color" } ]
      Uniforms = []; Buffers = []; Textures = []; SharedBytes = 0; NextId = 2
      Body = { Instrs = [ Instr.LoadInput(0, vec 4, 0); Instr.LoadInput(1, vec 4, 1)
                          Instr.StoreBuiltin(Builtin.Position, 0); Instr.StoreOutput(0, 1); Instr.Return ] } }
let fragmentKernel : Kernel =
    { vertexKernel with
        Name = "probe3d_fs"; Stage = Stage.Fragment
        Inputs = [ { Index = 0; Ty = vec 4; Name = "color" } ]
        Uniforms = [ { Set = 0; Binding = 0; Ty = vec 4; Name = "tint" } ]
        NextId = 3
        Body = { Instrs = [ Instr.LoadInput(0, vec 4, 0); Instr.LoadUniform(1, vec 4, 0, 0)
                            Instr.Bin(2, vec 4, BinOp.Mul, 0, 1); Instr.StoreOutput(0, 2); Instr.Return ] } }

// x, y, z, w, r, g, b, a. The near triangle comes first, so without a depth
// test the far one would overwrite it.
let vertices =
    [| -0.55f; -0.55f; 0.2f; 1.f;  1.f; 1.f; 0.f; 1.f
       0.55f; -0.55f; 0.2f; 1.f;  1.f; 1.f; 0.f; 1.f
       0.f; 0.65f; 0.2f; 1.f;  1.f; 1.f; 0.f; 1.f
       -0.85f; 0.75f; 0.8f; 1.f;  0.f; 1.f; 1.f; 1.f
       0.85f; 0.75f; 0.8f; 1.f;  0.f; 1.f; 1.f; 1.f
       0.f; -0.85f; 0.8f; 1.f;  0.f; 1.f; 1.f; 1.f |]
let indices = [| 0us; 1us; 2us; 3us; 4us; 5us |]
let sceneTint = [| 1.f; 0.5f; 1.f; 1.f |]

let toBytes (values: Array) =
    let bytes = Array.zeroCreate<byte> (Buffer.ByteLength values)
    Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length)
    bytes

type Scene =
    { Commands: Cmd[]
      Grants: byte[][]
      /// Destroys everything the scene leaves alive. A readback must end its batch,
      /// so this has to be a second one.
      Release: Cmd[] }

let scene (depthCompare: CompareFunction) (tint: float32[]) : Scene =
    let mutable last = 0UL
    let id () =
        last <- last + 1UL
        last
    let color : GpuTexture = { Id = id () }
    let depth : GpuTexture = { Id = id () }
    let colorView : GpuTextureView = { Id = id () }
    let depthView : GpuTextureView = { Id = id () }
    let vertexBuffer : GpuBuffer = { Id = id () }
    let indexBuffer : GpuBuffer = { Id = id () }
    let uniformBuffer : GpuBuffer = { Id = id () }
    let readback : GpuBuffer = { Id = id () }
    let vertexShader : GpuShaderModule = { Id = id () }
    let fragmentShader : GpuShaderModule = { Id = id () }
    let layout : GpuBindGroupLayout = { Id = id () }
    let group : GpuBindGroup = { Id = id () }
    let pipeline : GpuRenderPipeline = { Id = id () }
    let commandBuffer : GpuCommandBuffer = { Id = id () }

    let texture handle format usage label =
        Cmd.CreateTexture(handle, { Width = width; Height = height; DepthOrArrayLayers = 1u; MipLevelCount = 1u
                                    Dimension = D2; Format = format; Usage = usage; Label = label })
    let view handle texture =
        Cmd.CreateTextureView(handle, texture, { Format = Option.None; BaseMipLevel = 0u; MipLevelCount = 1u
                                                 BaseArrayLayer = 0u; ArrayLayerCount = 1u })
    let buffer handle size usage label =
        Cmd.CreateBuffer(handle, { Size = uint64 size; Usage = usage ||| BufferUsage.CopyDst; Label = label })
    let shader handle (kernel: Kernel) =
        Cmd.CreateShaderModule(handle, { Source = IrBytes(Gpu.IrBinary.encode kernel); Label = kernel.Name })
    let grants = [| toBytes vertices; toBytes indices; toBytes tint |]
    let row = width * 4u
    let pixels = int (row * height)
    { Grants = grants
      Commands =
        [| texture color BGRA8Unorm (TextureUsage.RenderAttachment ||| TextureUsage.CopySrc) "probe3d color"
           texture depth Depth32Float TextureUsage.RenderAttachment "probe3d depth"
           view colorView color
           view depthView depth
           buffer vertexBuffer grants.[0].Length BufferUsage.Vertex "probe3d vertices"
           buffer indexBuffer grants.[1].Length BufferUsage.Index "probe3d indices"
           buffer uniformBuffer grants.[2].Length BufferUsage.Uniform "probe3d tint"
           buffer readback pixels BufferUsage.None "probe3d readback"
           Cmd.WriteBuffer(vertexBuffer, 0UL, 0)
           Cmd.WriteBuffer(indexBuffer, 0UL, 1)
           Cmd.WriteBuffer(uniformBuffer, 0UL, 2)
           shader vertexShader vertexKernel
           shader fragmentShader fragmentKernel
           Cmd.CreateBindGroupLayout(
               layout,
               { Entries = [| { Binding = 0u; Visibility = ShaderStage.Fragment; Type = UniformBuffer } |]
                 Label = "probe3d" })
           Cmd.CreateBindGroup(
               group,
               { Layout = layout; Label = "probe3d"
                 Entries = [| { Binding = 0u
                                Resource = BufferBinding(uniformBuffer, 0UL, uint64 grants.[2].Length) } |] })
           Cmd.CreateRenderPipeline(
               pipeline,
               { BindGroupLayouts = [| layout |]
                 VertexShader = vertexShader; VertexEntryPoint = "main"
                 FragmentShader = Some fragmentShader; FragmentEntryPoint = "main"
                 VertexBuffers =
                   [| { ArrayStride = 32UL; StepMode = VertexStepMode.Vertex
                        Attributes = [| { Format = Float32x4; Offset = 0UL; ShaderLocation = 0u }
                                        { Format = Float32x4; Offset = 16UL; ShaderLocation = 1u } |] } |]
                 Targets = [| { Format = BGRA8Unorm; Blend = Option.None; WriteMask = ColorWriteMask.All } |]
                 Primitive = { Topology = TriangleList; FrontFace = CCW; CullMode = CullMode.None }
                 DepthStencil = Some { Format = Depth32Float; DepthWriteEnabled = true; DepthCompare = depthCompare }
                 Label = "probe3d" })
           Cmd.BeginEncoder
           Cmd.BeginRenderPass
               { ColorAttachments =
                   [| { View = colorView; LoadOp = Clear; StoreOp = Store
                        ClearValue = { R = 0.08f; G = 0.12f; B = 0.22f; A = 1.f } } |]
                 DepthStencilAttachment =
                   Some { View = depthView; DepthLoadOp = Clear; DepthStoreOp = Discard; DepthClearValue = 1.f
                          StencilLoadOp = Clear; StencilStoreOp = Discard; StencilClearValue = 0u }
                 Label = "probe3d" }
           Cmd.SetRenderPipeline pipeline
           Cmd.SetBindGroup(0u, group)
           Cmd.SetVertexBuffer(0u, vertexBuffer, 0UL)
           Cmd.SetIndexBuffer(indexBuffer, Uint16, 0UL)
           Cmd.SetViewport(0.f, 0.f, float32 width, float32 height, 0.f, 1.f)
           Cmd.SetScissorRect(0u, 0u, width, height)
           Cmd.DrawIndexed(uint32 indices.Length, 1u, 0u, 0, 0u)
           Cmd.EndRenderPass
           Cmd.CopyTextureToBuffer(color, 0u, 0u, width, height, readback, 0UL, row)
           Cmd.Finish commandBuffer
           Cmd.Submit [| commandBuffer |]
           Cmd.ReadBuffer(readback, 0UL, pixels) |]
      Release =
        [| Cmd.DestroyRenderPipeline pipeline
           Cmd.DestroyBindGroup group
           Cmd.DestroyBindGroupLayout layout
           Cmd.DestroyShaderModule fragmentShader
           Cmd.DestroyShaderModule vertexShader
           Cmd.DestroyBuffer readback
           Cmd.DestroyBuffer uniformBuffer
           Cmd.DestroyBuffer indexBuffer
           Cmd.DestroyBuffer vertexBuffer
           Cmd.DestroyTextureView depthView
           Cmd.DestroyTextureView colorView
           Cmd.DestroyTexture depth
           Cmd.DestroyTexture color
           Cmd.WaitIdle |] }

let encodeStream commands = Codec.encode commands |> unwrap "commands"
let frameOf (stream: byte[]) (grants: byte[][]) : byte[] =
    // The serial travels beside the frame, so the frame is the same for any serial.
    let batch : Protocol.Batch = { Serial = 1UL; Commands = stream; Grants = grants }
    Service.encode batch 0u |> unwrap "frame"
let frame commands grants = frameOf (encodeStream commands) grants

// --- software device with a ledger of live objects ---------------------------------

/// Forwards to a real device and records which objects the backend still holds.
[<AllowNullLiteral>]
type Ledger() =
    inherit DispatchProxy()
    member val Device = Unchecked.defaultof<IGpuDevice> with get, set
    member val Live = HashSet<string * uint64>() with get
    member val Created = 0 with get, set
    member val Disposals = 0 with get, set

    static member Id(value: obj) = value.GetType().GetProperty("Id").GetValue value :?> uint64

    override this.Invoke(target: MethodInfo, args: obj[]) : obj =
        let result =
            try target.Invoke(this.Device, args)
            with :? TargetInvocationException as error -> raise error.InnerException
        let add kind (handle: obj) =
            this.Created <- this.Created + 1
            ensure "The device reused a live handle" (this.Live.Add((kind, Ledger.Id handle)))
        match target.Name with
        | "Dispose" -> this.Disposals <- this.Disposals + 1
        | "CreateCommandEncoder" -> ()
        | "CreateShaderModule" ->
            match result :?> Result<GpuShaderModule, string> with
            | Ok handle -> add "ShaderModule" handle
            | Error _ -> ()
        | "CreateRenderPipeline" ->
            match result :?> Result<GpuRenderPipeline, string> with
            | Ok handle -> add "RenderPipeline" handle
            | Error _ -> ()
        | name when name.StartsWith "Create" -> add (name.Substring 6) result
        | name when name.StartsWith "Destroy" ->
            ensure "The provider destroyed an unknown handle" (this.Live.Remove((name.Substring 7, Ledger.Id args.[0])))
        | _ -> ()
        result

/// Run f on a fresh session, close it, and check that the device went with it.
let withSession (f: Service.Session -> Ledger -> 'a) : 'a =
    let device = DispatchProxy.Create<IGpuDevice, Ledger>()
    let ledger = box device :?> Ledger
    ledger.Device <- Software.SoftwareDevice.create () |> unwrap "software device"
    let session = new Service.Session(device, Option.None)
    let result =
        try f session ledger
        finally (session :> IDisposable).Dispose()
    ensure "The session did not dispose its device exactly once" (ledger.Disposals = 1)
    result

let submit (session: Service.Session) serial (bytes: byte[]) = session.SubmitWithExtent(serial, bytes, bytes.Length)

// --- checks ------------------------------------------------------------------------

/// Render on a fresh session, then release every object. Returns the BGRA8 readback.
let render (scene: Scene) : byte[] =
    withSession (fun session ledger ->
        let pixels =
            match submit session 1UL (frame scene.Commands scene.Grants) with
            // A buffer readback has no extent. Only a present would have one.
            | Ok(struct (Service.Bytes data, 0u, 0u)) -> data
            | other -> failwithf "Expected a plain readback, got %A" other
        ensure "Wrong readback length" (pixels.Length = int (width * height * 4u))
        ensure "Unexpected number of backend objects" (ledger.Created = scene.Release.Length - 1)
        ensure "The scene released an object early" (ledger.Live.Count = ledger.Created)
        match submit session 2UL (frame scene.Release [||]) with
        | Ok(struct (Service.Done, _, _)) -> ()
        | other -> failwithf "Release failed: %A" other
        ensure (sprintf "Leaked backend objects: %A" (Seq.toList ledger.Live)) (ledger.Live.Count = 0)
        pixels)

/// The five acceptance pixels, as in the guest.
let samples = [ "clear", 10, 10; "center", 160, 120; "nearTop", 100, 70; "farL", 80, 190; "farR", 240, 190 ]
let check label (pixels: byte[]) (expected: int list) =
    for (name, x, y), rgb in List.zip samples expected do
        let actual = BitConverter.ToInt32(pixels, (y * int width + x) * 4)
        let near shift = abs (((actual >>> shift) &&& 255) - ((rgb >>> shift) &&& 255)) <= 4
        printfn "%s %s (%d,%d)=%06x" label name x y (actual &&& 0xffffff)
        ensure (sprintf "%s: %s should be %06x" label name rgb) (near 16 && near 8 && near 0)

let refuse label (reason: string) (bytes: byte[]) =
    withSession (fun session ledger ->
        match submit session 1UL bytes with
        | Error message when message.Contains reason -> ()
        | other -> failwithf "%s: expected a refusal with \"%s\", got %A" label reason other
        // Commands are validated before any of them reaches the device.
        ensure (label + ": the device was touched") (ledger.Created = 0)
        ensure (label + ": the session stayed open") (Result.isError (submit session 2UL (frame [| Cmd.WaitIdle |] [||]))))
    printfn "PASS: %s refused" label

let output =
    match fsi.CommandLineArgs with
    | [| _; path |] -> Path.GetFullPath path
    | _ -> failwith "usage: dotnet fsi scripts/render_probe_3d.fsx OUTPUT"

let good = scene Less sceneTint
let bytes = frame good.Commands good.Grants
ensure "The frame does not fit the guest reader" (bytes.Length <= maxSceneBytes && bytes.Length % 4 = 0)

check "scene" (render good) [ 0x141f38; 0xff8000; 0xff8000; 0x0080ff; 0x0080ff ]
printfn "PASS: acceptance pixels"

// Each control changes one input, so the pixels above depend on that input.
check "white tint" (render (scene Less [| 1.f; 1.f; 1.f; 1.f |])) [ 0x141f38; 0xffff00; 0xffff00; 0x00ffff; 0x00ffff ]
check "no depth test" (render (scene Always sceneTint)) [ 0x141f38; 0x0080ff; 0xff8000; 0x0080ff; 0x0080ff ]
printfn "PASS: uniform and depth controls"
printfn "PASS: every backend object released"

// The first opcode follows the 12-byte stream header.
let badOpcode = encodeStream good.Commands
badOpcode.[12] <- 0xffuy
badOpcode.[13] <- 0xffuy
refuse "bad opcode" "unknown opcode 65535" (frameOf badOpcode good.Grants)

let unmapped : GpuTexture = { Id = 99UL }
let badHandle =
    good.Commands |> Array.map (function
        | Cmd.CreateTextureView(view, _, d) -> Cmd.CreateTextureView(view, unmapped, d)
        | command -> command)
refuse "unmapped handle" "Unknown, stale or wrong-kind handle" (frame badHandle good.Grants)

let partial = output + ".tmp"
File.WriteAllBytes(partial, bytes)
File.Move(partial, output, true)
printfn "PASS: wrote %s (%d bytes, sha256 %s)" output bytes.Length
    (Convert.ToHexString(Security.Cryptography.SHA256.HashData bytes).ToLowerInvariant())
