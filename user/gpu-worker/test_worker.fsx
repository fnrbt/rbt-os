// dotnet fsi user/gpu-worker/test_worker.fsx
// Runs the worker's own request path, Program.fs, on its software device. Only the
// ring and PAL calls in worker.c are left out: they are bound on first use, and no test
// may reach one. So no test passes a positive capability, which could open a real GPU.
#load "../../../rbt-gpu/src/Core/Ir.fs" "../../../rbt-gpu/src/Core/IrBinary.fs" "../../../rbt-gpu/src/Core/Device.fs"
#load "../../../rbt-gpu/src/Frontends/DxbcFormat.fs" "../../../rbt-gpu/src/Frontends/DxbcAlu.fs" "../../../rbt-gpu/src/Frontends/DxbcReader.fs"
#load "../../../rbt-gpu/src/Frontends/D3D9Format.fs" "../../../rbt-gpu/src/Frontends/D3D9Alu.fs" "../../../rbt-gpu/src/Frontends/D3D9Reader.fs"
#load "../../../rbt-gpu/src/Software/Memory.fs" "../../../rbt-gpu/src/Software/Shader.fs" "../../../rbt-gpu/src/Software/Execution.fs" "../../../rbt-gpu/src/Software/Raster.fs" "../../../rbt-gpu/src/Software/SoftwareDevice.fs"
#load "../../../rbt-gpu/src/Render/Protocol.fs" "../../../rbt-gpu/src/Render/Codec.fs" "../../../rbt-gpu/src/Render/Client.fs" "../../../rbt-gpu/src/Render/Provider.fs" "../../../rbt-gpu/src/Render/Service.fs"
#load "../../../rbt-gpu/src/Backends/Virgl.fs" "../../../rbt-gpu/src/Backends/VirglDevice.fs" "../../../rbt-gpu/src/Backends/VirglGpu1.fs"
#load "Dxbc.fs" "Program.fs"

open System
open Rbt.Gpu.Device // CullMode.None shadows Option.None.
open Rbt.Gpu.Render

type Cmd = Protocol.Command
type Ins = Gpu.Ir.Instr

let ok = function Ok x -> x | Error e -> failwith e
let ensure label condition = if not condition then failwith label

// --- worker -------------------------------------------------------------------

/// What worker_gpu_cap returns when there is no GPU.
let noGpu () : Lazy<int64> = lazy 0L
let newLanes () = Array.create (GpuWorker.MaxLane + 1) GpuWorker.Unopened
let closeAll lanes = for index in 1 .. GpuWorker.MaxLane do GpuWorker.closeLane lanes index |> ignore
/// The tag that worker_recv returns for a close from the trusted multiplexing host.
let recycle lane = lane ||| GpuWorker.CloseFlag ||| GpuWorker.RecycleFlag
/// The tag of a startup control. Only the one for lane 1 is valid.
let accelerate lane = lane ||| GpuWorker.AcceleratedFlag

/// The one frame that all lanes share, as in GpuWorker.serve.
let shared = Array.zeroCreate<byte> GpuWorker.MaxFrameBytes

let send cap lanes lane (serial: uint32) (bytes: byte[]) =
    Buffer.BlockCopy(bytes, 0, shared, 0, bytes.Length)
    let result = GpuWorker.dispatch cap lanes lane serial shared bytes.Length
    // The next request overwrites the frame, so nothing may still refer to it.
    Array.fill shared 0 bytes.Length 0xEEuy
    result

/// Passes a new worker's first messages (tag, serial, payload) to GpuWorker.receive, as
/// GpuWorker.serve does, and returns the step that each one led to.
let boot cap lanes (messages: (uint32 * uint32 * byte[]) list) : GpuWorker.Step list =
    let run phase (tag: uint32, serial: uint32, bytes: byte[]) =
        Buffer.BlockCopy(bytes, 0, shared, 0, bytes.Length)
        let struct (next, step) = GpuWorker.receive cap lanes phase tag serial shared bytes.Length
        Array.fill shared 0 bytes.Length 0xEEuy
        step, next
    List.mapFold run (GpuWorker.newPhase ()) messages |> fst

/// The two messages of a valid startup handshake, for the host's first spawn.
let control: uint32 * uint32 * byte[] = accelerate GpuWorker.StartupLane, 0u, [||]
let challenge: uint32 * uint32 * byte[] = GpuWorker.StartupLane, 0u, [| 0x04uy; 0uy; 0uy; 0x80uy |]

/// The control was accepted without a reply, and the second message ended the handshake.
let refusesChallenge label (reason: string) (steps: GpuWorker.Step list) =
    match steps with
    | [ GpuWorker.Wait; GpuWorker.Refused(1u, message) ] when message.Contains reason -> ()
    | other -> failwithf "%s: expected a refusal with %A; got %A" label reason other

let frame commands grants (present: uint64) =
    let batch: Protocol.Batch = { Serial = 1UL; Commands = Codec.encode commands |> ok; Grants = grants }
    Service.encode64 batch present |> ok

let succeeds label (result: Result<GpuWorker.Completion, string>) =
    match result with
    | Ok(struct (kind, 0u, data, 0u, 0u)) when kind = GpuWorker.KindSuccess && data.Length = 0 -> ()
    | other -> failwithf "%s: expected success; got %A" label other

let returns label (expected: byte[]) width height (result: Result<GpuWorker.Completion, string>) =
    match result with
    | Ok(struct (kind, 0u, data, w, h)) when kind = GpuWorker.KindReadback ->
        ensure (sprintf "%s: extent %ux%u" label w h) (w = width && h = height)
        ensure (sprintf "%s: %d bytes" label data.Length) (data.Length = expected.Length)
        for i in 0 .. data.Length - 1 do
            if data[i] <> expected[i] then
                failwithf "%s: byte %d is %02x, expected %02x" label i data[i] expected[i]
    | Ok(struct (kind, _, _, _, _)) -> failwithf "%s: completion kind %u" label kind
    | Error message -> failwithf "%s: %s" label message

/// The request fails, its lane is closed, and a retry is refused without a log line.
let fails label (reason: string) cap (lanes: GpuWorker.Lane[]) lane serial (result: Result<GpuWorker.Completion, string>) =
    match result with
    | Error message when message.Contains reason -> ()
    | other -> failwithf "%s: expected an error with %A; got %A" label reason other
    ensure (label + ": lane is not closed") (lanes[int lane].IsClosed)
    match send cap lanes lane serial (frame [| Cmd.WaitIdle |] [||] 0UL) with
    | Ok(struct (kind, 0u, _, 0u, 0u)) when kind = GpuWorker.KindFailure -> ()
    | other -> failwithf "%s: closed lane answered %A" label other

// --- scene --------------------------------------------------------------------

let red, green, blue, yellow = 0xFFFF0000u, 0xFF00FF00u, 0xFF0000FFu, 0xFFFFFF00u
let magenta = 0xFFFF00FFu
let size = 8

let bytesOf (source: Array) =
    let bytes = Array.zeroCreate<byte> (Buffer.ByteLength source)
    Buffer.BlockCopy(source, 0, bytes, 0, bytes.Length)
    bytes

/// Top-down BGRA8. The four colors fill the quadrants: top left, top right, bottom
/// left, bottom right.
let quadrants width height (colors: uint32[]) =
    let pixels = Array.zeroCreate<uint32> (width * height)
    for y in 0 .. height - 1 do
        for x in 0 .. width - 1 do
            pixels[y * width + x] <- colors[(if 2 * y < height then 0 else 2) + (if 2 * x < width then 0 else 1)]
    bytesOf pixels

let vec n = Gpu.Ir.Ty.Vec(Gpu.Ir.ScalarTy.F32, n)
let input index n name : Gpu.Ir.InputDecl = { Index = index; Ty = vec n; Name = name }
let output n name : Gpu.Ir.OutputDecl = { Index = 0; Ty = vec n; Name = name }
let kernel name stage inputs outputs textures instrs : Gpu.Ir.Kernel =
    { Name = name; Stage = stage; Inputs = inputs; Outputs = outputs; Uniforms = []; Buffers = []
      Textures = textures; Body = { Instrs = instrs }; NextId = 2; SharedBytes = 0 }
let vertexKernel =
    kernel "quad" Gpu.Ir.Stage.Vertex [ input 0 4 "position"; input 1 2 "uv" ] [ output 2 "uv" ] []
        [ Ins.LoadInput(0, vec 4, 0); Ins.LoadInput(1, vec 2, 1)
          Ins.StoreBuiltin(Gpu.Ir.Builtin.Position, 0); Ins.StoreOutput(0, 1); Ins.Return ]
let fragmentKernel =
    kernel "sample" Gpu.Ir.Stage.Fragment [ input 0 2 "uv" ] [ output 4 "color" ] [ { Binding = 0; Name = "image" } ]
        [ Ins.LoadInput(0, vec 2, 0); Ins.SampleTexture(1, vec 4, 0, 0); Ins.StoreOutput(0, 1); Ins.Return ]

/// A quad over the whole target. +Y is down, as for every RGIR client.
let vertexData =
    [| for right, bottom in [ false, false; true, false; true, true; false, false; true, true; false, true ] do
           let u, v = (if right then 1f else 0f), (if bottom then 1f else 0f)
           yield! [| 2f * u - 1f; 2f * v - 1f; 0f; 1f; u; v |] |]
    |> bytesOf

// Client handles. They must ascend in creation order. Every lane uses the same ones.
let vertices: GpuBuffer = { Id = 1UL }
let image: GpuTexture = { Id = 2UL }
let target: GpuTexture = { Id = 3UL }
let staging: GpuBuffer = { Id = 4UL }
let imageView: GpuTextureView = { Id = 5UL }
let targetView: GpuTextureView = { Id = 6UL }
let sampler: GpuSampler = { Id = 7UL }
let vertexShader: GpuShaderModule = { Id = 8UL }
let fragmentShader: GpuShaderModule = { Id = 9UL }
let layout: GpuBindGroupLayout = { Id = 10UL }
let group: GpuBindGroup = { Id = 11UL }
let pipeline: GpuRenderPipeline = { Id = 12UL }

/// Creates every object, and uploads the vertices and a width x height image.
let setup width height (pixels: byte[]) =
    let buffer handle bytes usage = Cmd.CreateBuffer(handle, { Size = uint64 bytes; Usage = usage; Label = "" })
    let texture handle w h usage =
        Cmd.CreateTexture(
            handle,
            { Width = uint32 w; Height = uint32 h; DepthOrArrayLayers = 1u; MipLevelCount = 1u
              Dimension = D2; Format = BGRA8Unorm; Usage = usage; Label = "" })
    let view handle source =
        Cmd.CreateTextureView(
            handle, source,
            { Format = Option.None; BaseMipLevel = 0u; MipLevelCount = 1u; BaseArrayLayer = 0u; ArrayLayerCount = 1u })
    let samplerDesc: SamplerDescriptor =
        { AddressModeU = ClampToEdge; AddressModeV = ClampToEdge; AddressModeW = ClampToEdge
          MagFilter = Nearest; MinFilter = Nearest; MipmapFilter = Nearest
          MaxAnisotropy = 1f; Compare = Option.None }
    let layoutDesc: BindGroupLayoutDescriptor =
        { Entries = [| { Binding = 0u; Visibility = ShaderStage.Fragment; Type = CombinedImageSampler } |]; Label = "" }
    let groupDesc: BindGroupDescriptor =
        { Layout = layout; Label = ""
          Entries = [| { Binding = 0u; Resource = CombinedImageSamplerBinding(imageView, sampler) } |] }
    let vertexLayout: VertexBufferLayout =
        { ArrayStride = 24UL; StepMode = VertexStepMode.Vertex
          Attributes =
            [| { Format = VertexFormat.Float32x4; Offset = 0UL; ShaderLocation = 0u }
               { Format = VertexFormat.Float32x2; Offset = 16UL; ShaderLocation = 1u } |] }
    let colorTarget: ColorTargetState = { Format = BGRA8Unorm; Blend = Option.None; WriteMask = ColorWriteMask.All }
    let pipelineDesc: RenderPipelineDescriptor =
        { BindGroupLayouts = [| layout |]
          VertexShader = vertexShader; VertexEntryPoint = "main"; VertexBuffers = [| vertexLayout |]
          FragmentShader = Some fragmentShader; FragmentEntryPoint = "main"; Targets = [| colorTarget |]
          Primitive = { Topology = TriangleList; FrontFace = CCW; CullMode = CullMode.None }
          DepthStencil = Option.None; Label = "" }
    let commands =
        [| buffer vertices vertexData.Length (BufferUsage.Vertex ||| BufferUsage.CopyDst)
           texture image width height (TextureUsage.TextureBinding ||| TextureUsage.CopyDst)
           texture target size size (TextureUsage.RenderAttachment ||| TextureUsage.CopySrc)
           buffer staging (4 * size * size) BufferUsage.CopyDst
           view imageView image
           view targetView target
           Cmd.CreateSampler(sampler, samplerDesc)
           Cmd.CreateShaderModule(vertexShader, { Source = IrKernel vertexKernel; Label = "" })
           Cmd.CreateShaderModule(fragmentShader, { Source = IrKernel fragmentKernel; Label = "" })
           Cmd.CreateBindGroupLayout(layout, layoutDesc)
           Cmd.CreateBindGroup(group, groupDesc)
           Cmd.CreateRenderPipeline(pipeline, pipelineDesc)
           Cmd.WriteBuffer(vertices, 0UL, 0)
           Cmd.WriteTexture(image, 1, uint32 (4 * width), uint32 width, uint32 height) |]
    frame commands [| vertexData; pixels |] 0UL

/// Clears the target to magenta and draws the image over all of it. extra is recorded
/// after the pass, and last follows the submission.
let draw id extra last present =
    let commandBuffer: GpuCommandBuffer = { Id = id }
    let attachment: RenderPassColorAttachment =
        { View = targetView; LoadOp = Clear; StoreOp = Store; ClearValue = { R = 1f; G = 0f; B = 1f; A = 1f } }
    let desc: RenderPassDescriptor =
        { ColorAttachments = [| attachment |]; DepthStencilAttachment = Option.None; Label = "" }
    let commands =
        [| yield Cmd.BeginEncoder
           yield Cmd.PrepareSampledTexture image
           yield Cmd.BeginRenderPass desc
           yield Cmd.SetRenderPipeline pipeline
           yield Cmd.SetBindGroup(0u, group)
           yield Cmd.SetVertexBuffer(0u, vertices, 0UL)
           yield Cmd.SetViewport(0f, 0f, float32 size, float32 size, 0f, 1f)
           yield Cmd.Draw(6u, 1u, 0u, 0u)
           yield Cmd.EndRenderPass
           yield! extra
           yield Cmd.Finish commandBuffer
           yield Cmd.Submit [| commandBuffer |]
           yield! last |]
    frame commands [||] present

let presentDraw id = draw id [||] [||] target.Id
let readbackDraw id =
    let side = uint32 size
    draw id [| Cmd.CopyTextureToBuffer(target, 0u, 0u, side, side, staging, 0UL, 4u * side) |]
        [| Cmd.ReadBuffer(staging, 0UL, 4 * size * size) |] 0UL
let presentOnly = frame [||] [||] target.Id

// --- tests --------------------------------------------------------------------

let testDrawAndIsolation () =
    let cap, lanes = noGpu (), newLanes ()
    try
        let extent = uint32 size
        let colors, others = [| red; green; blue; yellow |], [| yellow; blue; magenta; red |]
        let expected, other = quadrants size size colors, quadrants size size others

        // The image is one grant of 5 MiB, more than a whole frame could hold before.
        let large = setup 1280 1024 (quadrants 1280 1024 colors)
        ensure "Large frame is not over 4 MiB" (large.Length > 4194304)
        send cap lanes 1u 1u large |> succeeds "large setup"
        ensure "Software backend" (GpuWorker.backendOf cap = 1u)
        // Everything drawn from here on was created and uploaded by earlier frames.
        send cap lanes 1u 2u (presentDraw 20UL) |> returns "present" expected extent extent
        send cap lanes 1u 3u (readbackDraw 21UL) |> returns "readback" expected 0u 0u

        // The same handles and serials name different objects on another lane.
        send cap lanes 2u 1u (setup 2 2 (quadrants 2 2 others)) |> succeeds "second lane setup"
        send cap lanes 2u 2u (presentDraw 20UL) |> returns "second lane present" other extent extent
        send cap lanes 1u 4u presentOnly |> returns "first lane is unchanged" expected extent extent

        // A failure ends the second lane only, and handles never cross lanes.
        let malformed = presentDraw 21UL
        malformed[0] <- malformed[0] ^^^ 1uy
        send cap lanes 2u 3u malformed |> fails "malformed frame" "invalid magic" cap lanes 2u 4u
        send cap lanes 3u 1u presentOnly |> fails "handle from another lane" "" cap lanes 3u 2u
        send cap lanes 1u 5u (presentDraw 22UL) |> returns "first lane survives" expected extent extent

        // Closing a lane is final, and does not disturb the others.
        send cap lanes (4u ||| GpuWorker.CloseFlag) 0u [||] |> succeeds "close unopened lane"
        send cap lanes (1u ||| GpuWorker.CloseFlag) 0u [||] |> succeeds "close open lane"
        ensure "Lanes are still open" (lanes[1].IsClosed && lanes[4].IsClosed)
        send cap lanes 5u 1u (frame [| Cmd.WaitIdle |] [||] 0UL) |> succeeds "fresh lane"
    finally closeAll lanes
    printfn "PASS: RGIR draws sample a >4 MiB upload, handles live across frames, and lanes are isolated"

let testRecycling () =
    let cap, lanes = noGpu (), newLanes ()
    try
        let extent = uint32 size
        let colors, others = [| red; green; blue; yellow |], [| yellow; blue; magenta; red |]
        let expected, other = quadrants size size colors, quadrants size size others
        let recycled label lane =
            send cap lanes (recycle lane) 0u [||] |> succeeds label
            ensure (label + ": lane was not reset") (lanes[int lane].IsUnopened)

        recycled "unopened lane" 1u
        ensure "Recycling an unopened lane asked for the GPU" (not cap.IsValueCreated)
        send cap lanes 1u 1u (setup 2 2 (quadrants 2 2 colors)) |> succeeds "first session"
        send cap lanes 2u 1u (setup 2 2 (quadrants 2 2 others)) |> succeeds "neighbour"
        let first = match lanes[1] with GpuWorker.Open lane -> lane.Session | other -> failwithf "Not open: %A" other

        // The new session accepts serial 1 and handle 1 again, and draws its own image.
        recycled "after success" 1u
        match first.SubmitWithExtent(2UL, presentOnly, presentOnly.Length) with
        | Error message when message.Contains "Disposed" -> ()
        | other -> failwithf "The first session is still open: %A" other
        send cap lanes 1u 1u (setup 2 2 (quadrants 2 2 others)) |> succeeds "second session"
        send cap lanes 1u 2u (presentDraw 20UL) |> returns "second session draws" other extent extent

        // The old session's next serial, then its handles, are refused.
        recycled "before stale serial" 1u
        send cap lanes 1u 3u (frame [| Cmd.WaitIdle |] [||] 0UL)
        |> fails "stale serial" "Unexpected frame serial" cap lanes 1u 1u
        recycled "after failed submission" 1u
        send cap lanes 1u 1u presentOnly |> fails "stale handle" "handle" cap lanes 1u 2u
        recycled "after stale handle" 1u
        send cap lanes 1u 1u (setup 2 2 (quadrants 2 2 colors)) |> succeeds "session after failures"
        send cap lanes 1u 2u (presentDraw 20UL) |> returns "draw after failures" expected extent extent

        // None of that touched the neighbour.
        send cap lanes 2u 2u (presentDraw 20UL) |> returns "neighbour survives" other extent extent

        // A dedicated client's close stays final.
        send cap lanes (1u ||| GpuWorker.CloseFlag) 0u [||] |> succeeds "untrusted close"
        ensure "An untrusted close reset the lane" (lanes[1].IsClosed)
        match send cap lanes 1u 1u (frame [| Cmd.WaitIdle |] [||] 0UL) with
        | Ok(struct (kind, _, _, _, _)) when kind = GpuWorker.KindFailure -> ()
        | other -> failwithf "Lane reopened after an untrusted close: %A" other
    finally closeAll lanes
    printfn "PASS: a trusted close resets its own lane after success or failure; an untrusted close is final"

let testLimits () =
    let cap, lanes = noGpu (), newLanes ()
    try
        // One upload that fills the frame to its last byte.
        let upload length =
            let commands =
                [| Cmd.CreateBuffer(staging, { Size = uint64 length; Usage = BufferUsage.CopyDst; Label = "" })
                   Cmd.WriteBuffer(staging, 0UL, 0)
                   Cmd.ReadBuffer(staging, uint64 (length - 4), 4) |]
            let data = Array.zeroCreate<byte> length
            Array.blit [| 1uy; 2uy; 3uy; 4uy |] 0 data (length - 4) 4
            frame commands [| data |] 0UL
        // The rest of the frame has a fixed size, up to padding.
        let overhead = (upload 4).Length - 4
        let largest = upload (GpuWorker.MaxFrameBytes - overhead)
        ensure "Frame is not exactly 16 MiB" (GpuWorker.MaxFrameBytes = 16777216 && largest.Length = 16777216)
        send cap lanes 1u 1u largest |> returns "largest frame" [| 1uy; 2uy; 3uy; 4uy |] 0u 0u

        // Larger frames than that cannot be described. worker_recv refuses them first.
        GpuWorker.dispatch cap lanes 2u 1u shared (GpuWorker.MaxFrameBytes + 4)
        |> fails "frame over 16 MiB" "invalid length" cap lanes 2u 2u

        // A command stream keeps its 4 MiB cap, although the frame around it now fits.
        let commandBytes = Protocol.MaxCommandBytes + 4
        let stream = Array.zeroCreate<byte> (16 + commandBytes)
        Array.blit (bytesOf [| 0x31444E52u; uint32 commandBytes; 0u; 0u |]) 0 stream 0 16
        send cap lanes 3u 1u stream |> fails "commands over 4 MiB" "commands too large" cap lanes 3u 2u

        let truncated = Array.sub largest 0 (largest.Length - 4)
        send cap lanes 4u 1u truncated |> fails "truncated grant" "length mismatch" cap lanes 4u 2u
        send cap lanes 1u 2u (frame [| Cmd.ReadBuffer(staging, 0UL, 4) |] [||] 0UL)
        |> returns "neighbour survives" (Array.zeroCreate 4) 0u 0u
    finally closeAll lanes
    printfn "PASS: 16 MiB frames are accepted; larger, truncated and over-long command frames are refused"

/// Cube uploads and the worker's own quota. The oversized cube is only described: the
/// provider refuses it while planning, before any backend call, so it needs no data.
let testCubeLimits () =
    let cap, lanes = noGpu (), newLanes ()
    let create side =
        Cmd.CreateTexture(
            image,
            { Width = side; Height = side; DepthOrArrayLayers = 6u; MipLevelCount = 1u
              Dimension = TextureDimension.Cube; Format = BGRA8Unorm
              Usage = TextureUsage.TextureBinding ||| TextureUsage.CopyDst; Label = "" })
    // Two rows of 8 bytes, from offset 1 and 9 bytes apart, end at byte 18.
    let face = Array.init 18 byte
    let write layer grant = Cmd.WriteTextureLayer(image, layer, grant, 1UL, 9u, 0u, 0u, 2u, 2u)
    try
        let upload = [| yield create 2u; for layer in 0 .. 5 do yield write (uint32 layer) layer |]
        send cap lanes 1u 1u (frame upload (Array.replicate 6 face) 0UL) |> succeeds "cube upload"

        send cap lanes 2u 1u (frame [| create 2u; write 0u 0; write 1u 0 |] [| face |] 0UL)
        |> fails "repeated cube grant" "Invalid or out of order grant index" cap lanes 2u 2u

        let bytes = 4096UL * 4096UL * 6UL * 4UL
        ensure "Cube is not 384 MiB against a 256 MiB quota"
            (bytes = 402653184UL && GpuWorker.MaxLiveBytes = 268435456UL)
        send cap lanes 3u 1u (frame [| create 4096u |] [||] 0UL)
        |> fails "cube over quota" "Resource memory limit exceeded" cap lanes 3u 2u

        // The first lane still has its session and its cube.
        send cap lanes 1u 2u (frame [| write 5u 0 |] [| face |] 0UL) |> succeeds "cube lane survives"
    finally closeAll lanes
    printfn "PASS: cube faces upload; a repeated grant or a cube over the worker's quota ends only its own lane"

let testCapability () =
    let cap, lanes = noGpu (), newLanes ()
    try
        for lane in 1u .. 2u do
            send cap lanes (lane ||| GpuWorker.CloseFlag) 0u [||] |> succeeds "close before any request"
        ensure "Closing a lane asked for the GPU" (not cap.IsValueCreated)
        ensure "Backend before any request" (GpuWorker.backendOf cap = 1u)
        // A closed lane needs no device either.
        send cap lanes 1u 1u (frame [| Cmd.WaitIdle |] [||] 0UL) |> ignore
        ensure "A closed lane asked for the GPU" (not cap.IsValueCreated)
        send cap lanes 3u 1u (frame [| Cmd.WaitIdle |] [||] 0UL) |> succeeds "first request"
        ensure "The first request did not ask for the GPU" cap.IsValueCreated
    finally closeAll lanes

    // worker_gpu_cap's failure value must not become a software session.
    let lanes = newLanes ()
    let refused =
        try
            send (lazy (-1L)) lanes 1u 1u (frame [| Cmd.WaitIdle |] [||] 0UL) |> ignore
            false
        with GpuWorker.CapsFailed -> true
    ensure "A failed capability was accepted" refused
    ensure "A failed capability opened a session" (not lanes[1].IsOpen)
    printfn "PASS: the capability is read by the first request, and a failed one is fatal"

/// Lanes that own a GPU context. The sessions are software ones and the contexts are
/// counters, so this covers who drops a context, when, and what a failure does.
let testContexts () =
    let cap, lanes = noGpu (), newLanes ()
    let idle = frame [| Cmd.WaitIdle |] [||] 0UL
    let malformed = Array.copy idle
    malformed[0] <- malformed[0] ^^^ 1uy
    /// Opens a lane, gives it a context whose drop ends with outcome, and returns the
    /// number of drops so far.
    let openScoped lane (outcome: unit -> bool) =
        send cap lanes lane 1u idle |> succeeds "scoped lane"
        let opened =
            match lanes[int lane] with
            | GpuWorker.Open opened -> opened
            | other -> failwithf "A software lane is not a plain session: %A" other
        let drops = ref 0
        let drop () =
            drops.Value <- drops.Value + 1
            // A live session would accept its next serial.
            match opened.Session.SubmitWithExtent(2UL, idle, idle.Length) with
            | Error _ -> outcome ()
            | Ok _ -> failwith "context dropped before its session"
        lanes[int lane] <- GpuWorker.Scoped(opened, drop)
        fun () -> drops.Value
    let refuses label lane =
        match send cap lanes lane 1u idle with
        | Ok(struct (kind, 0u, _, 0u, 0u)) when kind = GpuWorker.KindFailure -> ()
        | other -> failwithf "%s: answered %A" label other
    let leaked label lane =
        match send cap lanes (recycle lane) 0u [||] with
        | Error _ -> ()
        | other -> failwithf "%s: lane was recycled: %A" label other
        ensure (label + ": lane is not leaked") (lanes[int lane].IsLeaked)
        refuses label lane
    try
        let neighbour = openScoped 8u (fun () -> true)

        // A late control neither replaces nor drops a live context.
        let scoped = lanes[8]
        match send cap lanes (accelerate 8u) 0u [||] with
        | Error _ -> ()
        | other -> failwithf "Late control for a scoped lane: %A" other
        ensure "A late control disturbed a scoped lane" (obj.ReferenceEquals(scoped, lanes[8]) && neighbour () = 0)

        // A trusted close, a client's close and a failed request each drop it once.
        let recycled = openScoped 1u (fun () -> true)
        // Nor does a whole handshake that finds its lane in use.
        let scoped = lanes[1]
        boot cap lanes [ control; challenge ] |> refusesChallenge "handshake on a scoped lane" "not unopened"
        ensure "A handshake disturbed a scoped lane" (obj.ReferenceEquals(scoped, lanes[1]) && recycled () = 0)
        send cap lanes (recycle 1u) 0u [||] |> succeeds "recycle"
        ensure "Recycled lane was not reset" (lanes[1].IsUnopened && recycled () = 1)
        let closed = openScoped 1u (fun () -> true)
        send cap lanes (1u ||| GpuWorker.CloseFlag) 0u [||] |> succeeds "client close"
        ensure "Client close" (lanes[1].IsClosed && closed () = 1)
        let failed = openScoped 2u (fun () -> true)
        send cap lanes 2u 2u malformed |> fails "failed submit" "invalid magic" cap lanes 2u 3u
        send cap lanes (recycle 2u) 0u [||] |> succeeds "recycle after failure"
        ensure "Failed submit" (lanes[2].IsUnopened && failed () = 1)

        // A context that may still be live retires its lane, and is not dropped again.
        for lane, label, outcome in
            [ 3u, "refused drop", (fun () -> false)
              4u, "raising drop", (fun () -> failwith "drop raised") ] do
            let drops = openScoped lane outcome
            leaked label lane
            leaked (label + ", again") lane
            ensure (label + ": dropped more than once") (drops () = 1)

        // The same holds when the session never came to exist.
        let initialize (lane: uint32) outcome =
            let counted = ref 0
            let raised =
                try
                    GpuWorker.openScoped lanes (int lane) (fun () -> failwith "no device")
                        (fun () -> counted.Value <- counted.Value + 1; outcome)
                    |> ignore
                    false
                with e -> e.Message.Contains "no device"
            ensure "Failed initialization" (raised && counted.Value = 1)
        initialize 5u true
        send cap lanes (recycle 5u) 0u [||] |> succeeds "recycle after failed initialization"
        initialize 6u false
        leaked "failed initialization" 6u

        // Disposal that raises neither skips the drop nor is forgotten.
        let dropped = ref false
        match GpuWorker.release (fun () -> failwith "dispose raised") (fun () -> dropped.Value <- true; true) with
        | Error message when message.Contains "dispose raised" -> ()
        | other -> failwithf "Raising disposal: %A" other
        ensure "Raising disposal skipped the drop" dropped.Value

        ensure "A neighbour's context was dropped" (neighbour () = 0)
        closeAll lanes
        closeAll lanes
        ensure "Final cleanup" (neighbour () = 1)
    finally closeAll lanes
    printfn "PASS: a GPU context is dropped once, after its session, and a failed drop retires the lane"

/// Startups that are refused before any native call. Acquiring a context, whether that
/// succeeds or fails, needs the PAL, so it is not covered here.
let testAccelerated () =
    let idle = frame [| Cmd.WaitIdle |] [||] 0UL
    let rejects label (result: Result<GpuWorker.Completion, string>) =
        match result with
        | Error _ -> ()
        | other -> failwithf "%s: expected an error; got %A" label other
    /// A new worker refuses its first message. Returns the reason as a dispatch error.
    let refusesControl label message cap lanes lane : Result<GpuWorker.Completion, string> =
        match boot cap lanes [ message ] with
        | [ GpuWorker.Refused(replyLane, reason) ] when replyLane = lane -> Error reason
        | other -> failwithf "%s: expected a refused control; got %A" label other

    // A control on its own opens nothing and asks for nothing, whatever the capability.
    for value in [ 0L; -1L ] do
        let cap, lanes = (lazy value), newLanes ()
        match boot cap lanes [ control ] with
        | [ GpuWorker.Wait ] -> ()
        | other -> failwithf "A control on its own: %A" other
        // dispatch refuses it outright: there is no way around the challenge.
        send cap lanes (accelerate 1u) 0u [||] |> fails "dispatched control" "first message" cap lanes 1u 1u
        ensure "A control on its own asked for the GPU" (not cap.IsValueCreated)
        ensure "A control on its own changed a neighbour" (lanes[2..] |> Array.forall (fun lane -> lane.IsUnopened))

    // Malformed controls are refused before anything asks for the GPU, both as the first
    // message and as a later one.
    let cap, lanes = noGpu (), newLanes ()
    for label, lane in
        [ "lane 0", 0u
          "lane 9", 9u
          "unknown low flag", 0x101u
          "unknown flag", 0x1001u
          "high bit", 0x80000001u ] do
        refusesControl label (accelerate lane, 0u, [||]) cap lanes lane |> rejects label
        send cap lanes (accelerate lane) 0u [||] |> rejects (label + ", late")
    ensure "An invalid lane changed another" (lanes |> Array.forall (fun lane -> lane.IsUnopened))
    ensure "An invalid lane asked for the GPU" (not cap.IsValueCreated)
    // The lane it does name is closed, so it cannot become a software one.
    for label, lane, tag, serial, bytes, reason in
        [ "nonzero serial", 1u, accelerate 1u, 1u, [||], "serial"
          "payload", 1u, accelerate 1u, 0u, idle, "payload"
          "another lane", 2u, accelerate 2u, 0u, [||], "tag"
          "another lane with payload", 2u, accelerate 2u, 0u, idle, "tag"
          "mixed with close", 3u, accelerate 3u ||| GpuWorker.CloseFlag, 0u, [||], "tag"
          "mixed with recycle", 4u, accelerate 4u ||| GpuWorker.RecycleFlag, 0u, [||], "tag"
          "mixed with trusted close", 5u, accelerate (recycle 5u), 0u, [||], "tag"
          "startup lane with close", 1u, accelerate 1u ||| GpuWorker.CloseFlag, 0u, [||], "tag"
          "startup lane with trusted close", 1u, accelerate (recycle 1u), 0u, [||], "tag" ] do
        let check label reason (run: Lazy<int64> -> GpuWorker.Lane[] -> Result<GpuWorker.Completion, string>) =
            let cap, lanes = noGpu (), newLanes ()
            run cap lanes |> fails label reason cap lanes lane 1u
            ensure (label + ": asked for the GPU") (not cap.IsValueCreated)
            for other in 1 .. GpuWorker.MaxLane do
                ensure (label + ": changed a neighbour") (other = int lane || lanes[other].IsUnopened)
        check label reason (fun cap lanes -> refusesControl label (tag, serial, bytes) cap lanes lane)
        check (label + ", late") "first message" (fun cap lanes -> send cap lanes tag serial bytes)

    let cap, lanes = noGpu (), newLanes ()
    try
        send cap lanes 2u 1u idle |> succeeds "software neighbour"
        let neighbour = lanes[2]

        // Without a GPU the lane is refused, not opened in software.
        match boot cap lanes [ control; challenge ] with
        | [ GpuWorker.Wait; GpuWorker.Refused(1u, message) ] ->
            Error message |> fails "no GPU" "no GPU" cap lanes 1u 1u
        | other -> failwithf "Startup without a GPU: %A" other
        ensure "Backend without a GPU" (GpuWorker.backendOf cap = 1u)
        send cap lanes (accelerate 1u) 0u [||] |> rejects "late control on a closed lane"
        boot cap lanes [ control; challenge ] |> refusesChallenge "retry on a closed lane" "not unopened"
        ensure "A retry reopened the lane" (lanes[1].IsClosed)
        ensure "A refused startup replaced a neighbour" (obj.ReferenceEquals(neighbour, lanes[2]))

        // An open lane keeps its session, and the control uses up no serial.
        for label, tag in
            [ "duplicate", accelerate 2u
              "duplicate with close", accelerate 2u ||| GpuWorker.CloseFlag
              "duplicate with trusted close", accelerate (recycle 2u) ] do
            send cap lanes tag 0u [||] |> rejects label
            ensure (label + ": session was replaced") (obj.ReferenceEquals(neighbour, lanes[2]))
        send cap lanes 2u 2u idle |> succeeds "neighbour after refused opens"

        // Only a trusted close makes a refused lane usable again.
        send cap lanes (recycle 1u) 0u [||] |> succeeds "recycle refused lane"
        send cap lanes 1u 1u idle |> succeeds "ordinary request after recycling"
    finally closeAll lanes

    // Any negative capability is fatal once the challenge is valid.
    for value in [ -1L; -22L; Int64.MinValue ] do
        let cap, lanes = (lazy value), newLanes ()
        let refused =
            try
                boot cap lanes [ control; challenge ] |> ignore
                false
            with GpuWorker.CapsFailed -> true
        ensure (sprintf "Startup accepted capability %d" value) refused
        ensure (sprintf "Capability %d left the lane usable" value) (lanes[1].IsClosed)
        ensure (sprintf "Capability %d changed a neighbour" value)
            (lanes[2..] |> Array.forall (fun lane -> lane.IsUnopened))
    printfn "PASS: refused startups leave no session, no software fallback and no changed neighbour"

/// The profile bits of a successful startup. The descriptor budget and the probe's
/// result come from a real GPU context, so only the pure helper is covered here: what it
/// encodes, and what it refuses.
let testProfile () =
    for descriptors, expected in [ 16, 1u; 24, 3u ] do
        let bits = GpuWorker.profileBits descriptors true
        ensure (sprintf "Profile %d: bits %08x" descriptors bits) (bits = expected)
    let refuses descriptors stencil (reason: string) =
        let refused =
            try
                GpuWorker.profileBits descriptors stencil |> ignore
                false
            with :? InvalidOperationException as e -> e.Message.Contains reason
        ensure (sprintf "Profile %d, %b was not refused with %A" descriptors stencil reason) refused
    let unsupported = [ Int32.MinValue; -1; 0; 1; 8; 15; 17; 23; 25; 32; Int32.MaxValue ]
    for descriptors in unsupported do refuses descriptors true "unsupported descriptor budget"
    // Wrong pixels are never a lesser profile, whatever was negotiated.
    for descriptors in 16 :: 24 :: unsupported do refuses descriptors false "stencil probe"
    printfn "PASS: both verified profiles have exact bits; a failed stencil probe and other budgets are refused"

/// The startup handshake's checks, and what the worker does with a control or a challenge
/// at any other time. A handshake that succeeds needs a real GPU context, and serve itself
/// needs the ring, so neither is covered here.
let testStartup () =
    let idle = frame [| Cmd.WaitIdle |] [||] 0UL
    let handshake = [ control; challenge ]
    let (control, _, _), (_, _, payload) = control, challenge
    let challenge = 0x80000004u // The host's first spawn, which payload holds.
    ensure "Challenge payload" (payload = bytesOf [| challenge |])
    let errs label (reason: string) result =
        match result with
        | Error(message: string) when message.Contains reason -> ()
        | other -> failwithf "%s: expected an error with %A; got %A" label reason other
    /// Any message outside the handshake. The worker's first message is a trusted close of
    /// lane 8, which no test here opens, so it changes nothing.
    let later cap lanes tag serial (bytes: byte[]) =
        match boot cap lanes [ recycle 8u, 0u, [||]; tag, serial, bytes ] with
        | [ GpuWorker.Completed first; GpuWorker.Completed result ] ->
            first |> succeeds "first message"
            result
        | other -> failwithf "Message %08x was taken for a handshake: %A" tag other

    // The control is one exact message.
    ensure "Control tag" (control = 0x801u)
    ensure "Exact control" (GpuWorker.checkControl control 0u 0 = Ok())
    for label, tag, serial, length, reason in
        [ "no flag", 1u, 0u, 0, "tag"
          "lane 0", accelerate 0u, 0u, 0, "tag"
          "lane 2", accelerate 2u, 0u, 0, "tag"
          "with close", control ||| GpuWorker.CloseFlag, 0u, 0, "tag"
          "with trusted close", accelerate (recycle 1u), 0u, 0, "tag"
          "unknown flag", control ||| 0x1000u, 0u, 0, "tag"
          "serial", control, 1u, 0, "serial"
          "payload", control, 0u, 4, "payload" ] do
        GpuWorker.checkControl tag serial length |> errs ("control: " + label) reason

    // Valid challenges, from the first spawn serial to the last. The bytes after the
    // message are left over from an earlier one and do not count.
    for bytes, expected in
        [ [| 0x04uy; 0uy; 0uy; 0x80uy |], 0x80000004u
          [| 0x78uy; 0x56uy; 0x34uy; 0x92uy; 0xFFuy; 0xFFuy |], 0x92345678u
          [| 0xFCuy; 0xFFuy; 0xFFuy; 0xFFuy |], 0xFFFFFFFCu ] do
        ensure (sprintf "Challenge %08x" expected) (GpuWorker.checkChallenge 1u 0u bytes 4 = Ok expected)

    // Any other second message closes the lane before anything asks for the GPU.
    for label, tag, serial, bytes, reason in
        [ "empty", 1u, 0u, [||], "length"
          "short", 1u, 0u, payload[..2], "length"
          "long", 1u, 0u, Array.append payload [| 0uy |], "length"
          "two challenges", 1u, 0u, Array.append payload payload, "length"
          "serial", 1u, 1u, payload, "serial"
          "metadata as serial", 1u, challenge, payload, "serial"
          "lane 0", 0u, 0u, payload, "tag"
          "lane 2", 2u, 0u, payload, "tag"
          "second control", control, 0u, [||], "tag"
          "flagged challenge", control, 0u, payload, "tag"
          "close", 1u ||| GpuWorker.CloseFlag, 0u, [||], "tag"
          "ordinary request", 1u, 1u, idle, "serial"
          "zero", 1u, 0u, bytesOf [| 0u |], "marker"
          "no marker", 1u, 0u, bytesOf [| 4u |], "marker"
          "spawn serial 0", 1u, 0u, bytesOf [| 0x80000000u |], "spawn"
          "stencil bit", 1u, 0u, bytesOf [| challenge ||| 1u |], "low bits"
          "descriptor bit", 1u, 0u, bytesOf [| challenge ||| 2u |], "low bits"
          "profile bits", 1u, 0u, bytesOf [| GpuWorker.profileBits 24 true |], "marker"
          "kernel's profile ticket", 1u, 0u, bytesOf [| 0x56504703u |], "marker"
          "big-endian", 1u, 0u, Array.rev payload, "marker" ] do
        let cap, lanes = noGpu (), newLanes ()
        let label = "challenge: " + label
        boot cap lanes [ control, 0u, [||]; tag, serial, bytes ] |> refusesChallenge label reason
        ensure (label + ": asked for the GPU") (not cap.IsValueCreated)
        ensure (label + ": lane is not closed") (lanes[1].IsClosed)
        ensure (label + ": changed another lane") (lanes[2..] |> Array.forall (fun lane -> lane.IsUnopened))

    // The reply has the challenge and the profile bits, and nothing else is a profile.
    for spawned in [ challenge; 0x92345678u; 0xFFFFFFFCu ] do
        for descriptors, bits in [ 16, 1u; 24, 3u ] do
            let metadata = GpuWorker.startupMetadata spawned (GpuWorker.profileBits descriptors true)
            ensure (sprintf "Metadata %08x for %d" metadata descriptors) (metadata = spawned + bits)
    for bits in [ 0u; 2u; 4u; 5u; 7u; 0x80000001u; 0x56504700u; 0x56504701u; 0x56504703u ] do
        let refused =
            try
                GpuWorker.startupMetadata challenge bits |> ignore
                false
            with :? InvalidOperationException -> true
        ensure (sprintf "Bits %08x became metadata" bits) refused

    // A valid challenge without a GPU opens nothing. Before it, nothing asks for the GPU.
    // testAccelerated covers failed capabilities.
    let cap, lanes = noGpu (), newLanes ()
    boot cap lanes handshake |> refusesChallenge "no GPU" "no GPU"
    ensure "A valid challenge did not ask for the GPU" cap.IsValueCreated
    ensure "Startup fell back to software" (lanes[1].IsClosed)

    // Outside the handshake, neither message opens a lane or asks for the GPU.
    let cap, lanes = noGpu (), newLanes ()
    match boot cap lanes [ 1u, 0u, payload ] with
    | [ GpuWorker.Completed result ] -> result |> fails "challenge without a control" "serial 0" cap lanes 1u 1u
    | other -> failwithf "Challenge without a control: %A" other
    ensure "A challenge without a control asked for the GPU" (not cap.IsValueCreated)
    let cap, lanes = noGpu (), newLanes ()
    try
        later cap lanes 1u 0u payload |> fails "stray challenge" "serial 0" cap lanes 1u 1u
        later cap lanes (accelerate 2u) 0u [||] |> fails "late control" "first message" cap lanes 2u 1u
        for tag in [ accelerate 0u; accelerate 9u; accelerate 0x80000001u ] do
            later cap lanes tag 0u [||] |> errs "late control for no lane" "first message"
        ensure "A late handshake asked for the GPU" (not cap.IsValueCreated)
        ensure "A late handshake changed a neighbour" (lanes[3..] |> Array.forall (fun lane -> lane.IsUnopened))

        // A closed lane can be recycled, but that does not start a new handshake.
        later cap lanes (recycle 1u) 0u [||] |> succeeds "recycle"
        later cap lanes control 0u [||] |> fails "control after recycling" "first message" cap lanes 1u 1u
        later cap lanes (recycle 1u) 0u [||] |> succeeds "recycle again"
        later cap lanes 1u 0u payload |> fails "challenge after recycling" "serial 0" cap lanes 1u 1u
        ensure "A recycled lane asked for the GPU" (not cap.IsValueCreated)

        // An active lane survives a repeated handshake with its session and serials.
        later cap lanes 3u 1u idle |> succeeds "ordinary request"
        let active = lanes[3]
        for tag in [ accelerate 3u; accelerate 3u ||| GpuWorker.CloseFlag; accelerate (recycle 3u) ] do
            later cap lanes tag 0u [||] |> errs "control on an active lane" "first message"
            ensure "A late control replaced a session" (obj.ReferenceEquals(active, lanes[3]))
        later cap lanes 3u 2u idle |> succeeds "request after late controls"
        // A challenge is not a control: here it is a request with a bad serial, which ends
        // the lane for good.
        later cap lanes 3u 0u payload |> fails "challenge on an active lane" "" cap lanes 3u 3u
        later cap lanes (4u ||| GpuWorker.CloseFlag) 0u [||] |> succeeds "ordinary close"
    finally closeAll lanes

    // Replaying a valid challenge into the handshake cannot replace an active lane either.
    let cap, lanes = noGpu (), newLanes ()
    try
        later cap lanes 1u 1u idle |> succeeds "active lane 1"
        let active = lanes[1]
        boot cap lanes handshake |> refusesChallenge "replayed handshake" "not unopened"
        boot cap lanes [ control, 0u, [||]; 1u, 0u, [||] ] |> refusesChallenge "malformed replay" "length"
        ensure "A replayed handshake replaced a session" (obj.ReferenceEquals(active, lanes[1]))
        later cap lanes 1u 2u idle |> succeeds "request after replays"
    finally closeAll lanes
    printfn "PASS: only an exact startup handshake may ask for the GPU; late, stray and replayed ones open nothing"

testDrawAndIsolation ()
testRecycling ()
testLimits ()
testCubeLimits ()
testCapability ()
testContexts ()
testAccelerated ()
testProfile ()
testStartup ()
