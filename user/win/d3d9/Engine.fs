/// Direct3D 9 rendering. Consecutive draws with the same targets and pipeline share one Render/1
/// batch, with one upload, one shared buffer and one pass. Static indexed geometry can have buffers of
/// its own, which later batches use again. Textures and samplers may change between them
/// while conservative totals stay within the limits of Gpu/1. The batch stays pending until
/// something incompatible, EngineFlush, EngineDrain or EnginePresent sends it. Presenting is part
/// of the pending batch, or a batch that renders nothing if there is none.
///
/// A clear of whole targets sends the pending draws and then stays pending itself, in the C fields.
/// The pass of the next batch does it as it loads its attachments, if those are the cleared ones.
/// Otherwise it is sent before anything that must follow it, as a batch of its own. So there is never
/// both a pending clear and a pending draw. Clears of a part are draws, sent at once.
///
/// Draws and clears are sent in order without waiting for them. EngineDrain and EnginePresent
/// wait for the batch they send, and so for all before it.
///
/// A pending batch has two streams: the frame has what precedes the pass, such as new shaders and
/// bind groups, and another buffer has the pass. Vertices, indices and constants are copied to
/// the grant at once: those for the shared buffer from its start up, new geometry to keep from its
/// end down. flushWith then closes the gap and joins the streams right before the data.
///
/// Commands are encoded as they are issued, as in ../d3d11/D3dStream.fs; opcodes and field
/// orders are those of Rbt.Gpu.Render.Codec. engine.c owns the storage: `e` is the address of
/// struct Engine there, `d` that of struct State in d3d9.c, and `p` a struct ProgramPacket.
///
/// Shaders and pipelines are cached by content. The buffer and bind groups of draws are
/// destroyed by the batch that uses them. The provider wants handles in increasing order, so
/// code that may allocate handles elsewhere (TexTargets, TexPrepare) runs before a draw adds any,
/// and flushes pending draws or a pending clear before it allocates or sends anything: flushing
/// allocates the handle of the command buffer. It depends only on fields that belong to the batch or
/// the clear, and leaves those of the current operation alone, since it may happen inside those calls.
module Engine

open D3d9

[<CompilerIntrinsic("ptr_write16")>]
let ptrWrite16 (address: int64) (value: int) : unit = ()

// Bridges in engine.c. HRESULTs arrive sign-extended.
[<CompilerIntrinsic("win64:EngineSend")>]
let sendFrame (data: int64) (bytes: int64) : int64 = 0L
/// Does not wait. Any failure loses the device.
[<CompilerIntrinsic("win64:EngineSendDraw")>]
let sendDraws (data: int64) (bytes: int64) : int64 = 0L
/// Waits for these draws, or this clear, and all before them. Any failure loses the device.
[<CompilerIntrinsic("win64:EngineSendFinalDraw")>]
let sendFinalDraws (data: int64) (bytes: int64) : int64 = 0L
[<CompilerIntrinsic("win64:EngineNextHandle")>]
let allocateHandle (unused: int64) : int64 = 0L
[<CompilerIntrinsic("win64:EngineTargets")>]
let getTargets (color: int64) (depth: int64) (width: int64) (height: int64) : int64 = 0L
/// Writes the view of render target 1: -1 for none, 0 for the default target.
[<CompilerIntrinsic("win64:EngineSecondTarget")>]
let getSecondTarget (view: int64) : int64 = 0L
[<CompilerIntrinsic("win64:EnginePrepare")>]
let prepareTexture (stage: int64) (view: int64) (sampler: int64) : int64 = 0L
/// Writes the D3DFORMAT of the bound depth surface, or zero.
[<CompilerIntrinsic("win64:EngineDepthFormat")>]
let getDepthFormat (format: int64) : int64 = 0L
/// Writes the D3DFORMAT of the bound color target, or zero.
[<CompilerIntrinsic("win64:EngineColorFormat")>]
let getColorFormat (format: int64) : int64 = 0L
/// Writes the RECT, and returns zero while the scissor test is off.
[<CompilerIntrinsic("win64:EngineScissor")>]
let getScissor (rect: int64) : int64 = 0L
/// TexDrawBudget: UploadCapacity less the page-rounded uploads of the distinct textures sampled by
/// one draw, or 0 if that draw has too little memory or too many resources. Not limited to
/// GrantCapacity.
[<CompilerIntrinsic("win64:EngineDrawBudget")>]
let drawBudget (samplers: int64) (attachments: int64) : int64 = 0L
/// Whole triangles of vertices with this stride that fit; 0 if `bytes` is negative.
[<CompilerIntrinsic("win64:EngineTriangles")>]
let countTriangles (bytes: int64) (stride: int64) : int64 = 0L
[<CompilerIntrinsic("win64:EngineProfReason")>]
let profReason (r: int64) : int64 = 0L
[<CompilerIntrinsic("win64:EngineProfFlushed")>]
let profFlushed (draws: int64) (bytes: int64) (cold: int64) (slots: int64) (views: int64) : int64 = 0L
[<CompilerIntrinsic("win64:EngineProfDraw")>]
let profDraw (vsBytes: int64) (psBytes: int64) (vtxBytes: int64) (kept: int64) (flags: int64) : int64 = 0L
[<CompilerIntrinsic("win64:EngineProfTick")>]
let profTick (slot: int64) : int64 = 0L
/// In programs.c: Programs.programVertexOutputs for the bound shader. A UINT, so the upper 32 bits of the
/// result are undefined.
[<CompilerIntrinsic("win64:ProgramVertexOutputs")>]
let boundVertexOutputs () : int64 = 0L
[<CompilerIntrinsic("win64:EngineProgramShaderGen")>]
let programShaderGen () : int64 = 0L
[<CompilerIntrinsic("win64:EngineDirectCacheLookup")>]
let directCacheLookup (vertex: int64) (pixel: int64) (state: int64) (inputs: int64) : int64 = 0L
[<CompilerIntrinsic("win64:EngineDirectCacheInsert")>]
let directCacheInsert (vertex: int64) (pixel: int64) (state: int64) (inputs: int64) (slotPlusOne: int64) : unit = ()
/// How many whole `size`s fit in `total`, which must be small enough to multiply by 3
let countWhole (total: int64) (size: int64) : int64 = countTriangles (3L * total) size

// In d3d9.c and textures.c. All but the first return an HRESULT, with undefined upper 32 bits.
/// Address of struct State in d3d9.c
[<CompilerIntrinsic("win64:D3d9State")>]
let deviceState () : int64 = 0L
/// Send whatever is pending. Fails if the device is lost.
[<CompilerIntrinsic("win64:D3d9FlushDraws")>]
let flushDraws () : int64 = 0L
/// Writes the sampler for the states of a compact stage. Creating one flushes first.
[<CompilerIntrinsic("win64:texSampler")>]
let getSampler (stage: int64) (sampler: int64) : int64 = 0L
/// Keep the handles of a TexSurface until the current operation ends.
[<CompilerIntrinsic("win64:texUse")>]
let retainSurface (surface: int64) : int64 = 0L
/// Make the D2 texture of one TexSurface current.
[<CompilerIntrinsic("win64:texRefresh2D")>]
let refreshPlanar (surface: int64) : int64 = 0L

// --- struct Engine -------------------------------------------------------------

[<Literal>]
let EFrame = 0L
[<Literal>]
let EShaders = 8L
[<Literal>]
let EPipelines = 16L
/// End of the encoded commands, as an offset in the frame.
[<Literal>]
let EUsed = 24L
[<Literal>]
let ECommands = 32L
/// First handle allocated by the batch being encoded, or 0.
[<Literal>]
let EFirst = 40L
/// The commands did not fit; the batch must not be sent.
[<Literal>]
let EFailed = 48L
/// Why the last function that returns a handle returned 0.
[<Literal>]
let EStatus = 56L
[<Literal>]
let EWidth = 64L
[<Literal>]
let EHeight = 72L
[<Literal>]
let EColor = 80L
[<Literal>]
let EColorView = 88L
[<Literal>]
let EDepth = 96L
[<Literal>]
let EDepthView = 104L
[<Literal>]
let EFixedVertex = 112L
[<Literal>]
let EFixedPixel = 120L
/// Opaque black, for samplers without a texture.
[<Literal>]
let ENullTexture = 128L
[<Literal>]
let ENullView = 136L
[<Literal>]
let ENullSampler = 144L
[<Literal>]
let ENextShader = 152L
[<Literal>]
let ENextPipeline = 160L
// Targets of the current operation. Zero depth means there is none.
[<Literal>]
let ETargetColor = 168L
[<Literal>]
let ETargetDepth = 176L
[<Literal>]
let ETargetWidth = 184L
[<Literal>]
let ETargetHeight = 192L
/// The default depth texture is bound but differs in size from the color target.
[<Literal>]
let EDepthMismatch = 200L
/// u32 width, height as TexTargets reports them
[<Literal>]
let EExtent = 208L
[<Literal>]
let EPipeline = 216L
[<Literal>]
let ELayout = 224L
/// f32 x, y, width, height, near, far
[<Literal>]
let EView = 232L
/// u64[SamplerSlots] each
[<Literal>]
let EViews = 256L
[<Literal>]
let ESamplers = 416L
/// Where the uniforms, vertices and indices of pending draws go
[<Literal>]
let EGrant = 576L
/// Size of the buffer at EFrame
[<Literal>]
let ELimit = 584L
/// EFrame, EUsed and ELimit of the stream that is not selected. That is the pass, except while
/// draws write to it.
[<Literal>]
let EPassFrame = 592L
[<Literal>]
let EPassUsed = 600L
[<Literal>]
let EPassLimit = 608L
/// Are draws pending?
[<Literal>]
let BOpen = 616L
[<Literal>]
let BBuffer = 624L
/// drawBudget of the last draw's resources alone, whatever else its batch uses. Like BResources,
/// BViews and BSamplers it outlives the batch, so that draws with the same resources need not ask
/// for it again. BHeadroom is what limits a pending batch.
[<Literal>]
let BLimit = 632L
/// Address of the size, then the usage, in the CreateBuffer command
[<Literal>]
let BSizeAt = 640L
/// Size of the commands that begin the pass. They end with its empty label.
[<Literal>]
let BPassHead = 648L
/// Bytes of the grant in use
[<Literal>]
let BBytes = 656L
/// Offsets of the last uniforms, or -1, and the bind group with them, or 0
[<Literal>]
let BVertexAt = 664L
[<Literal>]
let BPixelAt = 672L
[<Literal>]
let BGroup = 680L
[<Literal>]
let BDraws = 688L
/// f32[6][8]: vertices of a partial clear, only while clearView runs, which uploads them at once. No draw
/// is prepared or assembled then, so draws use the start of this memory: see EProgramFogColor.
[<Literal>]
let EQuad = 696L
/// f32[4]: the fog color of a draw whose ps_2_0 shader the worker adds fog to, written once for all of its
/// packets. It shares the memory of EQuad. appendDraw copies it to the grant, so pending draws do not need
/// it.
[<Literal>]
let EProgramFogColor = 696L
/// f32[4]: start, end, density and 0 for table or vertex fog, right after the color, as in the grant. Those that the
/// mode does not use are 0.
[<Literal>]
let EProgramFogParameters = 712L
/// u32[8][33]: texture stage states, by stage and D3DTEXTURESTAGESTATETYPE
[<Literal>]
let EStages = 888L
/// How the current draw combines texture and diffuse: color, then alpha in bits 4 to 7. Each
/// is one operand, or two to multiply, in two bits each.
[<Literal>]
let ECombine = 1944L
/// u32[4]: the vertex locations 0, 1 and 2
[<Literal>]
let ELocations = 1952L
/// Shader model 3 tokens for textured fixed-function draws, and their sizes. The pixel shader
/// is complete up to its combining instructions.
[<Literal>]
let EVertexCode = 1968L
[<Literal>]
let VertexCodeBytes = 116L
[<Literal>]
let EPixelCode = 2084L
[<Literal>]
let PixelPrefixBytes = 56L
/// u32 D3DFORMAT of the current operation's depth target
[<Literal>]
let EDepthFormat = 2176L
/// RECT as the application set it
[<Literal>]
let EScissor = 2180L
/// u32 x, y, width, height of the scissor of the current draw or clear. Zero width means there
/// is none.
[<Literal>]
let EClip = 2196L
/// Shader model 3 tokens of the pixel shader for untextured draws that the GPU transforms or that
/// have an alpha test
[<Literal>]
let EPlainCode = 2212L
[<Literal>]
let PlainCodeBytes = 32L
/// Shader model 3 tokens of the vertex shaders that transform, for textured and untextured draws
[<Literal>]
let ETransformCode = 2244L
[<Literal>]
let TransformCodeBytes = 136L
[<Literal>]
let EPlainTransformCode = 2380L
[<Literal>]
let PlainTransformCodeBytes = 100L
/// u32 D3DFORMAT of the current operation's color target, and so of render target 1
[<Literal>]
let EColorFormat = 2480L
/// Render target 1 of the current operation, or 0. It has the size and format of ETargetColor.
[<Literal>]
let ETargetSecond = 2488L
/// The view that beginPass attaches as the second color target, or 0: ETargetSecond while a pass
/// clears both, or draws with a shader that writes both.
[<Literal>]
let EPassSecond = 2496L
/// struct ProgramPacket of partial clears and of all draws with fixed-function vertices
[<Literal>]
let EPacket = 2504L
// What all pending draws share
[<Literal>]
let BPipeline = 2664L
[<Literal>]
let BColor = 2672L
[<Literal>]
let BSecond = 2680L
[<Literal>]
let BDepth = 2688L
/// Sampler mask, and the number of attachments from bit SamplerSlots. 0 before the first batch.
[<Literal>]
let BResources = 2696L
/// Does any of the draws have indices in the shared buffer?
[<Literal>]
let BIndexed = 2704L
[<Literal>]
let BGroupCount = 2712L
/// EView, and the scissor in effect as in EClip, of the last draw
[<Literal>]
let BView = 2720L
[<Literal>]
let BClip = 2744L
/// Copies of EViews and ESamplers for the last draw
[<Literal>]
let BViews = 2760L
[<Literal>]
let BSamplers = 2920L
/// i64[MaxBatchDraws]: the bind groups to destroy (batchGroupsEx)
[<Literal>]
let BGroups = 8808L
/// Bytes that the textures and kept geometry of all pending draws leave for the shared buffer, before
/// the limit of GrantCapacity. Every change of resources is charged in full, even for textures
/// already counted.
[<Literal>]
let BHeadroom = 3592L
/// Resource slots charged to the batch: attachments, the shared buffer, each kept geometry, and all
/// samplers of the first draw and of every change of resources, even if they share textures
[<Literal>]
let BSlots = 3600L
/// Corners times instances of all pending draws: at most MaxBatchWork
[<Literal>]
let BWork = 3608L
/// The leaseState of packets that have one, for the functions of Programs.fs, or 0 before the first
[<Literal>]
let EGeometry = 3616L
/// Bytes and number of the geometry buffers that the batch creates. Their contents fill the grant
/// from its end down, each below the one before.
[<Literal>]
let BColdBytes = 3624L
[<Literal>]
let BColdCount = 3632L
/// Count of cache slots in BBatchLeases that pending draws use, which must not be evicted
[<Literal>]
let BLeases = 3640L
/// The age of the cache slot used last
[<Literal>]
let EGeometryClock = 3648L
/// i64[256] each (coldHandlesEx / coldSizesEx / batchLeases)
[<Literal>]
let BColdHandles = 17000L
[<Literal>]
let BColdSizes = 19048L
[<Literal>]
let BBatchLeases = 21096L
// The pending clear: values only, as they were when it was issued
/// D3DCLEAR flags, or 0 if no clear is pending
[<Literal>]
let CFlags = 3784L
/// The views to attach. The second is 0 unless the clear includes render target 1, and depth is 0
/// unless it includes depth or stencil.
[<Literal>]
let CColor = 3792L
[<Literal>]
let CSecond = 3800L
[<Literal>]
let CDepth = 3808L
/// EDepthFormat, which goes with CDepth
[<Literal>]
let CDepthFormat = 3816L
/// D3DCOLOR
[<Literal>]
let CFill = 3824L
/// f32 bits
[<Literal>]
let CZ = 3832L
/// As beginPass takes it: -1 to keep stencil
[<Literal>]
let CStencil = 3840L
// Draws with one application shader of model 2 and one fixed-function stage, and fixed-function draws
// that add the specular color or have fog
/// What the fixed-function pixel stage can read from the vertex shader: TEXCOORD0..7 in bits 0 to 7, of
/// which at most one is set, COLOR0 in bit 8, and if the shader writes them, COLOR1 in bit 9 and oFog in
/// bit 10. engineDraw ignores bit 9 unless SPECULARENABLE is on, and also with fog that has no factor,
/// which replaces the RGB. It ignores bit 10 without fog and with table fog.
[<Literal>]
let ELinkedInputs = 3848L
/// u32[120]: tokens of the engine's own stage, written once for each draw. The templates stay as they
/// are. This is one of:
/// - for an application's pixel shader, a vertex shader of at most 106 tokens, and 14 more for table or
///   vertex fog. That may leave no room for EFogColor: the fog color of such draws is at EProgramFogColor.
/// - for an application's vertex shader, a pixel shader of at most 33, or with fog, 45 if the vertex
///   shader writes oFog and 29 if not.
/// - for a fixed-function draw that adds the specular color or has fog, a vertex shader of at most 43
///   and right after it a pixel shader of at most 33, or with fog, 42: 85 in all.
/// So with fog, words 102 to 105 are free for EFogColor in the other two cases. With table or vertex fog,
/// the pixel shader is one without fog, and the vertex shader of the last case has at most 57: 90 in all.
/// Then the worker adds the fog, and EFogColor is not used.
[<Literal>]
let EStageCode = 3856L
/// f32[4]: c0 of the engine's pixel shader for a draw with fog but no mode in effect, in words 102 to 105 of
/// EStageCode
[<Literal>]
let EFogColor = 4264L
/// struct ProgramPacket: the application's packet, completed with the engine's pixel shader. It is not
/// EPacket, since renderPacket takes the vertices of that one to have the half-pixel offset already.
/// A fixed-function draw with shaders in EStageCode only keeps the size of its pixel shader here, in
/// PPixelShaderBytes, from enginePrepareFixed until its last packet.
[<Literal>]
let ELinkedPacket = 4336L
/// u32[LinkedLocationCount]: the vertex locations 0 to 10, written by engineReset
[<Literal>]
let ELinkedLocations = 4496L
/// Position, diffuse color, specular color and eight coordinate sets
[<Literal>]
let LinkedLocationCount = 11L
/// Size of the vertex shader at EStageCode
[<Literal>]
let ELinkedCodeBytes = 4544L
/// The attribute table for D3d9.fs, with room for the specular color and eight coordinate sets
[<Literal>]
let EAttributes = 4552L
[<Literal>]
let BViewCount = 4704L
[<Literal>]
let BUniqueViews = 4712L

// struct Shader: i64[4]
[<Literal>]
let ShaderStride = 32L
/// Size of the tokens, with the alpha key in the upper 32 bits
[<Literal>]
let ShaderBytes = 8L
[<Literal>]
let ShaderHashA = 16L
[<Literal>]
let ShaderHashB = 24L
/// A power of two
[<Literal>]
let ShaderSlots = 2048L

// struct EnginePipeline: i64[6]
[<Literal>]
let EntryStride = 48L
[<Literal>]
let EntryLayout = 8L
[<Literal>]
let EntryVertex = 16L
[<Literal>]
let EntryPixel = 24L
[<Literal>]
let EntryState = 32L
[<Literal>]
let EntryInputs = 40L
/// A power of two
[<Literal>]
let PipelineSlots = 2048L

/// O(1) shader & pipeline hash indexes and fast caches (engine.c asserts every offset)
[<Literal>]
let EShaderIndex = 23144L
[<Literal>]
let EPipelineIndex = 23152L
[<Literal>]
let EShaderFast = 23160L
[<Literal>]
let EShaderGen = 23168L
[<Literal>]
let ELastPipeVertex = 23176L
[<Literal>]
let ELastPipePixel = 23184L
[<Literal>]
let ELastPipeState = 23192L
[<Literal>]
let ELastPipeInputs = 23200L
[<Literal>]
let ELastPipeEntry = 23208L
[<Literal>]
let HashTableSlots = 8192L
[<Literal>]
let HashTableMask = 8191L
[<Literal>]
let ShaderFastSlots = 64L
[<Literal>]
let ShaderFastMask = 63L
[<Literal>]
let ShaderFastStride = 40L

// struct ProgramPacket
[<Literal>]
let PVertexShader = 0L
[<Literal>]
let PVertexShaderBytes = 8L
[<Literal>]
let PPixelShader = 16L
[<Literal>]
let PPixelShaderBytes = 24L
[<Literal>]
let PVertexConstants = 32L
[<Literal>]
let PPixelConstants = 40L
[<Literal>]
let PVertices = 48L
[<Literal>]
let PVertexBytes = 56L
[<Literal>]
let PVertexCount = 64L
[<Literal>]
let PInputCount = 72L
[<Literal>]
let PInputLocations = 80L
/// Bits 0 to 19 are the samplers. Bits 32 to 47 tell which of the pixel samplers 0 to 15 are cubes.
[<Literal>]
let PSamplerMask = 88L
/// Number of float4 registers that the shader needs from c0 on, or 0: up to MaxVertexRegisters
/// and MaxPixelRegisters. Relative addressing needs them all.
[<Literal>]
let PVertexConstantUsed = 96L
[<Literal>]
let PPixelConstantUsed = 104L
[<Literal>]
let PColorMask = 112L
/// u32 indices of the vertices, and their number: 0 for a draw without indices
[<Literal>]
let PIndices = 120L
[<Literal>]
let PIndexCount = 128L
/// The vertex locations, some but not all of the input locations, that advance per instance. Their
/// records follow the PVertexBytes of the others at PVertices. 0 if there are none, which allows
/// any instance count.
[<Literal>]
let PInstanceMask = 136L
/// At least 1
[<Literal>]
let PInstanceCount = 144L
/// For static indexed geometry without instancing, what the functions of Programs.fs take, or else 0.
/// After a geometryHit, PVertices and PIndices have no data until packIndexed.
[<Literal>]
let PLeaseState = 152L
[<Literal>]
let PacketBytes = 160L

// A cache slot of Programs.geometryAt
/// 0 if the slot is free
[<Literal>]
let GeometryHandle = 0L
[<Literal>]
let GeometryAge = 8L

// struct TexSurface and struct TexResource, besides what Programs.fs has (textures.c asserts them)
[<Literal>]
let SurfaceData = 16L
[<Literal>]
let SurfacePitch = 24L
[<Literal>]
let SurfaceTexture = 40L
[<Literal>]
let SurfaceView = 48L
/// RECT
[<Literal>]
let SurfacePending = 88L
/// u32 width, height
[<Literal>]
let SurfaceExtent = 104L
[<Literal>]
let SurfaceLockFlags = 112L
[<Literal>]
let SurfaceLocked = 116L
[<Literal>]
let SurfaceStale = 120L
[<Literal>]
let SurfaceComplete = 124L
/// Bytes per pixel or block
[<Literal>]
let ResourceUnit = 56L

// --- limits --------------------------------------------------------------------

[<Literal>]
let FrameCapacity = 196608L
/// Commands start after a header with one grant length. A batch without a grant is sent from
/// offset 4, so its shorter header ends at the same place.
[<Literal>]
let StreamAt = 20L
[<Literal>]
let CommandsAt = 32L
/// Largest buffer of a batch, and so its upload. Any one packet fits: at most 1 MiB of vertices
/// and instances, 256 KiB of indices and two sets of constants. The device takes buffers up to 4 MiB
/// (RENDER_GPU1_MAX_BUFFER_BYTES). Very large textures can leave less: see BLimit and BHeadroom.
[<Literal>]
let GrantCapacity = 3145728L
/// Bytes that Gpu/1 backs per submission: textures and the buffer, in whole pages
[<Literal>]
let UploadCapacity = 67108864L
/// Resources per submission in Gpu/1: textures, attachments and the buffer
[<Literal>]
let MaxBatchSlots = 512L
/// Samplers of a draw, numbered as in PSamplerMask and textures.c: those of the pixel shader, then
/// from PixelSamplers on the four of the vertex shader
[<Literal>]
let SamplerSlots = 20L
[<Literal>]
let PixelSamplers = 16L
/// A bit for each of SamplerSlots
[<Literal>]
let SamplerBits = 0xFFFFFL
/// Uniform offsets are multiples of this.
[<Literal>]
let UniformAlignment = 256L
/// As in engine.c. With MaxBatchSlots this keeps a batch within all limits but those on bytes:
/// - Pass stream, 16384 bytes: a draw takes at most 153 (bind group 14, two vertex buffers 44,
///   viewport 26, scissor 18, index buffer 19, draw 22, destroying the bind group 10), and
///   beginning and ending the pass, with Finish and destroying the buffer, less than 1024.
/// - VirGL objects, 128 per submission: 4 fixed states, 2 shaders and 3 attachments, and a view and
///   a sampler for each of SamplerSlots. That is 49, however many draws share them. Batches that change
///   resources have fewer: BSlots counts each slot of each change, and stays within 16.
/// - VirGL words, 16376 per submission: at most 128 per draw (uniforms 12, views and samplers 52,
///   buffers 11, viewport, correction and scissor 20, draw 15) and 1024 of setup. 64 draws leave
///   more than 6144 for shader text. The backend splits batches whose shaders need more.
/// - Work, 2^32 per submission: MaxBatchWork limits what the draws add, corners times instances, to
///   half of that. The rest is for uploads, attachments, shaders and the commands themselves.
[<Literal>]
let MaxBatchDraws = 1024L
/// Largest BWork, and so the most corners times instances of one packet: 2^31
[<Literal>]
let MaxBatchWork = 2147483648L
/// Most batches that a packet with several instances may be split into. One without is split into as
/// many as it takes, which its size limits.
[<Literal>]
let MaxSplitBatches = 4096L
/// More than the commands of one draw, without its shaders.
[<Literal>]
let DrawCommandRoom = 4096L
/// More than a draw takes outside the pass: at most 604 bytes for a bind group, 48 for the shared
/// buffer and 36 to replace kept geometry. What is left has room for flushWith to write all of
/// the new geometry, 22 bytes for each of at most 8.
[<Literal>]
let GroupCommandRoom = 3072L
/// Gpu/1 backs each resource with whole pages.
[<Literal>]
let PageBytes = 4096L
/// Shader command without the tokens
[<Literal>]
let ShaderOverhead = 32L
/// What precedes the tokens of a pixel shader with an alpha test: AlphaMagic, D3DCMPFUNC and
/// reference value, 32 bits each. The worker compiles the test into the module.
[<Literal>]
let AlphaPrefixBytes = 12L
/// The same for a ps_2_0 shader with fog that the worker also compiles in: after the reference value comes
/// FogMagic, plus 1 in the high byte for each step of the selector. With table or vertex fog,
/// the vertex shader has such a prefix too: see TableVertexKey.
[<Literal>]
let FogPrefixBytes = 16L
/// "FOG0"
[<Literal>]
let FogMagic = 0x30474F46L
/// "RD9A"
[<Literal>]
let AlphaMagic = 0x41394452L
[<Literal>]
let MaxPacketVertexBytes = 1048576L
/// Size of a float4 constant register
[<Literal>]
let RegisterBytes = 16L
[<Literal>]
let MaxVertexRegisters = 256L
[<Literal>]
let MaxPixelRegisters = 224L
/// c0 to c31, all that a ps_2_0 shader can read
[<Literal>]
let Model2PixelRegisters = 32L
/// Those, whether the shader reads them or not, and the fog color that the worker reads from c32. The
/// application's own c32 is never used.
[<Literal>]
let FogPixelRegisters = 33L
/// Those, and in c33 the parameters of table or vertex fog
[<Literal>]
let TablePixelRegisters = 34L
/// The version token of ps_2_0
[<Literal>]
let PixelShader2 = 0xFFFF0200L
/// c0 to c7, all that the engine's own vertex shaders read
[<Literal>]
let TransformRegisters = 8L
[<Literal>]
let MaxTargetExtent = 16384L
[<Literal>]
let Half32 = 0x3F000000L
[<Literal>]
let FormatX8R8G8B8 = 22L
[<Literal>]
let FormatD24S8 = 75L
[<Literal>]
let FormatA16B16G16R16F = 113L

// --- stream --------------------------------------------------------------------

/// Drop what the frame holds and start a batch. Never while draws are pending.
let start (e: int64) : unit =
    put e EUsed CommandsAt
    put e ECommands 0L
    put e EFirst 0L
    put e EFailed 0L

/// Address of the next `count` bytes, or 0 if they do not fit.
let reserve (e: int64) (count: int64) : int64 =
    let used = get e EUsed
    if get e EFailed <> 0L || used + count > get e ELimit then
        put e EFailed 1L
        0L
    else
        put e EUsed (used + count)
        get e EFrame + used

let emit8 (e: int64) (value: int64) : unit =
    let at = reserve e 1L
    if at <> 0L then ptrWrite8 at (int value)

let emit32 (e: int64) (value: int64) : unit =
    let at = reserve e 4L
    if at <> 0L then write32 at value

let emit64 (e: int64) (value: int64) : unit =
    let at = reserve e 8L
    if at <> 0L then ptrWrite64 at value

let command (e: int64) (opcode: int) : unit =
    let at = reserve e 2L
    if at <> 0L then
        ptrWrite16 at opcode
        put e ECommands (get e ECommands + 1L)

let handleCommand (e: int64) (opcode: int) (handle: int64) : unit =
    command e opcode
    emit64 e handle

let newHandle (e: int64) : int64 =
    let handle = allocateHandle 0L
    if get e EFirst = 0L then put e EFirst handle
    handle

/// The string "main"
let emitMain (e: int64) : unit =
    emit32 e 4L
    emit32 e 0x6E69616DL

let exchange (e: int64) (a: int64) (b: int64) : unit =
    let value = get e a
    put e a (get e b)
    put e b value

/// Select the other stream: the pass, or the frame again. ECommands counts both.
let swapStreams (e: int64) : unit =
    exchange e EFrame EPassFrame
    exchange e EUsed EPassUsed
    exchange e ELimit EPassLimit

let forgetField (e: int64) (field: int64) (first: int64) : unit =
    if get e field >= first then put e field 0L

let clearHashTable (table: int64) : unit =
    let mutable i = 0L
    while i < HashTableSlots do
        write32 (table + i * 4L) 0L
        i <- i + 1L

let invalidateEngineCaches (e: int64) : unit =
    put e EShaderGen (get e EShaderGen + 1L)
    put e ELastPipeEntry 0L
    clearHashTable (get e EShaderIndex)
    clearHashTable (get e EPipelineIndex)

let insertShaderIndex (idxTable: int64) (hashA: int64) (slotPlusOne: int64) : unit =
    let mutable slot = (hashA ^^^ (hashA >>> 32)) &&& HashTableMask
    while read32 (idxTable + slot * 4L) <> 0L do
        slot <- (slot + 1L) &&& HashTableMask
    write32 (idxTable + slot * 4L) slotPlusOne

let rebuildShaderIndex (e: int64) : unit =
    let idxTable = get e EShaderIndex
    clearHashTable idxTable
    let table = get e EShaders
    let mutable i = 0L
    while i < ShaderSlots do
        let entry = table + i * ShaderStride
        if get entry 0L <> 0L then
            insertShaderIndex idxTable (get entry ShaderHashA) (i + 1L)
        i <- i + 1L

let pipeHash (vertex: int64) (pixel: int64) (state: int64) (inputs: int64) : int64 =
    let k0 = (vertex ^^^ (pixel * -7046029254386353131L)) * -4658895280553007687L
    let k1 = (state ^^^ (inputs * -7723592293110705685L)) * -7046029254386353131L
    let h = k0 ^^^ k1
    (h ^^^ (h >>> 32)) &&& HashTableMask

let insertPipelineIndex (idxTable: int64) (vertex: int64) (pixel: int64) (state: int64) (inputs: int64) (slotPlusOne: int64) : unit =
    let mutable slot = pipeHash vertex pixel state inputs
    while read32 (idxTable + slot * 4L) <> 0L do
        slot <- (slot + 1L) &&& HashTableMask
    write32 (idxTable + slot * 4L) slotPlusOne

let rebuildPipelineIndex (e: int64) : unit =
    let idxTable = get e EPipelineIndex
    clearHashTable idxTable
    let table = get e EPipelines
    let mutable i = 0L
    while i < PipelineSlots do
        let entry = table + i * EntryStride
        if get entry 0L <> 0L then
            insertPipelineIndex idxTable (get entry EntryVertex) (get entry EntryPixel)
                (get entry EntryState) (get entry EntryInputs) (i + 1L)
        i <- i + 1L

/// A batch failed: the provider may or may not have what it created. Forget those objects;
/// their handles are never used again. Earlier batches succeeded, so keep theirs.
let forget (e: int64) : unit =
    let first = get e EFirst
    if first <> 0L then
        forgetField e EColor first
        forgetField e EColorView first
        forgetField e EDepth first
        forgetField e EDepthView first
        forgetField e EFixedVertex first
        forgetField e EFixedPixel first
        forgetField e ENullTexture first
        forgetField e ENullView first
        forgetField e ENullSampler first
        let mutable i = 0L
        while i < ShaderSlots do
            forgetField (get e EShaders + i * ShaderStride) 0L first
            i <- i + 1L
        i <- 0L
        while i < PipelineSlots do
            forgetField (get e EPipelines + i * EntryStride) 0L first
            i <- i + 1L
        let geometry = get e EGeometry
        i <- 0L
        while geometry <> 0L && i < Programs.GeometrySlots do
            forgetField (Programs.geometryAt geometry i) GeometryHandle first
            i <- i + 1L
        put e EShaderGen (get e EShaderGen + 1L)
        put e ELastPipeEntry 0L
        rebuildShaderIndex e
        rebuildPipelineIndex e

/// Give up the batch being encoded, which has no pending draws, for the reason `status`.
let abandon (e: int64) (status: int) : int =
    forget e
    start e
    status

let writeStreamHeader (e: int64) (at: int64) : unit =
    write32 at 0x53434752L // "RGCS"
    write32 (at + 4L) 1L // Version 1, no flags
    write32 (at + 8L) (get e ECommands)

/// Send the batch, which has no pending draws, and start another. `present` is a texture to
/// show, which requires waiting, or 0. `deferred` tells that the call that issued the contents has
/// already succeeded, so that a failure loses the device. It always does without `waits`.
let sendWith (e: int64) (present: int64) (waits: bool) (deferred: bool) : int =
    let frame = get e EFrame
    let used = get e EUsed
    let mutable finish = used
    if get e EFailed <> 0L || finish + 3L > FrameCapacity then abandon e OutOfVideoMemory
    else
        let header = frame + 4L
        write32 header EnvelopeMagic
        write32 (header + 4L) (used - StreamAt)
        write32 (header + 8L) 0L // No grants
        write32 (header + 12L) present
        writeStreamHeader e (frame + StreamAt)
        while (finish &&& 3L) <> 0L do
            ptrWrite8 (frame + finish) 0
            finish <- finish + 1L
        let bytes = frame + finish - header
        let result =
            if not waits then sendDraws header bytes
            elif deferred then sendFinalDraws header bytes
            else sendFrame header bytes
        if result < 0L then forget e
        start e
        if result < 0L then int result else Ok

/// Send the batch and wait for it.
let send (e: int64) (present: int64) : int = sendWith e present true false

/// Make room for `bytes` more, if necessary by sending what there is. Only between commands
/// that are outside an encoder, and without pending draws.
let ensureRoom (e: int64) (bytes: int64) : int =
    if get e EUsed + bytes <= FrameCapacity then Ok
    elif get e ECommands = 0L || CommandsAt + bytes > FrameCapacity then OutOfVideoMemory
    else send e 0L

// --- objects -------------------------------------------------------------------

/// Destroy the object in a field, if any.
let destroyField (e: int64) (opcode: int) (field: int64) : unit =
    let handle = get e field
    if handle <> 0L then
        handleCommand e opcode handle
        put e field 0L

/// Create a single-level texture and a view of all of it, stored in two fields: a 2D texture if
/// `layers` is 1, or a cube if it is 6.
let createLayers (e: int64) (field: int64) (viewField: int64) (width: int64) (height: int64) (layers: int64)
                 (format: int64) (usage: int64) : unit =
    let texture = newHandle e
    put e field texture
    handleCommand e 0x0005 texture // CreateTexture
    emit32 e width
    emit32 e height
    emit32 e layers
    emit32 e 1L
    emit8 e (if layers = 1L then 1L else 3L) // D2, Cube
    emit8 e format
    emit32 e usage
    emit32 e 0L
    let view = newHandle e
    put e viewField view
    handleCommand e 0x0008 view // CreateTextureView
    emit64 e texture
    emit8 e 0L // The texture's format
    emit32 e 0L
    emit32 e 1L
    emit32 e 0L
    emit32 e layers

/// Create a single-level 2D texture and a view of it, stored in two fields.
let createTexture (e: int64) (field: int64) (viewField: int64) (width: int64) (height: int64)
                  (format: int64) (usage: int64) : unit =
    createLayers e field viewField width height 1L format usage

/// Does the format in EDepthFormat have stencil?
let hasStencil (e: int64) : bool = read32 (e + EDepthFormat) = FormatD24S8

let emitColorAttachment (e: int64) (color: int64) (clearColor: int64) (fill: int64) : unit =
    emit64 e color
    emit8 e clearColor // Load = 0, Clear = 1
    emit8 e 0L // Store
    emit32 e (channel fill 16)
    emit32 e (channel fill 8)
    emit32 e (channel fill 0)
    emit32 e (channel fill 24)

/// `depth` is a view with the format in EDepthFormat, or 0 for a pass without depth. `stencil`
/// is the value to clear stencil to, or -1 to keep its contents. EPassSecond, if set, is attached
/// too, and loaded or cleared like `color`.
let beginPass (e: int64) (color: int64) (clearColor: int64) (fill: int64)
              (depth: int64) (clearDepth: int64) (z: int64) (stencil: int64) : unit =
    let second = get e EPassSecond
    command e 0x0101 // BeginEncoder
    command e 0x0103 // BeginRenderPass
    emit32 e (if second = 0L then 1L else 2L)
    emitColorAttachment e color clearColor fill
    if second <> 0L then emitColorAttachment e second clearColor fill
    if depth = 0L then emit8 e 0L
    else
        emit8 e 1L
        emit64 e depth
        emit8 e clearDepth
        emit8 e 0L // Store
        emit32 e z
        if hasStencil e then
            emit8 e (flag (stencil >= 0L))
            emit8 e 0L // Store
            emit32 e (most 0L stencil)
        else
            emit8 e 0L // No stencil: load
            emit8 e 1L // and discard
            emit32 e 0L
    emit32 e 0L

/// End the pass and submit it.
let endPass (e: int64) : unit =
    let commands = newHandle e
    command e 0x0105 // EndRenderPass
    handleCommand e 0x0102 commands // Finish
    command e 0x0301 // Submit
    emit32 e 1L
    emit64 e commands

// --- pending draws -------------------------------------------------------------

/// Write the geometry buffers that the batch creates. Grants have to be used in the order of their
/// memory: that of the shared buffer, if there is one, then the geometry from the last to the first.
let writeGeometry (e: int64) : unit =
    let mutable grant = flag (get e BBuffer <> 0L)
    let mutable i = get e BColdCount
    while i > 0L do
        i <- i - 1L
        handleCommand e 0x0003 (get e (BColdHandles + i * 8L)) // WriteBuffer
        emit64 e 0L
        emit32 e grant
        grant <- grant + 1L

/// Close the gap between the `size` bytes of the shared buffer and the `cold` bytes of new geometry at
/// the end of the grant by moving the smaller part. Returns the address of the first grant.
let joinGrants (e: int64) (size: int64) (cold: int64) : int64 =
    let grant = get e EGrant
    let gap = GrantCapacity - size - cold
    if cold = 0L then grant
    elif size <= cold then
        move (grant + gap) grant size
        grant + gap
    else
        move (grant + size) (grant + size + gap) cold
        grant

/// Join the two streams of a batch right before its grants and send them. The provider reads
/// the envelope as words, so the label of the pass, otherwise empty, makes up for the odd sizes of
/// commands. `waits` and `present` are as in flushWith.
let sendBatch (e: int64) (pass: int64) (passBytes: int64) (waits: bool) (present: int64) : int64 =
    let size = get e BBytes
    let shared = flag (get e BBuffer <> 0L)
    if shared <> 0L then
        ptrWrite64 (get e BSizeAt) size
        // CopyDst ||| Vertex ||| Index ||| Uniform (always 30L so VirtioHost reuses the kept buffer)
        write32 (get e BSizeAt + 8L) 30L
    let cold = get e BColdBytes
    let coldCount = get e BColdCount
    let firstGrant = joinGrants e size cold
    let frame = get e EFrame + StreamAt
    let frameBytes = get e EUsed - StreamAt
    let head = get e BPassHead
    let label = (0L - (frameBytes + passBytes)) &&& 3L
    let commands = frameBytes + passBytes + label
    let stream = firstGrant - commands
    writeStreamHeader e frame
    move stream frame frameBytes
    let passAt = stream + frameBytes
    move passAt pass head
    write32 (passAt + head - 4L) label
    let mutable i = 0L
    while i < label do
        ptrWrite8 (passAt + head + i) 0x2D // "-"
        i <- i + 1L
    move (passAt + head + label) (pass + head) (passBytes - head)
    let grants = shared + coldCount
    let headerBytes = 16L + grants * 4L
    let envelope = stream - headerBytes
    write32 envelope EnvelopeMagic
    write32 (envelope + 4L) commands
    write32 (envelope + 8L) grants
    write32 (envelope + 12L) present
    if shared <> 0L then write32 (envelope + 16L) size
    // In the order of writeGeometry
    i <- 0L
    while i < coldCount do
        write32 (stream - (i + 1L) * 4L) (get e (BColdSizes + i * 8L))
        i <- i + 1L
    let bytes = headerBytes + commands + size + cold
    if waits then sendFinalDraws envelope bytes else sendDraws envelope bytes

/// Send the pending draws, if any, and start another batch. This allocates the handle of the
/// command buffer, so callers must not hold new handles that they have yet to send. It uses no
/// state of the current operation, since textures.c may call it in the middle of one. `waits`
/// tells whether to wait for these draws and all before them. `present` is a texture to show after
/// them, which requires waiting, or 0.
let flushWith (e: int64) (waits: bool) (present: int64) : int =
    if get e BOpen = 0L then Ok
    else
        if present <> 0L then profReason 11L |> ignore
        profFlushed (get e BDraws) (get e BBytes) (get e BColdBytes) (get e BSlots) (get e BViewCount) |> ignore
        profTick 0L |> ignore
        put e BOpen 0L
        writeGeometry e
        swapStreams e
        endPass e
        let mutable i = 0L
        while i < get e BGroupCount do
            handleCommand e 0x0011 (get e (BGroups + i * 8L)) // DestroyBindGroup
            i <- i + 1L
        if get e BBuffer <> 0L then handleCommand e 0x0002 (get e BBuffer) // DestroyBuffer
        let pass = get e EFrame
        let passBytes = get e EUsed
        swapStreams e
        if get e EFailed <> 0L then abandon e OutOfVideoMemory
        else
            let result = sendBatch e pass passBytes waits present
            profTick 5L |> ignore
            if result < 0L then abandon e (int result)
            else
                start e
                Ok

/// Send the pending draws, if any, without waiting for them. A pending clear stays: what the frame
/// creates for a draw may go before it, and the draw may still take it over.
let flushBatch (e: int64) : int = flushWith e false 0L

/// Begin a pass that does the pending clear, which then is no longer pending. EPassSecond and
/// EDepthFormat must be those of the clear. `depth` is CDepth, or if that is 0, any view to load.
let beginClear (e: int64) (depth: int64) : unit =
    let flags = get e CFlags
    put e CFlags 0L
    beginPass e (get e CColor) (flags &&& 1L) (get e CFill)
        depth (flag ((flags &&& 2L) <> 0L)) (get e CZ) (get e CStencil)

/// Send the pending clear, if any, as a batch of its own. Like flushWith, whose parameters it has,
/// this allocates a handle and leaves the state of the current operation alone. It drops what the
/// frame holds, so call it before encoding anything.
let flushClear (e: int64) (waits: bool) (present: int64) : int =
    if get e CFlags = 0L then Ok
    else
        profReason 9L |> ignore
        profFlushed 0L 0L 0L 0L 0L |> ignore
        let second = get e EPassSecond
        let format = read32 (e + EDepthFormat)
        start e
        put e EPassSecond (get e CSecond)
        write32 (e + EDepthFormat) (get e CDepthFormat)
        beginClear e (get e CDepth)
        endPass e
        put e EPassSecond second
        write32 (e + EDepthFormat) format
        sendWith e present waits true

/// Send whatever is pending: a clear, draws or nothing, but never both. As in flushClear, nothing
/// else may be encoded yet.
let flushAll (e: int64) (waits: bool) (present: int64) : int =
    if get e CFlags <> 0L then flushClear e waits present else flushWith e waits present

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreFlush")>]
let engineFlush (e: int64) : int = flushAll e false 0L

/// Send the pending draws or clear, if any, and wait for them. If there are none, this waits for
/// nothing.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreDrain")>]
let engineDrain (e: int64) : int = flushAll e true 0L

/// Create the texture and sampler that stand in for unbound ones.
let prepareNull (e: int64) : unit =
    if get e ENullView = 0L then
        // BGRA8Unorm; TextureBinding ||| RenderAttachment
        createTexture e ENullTexture ENullView 1L 1L 2L 20L
        beginPass e (get e ENullView) 1L 0xFF000000L 0L 0L One32 (-1L)
        endPass e
    if get e ENullSampler = 0L then
        let sampler = newHandle e
        put e ENullSampler sampler
        handleCommand e 0x000A sampler // CreateSampler
        emit32 e 0L // Clamp u, v, w; nearest magnification
        emit8 e 0L // Nearest minification
        emit8 e 0L // Nearest mip
        emit32 e One32 // Anisotropy
        emit8 e 0L // No comparison

// --- shaders -------------------------------------------------------------------

/// A vec4<f32> type in RGIR
let emitVec4 (e: int64) : unit =
    emit8 e 1L
    emit8 e 0L
    emit8 e 4L

/// Input or output declaration named "color"
let emitColorSlot (e: int64) (index: int64) : unit =
    emit32 e index
    emitVec4 e
    emit32 e 5L
    emit32 e 0x6F6C6F63L
    emit8 e 0x72L

let emitLoadInput (e: int64) (value: int64) (index: int64) : unit =
    emit8 e 10L
    emit32 e value
    emitVec4 e
    emit32 e index

/// The passthrough shaders of generate.fsx, as canonical RGIR (Gpu.IrBinary). The vertices
/// have +Y up and the device has row zero at the top, so the vertex shader negates y.
let createFixedShader (e: int64) (field: int64) (vertex: bool) : unit =
    if get e field = 0L then
        let shader = newHandle e
        put e field shader
        handleCommand e 0x000C shader // CreateShaderModule
        let lengthAt = get e EUsed
        emit32 e 0L
        emit32 e 0x52494752L // "RGIR"
        emit32 e 1L // Version 1, no flags
        emitMain e
        emit8 e (if vertex then 0L else 1L) // Stage
        if vertex then
            emit32 e 2L
            emit32 e 0L
            emitVec4 e
            emit32 e 8L
            emit32 e 0x69736F70L // "position"
            emit32 e 0x6E6F6974L
            emitColorSlot e 1L
        else
            emit32 e 1L
            emitColorSlot e 0L
        emit32 e 1L // Outputs
        emitColorSlot e 0L
        emit32 e 0L // Uniforms
        emit32 e 0L // Buffers
        emit32 e 0L // Textures
        emit32 e (if vertex then 4L else 1L) // NextId
        emit32 e 0L // SharedBytes
        if vertex then
            emit32 e 7L
            emitLoadInput e 0L 0L
            emitLoadInput e 1L 1L
            emit8 e 0L // %2 = Const (1, -1, 1, 1)
            emit32 e 2L
            emitVec4 e
            emit8 e 4L
            emit32 e 4L
            let mutable i = 0L
            while i < 4L do
                emit8 e 0L
                emit32 e (if i = 1L then 0xBF800000L else One32)
                i <- i + 1L
            emit8 e 1L // %3 = Bin Mul %0 %2
            emit32 e 3L
            emitVec4 e
            emit8 e 2L
            emit32 e 0L
            emit32 e 2L
            emit8 e 13L // StoreBuiltin Position %3
            emit8 e 16L
            emit32 e 3L
        else
            emit32 e 3L
            emitLoadInput e 0L 0L
        emit8 e 12L // StoreOutput 0
        emit32 e 0L
        emit32 e (if vertex then 1L else 0L)
        emit8 e 36L // Return
        if get e EFailed = 0L then
            write32 (get e EFrame + lengthAt) (get e EUsed - lengthAt - 4L)
        emit32 e 0L // Label

let hashWords (data: int64) (bytes: int64) (seed: int64) (prime: int64) : int64 =
    let mutable h = seed ^^^ bytes
    let mutable i = 0L
    while i < bytes do
        let mixed = (h ^^^ read32 (data + i)) * prime
        h <- mixed ^^^ (mixed >>> 32)
        i <- i + 4L
    h

/// Is this a complete shader for the stage whose version token starts with `kind`, and does the command
/// that creates it fit an empty frame with `prefix` bytes before the tokens?
let validTokens (data: int64) (bytes: int64) (kind: int64) (prefix: int64) : bool =
    data <> 0L && bytes >= 8L && (bytes &&& 3L) = 0L &&
    bytes <= FrameCapacity - CommandsAt - ShaderOverhead - prefix &&
    (read32 data >>> 16) = kind && read32 (data + bytes - 4L) = 0xFFFFL

/// The alpha test of draws: D3DCMPFUNC, then the 8 bits of the reference value from bit 4. 0 means it is
/// off, since no D3DCMPFUNC is 0. programFogKey adds a fog selector in bits 12 to 14.
let alphaKey (d: int64) : int64 =
    if get d AlphaTest = 0L then 0L
    else read32 (d + InertStates + 100L) ||| ((read32 (d + InertStates + 96L) &&& 255L) <<< 4) // ALPHAFUNC, ALPHAREF

/// The fog selector of an alpha key: 0 without fog from the worker, or 1 to 6 for FOG0 to FOG5
let fogSelector (alpha: int64) : int64 = alpha >>> 12

/// FOG3, the first of the three selectors for table fog: LINEAR, then EXP and EXP2. Vertex fog has the same
/// ones: the worker interpolates the depth of either, and then computes the factor.
[<Literal>]
let SelectTable = 4L

/// The alpha key of the vertex shader of every draw with these, whatever the mode: ALWAYS and FOG3. It
/// lets the worker pass on the fog depth.
[<Literal>]
let TableVertexKey = 0x4008L

/// The alpha key of the vertex shader that goes with a pixel shader's
let vertexKey (alpha: int64) : int64 = if fogSelector alpha >= SelectTable then TableVertexKey else 0L

/// Bytes that an alpha key puts before the tokens
let prefixBytes (alpha: int64) : int64 =
    if alpha = 0L then 0L elif fogSelector alpha = 0L then AlphaPrefixBytes else FogPrefixBytes

/// The provider's module for these tokens, or 0 with EStatus set. A new one is created in the
/// batch being encoded, after sending pending draws. `alpha` is the alphaKey to
/// compile into a pixel shader, or the vertexKey for a vertex shader. `keep` is a module that the draw also
/// needs. Uses O(1) generation-checked pointer cache (0 bytecode hashes on steady-state hit),
/// falling back to a single-pass dual-hash + 256-slot O(1) open-addressed table.
let prepareShader (e: int64) (data: int64) (bytes: int64) (alpha: int64) (keep: int64) : int64 =
    let inEngine = data >= e && data < e + 11760L
    let gen = get e EShaderGen + programShaderGen ()
    let fastSlot = (((data >>> 4) ^^^ (alpha * 17L) ^^^ (bytes >>> 2)) &&& ShaderFastMask)
    let fast = get e EShaderFast + fastSlot * ShaderFastStride
    if not inEngine && get fast 0L = data && get fast 8L = bytes && get fast 16L = alpha && get fast 24L = gen && get fast 32L <> 0L then
        get fast 32L
    else
        let size = bytes ||| (alpha <<< 32)
        // Single-pass dual 64-bit hash (2x fewer loads than two separate passes)
        let mutable a = 0x4BF29CE484222325L ^^^ bytes
        let mutable b = 0x1656667B19E3779FL ^^^ bytes
        let mutable off = 0L
        while off < bytes do
            let w = read32 (data + off)
            let ma = (a ^^^ w) * 0x00000100000001B3L
            a <- ma ^^^ (ma >>> 32)
            let mb = (b ^^^ w) * 0x1E3779B185EBCA87L
            b <- mb ^^^ (mb >>> 32)
            off <- off + 4L
        let table = get e EShaders
        let idxTable = get e EShaderIndex
        let mutable found = 0L
        let mutable probe = (a ^^^ (a >>> 32)) &&& HashTableMask
        let mutable doneProbe = false
        while not doneProbe do
            let idxPlusOne = read32 (idxTable + probe * 4L)
            if idxPlusOne = 0L then doneProbe <- true
            else
                let entry = table + (idxPlusOne - 1L) * ShaderStride
                if get entry ShaderBytes = size && get entry ShaderHashA = a && get entry ShaderHashB = b then
                    found <- get entry 0L
                    doneProbe <- true
                else
                    probe <- (probe + 1L) &&& HashTableMask
        if found <> 0L then
            if not inEngine then
                put fast 0L data
                put fast 8L bytes
                put fast 16L alpha
                put fast 24L gen
                put fast 32L found
            found
        else
            let payload = prefixBytes alpha + bytes
            profReason 8L |> ignore
            let flushed = flushBatch e
            let room = if flushed < 0 then flushed else ensureRoom e (payload + ShaderOverhead)
            if room < 0 then
                put e EStatus (int64 room)
                0L
            else
                let next = get e ENextShader
                let slot =
                    if keep <> 0L && get (table + next * ShaderStride) 0L = keep then (next + 1L) &&& (ShaderSlots - 1L)
                    else next
                put e ENextShader ((slot + 1L) &&& (ShaderSlots - 1L))
                let entry = table + slot * ShaderStride
                // Pipelines keep the modules they use alive.
                let old = get entry 0L
                if old <> 0L then handleCommand e 0x000D old // DestroyShaderModule
                let shader = newHandle e
                handleCommand e 0x000C shader // CreateShaderModule
                emit32 e payload
                if alpha <> 0L then
                    emit32 e AlphaMagic
                    emit32 e (alpha &&& 15L)
                    emit32 e ((alpha >>> 4) &&& 255L)
                    let fog = fogSelector alpha
                    if fog <> 0L then emit32 e (FogMagic + ((fog - 1L) <<< 24))
                let target = reserve e bytes
                if target <> 0L then move target data bytes
                emit32 e 0L
                put entry 0L shader
                put entry ShaderBytes size
                put entry ShaderHashA a
                put entry ShaderHashB b
                if old <> 0L then
                    put e EShaderGen (get e EShaderGen + 1L)
                    rebuildShaderIndex e
                else
                    insertShaderIndex idxTable a (slot + 1L)
                let newGen = get e EShaderGen + programShaderGen ()
                if not inEngine then
                    put fast 0L data
                    put fast 8L bytes
                    put fast 16L alpha
                    put fast 24L newGen
                    put fast 32L shader
                shader

// --- pipelines -----------------------------------------------------------------

// State key: cull tag 2 bits, D3DCMPFUNC 4 (0 = no depth state), depth write 1, color mask 4,
// blending 1, source factor tag 4, destination factor tag 4, operation tag 3, D24S8 depth 1,
// A16B16G16R16F target 1, two color targets 1, PInstanceMask 16. preparePrograms adds the last four,
// D24S8 only with depth state. Two targets have the same format, blending and color mask.
//
// Inputs key: vertex locations 16 bits, samplers 20, vertex constants 1, pixel constants 1,
// number of vertex constant registers 9, of pixel constant registers 8. Draws that share a batch
// have the same key, so the sizes of their constants are the same.
// Locations ascend and are all float4, so their set and the instance mask determine the vertex layouts.

/// Depth state in a state key for draws without a depth test while depth is bound: ALWAYS,
/// without writes. The host driver takes a different path for triangle pairs without a depth
/// attachment. An enabled test never has this key: renderPacket treats that state as disabled.
[<Literal>]
let RetainDepth = 32L // D3DCMP_ALWAYS <<< 2

let bit (value: int64) (index: int64) : int64 = (value >>> int index) &&& 1L

let countBits (value: int64) : int64 =
    let mutable rest = value
    let mutable count = 0L
    while rest <> 0L do
        rest <- rest &&& (rest - 1L)
        count <- count + 1L
    count

let samplersOf (inputs: int64) : int64 = (inputs >>> 16) &&& SamplerBits
let bindingCount (inputs: int64) : int64 = 2L * countBits (samplersOf inputs) + bit inputs 36L + bit inputs 37L

/// Sizes of the constants in bytes, or 0 without any
let vertexConstantSize (inputs: int64) : int64 = ((inputs >>> 38) &&& 0x1FFL) * RegisterBytes
let pixelConstantSize (inputs: int64) : int64 = ((inputs >>> 47) &&& 0xFFL) * RegisterBytes

// Bindings of a sampler slot, as Gpu.D3D9Reader assigns them: textures from 8, and from 24 for the
// vertex shader; samplers from 136, and from 154. The constants have 152 and 153 in between.
let textureBinding (slot: int64) : int64 = 8L + slot
let samplerBinding (slot: int64) : int64 = if slot < PixelSamplers then 136L + slot else 154L + slot - PixelSamplers

/// Wire tag of a D3DBLEND. The default target is X8R8G8B8: its alpha reads as one.
let factorTag (factor: int64) (opaque: bool) : int64 =
    if factor = 7L then (if opaque then 1L else 8L)
    elif factor = 8L then (if opaque then 0L else 9L)
    elif factor >= 9L then factor - 3L
    else factor - 1L

/// Key for the render states in d3d9.c.
let stateKey (d: int64) (depth: bool) (opaque: bool) : int64 =
    // D3DCULL_NONE, CW, CCW are None, Back, Front, as in generate.fsx: front is CCW.
    let cull = get d Cull
    let cullTag = if cull = 2L then 2L elif cull = 3L then 1L else 0L
    let depthBits = if depth then (get d ZFunc <<< 2) ||| (get d ZWrite <<< 6) else 0L
    let blend =
        if get d BlendEnable = 0L then 0L
        else
            1L ||| (factorTag (get d SrcBlend) opaque <<< 1) ||| (factorTag (get d DestBlend) opaque <<< 5) |||
            ((get d BlendOp - 1L) <<< 9)
    cullTag ||| depthBits ||| ((get d ColorWrite &&& 15L) <<< 7) ||| (blend <<< 11)

let emitLayoutEntry (e: int64) (binding: int64) (stage: int64) (kind: int64) : unit =
    emit32 e binding
    emit32 e stage
    emit8 e kind

/// CreateBindGroupLayout for an inputs key. createGroup uses the same order.
let createLayout (e: int64) (inputs: int64) : int64 =
    let layout = newHandle e
    handleCommand e 0x000E layout
    emit32 e (bindingCount inputs)
    let samplers = samplersOf inputs
    let mutable i = 0L
    while i < SamplerSlots do
        if bit samplers i <> 0L then
            let stage = if i < PixelSamplers then 2L else 1L // Fragment, Vertex
            emitLayoutEntry e (textureBinding i) stage 3L // SampledTexture
            emitLayoutEntry e (samplerBinding i) stage 2L // Sampler
        i <- i + 1L
    if bit inputs 36L <> 0L then emitLayoutEntry e 152L 1L 0L // Vertex, UniformBuffer
    if bit inputs 37L <> 0L then emitLayoutEntry e 153L 2L 0L // Fragment, UniformBuffer
    emit32 e 0L
    layout

let emitBlend (e: int64) (state: int64) : unit =
    emit8 e ((state >>> 12) &&& 15L)
    emit8 e ((state >>> 16) &&& 15L)
    emit8 e ((state >>> 20) &&& 7L)

let emitColorTarget (e: int64) (state: int64) : unit =
    emit8 e (if bit state 24L <> 0L then 6L else 2L) // RGBA16Float, BGRA8Unorm
    if bit state 11L = 0L then emit8 e 0L
    else
        emit8 e 1L
        emitBlend e state // Color
        emitBlend e state // Alpha
    emit32 e ((state >>> 7) &&& 15L)

/// One vertex buffer of a pipeline, with a float4 for each location. `step` is 0 to advance per
/// vertex, 1 per instance.
let emitVertexLayout (e: int64) (locations: int64) (step: int64) : unit =
    let count = countBits locations
    emit64 e (count * RegisterBytes)
    emit8 e step
    emit32 e count
    let mutable offset = 0L
    let mutable i = 0L
    while i < 16L do
        if bit locations i <> 0L then
            emit8 e 3L // Float32x4
            emit64 e offset
            emit32 e i
            offset <- offset + RegisterBytes
        i <- i + 1L

let createPipeline (e: int64) (layout: int64) (vertex: int64) (pixel: int64) (state: int64) (inputs: int64) : int64 =
    let pipeline = newHandle e
    let instanced = (state >>> 26) &&& 0xFFFFL // A subset of the locations
    handleCommand e 0x0012 pipeline // CreateRenderPipeline
    if layout = 0L then emit32 e 0L
    else
        emit32 e 1L
        emit64 e layout
    emit64 e vertex
    emitMain e
    emit32 e (1L + flag (instanced <> 0L)) // Vertex buffers
    emitVertexLayout e ((inputs &&& 0xFFFFL) ^^^ instanced) 0L
    if instanced <> 0L then emitVertexLayout e instanced 1L
    emit8 e 1L
    emit64 e pixel
    emitMain e
    emit32 e (1L + bit state 25L) // Color targets
    emitColorTarget e state
    if bit state 25L <> 0L then emitColorTarget e state
    emit8 e 3L // TriangleList
    emit8 e 0L // Front is CCW
    emit8 e (state &&& 3L)
    let compare = (state >>> 2) &&& 15L
    if compare = 0L then emit8 e 0L
    else
        emit8 e 1L
        emit8 e (10L + bit state 23L) // Depth32Float, Depth24PlusStencil8
        emit8 e (bit state 6L)
        emit8 e (compare - 1L)
    emit32 e 0L
    pipeline

/// Set EPipeline and ELayout, which is 0 if nothing is bound. Uses O(1) MRU +
/// DirectGpuContext (Rbt.Gpu.rbo) cache + 256-slot open-addressed hash table.
let preparePipeline (e: int64) (vertex: int64) (pixel: int64) (state: int64) (inputs: int64) : int =
    let lastEntry = get e ELastPipeEntry
    if lastEntry <> 0L && get e ELastPipeVertex = vertex && get e ELastPipePixel = pixel &&
       get e ELastPipeState = state && get e ELastPipeInputs = inputs && get lastEntry 0L <> 0L then
        put e EPipeline (get lastEntry 0L)
        put e ELayout (get lastEntry EntryLayout)
        Ok
    else
        let table = get e EPipelines
        let mutable found = 0L
        // O(1) lookup in shared-.text Rbt.Gpu.rbo DirectGpuContext pipeline cache when active
        let directSlot = directCacheLookup vertex pixel state inputs
        if directSlot > 0L && directSlot <= PipelineSlots then
            let cand = table + (directSlot - 1L) * EntryStride
            if get cand 0L <> 0L && get cand EntryVertex = vertex && get cand EntryPixel = pixel &&
               get cand EntryState = state && get cand EntryInputs = inputs then
                found <- cand
        let idxTable = get e EPipelineIndex
        if found = 0L then
            let mutable probe = pipeHash vertex pixel state inputs
            let mutable doneProbe = false
            while not doneProbe do
                let idxPlusOne = read32 (idxTable + probe * 4L)
                if idxPlusOne = 0L then doneProbe <- true
                else
                    let entry = table + (idxPlusOne - 1L) * EntryStride
                    if get entry 0L <> 0L && get entry EntryVertex = vertex && get entry EntryPixel = pixel &&
                       get entry EntryState = state && get entry EntryInputs = inputs then
                        found <- entry
                        doneProbe <- true
                    else
                        probe <- (probe + 1L) &&& HashTableMask
        let flushed = if found = 0L then (profReason 8L |> ignore; flushBatch e) else Ok
        let room = if found = 0L && flushed >= 0 then ensureRoom e DrawCommandRoom else flushed
        if room < 0 then room
        else
            if found = 0L then
                let slot = get e ENextPipeline
                put e ENextPipeline ((slot + 1L) &&& (PipelineSlots - 1L))
                found <- table + slot * EntryStride
                let old = get found 0L
                if old <> 0L then
                    put e ELastPipeEntry 0L
                    handleCommand e 0x0013 old // DestroyRenderPipeline
                    if get found EntryLayout <> 0L then
                        handleCommand e 0x000F (get found EntryLayout) // DestroyBindGroupLayout
                let layout = if bindingCount inputs = 0L then 0L else createLayout e inputs
                let pipeline = createPipeline e layout vertex pixel state inputs
                put found 0L pipeline
                put found EntryLayout layout
                put found EntryVertex vertex
                put found EntryPixel pixel
                put found EntryState state
                put found EntryInputs inputs
                if old <> 0L then rebuildPipelineIndex e
                else insertPipelineIndex idxTable vertex pixel state inputs (slot + 1L)
                directCacheInsert vertex pixel state inputs (slot + 1L)
            put e ELastPipeVertex vertex
            put e ELastPipePixel pixel
            put e ELastPipeState state
            put e ELastPipeInputs inputs
            put e ELastPipeEntry found
            put e EPipeline (get found 0L)
            put e ELayout (get found EntryLayout)
            Ok

// --- targets -------------------------------------------------------------------

/// Set the ETarget fields from TexTargets, EDepthFormat and EColorFormat. Call it before the
/// operation allocates any handles. Passes then have one color target until EPassSecond is set.
let resolveTargets (e: int64) : int =
    put e EPassSecond 0L
    let targets = getTargets (e + ETargetColor) (e + ETargetDepth) (e + EExtent) (e + EExtent + 4L)
    let secondResult = if targets < 0L then targets else getSecondTarget (e + ETargetSecond)
    let depthResult = if secondResult < 0L then secondResult else getDepthFormat (e + EDepthFormat)
    let result = if depthResult < 0L then depthResult else getColorFormat (e + EColorFormat)
    if result < 0L then int result
    else
        put e EDepthMismatch 0L
        let second = get e ETargetSecond
        if second = -1L then put e ETargetSecond 0L
        elif second = 0L then put e ETargetSecond (get e EColorView)
        if get e ETargetColor = 0L then
            put e ETargetColor (get e EColorView)
            put e ETargetWidth (get e EWidth)
            put e ETargetHeight (get e EHeight)
        else
            put e ETargetWidth (read32 (e + EExtent))
            put e ETargetHeight (read32 (e + EExtent + 4L))
        let depth = get e ETargetDepth
        if depth = -1L then put e ETargetDepth 0L
        elif depth = 0L && get e EDepthView <> 0L then
            // The provider requires attachments of equal size.
            if get e ETargetWidth = get e EWidth && get e ETargetHeight = get e EHeight then
                put e ETargetDepth (get e EDepthView)
            else put e EDepthMismatch 1L
        if get e ETargetColor = 0L || get e ETargetWidth = 0L || get e ETargetHeight = 0L then InvalidCall
        else Ok

/// Set the viewport from d3d9.c, moved by `shift` (f32 bits: 0 or a half) in x and y.
let setView (e: int64) (d: int64) (shift: int64) (near: int64) (far: int64) : unit =
    let offset = toDouble shift
    write32 (e + EView) (toSingle (float (get d ViewX) + offset))
    write32 (e + EView + 4L) (toSingle (float (get d ViewY) + offset))
    write32 (e + EView + 8L) (toSingle (float (get d ViewW)))
    write32 (e + EView + 12L) (toSingle (float (get d ViewH)))
    write32 (e + EView + 16L) near
    write32 (e + EView + 20L) far

let viewInTarget (e: int64) (d: int64) : bool =
    get d ViewX >= 0L && get d ViewY >= 0L && get d ViewW > 0L && get d ViewH > 0L &&
    get d ViewX + get d ViewW <= get e ETargetWidth && get d ViewY + get d ViewH <= get e ETargetHeight

/// Set EClip to the part of the scissor rectangle inside a target of this size, if the scissor
/// test is on. False if there is no such part, so that nothing can be drawn or cleared.
let prepareClip (e: int64) (width: int64) (height: int64) : bool =
    write32 (e + EClip + 8L) 0L
    if getScissor (e + EScissor) = 0L then true
    else
        let left = most 0L (signed32 (read32 (e + EScissor)))
        let top = most 0L (signed32 (read32 (e + EScissor + 4L)))
        let right = least width (signed32 (read32 (e + EScissor + 8L)))
        let bottom = least height (signed32 (read32 (e + EScissor + 12L)))
        if left < right && top < bottom then
            write32 (e + EClip) left
            write32 (e + EClip + 4L) top
            write32 (e + EClip + 8L) (right - left)
            write32 (e + EClip + 12L) (bottom - top)
            true
        else false

/// Do the viewport and EClip leave all of a target of this size to a clear?
let coversTarget (e: int64) (d: int64) (width: int64) (height: int64) : bool =
    let clipWidth = read32 (e + EClip + 8L)
    get d ViewX = 0L && get d ViewY = 0L && get d ViewW = width && get d ViewH = height &&
    (clipWidth = 0L || (clipWidth = width && read32 (e + EClip + 12L) = height))

// --- draws ---------------------------------------------------------------------

let emitBufferEntry (e: int64) (binding: int64) (buffer: int64) (offset: int64) (size: int64) : unit =
    emit32 e binding
    emit8 e 0L
    emit64 e buffer
    emit64 e offset
    emit64 e size

/// Bind the current textures and samplers, and the last uniforms.
let createGroup (e: int64) (inputs: int64) : int64 =
    let buffer = get e BBuffer
    let group = newHandle e
    handleCommand e 0x0010 group // CreateBindGroup
    emit64 e (get e ELayout)
    emit32 e (bindingCount inputs)
    let samplers = samplersOf inputs
    let mutable i = 0L
    while i < SamplerSlots do
        if bit samplers i <> 0L then
            emit32 e (textureBinding i)
            emit8 e 2L // TextureViewBinding
            emit64 e (get e (EViews + i * 8L))
            emit32 e (samplerBinding i)
            emit8 e 1L // SamplerBinding
            emit64 e (get e (ESamplers + i * 8L))
        i <- i + 1L
    let vertexSize = vertexConstantSize inputs
    if vertexSize <> 0L then emitBufferEntry e 152L buffer (get e BVertexAt) vertexSize
    let pixelSize = pixelConstantSize inputs
    if pixelSize <> 0L then emitBufferEntry e 153L buffer (get e BPixelAt) pixelSize
    emit32 e 0L
    group

/// Are these regions equal? The size is a multiple of 8.
let sameBytes (a: int64) (b: int64) (size: int64) : bool =
    let mutable i = 0L
    while i < size && ptrRead64 (a + i) = ptrRead64 (b + i) do
        i <- i + 8L
    i >= size

/// Indices, or vertices without them, that a packet draws
let cornerCount (p: int64) : int64 =
    let indices = get p PIndexCount
    if indices <> 0L then indices else get p PVertexCount

/// Bytes of one vertex of a valid packet, without what advances per instance
let vertexStride (p: int64) (inputs: int64) : int64 =
    countBits ((inputs &&& 0xFFFFL) ^^^ get p PInstanceMask) * RegisterBytes

/// Bytes of one instance record, or 0 if nothing advances per instance
let instanceStride (p: int64) : int64 = countBits (get p PInstanceMask) * RegisterBytes

/// Bytes at PVertices: the vertices, then the instance records
let streamBytes (p: int64) : int64 = get p PVertexBytes + get p PInstanceCount * instanceStride p

/// Does the current draw have the textures, samplers and number of attachments of the last one,
/// pending or not? Then BLimit applies to it. A view belongs to one level of one texture, and
/// handles are never reused, so equal views need equal storage. `resources` is as in BResources.
let sameResources (e: int64) (resources: int64) : bool =
    let mutable same = get e BResources = resources
    let mutable i = 0L
    while same && i < SamplerSlots do
        if bit resources i <> 0L &&
           (get e (BViews + i * 8L) <> get e (EViews + i * 8L) ||
            get e (BSamplers + i * 8L) <> get e (ESamplers + i * 8L)) then same <- false
        i <- i + 1L
    same

/// Do the pending draws have the same render targets as the current one? Pipelines,
/// layouts, views and samplers may switch inside one open render pass.
let batchMatches (e: int64) (depth: int64) (resources: int64) : bool =
    let _ = resources
    get e BColor = get e ETargetColor &&
    get e BSecond = get e EPassSecond && get e BDepth = depth

/// Can a pass for the current draw do the pending clear? It must attach exactly the cleared color
/// targets, and any cleared depth target. If the clear left depth alone, the pass may add it. The
/// scissor and write masks do not matter: they affect only draws.
let clearMatches (e: int64) (depth: int64) : bool =
    get e CColor = get e ETargetColor && get e CSecond = get e EPassSecond &&
    (get e CDepth = 0L || (get e CDepth = depth && get e CDepthFormat = read32 (e + EDepthFormat)))

let alignUp (value: int64) (alignment: int64) : int64 = (value + alignment - 1L) &&& (0L - alignment)

/// What BBytes becomes when appendDraw adds this much after `used` bytes, if all constants are new.
/// Constants that are not only make it smaller. `vertexBytes` includes any instance records.
let projectBytes (used: int64) (inputs: int64) (vertexBytes: int64) (indexBytes: int64) : int64 =
    let vertexSize = vertexConstantSize inputs
    let vertexEnd = if vertexSize = 0L then used else alignUp used UniformAlignment + vertexSize
    let pixelSize = pixelConstantSize inputs
    let pixelEnd = if pixelSize = 0L then vertexEnd else alignUp vertexEnd UniformAlignment + pixelSize
    alignUp pixelEnd 16L + vertexBytes + indexBytes

/// Is there room for this packet after the pending draws? It would put `geometryBytes` of vertices
/// and indices in the shared buffer and `coldBytes` in a new one. `headroom` is what BHeadroom would
/// be with it.
let batchFits (e: int64) (p: int64) (inputs: int64) (geometryBytes: int64) (coldBytes: int64) (headroom: int64) : bool =
    // Cap multi-draw batches at 896 KiB payload and <= 32 cold leases so page-aligned
    // VirtioHost vqAllocPages backing stays <= 256 pages (1 MiB contiguous).
    let batchCap = 917504L
    let room = least (batchCap - get e BColdBytes - coldBytes) headroom
    (coldBytes = 0L || get e BColdCount < 128L) &&
    get e BDraws < MaxBatchDraws &&
    get e BWork + cornerCount p * get p PInstanceCount <= MaxBatchWork &&
    projectBytes (get e BBytes) inputs geometryBytes 0L <= room &&
    get e EUsed + GroupCommandRoom <= FrameCapacity

/// Let the pending draws continue with the current views and samplers, whose drawBudget is
/// `budget`. The caller has checked that `headroom` and `slots`, the new totals, are within the
/// limits. The next draw binds a new group, even if its constants are the last ones.
let switchResources (e: int64) (budget: int64) (headroom: int64) (slots: int64) : unit =
    move (e + BViews) (e + EViews) (SamplerSlots * 16L) // And the samplers
    put e BLimit budget
    put e BHeadroom headroom
    put e BSlots slots
    put e BGroup 0L

/// Slots that a batch starts with: attachments, the shared buffer and all samplers.
let firstSlots (resources: int64) : int64 =
    (resources >>> int SamplerSlots) + 1L + countBits (resources &&& SamplerBits)

let hasBatchView (e: int64) (view: int64) : bool =
    let n = get e BViewCount
    let mutable i = 0L
    while i < n && get e (BUniqueViews + i * 8L) <> view do
        i <- i + 1L
    i < n

let countExtraViews (e: int64) (resources: int64) : int64 =
    let mutable extra = 0L
    let mutable i = 0L
    while i < SamplerSlots do
        if bit resources i <> 0L then
            let v = get e (EViews + i * 8L)
            if not (hasBatchView e v) then
                let mutable j = 0L
                let mutable dup = false
                while j < i && not dup do
                    if bit resources j <> 0L && get e (EViews + j * 8L) = v then dup <- true
                    j <- j + 1L
                if not dup then extra <- extra + 1L
        i <- i + 1L
    extra

let recordBatchViews (e: int64) (resources: int64) : unit =
    let mutable i = 0L
    while i < SamplerSlots do
        if bit resources i <> 0L then
            let v = get e (EViews + i * 8L)
            let n = get e BViewCount
            if n < MaxBatchSlots && not (hasBatchView e v) then
                put e (BUniqueViews + n * 8L) v
                put e BViewCount (n + 1L)
        i <- i + 1L

/// Start a batch for draws like the current one, whose drawBudget is `budget`, after what the frame
/// may already create. Its pass does the pending clear, if any: drawPacket has sent one that does not
/// match.
let beginBatch (e: int64) (depth: int64) (resources: int64) (budget: int64) : unit =
    put e BBuffer 0L // takeGrant creates it.
    put e BColdBytes 0L
    put e BColdCount 0L
    put e BLeases 0L
    put e BPipeline (get e EPipeline)
    put e BColor (get e ETargetColor)
    put e BSecond (get e EPassSecond)
    put e BDepth depth
    put e BResources resources
    put e BViewCount 0L
    recordBatchViews e resources
    let startSlots = (resources >>> int SamplerSlots) + 1L + get e BViewCount
    switchResources e budget budget startSlots
    put e BBytes 0L
    put e BVertexAt (-1L)
    put e BPixelAt (-1L)
    put e BGroupCount 0L
    put e BDraws 0L
    put e BWork 0L
    put e BIndexed 0L
    put e BClip 0L
    put e (BClip + 8L) 0L
    put e EPassUsed 0L
    swapStreams e
    if get e CFlags <> 0L then beginClear e depth
    else beginPass e (get e BColor) 0L 0L depth 0L One32 (-1L)
    put e BPassHead (get e EUsed)
    handleCommand e 0x0201 (get e BPipeline) // SetRenderPipeline
    swapStreams e
    put e BOpen 1L

/// Create the buffer that pending draws share for constants and for geometry that is not kept.
let createShared (e: int64) : unit =
    let buffer = newHandle e
    put e BBuffer buffer
    handleCommand e 0x0001 buffer // CreateBuffer
    // sendBatch fills in the size and usage.
    put e BSizeAt (get e EFrame + get e EUsed)
    emit64 e 0L
    emit32 e 0L
    emit32 e 0L
    handleCommand e 0x0003 buffer // WriteBuffer
    emit64 e 0L
    emit32 e 0L // The first grant

/// Take space in the shared buffer's grant, which the caller fills, and return its offset. The first
/// use creates the buffer, so this must not come between the parts of a command. The gap that
/// alignment leaves is zeroed: the memory still has the data of earlier batches. All sizes are
/// multiples of 4, and none is 0.
let takeGrant (e: int64) (bytes: int64) (alignment: int64) : int64 =
    if get e BBuffer = 0L then createShared e
    let grant = get e EGrant
    let used = get e BBytes
    let at = alignUp used alignment
    let mutable i = used
    while i < at do
        write32 (grant + i) 0L
        i <- i + 4L
    put e BBytes (at + bytes)
    at

/// Copy data to the grant and return its offset there.
let upload (e: int64) (source: int64) (bytes: int64) (alignment: int64) : int64 =
    let at = takeGrant e bytes alignment
    move (get e EGrant + at) source bytes
    at

/// Upload the vertices of `count` corners of a packet from `first`, looking up any indices.
let uploadCorners (e: int64) (p: int64) (stride: int64) (first: int64) (count: int64) : int64 =
    let vertices = get p PVertices
    if get p PIndexCount = 0L then upload e (vertices + first * stride) (count * stride) 16L
    else
        let at = takeGrant e (count * stride) 16L
        let target = get e EGrant + at
        let indices = get p PIndices + first * 4L
        let mutable i = 0L
        while i < count do
            move (target + i * stride) (vertices + read32 (indices + i * 4L) * stride) stride
            i <- i + 1L
        at

/// Upload constants unless they equal the last ones, whose offset is in `field`. Were they new?
let uploadBank (e: int64) (field: int64) (source: int64) (size: int64) : bool =
    let last = get e field
    if last >= 0L && last + size <= get e BBytes && sameBytes (get e EGrant + last) source size then false
    else
        put e field (upload e source size UniformAlignment)
        true

/// Is this region zero? The size is a multiple of 8.
let zeroBytes (at: int64) (size: int64) : bool =
    let mutable i = 0L
    while i < size && ptrRead64 (at + i) = 0L do
        i <- i + 8L
    i >= size

/// The same for the pixel shader constants of a draw that the worker adds fog to, which come from two
/// places: c0 to c31 from the application's bank at `source`, and `fogBytes` from c32 on from
/// EProgramFogColor. The engine's own shaders read none of c0 to c31 and have no bank: `source` is 0, and
/// these are zero.
let uploadFogBank (e: int64) (source: int64) (fogBytes: int64) : bool =
    let bankBytes = Model2PixelRegisters * RegisterBytes
    let color = e + EProgramFogColor
    let last = get e BPixelAt
    let lastAt = get e EGrant + last
    if last >= 0L && sameBytes (lastAt + bankBytes) color fogBytes &&
       (if source = 0L then zeroBytes lastAt bankBytes else sameBytes lastAt source bankBytes) then false
    else
        let at = takeGrant e (bankBytes + fogBytes) UniformAlignment
        let target = get e EGrant + at
        if source <> 0L then move target source bankBytes
        else
            let mutable i = 0L
            while i < bankBytes do
                put target i 0L
                i <- i + 8L
        move (target + bankBytes) color fogBytes
        put e BPixelAt at
        true

let emitView (e: int64) : unit =
    if get e BDraws = 0L || not (sameBytes (e + BView) (e + EView) 24L) then
        move (e + BView) (e + EView) 24L
        command e 0x0206 // SetViewport
        let mutable i = 0L
        while i < 6L do
            emit32 e (read32 (e + EView + i * 4L))
            i <- i + 1L

/// Without a scissor, a pass that has had one gets the whole target instead.
let emitClip (e: int64) : unit =
    let off = read32 (e + EClip + 8L) = 0L
    if not off || read32 (e + BClip + 8L) <> 0L then
        let x = if off then 0L else read32 (e + EClip)
        let y = if off then 0L else read32 (e + EClip + 4L)
        let width = if off then get e ETargetWidth else read32 (e + EClip + 8L)
        let height = if off then get e ETargetHeight else read32 (e + EClip + 12L)
        if read32 (e + BClip) <> x || read32 (e + BClip + 4L) <> y ||
           read32 (e + BClip + 8L) <> width || read32 (e + BClip + 12L) <> height then
            write32 (e + BClip) x
            write32 (e + BClip + 4L) y
            write32 (e + BClip + 8L) width
            write32 (e + BClip + 12L) height
            command e 0x0207 // SetScissorRect
            emit32 e x
            emit32 e y
            emit32 e width
            emit32 e height

/// Bind a buffer from an offset on as a vertex buffer.
let emitVertexBuffer (e: int64) (slot: int64) (buffer: int64) (offset: int64) : unit =
    command e 0x0204 // SetVertexBuffer
    emit32 e slot
    emit64 e buffer
    emit64 e offset

/// Add a packet to the pending draws, which match and have room. If `corners` is not 0, add only
/// that many from `first`, without indices, and of the instances only `instances` from
/// `firstInstance`. Otherwise these must be all. `kept` is a buffer with all vertices of the packet,
/// followed by its indices, or 0 to put them in the shared one.
let appendDraw (e: int64) (p: int64) (inputs: int64) (first: int64) (corners: int64)
               (firstInstance: int64) (instances: int64) (kept: int64) : unit =
    let pipeChanged = get e EPipeline <> get e BPipeline
    if pipeChanged then
        put e BPipeline (get e EPipeline)
        put e BGroup 0L
    let vertexSize = vertexConstantSize inputs
    let newVertex = vertexSize <> 0L && uploadBank e BVertexAt (get p PVertexConstants) vertexSize
    let pixelSize = pixelConstantSize inputs
    // No ps_2_0 shader has this many registers unless packetInputs added those for fog. ps_3_0 may.
    let fogged =
        (pixelSize = FogPixelRegisters * RegisterBytes || pixelSize = TablePixelRegisters * RegisterBytes) &&
        read32 (get p PPixelShader) = PixelShader2
    let newPixel =
        if fogged then uploadFogBank e (get p PPixelConstants) (pixelSize - Model2PixelRegisters * RegisterBytes)
        else pixelSize <> 0L && uploadBank e BPixelAt (get p PPixelConstants) pixelSize
    let regroup = get e ELayout <> 0L && (get e BGroup = 0L || newVertex || newPixel)
    let pflags = (if regroup then 1L else 0L) ||| (if newVertex then 2L else 0L) ||| (if newPixel then 4L else 0L)
    profDraw (if newVertex then vertexSize else 0L) (if newPixel then pixelSize else 0L)
             (if kept <> 0L then 0L else streamBytes p + get p PIndexCount * 4L)
             (if kept <> 0L then 1L else 0L) pflags |> ignore
    if regroup then
        let group = createGroup e inputs
        let count = get e BGroupCount
        put e (BGroups + count * 8L) group
        put e BGroupCount (count + 1L)
        put e BGroup group
    let recordBytes = instanceStride p
    let verticesAt =
        if kept <> 0L then 0L
        elif corners = 0L then upload e (get p PVertices) (streamBytes p) 16L
        else uploadCorners e p (vertexStride p inputs) first corners
    let recordsAt =
        if recordBytes = 0L then 0L
        elif corners = 0L then verticesAt + get p PVertexBytes
        else
            let records = get p PVertices + get p PVertexBytes
            upload e (records + firstInstance * recordBytes) (instances * recordBytes) 16L
    let drawn = if corners = 0L then cornerCount p else corners
    let indexCount = if corners = 0L then get p PIndexCount else 0L
    let indicesAt =
        if indexCount = 0L then 0L
        elif kept <> 0L then get p PVertexBytes
        else upload e (get p PIndices) (indexCount * 4L) 4L
    let buffer = if kept <> 0L then kept else get e BBuffer
    swapStreams e
    if pipeChanged then handleCommand e 0x0201 (get e BPipeline) // SetRenderPipeline
    if regroup then
        command e 0x0203 // SetBindGroup
        emit32 e 0L
        emit64 e (get e BGroup)
    emitVertexBuffer e 0L buffer verticesAt
    if recordBytes <> 0L then emitVertexBuffer e 1L buffer recordsAt
    emitView e
    emitClip e
    if indexCount = 0L then
        command e 0x020A // Draw
        emit32 e drawn
        emit32 e instances
        emit32 e 0L
        emit32 e 0L
    else
        if kept = 0L then put e BIndexed 1L
        command e 0x0205 // SetIndexBuffer
        emit64 e buffer
        emit8 e 1L // Uint32
        emit64 e indicesAt
        command e 0x020B // DrawIndexed
        emit32 e indexCount
        emit32 e instances
        emit32 e 0L // First index
        emit32 e 0L // Base vertex
        emit32 e 0L
    swapStreams e
    put e BDraws (get e BDraws + 1L)
    put e BWork (get e BWork + drawn * instances)

/// Create the fixed shaders that a draw needs and that do not exist yet.
let prepareFixedShaders (e: int64) (pixel: bool) : int =
    if get e EFixedVertex <> 0L && (not pixel || get e EFixedPixel <> 0L) then Ok
    else
        let flushed = flushBatch e
        if flushed >= 0 then
            createFixedShader e EFixedVertex true
            if pixel then createFixedShader e EFixedPixel false
        flushed

/// Prepare the shaders and the pipeline of a packet. `usesDepth` tells whether `renderState` has
/// depth state. After a failure no draws are pending.
let preparePrograms (e: int64) (p: int64) (renderState: int64) (usesDepth: bool) (alpha: int64) (inputs: int64) : int =
    if get e BOpen = 0L then start e
    let depthState = if usesDepth && hasStencil e then renderState ||| (1L <<< 23) else renderState
    // The pass and the pipeline must agree on the color format.
    let hdr = read32 (e + EColorFormat) = FormatA16B16G16R16F
    let colorState = if hdr then depthState ||| (1L <<< 24) else depthState
    // So must the number of color targets.
    let targetState = if get e EPassSecond <> 0L then colorState ||| (1L <<< 25) else colorState
    let state = targetState ||| (get p PInstanceMask <<< 26)
    let fixedFunction = get p PVertexShader = 0L
    profTick 0L |> ignore
    let fixedStatus = if fixedFunction then prepareFixedShaders e (alpha = 0L) else Ok
    if fixedStatus < 0 then put e EStatus (int64 fixedStatus)
    let vertex =
        if fixedStatus < 0 then 0L
        elif fixedFunction then get e EFixedVertex
        else prepareShader e (get p PVertexShader) (get p PVertexShaderBytes) (vertexKey alpha) 0L
    let pixel =
        if vertex = 0L then 0L
        elif not fixedFunction then prepareShader e (get p PPixelShader) (get p PPixelShaderBytes) alpha vertex
        elif alpha = 0L then get e EFixedPixel
        // The worker adds alpha tests to shader model 3 tokens only, not to RGIR.
        else prepareShader e (e + EPlainCode) PlainCodeBytes alpha 0L
    profTick 1L |> ignore
    // Whatever fails below has sent the pending draws first. Forget what the frame would have
    // created, which was never sent.
    if vertex = 0L || pixel = 0L then abandon e (int (get e EStatus))
    else
        let prepared = preparePipeline e vertex pixel state inputs
        profTick 2L |> ignore
        if prepared < 0 then abandon e prepared else Ok

/// Send the pending draws, if any, and begin a batch. If that fails, a pending clear stays pending.
let nextBatch (e: int64) (depth: int64) (resources: int64) (budget: int64) : int =
    let flushed = flushBatch e
    let room = if flushed < 0 then flushed else ensureRoom e GroupCommandRoom
    if room < 0 then abandon e room
    else
        beginBatch e depth resources budget
        Ok

/// Draw a packet that is too large for one buffer in several batches, each with at most `chunk`
/// corners, a multiple of 3, of at most `group` instances. To keep the order of triangles, `group`
/// is 1 unless a chunk has all corners. The packet and its data belong to the device, not the
/// application, and sending a batch leaves them alone. The last batch stays pending.
let drawChunks (e: int64) (p: int64) (inputs: int64) (depth: int64) (resources: int64) (budget: int64)
               (chunk: int64) (group: int64) : int =
    let corners = cornerCount p
    let instances = get p PInstanceCount
    let mutable instance = 0L
    let mutable result = Ok
    while result >= 0 && instance < instances do
        let together = least group (instances - instance)
        let mutable first = 0L
        while result >= 0 && first < corners do
            result <- nextBatch e depth resources budget
            if result >= 0 then
                let count = least chunk (corners - first)
                appendDraw e p inputs first count instance together 0L
                first <- first + count
        instance <- instance + together
    result

/// The `group` for drawChunks, or 0 if the packet cannot be split. `room` is what the constants
/// leave in one buffer. A chunk leaves space for at least one instance record.
let splitInstances (p: int64) (inputs: int64) (room: int64) (chunk: int64) : int64 =
    if chunk = 0L then 0L
    else
        let corners = cornerCount p
        let instances = get p PInstanceCount
        let recordBytes = instanceStride p
        let group =
            if chunk < corners then 1L
            elif recordBytes = 0L then instances
            else least instances (countWhole (room - corners * vertexStride p inputs) recordBytes)
        // Both rounded up
        let batches = countWhole (corners + chunk - 1L) chunk * countWhole (instances + group - 1L) group
        if instances > 1L && batches > MaxSplitBatches then 0L else group

// --- kept geometry ---------------------------------------------------------------
// The packed vertices and indices of static indexed draws stay in buffers of their own, which are
// written once and whole, by the batch that creates them. Programs.fs has the table of these and
// knows which one has the geometry of a draw. Keeping geometry is optional: a draw that has no room
// for a buffer more than the shared one puts its geometry there, like all others.

/// Whether pending draws already reference geometry cache `slot`.
let batchHasLease (e: int64) (slot: int64) : bool =
    let n = get e BLeases
    let mutable i = 0L
    let mutable found = false
    while i < n && not found do
        if get e (BBatchLeases + i * 8L) = slot then found <- true
        i <- i + 1L
    found

/// The cache slot for new geometry within its 16-slot hash bucket: a free one, or else the one
/// unused for longest, but none that pending draws use. -1 if all 16 in the bucket are busy.
let findGeometrySlot (e: int64) (lease: int64) : int64 =
    let bucket = Programs.geometryBucket (lease + Programs.PCandidate)
    let mutable best = -1L
    let mutable oldest = 0L
    let mutable k = 0L
    while k < Programs.GeometryProbe do
        let slot = (bucket + k) &&& (Programs.GeometrySlots - 1L)
        if not (batchHasLease e slot) then
            let entry = Programs.geometryAt lease slot
            let age = if get entry GeometryHandle = 0L then -1L else get entry GeometryAge
            if best < 0L || age < oldest then
                best <- slot
                oldest <- age
        k <- k + 1L
    best

/// Replace what a cache slot has with the packet's geometry, `bytes` in all. Pending draws do not use
/// the slot, and the grant has room. writeGeometry fills the buffer.
let createGeometry (e: int64) (p: int64) (lease: int64) (slot: int64) (bytes: int64) : unit =
    let entry = Programs.geometryAt lease slot
    let old = get entry GeometryHandle
    if old <> 0L then
        handleCommand e 0x0002 old // DestroyBuffer
        put entry GeometryHandle 0L
    let buffer = newHandle e
    handleCommand e 0x0001 buffer // CreateBuffer
    emit64 e bytes
    emit32 e 14L // CopyDst ||| Vertex ||| Index; the transport keeps no buffer with Uniform
    emit32 e 0L
    let cold = get e BColdBytes + bytes
    let count = get e BColdCount
    let target = get e EGrant + GrantCapacity - cold
    let vertexBytes = get p PVertexBytes
    move target (get p PVertices) vertexBytes
    move (target + vertexBytes) (get p PIndices) (bytes - vertexBytes)
    put e (BColdHandles + count * 8L) buffer
    put e (BColdSizes + count * 8L) bytes
    put e BColdBytes cold
    put e BColdCount (count + 1L)
    Programs.commitGeometry lease slot buffer

/// The buffer with the packet's geometry, for the next draw of the open batch: that of the cache slot
/// `hit`, or a new one if this is -1. The first use in a batch is charged to it, `pages` in bytes.
let useGeometry (e: int64) (p: int64) (lease: int64) (hit: int64) (bytes: int64) (pages: int64) : int64 =
    let slot = if hit >= 0L then hit else findGeometrySlot e lease
    if hit < 0L then createGeometry e p lease slot bytes
    if not (batchHasLease e slot) then
        let n = get e BLeases
        put e (BBatchLeases + n * 8L) slot
        put e BLeases (n + 1L)
        if hit < 0L then put e BHeadroom (get e BHeadroom - pages)
        put e BSlots (get e BSlots + 1L)
    let entry = Programs.geometryAt lease slot
    let clock = get e EGeometryClock + 1L
    put e EGeometryClock clock
    put entry GeometryAge clock
    get entry GeometryHandle

/// Draw a packet that fits one batch, whose pipeline is prepared. In order of preference: join the
/// pending draws with kept geometry, join them without, or start a batch, with kept geometry if that
/// fits. So no draw starts a batch just to use kept geometry, but the slot and the pages charged for
/// it leave less room for later changes of resources. `same` and `budget` are as in drawPacket.
let placePacket (e: int64) (p: int64) (inputs: int64) (depth: int64) (resources: int64) (budget: int64)
                (same: bool) : int =
    let lease = get p PLeaseState
    if lease <> 0L then put e EGeometry lease
    // Preparing may have retired the geometry. Then this packs it again and returns -1.
    let hit = if lease = 0L then -1L else Programs.geometryHit lease
    let bytes = streamBytes p + get p PIndexCount * 4L
    let pages = alignUp bytes PageBytes
    // Charge only views not already present in the current batch.
    let extra = if same then 0L else countExtraViews e resources
    let headroom = if same || extra = 0L then get e BHeadroom else get e BHeadroom - (UploadCapacity - budget)
    let slots = get e BSlots + extra
    let matches =
        get e BOpen <> 0L && (same || slots <= MaxBatchSlots) && batchMatches e depth resources
    // Is the geometry already charged to the pending draws?
    let charged = matches && hit >= 0L && batchHasLease e hit
    let available = matches && lease <> 0L && (hit >= 0L || findGeometrySlot e lease >= 0L)
    let joinsKept =
        available && (charged || (slots + 1L <= MaxBatchSlots && get e BLeases < 256L)) &&
        batchFits e p inputs 0L (if hit >= 0L then 0L else bytes) (if charged || hit >= 0L then headroom else headroom - pages)
    let joins = joinsKept || (matches && batchFits e p inputs bytes 0L headroom)
    let kept =
        if joins then joinsKept
        else
            lease <> 0L && firstSlots resources + 1L <= MaxBatchSlots &&
            projectBytes 0L inputs 0L 0L <= least (GrantCapacity - bytes) (budget - pages)
    // After a hit the packet has no data yet.
    let packed = if kept || hit < 0L then Ok else Programs.packIndexed lease
    if packed < 0 then packed
    else
        if joins && not same then
            put e BResources resources
            recordBatchViews e resources
            switchResources e budget headroom slots
        if not joins && get e BOpen <> 0L then
            let reason =
                if not (batchMatches e depth resources) then 1L
                elif not same && slots > MaxBatchSlots then 2L
                elif get e BDraws >= MaxBatchDraws then 6L
                elif get e EUsed + GroupCommandRoom > FrameCapacity then 7L
                elif available && hit < 0L && get e BColdCount >= 128L then 5L
                elif available && (slots + 1L > MaxBatchSlots || get e BLeases >= 256L) then 2L
                elif (GrantCapacity - get e BColdBytes - (if hit >= 0L then 0L else bytes)) < headroom then 3L
                else 4L
            profReason reason |> ignore
        let ready = if joins then Ok else nextBatch e depth resources budget
        if ready >= 0 then
            profTick 0L |> ignore
            let buffer = if kept then useGeometry e p lease hit bytes pages else 0L
            appendDraw e p inputs 0L 0L 0L (get p PInstanceCount) buffer
            profTick 4L |> ignore
        ready

/// Draw a packet in chunks, which look up its indices and so need its data even after a hit.
let splitPacket (e: int64) (p: int64) (inputs: int64) (depth: int64) (resources: int64) (budget: int64)
                (chunk: int64) (group: int64) : int =
    let lease = get p PLeaseState
    let packed = if lease <> 0L && Programs.geometryHit lease >= 0L then Programs.packIndexed lease else Ok
    if packed < 0 then packed else drawChunks e p inputs depth resources budget chunk group

/// Add a valid packet to the pending draws, with the prepared targets, textures, viewport and clip.
/// If it cannot join them, send them first. `alpha` is an alphaKey, or 0 for a clear. A packet
/// that Gpu/1 has no memory for is rejected before anything changes. That, and whether to split it,
/// depends on its own resources only; those of the pending draws just decide whether it joins.
/// `cubeBudget` is what cubesBudget returned for a draw that samples cubes, or 0 for all others.
let drawPacket (e: int64) (p: int64) (renderState: int64) (alpha: int64) (inputs: int64) (cubeBudget: int64) : int =
    // The pass and the pipeline must agree on whether there is depth.
    let usesDepth = ((renderState >>> 2) &&& 15L) <> 0L
    let depth = if usesDepth then get e ETargetDepth else 0L
    let attachments = 1L + flag (depth <> 0L) + flag (get e EPassSecond <> 0L)
    let samplers = samplersOf inputs
    let resources = samplers ||| (attachments <<< int SamplerSlots)
    let same = sameResources e resources
    let budget =
        if cubeBudget <> 0L then cubeBudget
        elif same then get e BLimit
        else drawBudget samplers attachments
    let limit = least GrantCapacity budget
    let whole = projectBytes 0L inputs (streamBytes p) (get p PIndexCount * 4L) <= limit
    let room = if whole then 0L else limit - projectBytes 0L inputs 0L 0L
    let chunk = if whole then 0L else 3L * countTriangles (room - instanceStride p) (vertexStride p inputs)
    let group = if whole then 0L else splitInstances p inputs room chunk
    if not whole && group = 0L then OutOfVideoMemory
    else
        // A clear that the draw's pass cannot do goes first, before the draw allocates any handles.
        let settled = if get e CFlags = 0L || clearMatches e depth then Ok else flushClear e false 0L
        let prepared = if settled < 0 then settled else preparePrograms e p renderState usesDepth alpha inputs
        if prepared < 0 then prepared
        elif not whole then splitPacket e p inputs depth resources budget chunk group
        else placePacket e p inputs depth resources budget same

/// The inputs key of a programmable packet, or -1 if the packet is invalid. If `alpha`, an alpha key, has
/// a fog selector, the pixel constants are FogPixelRegisters or TablePixelRegisters, whatever the shader
/// reads, and so every size computed from the key includes those for fog. Only from FOG3 on may a shader
/// that reads no constants, one of the engine's own, come without a bank: see uploadFogBank.
let packetInputs (p: int64) (alpha: int64) : int64 =
    let count = get p PInputCount
    let locations = get p PInputLocations
    let packedSamplers = get p PSamplerMask
    let samplers = packedSamplers &&& SamplerBits
    // Not part of the key: the shader's tokens, which identify it, declare them.
    let cubes = packedSamplers >>> 32
    let vertexRegisters = get p PVertexConstantUsed
    let fogged = fogSelector alpha <> 0L
    let table = fogSelector alpha >= SelectTable
    let used = get p PPixelConstantUsed
    let pixelRegisters = if table then TablePixelRegisters elif fogged then FogPixelRegisters else used
    if count < 1L || count > 16L || locations = 0L ||
       (packedSamplers &&& 0xFFFFFFFFL) <> samplers || (cubes &&& samplers &&& 0xFFFFL) <> cubes ||
       vertexRegisters < 0L || vertexRegisters > MaxVertexRegisters ||
       used < 0L || used > (if fogged then Model2PixelRegisters else MaxPixelRegisters) ||
       (vertexRegisters <> 0L && get p PVertexConstants = 0L) ||
       (pixelRegisters <> 0L && get p PPixelConstants = 0L && not (table && used = 0L)) ||
       not (validTokens (get p PVertexShader) (get p PVertexShaderBytes) 0xFFFEL (prefixBytes (vertexKey alpha))) ||
       not (validTokens (get p PPixelShader) (get p PPixelShaderBytes) 0xFFFFL (prefixBytes alpha)) then -1L
    else
        let mutable mask = 0L
        let mutable last = -1L
        let mutable i = 0L
        while i < count do
            let location = read32 (locations + i * 4L)
            if location <= last || location > 15L then
                // Nothing is greater than this, so the packet stays invalid.
                last <- 0x100000000L
            else
                mask <- mask ||| (1L <<< int location)
                last <- location
            i <- i + 1L
        if last > 15L then -1L
        else
            mask ||| (samplers <<< 16) ||| (flag (vertexRegisters <> 0L) <<< 36) ||| (flag (pixelRegisters <> 0L) <<< 37) |||
            (vertexRegisters <<< 38) ||| (pixelRegisters <<< 47)

// --- cube textures -----------------------------------------------------------------
// A cube that Programs.isSampledCube accepts is one texture with six layers and one cube view. The first
// face's TexSurface owns both handles, so textures.c retains, retires and destroys them like those of a
// 2D texture; the other faces never have any. Each face has its own data, pending area, stale and
// complete. Without a texture, whether new or evicted, these flags mean nothing: all data is uploaded.
//
// An upload is built in scratch memory that the caller provides: a stream with the fields of struct
// Engine from EFrame to ELimit, so that the functions above can write to it, then its commands, and right
// after them the grants. It does not touch the engine's own streams. There are two such memories:
// - A draw uses the grant at EGrant. Pending draws have their data there, so uploadCube is only called
//   after flushDraws has sent them, and the draw itself adds nothing before its textures are ready.
// - PreLoad uses the frame of D3d9.fs. That only has vertices during a fixed-function draw or a
//   clear, and PreLoad is a call of its own between those.
// The transport copies an envelope before it returns, so the next one can use the same memory.

/// D3DCUBEMAP_FACES and the layers of a cube have the same order: +X, -X, +Y, -Y, +Z, -Z.
[<Literal>]
let CubeFaces = 6L
// Fields of the stream after those of struct Engine
/// The texture to write, and the view if it is new
[<Literal>]
let UTexture = 592L
[<Literal>]
let UView = 600L
/// What to write next: a face, and a row of its area
[<Literal>]
let UFace = 608L
[<Literal>]
let URow = 616L
/// Offset of the envelope's memory in the scratch memory
[<Literal>]
let UploadFrameAt = 640L
/// Room for the headers and commands: at most 52 bytes, 71 to create a cube and 6 writes
[<Literal>]
let UploadFrameBytes = 512L
/// UploadFrameAt + UploadFrameBytes
[<Literal>]
let UploadOverhead = 1152L
/// Largest payload of an envelope, as in texture-upload.inc
[<Literal>]
let MaxUploadPayload = 262144L
/// Offset of the RGCS header: after four words and the lengths of up to CubeFaces grants. With fewer
/// grants the envelope starts later.
[<Literal>]
let UploadStreamAt = 40L
[<Literal>]
let UploadCommandsAt = 52L
/// WriteTextureLayer, and the offsets of some of its fields, all u32
[<Literal>]
let WriteBytes = 46L
[<Literal>]
let WriteLayer = 10L
[<Literal>]
let WritePitch = 26L
[<Literal>]
let WriteX = 30L
[<Literal>]
let WriteY = 34L
[<Literal>]
let WriteWidth = 38L
[<Literal>]
let WriteRows = 42L
// Edges of an area, by their offsets in a RECT
[<Literal>]
let EdgeLeft = 0L
[<Literal>]
let EdgeTop = 4L
[<Literal>]
let EdgeRight = 8L
[<Literal>]
let EdgeBottom = 12L

let faceAt (first: int64) (face: int64) : int64 =
    let levels = read32 (get first Programs.SurfaceParent + Programs.ResourceLevels)
    first + face * levels * Programs.SurfaceStride

/// Bytes that Gpu/1 backs for this many square layers
let layerPages (edge: int64) (layers: int64) : int64 = alignUp (layers * edge * edge * 4L) PageBytes

let cubePages (first: int64) : int64 = layerPages (read32 (first + SurfaceExtent)) CubeFaces

/// An edge of the area of a face that an upload writes: the pending one, or the whole face if the
/// texture does not have the rest of it. It stays the same until commitWrites completes the face.
let areaEdge (s: int64) (edge: int64) : int64 =
    if read32 (s + SurfaceComplete) <> 0L && read32 (s + SurfacePending + EdgeRight) <> 0L then
        read32 (s + SurfacePending + edge)
    elif edge < EdgeRight then 0L
    else read32 (s + SurfaceExtent + edge - EdgeRight)

/// Is any face locked for writing?
let cubeBeingWritten (first: int64) : bool =
    let mutable found = false
    let mutable face = 0L
    while face < CubeFaces do
        let s = faceAt first face
        // D3DLOCK_READONLY
        if read32 (s + SurfaceLocked) <> 0L && (read32 (s + SurfaceLockFlags) &&& 0x10L) = 0L then found <- true
        face <- face + 1L
    found

/// Bring the flags of all faces up to date, and tell whether any has to be written. A face without data
/// never has: its texels are zero from the start. For a new texture, all others are. This marks them
/// before anything is sent, which is safe since the marks only ask for more.
let markFaces (first: int64) (creates: bool) : bool =
    let mutable any = false
    let mutable face = 0L
    while face < CubeFaces do
        let s = faceAt first face
        if get s SurfaceData = 0L then
            write32 (s + SurfaceStale) 0L
            write32 (s + SurfaceComplete) 0L
            write32 (s + SurfacePending + EdgeRight) 0L
        elif creates then
            write32 (s + SurfaceStale) 1L
            write32 (s + SurfaceComplete) 0L
        if read32 (s + SurfaceStale) <> 0L then any <- true
        face <- face + 1L
    any

/// Encode writes of stale faces from UFace and URow on, as many as have `room` for their pixels, and
/// return their number. Each has the next grant. Only the last one can end in the middle of a face, so
/// there is at most one for each face.
let planWrites (u: int64) (first: int64) (room: int64) : int64 =
    let mutable used = 0L
    let mutable count = 0L
    let mutable full = false
    while not full && get u UFace < CubeFaces do
        let face = get u UFace
        let s = faceAt first face
        let x = areaEdge s EdgeLeft
        let y = areaEdge s EdgeTop + get u URow
        let width = areaEdge s EdgeRight - x
        let rowBytes = width * 4L
        let remaining = if read32 (s + SurfaceStale) = 0L then 0L else areaEdge s EdgeBottom - y
        let rows = least remaining (countWhole (room - used) rowBytes)
        if rows > 0L then
            handleCommand u 0x0017 (get u UTexture) // WriteTextureLayer
            emit32 u face
            emit32 u count
            emit64 u 0L // Offset in the grant
            emit32 u rowBytes
            emit32 u x
            emit32 u y
            emit32 u width
            emit32 u rows
            used <- used + rows * rowBytes
            count <- count + 1L
        if rows = remaining then
            put u UFace (face + 1L)
            put u URow 0L
        else
            put u URow (get u URow + rows)
            full <- true
    count

/// Address of one of the `count` writes that end the commands
let writeAt (u: int64) (count: int64) (index: int64) : int64 =
    get u EFrame + get u EUsed - (count - index) * WriteBytes

/// Put the pixels of a write at `target`, tightly packed: as they are for A8R8G8B8, and as RGBA8 for all
/// other formats. The area of a compressed face is always all of it, so `x` is then 0.
let packWrite (first: int64) (write: int64) (target: int64) : unit =
    let s = faceAt first (read32 (write + WriteLayer))
    let r = get s Programs.SurfaceParent
    let format = read32 (r + Programs.ResourceFormat)
    let pitch = get s SurfacePitch
    let source = get s SurfaceData + read32 (write + WriteX) * get r ResourceUnit
    let y = read32 (write + WriteY)
    let rows = read32 (write + WriteRows)
    if format = Textures.A8R8G8B8 then
        let rowBytes = read32 (write + WritePitch)
        Textures.texCopyRows target rowBytes (source + y * pitch) pitch rowBytes rows
    else Textures.texConvert format source pitch (read32 (write + WriteWidth)) y rows target

/// Complete the envelope with the pixels of its `count` writes and send it. Creating a texture waits,
/// so that its handles are known to exist. Later writes only have to be in order.
let sendWrites (u: int64) (first: int64) (count: int64) (creates: bool) : int64 =
    let frame = get u EFrame
    let header = frame + UploadStreamAt - 16L - count * 4L
    write32 header EnvelopeMagic
    write32 (header + 4L) (get u EUsed - UploadStreamAt)
    write32 (header + 8L) count
    write32 (header + 12L) 0L // Nothing to present
    writeStreamHeader u (frame + UploadStreamAt)
    let mutable finish = frame + get u EUsed
    let mutable i = 0L
    while i < count do
        let write = writeAt u count i
        let bytes = read32 (write + WritePitch) * read32 (write + WriteRows)
        write32 (header + 16L + i * 4L) bytes
        packWrite first write finish
        finish <- finish + bytes
        i <- i + 1L
    while ((finish - header) &&& 3L) <> 0L do
        ptrWrite8 finish 0
        finish <- finish + 1L
    if creates then sendFrame header (finish - header) else sendDraws header (finish - header)

/// Record the faces whose last rows were among the `count` writes just sent.
let commitWrites (u: int64) (first: int64) (count: int64) : unit =
    let mutable i = 0L
    while i < count do
        let write = writeAt u count i
        let s = faceAt first (read32 (write + WriteLayer))
        if read32 (write + WriteY) + read32 (write + WriteRows) = areaEdge s EdgeBottom then
            write32 (s + SurfaceStale) 0L
            write32 (s + SurfaceComplete) 1L
            write32 (s + SurfacePending + EdgeRight) 0L
        i <- i + 1L

/// Create the texture if there is none, and write the stale faces, in as few envelopes as `capacity`
/// bytes of scratch memory allow. Nothing may be pending. The first face gets the handles as soon as they
/// are known to exist. If a later write fails, the faces that lack something are still stale.
let uploadCube (first: int64) (scratch: int64) (capacity: int64) : int =
    let u = scratch
    let edge = read32 (first + SurfaceExtent)
    let bgra = read32 (get first Programs.SurfaceParent + Programs.ResourceFormat) = Textures.A8R8G8B8
    // Holds at least one row of the largest cube that passes refreshCube, 6684 bytes
    let room = least MaxUploadPayload (capacity - UploadOverhead)
    put u EFrame (scratch + UploadFrameAt)
    put u ELimit UploadFrameBytes
    put u UFace 0L
    put u URow 0L
    let mutable result = Ok
    let mutable more = true
    while result >= 0 && more do
        start u
        put u EUsed UploadCommandsAt
        let creates = get first SurfaceTexture = 0L
        if creates then
            // BGRA8Unorm or RGBA8Unorm; CopyDst ||| TextureBinding
            createLayers u UTexture UView edge edge CubeFaces (if bgra then 2L else 0L) 6L
        else put u UTexture (get first SurfaceTexture)
        let count = planWrites u first room
        let sent = sendWrites u first count creates
        if sent < 0L then
            // The provider may not have what a failed batch creates, so forget the handles.
            result <- int sent
        else
            if creates then
                put first SurfaceTexture (get u UTexture)
                put first SurfaceView (get u UView)
            commitWrites u first count
            more <- get u UFace < CubeFaces
    result

/// Make the texture of a cube current. `scratch` is as described above, and only used once nothing
/// is pending. No face may be locked for writing. A cube that is current sends nothing, not even pending
/// draws. Changes go to the texture in place: draws before them have been sent, and the current
/// operation cannot use the cube already, since only its first use can find it stale.
let refreshCube (first: int64) (scratch: int64) (capacity: int64) : int =
    let creates = get first SurfaceTexture = 0L
    let stale = markFaces first creates
    if not creates && not stale then Ok
    elif cubePages first >= UploadCapacity then OutOfVideoMemory
    else
        let flushed = int (flushDraws ())
        if flushed < 0 then flushed else uploadCube first scratch capacity

/// For textures.c: make what the renderer has of a TexSurface current. For a face of a cube that can be
/// sampled this is the whole cube, unless some face is half-written. Draws do not come here for
/// cubes, only PreLoad does.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="texRefresh")>]
let refreshSurface (s: int64) : int =
    let r = get s Programs.SurfaceParent
    if not (Programs.isSampledCube r) then int (refreshPlanar s)
    else
        let first = r + Programs.ResourceSurfaces
        if cubeBeingWritten first then InvalidCall
        else refreshCube first (get (deviceState ()) Frame) Capacity

/// Make the cube whose first face is `first` ready for a draw, and write its view and sampler.
let prepareCube (e: int64) (stage: int64) (first: int64) (view: int64) (sampler: int64) : int =
    let sampled = int (getSampler stage sampler)
    let current =
        if sampled < 0 then sampled else refreshCube first (get e EGrant) (UploadOverhead + MaxUploadPayload)
    let retained = if current < 0 then current else int (retainSurface first)
    if retained >= 0 then ptrWrite64 view (get first SurfaceView)
    retained

/// Fill EViews and ESamplers. Zeros remain where the opaque black texture or the default
/// sampler must stand in; the result tells whether any do, or is a negative HRESULT. For the samplers in
/// `cubes`, cubesBudget has left the first face in EViews; nothing stands in for them.
let prepareTextures (e: int64) (samplers: int64) (cubes: int64) : int =
    let mutable result = 0
    let mutable i = 0L
    while result >= 0 && i < SamplerSlots do
        if bit cubes i <> 0L then
            let at = e + EViews + i * 8L
            let status = prepareCube e i (get at 0L) at (e + ESamplers + i * 8L)
            if status < 0 then result <- status
        elif bit samplers i <> 0L then
            let view = EViews + i * 8L
            let sampler = ESamplers + i * 8L
            put e view 0L
            put e sampler 0L
            let status = prepareTexture i (e + view) (e + sampler)
            if status < 0L then result <- int status
            // A texture cannot be sampled while it is the target.
            elif get e view <> 0L && (get e view = get e ETargetColor || get e view = get e ETargetSecond) then
                result <- InvalidCall
            elif get e view = 0L || get e sampler = 0L then result <- 1
        i <- i + 1L
    result

let fillNull (e: int64) (samplers: int64) : int =
    let missing = get e ENullView = 0L || get e ENullSampler = 0L
    let flushed = if missing then flushBatch e else Ok
    let sent =
        if not missing || flushed < 0 then flushed
        else
            start e
            prepareNull e
            send e 0L
    if sent >= 0 then
        let mutable i = 0L
        while i < SamplerSlots do
            if bit samplers i <> 0L then
                if get e (EViews + i * 8L) = 0L then put e (EViews + i * 8L) (get e ENullView)
                if get e (ESamplers + i * 8L) = 0L then put e (ESamplers + i * 8L) (get e ENullSampler)
            i <- i + 1L
    sent

// What ValidateDevice reports where a draw is only NotAvailable
[<Literal>]
let WrongTextureFormat = 0x88760818
[<Literal>]
let UnsupportedColorOperation = 0x88760819
[<Literal>]
let UnsupportedColorArg = 0x8876081A
[<Literal>]
let UnsupportedAlphaOperation = 0x8876081B
[<Literal>]
let UnsupportedAlphaArg = 0x8876081C
[<Literal>]
let TooManyOperations = 0x8876081D
[<Literal>]
let ConflictingRenderState = 0x88760821

/// Can a pixel shader with this PColorMask draw if render target 1 is bound, or not? The renderer has
/// no way to discard oC1, so the target must be there. Its COLORWRITEENABLE1 has to be the default or
/// that of target 0, whose mask applies to both. Changes nothing.
let secondStatus (d: int64) (colorMask: int64) (bound: bool) : int =
    if (colorMask &&& 2L) = 0L then Ok
    else
        let mask = read32 (d + InertStates + 760L) // COLORWRITEENABLE1
        if not bound || (mask <> 15L && mask <> get d ColorWrite) then ConflictingRenderState else Ok

/// The same for a draw to the resolved targets
let checkSecond (e: int64) (d: int64) (colorMask: int64) : int =
    if secondStatus d colorMask (get e ETargetSecond <> 0L) < 0 then NotAvailable else Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreValidateSecond")>]
let engineValidateSecond (d: int64) (colorMask: int64) (bound: int64) : int =
    secondStatus d colorMask (bound <> 0L)

/// Repeat the draw of a clear for render target 1, if there is one, after `first` cleared target 0.
/// `state` is only the color part of a state key: depth is already clear.
let clearSecond (e: int64) (p: int64) (state: int64) (inputs: int64) (first: int) : int =
    if first <> Ok || get e ETargetSecond = 0L || ((state >>> 7) &&& 15L) = 0L then first
    else
        put e ETargetColor (get e ETargetSecond)
        drawPacket e p state 0L inputs 0L

/// Send the draws of a partial clear, which ended with `result`: they do not stay pending.
let finishClear (e: int64) (result: int) : int =
    let flushed = flushBatch e
    if result < 0 then result else flushed

/// Can a draw sample the 2D texture at a compact stage, if any? Has no side effects.
let planarStatus (stage: int64) : int64 =
    let status = int (Programs.validateTextures (1L <<< int stage))
    if status >= 0 then 0L
    elif status = WrongTextureFormat then int64 NotAvailable
    else int64 InvalidCall

/// Is this the first face of a cube at a sampler before `stage`?
let cubeSeen (e: int64) (cubes: int64) (stage: int64) (first: int64) : bool =
    let mutable seen = false
    let mutable i = 0L
    while i < stage do
        if bit cubes i <> 0L && get e (EViews + i * 8L) = first then seen <- true
        i <- i + 1L
    seen

/// The drawBudget of a draw that samples `cubes`, which is positive, or a negative HRESULT. It comes before
/// any upload, so that a cube too large for the draw changes nothing. All textures are checked first, in
/// the order of their stages: an invalid one counts more than a lack of memory. Leaves the first
/// face of each cube in EViews.
let cubesBudget (e: int64) (samplers: int64) (cubes: int64) (attachments: int64) : int64 =
    let mutable status = 0L
    let mutable extra = 0L
    let mutable i = 0L
    while status >= 0L && i < SamplerSlots do
        if bit cubes i <> 0L then
            let at = e + EViews + i * 8L
            let first = Programs.cubeSurface i at
            if first < 0L then status <- first
            else
                put at 0L first
                // drawBudget counts each cube once, but with the bytes of one face.
                if not (cubeSeen e cubes i first) then
                    extra <- extra + cubePages first - layerPages (read32 (first + SurfaceExtent)) 1L
        elif bit samplers i <> 0L then status <- planarStatus i
        i <- i + 1L
    if status < 0L then status
    else
        let budget = drawBudget samplers attachments - extra
        if budget > 0L then budget else int64 OutOfVideoMemory

/// Check and render a packet of a draw or of a clear: the scissor test applies to both, but the
/// alpha test only to draws. `alpha` is as in drawPacket. A draw without a depth test still
/// attaches the bound depth target, if there is one, and leaves its contents alone. Only a draw
/// whose shader writes oC1 attaches render target 1, so that others leave it alone.
let renderPacket (e: int64) (d: int64) (p: int64) (alpha: int64) (clearing: bool) : int =
    if p = 0L then InvalidCall
    else
        let vertex = get p PVertexShader
        let pixel = get p PPixelShader
        let count = get p PVertexCount
        let fixedFunction = vertex = 0L && pixel = 0L
        // Does D3d9.fs process the vertices? Such packets may come with shaders.
        let own = p = e + EPacket
        let processed = fixedFunction || own
        if (vertex = 0L) <> (pixel = 0L) then NotAvailable
        elif fixedFunction && (get p PSamplerMask <> 0L || get p PVertexConstantUsed <> 0L ||
                               get p PPixelConstantUsed <> 0L) then NotAvailable
        else
            // Untextured fixed-function vertices are position and color, at locations 0 and 1.
            let inputs = if fixedFunction then 3L else packetInputs p alpha
            let locations = inputs &&& 0xFFFFL
            let instanced = get p PInstanceMask
            let instances = get p PInstanceCount
            // At least one location must advance per vertex.
            let validInstances =
                (instanced &&& locations) = instanced && instanced <> locations &&
                instances >= 1L && instances <= MaxBatchWork
            let stride = vertexStride p inputs
            // With indices there may be fewer vertices than corners. The indices are already checked.
            let elements = cornerCount p
            let indexed = get p PIndexCount <> 0L
            if inputs < 0L || not validInstances || get p PVertices = 0L || count < 1L || count > MaxPacketVertexBytes ||
               count * stride <> get p PVertexBytes || streamBytes p > MaxPacketVertexBytes ||
               elements < 3L || elements > MaxPacketVertexBytes || elements % 3L <> 0L ||
               elements * stride > MaxPacketVertexBytes || elements * instances > MaxBatchWork || (indexed && get p PIndices = 0L) then InvalidCall
            else
                let resolved = resolveTargets e
                let targets = if resolved < 0 then resolved else checkSecond e d (get p PColorMask)
                if targets < 0 then targets
                else
                    // As in D3d9.currentPipeline. Without a depth buffer the test is off.
                    let depth =
                        get d ZEnable <> 0L && (get d ZFunc <> 8L || get d ZWrite <> 0L) &&
                        (get e ETargetDepth <> 0L || get e EDepthMismatch <> 0L)
                    if not (viewInTarget e d) || (depth && get e EDepthMismatch <> 0L) then InvalidCall
                    elif not (prepareClip e (get e ETargetWidth) (get e ETargetHeight)) then Ok
                    else
                        let samplers = samplersOf inputs
                        let cubes = get p PSamplerMask >>> 32
                        let both = (get p PColorMask &&& 2L) <> 0L
                        // As drawPacket counts them: a draw always attaches a depth target if there is one.
                        let attachments = 1L + flag (get e ETargetDepth <> 0L) + flag both
                        profTick 0L |> ignore
                        let cubeBudget = if cubes = 0L then 0L else cubesBudget e samplers cubes attachments
                        let textures = if cubeBudget < 0L then int cubeBudget else prepareTextures e samplers cubes
                        let filled = if textures > 0 then fillNull e samplers else textures
                        profTick 3L |> ignore
                        // The draws of a clear do not take over a pending one.
                        let ready = if filled >= 0 && clearing then flushClear e false 0L else filled
                        if ready < 0 then ready
                        else
                            // Direct3D 9 pixel centers are at integers, the renderer's at halves.
                            // D3d9.fs has already moved fixed-function vertices, or their projection.
                            // Pretransformed depth is final; the viewport's range does not apply.
                            let transformed = processed && get d Transformed <> 0L
                            setView e d (if processed then 0L else Half32)
                                (if transformed then 0L else get d MinZ) (if transformed then One32 else get d MaxZ)
                            if both then put e EPassSecond (get e ETargetSecond)
                            // Two targets share their factors. Destination alpha is one for both or neither,
                            // depending on the format, whichever of them is the default target.
                            let opaque = read32 (e + EColorFormat) = FormatX8R8G8B8
                            let state = stateKey d depth opaque
                            let retained = not clearing && not depth && get e ETargetDepth <> 0L
                            let drawn =
                                drawPacket e p (if retained then state ||| RetainDepth else state) alpha inputs cubeBudget
                            if clearing then finishClear e (clearSecond e p (stateKey d false opaque) inputs drawn)
                            else drawn

/// Zero a packet of the engine's own, which has one instance and nothing that advances with it.
let clearPacket (p: int64) : unit =
    let mutable i = 0L
    while i < PacketBytes do
        put p i 0L
        i <- i + 8L
    put p PInstanceCount 1L

// --- fixed-function texturing --------------------------------------------------

// D3DTEXTURESTAGESTATETYPE
[<Literal>]
let StageColorOp = 1L
[<Literal>]
let StageAlphaOp = 4L
[<Literal>]
let StageTexCoordIndex = 11L
[<Literal>]
let StageTransformFlags = 24L
[<Literal>]
let StageResultArg = 28L

// Operands and their combinations, as in ECombine
[<Literal>]
let Diffuse = 1L
[<Literal>]
let Texel = 2L
[<Literal>]
let DiffuseTexel = 9L
[<Literal>]
let TexelDiffuse = 6L

let stageAt (e: int64) (stage: int64) (key: int64) : int64 = e + EStages + (stage * 33L + key) * 4L
let stageState (e: int64) (stage: int64) (key: int64) : int64 = read32 (stageAt e stage key)

/// The default of a texture stage state, or -1 if there is no such state.
let stageDefault (stage: int64) (key: int64) : int64 =
    if key = StageColorOp then (if stage = 0L then 4L else 1L)   // MODULATE, DISABLE
    elif key = StageAlphaOp then (if stage = 0L then 2L else 1L) // SELECTARG1, DISABLE
    elif key = 2L || key = 5L then 2L                            // COLORARG1, ALPHAARG1: TEXTURE
    elif key = 3L || key = 6L                                    // COLORARG2, ALPHAARG2: CURRENT
         || key = 26L || key = 27L                               // COLORARG0, ALPHAARG0
         || key = StageResultArg then 1L
    elif key = StageTexCoordIndex then stage
    elif (key >= 7L && key <= 10L)                               // BUMPENVMAT00 .. 11
         || key = 22L || key = 23L                               // BUMPENVLSCALE, BUMPENVLOFFSET
         || key = StageTransformFlags
         || key = 32L then 0L                                    // CONSTANT
    else -1L

/// Does Direct3D define this value? Whether a draw can use it is up to prepareFixed.
let validStage (key: int64) (value: int64) : bool =
    if key = StageColorOp || key = StageAlphaOp then value >= 1L && value <= 26L // DISABLE .. LERP
    elif key = 2L || key = 3L || key = 5L || key = 6L || key = 26L || key = 27L then
        // DIFFUSE .. CONSTANT, with COMPLEMENT and ALPHAREPLICATE
        value <= 0x3FL && (value &&& 15L) <= 6L
    elif key = StageResultArg then value = 1L || value = 5L // CURRENT, TEMP
    elif key = StageTexCoordIndex then (value &&& 0xFFFFL) <= 7L && (value >>> 16) <= 4L
    elif key = StageTransformFlags then (value &&& 0xFFL) <= 4L && value <= 0x1FFL // COUNT4, PROJECTED
    else true

let resetStages (e: int64) : unit =
    let mutable stage = 0L
    while stage < 8L do
        let mutable key = 0L
        while key <= 32L do
            write32 (stageAt e stage key) (most 0L (stageDefault stage key))
            key <- key + 1L
        stage <- stage + 1L

/// Fill ELinkedLocations, which stays constant from then on.
let resetLinkedLocations (e: int64) : unit =
    let mutable location = 0L
    while location < LinkedLocationCount do
        write32 (e + ELinkedLocations + location * 4L) location
        location <- location + 1L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreSetStage")>]
let engineSetStage (e: int64) (stage: int64) (key: int64) (value: int64) : int =
    if stage > 7L || stageDefault stage key < 0L || not (validStage key value) then InvalidCall
    else
        write32 (stageAt e stage key) value
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreGetStage")>]
let engineGetStage (e: int64) (stage: int64) (key: int64) (out: int64) : int =
    if out = 0L || stage > 7L || stageDefault stage key < 0L then InvalidCall
    else
        write32 out (stageState e stage key)
        Ok

/// Operand of a D3DTA, or 0 if unsupported. In stage 0, CURRENT is the diffuse color.
let stageOperand (argument: int64) : int64 =
    if argument <= 1L then Diffuse elif argument = 2L then Texel else 0L

/// Combination that stage 0 makes with the operation `key`, whose arguments follow it, or 0.
let stageCombine (e: int64) (key: int64) : int64 =
    let operation = stageState e 0L key
    let first = stageOperand (stageState e 0L (key + 1L))
    let second = stageOperand (stageState e 0L (key + 2L))
    if operation = 2L then first
    elif operation = 3L then second
    elif operation = 4L && first <> 0L && second <> 0L then first ||| (second <<< 2)
    else 0L

/// Bytes of a texture coordinate set: D3DFVF_TEXTUREFORMAT2, 3, 4, 1
let coordinateBytes (fvf: int64) (set: int64) : int64 =
    let format = (fvf >>> int (16L + 2L * set)) &&& 3L
    if format = 3L then 4L else 8L + format * 4L

/// Tell D3d9.fs where vertices have a coordinate set. The sets are the end of a vertex.
let selectCoordinates (d: int64) (set: int64) : unit =
    let fvf = get d Fvf
    let sets = (fvf >>> 8) &&& 15L
    if set >= sets then
        put d TexOffset (-1L)
        put d TexChannels 0L
    else
        let mutable offset = get d VertexSize
        let mutable i = set
        while i < sets do
            offset <- offset - coordinateBytes fvf i
            i <- i + 1L
        put d TexOffset offset
        put d TexChannels (coordinateBytes fvf set >>> 2)

/// Does stageCombine support the operation `key` in stage 0? If so, a failure is due to an argument.
let supportedOperation (e: int64) (key: int64) : bool =
    let operation = stageState e 0L key
    operation >= 2L && operation <= 4L

/// What the stage states ask for: a combination as in ECombine if stage 0 samples its texture, 0 if
/// only the diffuse color is left, or a negative error. That is the case for anything but one
/// texture, the diffuse color, or a product of the two. The specular color, which is added after all
/// stages, does not matter. Changes nothing.
let fixedStatus (e: int64) (bound: int64) : int =
    // This disables the whole stage, alpha included, and all later ones.
    if stageState e 0L StageColorOp = 1L then 0
    elif stageState e 1L StageColorOp <> 1L then TooManyOperations
    elif stageState e 0L StageResultArg <> 1L then ConflictingRenderState
    else
        let color = stageCombine e StageColorOp
        let alpha = if stageState e 0L StageAlphaOp = 1L then Diffuse else stageCombine e StageAlphaOp
        if color = 0L then
            if supportedOperation e StageColorOp then UnsupportedColorArg else UnsupportedColorOperation
        elif alpha = 0L then
            if supportedOperation e StageAlphaOp then UnsupportedAlphaArg else UnsupportedAlphaOperation
        elif color = Diffuse && alpha = Diffuse then 0
        elif bound = 0L then
            // A missing texture is white, so modulating leaves the diffuse color. Alpha also stays
            // diffuse where the default states select the texture's: untextured blending needs it.
            if (color = Diffuse || color = TexelDiffuse || color = DiffuseTexel) &&
               (alpha = Diffuse || alpha = Texel || alpha = TexelDiffuse || alpha = DiffuseTexel) then 0
            else WrongTextureFormat
        // Neither generated nor transformed coordinates
        elif stageState e 0L StageTexCoordIndex > 7L || stageState e 0L StageTransformFlags <> 0L then
            ConflictingRenderState
        else int (color ||| (alpha <<< 4))

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreValidateFixed")>]
let engineValidateFixed (e: int64) (bound: int64) : int = fixedStatus e bound

/// Register token of an operand: r0 holds the texel and v0 the diffuse color.
let operandToken (operand: int64) : int64 = if operand = Texel then 0x80E40000L else 0x90E40000L

/// Write one instruction for a combination, and return the address after it.
let writeCombine (at: int64) (destination: int64) (combination: int64) : int64 =
    let second = combination >>> 2
    write32 at (if second = 0L then 0x02000001L else 0x03000005L) // MOV, MUL
    write32 (at + 4L) destination
    write32 (at + 8L) (operandToken (combination &&& 3L))
    if second = 0L then at + 12L
    else
        write32 (at + 12L) (operandToken second)
        at + 16L

/// Complete the pixel shader for ECombine and return its size.
let writePixelCode (e: int64) : int64 =
    let code = e + EPixelCode
    let combine = get e ECombine
    let alphaAt = writeCombine (code + PixelPrefixBytes) 0x80070800L (combine &&& 15L) // oC0.xyz
    let finish = writeCombine alphaAt 0x80080800L (combine >>> 4) // oC0.w
    write32 finish 0xFFFFL
    put e EShaderGen (get e EShaderGen + 1L)
    finish + 4L - code

/// Start EPacket with the vertices that D3d9.fs left at Frame, and with the constants of
/// packTransforms if the GPU `transforms` them. It has no shaders yet.
let beginFixedPacket (e: int64) (d: int64) (transforms: bool) : unit =
    let p = e + EPacket
    let count = get d PacketVertices
    clearPacket p
    put p PVertices (get d Frame)
    put p PVertexBytes (count * get d PacketStride)
    put p PVertexCount count
    if transforms then
        put p PVertexConstants (d + Args)
        put p PVertexConstantUsed TransformRegisters

// --- one application shader ------------------------------------------------------
// A vs_2_0 or ps_2_0 shader of the application draws with the fixed-function stage in place of the
// other. The worker links stages by semantic: oTn and tn are TEXCOORDn, oDn and vn are COLORn. Masks
// of them have TEXCOORD0..7 in bits 0 to 7 and COLOR0..1 in bits 8 and 9, as in programs.h. Those of a
// vertex shader also have oFog, which is FOG0, in bit 10.

[<Literal>]
let DiffuseInput = 0x100L
[<Literal>]
let SpecularInput = 0x200L
/// Only from a vs_2_0 shader. No ps_2_0 shader can read it.
[<Literal>]
let FogInput = 0x400L

/// SPECULARENABLE: does the fixed-function pixel stage add the specular color? Pixel shaders of the
/// application ignore this state.
let specularEnabled (d: int64) : bool = read32 (d + InertStates + 116L) <> 0L

/// The coordinate set in a mask with at most one, or 8 if there is none
let coordinateSet (inputs: int64) : int64 =
    let mutable set = 0L
    while set < 8L && bit inputs set = 0L do
        set <- set + 1L
    set

/// The combination for a result of fixedStatus, where 0 leaves only the diffuse color
let wholeCombine (combine: int64) : int64 = if combine = 0L then Diffuse ||| (Diffuse <<< 4) else combine

/// Is this one of the four operands of a combination? Absent ones are 0.
let combines (combination: int64) (operand: int64) : bool =
    (combination &&& 3L) = operand || ((combination >>> 2) &&& 3L) = operand ||
    ((combination >>> 4) &&& 3L) = operand || ((combination >>> 6) &&& 3L) = operand

/// The mask of what the texture stages read for a result of fixedStatus that is no error
let combineInputs (e: int64) (combine: int64) : int64 =
    let combination = wholeCombine combine
    let coordinates = if combines combination Texel then 1L <<< int (stageState e 0L StageTexCoordIndex) else 0L
    (if combines combination Diffuse then DiffuseInput else 0L) ||| coordinates

/// combineInputs, given the `outputs` of the vertex shader, or a negative error: that of fixedStatus, or
/// NotAvailable if an output is missing. A missing specular color is no error. Changes nothing.
let fixedPixelStatus (e: int64) (bound: int64) (outputs: int64) : int =
    let combine = fixedStatus e bound
    if combine < 0 then combine
    else
        let inputs = combineInputs e (int64 combine)
        if (outputs &&& inputs) <> inputs then NotAvailable else int inputs

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreValidateFixedPixel")>]
let engineValidateFixedPixel (e: int64) (bound: int64) (outputs: int64) : int = fixedPixelStatus e bound outputs

/// Set ECombine, 0 for untextured, and ELinkedInputs for the next engineDraw without a pixel shader.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCorePrepareFixedPixel")>]
let enginePrepareFixedPixel (e: int64) (bound: int64) (outputs: int64) : int =
    let inputs = fixedPixelStatus e bound outputs
    if inputs < 0 then NotAvailable
    else
        put e ECombine (int64 (fixedStatus e bound))
        put e ELinkedInputs (int64 inputs ||| (outputs &&& (SpecularInput ||| FogInput)))
        Ok

/// Can fixed-function vertices supply these pixel shader inputs? They can supply all ten that ps_2_0
/// has. Changes nothing.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreValidateFixedVertex")>]
let engineValidateFixedVertex (inputs: int64) : int = if (inputs >>> 10) <> 0L then NotAvailable else Ok

/// Write a DCL and return the address after it.
let writeDeclaration (at: int64) (info: int64) (register: int64) : int64 =
    write32 at 0x0200001FL
    write32 (at + 4L) info
    write32 (at + 8L) register
    at + 12L

// Fog without a mode, as writeLinkedPixel takes it. The factor is the alpha of the specular color of
// fixed-function vertices, whether or not SPECULARENABLE is on, and 0 if they have none. With a vs_2_0
// shader it is oFog, or 0 if the shader does not write that; the alpha of oD1 is no factor.
/// Also with table or vertex fog, which the worker adds to the shader
[<Literal>]
let NoFog = 0L
/// The factor is v1.w.
[<Literal>]
let VertexFog = 1L
/// The factor is 0, so that only the fog color is left.
[<Literal>]
let FullFog = 2L
/// The factor is oFog of a vs_2_0 shader, which the worker clamps before interpolation. Only ps_3_0 can
/// declare it.
[<Literal>]
let OutputFog = 3L

/// Write FOGCOLOR for a draw with fog to `field`: EFogColor or EProgramFogColor. Its high byte does not count.
let writeFogColor (e: int64) (d: int64) (field: int64) : unit =
    expandColor (inertState d FogColor &&& 0xFFFFFFL) (e + field)

/// Write the constants for a draw that the worker adds fog to: the color, and with a `mode` its parameters.
/// The mode is fixedFog for fixed-function vertices, but tableFog with a vertex shader, or 0.
let writeProgramFog (e: int64) (d: int64) (mode: int64) : unit =
    writeFogColor e d EProgramFogColor
    if mode <> 0L then
        let linear = mode = FogLinear
        let parameters = e + EProgramFogParameters
        write32 parameters (if linear then inertState d FogStart else 0L)
        write32 (parameters + 4L) (if linear then inertState d FogEnd else 0L)
        write32 (parameters + 8L) (if linear then 0L else inertState d FogDensity)
        write32 (parameters + 12L) 0L

// Fog in an application's ps_2_0 shader is up to the worker, which gets the original tokens after a prefix
// with one of these selectors, and the fog color as c32. So is table or vertex fog, for which the shaders of
// writeLinkedPixel have a selector of tableFogKey. These are ps_2_0 too, but blend other fog themselves,
// and then must never have one.
/// FOG0: the factor is 0, for vertices or a vertex shader without one.
[<Literal>]
let SelectNoFactor = 1L
/// FOG1: the factor is the alpha of COLOR1, for fixed-function vertices with a specular color, whether or
/// not SPECULARENABLE is on.
[<Literal>]
let SelectSpecular = 2L
/// FOG2: the factor is oFog of a vs_2_0 shader.
[<Literal>]
let SelectOutput = 3L

/// Does the current state add fog to this application pixel shader? ps_3_0 ignores it.
let fogsProgram (d: int64) (pixelShader: int64) : bool =
    pixelShader <> 0L && read32 pixelShader = PixelShader2 && fogEnabled d

/// alphaKey with a fog selector. The prefix always has an alpha test, which is ALWAYS if it is off.
let programFogKey (d: int64) (selector: int64) : int64 =
    let test = alphaKey d
    (if test = 0L then 8L else test) ||| (selector <<< 12)

/// The same for the `mode` of writeProgramFog, which must not be 0: FOG3 for LINEAR, FOG4 for EXP and FOG5
/// for EXP2
let tableFogKey (d: int64) (mode: int64) : int64 =
    programFogKey d (if mode = FogLinear then SelectTable else SelectTable + mode)

/// Do the vertices of the current FVF have a specular color?
let hasSpecularColor (d: int64) : bool = (get d Fvf &&& 0x80L) <> 0L // D3DFVF_SPECULAR

/// Give a packet of a draw with fog its pixel shader constant.
let useFogColor (e: int64) (p: int64) : unit =
    put p PPixelConstants (e + EFogColor)
    put p PPixelConstantUsed 1L

/// Write the pixel shader for ECombine at `code` and return its size. It is ps_2_0, or with OutputFog
/// ps_3_0, where the colors stay in v0 and v1, the factor is in v2 and the coordinates are in v3.
/// `inputs` has combineInputs, and SpecularInput to add the specular color; FogInput does not matter.
/// At most 33 tokens without fog: the version, 12 for declarations, 4 to sample, 8 to combine, 4 to add,
/// 3 for the output and the end. VertexFog takes 9 more, and OutputFog 12, with its declaration. FullFog
/// takes 3, but is not used with SpecularInput, which saves 7.
let writeLinkedPixel (e: int64) (code: int64) (inputs: int64) (fog: int64) : int64 =
    put e EShaderGen (get e EShaderGen + 1L)
    let combination = wholeCombine (get e ECombine)
    let specular = (inputs &&& SpecularInput) <> 0L
    let secondMask = (if specular then 7L else 0L) ||| (if fog = VertexFog then 8L else 0L)
    let set = coordinateSet inputs
    let model3 = fog = OutputFog
    // tn or v3, without a mask or swizzle. ps_2_0 declarations have no semantics.
    let coordinates = if model3 then 0x90000003L else 0xB0000000L ||| set
    let coordinatesInfo = if model3 then 0x80000005L ||| (set <<< 16) else 0x80000000L
    let diffuseInfo = if model3 then 0x8000000AL else 0x80000000L
    let specularInfo = if model3 then 0x8001000AL else 0x80000000L
    let mutable at = code + 4L
    write32 code (if model3 then 0xFFFF0300L else 0xFFFF0200L)
    // Two components: a vertex shader need not write the others.
    if set < 8L then at <- writeDeclaration at coordinatesInfo (coordinates ||| 0x30000L)    // dcl tn.xy or v3.xy
    if (inputs &&& DiffuseInput) <> 0L then at <- writeDeclaration at diffuseInfo 0x900F0000L // dcl v0
    // Nor need it write the alpha of the specular color, which only fog reads: dcl v1.xyz, .w or .xyzw
    if secondMask <> 0L then at <- writeDeclaration at specularInfo (0x90000001L ||| (secondMask <<< 16))
    if model3 then at <- writeDeclaration at 0x8000000BL 0x90010002L // dcl_fog v2.x
    if set < 8L then
        at <- writeDeclaration at 0x90000000L 0xA00F0800L // dcl_2d s0
        write32 at 0x03000042L                            // texld r0, tn or v3, s0
        write32 (at + 4L) 0x800F0000L
        write32 (at + 8L) (coordinates ||| 0xE40000L)
        write32 (at + 12L) 0xA0E40800L
        at <- at + 16L
    // Unlike ps_3_0, ps_2_0 has to write all of oC0 at once.
    at <- writeCombine at 0x80070001L (combination &&& 15L) // r1.xyz
    at <- writeCombine at 0x80080001L (combination >>> 4)   // r1.w
    if specular then
        // Not saturated: the target clamps, unless it is a floating-point one.
        write32 at 0x03000002L                              // add r1.xyz, r1, v1
        write32 (at + 4L) 0x80070001L
        write32 (at + 8L) 0x80E40001L
        write32 (at + 12L) 0x90E40001L
        at <- at + 16L
    // Fog leaves alpha alone, and does not saturate either.
    if fog = VertexFog || model3 then
        write32 at 0x03000002L                              // add r1.xyz, r1, -c0
        write32 (at + 4L) 0x80070001L
        write32 (at + 8L) 0x80E40001L
        write32 (at + 12L) 0xA1E40000L
        write32 (at + 16L) 0x04000004L                      // mad r1.xyz, r1, v1.w or v2.x, c0
        write32 (at + 20L) 0x80070001L
        write32 (at + 24L) 0x80E40001L
        write32 (at + 28L) (if model3 then 0x90000002L else 0x90FF0001L)
        write32 (at + 32L) 0xA0E40000L
        at <- at + 36L
    elif fog = FullFog then
        write32 at 0x02000001L                              // mov r1.xyz, c0
        write32 (at + 4L) 0x80070001L
        write32 (at + 8L) 0xA0E40000L
        at <- at + 12L
    write32 at 0x02000001L                                  // mov oC0, r1
    write32 (at + 4L) 0x800F0800L
    write32 (at + 8L) 0x80E40001L
    write32 (at + 12L) 0xFFFFL
    at + 16L - code

// What fixed-function vertices pass to a pixel shader, in the order of their registers and locations:
// position, diffuse color, then of the rest only what the shader reads: specular color, TEXCOORD0..7.

/// Set the next entry of the attribute table, number `index`, and return the number after it.
let addAttribute (e: int64) (index: int64) (offset: int64) (channels: int64) : int64 =
    let entry = e + EAttributes + AttributeEntries + index * AttributeStride
    put entry 0L offset
    put entry AttributeChannels channels
    index + 1L

/// Fill the attribute table from the FVF and return the number of entries.
let locateAttributes (e: int64) (fvf: int64) (inputs: int64) : int64 =
    let specularAt = colorsOffset fvf + ((fvf >>> 6) &&& 1L) * 4L
    let hasSpecular = (fvf >>> 7) &&& 1L
    let sets = (fvf >>> 8) &&& 15L
    let mutable count =
        if (inputs &&& SpecularInput) = 0L then 0L else addAttribute e 0L specularAt (hasSpecular * ColorChannels)
    let mutable offset = specularAt + hasSpecular * 4L
    let mutable set = 0L
    while set < 8L do
        let bytes = if set < sets then coordinateBytes fvf set else 0L
        if bit inputs set <> 0L then count <- addAttribute e count offset (bytes >>> 2)
        offset <- offset + bytes
        set <- set + 1L
    count

/// Declare the inputs or outputs of the vertex shader, and return the address after them. `first` is
/// the token of v0 or o0.
let writeLinkedDeclarations (start: int64) (inputs: int64) (first: int64) : int64 =
    let mutable at = writeDeclaration start 0x80000000L first // dcl_position
    at <- writeDeclaration at 0x8000000AL (first + 1L)        // dcl_color
    let mutable register = first + 2L
    if (inputs &&& SpecularInput) <> 0L then
        at <- writeDeclaration at 0x8001000AL register        // dcl_color1
        register <- register + 1L
    let mutable set = 0L
    while set < 8L do
        if bit inputs set <> 0L then
            at <- writeDeclaration at (0x80000005L ||| (set <<< 16)) register // dcl_texcoordn
            register <- register + 1L
        set <- set + 1L
    at

/// o11.x, the fog depth that the worker reads for table and vertex fog. The other registers are at most o0 to o10.
[<Literal>]
let FogDepthOutput = 0xE001000BL

/// Write the instructions for the fog depth, unclamped and before the viewport's depth range, and return
/// the address after them. They follow those for the position, whose r0 has the eye-space position if the
/// GPU `transforms`, and is free after that. Vertex fog, which only those vertices have, takes the depth or
/// distance in eye space whatever the projection: fogEyeAxes has to agree. They take at most 11 tokens.
let writeFogDepth (at: int64) (d: int64) (transforms: bool) : int64 =
    if not transforms then
        // Pretransformed: the z of the application, which processVertex has multiplied by w
        write32 at 0x02000006L               // rcp r0.x, v0.w
        write32 (at + 4L) 0x80010000L
        write32 (at + 8L) 0x90FF0000L
        write32 (at + 12L) 0x03000005L       // mul o11.x, v0.z, r0.x
        write32 (at + 16L) FogDepthOutput
        write32 (at + 20L) 0x90AA0000L
        write32 (at + 24L) 0x80000000L
        at + 28L
    elif rangeFog d then
        // The length as x * rsq(x), not rcp(rsq(x)), so that zero stays zero
        write32 at 0x03000008L               // dp3 r0.x, r0, r0
        write32 (at + 4L) 0x80010000L
        write32 (at + 8L) 0x80E40000L
        write32 (at + 12L) 0x80E40000L
        write32 (at + 16L) 0x02000007L       // rsq r0.y, r0.x
        write32 (at + 20L) 0x80020000L
        write32 (at + 24L) 0x80000000L
        write32 (at + 28L) 0x03000005L       // mul o11.x, r0.x, r0.y
        write32 (at + 32L) FogDepthOutput
        write32 (at + 36L) 0x80000000L
        write32 (at + 40L) 0x80550000L
        at + 44L
    elif vertexFog d = 0L && affineProjection d then
        write32 at 0x03000009L               // dp4 o11.x, r0, c6
        write32 (at + 4L) FogDepthOutput
        write32 (at + 8L) 0x80E40000L
        write32 (at + 12L) 0xA0E40006L
        at + 16L
    else
        write32 at 0x02000023L               // abs o11.x, r0.z
        write32 (at + 4L) FogDepthOutput
        write32 (at + 8L) 0x80AA0000L
        at + 12L

/// Write the vertex shader at EStageCode, with `count` registers on each side, and return its size.
/// Its instructions for the position are those of ETransformCode, or of EVertexCode if the GPU does not
/// transform, so that positions agree with other fixed-function draws to the last bit. With all 11
/// registers it has 106 tokens: the version, 22 declarations, 8 for the position, 10 MOVs and the end.
/// With 4, the most that enginePrepareFixed asks for, it has 43. Table or vertex fog adds at most 14, for
/// the declaration and the instructions of its depth: 120 or 57.
let writeLinkedVertex (e: int64) (d: int64) (inputs: int64) (count: int64) : int64 =
    let code = e + EStageCode
    let transforms = gpuTransforms d
    let fogDepth = fixedFog d <> 0L
    write32 code 0xFFFE0300L
    let outputsAt = writeLinkedDeclarations (code + 4L) inputs 0x900F0000L
    let declared = writeLinkedDeclarations outputsAt inputs 0xE00F0000L
    let positionAt = if fogDepth then writeDeclaration declared 0x8000000BL FogDepthOutput else declared // dcl_fog
    // Both templates have 76 bytes of version and declarations, then two M4X4 or one MOV.
    let positionBytes = if transforms then 32L else 12L
    move positionAt (e + (if transforms then ETransformCode else EVertexCode) + 76L) positionBytes
    let positioned = positionAt + positionBytes
    let mutable at = if fogDepth then writeFogDepth positioned d transforms else positioned
    let mutable register = 1L
    while register < count do
        write32 at 0x02000001L // mov on, vn
        write32 (at + 4L) (0xE00F0000L ||| register)
        write32 (at + 8L) (0x90E40000L ||| register)
        at <- at + 12L
        register <- register + 1L
    write32 at 0xFFFFL
    put e EShaderGen (get e EShaderGen + 1L)
    at + 4L - code

/// Tell D3d9.fs what the pixel shader reads besides position and diffuse color, and write the vertex
/// shader for all packets of the draw. The FVF is already that of the draw. Without any such inputs the
/// vertices are untextured ones, which the shader takes too.
let linkVertices (e: int64) (d: int64) (inputs: int64) : unit =
    let count = locateAttributes e (get d Fvf) inputs
    put e EAttributes (countTriangles Capacity (VertexBytes + count * AttributeBytes))
    put d TexOffset (e + EAttributes)
    put d TexChannels count
    put d Textured (if count = 0L then 0L else LinkedVertices)
    put e ELinkedCodeBytes (writeLinkedVertex e d inputs (count + 2L))

/// Give a packet of the draw the vertex shader of linkVertices.
let useLinkedVertices (e: int64) (d: int64) (p: int64) : unit =
    put p PVertexShader (e + EStageCode)
    put p PVertexShaderBytes (get e ELinkedCodeBytes)
    put p PInputCount (get d PacketStride >>> 4) // All are float4.
    put p PInputLocations (e + ELinkedLocations)

/// Prepare what the application's pixel shader reads, whatever the texture stages say. With fog but no
/// mode in effect, the vertices also pass on any specular color, whose alpha is the factor, even if the
/// shader does not declare it. Only ps_2_0 shaders come here, so fog applies to all of them.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCorePrepareFixedVertex")>]
let enginePrepareFixedVertex (e: int64) (d: int64) (inputs: int64) : int =
    let status = engineValidateFixedVertex inputs
    if status >= 0 then
        let fog = fogEnabled d
        let mode = fixedFog d
        let needsAlpha = fog && mode = 0L && hasSpecularColor d
        linkVertices e d (if needsAlpha then inputs ||| SpecularInput else inputs)
        if fog then writeProgramFog e d mode
    status

/// Draw the packet that D3d9.fs left at Frame with the vertex shader of enginePrepareFixedVertex and the
/// pixel shader fields of `source`.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreDrawFixedPixelShader")>]
let engineDrawFixedPixelShader (e: int64) (d: int64) (source: int64) : int =
    if source = 0L then InvalidCall
    elif get source PPixelShader = 0L then NotAvailable
    else
        let p = e + EPacket
        beginFixedPacket e d (gpuTransforms d)
        useLinkedVertices e d p
        put p PPixelShader (get source PPixelShader)
        put p PPixelShaderBytes (get source PPixelShaderBytes)
        put p PPixelConstants (get source PPixelConstants)
        put p PPixelConstantUsed (get source PPixelConstantUsed)
        put p PColorMask (get source PColorMask)
        put p PSamplerMask (get source PSamplerMask)
        let mode = fixedFog d
        let key =
            if not (fogsProgram d (get source PPixelShader)) then alphaKey d
            elif mode <> 0L then tableFogKey d mode
            else programFogKey d (if hasSpecularColor d then SelectSpecular else SelectNoFactor)
        renderPacket e d p key false

/// Draw an application's packet. Without a pixel shader, it gets the one for the texture stages that
/// enginePrepareFixedPixel has accepted, which needs a vs_2_0 shader. The packet itself stays as it is.
/// Only table fog has a mode here: a vertex shader makes FOGVERTEXMODE irrelevant.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreDraw")>]
let engineDraw (e: int64) (d: int64) (p: int64) : int =
    if p = 0L || get p PVertexShader = 0L then renderPacket e d p (alphaKey d) false
    elif get p PPixelShader <> 0L then
        if fogsProgram d (get p PPixelShader) then
            let mode = tableFog d
            writeProgramFog e d mode
            let key =
                if mode <> 0L then tableFogKey d mode
                elif (boundVertexOutputs () &&& FogInput) <> 0L then programFogKey d SelectOutput
                else programFogKey d SelectNoFactor
            renderPacket e d p key false
        else renderPacket e d p (alphaKey d) false
    elif read32 (get p PVertexShader) <> 0xFFFE0200L then NotAvailable
    else
        let linked = e + ELinkedPacket
        let code = e + EStageCode
        let available = get e ELinkedInputs
        let mode = tableFog d
        let table = mode <> 0L
        let fog =
            if table || not (fogEnabled d) then NoFog
            elif (available &&& FogInput) <> 0L then OutputFog
            else FullFog
        let inputs =
            if specularEnabled d && fog <> FullFog then available else available - (available &&& SpecularInput)
        move linked p PacketBytes
        put linked PPixelShader code
        put linked PPixelShaderBytes (writeLinkedPixel e code inputs fog)
        if table then writeProgramFog e d mode
        elif fog <> NoFog then
            writeFogColor e d EFogColor
            useFogColor e linked
        if coordinateSet inputs < 8L then put linked PSamplerMask (get p PSamplerMask ||| 1L)
        renderPacket e d linked (if table then tableFogKey d mode else alphaKey d) false

// --- no application shader -------------------------------------------------------

/// Set Textured for the next draw, and what depends on it. If fixedStatus fails, NotAvailable, and
/// nothing changes. Only with fog, or if SPECULARENABLE is on and the vertices have a specular color,
/// does the draw need shaders of its own, which this writes for all of its packets.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCorePrepareFixed")>]
let enginePrepareFixed (e: int64) (d: int64) (bound: int64) : int =
    let combine = fixedStatus e bound
    let fog = fogEnabled d
    let adds = specularEnabled d && (get d Fvf &&& 0x80L) <> 0L // D3DFVF_SPECULAR
    if combine < 0 then NotAvailable
    elif adds || fog then
        put e ECombine (int64 combine)
        let inputs = combineInputs e (int64 combine)
        let mode = fixedFog d
        let distance = mode <> 0L
        // With fog but no mode in effect the vertices always have a specular color, zero if the FVF lacks
        // it. So there is at least one attribute, without which the draw would not be one of
        // LinkedVertices. engineDrawFixed knows draws with table or vertex fog without that.
        linkVertices e d (if adds || not distance then inputs ||| SpecularInput else inputs)
        let kind = if distance || not fog then NoFog elif (get d Fvf &&& 0x80L) <> 0L then VertexFog else FullFog
        // At most 4 registers, so both shaders fit: see EStageCode.
        let code = e + EStageCode + get e ELinkedCodeBytes
        put e (ELinkedPacket + PPixelShaderBytes)
            (writeLinkedPixel e code (if adds then inputs ||| SpecularInput else inputs) kind)
        if distance then writeProgramFog e d mode
        elif fog then writeFogColor e d EFogColor
        Ok
    elif combine = 0 then
        put d Textured 0L
        Ok
    else
        selectCoordinates d (stageState e 0L StageTexCoordIndex)
        put e ECombine (int64 combine)
        put d Textured SampledVertices
        Ok

/// Draw the packet that D3d9.fs left at Frame: a step of a draw, or if `clearing` of a clear, which is
/// never textured or alpha tested. Like the fixed shaders for RGIR, the tokens take +Y up: the worker
/// negates y. Vertices of clears and pretransformed ones are in clip space. The GPU transforms all others.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreDrawFixed")>]
let engineDrawFixed (e: int64) (d: int64) (clearing: int64) : int =
    let p = e + EPacket
    let transforms = clearing = 0L && gpuTransforms d
    beginFixedPacket e d transforms
    // Textured is that of the last draw, so it says nothing about a clear. The stride does not tell the
    // kinds of vertices apart: with only the specular color it is TexturedBytes too. Table and vertex
    // fog always have the shaders of enginePrepareFixed, even if the vertices are untextured ones.
    let mode = if clearing <> 0L then 0L else fixedFog d
    if mode <> 0L || (clearing = 0L && get d Textured = LinkedVertices) then
        useLinkedVertices e d p
        put p PPixelShader (e + EStageCode + get e ELinkedCodeBytes)
        put p PPixelShaderBytes (get e (ELinkedPacket + PPixelShaderBytes))
        put p PSamplerMask (flag (get e ECombine <> 0L))
        if fogEnabled d && mode = 0L then useFogColor e p
    elif get d PacketStride = TexturedBytes then
        put p PVertexShader (e + (if transforms then ETransformCode else EVertexCode))
        put p PVertexShaderBytes (if transforms then TransformCodeBytes else VertexCodeBytes)
        put p PPixelShader (e + EPixelCode)
        put p PPixelShaderBytes (writePixelCode e)
        put p PInputCount 3L
        put p PInputLocations (e + ELocations)
        put p PSamplerMask 1L
    elif transforms then
        put p PVertexShader (e + EPlainTransformCode)
        put p PVertexShaderBytes PlainTransformCodeBytes
        put p PPixelShader (e + EPlainCode)
        put p PPixelShaderBytes PlainCodeBytes
        put p PInputCount 2L
        put p PInputLocations (e + ELocations)
    let key = if clearing <> 0L then 0L elif mode <> 0L then tableFogKey d mode else alphaKey d
    renderPacket e d p key (clearing <> 0L)

// --- clears --------------------------------------------------------------------

/// One corner of the viewport, given as clip coordinates.
let quadCorner (at: int64) (x: int64) (y: int64) (z: int64) (fill: int64) : unit =
    write32 at x
    write32 (at + 4L) y
    write32 (at + 8L) z
    write32 (at + 12L) One32
    writeColor at fill

/// Clear the part of the viewport inside EClip with a draw: a pass can only clear all of its
/// target. This keeps stencil, which the pass loads and stores.
let clearView (e: int64) (d: int64) (flags: int64) (fill: int64) (z: int64) : int =
    let minus = 0xBF800000L
    let quad = e + EQuad
    quadCorner quad minus One32 z fill
    quadCorner (quad + 32L) One32 One32 z fill
    quadCorner (quad + 64L) minus minus z fill
    quadCorner (quad + 96L) minus minus z fill
    quadCorner (quad + 128L) One32 One32 z fill
    quadCorner (quad + 160L) One32 minus z fill
    let p = e + EPacket
    clearPacket p
    put p PVertices quad
    put p PVertexBytes 192L
    put p PVertexCount 6L
    setView e d 0L 0L One32
    // No culling or blending; depth is ALWAYS with writes.
    let color = if (flags &&& 1L) <> 0L then 15L <<< 7 else 0L
    let state = if (flags &&& 2L) <> 0L then color ||| (8L <<< 2) ||| (1L <<< 6) else color
    finishClear e (clearSecond e p color 3L (drawPacket e p state 0L 3L 0L))

/// Is D24S8 bound?
let stencilBound (e: int64) : bool = getDepthFormat (e + EDepthFormat) >= 0L && hasStencil e

/// Only a pass can clear stencil, so does the clear cover all of the target, or nothing because
/// the scissor is empty? This uses the target size in State, because TexTargets may already
/// create or upload objects.
let stencilClearable (e: int64) (d: int64) : bool =
    let width = get d TargetWidth
    let height = get d TargetHeight
    not (prepareClip e width height) || coversTarget e d width height

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreClear")>]
let engineClear (e: int64) (d: int64) (flags: int64) (fill: int64) (depth: int64) (stencil: int64) : int =
    let z = if depth = 0x80000000L then 0L else depth
    let clearsDepth = (flags &&& 2L) <> 0L
    let clearsStencil = (flags &&& 4L) <> 0L
    // Clears are done in order, so an earlier one goes too.
    let flushed = flushAll e false 0L
    if flushed < 0 then flushed
    elif flags < 1L || flags > 7L || (clearsDepth && not (unit32 z)) ||
       (clearsStencil && not (stencilBound e)) then InvalidCall
    elif clearsStencil && not (stencilClearable e d) then NotAvailable
    else
        let targets = resolveTargets e
        let attached = clearsDepth || clearsStencil
        if targets < 0 then targets
        elif not (viewInTarget e d) || (attached && get e ETargetDepth = 0L) then InvalidCall
        elif not (prepareClip e (get e ETargetWidth) (get e ETargetHeight)) then Ok
        elif not (coversTarget e d (get e ETargetWidth) (get e ETargetHeight)) then
            // A draw cannot clear stencil. stencilClearable has already refused this.
            if clearsStencil then NotAvailable else clearView e d flags fill z
        else
            // The next batch does it, or else flushClear. Both run after other state may have changed.
            put e CColor (get e ETargetColor)
            put e CSecond (if (flags &&& 1L) <> 0L then get e ETargetSecond else 0L)
            put e CDepth (if attached then get e ETargetDepth else 0L)
            put e CDepthFormat (read32 (e + EDepthFormat))
            put e CFill fill
            put e CZ (if clearsDepth then z else One32)
            put e CStencil (if clearsStencil then stencil &&& 255L else -1L)
            put e CFlags flags
            Ok

// --- lifetime ------------------------------------------------------------------

let destroyTargets (e: int64) : unit =
    destroyField e 0x0009 EColorView // DestroyTextureView
    destroyField e 0x0006 EColor // DestroyTexture
    destroyField e 0x0009 EDepthView
    destroyField e 0x0006 EDepth
    put e EWidth 0L
    put e EHeight 0L

/// Destroy all kept geometry, which frees its cache slots.
let destroyGeometry (e: int64) : unit =
    let geometry = get e EGeometry
    let mutable i = 0L
    while geometry <> 0L && i < Programs.GeometrySlots do
        let entry = Programs.geometryAt geometry i
        let handle = get entry GeometryHandle
        if handle <> 0L then
            handleCommand e 0x0002 handle // DestroyBuffer
            put entry GeometryHandle 0L
        i <- i + 1L

/// Replace the default targets. Their contents start out as black, the far plane and stencil
/// zero. `depthFormat` is a D3DFORMAT, or 0 for no depth.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreReset")>]
let engineReset (e: int64) (width: int64) (height: int64) (depthFormat: int64) : int =
    resetStages e
    resetLinkedLocations e
    // What is pending is for targets that are about to go. If it fails, that is no reason not to reset.
    flushAll e false 0L |> ignore
    if width < 1L || height < 1L || width > MaxTargetExtent || height > MaxTargetExtent then InvalidCall
    else
        start e
        put e EShaderGen (get e EShaderGen + 1L)
        put e ELastPipeEntry 0L
        put e EPassSecond 0L
        destroyGeometry e
        destroyTargets e
        createTexture e EColor EColorView width height 2L 19L // BGRA8Unorm; CopySrc ||| CopyDst ||| RenderAttachment
        write32 (e + EDepthFormat) depthFormat
        if depthFormat <> 0L then
            // Depth24PlusStencil8 or Depth32Float; RenderAttachment
            createTexture e EDepth EDepthView width height (if hasStencil e then 11L else 10L) 16L
        put e EWidth width
        put e EHeight height
        // The envelope header names the presented texture with 32 bits.
        if get e EColor > 0xFFFFFFFFL then put e EFailed 1L
        beginPass e (get e EColorView) 1L 0xFF000000L (get e EDepthView) 1L One32 0L
        endPass e
        send e 0L

/// Show the default color target, in the batch of the pending draws or clear if there are any.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCorePresent")>]
let enginePresent (e: int64) : int =
    let color = get e EColor
    if color = 0L then
        let flushed = flushAll e false 0L
        if flushed < 0 then flushed else InvalidCall
    elif get e BOpen <> 0L || get e CFlags <> 0L then flushAll e true color
    else
        start e
        send e color

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreShutdown")>]
let engineShutdown (e: int64) : int =
    flushAll e false 0L |> ignore
    start e
    destroyGeometry e
    destroyTargets e
    destroyField e 0x0009 ENullView
    destroyField e 0x0006 ENullTexture
    destroyField e 0x000B ENullSampler // DestroySampler
    destroyField e 0x000D EFixedVertex // DestroyShaderModule
    destroyField e 0x000D EFixedPixel
    let mutable i = 0L
    while i < PipelineSlots do
        let entry = get e EPipelines + i * EntryStride
        if get entry 0L <> 0L then
            handleCommand e 0x0013 (get entry 0L) // DestroyRenderPipeline
            if get entry EntryLayout <> 0L then handleCommand e 0x000F (get entry EntryLayout)
            put entry 0L 0L
        i <- i + 1L
    i <- 0L
    while i < ShaderSlots do
        let entry = get e EShaders + i * ShaderStride
        if get entry 0L <> 0L then
            handleCommand e 0x000D (get entry 0L)
            put entry 0L 0L
        i <- i + 1L
    invalidateEngineCaches e
    if get e ECommands = 0L then Ok else send e 0L
