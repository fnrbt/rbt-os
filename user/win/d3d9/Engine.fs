/// Synchronous Direct3D 9 rendering: every clear and draw is a Render/1 batch of its own, and
/// presenting is a separate batch that renders nothing.
///
/// Commands are encoded as they are issued, as in ../d3d11/D3dStream.fs; opcodes and field
/// orders are those of Rbt.Gpu.Render.Codec. engine.c owns the storage: `e` is the address of
/// struct Engine there, `d` that of struct State in d3d9.c, and `p` a struct ProgramPacket.
///
/// Shaders and pipelines are cached by content. The buffer and bind group of a draw are
/// destroyed by the batch that uses them. The provider wants handles in increasing order, so
/// code that may allocate handles elsewhere (TexTargets, TexPrepare) runs before a batch starts.
module Engine

open D3d9

[<CompilerIntrinsic("ptr_write16")>]
let ptrWrite16 (address: int64) (value: int) : unit = ()

// Bridges in engine.c. HRESULTs arrive sign-extended.
[<CompilerIntrinsic("win64:EngineSend")>]
let sendFrame (data: int64) (bytes: int64) : int64 = 0L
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
/// u64[16] each
[<Literal>]
let EViews = 256L
[<Literal>]
let ESamplers = 384L
/// struct ProgramPacket and the vertices of a partial clear
[<Literal>]
let EPacket = 512L
[<Literal>]
let EQuad = 632L
/// u32[8][33]: texture stage states, by stage and D3DTEXTURESTAGESTATETYPE
[<Literal>]
let EStages = 824L
/// How the current draw combines texture and diffuse: color, then alpha in bits 4 to 7. Each
/// is one operand, or two to multiply, in two bits each.
[<Literal>]
let ECombine = 1880L
/// u32[4]: the vertex locations 0, 1 and 2
[<Literal>]
let ELocations = 1888L
/// Shader model 3 tokens for textured fixed-function draws, and their sizes. The pixel shader
/// is complete up to its combining instructions.
[<Literal>]
let EVertexCode = 1904L
[<Literal>]
let VertexCodeBytes = 116L
[<Literal>]
let EPixelCode = 2020L
[<Literal>]
let PixelPrefixBytes = 56L
/// u32 D3DFORMAT of the current operation's depth target
[<Literal>]
let EDepthFormat = 2112L
/// RECT as the application set it
[<Literal>]
let EScissor = 2116L
/// u32 x, y, width, height of the scissor of the current draw or clear. Zero width means there
/// is none.
[<Literal>]
let EClip = 2132L
/// Shader model 3 tokens of the pixel shader for untextured draws that the GPU transforms or that
/// have an alpha test
[<Literal>]
let EPlainCode = 2148L
[<Literal>]
let PlainCodeBytes = 32L
/// Shader model 3 tokens of the vertex shaders that transform, for textured and untextured draws
[<Literal>]
let ETransformCode = 2180L
[<Literal>]
let TransformCodeBytes = 136L
[<Literal>]
let EPlainTransformCode = 2316L
[<Literal>]
let PlainTransformCodeBytes = 100L
/// u32 D3DFORMAT of the current operation's color target, and so of render target 1
[<Literal>]
let EColorFormat = 2416L
/// Render target 1 of the current operation, or 0. It has the size and format of ETargetColor.
[<Literal>]
let ETargetSecond = 2424L
/// The view that beginPass attaches as the second color target, or 0: ETargetSecond while a pass
/// clears both, or draws with a shader that writes both.
[<Literal>]
let EPassSecond = 2432L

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
let ShaderSlots = 64L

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
let PipelineSlots = 64L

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
[<Literal>]
let PSamplerMask = 88L
[<Literal>]
let PVertexConstantUsed = 96L
[<Literal>]
let PPixelConstantUsed = 104L
[<Literal>]
let PColorMask = 112L
[<Literal>]
let PacketBytes = 120L

// --- limits --------------------------------------------------------------------

[<Literal>]
let FrameCapacity = 131072L
/// Commands start after a header with one grant length. A batch without a grant is sent from
/// offset 4, so its shorter header ends at the same place.
[<Literal>]
let StreamAt = 20L
[<Literal>]
let CommandsAt = 32L
/// Largest buffer of a draw: the graphics service allows vertex buffers no more than this
/// (RENDER_MAX_VERTEX_BYTES). Longer draws become several batches, in order.
[<Literal>]
let MaxDrawBuffer = 65536L
/// More than the commands of one draw, without its shaders.
[<Literal>]
let DrawCommandRoom = 4096L
/// Shader command without the tokens
[<Literal>]
let ShaderOverhead = 32L
/// What precedes the tokens of a pixel shader with an alpha test: AlphaMagic, D3DCMPFUNC and
/// reference value, 32 bits each. The worker compiles the test into the module.
[<Literal>]
let AlphaPrefixBytes = 12L
/// "RD9A"
[<Literal>]
let AlphaMagic = 0x41394452L
[<Literal>]
let MaxPacketVertexBytes = 1048576L
[<Literal>]
let VertexConstantBytes = 4096L
[<Literal>]
let PixelConstantBytes = 3584L
/// c0 to c7, all that the engine's own vertex shaders read
[<Literal>]
let TransformBytes = 128L
/// The pixel constants take this much of the buffer. They follow the 4096 bytes of a program's
/// vertex constants, if any, so uniform offsets are aligned.
[<Literal>]
let ConstantStride = 4096L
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

let start (e: int64) : unit =
    put e EUsed CommandsAt
    put e ECommands 0L
    put e EFirst 0L
    put e EFailed 0L

/// Address of the next `count` bytes, or 0 if they do not fit.
let reserve (e: int64) (count: int64) : int64 =
    let used = get e EUsed
    if get e EFailed <> 0L || used + count > FrameCapacity then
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

let forgetField (e: int64) (field: int64) (first: int64) : unit =
    if get e field >= first then put e field 0L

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

/// Send the batch, with the `grant` bytes that the caller wrote after the commands, and start
/// another. `present` is a texture to show, or 0.
let send (e: int64) (grant: int64) (present: int64) : int =
    let frame = get e EFrame
    let used = get e EUsed
    let mutable finish = used + grant
    if get e EFailed <> 0L || finish + 3L > FrameCapacity then
        forget e
        start e
        OutOfVideoMemory
    else
        let header = if grant > 0L then frame else frame + 4L
        write32 header EnvelopeMagic
        write32 (header + 4L) (used - StreamAt)
        write32 (header + 8L) (flag (grant > 0L))
        write32 (header + 12L) present
        if grant > 0L then write32 (header + 16L) grant
        write32 (frame + StreamAt) 0x53434752L // "RGCS"
        write32 (frame + StreamAt + 4L) 1L // Version 1, no flags
        write32 (frame + StreamAt + 8L) (get e ECommands)
        while (finish &&& 3L) <> 0L do
            ptrWrite8 (frame + finish) 0
            finish <- finish + 1L
        let result = sendFrame header (frame + finish - header)
        if result < 0L then forget e
        start e
        if result < 0L then int result else Ok

/// Make room for `bytes` more, if necessary by sending what there is. Only between commands
/// that are outside an encoder.
let ensureRoom (e: int64) (bytes: int64) : int =
    if get e EUsed + bytes <= FrameCapacity then Ok
    elif get e ECommands = 0L || CommandsAt + bytes > FrameCapacity then OutOfVideoMemory
    else send e 0L 0L

// --- objects -------------------------------------------------------------------

/// Destroy the object in a field, if any.
let destroyField (e: int64) (opcode: int) (field: int64) : unit =
    let handle = get e field
    if handle <> 0L then
        handleCommand e opcode handle
        put e field 0L

/// Create a single-level 2D texture and a view of it, stored in two fields.
let createTexture (e: int64) (field: int64) (viewField: int64) (width: int64) (height: int64)
                  (format: int64) (usage: int64) : unit =
    let texture = newHandle e
    put e field texture
    handleCommand e 0x0005 texture // CreateTexture
    emit32 e width
    emit32 e height
    emit32 e 1L
    emit32 e 1L
    emit8 e 1L // D2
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
    emit32 e 1L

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

let endPass (e: int64) : unit =
    command e 0x0105 // EndRenderPass
    let commands = newHandle e
    handleCommand e 0x0102 commands // Finish
    command e 0x0301 // Submit
    emit32 e 1L
    emit64 e commands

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

/// Is this a complete shader for the stage whose version token starts with `kind`?
let validTokens (data: int64) (bytes: int64) (kind: int64) : bool =
    data <> 0L && bytes >= 8L && (bytes &&& 3L) = 0L && bytes <= FrameCapacity - CommandsAt - ShaderOverhead &&
    (read32 data >>> 16) = kind && read32 (data + bytes - 4L) = 0xFFFFL

/// The alpha test of draws: D3DCMPFUNC, then the reference value from bit 4. 0 means it is off,
/// since no D3DCMPFUNC is 0.
let alphaKey (d: int64) : int64 =
    if get d AlphaTest = 0L then 0L
    else read32 (d + InertStates + 100L) ||| (read32 (d + InertStates + 96L) <<< 4) // ALPHAFUNC, ALPHAREF

/// The provider's module for these tokens, or 0 with EStatus set. `alpha` is the alphaKey to
/// compile into a pixel shader, and 0 for a vertex shader. `keep` is a module that the draw also
/// needs. The application may reuse the memory of a released shader, so entries are identified
/// by their contents: two 64-bit hashes, the length and the alpha key.
let prepareShader (e: int64) (data: int64) (bytes: int64) (alpha: int64) (keep: int64) : int64 =
    let size = bytes ||| (alpha <<< 32)
    let a = hashWords data bytes 0x4BF29CE484222325L 0x00000100000001B3L
    let b = hashWords data bytes 0x1656667B19E3779FL 0x1E3779B185EBCA87L
    let table = get e EShaders
    let mutable found = 0L
    let mutable i = 0L
    while found = 0L && i < ShaderSlots do
        let entry = table + i * ShaderStride
        if get entry ShaderBytes = size && get entry ShaderHashA = a && get entry ShaderHashB = b then
            found <- get entry 0L
        i <- i + 1L
    if found <> 0L then found
    else
        let payload = if alpha = 0L then bytes else AlphaPrefixBytes + bytes
        let room = ensureRoom e (payload + ShaderOverhead)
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
                emit32 e (alpha >>> 4)
            let target = reserve e bytes
            if target <> 0L then move target data bytes
            emit32 e 0L
            put entry 0L shader
            put entry ShaderBytes size
            put entry ShaderHashA a
            put entry ShaderHashB b
            shader

// --- pipelines -----------------------------------------------------------------

// State key: cull tag 2 bits, D3DCMPFUNC 4 (0 = no depth state), depth write 1, color mask 4,
// blending 1, source factor tag 4, destination factor tag 4, operation tag 3, D24S8 depth 1,
// A16B16G16R16F target 1, two color targets 1. drawPacket adds the last three, D24S8 only with
// depth state. Two targets have the same format, blending and color mask.
//
// Inputs key: vertex locations 16 bits, samplers 16, vertex constants 1, pixel constants 1,
// vertex constants are only TransformBytes 1. The last never occurs with pixel constants.
// Locations ascend and are all float4, so their set determines the vertex layout.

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

let samplersOf (inputs: int64) : int64 = (inputs >>> 16) &&& 0xFFFFL
let bindingCount (inputs: int64) : int64 = 2L * countBits (samplersOf inputs) + bit inputs 32L + bit inputs 33L

/// Size of the vertex constants, which are at the start of a draw's buffer
let vertexConstantSize (inputs: int64) : int64 =
    if bit inputs 32L = 0L then 0L
    elif bit inputs 34L <> 0L then TransformBytes
    else VertexConstantBytes

/// Offset of the vertices in a draw's buffer. It only needs the alignment of a float.
let verticesOffset (inputs: int64) : int64 = vertexConstantSize inputs + bit inputs 33L * ConstantStride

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
    while i < 16L do
        if bit samplers i <> 0L then
            emitLayoutEntry e (8L + i) 2L 3L // Fragment, SampledTexture
            emitLayoutEntry e (136L + i) 2L 2L // Fragment, Sampler
        i <- i + 1L
    if bit inputs 32L <> 0L then emitLayoutEntry e 152L 1L 0L // Vertex, UniformBuffer
    if bit inputs 33L <> 0L then emitLayoutEntry e 153L 2L 0L // Fragment, UniformBuffer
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

let createPipeline (e: int64) (layout: int64) (vertex: int64) (pixel: int64) (state: int64) (inputs: int64) : int64 =
    let pipeline = newHandle e
    let locations = inputs &&& 0xFFFFL
    let count = countBits locations
    handleCommand e 0x0012 pipeline // CreateRenderPipeline
    if layout = 0L then emit32 e 0L
    else
        emit32 e 1L
        emit64 e layout
    emit64 e vertex
    emitMain e
    emit32 e 1L // One vertex buffer
    emit64 e (count * 16L)
    emit8 e 0L // Per vertex
    emit32 e count
    let mutable offset = 0L
    let mutable i = 0L
    while i < 16L do
        if bit locations i <> 0L then
            emit8 e 3L // Float32x4
            emit64 e offset
            emit32 e i
            offset <- offset + 16L
        i <- i + 1L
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

/// Set EPipeline and ELayout, which is 0 if nothing is bound.
let preparePipeline (e: int64) (vertex: int64) (pixel: int64) (state: int64) (inputs: int64) : unit =
    let table = get e EPipelines
    let mutable found = 0L
    let mutable i = 0L
    while found = 0L && i < PipelineSlots do
        let entry = table + i * EntryStride
        if get entry 0L <> 0L && get entry EntryVertex = vertex && get entry EntryPixel = pixel &&
           get entry EntryState = state && get entry EntryInputs = inputs then found <- entry
        i <- i + 1L
    if found = 0L then
        let slot = get e ENextPipeline
        put e ENextPipeline ((slot + 1L) &&& (PipelineSlots - 1L))
        found <- table + slot * EntryStride
        if get found 0L <> 0L then
            handleCommand e 0x0013 (get found 0L) // DestroyRenderPipeline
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
    put e EPipeline (get found 0L)
    put e ELayout (get found EntryLayout)

// --- targets -------------------------------------------------------------------

/// Set the ETarget fields from TexTargets, EDepthFormat and EColorFormat. Call it before the
/// batch has any handles. Passes then have one color target until EPassSecond is set.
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

let createGroup (e: int64) (buffer: int64) (inputs: int64) : int64 =
    let group = newHandle e
    handleCommand e 0x0010 group // CreateBindGroup
    emit64 e (get e ELayout)
    emit32 e (bindingCount inputs)
    let samplers = samplersOf inputs
    let mutable i = 0L
    while i < 16L do
        if bit samplers i <> 0L then
            emit32 e (8L + i)
            emit8 e 2L // TextureViewBinding
            emit64 e (get e (EViews + i * 8L))
            emit32 e (136L + i)
            emit8 e 1L // SamplerBinding
            emit64 e (get e (ESamplers + i * 8L))
        i <- i + 1L
    let vertexSize = vertexConstantSize inputs
    if vertexSize <> 0L then emitBufferEntry e 152L buffer 0L vertexSize
    if bit inputs 33L <> 0L then emitBufferEntry e 153L buffer vertexSize PixelConstantBytes
    emit32 e 0L
    group

/// Render some of a packet's vertices in one batch. Its only grant fills one buffer: vertex
/// constants, pixel constants, then vertices.
let drawChunk (e: int64) (p: int64) (inputs: int64) (depth: int64) (first: int64) (count: int64) (stride: int64) : int =
    let pixelAt = vertexConstantSize inputs
    let verticesAt = verticesOffset inputs
    let size = verticesAt + count * stride
    let room = ensureRoom e (DrawCommandRoom + size)
    if room < 0 then room
    else
        let buffer = newHandle e
        handleCommand e 0x0001 buffer // CreateBuffer
        emit64 e size
        emit32 e 26L // CopyDst ||| Vertex ||| Uniform
        emit32 e 0L
        handleCommand e 0x0003 buffer // WriteBuffer
        emit64 e 0L
        emit32 e 0L
        let group = if get e ELayout = 0L then 0L else createGroup e buffer inputs
        beginPass e (get e ETargetColor) 0L 0L depth 0L One32 (-1L)
        handleCommand e 0x0201 (get e EPipeline) // SetRenderPipeline
        if group <> 0L then
            command e 0x0203 // SetBindGroup
            emit32 e 0L
            emit64 e group
        command e 0x0204 // SetVertexBuffer
        emit32 e 0L
        emit64 e buffer
        emit64 e verticesAt
        command e 0x0206 // SetViewport
        let mutable i = 0L
        while i < 6L do
            emit32 e (read32 (e + EView + i * 4L))
            i <- i + 1L
        if read32 (e + EClip + 8L) <> 0L then
            command e 0x0207 // SetScissorRect
            i <- 0L
            while i < 4L do
                emit32 e (read32 (e + EClip + i * 4L))
                i <- i + 1L
        command e 0x020A // Draw
        emit32 e count
        emit32 e 1L
        emit32 e 0L
        emit32 e 0L
        endPass e
        if group <> 0L then handleCommand e 0x0011 group // DestroyBindGroup
        handleCommand e 0x0002 buffer // DestroyBuffer
        let used = get e EUsed
        if get e EFailed = 0L && used + size <= FrameCapacity then
            let grant = get e EFrame + used
            if pixelAt <> 0L then move grant (get p PVertexConstants) pixelAt
            if bit inputs 33L <> 0L then
                move (grant + pixelAt) (get p PPixelConstants) PixelConstantBytes
                let mutable at = grant + pixelAt + PixelConstantBytes
                while at < grant + verticesAt do
                    ptrWrite64 at 0L
                    at <- at + 8L
            move (grant + verticesAt) (get p PVertices + first * stride) (count * stride)
        send e size 0L

/// Render a valid packet with the prepared targets, textures, viewport and clip. `alpha` is an
/// alphaKey, or 0 for a clear.
let drawPacket (e: int64) (p: int64) (renderState: int64) (alpha: int64) (inputs: int64) : int =
    start e
    let usesDepth = ((renderState >>> 2) &&& 15L) <> 0L
    let depthState = if usesDepth && hasStencil e then renderState ||| (1L <<< 23) else renderState
    // The pass and the pipeline must agree on the color format.
    let hdr = read32 (e + EColorFormat) = FormatA16B16G16R16F
    let colorState = if hdr then depthState ||| (1L <<< 24) else depthState
    // So must the number of color targets.
    let state = if get e EPassSecond <> 0L then colorState ||| (1L <<< 25) else colorState
    let stride = countBits (inputs &&& 0xFFFFL) * 16L
    let fixedFunction = get p PVertexShader = 0L
    if fixedFunction then
        createFixedShader e EFixedVertex true
        if alpha = 0L then createFixedShader e EFixedPixel false
    let vertex =
        if fixedFunction then get e EFixedVertex
        else prepareShader e (get p PVertexShader) (get p PVertexShaderBytes) 0L 0L
    let pixel =
        if vertex = 0L then 0L
        elif not fixedFunction then prepareShader e (get p PPixelShader) (get p PPixelShaderBytes) alpha vertex
        elif alpha = 0L then get e EFixedPixel
        // The worker adds alpha tests to shader model 3 tokens only, not to RGIR.
        else prepareShader e (e + EPlainCode) PlainCodeBytes alpha 0L
    if vertex = 0L || pixel = 0L then int (get e EStatus)
    else
        let room = ensureRoom e DrawCommandRoom
        if room < 0 then room
        else
            preparePipeline e vertex pixel state inputs
            // The pass and the pipeline must agree on whether there is depth.
            let depth = if usesDepth then get e ETargetDepth else 0L
            let space = MaxDrawBuffer - verticesOffset inputs
            // Whole triangles per batch, counted without a variable divisor (see drawFits).
            let triangle = stride * 3L
            let mutable most = 0L
            let mutable bytes = triangle
            while bytes <= space do
                most <- most + 3L
                bytes <- bytes + triangle
            let count = get p PVertexCount
            let mutable first = 0L
            let mutable result = Ok
            while result = Ok && first < count do
                let n = least most (count - first)
                result <- drawChunk e p inputs depth first n stride
                first <- first + n
            result

/// The inputs key of a programmable packet, or -1 if the packet is invalid.
let packetInputs (p: int64) : int64 =
    let count = get p PInputCount
    let locations = get p PInputLocations
    let samplers = get p PSamplerMask
    let vertexConstants = flag (get p PVertexConstantUsed <> 0L)
    let pixelConstants = flag (get p PPixelConstantUsed <> 0L)
    if count < 1L || count > 16L || locations = 0L || (samplers &&& 0xFFFFL) <> samplers ||
       (vertexConstants <> 0L && get p PVertexConstants = 0L) ||
       (pixelConstants <> 0L && get p PPixelConstants = 0L) ||
       not (validTokens (get p PVertexShader) (get p PVertexShaderBytes) 0xFFFEL) ||
       not (validTokens (get p PPixelShader) (get p PPixelShaderBytes) 0xFFFFL) then -1L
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
        else mask ||| (samplers <<< 16) ||| (vertexConstants <<< 32) ||| (pixelConstants <<< 33)

/// Fill EViews and ESamplers. Zeros remain where the opaque black texture or the default
/// sampler must stand in; the result tells whether any do, or is a negative HRESULT.
let prepareTextures (e: int64) (samplers: int64) : int =
    let mutable result = 0
    let mutable i = 0L
    while result >= 0 && i < 16L do
        if bit samplers i <> 0L then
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
    start e
    prepareNull e
    let sent = if get e ECommands = 0L then Ok else send e 0L 0L
    if sent >= 0 then
        let mutable i = 0L
        while i < 16L do
            if bit samplers i <> 0L then
                if get e (EViews + i * 8L) = 0L then put e (EViews + i * 8L) (get e ENullView)
                if get e (ESamplers + i * 8L) = 0L then put e (ESamplers + i * 8L) (get e ENullSampler)
            i <- i + 1L
    sent

/// Can a pixel shader with this PColorMask draw to the resolved targets? The renderer has no way to
/// discard oC1, so render target 1 must be there. Its COLORWRITEENABLE1 has to be the default or
/// that of target 0, whose mask applies to both.
let checkSecond (e: int64) (d: int64) (colorMask: int64) : int =
    if (colorMask &&& 2L) = 0L then Ok
    else
        let mask = read32 (d + InertStates + 760L) // COLORWRITEENABLE1
        if get e ETargetSecond = 0L || (mask <> 15L && mask <> get d ColorWrite) then NotAvailable else Ok

/// Repeat the draw of a clear for render target 1, if there is one, after `first` cleared target 0.
/// `state` is only the color part of a state key: depth is already clear.
let clearSecond (e: int64) (p: int64) (state: int64) (inputs: int64) (first: int) : int =
    if first <> Ok || get e ETargetSecond = 0L || ((state >>> 7) &&& 15L) = 0L then first
    else
        put e ETargetColor (get e ETargetSecond)
        drawPacket e p state 0L inputs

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
        // Is this a packet of engineDrawFixed? They may come with the engine's own shaders.
        let own = p = e + EPacket
        let processed = fixedFunction || own
        if (vertex = 0L) <> (pixel = 0L) then NotAvailable
        elif fixedFunction && (get p PSamplerMask <> 0L || get p PVertexConstantUsed <> 0L ||
                               get p PPixelConstantUsed <> 0L) then NotAvailable
        else
            // Untextured fixed-function vertices are position and color, at locations 0 and 1.
            // The only constants of the engine's own shaders are the transforms.
            let transforms = if own && get p PVertexConstantUsed <> 0L then 1L <<< 34 else 0L
            let inputs = if fixedFunction then 3L else packetInputs p ||| transforms
            let stride = countBits (inputs &&& 0xFFFFL) * 16L
            if inputs < 0L || get p PVertices = 0L || count < 3L || count > MaxPacketVertexBytes || count % 3L <> 0L ||
               count * stride <> get p PVertexBytes || count * stride > MaxPacketVertexBytes then InvalidCall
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
                        let textures = prepareTextures e samplers
                        let ready = if textures > 0 then fillNull e samplers else textures
                        if ready < 0 then ready
                        else
                            // Direct3D 9 pixel centers are at integers, the renderer's at halves.
                            // D3d9.fs has already moved fixed-function vertices, or their projection.
                            // Pretransformed depth is final; the viewport's range does not apply.
                            let transformed = processed && get d Transformed <> 0L
                            setView e d (if processed then 0L else Half32)
                                (if transformed then 0L else get d MinZ) (if transformed then One32 else get d MaxZ)
                            let both = (get p PColorMask &&& 2L) <> 0L
                            if both then put e EPassSecond (get e ETargetSecond)
                            // Two targets share their factors. Destination alpha is one for both or neither,
                            // depending on the format, whichever of them is the default target.
                            let opaque =
                                if both then read32 (e + EColorFormat) = FormatX8R8G8B8
                                else get e ETargetColor = get e EColorView
                            let state = stateKey d depth opaque
                            let retained = not clearing && not depth && get e ETargetDepth <> 0L
                            let drawn = drawPacket e p (if retained then state ||| RetainDepth else state) alpha inputs
                            if clearing then clearSecond e p (stateKey d false opaque) inputs drawn else drawn

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreDraw")>]
let engineDraw (e: int64) (d: int64) (p: int64) : int = renderPacket e d p (alphaKey d) false

let clearPacket (p: int64) : unit =
    let mutable i = 0L
    while i < PacketBytes do
        put p i 0L
        i <- i + 8L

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

/// Set Textured for the next draw, and what depends on it. NotAvailable if the stage states ask
/// for anything but one texture, the diffuse color, or a product of the two.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCorePrepareFixed")>]
let enginePrepareFixed (e: int64) (d: int64) (bound: int64) : int =
    put d Textured 0L
    // This disables the whole stage, alpha included, and all later ones.
    if stageState e 0L StageColorOp = 1L then Ok
    elif stageState e 1L StageColorOp <> 1L || stageState e 0L StageResultArg <> 1L then NotAvailable
    else
        let color = stageCombine e StageColorOp
        let alpha = if stageState e 0L StageAlphaOp = 1L then Diffuse else stageCombine e StageAlphaOp
        if color = 0L || alpha = 0L then NotAvailable
        elif color = Diffuse && alpha = Diffuse then Ok
        elif bound = 0L then
            // A missing texture is white, so modulating leaves the diffuse color. Alpha also stays
            // diffuse where the default states select the texture's: untextured blending needs it.
            if (color = Diffuse || color = TexelDiffuse || color = DiffuseTexel) &&
               (alpha = Diffuse || alpha = Texel || alpha = TexelDiffuse || alpha = DiffuseTexel) then Ok
            else NotAvailable
        else
            // Neither generated nor transformed coordinates
            let set = stageState e 0L StageTexCoordIndex
            if set > 7L || stageState e 0L StageTransformFlags <> 0L then NotAvailable
            else
                selectCoordinates d set
                put e ECombine (color ||| (alpha <<< 4))
                put d Textured 1L
                Ok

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
    finish + 4L - code

/// Draw the packet that D3d9.fs left at Frame: a step of a draw, or if `clearing` of a clear,
/// which is never textured or alpha tested. Like the fixed shaders for RGIR, the tokens take +Y up: the worker negates y.
/// Vertices of clears and pretransformed ones are in clip space. The GPU transforms all others.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreDrawFixed")>]
let engineDrawFixed (e: int64) (d: int64) (clearing: int64) : int =
    let p = e + EPacket
    let count = get d PacketVertices
    let stride = get d PacketStride
    let transforms = clearing = 0L && gpuTransforms d
    clearPacket p
    put p PVertices (get d Frame)
    put p PVertexBytes (count * stride)
    put p PVertexCount count
    if stride = TexturedBytes then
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
    if transforms then
        put p PVertexConstants (d + Args)
        put p PVertexConstantUsed 1L
    renderPacket e d p (if clearing <> 0L then 0L else alphaKey d) (clearing <> 0L)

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
    clearSecond e p color 3L (drawPacket e p state 0L 3L)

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
    if flags < 1L || flags > 7L || (clearsDepth && not (unit32 z)) ||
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
            start e
            if (flags &&& 1L) <> 0L then put e EPassSecond (get e ETargetSecond)
            beginPass e (get e ETargetColor) (flags &&& 1L) fill
                (if attached then get e ETargetDepth else 0L) (flag clearsDepth) (if clearsDepth then z else One32)
                (if clearsStencil then stencil &&& 255L else -1L)
            endPass e
            send e 0L 0L

// --- lifetime ------------------------------------------------------------------

let destroyTargets (e: int64) : unit =
    destroyField e 0x0009 EColorView // DestroyTextureView
    destroyField e 0x0006 EColor // DestroyTexture
    destroyField e 0x0009 EDepthView
    destroyField e 0x0006 EDepth
    put e EWidth 0L
    put e EHeight 0L

/// Replace the default targets. Their contents start out as black, the far plane and stencil
/// zero. `depthFormat` is a D3DFORMAT, or 0 for no depth.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreReset")>]
let engineReset (e: int64) (width: int64) (height: int64) (depthFormat: int64) : int =
    resetStages e
    if width < 1L || height < 1L || width > MaxTargetExtent || height > MaxTargetExtent then InvalidCall
    else
        start e
        put e EPassSecond 0L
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
        send e 0L 0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCorePresent")>]
let enginePresent (e: int64) : int =
    if get e EColor = 0L then InvalidCall
    else
        start e
        send e 0L (get e EColor)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="EngineCoreShutdown")>]
let engineShutdown (e: int64) : int =
    start e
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
    if get e ECommands = 0L then Ok else send e 0L 0L
