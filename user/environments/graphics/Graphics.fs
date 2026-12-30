module EnvGraphics

open EnvironmentRuntime

module P = Rbt.Gpu.Render.Portable

/// Two float32x4 values as unmodified bit patterns, at locations 0 and 1.
/// Declared before Vertex so that an unannotated X still resolves to Vertex.
type FloatVertex = { X:int; Y:int; Z:int; W:int; R:int; G:int; B:int; A:int }

/// Clip-space position as float32 bit patterns: +Y up, 0 <= Z <= W.
type Vertex = { X:int; Y:int; Z:int; W:int; Argb:uint32 }

/// Render/1 RGCS values. Cull: 0 none, 1 front, 2 back. Front: 0 or 1.
/// Depth: -1 disables depth, otherwise compare function 0..7.
/// Topology: 1 line list, 2 line strip, 3 triangle list, 4 triangle strip.
/// SrcBlend and DstBlend: both -1 disables blending, otherwise both are color factors 0..9.
type Raster =
    { Cull:int
      Front:int
      Depth:int
      DepthWrite:bool
      Topology:int
      SrcBlend:int
      DstBlend:int }

/// Borrowed native uniform words, read during the draw call only; 0L and 0 for an absent block.
type UniformSpan = { Address:int64; Words:int }

/// What a program declares.
/// Expanded programs take FloatVertex or no vertices, and draw resources; others take packed Vertex.
type Resources =
    private
        { Expanded:bool
          /// Vertex attributes: 2, or 0 for a procedural program with no vertex buffer.
          Inputs:int
          VertexWords:int
          FragmentWords:int
          /// Combined image sampler binding, or -1 for none.
          SamplerBinding:int }

/// A shader pair and its pipeline. Custom programs belong to the caller, not to a target.
type Program =
    private
        { VertexShader:int64
          FragmentShader:int64
          Resources:Resources
          /// Bind group layout and uniform buffers; zero when not declared.
          Layout:int64
          VertexUniform:int64
          FragmentUniform:int64
          mutable Pipeline:int64
          /// The state Pipeline was created with.
          mutable State:Raster
          mutable Alive:bool }

/// Persistent sampled BGRA8 texture with its view and sampler; textureTarget renders to it.
type Texture =
    private
        { ImageWidth:int
          ImageHeight:int
          ImageTexture:int64
          ImageView:int64
          mutable ImageSampler:int64
          /// Live targets that alias this texture; it cannot be destroyed until there are none.
          mutable ImageTargets:int
          mutable ImageAlive:bool }

type Target =
    private
        { Width:int
          Height:int
          Texture:int64
          View:int64
          /// The texture that owns Texture and View; None if the target owns them.
          Source:Texture option
          /// Built-in programs, created on first draw and indexed by the slots below.
          Programs:Program option[]
          /// Created on first depth use; zero until then. Its texture's ID is one lower.
          mutable DepthView:int64
          mutable Readback:int64
          mutable ReadbackBytes:int
          mutable Live:bool }

/// Persistent FloatVertex buffer.
type Geometry =
    private
        { GeometryBuffer:int64
          GeometryCount:int
          mutable GeometryAlive:bool }

/// Persistent uint16 index buffer.
type Indices =
    private
        { IndexBuffer:int64
          IndexCount:int
          mutable IndicesAlive:bool }

let private slotUnculled : int = 0
let private slotCullClockwise : int = 1
let private slotCullCounterClockwise : int = 2
let private slotCount : int = 3

let private maxDimension : int = 4096
let private minKernelBytes : int = 21
let private minSpirvBytes : int = 20
let private maxKernelBytes : int = 65536
let private maxSpirvBytes : int = 4096
let private maxUniformWords : int = 16384
// Enough for any batch without caller-supplied shaders.
let private metadataBytes : int = 2048
let private maxMetadataBytes : int = 2 * maxKernelBytes + metadataBytes
let private commandHeaderBytes : int = 12
let private vertexBytes : int = 20
let private floatVertexBytes : int = 32

// Values Portable does not name.
let private bufferIndex : int = 4
let private bufferUniform : int = 16
let private formatDepth32 : byte = 10uy

let mutable private writer : P.Writer = P.newWriter (Array.zeroCreate metadataBytes)

let mutable private lastId : int64 = 0L
// Set while a vertex callback runs: a nested submission would send newer IDs first.
let mutable private drawing : bool = false

let private newId () : int64 =
    lastId <- lastId + 1L
    lastId

let private idle () : bool =
    not drawing && renderReady ()

let private usable (t:Target) : bool =
    t.Live && idle ()

let private aligned (length:int) : int =
    (length + 3) &&& (-4)

let private flag (value:bool) : int =
    if value then 1 else 0

/// Reject null, negative and wrapping native ranges.
let private validRange (data:int64) (byteExtent:int64) : bool =
    data > 0L && data <= 9223372036854775807L - byteExtent

let private packedResources () : Resources =
    { Expanded = false
      Inputs = 2
      VertexWords = 0
      FragmentWords = 0
      SamplerBinding = (-1) }

let private expandedResources (inputs:int) (vsWords:int) (fsWords:int) (samplerBinding:int) : Resources =
    { Expanded = true
      Inputs = inputs
      VertexWords = vsWords
      FragmentWords = fsWords
      SamplerBinding = samplerBinding }

/// The number of bindings declared.
let private bindingCount (r:Resources) : int =
    flag (r.VertexWords > 0) + flag (r.FragmentWords > 0) + flag (r.SamplerBinding >= 0)

/// Grow the writer to hold this many shader bytes as well as an ordinary batch.
let private reserve (shaderBytes:int) : unit =
    let needed : int = shaderBytes + metadataBytes
    if needed > writer.Data.Length then
        let mutable capacity : int = writer.Data.Length
        while capacity < needed do
            capacity <- capacity * 2
        if capacity > maxMetadataBytes then capacity <- maxMetadataBytes
        writer <- P.newWriter (Array.zeroCreate capacity)

/// Leave room for the envelope and command headers, which finish backpatches.
let private start (presentId:int64) (grantCount:int) : unit =
    writer.At <- P.envelopeBytes presentId grantCount + commandHeaderBytes
    writer.Commands <- 0

/// Write the headers and return the metadata length, which may exceed the array.
/// Grant lengths are in grant order; zero means absent.
let private finish (presentId:int64) (grant0:int) (grant1:int) (grant2:int) : int =
    let length : int = writer.At
    let commands : int = writer.Commands
    let grantCount : int = flag (grant0 > 0) + flag (grant1 > 0) + flag (grant2 > 0)
    let commandBytes : int = length - P.envelopeBytes presentId grantCount
    writer.At <- 0
    P.beginEnvelope writer commandBytes grantCount presentId
    if grant0 > 0 then P.u32 writer grant0
    if grant1 > 0 then P.u32 writer grant1
    if grant2 > 0 then P.u32 writer grant2
    P.beginCommands writer commands
    length

/// Borrow scratch for metadata, grants, padding and response. Zero on overflow or refusal.
let private stage (length:int) (grantBytes:int) (responseBytes:int) : int64 =
    let metadata : byte[] = writer.Data
    if length > metadata.Length then 0L
    else
        let used : int = length + grantBytes
        let request : int = aligned used
        let address : int64 = acquireScratch (request + responseBytes)
        if address <> 0L then
            for i = 0 to length - 1 do
                ptrWrite8 (address + int64 i) (int metadata.[i])
            for i = used to request - 1 do
                ptrWrite8 (address + int64 i) 0
        address

/// Submit staged scratch that expects no response, and release it.
let private send (address:int64) (used:int) : bool =
    let result : int = submitRender address (aligned used) 0L 0
    releaseScratch address
    result = 0

/// Submit a batch that has neither a grant nor a response.
let private submit (presentId:int64) : bool =
    let length : int = finish presentId 0 0 0
    let address : int64 = stage length 0 0
    if address = 0L then false else send address length

/// Begin a command that Portable has no helper for.
let private command (opcode:int) : unit =
    P.u8 writer (opcode &&& 0xff)
    P.u8 writer (opcode >>> 8)
    writer.Commands <- writer.Commands + 1

/// Override the format of the texture just encoded; usage and label (4 bytes each) follow it.
let private setFormat (format:byte) : unit =
    if writer.At <= writer.Data.Length then
        writer.Data.[writer.At - 9] <- format

/// Begin a pass, attaching depth if depthView is not zero.
let private beginPass (view:int64) (clearColor:bool) (argb:uint32) (depthView:int64) (clearDepth:bool) (depthBits:int) : unit =
    P.beginRenderPass writer view clearColor argb
    if depthView <> 0L then
        // Replace no depth (1 byte) and no label (4 bytes).
        writer.At <- writer.At - 5
        P.u8 writer 1
        P.u64 writer depthView
        P.u8 writer (flag clearDepth)
        P.u8 writer 0
        P.u32 writer depthBits
        // Stencil operations and clear value, then no label.
        P.u8 writer 0
        P.u8 writer 0
        P.u32 writer 0
        P.u32 writer 0

let private encodeClear (view:int64) (color:bool) (argb:uint32) (depthView:int64) (depthBits:int) : unit =
    P.beginEncoder writer
    beginPass view color argb depthView true depthBits
    P.endRenderPass writer
    P.submitEncoder writer (newId ())

/// Return the target's depth view, encoding its creation on first use.
let private encodeDepth (t:Target) : int64 =
    if t.DepthView <> 0L then t.DepthView
    else
        let texture : int64 = newId ()
        let view : int64 = newId ()
        P.createTexture writer texture t.Width t.Height P.TextureRenderAttachment 0
        setFormat formatDepth32
        P.createView writer view texture
        view

/// Record the depth view after its batch succeeds.
let private keepDepth (t:Target) (depthView:int64) : unit =
    if depthView <> 0L then t.DepthView <- depthView

/// Pass vertices through.
let private encodeVertexShader (id:int64) : unit =
    let shader : int = P.beginShader writer id P.StageVertex
    P.u32 writer 2
    P.slot writer 0 4
    P.slot writer 1 4
    P.u32 writer 1
    P.slot writer 0 4
    // Value and instruction counts; the latter includes the return from endShader.
    P.beginBody writer 0 2 5
    P.loadInput writer 0 4 0
    P.loadInput writer 1 4 1
    P.storePosition writer 0
    P.storeOutput writer 0 1
    P.endShader writer shader

let private encodeFragmentShader (id:int64) : unit =
    let shader : int = P.beginShader writer id P.StageFragment
    P.u32 writer 1
    P.slot writer 0 4
    P.u32 writer 1
    P.slot writer 0 4
    P.beginBody writer 0 1 3
    P.loadInput writer 0 4 0
    P.storeOutput writer 0 0
    P.endShader writer shader

/// Render/1 RGCS cull value, with counter-clockwise as front.
let private cullValue (slot:int) : int =
    if slot = slotCullClockwise then 2
    elif slot = slotCullCounterClockwise then 1
    else 0

let private listRaster (cull:int) : Raster =
    { Cull = cull
      Front = 0
      Depth = (-1)
      DepthWrite = false
      Topology = 3
      SrcBlend = (-1)
      DstBlend = (-1) }

let private validBlend (r:Raster) : bool =
    (r.SrcBlend = -1 && r.DstBlend = -1)
    || (r.SrcBlend >= 0 && r.SrcBlend <= 9 && r.DstBlend >= 0 && r.DstBlend <= 9)

let private validRaster (r:Raster) : bool =
    r.Cull >= 0 && r.Cull <= 2 && (r.Front = 0 || r.Front = 1)
    && r.Depth >= -1 && r.Depth <= 7 && r.Topology >= 1 && r.Topology <= 4
    && validBlend r

/// Whether count vertices or indices form whole primitives of a valid topology.
let private validCount (topology:int) (count:int) : bool =
    if topology = 1 then count >= 2 && count % 2 = 0
    elif topology = 2 then count >= 2
    elif topology = 3 then count >= 3 && count % 3 = 0
    else count >= 3

let private sameRaster (a:Raster) (b:Raster) : bool =
    a.Cull = b.Cull && a.Front = b.Front && a.Depth = b.Depth && a.Topology = b.Topology
    && a.SrcBlend = b.SrcBlend && a.DstBlend = b.DstBlend
    && (a.Depth < 0 || a.DepthWrite = b.DepthWrite)

/// Map a color blend factor to its alpha equivalent.
let private alphaFactor (factor:int) : int =
    if factor = 2 || factor = 3 || factor = 6 || factor = 7 then factor + 2 else factor

let private encodePipeline (id:int64) (layout:int64) (vertexShader:int64) (fragmentShader:int64) (resources:Resources) (r:Raster) : unit =
    let expanded : bool = resources.Expanded
    P.beginPipeline writer id layout vertexShader (if expanded then floatVertexBytes else vertexBytes) 2
    if resources.Inputs = 0 then
        // Replace the one vertex buffer: count (4 bytes), stride (8), step (1), attribute count (4).
        writer.At <- writer.At - 17
        P.u32 writer 0
    else
        P.vertexAttribute writer P.VertexFloat32x4 0 0
        if expanded then P.vertexAttribute writer P.VertexFloat32x4 16 1
        else P.vertexAttribute writer P.VertexUnorm8x4 16 1
    P.endReplacePipeline writer fragmentShader
    // The helper ends with no blend (1 byte), write mask (4 bytes), topology, front, cull,
    // no depth (1 byte each) and no label (4 bytes).
    if expanded then
        writer.At <- writer.At - 13
        if r.SrcBlend < 0 then P.u8 writer 0
        else
            P.u8 writer 1
            // Source, destination and add, for color and then alpha.
            P.u8 writer r.SrcBlend
            P.u8 writer r.DstBlend
            P.u8 writer 0
            P.u8 writer (alphaFactor r.SrcBlend)
            P.u8 writer (alphaFactor r.DstBlend)
            P.u8 writer 0
        P.u32 writer 15
        P.u8 writer r.Topology
        P.u8 writer r.Front
        P.u8 writer r.Cull
        P.u8 writer (flag (r.Depth >= 0))
        if r.Depth >= 0 then
            P.u8 writer (int formatDepth32)
            P.u8 writer (flag r.DepthWrite)
            P.u8 writer r.Depth
        P.u32 writer 0
    else
        // Packed programs only ever vary the cull mode.
        writer.At <- writer.At - 6
        P.u8 writer r.Cull
        writer.At <- writer.At + 5

let private layoutEntry (binding:int) (visibility:int) (kind:int) : unit =
    P.u32 writer binding
    P.u32 writer visibility
    P.u8 writer kind

/// Bindings: 0 vertex uniforms, 1 fragment uniforms, and the declared combined image sampler.
let private encodeLayout (id:int64) (r:Resources) : unit =
    command 0x000E
    P.u64 writer id
    P.u32 writer (bindingCount r)
    if r.VertexWords > 0 then layoutEntry 0 1 0
    if r.FragmentWords > 0 then layoutEntry 1 2 0
    if r.SamplerBinding >= 0 then layoutEntry r.SamplerBinding 2 4
    P.u32 writer 0

let private uniformEntry (binding:int) (buffer:int64) (words:int) : unit =
    P.u32 writer binding
    P.u8 writer 0
    P.u64 writer buffer
    P.u64 writer 0L
    P.u64 writer (int64 words * 4L)

let private encodeGroup (id:int64) (p:Program) (image:Texture option) : unit =
    let r : Resources = p.Resources
    command 0x0010
    P.u64 writer id
    P.u64 writer p.Layout
    P.u32 writer (bindingCount r)
    if r.VertexWords > 0 then uniformEntry 0 p.VertexUniform r.VertexWords
    if r.FragmentWords > 0 then uniformEntry 1 p.FragmentUniform r.FragmentWords
    match image with
    | Some x ->
        P.u32 writer r.SamplerBinding
        P.u8 writer 3
        P.u64 writer x.ImageView
        P.u64 writer x.ImageSampler
    | None -> ()
    P.u32 writer 0

/// Encode a uniform buffer and return its ID, or zero if there are no words.
let private encodeUniform (words:int) : int64 =
    if words = 0 then 0L
    else
        let buffer : int64 = newId ()
        P.createBuffer writer buffer (words * 4) (bufferUniform ||| P.BufferCopyDst)
        buffer

let private createProgram (encodeVertex:int64 -> unit) (encodeFragment:int64 -> unit) (raster:Raster)
                          (resources:Resources) : Program option =
    let vertexShader : int64 = newId ()
    let fragmentShader : int64 = newId ()
    let layout : int64 = if bindingCount resources > 0 then newId () else 0L
    start 0L 0
    encodeVertex vertexShader
    encodeFragment fragmentShader
    if layout <> 0L then encodeLayout layout resources
    let vertexUniform : int64 = encodeUniform resources.VertexWords
    let fragmentUniform : int64 = encodeUniform resources.FragmentWords
    let pipeline : int64 = newId ()
    encodePipeline pipeline layout vertexShader fragmentShader resources raster
    if submit 0L then
        Some { VertexShader = vertexShader
               FragmentShader = fragmentShader
               Resources = resources
               Layout = layout
               VertexUniform = vertexUniform
               FragmentUniform = fragmentUniform
               Pipeline = pipeline
               State = raster
               Alive = true }
    else None

let private encodeDestroyProgram (p:Program) : unit =
    P.destroyPipeline writer p.Pipeline
    if p.VertexUniform <> 0L then P.destroyBuffer writer p.VertexUniform
    if p.FragmentUniform <> 0L then P.destroyBuffer writer p.FragmentUniform
    if p.Layout <> 0L then P.destroyLayout writer p.Layout
    P.destroyShader writer p.FragmentShader
    P.destroyShader writer p.VertexShader

/// Check the size and "RGIR" magic; the service validates the stage and body.
let private validKernel (kernel:byte[]) : bool =
    kernel.Length >= minKernelBytes && kernel.Length <= maxKernelBytes
    && kernel.[0] = 0x52uy && kernel.[1] = 0x47uy
    && kernel.[2] = 0x49uy && kernel.[3] = 0x52uy

/// Check the size and little-endian SPIR-V magic; the service validates and translates the module.
let private validSpirv (code:byte[]) : bool =
    code.Length >= minSpirvBytes && code.Length <= maxSpirvBytes && code.Length % 4 = 0
    && code.[0] = 0x03uy && code.[1] = 0x02uy
    && code.[2] = 0x23uy && code.[3] = 0x07uy

/// Create a program from shaders the caller has checked.
let private createCustom (vs:byte[]) (fs:byte[]) (resources:Resources) : Program option =
    reserve (vs.Length + fs.Length)
    createProgram
        (fun (id:int64) -> P.createShader writer id vs)
        (fun (id:int64) -> P.createShader writer id fs)
        (listRaster 0) resources

/// Create a program from compiled RGIR kernels whose entry point is main.
/// Inputs: location 0 is the float32x4 position, location 1 the unorm8x4 RGBA color.
let program (vs:byte[]) (fs:byte[]) : Program option =
    if not (validKernel vs) || not (validKernel fs) || not (idle ()) then None
    else createCustom vs fs (packedResources ())

/// Like program, from SPIR-V modules, which are passed to the service intact.
let spirvProgram (vs:byte[]) (fs:byte[]) : Program option =
    if not (validSpirv vs) || not (validSpirv fs) || not (idle ()) then None
    else createCustom vs fs (packedResources ())

let private validUniforms (vsWords:int) (fsWords:int) : bool =
    vsWords >= 0 && vsWords <= maxUniformWords && fsWords >= 0 && fsWords <= maxUniformWords
    && vsWords + fsWords <= P.MaxGrantBytes / 4

/// Create an RGIR program for drawGeometry and drawResources, taking FloatVertex.
/// Declares vertex uniforms at binding 0 and fragment uniforms at binding 1, sized in
/// 32-bit words (0 for none), and a combined image sampler at binding 2 if sampled.
let programResources (vs:byte[]) (fs:byte[]) (vsWords:int) (fsWords:int) (sampled:bool) : Program option =
    if not (validUniforms vsWords fsWords)
       || not (validKernel vs) || not (validKernel fs) || not (idle ()) then None
    else createCustom vs fs (expandedResources 2 vsWords fsWords (if sampled then 2 else (-1)))

/// Like programResources, from SPIR-V modules. The combined image sampler is at samplerBinding:
/// -1 for none, 2, or 1 if there are no fragment uniforms. vertexInputs is 2 for FloatVertex,
/// or 0 for a procedural program, drawn only by drawProcedural.
let spirvResources (vs:byte[]) (fs:byte[]) (vsWords:int) (fsWords:int) (samplerBinding:int) (vertexInputs:int) : Program option =
    let validSampler : bool =
        samplerBinding = -1 || samplerBinding = 2 || (samplerBinding = 1 && fsWords = 0)
    if not (validUniforms vsWords fsWords) || not validSampler
       || not (vertexInputs = 0 || vertexInputs = 2)
       || not (validSpirv vs) || not (validSpirv fs) || not (idle ()) then None
    else createCustom vs fs (expandedResources vertexInputs vsWords fsWords samplerBinding)

let destroyProgram (p:Program) : bool =
    if not p.Alive || not (idle ()) then false
    else
        start 0L 0
        encodeDestroyProgram p
        let destroyed : bool = submit 0L
        if destroyed then p.Alive <- false
        destroyed

/// Return a target's built-in program, creating it on first use.
let private builtIn (t:Target) (slot:int) : Program option =
    match t.Programs.[slot] with
    | Some p -> Some p
    | None ->
        let created : Program option =
            createProgram
                (fun (id:int64) -> encodeVertexShader id)
                (fun (id:int64) -> encodeFragmentShader id)
                (listRaster (cullValue slot)) (packedResources ())
        t.Programs.[slot] <- created
        created

let private newTarget (width:int) (height:int) (texture:int64) (view:int64) (source:Texture option) : Target =
    let programs : Program option[] = Array.create slotCount None
    { Width = width
      Height = height
      Texture = texture
      View = view
      Source = source
      Programs = programs
      DepthView = 0L
      Readback = 0L
      ReadbackBytes = 0
      Live = true }

/// Create a BGRA8 target cleared to transparent, so no earlier contents are visible.
let create (width:int) (height:int) : Target option =
    if width < 1 || width > maxDimension || height < 1 || height > maxDimension
       || not (idle ()) then None
    else
        let texture : int64 = newId ()
        let view : int64 = newId ()
        start 0L 0
        P.createTexture writer texture width height (P.TextureCopySrc ||| P.TextureRenderAttachment) 0
        P.createView writer view texture
        encodeClear view true 0u 0L 0
        if submit 0L then Some (newTarget width height texture view None)
        else None

/// Create a target that renders directly into a live texture, keeping its contents.
/// It cannot be presented, and the texture cannot be sampled by draws to it.
/// Destroy every such target before the texture.
let textureTarget (x:Texture) : Target option =
    if not x.ImageAlive || not (idle ()) then None
    else
        x.ImageTargets <- x.ImageTargets + 1
        Some (newTarget x.ImageWidth x.ImageHeight x.ImageTexture x.ImageView (Some x))

let clear (t:Target) (argb:uint32) : bool =
    if not (usable t) then false
    else
        start 0L 0
        encodeClear t.View true argb 0L 0
        submit 0L

/// Clear color, depth or both, preserving the other. Depth is float32 bits in 0.0..1.0.
/// Clearing neither is rejected.
let clearAttachments (t:Target) (color:bool) (argb:uint32) (depth:bool) (depthBits:int) : bool =
    if not (color || depth) || (depth && (depthBits < 0 || depthBits > P.One))
       || not (usable t) then false
    else
        start 0L 0
        let depthView : int64 = if depth then encodeDepth t else 0L
        encodeClear t.View color argb depthView depthBits
        let cleared : bool = submit 0L
        if cleared then keepDepth t depthView
        cleared

/// Exchange bytes 0 and 2, converting between RGBA8 and BGRA8.
let private swapRedBlue (color:uint32) : uint32 =
    (color &&& 0xff00ff00u)
    ||| ((color >>> 16) &&& 0xffu)
    ||| ((color &&& 0xffu) <<< 16)

let private writeVertex (address:int64) (flipY:bool) (v:Vertex) : unit =
    ptrWrite32 address v.X
    // The provider's viewport has NDC Y pointing down.
    ptrWrite32 (address + 4L) (if flipY then v.Y ^^^ 0x80000000 else v.Y)
    ptrWrite32 (address + 8L) v.Z
    ptrWrite32 (address + 12L) v.W
    ptrWrite32 (address + 16L) (int (swapRedBlue v.Argb))

let private putVertex (flipY:bool) (vertex:int -> Vertex) (address:int64) (index:int) : bool =
    writeVertex address flipY (vertex index)
    true

let private putChecked (vertex:int -> Vertex option) (address:int64) (index:int) : bool =
    match vertex index with
    | Some v ->
        writeVertex address false v
        true
    | None -> false

let private drawable (t:Target) (count:int) : bool =
    count >= 3 && count % 3 = 0 && count <= P.MaxGrantBytes / vertexBytes && usable t

/// The one packed draw path; callers check drawable first.
/// put writes the vertex with the given index to an address; false abandons the draw.
let private submitDraw (t:Target) (p:Program) (count:int) (put:int64 -> int -> bool) : bool =
    let grantBytes : int = count * vertexBytes
    let buffer : int64 = newId ()
    start 0L 1
    P.createBuffer writer buffer grantBytes (P.BufferVertex ||| P.BufferCopyDst)
    P.writeBuffer writer buffer 0
    P.beginEncoder writer
    P.beginRenderPass writer t.View false 0u
    P.setPipeline writer p.Pipeline
    P.setVertexBuffer writer buffer
    P.draw writer count 0
    P.endRenderPass writer
    P.submitEncoder writer (newId ())
    P.destroyBuffer writer buffer
    let length : int = finish 0L grantBytes 0 0
    let address : int64 = stage length grantBytes 0
    if address = 0L then false
    else
        let vertices : int64 = address + int64 length
        let mutable complete : bool = true
        let mutable i : int = 0
        drawing <- true
        while complete && i < count do
            complete <- put (vertices + int64 (i * vertexBytes)) i
            i <- i + 1
        drawing <- false
        if complete then send address (length + grantBytes)
        else
            releaseScratch address
            false

let private drawBuiltIn (t:Target) (slot:int) (count:int) (vertex:int -> Vertex) : bool =
    if not (drawable t count) then false
    else
        match builtIn t slot with
        | Some p -> submitDraw t p count (fun (address:int64) (i:int) -> putVertex true vertex address i)
        | None -> false

/// Draw a triangle list over the current contents.
let draw (t:Target) (count:int) (vertex:int -> Vertex) : bool =
    drawBuiltIn t slotUnculled count vertex

/// Draw with culling, by winding as seen on screen: 1 none, 2 clockwise, 3 counter-clockwise.
let drawCulled (t:Target) (cull:int) (count:int) (vertex:int -> Vertex) : bool =
    if cull = 1 then drawBuiltIn t slotUnculled count vertex
    elif cull = 2 then drawBuiltIn t slotCullClockwise count vertex
    elif cull = 3 then drawBuiltIn t slotCullCounterClockwise count vertex
    else false

/// Draw with a program or spirvProgram. Y is passed unmodified, so +Y points down as in Vulkan.
let drawProgram (t:Target) (p:Program) (count:int) (vertex:int -> Vertex) : bool =
    if not p.Alive || p.Resources.Expanded || not (drawable t count) then false
    else submitDraw t p count (fun (address:int64) (i:int) -> putVertex false vertex address i)

/// Like drawProgram, but any None abandons the draw before submission and returns false.
let drawProgramChecked (t:Target) (p:Program) (count:int) (vertex:int -> Vertex option) : bool =
    if not p.Alive || p.Resources.Expanded || not (drawable t count) then false
    else submitDraw t p count (fun (address:int64) (i:int) -> putChecked vertex address i)

let private writeFloatVertex (at:int64) (v:FloatVertex) : unit =
    ptrWrite32 at v.X
    ptrWrite32 (at + 4L) v.Y
    ptrWrite32 (at + 8L) v.Z
    ptrWrite32 (at + 12L) v.W
    ptrWrite32 (at + 16L) v.R
    ptrWrite32 (at + 20L) v.G
    ptrWrite32 (at + 24L) v.B
    ptrWrite32 (at + 28L) v.A

let private writeFloatVertices (address:int64) (count:int) (vertex:int -> FloatVertex) : unit =
    drawing <- true
    for i = 0 to count - 1 do
        writeFloatVertex (address + int64 (i * floatVertexBytes)) (vertex i)
    drawing <- false

/// Stop at the first None and return false.
let private writeCheckedVertices (address:int64) (count:int) (vertex:int -> FloatVertex option) : bool =
    let mutable complete : bool = true
    let mutable i : int = 0
    drawing <- true
    while complete && i < count do
        match vertex i with
        | Some v -> writeFloatVertex (address + int64 (i * floatVertexBytes)) v
        | None -> complete <- false
        i <- i + 1
    drawing <- false
    complete

let private writeWords (address:int64) (data:int[]) : unit =
    for i = 0 to data.Length - 1 do
        ptrWrite32 (address + int64 (i * 4)) data.[i]

/// Copy a span and zero the rest of the declared words.
let private writeSpan (address:int64) (span:UniformSpan) (words:int) : unit =
    for i = 0 to span.Words - 1 do
        let offset : int64 = int64 (i * 4)
        ptrWrite32 (address + offset) (int (ptrRead32 (span.Address + offset)))
    for i = span.Words to words - 1 do
        ptrWrite32 (address + int64 (i * 4)) 0

/// Upload vertices once into a persistent buffer.
let geometry (count:int) (vertex:int -> FloatVertex) : Geometry option =
    if count < 1 || count > P.MaxGrantBytes / floatVertexBytes || not (idle ()) then None
    else
        let bytes : int = count * floatVertexBytes
        let buffer : int64 = newId ()
        start 0L 1
        P.createBuffer writer buffer bytes (P.BufferVertex ||| P.BufferCopyDst)
        P.writeBuffer writer buffer 0
        let length : int = finish 0L bytes 0 0
        let address : int64 = stage length bytes 0
        if address = 0L then None
        else
            writeFloatVertices (address + int64 length) count vertex
            if send address (length + bytes) then
                Some { GeometryBuffer = buffer
                       GeometryCount = count
                       GeometryAlive = true }
            else None

/// Upload native indices of indexBytes (1 or 2) each as uint16.
let private uploadIndices (count:int) (data:int64) (indexBytes:int) : Indices option =
    // The count bound also holds after padding to four bytes.
    if count < 1 || count > P.MaxGrantBytes / 4 * 2
       || not (validRange data (int64 count * int64 indexBytes)) || not (idle ()) then None
    else
        let bytes : int = aligned (count * 2)
        let buffer : int64 = newId ()
        start 0L 1
        P.createBuffer writer buffer bytes (bufferIndex ||| P.BufferCopyDst)
        P.writeBuffer writer buffer 0
        let length : int = finish 0L bytes 0 0
        let address : int64 = stage length bytes 0
        if address = 0L then None
        else
            let destination : int64 = address + int64 length
            for i = 0 to count - 1 do
                let source : int64 = data + int64 (i * indexBytes)
                let value : int =
                    if indexBytes = 1 then int (ptrRead8 source) &&& 0xff
                    else int (ptrRead16 source) &&& 0xffff
                ptrWrite16 (destination + int64 (i * 2)) value
            if count % 2 = 1 then ptrWrite16 (destination + int64 (count * 2)) 0
            if send address (length + bytes) then
                Some { IndexBuffer = buffer
                       IndexCount = count
                       IndicesAlive = true }
            else None

/// Upload count uint16 indices from native memory once into a persistent buffer.
let indices (count:int) (data:int64) : Indices option =
    uploadIndices count data 2

/// Like indices, widening uint8 indices to uint16.
let indices8 (count:int) (data:int64) : Indices option =
    uploadIndices count data 1

let private encodeSampler (id:int64) (repeatS:bool) (repeatT:bool) (linearMin:bool) (linearMag:bool) : unit =
    let command : int = writer.At
    P.createNearestSampler writer id
    let next : int = writer.At
    // Skip the opcode and ID.
    writer.At <- command + 10
    P.u8 writer (flag repeatS)
    P.u8 writer (flag repeatT)
    P.u8 writer 0
    P.u8 writer (flag linearMag)
    P.u8 writer (flag linearMin)
    writer.At <- next

/// Replace a texture's addressing and filtering, keeping its image.
let updateSampler (x:Texture) (repeatS:bool) (repeatT:bool) (linearMin:bool) (linearMag:bool) : bool =
    if not x.ImageAlive || not (idle ()) then false
    else
        let sampler : int64 = newId ()
        start 0L 0
        encodeSampler sampler repeatS repeatT linearMin linearMag
        P.destroySampler writer x.ImageSampler
        let updated : bool = submit 0L
        if updated then x.ImageSampler <- sampler
        updated

/// Upload tightly packed RGBA8 pixels from native memory into a persistent BGRA8 texture.
/// Rows keep their order.
/// Addressing is repeat or clamp; filtering is linear or nearest.
let texture (w:int) (h:int) (pixels:int64) (repeatS:bool) (repeatT:bool) (linearMin:bool) (linearMag:bool) : Texture option =
    if w < 1 || w > maxDimension || h < 1 || h > maxDimension
       || w * h > P.MaxGrantBytes / 4 || not (validRange pixels (int64 (w * h) * 4L))
       || not (idle ()) then None
    else
        let bytes : int = w * h * 4
        let image : int64 = newId ()
        let view : int64 = newId ()
        let sampler : int64 = newId ()
        start 0L 1
        let usage : int =
            P.TextureBinding ||| P.TextureCopyDst ||| P.TextureCopySrc ||| P.TextureRenderAttachment
        P.createTexture writer image w h usage 0
        P.writeTexture writer image 0 w h
        P.createView writer view image
        encodeSampler sampler repeatS repeatT linearMin linearMag
        let length : int = finish 0L bytes 0 0
        let address : int64 = stage length bytes 0
        if address = 0L then None
        else
            let destination : int64 = address + int64 length
            for i = 0 to w * h - 1 do
                let offset : int64 = int64 (i * 4)
                ptrWrite32 (destination + offset) (int (swapRedBlue (uint32 (ptrRead32 (pixels + offset)))))
            if send address (length + bytes) then
                Some { ImageWidth = w
                       ImageHeight = h
                       ImageTexture = image
                       ImageView = view
                       ImageSampler = sampler
                       ImageTargets = 0
                       ImageAlive = true }
            else None

let private destroyBuffer (buffer:int64) : bool =
    start 0L 0
    P.destroyBuffer writer buffer
    submit 0L

let destroyGeometry (g:Geometry) : bool =
    if not g.GeometryAlive || not (idle ()) then false
    else
        let destroyed : bool = destroyBuffer g.GeometryBuffer
        if destroyed then g.GeometryAlive <- false
        destroyed

let destroyIndices (i:Indices) : bool =
    if not i.IndicesAlive || not (idle ()) then false
    else
        let destroyed : bool = destroyBuffer i.IndexBuffer
        if destroyed then i.IndicesAlive <- false
        destroyed

/// Rejected while any target from textureTarget is live.
let destroyTexture (x:Texture) : bool =
    if not x.ImageAlive || x.ImageTargets > 0 || not (idle ()) then false
    else
        start 0L 0
        P.destroySampler writer x.ImageSampler
        P.destroyView writer x.ImageView
        P.destroyTexture writer x.ImageTexture
        let destroyed : bool = submit 0L
        if destroyed then x.ImageAlive <- false
        destroyed

/// Check everything an expanded draw needs except its uniforms and vertex source.
let private expandedDrawable (t:Target) (p:Program) (inputs:int) (raster:Raster)
                             (image:Texture option) (count:int) : bool =
    let sampled : bool = p.Resources.SamplerBinding >= 0
    let imageMatches : bool =
        match image with
        // Sampling the texture being rendered to would be feedback.
        | Some x -> sampled && x.ImageAlive && x.ImageTexture <> t.Texture
        | None -> not sampled
    p.Alive && p.Resources.Expanded && p.Resources.Inputs = inputs
    && imageMatches && validRaster raster
    && validCount raster.Topology count
    && usable t

/// Arrays must match the declared sizes exactly.
let private arraysMatch (p:Program) (vsData:int[]) (fsData:int[]) : bool =
    vsData.Length = p.Resources.VertexWords && fsData.Length = p.Resources.FragmentWords

/// A declared block takes a nonempty span of at most its size; an undeclared one takes 0L and 0.
let private validSpan (span:UniformSpan) (words:int) : bool =
    if words = 0 then span.Address = 0L && span.Words = 0
    else
        span.Words > 0 && span.Words <= words
        && validRange span.Address (int64 span.Words * 4L)

let private spansMatch (p:Program) (vsData:UniformSpan) (fsData:UniformSpan) : bool =
    validSpan vsData p.Resources.VertexWords && validSpan fsData p.Resources.FragmentWords

/// Whether count transient vertices fit in a batch with the program's uniforms.
let private transientFits (p:Program) (count:int) : bool =
    let uniformBytes : int = (p.Resources.VertexWords + p.Resources.FragmentWords) * 4
    count <= (P.MaxGrantBytes - uniformBytes) / floatVertexBytes

/// Write both uniform blocks, vertex first.
let private writeArrays (address:int64) (vsData:int[]) (fsData:int[]) : unit =
    writeWords address vsData
    writeWords (address + int64 (vsData.Length * 4)) fsData

let private writeSpans (address:int64) (p:Program) (vsData:UniformSpan) (fsData:UniformSpan) : unit =
    let vsWords : int = p.Resources.VertexWords
    writeSpan address vsData vsWords
    writeSpan (address + int64 (vsWords * 4)) fsData p.Resources.FragmentWords

/// The one expanded draw path; callers check bounds, uniforms and expandedDrawable first.
/// writeUniforms fills the declared blocks. upload writes count transient vertices, and false
/// abandons the draw; without it, vertices is a persistent buffer, unused by procedural programs.
/// A zero index buffer means a nonindexed draw.
let private submitExpanded (t:Target) (p:Program) (raster:Raster) (image:Texture option)
                           (writeUniforms:int64 -> unit) (upload:(int64 -> bool) option)
                           (vertices:int64) (index:int64) (first:int) (count:int) : bool =
    let vsBytes : int = p.Resources.VertexWords * 4
    let fsBytes : int = p.Resources.FragmentWords * 4
    let transientBytes : int =
        match upload with
        | Some _ -> count * floatVertexBytes
        | None -> 0
    let grantBytes : int = vsBytes + fsBytes + transientBytes
    let uniformGrants : int = flag (vsBytes > 0) + flag (fsBytes > 0)
    let rebuild : bool = not (sameRaster p.State raster)
    start 0L (uniformGrants + flag (transientBytes > 0))
    let pipeline : int64 = if rebuild then newId () else p.Pipeline
    if rebuild then
        encodePipeline pipeline p.Layout p.VertexShader p.FragmentShader p.Resources raster
    let depthView : int64 = if raster.Depth >= 0 then encodeDepth t else 0L
    let group : int64 = if p.Layout <> 0L then newId () else 0L
    if group <> 0L then encodeGroup group p image
    if vsBytes > 0 then P.writeBuffer writer p.VertexUniform 0
    if fsBytes > 0 then P.writeBuffer writer p.FragmentUniform (uniformGrants - 1)
    let buffer : int64 = if transientBytes > 0 then newId () else vertices
    if transientBytes > 0 then
        P.createBuffer writer buffer transientBytes (P.BufferVertex ||| P.BufferCopyDst)
        P.writeBuffer writer buffer uniformGrants
    P.beginEncoder writer
    // Always prepare: the texture may have been rendered to since it was last sampled.
    match image with
    | Some x -> P.prepareSampledTexture writer x.ImageTexture
    | None -> ()
    // A depth attachment created by this batch starts at 1.0.
    beginPass t.View false 0u depthView (depthView <> t.DepthView) P.One
    P.setPipeline writer pipeline
    if group <> 0L then P.setGroup writer group
    if p.Resources.Inputs > 0 then P.setVertexBuffer writer buffer
    if index = 0L then P.draw writer count first
    else
        // Bind uint16 indices at offset 0.
        command 0x0205
        P.u64 writer index
        P.u8 writer 0
        P.u64 writer 0L
        // Index count, instance count, first index, base vertex, first instance.
        command 0x020B
        P.u32 writer count
        P.u32 writer 1
        P.u32 writer first
        P.u32 writer 0
        P.u32 writer 0
    P.endRenderPass writer
    P.submitEncoder writer (newId ())
    if group <> 0L then P.destroyGroup writer group
    if transientBytes > 0 then P.destroyBuffer writer buffer
    if rebuild then P.destroyPipeline writer p.Pipeline
    let length : int = finish 0L vsBytes fsBytes transientBytes
    let address : int64 = stage length grantBytes 0
    if address = 0L then false
    else
        let grants : int64 = address + int64 length
        writeUniforms grants
        let complete : bool =
            match upload with
            | Some write -> write (grants + int64 (vsBytes + fsBytes))
            | None -> true
        if not complete then
            releaseScratch address
            false
        else
            let drawn : bool = send address (length + grantBytes)
            if drawn then
                p.Pipeline <- pipeline
                p.State <- raster
                keepDepth t depthView
            drawn

/// Draw persistent geometry with a programResources program. Uniform data must match the
/// declared sizes, and image must be given exactly when the program samples.
/// With indices, first and count are in indices; otherwise they are in vertices.
/// The caller must check that every index in the drawn range is within the geometry
/// (GlesStorage does); index values are not checked here.
let drawGeometry (t:Target) (p:Program) (raster:Raster) (vsData:int[]) (fsData:int[]) (image:Texture option)
                 (g:Geometry) (index:Indices option) (first:int) (count:int) : bool =
    let available : int =
        match index with
        | Some i -> if i.IndicesAlive then i.IndexCount else 0
        | None -> g.GeometryCount
    let indexBuffer : int64 =
        match index with
        | Some i -> i.IndexBuffer
        | None -> 0L
    if not g.GeometryAlive || first < 0
       || not (arraysMatch p vsData fsData)
       || not (expandedDrawable t p 2 raster image count)
       || count > available - first then false
    else
        submitExpanded t p raster image
            (fun (address:int64) -> writeArrays address vsData fsData)
            None g.GeometryBuffer indexBuffer first count

/// Like drawGeometry, with vertices that last for this draw only.
let drawResources (t:Target) (p:Program) (raster:Raster) (vsData:int[]) (fsData:int[]) (image:Texture option)
                  (count:int) (vertex:int -> FloatVertex) : bool =
    if not (arraysMatch p vsData fsData)
       || not (expandedDrawable t p 2 raster image count)
       || not (transientFits p count) then false
    else
        let upload (address:int64) : bool =
            writeFloatVertices address count vertex
            true
        submitExpanded t p raster image
            (fun (address:int64) -> writeArrays address vsData fsData)
            (Some upload) 0L 0L 0 count

/// Like drawResources, with native uniforms, which may be shorter than declared; the rest is zero.
/// Any None abandons the draw before submission and returns false.
let drawResourcesChecked (t:Target) (p:Program) (raster:Raster) (vsData:UniformSpan) (fsData:UniformSpan)
                         (image:Texture option) (count:int) (vertex:int -> FloatVertex option) : bool =
    if not (spansMatch p vsData fsData)
       || not (expandedDrawable t p 2 raster image count)
       || not (transientFits p count) then false
    else
        let upload (address:int64) : bool = writeCheckedVertices address count vertex
        submitExpanded t p raster image
            (fun (address:int64) -> writeSpans address p vsData fsData)
            (Some upload) 0L 0L 0 count

/// Draw a procedural spirvResources program, whose vertex shader uses VertexIndex, starting at first.
/// Uniforms are as for drawResourcesChecked.
let drawProcedural (t:Target) (p:Program) (raster:Raster) (vsData:UniformSpan) (fsData:UniformSpan)
                   (image:Texture option) (first:int) (count:int) : bool =
    if first < 0
       || not (spansMatch p vsData fsData)
       || not (expandedDrawable t p 0 raster image count)
       || count > 2147483647 - first then false
    else
        submitExpanded t p raster image
            (fun (address:int64) -> writeSpans address p vsData fsData)
            None 0L 0L first count

/// Copy a rectangle, tightly packed. The protocol helper only encodes origin (0, 0).
let private encodeCopy (t:Target) (x:int) (y:int) (width:int) (height:int) (buffer:int64) : unit =
    let command : int = writer.At
    P.copyTextureToBuffer writer t.Texture width height buffer
    let next : int = writer.At
    writer.At <- command + 10
    P.u32 writer x
    P.u32 writer y
    writer.At <- next

/// Read a rectangle with a top-left origin; put receives relative x, y and ARGB.
let readPixels (t:Target) (x:int) (y:int) (width:int) (height:int) (put:int -> int -> uint32 -> unit) : bool =
    if x < 0 || y < 0 || width < 1 || height < 1
       || width > t.Width - x || height > t.Height - y
       || not (usable t) then false
    else
        let bytes : int = width * height * 4
        let grow : bool = bytes > t.ReadbackBytes
        let buffer : int64 = if grow then newId () else t.Readback
        start 0L 0
        if grow then
            if t.Readback <> 0L then P.destroyBuffer writer t.Readback
            P.createBuffer writer buffer bytes P.BufferCopyDst
        P.beginEncoder writer
        encodeCopy t x y width height buffer
        P.submitEncoder writer (newId ())
        P.readBuffer writer buffer bytes
        let length : int = finish 0L 0 0 0
        let address : int64 = stage length 0 bytes
        if address = 0L then false
        else
            let request : int = aligned length
            let pixels : int64 = address + int64 request
            let result : int = submitRender address request pixels bytes
            if result >= 0 && grow then
                t.Readback <- buffer
                t.ReadbackBytes <- bytes
            if result = bytes then
                for row = 0 to height - 1 do
                    for column = 0 to width - 1 do
                        let offset : int = (row * width + column) * 4
                        put column row (uint32 (ptrRead32 (pixels + int64 offset)))
            releaseScratch address
            result = bytes

/// Present without copying; requires an exclusive exporter-backed provider.
/// Targets from textureTarget are rejected.
let present (t:Target) : bool =
    match t.Source with
    | Some _ -> false
    | None ->
        if not (usable t) || not (renderPresentReady ()) then false
        else
            start t.Texture 0
            submit t.Texture

/// Destroy a target with its depth buffer and built-in programs; custom programs are left to their owner.
/// A target from textureTarget leaves its texture intact.
let destroy (t:Target) : bool =
    if not (usable t) then false
    else
        start 0L 0
        if t.Readback <> 0L then P.destroyBuffer writer t.Readback
        for slot = 0 to slotCount - 1 do
            match t.Programs.[slot] with
            | Some p -> encodeDestroyProgram p
            | None -> ()
        if t.DepthView <> 0L then
            P.destroyView writer t.DepthView
            P.destroyTexture writer (t.DepthView - 1L)
        match t.Source with
        | Some _ -> ()
        | None ->
            P.destroyView writer t.View
            P.destroyTexture writer t.Texture
        // A texture target may own nothing yet, leaving nothing to submit.
        let destroyed : bool = writer.Commands = 0 || submit 0L
        if destroyed then
            t.Live <- false
            match t.Source with
            | Some x -> x.ImageTargets <- x.ImageTargets - 1
            | None -> ()
        destroyed

/// Convert float32 bits to 0..255, rounding to nearest. Negatives and NaN give 0.
let unorm8 (bits:int) : int =
    if bits <= 0 || bits > 0x7f800000 then 0
    elif bits >= 0x3f800000 then 255
    else
        // value = mantissa / 2^shift; from shift 34 on, value * 255 rounds to zero.
        let shift : int = 150 - (bits >>> 23)
        if shift > 33 then 0
        else
            let mantissa : int64 = int64 ((bits &&& 0x7fffff) ||| 0x800000)
            int ((mantissa * 255L + (1L <<< (shift - 1))) >>> shift)
