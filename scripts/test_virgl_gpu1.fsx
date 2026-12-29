// Requires Rbt.Gpu.Frontends and Gles3 (Debug), and what VirglHost.fsx lists. No VM required.
// EGL_PLATFORM=surfaceless LIBGL_ALWAYS_SOFTWARE=1 dotnet fsi --exec scripts/test_virgl_gpu1.fsx
#load "VirglHost.fsx"
#r "../../rbt-gpu/src/Frontends/bin/Debug/net10.0/Rbt.Gpu.Frontends.dll"
#r "../../rbt-gpu/src/Gles3/bin/Debug/net10.0/Rbt.Gpu.Gles3.dll"
#load "../../rbt-gpu/tests/ColorPassFixture.fs"
#load "../../rbt-gpu/tests/RenderFrontends.fs"
#load "../../rbt-gpu/tests/RenderFrontendsStream.fs"

open System
open Gpu.Ir
open GpuRenderSeam
open Rbt.Gpu.Device
open Rbt.Gpu.Render
open Rbt.Gpu.Virgl
open Rbt.Gpu.VirglGpu1
open VirglHost

let render (dev: IGpuDevice) =
    ColorPassFixture.run dev
    let f4 = Vec(F32,4)
    let uv = Vec(F32,2)
    let shader stage inputs outputs uniforms textures instructions =
        let kernel : Kernel =
            { Name="main"; Stage=stage; Inputs=inputs; Outputs=outputs; Uniforms=uniforms; Textures=textures
              Buffers=[]; SharedBytes=0; Body={ Instrs=instructions }; NextId=10 }
        dev.CreateShaderModule { Label="main"; Source=IrKernel kernel } |> unwrap
    let varying : InputDecl = { Index=2; Name="uv"; Ty=uv }
    let vs = shader Stage.Vertex [{ Index=1; Name="position"; Ty=f4 }; { varying with Index=4 }] [{ Index=2; Name="uv"; Ty=uv }] [] []
                [Instr.LoadInput(1,f4,1); Instr.LoadInput(2,uv,4); Instr.StoreBuiltin(Builtin.Position,1); Instr.StoreOutput(2,2); Instr.Return]
    let fs = shader Stage.Fragment [varying] [{ Index=0; Name="color"; Ty=f4 }]
                [{ Set=0; Binding=0; Name="tint"; Ty=f4 }] [{ Binding=1; Name="texture" }]
                [Instr.LoadInput(1,uv,2); Instr.SampleTextureWithSampler(2,f4,1,3,1); Instr.LoadUniform(3,f4,0,0); Instr.Bin(4,f4,BinOp.Mul,2,3)
                 Instr.StoreOutput(0,4); Instr.Const(5,Scalar F32,CF32 0.25f); Instr.StoreBuiltin(Builtin.FragDepth,5); Instr.Return]
    let texture fmt usage width height =
        let tex = dev.CreateTexture { Label="image"; Width=width; Height=height; DepthOrArrayLayers=1u; MipLevelCount=1u
                                      Dimension=TextureDimension.D2; Format=fmt; Usage=usage }
        tex, dev.CreateTextureView(tex, { Format=Option.None; BaseMipLevel=0u; MipLevelCount=1u; BaseArrayLayer=0u; ArrayLayerCount=1u })
    let color, target = texture RGBA8Unorm (TextureUsage.RenderAttachment ||| TextureUsage.CopySrc) 16u 16u
    let _, depth = texture Depth32Float TextureUsage.RenderAttachment 16u 16u
    let tex, view = texture RGBA8Unorm (TextureUsage.TextureBinding ||| TextureUsage.CopyDst) 2u 1u
    dev.WriteTexture(tex, [|255uy;0uy;0uy;255uy;0uy;255uy;0uy;255uy|], 8u, 2u, 1u)
    let sampler = dev.CreateSampler { AddressModeU=AddressMode.ClampToEdge; AddressModeV=AddressMode.ClampToEdge; AddressModeW=AddressMode.ClampToEdge
                                      MinFilter=FilterMode.Nearest; MagFilter=FilterMode.Nearest; MipmapFilter=FilterMode.Nearest; MaxAnisotropy=1.0f; Compare=Option.None }
    let buffer usage (values: Array) =
        let bytes = Array.zeroCreate<byte> (Buffer.ByteLength values)
        Buffer.BlockCopy(values,0,bytes,0,bytes.Length)
        let buf = dev.CreateBuffer { Label="data"; Size=uint64 bytes.Length; Usage=usage ||| BufferUsage.CopyDst }
        dev.WriteBuffer(buf,0UL,bytes)
        buf
    let tint = buffer BufferUsage.Uniform [|1.f;1.f;1.f;0.5f|]
    let vertices = [|-1.f;-1.f;0.8f;1.f;0.f;0.f; 1.f;-1.f;0.8f;1.f;1.f;0.f
                     1.f;1.f;0.8f;1.f;1.f;1.f; -1.f;1.f;0.8f;1.f;0.f;1.f|]
    let vb = buffer BufferUsage.Vertex vertices
    let layout = dev.CreateBindGroupLayout { Label="sample"; Entries= [| for binding,ty in [0u,UniformBuffer;1u,SampledTexture;3u,Sampler] ->
                                                                            { Binding=binding; Type=ty; Visibility=ShaderStage.Fragment } |] }
    let bindTint tint offset =
        dev.CreateBindGroup { Label="sample"; Layout=layout
                              Entries=[|{ Binding=0u; Resource=BufferBinding(tint,offset,16UL) }; { Binding=1u; Resource=TextureViewBinding view }
                                        { Binding=3u; Resource=SamplerBinding sampler }|] }
    let bg = bindTint tint 0UL
    let alpha = { SrcFactor=BlendFactor.One; DstFactor=BlendFactor.OneMinusSrcAlpha; Operation=BlendOperation.Add }
    let blend = { Color={ alpha with SrcFactor=BlendFactor.SrcAlpha }; Alpha=alpha }
    let pipeline = dev.CreateRenderPipeline {
        Label="quad"; VertexShader=vs; FragmentShader=Some fs; VertexEntryPoint="main"; FragmentEntryPoint="main"; BindGroupLayouts=[|layout|]
        VertexBuffers=[|{ ArrayStride=24UL; StepMode=VertexStepMode.Vertex
                          Attributes=[|{ ShaderLocation=4u; Format=VertexFormat.Float32x2; Offset=16UL }; { ShaderLocation=1u; Format=VertexFormat.Float32x4; Offset=0UL }|] }|]
        Targets=[|{ Format=RGBA8Unorm; WriteMask=ColorWriteMask.All; Blend=Some blend }|]
        Primitive={ Topology=TriangleList; FrontFace=FrontFace.CCW; CullMode=CullMode.None }
        DepthStencil=Some { Format=Depth32Float; DepthCompare=CompareFunction.Less; DepthWriteEnabled=true } } |> unwrap
    dev.DestroyShaderModule vs
    dev.DestroyShaderModule fs
    let readback = dev.CreateBuffer { Label="pixels"; Size=1024UL; Usage=BufferUsage.CopyDst }
    let drawBuffers name format vb bg ib indexOffset =
        let enc = dev.CreateCommandEncoder()
        let pass = enc.BeginRenderPass {
            Label="quad"; ColorAttachments=[|{ View=target; LoadOp=LoadOp.Clear; StoreOp=StoreOp.Store; ClearValue={ R=0.f; G=0.f; B=1.f; A=1.f } }|]
            DepthStencilAttachment=Some { View=depth; DepthLoadOp=LoadOp.Clear; DepthStoreOp=StoreOp.Discard; DepthClearValue=0.5f
                                          StencilLoadOp=LoadOp.Load; StencilStoreOp=StoreOp.Discard; StencilClearValue=0u } }
        pass.SetPipeline pipeline
        pass.SetBindGroup(0u,bg)
        pass.SetVertexBuffer(0u,vb,0UL)
        pass.SetIndexBuffer(ib,format,indexOffset)
        pass.SetScissorRect(1u,1u,14u,14u)
        // Fragment depth (0.25) passes where vertex depth (0.8) would fail;
        // the duplicate draw must be rejected by the first draw's depth write.
        pass.DrawIndexed(6u,1u,1u,-1,0u)
        pass.DrawIndexed(6u,1u,1u,-1,0u)
        pass.End()
        enc.CopyTextureToBuffer(color,0u,0u,16u,16u,readback,0UL,64u)
        let fence = dev.Submit [|enc.Finish()|]
        if not (dev.WaitFence(fence,1000000000UL)) then failwith "fence timeout"
        let pixels = Array.zeroCreate<byte> 1024
        dev.ReadBuffer(readback,0UL,pixels)
        for y = 0 to 15 do
            for x = 0 to 15 do
                let outside = x=0 || x=15 || y=0 || y=15
                let expected = if outside then [|0;0;255;255|] elif x<8 then [|128;0;127;255|] else [|0;128;127;255|]
                let off = (16*y+x)*4
                for c = 0 to 3 do
                    if abs(int pixels.[off+c]-expected.[c])>1 then failwithf "%A at (%d,%d) expected %A, got %A" format x y expected pixels.[off..off+3]
        printfn "PASS: Gpu/1 %A indexed, sampled, blended, depth-tested quad (%s)" format name
    let draw format indexSize (indices:Array) =
        let ib = buffer BufferUsage.Index indices
        drawBuffers "separate buffers" format vb bg ib indexSize
        dev.DestroyBuffer ib
    let indices16 = [|0us;0us;1us;2us;3us;1us;3us;4us|]
    draw IndexFormat.Uint16 2UL indices16
    draw IndexFormat.Uint32 4UL [|0u;0u;1u;2u;3u;1u;3u;4u|]
    // One buffer in all three roles: virglrenderer rejects the combined bind flags 0x70.
    // Vertices at 0, indices at 96, tint at 256 (the usual uniform offset alignment).
    let bytes = Array.zeroCreate<byte> 272
    Buffer.BlockCopy(vertices,0,bytes,0,96)
    Buffer.BlockCopy(indices16,0,bytes,96,16)
    Buffer.BlockCopy([|1.f;1.f;1.f;0.5f|],0,bytes,256,16)
    let packed = buffer (BufferUsage.Vertex ||| BufferUsage.Index ||| BufferUsage.Uniform) bytes
    drawBuffers "one packed buffer" IndexFormat.Uint16 packed (bindTint packed 256UL) packed 98UL

let rejects label (reason: string) action =
    let accepted =
        try
            action ()
            true
        with e when (e :? ArgumentException || e :? InvalidOperationException) && e.Message.Contains(reason) -> false
    if accepted then failwithf "Accepted %s" label

// An asymmetric 8x6 image: x0, y0, x1, y1 and RGB of each rectangle over blue.
let imageRects = [1,1,4,3,(1,0,0); 4,1,7,4,(0,1,0); 2,4,6,6,(1,1,0)]

/// A device in image mode, with functions to create a target and render into it.
let imageDevice format =
    let dev = new VirglDevice(Gpu1Transport(submitImage, releaseTexture))
    let gpu = dev :> IGpuDevice
    let f4 = Vec(F32,4)
    let shader stage inputs outputs instructions =
        let kernel : Kernel =
            { Name="main"; Stage=stage; Inputs=inputs; Outputs=outputs; Uniforms=[]; Textures=[]
              Buffers=[]; SharedBytes=0; Body={ Instrs=instructions }; NextId=3 }
        gpu.CreateShaderModule { Label="image"; Source=IrKernel kernel } |> unwrap
    let vs = shader Stage.Vertex [{ Index=0; Name="position"; Ty=f4 }; { Index=1; Name="color"; Ty=f4 }] [{ Index=0; Name="color"; Ty=f4 }]
                [Instr.LoadInput(1,f4,0); Instr.LoadInput(2,f4,1); Instr.StoreBuiltin(Builtin.Position,1); Instr.StoreOutput(0,2); Instr.Return]
    let fs = shader Stage.Fragment [{ Index=0; Name="color"; Ty=f4 }] [{ Index=0; Name="color"; Ty=f4 }]
                [Instr.LoadInput(1,f4,0); Instr.StoreOutput(0,1); Instr.Return]
    let pipeline = gpu.CreateRenderPipeline {
                        Label="image"; VertexShader=vs; FragmentShader=Some fs; VertexEntryPoint="main"; FragmentEntryPoint="main"; BindGroupLayouts=[||]
                        VertexBuffers=[|{ ArrayStride=32UL; StepMode=VertexStepMode.Vertex
                                          Attributes=[|{ ShaderLocation=0u; Format=VertexFormat.Float32x4; Offset=0UL }; { ShaderLocation=1u; Format=VertexFormat.Float32x4; Offset=16UL }|] }|]
                        Targets=[|{ Format=format; WriteMask=ColorWriteMask.All; Blend=Option.None }|]
                        Primitive={ Topology=TriangleList; FrontFace=FrontFace.CCW; CullMode=CullMode.None }
                        DepthStencil=Option.None } |> unwrap
    // Row zero is at clip-space y = -1. Alpha must not affect presentation.
    let vertices =
        [| for x0,y0,x1,y1,(r,g,b) in imageRects do
               for x,y in [x0,y0; x1,y0; x1,y1; x0,y0; x1,y1; x0,y1] do
                   yield! [|float32 x/4.f-1.f; float32 y/3.f-1.f; 0.f; 1.f; float32 r; float32 g; float32 b; 0.5f|] |]
    let bytes = Array.zeroCreate<byte> (vertices.Length*4)
    Buffer.BlockCopy(vertices,0,bytes,0,bytes.Length)
    let vb = gpu.CreateBuffer { Label="image"; Size=uint64 bytes.Length; Usage=BufferUsage.Vertex ||| BufferUsage.CopyDst }
    gpu.WriteBuffer(vb,0UL,bytes)
    let target () =
        gpu.CreateTexture { Label="image"; Width=8u; Height=6u; DepthOrArrayLayers=1u; MipLevelCount=1u; Dimension=TextureDimension.D2
                            Format=format; Usage=TextureUsage.RenderAttachment ||| TextureUsage.CopySrc }
    let draw tex =
        let view = gpu.CreateTextureView(tex, { Format=Option.None; BaseMipLevel=0u; MipLevelCount=1u; BaseArrayLayer=0u; ArrayLayerCount=1u })
        let enc = gpu.CreateCommandEncoder()
        let pass = enc.BeginRenderPass {
            Label="image"; DepthStencilAttachment=Option.None
            ColorAttachments=[|{ View=view; LoadOp=LoadOp.Clear; StoreOp=StoreOp.Store; ClearValue={ R=0.f; G=0.f; B=1.f; A=0.5f } }|] }
        pass.SetPipeline pipeline
        pass.SetVertexBuffer(0u,vb,0UL)
        pass.Draw(uint32 (vertices.Length/8),1u,0u,0u)
        pass.End()
        let fence = gpu.Submit [|enc.Finish()|]
        if not (gpu.WaitFence(fence,1000000000UL)) then failwith "fence timeout"
    dev, target, draw

// Render and export in one context, then present part of the image from another.
let presentImage (format, imageFormat) = withRenderer (fun () ->
    let desktop, width, height = 100, 16, 12
    // VirtioActor's RESOURCE_CREATE_2D is B8G8R8A8; QEMU makes it a render target with Y_0_TOP (1).
    let desktopFormat = renderVirglFormat RENDER_FMT_BGRA8_UNORM
    virgl_renderer_resource_create([|desktop; RENDER_TARGET_TEX2D; desktopFormat; RENDER_BIND_RENDER_TARGET; width; height; 1;1;0;0;1|], 0n, 0) |> check "create desktop"
    try
        // Every background pixel differs, so a misplaced or flipped blit shows.
        let background = [| for i in 0 .. width*height-1 do yield! [|byte i; byte (255-i); 77uy; 0uy|] |]
        transfer true 0 desktop width height background

        let dev, target, draw = imageDevice format
        let other, otherTarget, otherDraw = imageDevice format
        let gpu = dev :> IGpuDevice
        let export (device: VirglDevice) tex () = device.ExportImage tex |> ignore
        // Identical setup makes these the same-numbered texture on each device.
        // Both are rendered before any foreign export, so an implementation
        // whose per-device IDs collide would find an image of its own.
        let source = target ()
        let otherSource = otherTarget ()
        rejects "export before rendering" "no rendered image" (export dev source)
        otherDraw otherSource
        draw source
        rejects "CPU readback of a rendered image" "no CPU pixels" (fun () ->
            let pixels = gpu.CreateBuffer { Label="pixels"; Size=192UL; Usage=BufferUsage.CopyDst }
            let enc = gpu.CreateCommandEncoder()
            enc.CopyTextureToBuffer(source,0u,0u,8u,6u,pixels,0UL,32u)
            gpu.Submit [|enc.Finish()|] |> ignore)
        // With colliding IDs these would export each device's own image.
        rejects "another device's texture" "Unknown or destroyed" (export dev otherSource)
        rejects "another device's texture, reversed" "Unknown or destroyed" (export other source)
        // The rejected requests must not have consumed either image, and later
        // draws or exports elsewhere must not supersede one.
        let ticket = dev.ExportImage source
        rejects "a duplicate export" "already exported" (export dev source)
        let newer = target ()
        draw newer
        let otherTicket = other.ExportImage otherSource
        rejects "a duplicate export after drawing elsewhere" "already exported" (export dev source)
        draw source
        let tickets = [ticket; otherTicket; dev.ExportImage newer; dev.ExportImage source]
        if List.exists (fun t -> t <= 0) tickets || (List.distinct tickets).Length <> tickets.Length then
            failwithf "Expected distinct positive tickets, got %A" tickets
        let held = livePersistent ()
        gpu.DestroyTexture newer
        if livePersistent () <> held-1 then failwith "Destroying a texture did not release its storage"
        rejects "a destroyed texture" "Unknown or destroyed" (export dev newer)
        gpu.Dispose()
        (other :> IGpuDevice).Dispose()

        // Only the ticket's resource outlives the render context and device.
        let sx, sy, dx, dy, w, h = 2, 1, 5, 3, 5, 4
        let image = images.[ticket]
        virgl_renderer_context_create(2, 7, "present") |> check "create present context"
        try
            virgl_renderer_ctx_attach_resource(2, image)
            virgl_renderer_ctx_attach_resource(2, desktop)
            let blit = renderImageBlit image (renderVirglFormat imageFormat) desktop desktopFormat sx sy dx dy w h
            virgl_renderer_submit_cmd(blit, 2, blit.Length) |> check "present"
        finally virgl_renderer_context_destroy(2)

        let pixels = Array.zeroCreate<byte> background.Length
        transfer false 0 desktop width height pixels
        if List.ofSeq reads <> [desktop] then failwithf "Expected only a desktop readback, got %A" (List.ofSeq reads)
        for y = 0 to height-1 do
            for x = 0 to width-1 do
                let off = (width*y+x)*4
                let expected =
                    if x >= dx && x < dx+w && y >= dy && y < dy+h then
                        let u, v = x-dx+sx, y-dy+sy
                        let r, g, b =
                            imageRects |> List.tryPick (fun (x0,y0,x1,y1,rgb) -> if u >= x0 && u < x1 && v >= y0 && v < y1 then Some rgb else Option.None)
                            |> Option.defaultValue (0,0,1)
                        [|byte (b*255); byte (g*255); byte (r*255)|]
                    else background.[off..off+3]
                // Presentation ignores alpha, so inside the image only BGR is
                // specified. Outside it, all four bytes must be untouched.
                let actual = pixels.[off..off+expected.Length-1]
                if actual <> expected then failwithf "%A image: desktop (%d,%d) expected BGR(A) %A, got %A" format x y expected actual
        printfn "PASS: Gpu/1 %A image export, clipped cross-context presentation, no target readback" format
    finally virgl_renderer_resource_unref desktop)

let red, green, blue, yellow, black = (1,0,0), (0,1,0), (0,0,1), (1,1,0), (0,0,0)

/// Six vertices of position and attribute for a rectangle given in pixels.
/// `attribute` maps each corner, (0,0) to (1,1), to four floats.
let quad width height (x0,y0,x1,y1) (z: float32) (attribute: float32 -> float32 -> float32[]) =
    [| for cx,cy in [0,0; 1,0; 1,1; 0,0; 1,1; 0,1] do
           let x, y = (if cx = 0 then x0 else x1), (if cy = 0 then y0 else y1)
           yield! [|2.f*float32 x/float32 width-1.f; 2.f*float32 y/float32 height-1.f; z; 1.f|]
           yield! attribute (float32 cx) (float32 cy) |]
let solid (r,g,b) (_: float32) (_: float32) = [|float32 r; float32 g; float32 b; 1.f|]
let upright (u: float32) (v: float32) = [|u; v; 0.f; 1.f|]
let mirrored (u: float32) (v: float32) = [|1.f-u; v; 0.f; 1.f|]

/// A uniform load's byte offset: a literal, or a value from the vertex buffer.
type UniformOffset =
    | StaticAt of uint32
    | DynamicAt of uint32

/// An image-mode device with a depth-tested solid pipeline, an untested solid
/// one and a texturing one.
type Scene(format: TextureFormat, width: int, height: int, depthFormat: TextureFormat, transport: Gpu1Transport) =
    let dev = new VirglDevice(transport)
    let gpu = dev :> IGpuDevice
    let f4 = Vec(F32,4)
    let f2 = Vec(F32,2)
    let shader stage inputs outputs textures instructions =
        let kernel : Kernel =
            { Name="main"; Stage=stage; Inputs=inputs; Outputs=outputs; Uniforms=[]; Textures=textures
              Buffers=[]; SharedBytes=0; Body={ Instrs=instructions }; NextId=4 }
        gpu.CreateShaderModule { Label="scene"; Source=IrKernel kernel } |> unwrap
    let vertexShader ty =
        shader Stage.Vertex [{ Index=0; Name="position"; Ty=f4 }; { Index=1; Name="attribute"; Ty=ty }] [{ Index=0; Name="attribute"; Ty=ty }] []
            [Instr.LoadInput(1,f4,0); Instr.LoadInput(2,ty,1); Instr.StoreBuiltin(Builtin.Position,1); Instr.StoreOutput(0,2); Instr.Return]
    let layout =
        gpu.CreateBindGroupLayout { Label="scene"; Entries=[| for binding,ty in [1u,SampledTexture; 3u,Sampler] ->
                                                                 { Binding=binding; Type=ty; Visibility=ShaderStage.Fragment } |] }
    let sampler =
        gpu.CreateSampler { AddressModeU=AddressMode.ClampToEdge; AddressModeV=AddressMode.ClampToEdge; AddressModeW=AddressMode.ClampToEdge
                            MinFilter=FilterMode.Nearest; MagFilter=FilterMode.Nearest; MipmapFilter=FilterMode.Nearest; MaxAnisotropy=1.0f; Compare=Option.None }
    let pipelineOf topology vs fs attribute layouts depth =
        gpu.CreateRenderPipeline {
            Label="scene"; VertexShader=vs; FragmentShader=Some fs; VertexEntryPoint="main"; FragmentEntryPoint="main"; BindGroupLayouts=layouts
            VertexBuffers=[|{ ArrayStride=32UL; StepMode=VertexStepMode.Vertex
                              Attributes=[|{ ShaderLocation=0u; Format=VertexFormat.Float32x4; Offset=0UL }; { ShaderLocation=1u; Format=attribute; Offset=16UL }|] }|]
            Targets=[|{ Format=format; WriteMask=ColorWriteMask.All; Blend=Option.None }|]
            Primitive={ Topology=topology; FrontFace=FrontFace.CCW; CullMode=CullMode.None }
            DepthStencil=depth } |> unwrap
    let pipeline = pipelineOf TriangleList
    let solidVs = vertexShader f4
    let solidFs =
        shader Stage.Fragment [{ Index=0; Name="attribute"; Ty=f4 }] [{ Index=0; Name="color"; Ty=f4 }] []
            [Instr.LoadInput(1,f4,0); Instr.StoreOutput(0,1); Instr.Return]
    let textureFs =
        shader Stage.Fragment [{ Index=0; Name="attribute"; Ty=f2 }] [{ Index=0; Name="color"; Ty=f4 }] [{ Binding=1; Name="texture" }]
            [Instr.LoadInput(1,f2,0); Instr.SampleTextureWithSampler(2,f4,1,3,1); Instr.StoreOutput(0,2); Instr.Return]
    let flat = pipeline solidVs solidFs VertexFormat.Float32x4 [||] Option.None
    let tested =
        pipeline solidVs solidFs VertexFormat.Float32x4 [||]
            (Some { Format=depthFormat; DepthCompare=CompareFunction.Less; DepthWriteEnabled=true })
    let textured = pipeline (vertexShader f2) textureFs VertexFormat.Float32x2 [|layout|] Option.None
    let draw pipe (group: GpuBindGroup option) (vertices: float32[]) =
        let bytes = Array.zeroCreate<byte> (vertices.Length*4)
        Buffer.BlockCopy(vertices,0,bytes,0,bytes.Length)
        let vb = gpu.CreateBuffer { Label="scene"; Size=uint64 bytes.Length; Usage=BufferUsage.Vertex ||| BufferUsage.CopyDst }
        gpu.WriteBuffer(vb,0UL,bytes)
        fun (pass: IGpuRenderPass) ->
            pass.SetPipeline pipe
            group |> Option.iter (fun g -> pass.SetBindGroup(0u,g))
            pass.SetVertexBuffer(0u,vb,0UL)
            pass.Draw(uint32 (vertices.Length/8),1u,0u,0u)
    let record view clear (depthStencil: RenderPassDepthStencilAttachment option) (draws: (IGpuRenderPass -> unit) list) =
        fun (enc: IGpuCommandEncoder) ->
            let r, g, b = defaultArg clear black
            let pass = enc.BeginRenderPass {
                Label="scene"; DepthStencilAttachment=depthStencil
                ColorAttachments=[|{ View=view; LoadOp=(if Option.isSome clear then LoadOp.Clear else LoadOp.Load); StoreOp=StoreOp.Store
                                     ClearValue={ R=float32 r; G=float32 g; B=float32 b; A=1.f } }|] }
            for draw in draws do draw pass
            pass.End()

    new(format, width, height, depthFormat) =
        Scene(format, width, height, depthFormat, Gpu1Transport(submitImage, releaseTexture))
    new(format, width, height) = Scene(format, width, height, Depth32Float)
    member _.Device = dev
    member _.Gpu = gpu
    member _.Dispose() = gpu.Dispose()
    member _.Export tex = dev.ExportImage tex
    member _.Quad rect z attribute = quad width height rect z attribute
    /// A texture of the scene's size, and its view.
    member _.Texture(fmt, usage) =
        let tex = gpu.CreateTexture { Label="scene"; Width=uint32 width; Height=uint32 height; DepthOrArrayLayers=1u; MipLevelCount=1u
                                      Dimension=TextureDimension.D2; Format=fmt; Usage=usage }
        tex, gpu.CreateTextureView(tex, { Format=Option.None; BaseMipLevel=0u; MipLevelCount=1u; BaseArrayLayer=0u; ArrayLayerCount=1u })
    /// Colors in row order from the first row, in the scene's byte order.
    member s.Texels(colors: (int*int*int)[]) =
        s.ByteTexels(colors |> Array.map (fun (r,g,b) -> r*255, g*255, b*255))
    /// As Texels, but each channel is a byte value, 0 to 255.
    member _.ByteTexels(colors: (int*int*int)[]) : byte[] =
        [| for r,g,b in colors do
               let r, g, b = byte r, byte g, byte b
               yield! (if format = BGRA8Unorm then [|b;g;r;255uy|] else [|r;g;b;255uy|]) |]
    member _.Flat vertices = draw flat Option.None vertices
    member _.Tested vertices = draw tested Option.None vertices
    /// As Flat, but with vertices from the start of a buffer, and `count` 32-bit
    /// indices at `offset` in the same buffer.
    member _.Indexed(buffer: GpuBuffer, offset: uint64, count: uint32) =
        fun (pass: IGpuRenderPass) ->
            pass.SetPipeline flat
            pass.SetVertexBuffer(0u,buffer,0UL)
            pass.SetIndexBuffer(buffer,IndexFormat.Uint32,offset)
            pass.DrawIndexed(count,1u,0u,0,0u)
    /// As Flat, but the color's bits cross to the fragment shader as integers,
    /// which are not interpolated: each triangle has its first vertex's color.
    member _.IntegerVarying topology vertices =
        let u4 = Vec(U32,4)
        let vs =
            shader Stage.Vertex [{ Index=0; Name="position"; Ty=f4 }; { Index=1; Name="attribute"; Ty=f4 }] [{ Index=0; Name="bits"; Ty=u4 }] []
                [Instr.LoadInput(1,f4,0); Instr.LoadInput(2,f4,1); Instr.Un(3,u4,UnOp.BitcastFToU,2)
                 Instr.StoreBuiltin(Builtin.Position,1); Instr.StoreOutput(0,3); Instr.Return]
        let fs =
            shader Stage.Fragment [{ Index=0; Name="bits"; Ty=u4 }] [{ Index=0; Name="color"; Ty=f4 }] []
                [Instr.LoadInput(1,u4,0); Instr.Un(2,f4,UnOp.BitcastUToF,1); Instr.StoreOutput(0,2); Instr.Return]
        draw (pipelineOf topology vs fs VertexFormat.Float32x4 [||] Option.None) Option.None vertices
    member _.Textured view vertices =
        let group = gpu.CreateBindGroup { Label="scene"; Layout=layout
                                          Entries=[|{ Binding=1u; Resource=TextureViewBinding view }; { Binding=3u; Resource=SamplerBinding sampler }|] }
        draw textured (Some group) vertices
    /// Draw with a color that the vertex shader reads from a uniform buffer.
    member _.VertexUniform (r,g,b) vertices =
        let kernel : Kernel =
            { Name="main"; Stage=Stage.Vertex; Inputs=[{ Index=0; Name="position"; Ty=f4 }]; Outputs=[{ Index=0; Name="attribute"; Ty=f4 }]
              Uniforms=[{ Set=0; Binding=0; Name="color"; Ty=f4 }]; Textures=[]; Buffers=[]; SharedBytes=0; NextId=3
              Body={ Instrs=[Instr.LoadInput(1,f4,0); Instr.LoadUniform(2,f4,0,0); Instr.StoreBuiltin(Builtin.Position,1)
                             Instr.StoreOutput(0,2); Instr.Return] } }
        let vs = gpu.CreateShaderModule { Label="uniform"; Source=IrKernel kernel } |> unwrap
        let layout = gpu.CreateBindGroupLayout { Label="uniform"; Entries=[|{ Binding=0u; Type=UniformBuffer; Visibility=ShaderStage.Vertex }|] }
        let bytes = Array.zeroCreate<byte> 16
        Buffer.BlockCopy([|float32 r; float32 g; float32 b; 1.f|],0,bytes,0,16)
        let color = gpu.CreateBuffer { Label="uniform"; Size=16UL; Usage=BufferUsage.Uniform ||| BufferUsage.CopyDst }
        gpu.WriteBuffer(color,0UL,bytes)
        let group = gpu.CreateBindGroup { Label="uniform"; Layout=layout; Entries=[|{ Binding=0u; Resource=BufferBinding(color,0UL,16UL) }|] }
        draw (pipeline vs solidFs VertexFormat.Float32x4 [|layout|] Option.None) (Some group) vertices
    /// A shader declaring uniform bindings 0 to count-1, which loads `width` floats
    /// from one of them and outputs the three given lanes as a color.
    member _.UniformLoadShader stage count binding width (offset: UniformOffset) (lanes: int list) =
        let scalar = Scalar F32
        let vertex = (stage = Stage.Vertex)
        let attribute = if vertex then 1 else 0
        let attributeInput : InputDecl = { Index=attribute; Name="attribute"; Ty=f4 }
        let inputs : InputDecl list = if vertex then [{ Index=0; Name="position"; Ty=f4 }; attributeInput] else [attributeInput]
        let offsetCode =
            match offset with
            | StaticAt n -> [Instr.Const(3,Scalar U32,CU32 n)]
            | DynamicAt _ -> [Instr.LoadInput(1,f4,attribute); Instr.Extract(2,scalar,1,0); Instr.Un(3,Scalar U32,UnOp.FToU,2)]
        let colorCode =
            if width = 1 then [Instr.LoadUniformOffset(4,scalar,0,binding,3); Instr.Compose(8,f4,[4;4;4;4])]
            else
                [Instr.LoadUniformOffset(4,Vec(F32,width),0,binding,3)]
                @ (lanes |> List.mapi (fun i lane -> Instr.Extract(5+i,scalar,4,min lane (width-1))))
                @ [Instr.Compose(8,f4,[5;6;7;7])]
        let positionCode = if vertex then [Instr.LoadInput(9,f4,0); Instr.StoreBuiltin(Builtin.Position,9)] else []
        let kernel : Kernel =
            { Name="main"; Stage=stage; Inputs=inputs
              Outputs=[{ Index=0; Name="color"; Ty=f4 }]
              Uniforms=[ for i in 0 .. count-1 -> { Set=0; Binding=i; Name="data" + string i; Ty=f4 } ]
              Textures=[]; Buffers=[]; SharedBytes=0; NextId=10
              Body={ Instrs=offsetCode @ colorCode @ positionCode @ [Instr.StoreOutput(0,8); Instr.Return] } }
        gpu.CreateShaderModule { Label="uniform load"; Source=IrKernel kernel }
    /// Draw a rectangle with UniformLoadShader. Sources are (buffer, offset, size).
    member s.UniformLoad stage (sources: (GpuBuffer * uint64 * uint64) list) binding components (offset: UniformOffset) lanes rect =
        let load = s.UniformLoadShader stage sources.Length binding components offset lanes |> unwrap
        let vs, fs, visibility =
            if stage = Stage.Vertex then load, solidFs, ShaderStage.Vertex else solidVs, load, ShaderStage.Fragment
        let layout =
            gpu.CreateBindGroupLayout { Label="uniform load"; Entries=[| for i in 0 .. sources.Length-1 ->
                                                                            { Binding=uint32 i; Type=UniformBuffer; Visibility=visibility } |] }
        let group =
            gpu.CreateBindGroup { Label="uniform load"; Layout=layout
                                  Entries=[| for i, (buffer, start, size) in List.indexed sources ->
                                                { Binding=uint32 i; Resource=BufferBinding(buffer,start,size) } |] }
        // The half survives rounding in interpolation; the shader truncates it.
        let x = match offset with StaticAt _ -> 0.f | DynamicAt n -> float32 n + 0.5f
        draw (pipeline vs fs VertexFormat.Float32x4 [|layout|] Option.None) (Some group) (quad width height rect 0.f (fun _ _ -> [|x;0.f;0.f;1.f|]))
    /// One render pass. `clear` is a color, or None to load. `depth` is a view
    /// and a clear value, or None to load.
    member _.Pass(view, clear, depth: (GpuTextureView * float32 option) option, draws: (IGpuRenderPass -> unit) list) =
        let depthStencil : RenderPassDepthStencilAttachment option =
            depth |> Option.map (fun (view, value) ->
                { View=view; DepthLoadOp=(if value.IsSome then LoadOp.Clear else LoadOp.Load); DepthStoreOp=StoreOp.Store
                  DepthClearValue=defaultArg value 0.f
                  StencilLoadOp=LoadOp.Load; StencilStoreOp=StoreOp.Discard; StencilClearValue=0u })
        record view clear depthStencil draws
    /// As Pass, but both depth and stencil are stored, and each is cleared to a
    /// value or, for None, loaded.
    member _.StencilPass(view, clear, depthView: GpuTextureView, depth: float32 option, stencil: uint32 option, draws) =
        let load cleared = if cleared then LoadOp.Clear else LoadOp.Load
        let depthStencil : RenderPassDepthStencilAttachment =
            { View=depthView; DepthLoadOp=load depth.IsSome; DepthStoreOp=StoreOp.Store; DepthClearValue=defaultArg depth 0.f
              StencilLoadOp=load stencil.IsSome; StencilStoreOp=StoreOp.Store; StencilClearValue=defaultArg stencil 0u }
        record view clear (Some depthStencil) draws
    /// A pipeline for these targets, whose shader writes its color to target 0, and the
    /// same with red, green and blue replaced by green, blue and red to target 1.
    member _.PairPipeline(targets: ColorTargetState[]) =
        let scalar = Scalar F32
        let kernel : Kernel =
            { Name="main"; Stage=Stage.Fragment; Inputs=[{ Index=0; Name="attribute"; Ty=f4 }]
              Outputs=[{ Index=0; Name="first"; Ty=f4 }; { Index=1; Name="second"; Ty=f4 }]
              Uniforms=[]; Textures=[]; Buffers=[]; SharedBytes=0; NextId=7
              Body={ Instrs=[Instr.LoadInput(1,f4,0); Instr.Extract(2,scalar,1,0); Instr.Extract(3,scalar,1,1)
                             Instr.Extract(4,scalar,1,2); Instr.Extract(5,scalar,1,3); Instr.Compose(6,f4,[3;4;2;5])
                             Instr.StoreOutput(0,1); Instr.StoreOutput(1,6); Instr.Return] } }
        let fs = gpu.CreateShaderModule { Label="pair"; Source=IrKernel kernel } |> unwrap
        gpu.CreateRenderPipeline {
            Label="pair"; VertexShader=solidVs; FragmentShader=Some fs; VertexEntryPoint="main"; FragmentEntryPoint="main"; BindGroupLayouts=[||]
            VertexBuffers=[|{ ArrayStride=32UL; StepMode=VertexStepMode.Vertex
                              Attributes=[|{ ShaderLocation=0u; Format=VertexFormat.Float32x4; Offset=0UL }
                                           { ShaderLocation=1u; Format=VertexFormat.Float32x4; Offset=16UL }|] }|]
            Targets=targets
            Primitive={ Topology=TriangleList; FrontFace=FrontFace.CCW; CullMode=CullMode.None }
            DepthStencil=Option.None }
    member _.DrawWith pipe vertices = draw pipe Option.None vertices
    /// One render pass with several color targets, each cleared to a color or, for
    /// None, loaded.
    member _.ManyPass(targets: (GpuTextureView * (int*int*int) option) list, draws: (IGpuRenderPass -> unit) list) =
        fun (enc: IGpuCommandEncoder) ->
            let attach (view: GpuTextureView, clear: (int*int*int) option) : RenderPassColorAttachment =
                let r, g, b = defaultArg clear black
                { View=view; LoadOp=(if clear.IsSome then LoadOp.Clear else LoadOp.Load); StoreOp=StoreOp.Store
                  ClearValue={ R=float32 r; G=float32 g; B=float32 b; A=1.f } }
            let pass = enc.BeginRenderPass {
                Label="many"; DepthStencilAttachment=Option.None
                ColorAttachments=targets |> List.map attach |> Array.ofList }
            for draw in draws do draw pass
            pass.End()
    /// Record all passes into one submission.
    member _.Submit(passes: (IGpuCommandEncoder -> unit) list) =
        let enc = gpu.CreateCommandEncoder()
        for pass in passes do pass enc
        let fence = gpu.Submit [|enc.Finish()|]
        if not (gpu.WaitFence(fence,1000000000UL)) then failwith "fence timeout"
    /// Read back a retained image, bypassing Gpu/1, and compare every pixel.
    member s.Expect(label: string, ticket: int, expected: int -> int -> int*int*int) : unit =
        let scaled x y =
            let r, g, b = expected x y
            r*255, g*255, b*255
        s.ExpectBytes(label, ticket, scaled)
    /// As Expect, but each channel is a byte value, 0 to 255.
    member _.ExpectBytes(label: string, ticket: int, expected: int -> int -> int*int*int) : unit =
        let pixels = Array.zeroCreate<byte> (width*height*4)
        transfer false 0 images.[ticket] width height pixels
        for y = 0 to height-1 do
            for x = 0 to width-1 do
                let off = (width*y+x)*4
                let r, b = if format = BGRA8Unorm then (off+2, off) else (off, off+2)
                let wanted = expected x y
                let actual = int pixels.[r], int pixels.[off+1], int pixels.[b]
                if actual <> wanted then
                    failwithf "%s, %A (%d,%d): expected %A, got %A" label format x y wanted actual

let attachment = TextureUsage.RenderAttachment
let sampled = TextureUsage.RenderAttachment ||| TextureUsage.TextureBinding ||| TextureUsage.CopyDst

// Color and depth persist across submissions, each of which has a new context,
// on two interleaved devices whose resource IDs are the same.
let loadAcrossFrames format = withRenderer (fun () ->
    let a, b = Scene(format,16,16), Scene(format,16,16)
    let start (s: Scene) =
        let color, view = s.Texture(format,attachment)
        let _, depth = s.Texture(Depth32Float,attachment)
        color, view, depth
    let colorA, viewA, depthA = start a
    let colorB, viewB, depthB = start b
    let left, all, top = (0,0,8,16), (0,0,16,16), (0,0,16,4)

    a.Submit [a.Pass(viewA, Some blue, Some(depthA, Some 1.f), [a.Tested(a.Quad left 0.25f (solid red))])]
    b.Submit [b.Pass(viewB, Some black, Some(depthB, Some 1.f), [b.Tested(b.Quad left 0.75f (solid yellow))])]
    let a1, b1 = a.Export colorA, b.Export colorB

    // Behind a's first quad, but in front of b's.
    a.Submit [a.Pass(viewA, Option.None, Some(depthA, Option.None), [a.Tested(a.Quad all 0.5f (solid green))])]
    b.Submit [b.Pass(viewB, Option.None, Some(depthB, Option.None), [b.Tested(b.Quad all 0.5f (solid red))])]
    let b2, a2 = b.Export colorB, a.Export colorA

    a.Submit [a.Pass(viewA, Option.None, Some(depthA, Option.None), [a.Tested(a.Quad top 0.125f (solid yellow))])]
    // Behind everything so far, on both devices.
    a.Submit [a.Pass(viewA, Option.None, Some(depthA, Option.None), [a.Tested(a.Quad all 0.625f (solid black))])]
    b.Submit [b.Pass(viewB, Option.None, Some(depthB, Option.None), [b.Tested(b.Quad all 0.625f (solid blue))])]
    let a3, b3 = a.Export colorA, b.Export colorB

    // Loading color without depth must keep what is not drawn.
    a.Submit [a.Pass(viewA, Option.None, Option.None, [a.Flat(a.Quad (4,4,12,12) 0.f (solid blue))])]
    let a4 = a.Export colorA

    // A new attachment is zero: black, and nearer than any positive depth.
    let zeroColor, zeroView = a.Texture(format,attachment)
    let _, zeroDepth = a.Texture(Depth32Float,attachment)
    a.Submit [a.Pass(zeroView, Option.None, Some(zeroDepth, Option.None), [a.Tested(a.Quad all 0.5f (solid red))])]
    let zero = a.Export zeroColor
    a.Dispose()
    b.Dispose()

    // Read every image only now, after all later rendering and disposal.
    let third x y = if y < 4 then yellow elif x < 8 then red else green
    a.Expect("first frame", a1, fun x _ -> if x < 8 then red else blue)
    a.Expect("depth load", a2, fun x _ -> if x < 8 then red else green)
    a.Expect("second depth load", a3, third)
    a.Expect("color load", a4, fun x y -> if x >= 4 && x < 12 && y >= 4 && y < 12 then blue else third x y)
    a.Expect("zeroed attachments", zero, fun _ _ -> black)
    b.Expect("other device, first frame", b1, fun x _ -> if x < 8 then yellow else black)
    b.Expect("other device, depth load", b2, fun _ _ -> red)
    b.Expect("other device, second depth load", b3, fun _ _ -> red)
    printfn "PASS: Gpu/1 %A color and depth load across submissions, interleaved devices, immutable exports" format)

// Depth and stencil of one D24S8 attachment are cleared separately and survive
// submissions, each of which has a new context. Gpu/1 never lets a client read
// them, so this test reads the cached host resource through virglrenderer.
let depthStencil format = withRenderer (fun () ->
    let s = Scene(format,16,16,Depth24PlusStencil8)
    let color, view = s.Texture(format,attachment)
    let depthTexture, depth = s.Texture(Depth24PlusStencil8,attachment)
    let left, all = (0,0,8,16), (0,0,16,16)
    let device = ref 0
    let words () =
        let slot =
            seam.Clients.[0].Cache
            |> Array.filter (fun c -> c.CacheKey <> 0 && c.CacheFormat = RENDER_FMT_DEPTH24_STENCIL8)
            |> Array.exactlyOne
        if device.Value = 0 then device.Value <- slot.CacheDevice
        if slot.CacheDevice <> device.Value then failwith "The D24S8 attachment was replaced"
        // Nonzero, so a transfer that writes nothing cannot pass for zeros.
        let bytes = Array.create<byte> 1024 0xCCuy
        transfer false 0 device.Value 16 16 bytes
        Array.init 256 (fun i -> BitConverter.ToUInt32(bytes, 4*i))
    let submit clear depthValue stencil draws =
        s.Submit [s.StencilPass(view, clear, depth, depthValue, stencil, draws)]

    // Loading a new attachment finds zeros in both.
    submit (Some black) Option.None Option.None []
    if words () |> Array.exists ((<>) 0u) then failwith "A new D24S8 attachment is not zero"

    // S8_UINT_Z24_UNORM (GL_UNSIGNED_INT_24_8): stencil is the low byte, depth
    // the high 24 bits, and depth 1.0 is all ones.
    submit (Some blue) (Some 1.f) (Some 0x5Au) []
    words () |> Array.iteri (fun i w ->
        if w <> 0xFFFFFF5Au then failwithf "Full clear, word %d: expected 0xFFFFFF5A, got 0x%08X" i w)
    let expect label (depthAt: int -> float) (stencil: uint32) =
        words () |> Array.iteri (fun i w ->
            let d, st = w >>> 8, w &&& 0xFFu
            if st <> stencil || abs (float d - depthAt (i%16) * 16777215.0) > 2.0 then
                failwithf "%s (%d,%d): expected depth %g and stencil 0x%02X, got 0x%06X and 0x%02X" label (i%16) (i/16) (depthAt (i%16)) stencil d st)

    // Load both: draws test and write depth, and leave stencil alone.
    submit Option.None Option.None Option.None [s.Tested(s.Quad left 0.25f (solid red))]
    expect "first load" (fun x -> if x < 8 then 0.25 else 1.0) 0x5Au
    submit Option.None Option.None Option.None [s.Tested(s.Quad all 0.5f (solid green))]
    expect "second load" (fun x -> if x < 8 then 0.25 else 0.5) 0x5Au
    let loaded = s.Export color

    // Clear each without the other.
    submit Option.None (Some 0.75f) Option.None []
    expect "depth-only clear" (fun _ -> 0.75) 0x5Au
    submit Option.None Option.None (Some 0xA5u) []
    expect "stencil-only clear" (fun _ -> 0.75) 0xA5u
    submit Option.None Option.None Option.None [s.Tested(s.Quad all 0.875f (solid black)); s.Tested(s.Quad left 0.5f (solid yellow))]
    expect "load after separate clears" (fun x -> if x < 8 then 0.5 else 0.75) 0xA5u
    let last = s.Export color

    // The client itself has no way to the contents.
    let pixels = s.Gpu.CreateBuffer { Label="pixels"; Size=1024UL; Usage=BufferUsage.CopyDst }
    rejects "D24S8 readback" "unsupported subresource" (fun () ->
        s.Submit [(fun (enc: IGpuCommandEncoder) -> enc.CopyTextureToBuffer(depthTexture,0u,0u,16u,16u,pixels,0UL,64u))])
    rejects "D24S8 upload" "unsupported subresource" (fun () ->
        s.Gpu.WriteTexture(depthTexture, Array.zeroCreate 1024, 64u, 16u, 16u))
    rejects "D24S8 export" "requires a color render attachment" (fun () -> s.Export depthTexture |> ignore)
    expect "after rejections" (fun x -> if x < 8 then 0.5 else 0.75) 0xA5u
    s.Dispose()

    s.Expect("D24S8 depth load", loaded, fun x _ -> if x < 8 then red else green)
    s.Expect("D24S8 after separate clears", last, fun x _ -> if x < 8 then yellow else green)
    printfn "PASS: Gpu/1 %A with D24S8: zeroed, separate clears, depth and stencil load across submissions" format)

// Integer varyings take the first vertex's value, whatever the winding, in lists,
// strips and D3D9 fans expanded to lists.
let firstProvokingVertex format = withRenderer (fun () ->
    let s = Scene(format,16,16)
    let color, view = s.Texture(format,attachment)
    let vertex (x, y, rgb) = Array.append [|x; y; 0.f; 1.f|] (solid rgb 0.f 0.f)
    let render topology vertices =
        s.Submit [s.Pass(view, Some black, Option.None, [s.IntegerVarying topology (Array.collect vertex vertices)])]
        s.Export color
    // Counterclockwise, then clockwise, covering the target between them. Only
    // the first vertex of each triangle is red.
    let windings =
        render TriangleList
            [| -1.f,-1.f,red; 1.f,-1.f,green; 1.f,1.f,blue
               -1.f,-1.f,red; -1.f,1.f,blue; 1.f,1.f,green |]
    // Both cover the 16x8 pixels from (0,0). The 2:1 diagonal passes every pixel
    // center at least a quarter pixel above or below, so no fill rule matters.
    let strip = render TriangleStrip [| -1.f,-1.f,red; 1.f,-1.f,green; -1.f,0.f,blue; 1.f,0.f,yellow |]
    let fan = [| -1.f,-1.f,red; 1.f,-1.f,green; 1.f,0.f,blue; -1.f,0.f,yellow |]
    // D3D9 fans put the center last, so vertices 1 and 2 provoke.
    let fanList = render TriangleList ([|1;2;0; 2;3;0|] |> Array.map (fun i -> fan.[i]))
    s.Dispose()
    s.Expect("first provoking vertex", windings, fun _ _ -> red)
    // Center (x+0.5, y+0.5) is in the first triangle if x+0.5 + 2(y+0.5) < 16.
    s.Expect("strip provoking vertices", strip, fun x y -> if y >= 8 then black elif x+2*y <= 14 then red else green)
    // Here, if x+0.5 > 2(y+0.5).
    s.Expect("fan provoking vertices", fanList, fun x y -> if y >= 8 then black elif x > 2*y then green else blue)
    printfn "PASS: Gpu/1 %A integer varyings from the first vertex: both windings, strip, D3D9 fan" format)

let renderToTexture format = withRenderer (fun () ->
    let s = Scene(format,16,16)
    let target, targetView = s.Texture(format,attachment)
    let second, secondView = s.Texture(format,attachment)
    let _, sourceView = s.Texture(format,sampled)
    let all, left = (0,0,16,16), (0,0,8,16)
    let sample view coordinates = s.Textured view (s.Quad all 0.f coordinates)

    // Within one submission.
    s.Submit [s.Pass(sourceView, Some green, Option.None, [s.Flat(s.Quad left 0.f (solid red))])
              s.Pass(targetView, Some black, Option.None, [sample sourceView upright])]
    let same = s.Export target
    // From an earlier submission.
    s.Submit [s.Pass(targetView, Some black, Option.None, [sample sourceView mirrored])]
    let later = s.Export target
    // Switch between three targets, sampling the source before and after it
    // changes. Its second pass clears, which must not affect the first read.
    s.Submit [s.Pass(targetView, Some black, Option.None, [sample sourceView upright])
              s.Pass(sourceView, Some blue, Option.None, [s.Flat(s.Quad left 0.f (solid yellow))])
              s.Pass(secondView, Some black, Option.None, [sample sourceView upright])
              s.Pass(targetView, Option.None, Option.None, [s.Flat(s.Quad (0,0,16,2) 0.f (solid black))])]
    let before, after = s.Export target, s.Export second
    rejects "sampling the bound target" "cannot sample a bound attachment" (fun () ->
        s.Submit [s.Pass(sourceView, Some black, Option.None, [sample sourceView upright])])
    let _, unusedView = s.Texture(format,sampled)
    rejects "sampling an empty texture" "never uploaded or rendered" (fun () ->
        s.Submit [s.Pass(targetView, Some black, Option.None, [sample unusedView upright])])
    // Neither rejected submission may have changed the source.
    s.Submit [s.Pass(targetView, Some black, Option.None, [sample sourceView upright])]
    let unchanged = s.Export target
    s.Dispose()

    s.Expect("sampled in the same submission", same, fun x _ -> if x < 8 then red else green)
    s.Expect("sampled in a later submission", later, fun x _ -> if x < 8 then green else red)
    s.Expect("sampled before a change", before, fun x y -> if y < 2 then black elif x < 8 then red else green)
    s.Expect("sampled after a change", after, fun x _ -> if x < 8 then yellow else blue)
    s.Expect("sampled after rejections", unchanged, fun x _ -> if x < 8 then yellow else blue)
    printfn "PASS: Gpu/1 %A rendered textures sampled across passes and submissions" format)

// GEOMETRY-LEASES: one buffer of vertices and indices is uploaded by the first draw
// after each change, reused by later submissions, and released with the buffer.
let geometryLeases format = withRenderer (fun () ->
    let s = Scene(format,16,16,Depth32Float,Gpu1Transport(submitImage, submit, releaseTexture, true))
    let target, view = s.Texture(format,attachment)
    let rectA, rectB = (1,2,6,5), (8,3,15,13)
    // Both quads' vertices are always present; the indices select one.
    let vertices = Array.append (s.Quad rectA 0.f (solid red)) (s.Quad rectB 0.f (solid green))
    let indexOffset = vertices.Length*4
    let indexBytes first =
        let bytes = Array.zeroCreate<byte> 24
        Buffer.BlockCopy([|0u;1u;2u;0u;2u;5u|] |> Array.map ((+) first),0,bytes,0,24)
        bytes
    let bytes = Array.append (Array.zeroCreate<byte> indexOffset) (indexBytes 0u)
    Buffer.BlockCopy(vertices,0,bytes,0,indexOffset)
    let packed = s.Gpu.CreateBuffer { Label="geometry"; Size=uint64 bytes.Length
                                      Usage=BufferUsage.Vertex ||| BufferUsage.Index ||| BufferUsage.CopyDst }
    s.Gpu.WriteBuffer(packed,0UL,bytes)

    // Each upload must be of the whole buffer.
    let show label uploads =
        let writes, size = vertexUploadWrites, vertexUploadBytes
        s.Submit [s.Pass(view, Some blue, Option.None, [s.Indexed(packed, uint64 indexOffset, 6u)])]
        let actual = vertexUploadWrites-writes, vertexUploadBytes-size
        let wanted = uploads, int64 (uploads*bytes.Length)
        if actual <> wanted then failwithf "%s, %A: expected (uploads, bytes) %A, got %A" label format wanted actual
        if liveLeases () <> 1 then failwithf "%s, %A: expected one buffer lease, got %d" label format (liveLeases ())
        s.Export target
    let first = show "first indexed draw" 1
    let warm = show "warm indexed draw" 0
    s.Gpu.WriteBuffer(packed, uint64 indexOffset, indexBytes 6u)
    let changed = show "changed indices" 1
    let changedWarm = show "warm changed indices" 0
    s.Gpu.DestroyBuffer packed
    if liveLeases () <> 0 then failwithf "Destroying a buffer left %d leases" (liveLeases ())
    s.Dispose()

    // Images from before the change must not have changed with it.
    let only (x0,y0,x1,y1) color x y = if x >= x0 && x < x1 && y >= y0 && y < y1 then color else blue
    s.Expect("first indexed draw", first, only rectA red)
    s.Expect("warm indexed draw", warm, only rectA red)
    s.Expect("changed indices", changed, only rectB green)
    s.Expect("warm changed indices", changedWarm, only rectB green)
    printfn "PASS: Gpu/1 %A leased indexed geometry: warm reuse, partial index write, release" format)

let uploads format = withRenderer (fun () ->
    let s = Scene(format,16,16)
    let target, targetView = s.Texture(format,attachment)
    let all = (0,0,16,16)
    let show view =
        s.Submit [s.Pass(targetView, Some black, Option.None, [s.Textured view (s.Quad all 0.f upright)])]
        s.Export target
    let fill color = s.Texels (Array.create 256 color)

    // A texture that is only uploaded, before and after it changes.
    let plain, plainView = s.Texture(format, TextureUsage.TextureBinding ||| TextureUsage.CopyDst)
    s.Gpu.WriteTexture(plain, fill red, 64u, 16u, 16u)
    let first = show plainView
    s.Gpu.WriteTexture(plain, s.Texels [| for y in 0..15 do for x in 0..15 -> if x < 8 then yellow else blue |], 64u, 16u, 16u)
    let changed = show plainView

    // Uploaded pixels survive the texture's first use as an attachment, and
    // a partial upload, with padded rows, changes only its part of a rendered one.
    let mixed, mixedView = s.Texture(format,sampled)
    s.Gpu.WriteTexture(mixed, fill green, 64u, 16u, 16u)
    s.Submit [s.Pass(mixedView, Option.None, Option.None, [s.Flat(s.Quad (8,8,16,16) 0.f (solid red))])]
    let promoted = show mixedView
    let padded = [| for _ in 0..1 do for x in 0..7 -> if x < 4 then blue else yellow |]
    s.Gpu.WriteTexture(mixed, s.Texels padded, 32u, 4u, 2u)
    rejects "export of uploaded pixels" "no rendered image" (fun () -> s.Export mixed |> ignore)
    let patched = show mixedView

    // Linear and sRGB views of one linear texture, sampled side by side in one
    // pass, before and after it changes. The target is linear, so it stores
    // sampled values without encoding them.
    let midtones, rawView = s.Texture(format, TextureUsage.TextureBinding ||| TextureUsage.CopyDst)
    let srgb = if format = BGRA8Unorm then BGRA8UnormSrgb else RGBA8UnormSrgb
    let srgbView =
        s.Gpu.CreateTextureView(midtones, { Format=Some srgb; BaseMipLevel=0u; MipLevelCount=1u; BaseArrayLayer=0u; ArrayLayerCount=1u })
    let showBoth color =
        s.Gpu.WriteTexture(midtones, s.ByteTexels (Array.create 256 color), 64u, 16u, 16u)
        s.Submit [s.Pass(targetView, Some black, Option.None,
                         [s.Textured rawView (s.Quad (0,0,8,16) 0.f upright); s.Textured srgbView (s.Quad (8,0,16,16) 0.f upright)])]
        s.Export target
    let decoded = showBoth (64,128,188)
    let redecoded = showBoth (188,64,128)
    s.Dispose()

    let expectMixed x y = if x >= 8 && y >= 8 then red else green
    s.Expect("uploaded texture", first, fun _ _ -> red)
    s.Expect("changed uploaded texture", changed, fun x _ -> if x < 8 then yellow else blue)
    s.Expect("rendering over an upload", promoted, expectMixed)
    s.Expect("partial upload over rendering", patched, fun x y -> if x < 4 && y < 2 then blue else expectMixed x y)
    s.ExpectBytes("linear and sRGB views", decoded, fun x _ -> if x < 8 then (64,128,188) else (13,55,128))
    s.ExpectBytes("linear and sRGB views after a change", redecoded, fun x _ -> if x < 8 then (188,64,128) else (128,13,55))
    printfn "PASS: Gpu/1 %A changed uploads, uploads to rendered textures and sRGB views of linear textures" format)

// Explicit readback of rendered textures: whole, cropped and padded, all four
// channels. It must go through a texture that lasts one submission, and leave the
// attachment, its exports and earlier results alone.
let explicitReadback format = withRenderer (fun () ->
    let width, height = 8, 6
    // The descriptors of the last readback submission.
    let descriptors = ref Array.empty<uint32>
    let read = Gpu1Submit(fun desc stream uploads index result ->
        descriptors.Value <- desc
        submit.Invoke(desc, stream, uploads, index, result))
    let gpu1 = Gpu1Transport(submitImage, read, releaseTexture)
    let transport = gpu1 :> IVirglTransport
    let s = Scene(format,width,height,Depth32Float,gpu1)
    let usage = attachment ||| TextureUsage.CopySrc
    let color, view = s.Texture(format,usage)

    // Asymmetric in both directions, with different values in all channels.
    let rects = [(1,1,4,3),(200,30,60,64); (4,1,7,4),(20,180,90,128); (2,4,6,6),(240,220,10,200)]
    let drawn x y =
        rects |> List.tryPick (fun ((x0,y0,x1,y1),rgba) -> if x >= x0 && x < x1 && y >= y0 && y < y1 then Some rgba else Option.None)
        |> Option.defaultValue (0,0,255,255)
    let filler = 0xCDuy
    /// `size` filler bytes, with a region's texels at `offset`, in rows `stride` apart.
    let expected (pixelAt: int -> int -> int*int*int*int) (x, y, w, h) offset stride size =
        let bytes = Array.create<byte> size filler
        for row = 0 to h-1 do
            for column = 0 to w-1 do
                let r, g, b, a = pixelAt (x+column) (y+row)
                let texel = if format = BGRA8Unorm then [|byte b; byte g; byte r; byte a|] else [|byte r; byte g; byte b; byte a|]
                Buffer.BlockCopy(texel, 0, bytes, offset + row*stride + column*4, 4)
        bytes
    let same label (wanted: byte[]) (actual: byte[]) =
        if wanted.Length <> actual.Length then failwithf "%s, %A: wrong length" label format
        for i = 0 to wanted.Length-1 do
            if actual.[i] <> wanted.[i] then failwithf "%s, %A: byte %d expected %d, got %d" label format i wanted.[i] actual.[i]
    /// CopyTextureToBuffer into a buffer of filler, then ReadBuffer all of it.
    let copy texture (x: int, y: int, w: int, h: int) (offset: int) (stride: int) size =
        let bytes = Array.create<byte> size filler
        let buffer = s.Gpu.CreateBuffer { Label="readback"; Size=uint64 size; Usage=BufferUsage.CopyDst }
        s.Gpu.WriteBuffer(buffer,0UL,bytes)
        let record (enc: IGpuCommandEncoder) =
            enc.CopyTextureToBuffer(texture,uint32 x,uint32 y,uint32 w,uint32 h,buffer,uint64 offset,uint32 stride)
        s.Submit [record]
        s.Gpu.ReadBuffer(buffer,0UL,bytes)
        s.Gpu.DestroyBuffer buffer
        bytes
    let whole = 0, 0, width, height
    let full texture = copy texture whole 0 (width*4) (width*height*4)
    let expectedFull pixelAt = expected pixelAt whole 0 (width*4) (width*height*4)
    let unsent label reason action =
        let count = submissions
        rejects label reason action
        if submissions <> count then failwithf "%s reached the driver" label

    unsent "readback before rendering" "no rendered image to read back" (fun () -> full color |> ignore)
    let quad (rect, (r, g, b, a)) =
        let rgba = [|r; g; b; a|] |> Array.map (fun c -> float32 c / 255.f)
        s.Flat(s.Quad rect 0.f (fun _ _ -> rgba))
    s.Submit [s.Pass(view, Some blue, Option.None, List.map quad rects)]
    if reads.Count <> 0 then failwith "Rendering read back a texture"

    // Before and after an export. A readback neither uses one up nor renews it.
    let first = full color
    same "full readback" (expectedFull drawn) first
    let ticket = s.Export color
    if reads.Count <> 1 then failwithf "Expected one readback, got %d" reads.Count
    same "readback after export" (expectedFull drawn) (full color)
    rejects "an export renewed by readback" "already exported" (fun () -> s.Export color |> ignore)

    // Neither padding nor the bytes around the region may change.
    let crop = 2, 1, 4, 4
    same "cropped readback" (expected drawn crop 8 24 112) (copy color crop 8 24 112)

    // The device copies padded rows one at a time, so also give the transport a
    // whole padded region. That must take one submission with a packed scratch.
    let id = descriptors.Value.[0]
    let count = submissions
    let padded = Array.create<byte> 112 filler
    transport.DownloadResource(id, 0u, 2u, 1u, 0u, 4u, 4u, 1u, 24u, padded)
    same "padded transport readback" (expected drawn crop 0 24 112) padded
    if submissions <> count+1 then failwithf "Expected one submission, got %d" (submissions-count)
    let desc = descriptors.Value
    if desc.Length <> 18 || int desc.[7] >= 0 then failwithf "Expected a persistent source and one scratch, got %A" desc
    if desc.[13..17] <> [|4u;4u;64u;0u;0u|] then failwithf "Expected a packed 4x4 scratch, got %A" desc

    // Invalid and empty regions never reach the driver, where an empty readback
    // would export an image.
    let download w h stride size () =
        transport.DownloadResource(id, 0u, 2u, 1u, 0u, w, h, 1u, stride, Array.zeroCreate<byte> size)
    unsent "a readback wider than the texture" "outside resource" (download 7u 1u 28u 28)
    unsent "a readback taller than the texture" "outside resource" (download 1u 6u 4u 24)
    unsent "a readback stride below one row" "outside resource" (download 4u 2u 12u 32)
    unsent "a readback into too few bytes" "outside resource" (download 4u 2u 16u 31)
    let count = submissions
    download 0u 4u 16u 64 ()
    download 4u 0u 16u 0 ()
    if submissions <> count then failwith "An empty readback reached the driver"

    // Formats without readback stay without it.
    let depthTexture, depth = s.Texture(Depth32Float,usage)
    s.Submit [s.Pass(view, Option.None, Some(depth, Some 1.f), [])]
    unsent "Depth32Float readback" "unsupported subresource" (fun () -> full depthTexture |> ignore)
    let halfFloat, _ = s.Texture(RGBA16Float,usage)
    unsent "RGBA16Float readback" "RGBA16Float" (fun () -> copy halfFloat whole 0 (width*8) (width*height*8) |> ignore)

    // Overwriting a result must reach neither the GPU nor the next readback. The
    // direct download fills the caller's own array.
    let scribbled = Array.zeroCreate<byte> (width*height*4)
    let downloadFull bytes =
        transport.DownloadResource(id, 0u, 0u, 0u, 0u, uint32 width, uint32 height, 1u, uint32 (width*4), bytes)
    downloadFull scribbled
    same "packed transport readback" (expectedFull drawn) scribbled
    Array.fill scribbled 0 scribbled.Length 0uy
    same "readback after overwriting the last" (expectedFull drawn) (full color)
    // Loading keeps the rendered contents, which no CPU copy may replace.
    s.Submit [s.Pass(view, Option.None, Option.None, [s.Flat(s.Quad (0,0,1,1) 0.f (solid red))])]
    let loaded x y = if x = 0 && y = 0 then (255,0,0,255) else drawn x y
    same "readback after a load" (expectedFull loaded) (full color)
    if Array.exists ((<>) 0uy) scribbled then failwith "Later work changed an earlier result"

    // A clear after readback is seen by the next one, but not by earlier results.
    s.Submit [s.Pass(view, Some green, Option.None, [])]
    same "readback after a clear" (expectedFull (fun _ _ -> 0,255,0,255)) (full color)
    same "first result after a clear" (expectedFull drawn) first
    let cleared = s.Export color
    s.Dispose()

    for image in images.Values do
        if reads.Contains image then failwith "Read back an exported image"
    let drawnRgb x y =
        let r, g, b, _ = drawn x y
        r, g, b
    s.ExpectBytes("export between readbacks", ticket, drawnRgb)
    s.Expect("export after readback and clear", cleared, fun _ _ -> green)
    printfn "PASS: Gpu/1 %A explicit readback: full, cropped, padded, after export, load and clear" format)

// Two color targets of one pass: different outputs, separate clears and loads across
// submissions, and shared blending, checked in all four channels of both. What Gpu/1
// or VirGL state cannot express must be refused before it reaches the driver.
let twoTargets format = withRenderer (fun () ->
    let width, height = 8, 6
    let s = Scene(format,width,height,Depth32Float,Gpu1Transport(submitImage, submit, releaseTexture))
    let usage = attachment ||| TextureUsage.CopySrc ||| TextureUsage.TextureBinding
    let first, firstView = s.Texture(format,usage)
    let second, secondView = s.Texture(format,usage)
    let _, thirdView = s.Texture(format,usage)

    let expect label texture (pixelAt: int -> int -> int*int*int*int) =
        let bytes = Array.zeroCreate<byte> (width*height*4)
        let buffer = s.Gpu.CreateBuffer { Label="readback"; Size=uint64 bytes.Length; Usage=BufferUsage.CopyDst }
        let record (enc: IGpuCommandEncoder) =
            enc.CopyTextureToBuffer(texture,0u,0u,uint32 width,uint32 height,buffer,0UL,uint32 (width*4))
        s.Submit [record]
        s.Gpu.ReadBuffer(buffer,0UL,bytes)
        s.Gpu.DestroyBuffer buffer
        for y = 0 to height-1 do
            for x = 0 to width-1 do
                let at i = int bytes.[(y*width+x)*4 + i]
                let actual = if format = BGRA8Unorm then at 2, at 1, at 0, at 3 else at 0, at 1, at 2, at 3
                let wanted = pixelAt x y
                if actual <> wanted then failwithf "%s, %A (%d,%d): expected %A, got %A" label format x y wanted actual

    let target : ColorTargetState = { Format=format; WriteMask=ColorWriteMask.All; Blend=Option.None }
    let add = { SrcFactor=BlendFactor.One; DstFactor=BlendFactor.One; Operation=BlendOperation.Add }
    let adding = { target with Blend=Some { Color=add; Alpha=add } }
    let replace = s.PairPipeline [|target; target|] |> unwrap
    let sum = s.PairPipeline [|adding; adding|] |> unwrap
    let refused label targets =
        match s.PairPipeline targets with
        | Ok _ -> failwithf "Accepted %s" label
        | Error (e: string) -> if not (e.Contains "must share") then failwithf "%s: %s" label e
    refused "unequal blending" [|target; adding|]
    refused "unequal write masks" [|target; { target with WriteMask=ColorWriteMask.Red }|]

    let quad pipe (rect, (r, g, b, a)) =
        let rgba = [|r; g; b; a|] |> Array.map (fun c -> float32 c / 255.f)
        s.DrawWith pipe (s.Quad rect 0.f (fun _ _ -> rgba))
    let inside (x0, y0, x1, y1) x y = x >= x0 && x < x1 && y >= y0 && y < y1
    let rotate (r, g, b, a) : int*int*int*int = g, b, r, a
    let rectA, colorA = (1,1,4,3), (200,30,60,64)
    let rectB, colorB = (3,2,7,5), (20,180,90,128)

    // Each target has its own clear color and output.
    s.Submit [s.ManyPass([firstView, Some blue; secondView, Some green], [quad replace (rectA, colorA)])]
    let first1 x y = if inside rectA x y then colorA else 0,0,255,255
    expect "first target" first first1
    expect "second target" second (fun x y -> if inside rectA x y then rotate colorA else 0,255,0,255)

    // Load one and clear the other, then the reverse without drawing.
    s.Submit [s.ManyPass([firstView, Option.None; secondView, Some red], [quad replace (rectB, colorB)])]
    let first2 x y = if inside rectB x y then colorB else first1 x y
    let second2 x y = if inside rectB x y then rotate colorB else 255,0,0,255
    expect "loaded first target" first first2
    expect "cleared second target" second second2
    s.Submit [s.ManyPass([firstView, Some black; secondView, Option.None], [])]
    expect "cleared first target" first (fun _ _ -> 0,0,0,255)
    expect "loaded second target" second second2

    // Both blend, although VirGL gets only one blend state.
    let amount = 5, 6, 7, 8
    s.Submit [s.ManyPass([firstView, Option.None; secondView, Option.None], [quad sum ((0,0,width,height), amount)])]
    let plus (r, g, b, a) (r', g', b', a') = min 255 (r+r'), min 255 (g+g'), min 255 (b+b'), min 255 (a+a')
    expect "blended first target" first (fun _ _ -> plus (0,0,0,255) amount)
    let second3 x y = plus (second2 x y) (rotate amount)
    expect "blended second target" second second3

    let unsent label reason action =
        let count = submissions
        rejects label reason action
        if submissions <> count then failwithf "%s reached the driver" label
    let load view : GpuTextureView * (int*int*int) option = view, Option.None
    unsent "one texture as both targets" "distinct textures" (fun () ->
        s.Submit [s.ManyPass([load firstView; load firstView], [quad replace (rectA, colorA)])])
    unsent "three targets" "at most two color attachments" (fun () ->
        s.Submit [s.ManyPass([load firstView; load secondView; load thirdView], [quad replace (rectA, colorA)])])
    for label, view in ["first", firstView; "second", secondView] do
        unsent ("sampling the " + label + " target") "cannot sample a bound attachment" (fun () ->
            s.Submit [s.ManyPass([load firstView; load secondView], [s.Textured view (s.Quad rectA 0.f upright)])])
    // The refusals changed nothing, and later work is unaffected.
    expect "first target after refusals" first (fun _ _ -> plus (0,0,0,255) amount)
    expect "second target after refusals" second second3
    s.Dispose()

    // Outside image mode there is one readback, and so one target.
    let direct = Scene(format,width,height,Depth32Float,Gpu1Transport(submit))
    let _, viewA = direct.Texture(format,attachment)
    let _, viewB = direct.Texture(format,attachment)
    unsent "two targets outside image mode" "requires one color attachment" (fun () ->
        direct.Submit [direct.ManyPass([load viewA; load viewB], [])])
    printfn "PASS: Gpu/1 %A two color targets: outputs, separate clears and loads, shared blending, refusals" format)

// 1200 quads with 225 KiB of vertex data, more than the old 64 KiB limit.
let largeScene format = withRenderer (fun () ->
    let width, height, cell = 800, 600, 20
    let s = Scene(format,width,height)
    let color, view = s.Texture(format,attachment)
    let _, depth = s.Texture(Depth32Float,attachment)
    let colorOf cx cy = [|red; green; yellow|].[(cx+2*cy)%3]
    let vertices =
        Array.concat [ for cy in 0 .. height/cell-1 do
                           for cx in 0 .. width/cell-1 ->
                               s.Quad (cx*cell,cy*cell,(cx+1)*cell,(cy+1)*cell) 0.5f (solid (colorOf cx cy)) ]
    if vertices.Length*4 <= 65536 then failwith "Expected more than 64 KiB of vertices"
    s.Submit [s.Pass(view, Some black, Some(depth, Some 1.f), [s.Tested vertices])]
    let grid = s.Export color
    // Only the left half is in front of the grid.
    s.Submit [s.Pass(view, Option.None, Some(depth, Option.None),
                     [s.Tested(s.Quad (0,0,400,600) 0.25f (solid blue)); s.Tested(s.Quad (400,0,800,600) 0.75f (solid blue))])]
    let covered = s.Export color
    s.Dispose()
    let expected x y = colorOf (x/cell) (y/cell)
    s.Expect("800x600 grid", grid, expected)
    s.Expect("800x600 depth load", covered, fun x y -> if x < 400 then blue else expected x y)
    printfn "PASS: Gpu/1 %A 800x600 scene with %d bytes of vertices" format (vertices.Length*4))

/// Viewports are (x, y, width, height); rectangles are (x0, y0, x1, y1). Both are
/// in window coordinates.
let fractionalViewports format = withRenderer (fun () ->
    let width, height = 320, 200
    let s = Scene(format,width,height)
    let target, view = s.Texture(format,attachment)
    let setViewport (x: float, y: float, w: float, h: float) (pass: IGpuRenderPass) =
        pass.SetViewport(float32 x, float32 y, float32 w, float32 h, 0.f, 1.f)
    let scissor x y w h (pass: IGpuRenderPass) = pass.SetScissorRect(x, y, w, h)
    // Draw the bound vertices again, without binding anything.
    let again (pass: IGpuRenderPass) = pass.Draw(6u,1u,0u,0u)
    // Vertices that put a rectangle at these window coordinates in this viewport.
    // `depth` gives each corner's z/w and w.
    let quadIn (vx: float, vy: float, vw: float, vh: float) (x0: float, y0: float, x1: float, y1: float) (depth: int -> int -> float * float) attribute =
        [| for cx,cy in [0,0; 1,0; 1,1; 0,0; 1,1; 0,1] do
               let x, y = (if cx = 0 then x0 else x1), (if cy = 0 then y0 else y1)
               let z, w = depth cx cy
               yield! [|float32 ((2.0*(x-vx)/vw-1.0)*w); float32 ((2.0*(y-vy)/vh-1.0)*w); float32 (z*w); float32 w|]
               yield! attribute (float32 cx) (float32 cy) |]
    let front _ _ = 0.5, 1.0
    let perspective cx cy = 0.5, float (1 + 3*cx + 2*cy)
    let covers (x0: float, y0: float, x1: float, y1: float) x y =
        let cx, cy = float x + 0.5, float y + 0.5
        cx >= x0 && cx < x1 && cy >= y0 && cy < y1
    let bounds (x, y, w, h) : float * float * float * float = x, y, x+w, y+h
    let everywhere = -500.0, -500.0, 900.0, 900.0
    let half = 0.5, 0.5, 320.0, 200.0
    let full = 0.0, 0.0, 320.0, 200.0
    let render draws =
        s.Submit [s.Pass(view, Some black, Option.None, draws)]
        s.Export target

    // The original failure: this covered pixels from (79,19).
    let rect = 80.0, 20.0, 240.0, 180.0
    let direct = render [setViewport half; s.Flat(quadIn half rect front (solid red))]

    // Each pixel must sample its own texel.
    let pattern x y = [|red; green; yellow; blue|].[(x+2*y)%4]
    let source, sourceView = s.Texture(format, TextureUsage.TextureBinding ||| TextureUsage.CopyDst)
    s.Gpu.WriteTexture(source, s.Texels [| for y in 0..height-1 do for x in 0..width-1 -> pattern x y |], uint32 (width*4), uint32 width, uint32 height)
    let texels = render [setViewport half; s.Textured sourceView (quadIn half (0.0,0.0,320.0,200.0) front upright)]

    // Change only the viewport between draws. In the integer viewport the quad
    // covers [116.25,140.25), so a stale half-pixel offset would show.
    let shifted = 100.0, 100.0, 320.0, 200.0
    let small = 16.75, 16.75, 40.75, 40.75
    let changed =
        render [setViewport half; s.Flat(quadIn half small front (solid red)); setViewport shifted; again
                // No pixel center is inside any of these three.
                setViewport (250.5,20.5,0.0,50.0); again
                setViewport (250.5,20.5,50.0,0.0); again
                setViewport (250.75,20.5,0.5,50.0); again
                setViewport (200.5,0.5,320.0,200.0); again]
    // The next pass has the default viewport again, with no explicit one.
    let restored = render [s.Flat(quadIn full (16.25,16.25,40.25,40.25) front (solid green))]

    // Quads far larger than their viewports are clipped to the pixels inside, for
    // integral and fractional extents, and to the user's scissor.
    let exact = 10.5, 100.5, 64.0, 32.0
    let uneven = 20.25, 10.75, 101.5, 60.5
    let scissored = 150.25, 10.75, 101.5, 60.5
    // Beyond GL's limits, and mostly outside the target.
    let huge = -40000.25, 160.25, 80000.5, 9.5
    let clipped =
        render [setViewport exact; s.Flat(quadIn exact everywhere front (solid red))
                setViewport uneven; s.Flat(quadIn uneven everywhere perspective (solid green))
                setViewport huge; s.Flat(quadIn huge (-50000.0,0.0,50000.0,200.0) front (solid blue))
                setViewport scissored; scissor 160u 20u 80u 30u; s.Flat(quadIn scissored everywhere perspective (solid yellow))]

    // z/w rises from -1 to 1, then from 0 to 2: only half of each is in [0,1].
    let depths =
        render [setViewport half
                s.Flat(quadIn half (40.0,40.0,120.0,120.0) (fun cx _ -> float (2*cx-1), 1.0) (solid red))
                s.Flat(quadIn half (160.0,40.0,240.0,120.0) (fun cx _ -> float (2*cx), 1.0) (solid green))]

    // A real uniform buffer and the inline correction in one vertex shader,
    // alternating with a program that has only the correction.
    let uniforms =
        render [setViewport half
                s.VertexUniform green (quadIn half (16.0,16.0,48.0,48.0) perspective (solid black))
                s.Flat(quadIn half (64.0,16.0,96.0,48.0) front (solid red))
                setViewport uneven
                s.VertexUniform yellow (quadIn uneven (30.0,52.0,62.0,68.0) front (solid black))]
    s.Dispose()

    let choose areas x y = areas |> List.tryPick (fun (inside, color) -> if inside x y then Some color else Option.None) |> Option.defaultValue black
    s.Expect("half-pixel viewport", direct, choose [covers rect, red])
    s.Expect("half-pixel viewport texels", texels, pattern)
    s.Expect("changing viewport", changed, choose [covers small, red; covers (116.25,116.25,140.25,140.25), red; covers (216.75,16.75,240.75,40.75), red])
    s.Expect("default viewport after a fractional one", restored, choose [covers (16.25,16.25,40.25,40.25), green])
    let inScissor x y = covers (bounds scissored) x y && covers (160.0,20.0,240.0,50.0) x y
    s.Expect("clipping to viewports and scissor", clipped,
             choose [covers (bounds exact), red; covers (bounds uneven), green; covers (bounds huge), blue; inScissor, yellow])
    s.Expect("near and far clipping", depths, choose [covers (80.0,40.0,120.0,120.0), red; covers (160.0,40.0,200.0,120.0), green])
    s.Expect("uniform buffer with viewport correction", uniforms,
             choose [covers (16.0,16.0,48.0,48.0), green; covers (64.0,16.0,96.0,48.0), red; covers (30.0,52.0,62.0,68.0), yellow])
    printfn "PASS: Gpu/1 %A fractional viewports, clipping, viewport changes and uniform buffers" format)

/// Uniform loads at the edges of their bindings. Every buffer word is nonzero and
/// differs from its neighbors, so a wrong offset, lane or binding shows.
let uniformBounds format = withRenderer (fun () ->
    let wordAt seed word = (seed + word*37) % 251 + 1
    let data (s: Scene) seed size =
        let bytes = Array.zeroCreate<byte> size
        Buffer.BlockCopy(Array.init (size/4) (fun i -> float32 (wordAt seed i) / 255.f),0,bytes,0,size)
        let buffer = s.Gpu.CreateBuffer { Label="uniform load"; Size=uint64 size; Usage=BufferUsage.Uniform ||| BufferUsage.CopyDst }
        s.Gpu.WriteBuffer(buffer,0UL,bytes)
        buffer
    let stages = [Stage.Vertex; Stage.Fragment]
    // Lanes shown as RGB in the left and right halves: together, all four.
    let left, right = [0;1;2], [3;2;1]

    // One row per case.
    let width, rows = 16, 48
    let s = Scene(format,width,rows)
    let source seed size = seed, data s seed size
    let plain, small, exact = source 3 4096, source 57 (256+128), source 141 (256+4096)
    // Has decoys on both sides of the 4096 bytes bound at 256.
    let padded = source 100 (256+4096+256)
    let sized, remaining = [padded,256UL,4096UL], [exact,256UL,0UL]
    let several = [plain,0UL,4096UL; padded,256UL,4096UL; small,256UL,128UL]
    let loads =
        [ [plain,0UL,128UL], 0, 4, StaticAt 112u
          [plain,0UL,128UL], 0, 4, StaticAt 24u
          [small,256UL,0UL], 0, 4, StaticAt 112u
          sized, 0, 4, StaticAt 4080u
          sized, 0, 4, StaticAt 4076u
          sized, 0, 1, StaticAt 4092u
          remaining, 0, 1, StaticAt 4092u
          sized, 0, 1, DynamicAt 0u
          sized, 0, 1, DynamicAt 4092u
          remaining, 0, 1, DynamicAt 4092u
          sized, 0, 4, DynamicAt 4080u
          sized, 0, 4, DynamicAt 4076u
          sized, 0, 3, DynamicAt 4084u
          // Beyond the end or unaligned: zero.
          sized, 0, 1, DynamicAt 4096u
          sized, 0, 4, DynamicAt 4096u
          // Aligned, but only its first three components are inside.
          sized, 0, 4, DynamicAt 4084u
          sized, 0, 1, DynamicAt 0x80000000u
          sized, 0, 1, DynamicAt 2u
          sized, 0, 1, DynamicAt 4090u
          sized, 0, 4, DynamicAt 4078u
          several, 0, 1, StaticAt 4092u
          several, 1, 4, DynamicAt 4076u
          several, 2, 4, StaticAt 112u ]
    let cases = [| for stage in stages do for load in loads -> stage, load |]
    if cases.Length > rows then failwith "Too many uniform cases"
    let color, view = s.Texture(format,attachment)
    // No case gives the clear color, so a missing draw shows.
    s.Submit [s.Pass(view, Some blue, Option.None, [])]
    cases |> Array.iteri (fun y (stage, (sources, binding, count, offset)) ->
        let bindings = sources |> List.map (fun ((_, buffer), start, size) -> buffer, start, size)
        let load lanes x = s.UniformLoad stage bindings binding count offset lanes (x,y,x+8,y+1)
        s.Submit [s.Pass(view, Option.None, Option.None, [load left 0; load right 8])])
    let loaded = s.Export color

    // Literal offsets are checked when the shader is created.
    for stage in stages do
        for count, offset in [1,2u; 4,4078u; 1,4096u; 4,4084u; 1,0xFFFFFFFCu] do
            match s.UniformLoadShader stage 1 0 count (StaticAt offset) left with
            | Error _ -> ()
            | Ok _ -> failwithf "Accepted a %A load of %d floats at literal offset %d" stage count offset
    s.Dispose()

    s.ExpectBytes("uniform loads", loaded, fun x y ->
        if y >= cases.Length then (0, 0, 255)
        else
            let _, (sources, binding, count, offset) = cases.[y]
            let (seed, _), start, _ = List.item binding sources
            let at = match offset with StaticAt n | DynamicAt n -> int64 n
            let lane i =
                if at % 4L <> 0L || at + int64 (4*count) > 4096L then 0
                else wordAt seed (int ((int64 start + at) / 4L) + min (count-1) (List.item i (if x < 8 then left else right)))
            (lane 0, lane 1, lane 2))

    // Each binding is accepted with just enough bytes, and refused with one word
    // less before reaching the driver. Static loads also accept bindings over
    // 4096 bytes. Dynamic loads must refuse them: the IR has no proof that the
    // offset stays below the backend's cap. Every attempt has its own device.
    for stage in stages do
        for count, offset, accepted, refused in
            [ 4, StaticAt 112u, [128; 4112], [124]
              1, StaticAt 4092u, [4096; 4112], [4092]
              1, DynamicAt 0u, [4096], [4092; 4112] ] do
            for useRemaining in [false; true] do
                let attempt size =
                    let s = Scene(format,4,4)
                    let _, view = s.Texture(format,attachment)
                    let buffer = data s 1 (if useRemaining then 256+size else 8192)
                    let binding = buffer, 256UL, (if useRemaining then 0UL else uint64 size)
                    let load = s.UniformLoad stage [binding] 0 count offset left (0,0,4,4)
                    s, fun () -> s.Submit [s.Pass(view, Some blue, Option.None, [load])]
                for size in accepted do
                    let s, submit = attempt size
                    submit ()
                    s.Dispose()
                for size in refused do
                    let s, submit = attempt size
                    let before = submissions
                    let label = sprintf "a %A uniform binding of %d bytes for %A (remaining: %b)" stage size offset useRemaining
                    rejects label "" submit
                    if submissions <> before then failwithf "%s reached the driver" label
                    s.Dispose()
    printfn "PASS: Gpu/1 %A uniform loads at binding bounds: static, dynamic, offset and multiple bindings, both stages" format)

let limits () = withRenderer (fun () ->
    let s = Scene(RGBA8Unorm,4,4)
    let texture usage width height =
        let tex = s.Gpu.CreateTexture { Label="limit"; Width=width; Height=height; DepthOrArrayLayers=1u; MipLevelCount=1u
                                        Dimension=TextureDimension.D2; Format=RGBA8Unorm; Usage=usage }
        tex, s.Gpu.CreateTextureView(tex, { Format=Option.None; BaseMipLevel=0u; MipLevelCount=1u; BaseArrayLayer=0u; ArrayLayerCount=1u })
    let upload = TextureUsage.TextureBinding ||| TextureUsage.CopyDst
    rejects "a 4097-pixel texture" "Unsupported Gpu/1 resource" (fun () -> texture upload 4097u 1u |> ignore)

    // Over-budget submissions must fail before they reach the driver.
    let _, view = s.Texture(RGBA8Unorm,attachment)
    let unsent label reason action =
        let count = submissions
        rejects label reason action
        if submissions <> count then failwithf "%s reached the driver" label
    let full attribute = s.Quad (0,0,4,4) 0.f attribute
    let large, largeView = texture upload 4096u 4096u
    s.Gpu.WriteTexture(large, Array.zeroCreate (4096*4096*4), 16384u, 4096u, 4096u)
    // The texture takes the whole 64 MiB, leaving no room for vertices.
    unsent "more than 64 MiB of uploads" "exceeds 64 MiB" (fun () ->
        s.Submit [s.Pass(view, Some black, Option.None, [s.Textured largeView (full upright)])])
    s.Gpu.DestroyTexture large
    let triangles = Array.zeroCreate<float32> (1024*1024 + 8)
    unsent "more than 4 MiB of vertices" "exceeds 4 MiB" (fun () ->
        s.Submit [s.Pass(view, Some black, Option.None, [s.Flat triangles])])

    // Persistent slots are shared by all devices in the process.
    let other = Scene(RGBA8Unorm,4,4)
    let render (scene: Scene) =
        let tex, view = scene.Texture(RGBA8Unorm,attachment)
        scene.Submit [scene.Pass(view, Some red, Option.None, [])]
        tex
    let first = render s
    while livePersistent () < 64 do render (if livePersistent () % 2 = 0 then s else other) |> ignore
    unsent "a 65th persistent texture" "exceed 64 slots" (fun () -> render other |> ignore)

    // A refused release is reported and can be retried.
    refuseRelease <- true
    rejects "a refused release" "release failed" (fun () -> s.Gpu.DestroyTexture first)
    if livePersistent () <> 64 then failwith "A refused release lost its texture"
    unsent "a persistent texture after a refused release" "exceed 64 slots" (fun () -> render other |> ignore)
    s.Gpu.DestroyTexture first
    let replacement = render other
    other.Expect("after releasing a slot", other.Export replacement, fun _ _ -> red)

    // Disposal reports a refused release, but still attempts all the others.
    let held = livePersistent ()
    refuseRelease <- true
    let reported =
        try
            other.Dispose()
            false
        with :? AggregateException as e -> e.Message.Contains("release failed")
    if not reported then failwith "Disposal did not report a refused release"
    if livePersistent () >= held-1 then failwith "Disposal stopped at the refused release"
    s.Dispose()
    if livePersistent () <> 1 then failwithf "Expected one refused texture, got %d" (livePersistent ())
    // Release it directly; the device has given up on it.
    releaseTexture.Invoke(refusedKey) |> check "release refused texture"
    printfn "PASS: Gpu/1 transfer, buffer, texture and persistent storage limits; release errors")

// The render provider and session report a refused release exactly once: raised by
// an explicit Dispose, or appended to the error that closed them.
let providerDisposal () = withRenderer (fun () ->
    let texture : GpuTexture = { Id=1UL }
    let view : GpuTextureView = { Id=2UL }
    let commands : GpuCommandBuffer = { Id=3UL }
    let oversized : GpuTexture = { Id=4UL }
    let desc width : TextureDescriptor =
        { Label="provider"; Width=width; Height=4u; DepthOrArrayLayers=1u; MipLevelCount=1u
          Dimension=TextureDimension.D2; Format=RGBA8Unorm; Usage=attachment }
    let viewDesc : TextureViewDescriptor =
        { Format=Option.None; BaseMipLevel=0u; MipLevelCount=1u; BaseArrayLayer=0u; ArrayLayerCount=1u }
    let pass : RenderPassDescriptor =
        { Label="provider"; DepthStencilAttachment=Option.None
          ColorAttachments=[|{ View=view; LoadOp=LoadOp.Clear; StoreOp=StoreOp.Store; ClearValue={ R=1.f; G=0.f; B=0.f; A=1.f } }|] }
    let batch serial (commands: Protocol.Command array) : Protocol.Batch =
        { Serial=serial; Commands=Codec.encode commands |> unwrap; Grants=[||] }
    // Leaves one persistent texture for the device to release.
    let setup =
        batch 1UL [| Protocol.Command.CreateTexture(texture, desc 4u); Protocol.Command.CreateTextureView(view, texture, viewDesc)
                     Protocol.Command.BeginEncoder; Protocol.Command.BeginRenderPass pass; Protocol.Command.EndRenderPass
                     Protocol.Command.Finish commands; Protocol.Command.Submit [|commands|] |]
    // Within the provider's limits, but refused by the device.
    let invalid = batch 2UL [| Protocol.Command.CreateTexture(oversized, desc 4097u) |]

    let device () = new VirglDevice(Gpu1Transport(submitImage, releaseTexture)) :> IGpuDevice
    let connect () =
        let connection = new Provider.Connection(device ())
        connection.Execute(setup).Outcome |> unwrap |> ignore
        connection
    let submit (session: Service.Session) serial batch =
        let frame = Service.encode batch 0u |> unwrap
        session.Submit(serial, frame, frame.Length)
    let openSession () =
        let session = new Service.Session(device (), Option.None)
        submit session 1UL setup |> unwrap |> ignore
        session
    let dispose (owner: IDisposable) =
        try
            owner.Dispose()
            Ok ()
        with e -> Error e.Message

    /// `close` must fail with `original`, then the cleanup failure.
    let expect label (original: string) (owner: IDisposable) (close: unit -> Result<unit, string>) =
        if livePersistent () <> 1 then failwithf "%s: expected one persistent texture, got %d" label (livePersistent ())
        refuseRelease <- true
        match close () with
        | Error message when message.StartsWith(original, StringComparison.Ordinal)
                             && message.Split([|"Device cleanup failed"|], StringSplitOptions.None).Length = 2
                             && message.Contains("release failed") -> ()
        | result -> failwithf "%s: expected %A and one cleanup failure, got %A" label original result
        match dispose owner with
        | Ok () -> ()
        | Error message -> failwithf "%s: repeated disposal failed: %s" label message
        // Cleanup is not retried, so the refused texture is still there.
        if livePersistent () <> 1 then failwithf "%s: cleanup ran more than once" label
        releaseTexture.Invoke(refusedKey) |> check "release refused texture"

    let connection = connect ()
    expect "provider disposal" "Device cleanup failed" connection (fun () -> dispose connection)
    let connection = connect ()
    expect "provider render error" "Unsupported Gpu/1 resource" connection (fun () ->
        connection.Execute(invalid).Outcome |> Result.map ignore)
    let session = openSession ()
    expect "session disposal" "Device cleanup failed" session (fun () -> dispose session)
    let session = openSession ()
    expect "session render error" "Unsupported Gpu/1 resource" session (fun () -> submit session 2UL invalid |> Result.map ignore)
    // This error never reaches the provider, so the session does the cleanup.
    let session = openSession ()
    expect "session frame error" "Unexpected frame serial" session (fun () -> submit session 3UL invalid |> Result.map ignore)
    printfn "PASS: Gpu/1 render provider and session report device cleanup errors")

// RenderFrontendsStream.run owns and disposes the device.
let streamed fixture =
    RenderFrontendsStream.run (new VirglDevice(Gpu1Transport(submitOnWorker)) :> IGpuDevice) fixture
try
    streamed render
    streamed RenderFrontends.runGles
    List.iter presentImage [BGRA8Unorm, RENDER_FMT_BGRA8_UNORM; RGBA8Unorm, RENDER_FMT_RGBA8_UNORM]
    for format in [BGRA8Unorm; RGBA8Unorm] do
        loadAcrossFrames format
        depthStencil format
        firstProvokingVertex format
        renderToTexture format
        geometryLeases format
        uploads format
        explicitReadback format
        twoTargets format
        largeScene format
        fractionalViewports format
        uniformBounds format
    // Last: every refused release permanently costs this process one slot, and
    // limits needs all of them.
    limits ()
    providerDisposal ()
finally callbacks.Free()
