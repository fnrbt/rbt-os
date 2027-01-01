/// Direct3D 9 for the compact Win64 client and, with State.Full, the desktop DLL, without a heap.
///
/// d3d9.c owns all storage and the COM vtables. Each of its thunks passes the address of
/// struct State as the first argument; the literals below are that struct's byte offsets
/// (checked by d3d9.c). Every C argument arrives as int64: pointers and signed values as such,
/// UINT and DWORD zero-extended, floats as their 32 bits.
///
/// Vertices are assembled here into triangle lists. The compact client also transforms them to
/// clip space (D3DCREATE_SOFTWARE_VERTEXPROCESSING). The desktop DLL does that only for
/// pretransformed ones, and packs matrices with which the engine's vertex shaders transform the
/// others. Clipping, rasterization, depth and blending are the renderer's.
module D3d9

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let ptrRead8 (address: int64) : int = 0
[<CompilerIntrinsic("ptr_write8")>]
let ptrWrite8 (address: int64) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read16")>]
let ptrRead16 (address: int64) : int = 0
[<CompilerIntrinsic("ptr_read32")>]
let ptrRead32 (address: int64) : int = 0
[<CompilerIntrinsic("ptr_write32")>]
let ptrWrite32 (address: int64) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read64")>]
let ptrRead64 (address: int64) : int64 = 0L
[<CompilerIntrinsic("ptr_write64")>]
let ptrWrite64 (address: int64) (value: int64) : unit = ()

// --- struct State ------------------------------------------------------------

[<Literal>]
let Templates = 0L
[<Literal>]
let LoadTags = 8L
[<Literal>]
let CullTags = 16L
[<Literal>]
let CompareTags = 24L
[<Literal>]
let WriteTags = 32L
[<Literal>]
let MaskTags = 40L
[<Literal>]
let FactorTags = 48L
[<Literal>]
let OpTags = 56L
[<Literal>]
let Frame = 64L
[<Literal>]
let Arena = 72L
[<Literal>]
let Buffers = 80L
[<Literal>]
let Records = 88L
[<Literal>]
let Pipelines = 96L
[<Literal>]
let Caps = 104L
[<Literal>]
let Factory = 112L
[<Literal>]
let Device = 120L
/// Vertex buffer vtable, then index buffer vtable.
[<Literal>]
let Vtables = 128L
[<Literal>]
let Iids = 144L
[<Literal>]
let FactoryRefs = 152L
[<Literal>]
let DeviceRefs = 160L
[<Literal>]
let Window = 168L
[<Literal>]
let CreationFlags = 176L
[<Literal>]
let InScene = 184L
[<Literal>]
let HasDepth = 192L
/// The renderer's depth texture holds this device's depth from an earlier frame.
[<Literal>]
let DepthValid = 200L
[<Literal>]
let Fvf = 208L
[<Literal>]
let VertexSize = 216L
[<Literal>]
let DiffuseOffset = 224L
[<Literal>]
let Transformed = 232L
[<Literal>]
let RecordCount = 240L
/// Frame offset of the lowest pending vertex, that is, one not uploaded yet.
[<Literal>]
let Top = 248L
/// Encoded size of the frame's records after the first, with the pipelines they create.
[<Literal>]
let Used = 256L
[<Literal>]
let End = 264L
[<Literal>]
let Commands = 272L
/// The provider connection belongs to the process, not to a device, so its
/// objects survive device recreation. Handles only ever increase.
[<Literal>]
let LastHandle = 280L
/// First of the consecutive handles that Setup creates, or 0.
[<Literal>]
let Resources = 288L
/// LastHandle before the batch in flight.
[<Literal>]
let Confirmed = 296L
[<Literal>]
let ArenaBytes = 304L
[<Literal>]
let Stream = 312L
[<Literal>]
let StreamOffset = 320L
[<Literal>]
let StreamStride = 328L
[<Literal>]
let Indices = 336L
[<Literal>]
let ViewX = 344L
[<Literal>]
let ViewY = 352L
[<Literal>]
let ViewW = 360L
[<Literal>]
let ViewH = 368L
[<Literal>]
let MinZ = 376L
[<Literal>]
let MaxZ = 384L
[<Literal>]
let Cull = 392L
[<Literal>]
let ZEnable = 400L
[<Literal>]
let ZWrite = 408L
[<Literal>]
let ZFunc = 416L
[<Literal>]
let Lighting = 424L
[<Literal>]
let BlendEnable = 432L
[<Literal>]
let SrcBlend = 440L
[<Literal>]
let DestBlend = 448L
[<Literal>]
let BlendOp = 456L
[<Literal>]
let ColorWrite = 464L
[<Literal>]
let DrawType = 472L
[<Literal>]
let DrawCount = 480L
[<Literal>]
let DrawNext = 488L
[<Literal>]
let DrawVertices = 496L
[<Literal>]
let DrawStride = 504L
[<Literal>]
let DrawIndices = 512L
[<Literal>]
let DrawIndexSize = 520L
[<Literal>]
let DrawBase = 528L
/// int64[16]: template arguments; also a temporary matrix. The desktop DLL has no templates, and
/// keeps the vertex shader constants c0 to c7 (f32[8][4], see packTransforms) here for all
/// packets of a draw.
[<Literal>]
let Args = 536L
/// double[16]: world * view * projection. Compact DLL only.
[<Literal>]
let Composite = 664L
/// In the desktop DLL, the same storage starts with an int64: bit i is set if coordinate i of
/// an untransformed position affects the result.
[<Literal>]
let UsedAxes = 664L
/// One output vertex.
[<Literal>]
let Scratch = 792L
/// D3DMATRIX[3]: world, view, projection.
[<Literal>]
let Transforms = 824L
[<Literal>]
let PipelineCount = 1016L
/// Logical end of the pending vertices. A frame fills a logical buffer of VertexCapacity
/// bytes from its end down; everything above belongs to this frame's earlier uploads.
[<Literal>]
let UploadEnd = 1024L
/// The renderer's vertex buffer, or 0. It holds the last VertexBufferSize bytes of the
/// logical buffer, only as many as frames have needed: the transport copies all of it.
[<Literal>]
let VertexBuffer = 1032L
/// Never shrinks, even when the buffer is forgotten, which bounds how often it can grow.
[<Literal>]
let VertexBufferSize = 1040L
/// The renderer's depth texture, or 0; its view is the next handle. Created by the first
/// frame that uses depth, and kept across Reset, since the target size is fixed.
[<Literal>]
let DepthTexture = 1048L
/// DepthValid as of the last pass encoded, which takes effect once the frame is accepted.
[<Literal>]
let DepthDefined = 1056L

// Appended for the desktop DLL (D3D9_ENGINE in d3d9.c). There, engine.h renders every clear
// and draw at once, and the records, pipelines and templates above are unused.

/// Nonzero in the desktop DLL.
[<Literal>]
let Full = 1064L
/// Size of the back buffer: fixed in the compact DLL.
[<Literal>]
let BackWidth = 1072L
[<Literal>]
let BackHeight = 1080L
/// Size of the current render target, which bounds the viewport.
[<Literal>]
let TargetWidth = 1088L
[<Literal>]
let TargetHeight = 1096L
/// D3DRS_ALPHATESTENABLE; always zero in the compact DLL
[<Literal>]
let AlphaTest = 1104L
/// Is there a depth surface? Full only, where d3d9.c updates it before each clear; HasDepth
/// describes the automatic one.
[<Literal>]
let TargetDepth = 1112L
/// Entries in the Buffers table
[<Literal>]
let BufferLimit = 1120L
/// Vertices at Frame, ready for the engine
[<Literal>]
let PacketVertices = 1128L
/// Client area of the device window, set before creation and Reset
[<Literal>]
let ClientWidth = 1136L
[<Literal>]
let ClientHeight = 1144L
[<Literal>]
let FocusWindow = 1152L
/// The last Reset failed, whether refused or half way. Only another Reset helps. Full only.
[<Literal>]
let Lost = 1160L
/// int64[16]: ViewX .. ColorWrite while a clear overrides them
[<Literal>]
let Saved = 1168L
/// u32[210]: the render states of inertDefault, by D3DRENDERSTATETYPE. Engine.fs reads ALPHAREF,
/// ALPHAFUNC, FOGENABLE, FOGCOLOR, SPECULARENABLE and COLORWRITEENABLE1, and for fog with a mode
/// FOGTABLEMODE, FOGVERTEXMODE, RANGEFOGENABLE, FOGSTART, FOGEND and FOGDENSITY: see tableFog and
/// vertexFog. The others have no effect.
[<Literal>]
let InertStates = 1296L
/// What the vertices of the current fixed-function draw have besides position and color: 0 for
/// nothing, SampledVertices or LinkedVertices. Set by Engine.fs before each draw, and always zero
/// in the compact DLL.
[<Literal>]
let Textured = 2136L
/// SampledVertices: the texture coordinates in a source vertex: offset, or -1 if it has none, and
/// channels. LinkedVertices: the address of Engine.fs's own attribute table, and its entries.
[<Literal>]
let TexOffset = 2144L
[<Literal>]
let TexChannels = 2152L
/// Bytes per vertex at Frame, a multiple of 16: see packedStride
[<Literal>]
let PacketStride = 2160L
/// D3DRS_SCISSORTESTENABLE; always zero in the compact DLL
[<Literal>]
let ScissorTest = 2168L
/// The state block being recorded, or 0
[<Literal>]
let Recording = 2176L
/// Is the depth surface D24S8? Updated with TargetDepth.
[<Literal>]
let TargetStencil = 2192L
/// RECT, as the application set it: signed, and possibly outside the target or empty. Only
/// Engine.fs clips to it, for draws and clears alike.
[<Literal>]
let Scissor = 2200L

// struct StateBlock: vtable pointer, i64 references, then for each cell a byte that tells
// whether the block contains it, and its u32 value. What d3d9.c keeps after these, for the vertex
// samplers, is its own.
[<Literal>]
let BlockRefs = 8L
[<Literal>]
let BlockMarks = 16L
[<Literal>]
let BlockValues = 776L
// Cells. Render states come first, by D3DRENDERSTATETYPE. d3d9.c moves the texture stage and
// sampler states between the block and their owners. Only the first cell of a viewport,
// scissor rectangle or matrix is marked.
[<Literal>]
let CellViewport = 698L
[<Literal>]
let CellScissor = 704L
/// World, view, projection
[<Literal>]
let CellTransforms = 708L
[<Literal>]
let CellFvf = 756L

// --- other layouts -----------------------------------------------------------

// struct Template
[<Literal>]
let TemplateStride = 32L
[<Literal>]
let TemplatePatches = 8L
[<Literal>]
let TemplateSize = 16L
[<Literal>]
let TemplatePatchCount = 20L
[<Literal>]
let TemplateCommands = 24L

// Template indices
[<Literal>]
let Header = 0L
[<Literal>]
let Setup = 1L
[<Literal>]
let Upload = 2L
[<Literal>]
let FirstPass = 3L
[<Literal>]
let NextPass = 4L
[<Literal>]
let Pipeline = 5L
[<Literal>]
let Draw = 6L
[<Literal>]
let Flush = 7L
[<Literal>]
let CreateVertices = 8L
[<Literal>]
let DestroyVertices = 9L
[<Literal>]
let CreateDepth = 10L
// The same without depth. They take the first arguments of the originals and are no larger.
[<Literal>]
let PlainFirstPass = 11L
[<Literal>]
let PlainNextPass = 12L
[<Literal>]
let PlainPipeline = 13L

// Handles that Setup creates, relative to Resources
[<Literal>]
let GpuColor = 0L
[<Literal>]
let GpuColorView = 1L
[<Literal>]
let GpuVertexShader = 2L
[<Literal>]
let GpuFragmentShader = 3L
[<Literal>]
let GpuHandles = 4L

// struct Record: u32[12]. Zero vertices is a clear, which starts a render pass.
[<Literal>]
let RecordStride = 48L
[<Literal>]
let RecordVertices = 0L
/// Offset in the logical vertex buffer
[<Literal>]
let RecordOffset = 4L
[<Literal>]
let RecordPipeline = 8L
/// f32 x, y, width, height, near, far
[<Literal>]
let RecordView = 12L
[<Literal>]
let RecordFlags = 4L
[<Literal>]
let RecordFill = 8L
[<Literal>]
let RecordDepth = 12L

// struct Pipeline: i64[3]
[<Literal>]
let PipelineStride = 24L
[<Literal>]
let PipelineHandle = 8L
/// Its creation is already counted in Used.
[<Literal>]
let PipelineCounted = 16L

// struct Buffer: vtable pointer, then i64[11]
[<Literal>]
let BufferStride = 96L
[<Literal>]
let BufferRefs = 8L
/// Device bindings. They keep the memory alive but hold no device reference.
[<Literal>]
let BufferBound = 16L
/// KindVertex or KindIndex
[<Literal>]
let BufferKind = 24L
[<Literal>]
let BufferOffset = 32L
[<Literal>]
let BufferLength = 40L
[<Literal>]
let BufferUsage = 48L
/// FVF or index format
[<Literal>]
let BufferFormat = 56L
[<Literal>]
let BufferPool = 64L
[<Literal>]
let BufferLocks = 72L
[<Literal>]
let BufferLive = 80L
/// Counts the buffers this entry has held and their locks for writing. It never goes back, so
/// an entry and a version name the same contents for good, while no lock is held.
[<Literal>]
let BufferVersion = 88L

// Object kinds, which are also indices into Iids
[<Literal>]
let KindFactory = 1L
[<Literal>]
let KindDevice = 2L
[<Literal>]
let IidResource = 3L
[<Literal>]
let KindVertex = 4L
[<Literal>]
let KindIndex = 5L
/// Desktop DLL only
[<Literal>]
let KindBlock = 6L

/// Largest back buffer of the desktop DLL
[<Literal>]
let MaxWidth = 1600L
[<Literal>]
let MaxHeight = 900L
/// One Render/1 envelope; the size of Frame.
[<Literal>]
let Capacity = 32768L
/// Capacity / TriangleBytes: triangles that the desktop DLL gives the engine at once
[<Literal>]
let PacketTriangles = 341L
/// The same for textured vertices: Capacity / (3 * TexturedBytes)
[<Literal>]
let TexturedTriangles = 227L
/// All vertices of a frame, and the largest vertex buffer the graphics service allows.
[<Literal>]
let VertexCapacity = 65536L
/// Vertex buffers are this size or a larger power of two, up to VertexCapacity.
[<Literal>]
let MinVertexBuffer = 1024L
[<Literal>]
let EnvelopeMagic = 0x31444e52L
/// Four header words and one grant length.
[<Literal>]
let EnvelopeBytes = 20L
[<Literal>]
let VertexBytes = 32L
/// Position and color as in VertexBytes, then a float4 of texture coordinates
[<Literal>]
let TexturedBytes = 48L
/// Textured: one set of coordinates, for texture stage 0
[<Literal>]
let SampledVertices = 1L
/// Textured: a float4 for each entry of the attribute table, for a pixel shader
[<Literal>]
let LinkedVertices = 2L
/// Each attribute after position and color, as packed
[<Literal>]
let AttributeBytes = 16L
// The attribute table: i64 triangles that fit in Capacity, then for each attribute an i64 offset in
// the source vertex and i64 channels: 1 to 4 floats, ColorChannels, or 0 if the vertex lacks it
[<Literal>]
let AttributeEntries = 8L
[<Literal>]
let AttributeStride = 16L
[<Literal>]
let AttributeChannels = 8L
/// A D3DCOLOR
[<Literal>]
let ColorChannels = 5L
[<Literal>]
let TriangleBytes = 96L
[<Literal>]
let MaxRecords = 512L
[<Literal>]
let MaxPipelines = 128L
/// VertexCapacity / TriangleBytes
[<Literal>]
let MaxPrimitives = 682L
/// The same for the desktop DLL, where nothing accumulates: D3DCAPS9.MaxPrimitiveCount
[<Literal>]
let MaxFullPrimitives = 0xFFFFFL
[<Literal>]
let MaxStride = 2048L
[<Literal>]
let One32 = 0x3F800000L

// --- results -----------------------------------------------------------------

[<Literal>]
let Ok = 0
/// Private to d3d9.c: upload the pending vertices, then continue. Only returned when there
/// are some, and the work that remains then has room, so every upload makes progress.
/// In the desktop DLL: draw the PacketVertices at Frame, then continue.
[<Literal>]
let NeedFlush = 1
[<Literal>]
let InvalidCall = 0x8876086C
[<Literal>]
let NotAvailable = 0x8876086A
[<Literal>]
let OutOfVideoMemory = 0x8876017C
[<Literal>]
let DeviceLost = 0x88760868
[<Literal>]
let DeviceNotReset = 0x88760869
[<Literal>]
let NoInterface = 0x80004002
[<Literal>]
let BadPointer = 0x80004003

// --- memory ------------------------------------------------------------------

let get (s: int64) (field: int64) : int64 = ptrRead64 (s + field)
let put (s: int64) (field: int64) (value: int64) : unit = ptrWrite64 (s + field) value
let read32 (address: int64) : int64 = int64 (ptrRead32 address) &&& 0xFFFFFFFFL
let write32 (address: int64) (value: int64) : unit = ptrWrite32 address (int value)
let signed32 (value: int64) : int64 = (value <<< 32) >>> 32
let least (a: int64) (b: int64) : int64 = if a < b then a else b
let most (a: int64) (b: int64) : int64 = if a > b then a else b
let flag (condition: bool) : int64 = if condition then 1L else 0L
/// Is this the desktop DLL?
let isFull (s: int64) : bool = get s Full <> 0L
/// Was the device created with D3DCREATE_PUREDEVICE? Then most state cannot be read back.
let isPure (s: int64) : bool = (get s CreationFlags &&& 0x10L) <> 0L

/// Copy between regions that may overlap.
let move (dst: int64) (src: int64) (size: int64) : unit =
    if dst <= src then
        let mutable i = 0L
        while i + 8L <= size do
            ptrWrite64 (dst + i) (ptrRead64 (src + i))
            i <- i + 8L
        while i < size do
            ptrWrite8 (dst + i) (ptrRead8 (src + i))
            i <- i + 1L
    else
        let mutable i = size
        while i >= 8L do
            i <- i - 8L
            ptrWrite64 (dst + i) (ptrRead64 (src + i))
        while i > 0L do
            i <- i - 1L
            ptrWrite8 (dst + i) (ptrRead8 (src + i))

// --- binary32 ----------------------------------------------------------------

let finite32 (bits: int64) : bool = (bits &&& 0x7F800000L) <> 0x7F800000L

/// Is it in 0 .. 1? For nonnegative values the bits order as the numbers do.
let unit32 (bits: int64) : bool = bits <= One32 || bits = 0x80000000L

let toDouble (bits: int64) : float =
    let sign = (bits &&& 0x80000000L) <<< 32
    let exponent = (bits >>> 23) &&& 255L
    let fraction = bits &&& 0x7FFFFFL
    if exponent = 0L then
        // Zero or subnormal: fraction * 2^-149
        let scale = System.BitConverter.Int64BitsToDouble 0x36A0000000000000L
        let magnitude = float fraction * scale
        if sign = 0L then magnitude else 0.0 - magnitude
    elif exponent = 255L then
        System.BitConverter.Int64BitsToDouble (sign ||| 0x7FF0000000000000L ||| (fraction <<< 29))
    else
        System.BitConverter.Int64BitsToDouble (sign ||| ((exponent + 896L) <<< 52) ||| (fraction <<< 29))

/// Round to nearest, ties to even. NaN becomes an infinity: both fail finite32.
let toSingle (value: float) : int64 =
    let bits = System.BitConverter.DoubleToInt64Bits value
    let sign = (bits >>> 32) &&& 0x80000000L
    let exponent = (bits >>> 52) &&& 0x7FFL
    let fraction = bits &&& 0xFFFFFFFFFFFFFL
    if exponent >= 1151L then sign ||| 0x7F800000L
    elif exponent < 873L then sign
    else
        let normal = exponent > 896L
        let source = if normal then fraction else fraction ||| 0x10000000000000L
        let shift = if normal then 29L else 926L - exponent
        let whole = source >>> int shift
        let rest = source - (whole <<< int shift)
        let half = 1L <<< int (shift - 1L)
        let magnitude = if normal then ((exponent - 896L) <<< 23) + whole else whole
        let up = rest > half || (rest = half && (magnitude &&& 1L) = 1L)
        // A carry out of the fraction correctly increments the exponent.
        sign ||| (if up then magnitude + 1L else magnitude)

let readSingle (address: int64) : float = toDouble (read32 address)

/// The nearest binary32 value, as a double. NaN becomes an infinity, as in toSingle.
let round32 (value: float) : float = toDouble (toSingle value)

/// One channel of a D3DCOLOR constant as binary32: byte / 255, correctly rounded. For vertices see
/// vertexChannel.
let channel (color: int64) (shift: int) : int64 =
    toSingle (float ((color >>> shift) &&& 255L) / 255.0)

/// One channel of a D3DCOLOR in a vertex as binary32. Vertex fetch multiplies the byte by the binary32
/// reciprocal of 255, which can differ from `channel` in the last bit: 224 gives 0x3F60E0E2, not
/// 0x3F60E0E1. The product is exact as a double, so only toSingle rounds. 0 and 255 still give 0 and 1.
let vertexChannel (color: int64) (shift: int) : int64 =
    // binary32 0x3B808081
    toSingle (float ((color >>> shift) &&& 255L) * 0.003921568859368563)

// --- command encoding --------------------------------------------------------

let templateAt (s: int64) (index: int64) : int64 = get s Templates + index * TemplateStride
let templateSize (s: int64) (index: int64) : int64 = read32 (templateAt s index + TemplateSize)
let arg (s: int64) (index: int64) (value: int64) : unit = ptrWrite64 (s + Args + index * 8L) value
let tag (s: int64) (table: int64) (index: int64) : int64 = int64 (ptrRead8 (get s table + index))

/// Overwrite the fields of the template copy at `at` with the arguments.
let patch (s: int64) (at: int64) (index: int64) : unit =
    let template = templateAt s index
    let count = read32 (template + TemplatePatchCount)
    let mutable p = ptrRead64 (template + TemplatePatches)
    let mutable i = 0L
    while i < count do
        // struct Patch: u16 offset, u8 argument, u8 size
        let target = at + int64 (ptrRead16 p)
        let value = ptrRead64 (s + Args + int64 (ptrRead8 (p + 2L)) * 8L)
        let size = ptrRead8 (p + 3L)
        if size = 8 then ptrWrite64 target value
        elif size = 4 then write32 target value
        else ptrWrite8 target (int (value &&& 255L))
        p <- p + 4L
        i <- i + 1L

let emit (s: int64) (index: int64) : unit =
    let template = templateAt s index
    let size = read32 (template + TemplateSize)
    let at = get s Frame + get s End
    move at (ptrRead64 template) size
    patch s at index
    put s End (get s End + size)
    put s Commands (get s Commands + read32 (template + TemplateCommands))

let nextHandle (s: int64) : int64 =
    let handle = get s LastHandle + 1L
    put s LastHandle handle
    handle

let recordAt (s: int64) (index: int64) : int64 = get s Records + index * RecordStride
let pipelineAt (s: int64) (index: int64) : int64 = get s Pipelines + index * PipelineStride

/// Does a pipeline key test or write depth?
let keyUsesDepth (key: int64) : bool = ((key >>> 2) &&& 15L) <> 0L

/// Is this record an explicit depth clear, or a draw that uses depth?
let recordUsesDepth (s: int64) (index: int64) : bool =
    let record = recordAt s index
    if read32 (record + RecordVertices) = 0L then (read32 (record + RecordFlags) &&& 2L) <> 0L
    else keyUsesDepth (ptrRead64 (pipelineAt s (read32 (record + RecordPipeline))))

/// Does the pass that this record starts use depth, up to the next pass?
let passUsesDepth (s: int64) (index: int64) : bool =
    let count = get s RecordCount
    let mutable uses = recordUsesDepth s index
    let mutable i = index + 1L
    while not uses && i < count && read32 (recordAt s i + RecordVertices) <> 0L do
        uses <- recordUsesDepth s i
        i <- i + 1L
    uses

let frameUsesDepth (s: int64) : bool =
    let count = get s RecordCount
    let mutable uses = false
    let mutable i = 0L
    while not uses && i < count do
        uses <- recordUsesDepth s i
        i <- i + 1L
    uses

/// Only a pass that uses depth attaches it, so other passes neither need nor disturb it. It
/// is loaded unless the application clears it, or it has no contents yet.
let encodePass (s: int64) (index: int64) : unit =
    let record = recordAt s index
    let first = index = 0L
    let depth = passUsesDepth s index
    let resources = get s Resources
    let flags = read32 (record + RecordFlags)
    let fill = read32 (record + RecordFill)
    arg s 0L (resources + GpuColorView)
    arg s 1L (tag s LoadTags (flags &&& 1L))
    arg s 2L (channel fill 16)
    arg s 3L (channel fill 8)
    arg s 4L (channel fill 0)
    arg s 5L (channel fill 24)
    if depth then
        arg s 6L (get s DepthTexture + 1L)
        arg s 7L (tag s LoadTags (if (flags &&& 2L) <> 0L || get s DepthDefined = 0L then 1L else 0L))
        // One, unless the application clears depth here
        arg s 8L (read32 (record + RecordDepth))
        put s DepthDefined 1L
        emit s (if first then FirstPass else NextPass)
    else emit s (if first then PlainFirstPass else PlainNextPass)

// Pipeline key: cull 2 bits, compare 4 (0 = no depth state), depth write 1, color
// mask 4, source factor 4, destination factor 4, blend operation 3.
let pipelineKey (cull: int64) (compare: int64) (write: int64) (mask: int64)
                (source: int64) (destination: int64) (operation: int64) : int64 =
    cull ||| (compare <<< 2) ||| (write <<< 6) ||| (mask <<< 7) |||
    (source <<< 11) ||| (destination <<< 15) ||| (operation <<< 19)

let encodePipeline (s: int64) (pipeline: int64) : unit =
    let key = ptrRead64 pipeline
    let resources = get s Resources
    let handle = nextHandle s
    ptrWrite64 (pipeline + PipelineHandle) handle
    let source = tag s FactorTags ((key >>> 11) &&& 15L)
    let destination = tag s FactorTags ((key >>> 15) &&& 15L)
    let operation = tag s OpTags ((key >>> 19) &&& 7L)
    arg s 0L handle
    arg s 1L (resources + GpuVertexShader)
    arg s 2L (resources + GpuFragmentShader)
    arg s 3L (tag s CullTags (key &&& 3L))
    arg s 4L (tag s MaskTags ((key >>> 7) &&& 15L))
    arg s 5L source
    arg s 6L destination
    arg s 7L operation
    arg s 8L source
    arg s 9L destination
    arg s 10L operation
    arg s 11L (tag s CompareTags ((key >>> 2) &&& 15L))
    arg s 12L (tag s WriteTags ((key >>> 6) &&& 1L))
    // The renderer accepts a pipeline without depth state in passes with and without depth.
    emit s (if keyUsesDepth key then Pipeline else PlainPipeline)

/// Where the renderer's vertex buffer holds a logical offset.
let bufferOffset (s: int64) (logical: int64) : int64 = logical - (VertexCapacity - get s VertexBufferSize)

/// Make the renderer's vertex buffer hold the last `needed` bytes of the logical buffer.
/// This must not grow it once the frame has uploaded vertices, which would be lost.
let reserveVertices (s: int64) (needed: int64) : unit =
    let old = get s VertexBuffer
    if old = 0L || get s VertexBufferSize < needed then
        let mutable size = most MinVertexBuffer (get s VertexBufferSize)
        while size < needed do
            size <- size * 2L
        // Earlier batches have completed, so nothing uses the old buffer.
        if old <> 0L then
            arg s 0L old
            emit s DestroyVertices
        let handle = nextHandle s
        put s VertexBuffer handle
        put s VertexBufferSize size
        arg s 0L handle
        arg s 1L size
        emit s CreateVertices

let encodeDraw (s: int64) (record: int64) : unit =
    let pipeline = pipelineAt s (read32 (record + RecordPipeline))
    if ptrRead64 (pipeline + PipelineHandle) = 0L then encodePipeline s pipeline
    arg s 0L (ptrRead64 (pipeline + PipelineHandle))
    arg s 1L (get s VertexBuffer)
    arg s 2L (bufferOffset s (read32 (record + RecordOffset)))
    arg s 3L (read32 (record + RecordVertices))
    let mutable i = 0L
    while i < 6L do
        arg s (4L + i) (read32 (record + RecordView + i * 4L))
        i <- i + 1L
    emit s Draw

/// Commands of an upload. Replacing the vertex buffer always counts, needed or not.
let uploadBytes (s: int64) : int64 =
    templateSize s DestroyVertices + templateSize s CreateVertices + templateSize s Upload

/// Size of the batch that renders the frame, without pending vertices. Setup counts until
/// the renderer has confirmed it, and so does the depth texture if the device has depth.
/// Passes count as if they all used depth, since a later draw may decide that.
let commandBytes (s: int64) : int64 =
    EnvelopeBytes + templateSize s Header + uploadBytes s + templateSize s FirstPass +
    templateSize s Flush + get s Used +
    (if get s Resources = 0L then templateSize s Setup else 0L) +
    (if get s HasDepth <> 0L && get s DepthTexture = 0L then templateSize s CreateDepth else 0L)

let pendingBytes (s: int64) : int64 = Capacity - get s Top

/// Most vertex bytes that may be pending: whole triangles that fit an upload with Setup.
let chunkBytes (s: int64) : int64 =
    let room = Capacity - EnvelopeBytes - templateSize s Header - templateSize s Setup - uploadBytes s
    room - room % TriangleBytes

/// Start a frame. The swap effect is DISCARD, so its color starts out black, but the
/// depth surface keeps its contents; encodePass clears it only if it has none.
let startFrame (s: int64) : unit =
    let record = recordAt s 0L
    write32 (record + RecordVertices) 0L
    write32 (record + RecordFlags) 1L
    write32 (record + RecordFill) 0xFF000000L
    write32 (record + RecordDepth) One32
    put s RecordCount 1L
    put s Top Capacity
    put s UploadEnd VertexCapacity
    put s Used 0L
    let count = get s PipelineCount
    let mutable i = 0L
    while i < count do
        ptrWrite64 (pipelineAt s i + PipelineCounted) 0L
        i <- i + 1L

/// Encode a Render/1 envelope at the start of `frame` and return its size. Pending vertices
/// grow down from the end of `frame` and move down to follow the commands.
/// Presenting encodes the whole frame, from its first clear, as one submission, and names
/// the color texture, which the host shows; no pixels return here. Otherwise the batch only
/// uploads the pending vertices: it has no encoder, and the records stay for Present.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9Encode")>]
let encode (s: int64) (present: int64) : int =
    let frame = get s Frame
    let top = get s Top
    let upload = Capacity - top
    let start = if upload > 0L then EnvelopeBytes else EnvelopeBytes - 4L
    put s Confirmed (get s LastHandle)
    put s End start
    put s Commands 0L
    arg s 0L 0L
    emit s Header
    if get s Resources = 0L then
        put s Resources (get s LastHandle + 1L)
        let mutable i = 0L
        while i < GpuHandles do
            arg s i (nextHandle s)
            i <- i + 1L
        emit s Setup
    let resources = get s Resources
    // The provider rejects unused grants, so a clear-only batch has neither.
    if upload > 0L then
        let offset = get s UploadEnd - upload
        // More vertices follow a batch that only uploads, so it reserves the full size. The
        // buffer then never grows within a frame that has uploaded to it.
        reserveVertices s (if present <> 0L then VertexCapacity - offset else VertexCapacity)
        arg s 0L (get s VertexBuffer)
        arg s 1L (bufferOffset s offset)
        emit s Upload
    if present <> 0L then
        put s DepthDefined (get s DepthValid)
        if get s DepthTexture = 0L && frameUsesDepth s then
            let texture = nextHandle s
            put s DepthTexture texture
            arg s 0L texture
            arg s 1L (nextHandle s)
            emit s CreateDepth
        let count = get s RecordCount
        let mutable i = 0L
        while i < count do
            let record = recordAt s i
            if read32 (record + RecordVertices) = 0L then encodePass s i
            else encodeDraw s record
            i <- i + 1L
        arg s 0L (nextHandle s)
        emit s Flush
    arg s 0L (get s Commands)
    patch s (frame + start) Header

    let finish = get s End
    write32 frame EnvelopeMagic
    write32 (frame + 4L) (finish - start)
    write32 (frame + 8L) (flag (upload > 0L))
    write32 (frame + 12L) (if present <> 0L then resources + GpuColor else 0L)
    if upload > 0L then write32 (frame + 16L) upload
    move (frame + finish) (frame + top) upload
    let mutable size = finish + upload
    while (size &&& 3L) <> 0L do
        ptrWrite8 (frame + size) 0
        size <- size + 1L
    int size

/// Record the outcome of the batch that D3d9Encode produced.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9Submitted")>]
let submitted (s: int64) (accepted: int64) (present: int64) : int =
    if accepted <> 0L then
        if present <> 0L then
            put s DepthValid (get s DepthDefined)
            startFrame s
        else
            put s UploadEnd (get s UploadEnd - pendingBytes s)
            put s Top Capacity
        Ok
    else
        // The provider may or may not have seen the batch: forget what it created and never
        // reuse its handles, but keep everything confirmed by an earlier batch.
        let confirmed = get s Confirmed
        if get s Resources > confirmed then put s Resources 0L
        if get s DepthTexture > confirmed then
            put s DepthTexture 0L
            put s DepthValid 0L
        // If it replaced the vertex buffer, the old one may be gone too, and using or
        // destroying it again could close the connection. Leave it, and create another. This
        // frame had uploaded nothing to either: only its first upload can replace the buffer.
        if get s VertexBuffer > confirmed then put s VertexBuffer 0L
        let count = get s PipelineCount
        let mutable i = 0L
        while i < count do
            let handle = pipelineAt s i + PipelineHandle
            if ptrRead64 handle > confirmed then ptrWrite64 handle 0L
            i <- i + 1L
        if present <> 0L then
            // DISCARD allows losing the frame. Keeping it would let frames pile up while
            // the window cannot present.
            startFrame s
            DeviceLost
        else
            // The vertices stay pending, back where their records expect them.
            let frame = get s Frame
            let top = get s Top
            move (frame + top) (frame + get s End) (Capacity - top)
            OutOfVideoMemory

// --- recording ---------------------------------------------------------------

/// The table index for a key, adding it if necessary, or -1 when the table is full.
let findPipeline (s: int64) (key: int64) : int64 =
    let count = get s PipelineCount
    let mutable i = 0L
    while i < count && ptrRead64 (pipelineAt s i) <> key do
        i <- i + 1L
    if i < count then i
    elif count = MaxPipelines then -1L
    else
        let pipeline = pipelineAt s count
        ptrWrite64 pipeline key
        ptrWrite64 (pipeline + PipelineHandle) 0L
        ptrWrite64 (pipeline + PipelineCounted) 0L
        put s PipelineCount (count + 1L)
        count

/// Command bytes that one more draw with this pipeline adds to the frame.
let drawBytes (s: int64) (index: int64) : int64 =
    let pipeline = pipelineAt s index
    let exists = ptrRead64 (pipeline + PipelineHandle) <> 0L || ptrRead64 (pipeline + PipelineCounted) <> 0L
    let creation = if keyUsesDepth (ptrRead64 pipeline) then Pipeline else PlainPipeline
    templateSize s Draw + (if exists then 0L else templateSize s creation)

/// Can the frame still take this many draws with one pipeline, and their vertices? Uploading
/// frees none of this space; only Present does.
let frameHasRoom (s: int64) (index: int64) (draws: int64) (bytes: int64) : bool =
    get s RecordCount + draws <= MaxRecords &&
    commandBytes s + drawBytes s index + (draws - 1L) * templateSize s Draw <= Capacity &&
    pendingBytes s + bytes <= get s UploadEnd

/// Record a draw of the vertices already written just below Top. The caller has checked the space.
let appendDraw (s: int64) (index: int64) (vertices: int64) (x: int64) (y: int64) (w: int64) (h: int64)
               (near: int64) (far: int64) : unit =
    let count = get s RecordCount
    let record = recordAt s count
    let bytes = vertices * VertexBytes
    let top = get s Top - bytes
    put s Used (get s Used + drawBytes s index)
    ptrWrite64 (pipelineAt s index + PipelineCounted) 1L
    put s Top top
    put s RecordCount (count + 1L)
    write32 (record + RecordVertices) vertices
    write32 (record + RecordOffset) (get s UploadEnd - (Capacity - top))
    write32 (record + RecordPipeline) index
    write32 (record + RecordView) (toSingle (float x))
    write32 (record + RecordView + 4L) (toSingle (float y))
    write32 (record + RecordView + 8L) (toSingle (float w))
    write32 (record + RecordView + 12L) (toSingle (float h))
    write32 (record + RecordView + 16L) near
    write32 (record + RecordView + 20L) far

// --- vertex processing -------------------------------------------------------

/// Bytes per vertex of an FVF, or -1 if it is invalid or unsupported.
let fvfSize (fvf: int64) : int64 =
    let position = fvf &&& 0x400EL
    let normal = (fvf >>> 4) &&& 1L
    let sets = (fvf >>> 8) &&& 15L
    if (position <> 2L && position <> 4L) || (fvf &&& 0xB001L) <> 0L || sets > 8L ||
       (position = 4L && normal <> 0L) || (fvf >>> int (16L + 2L * sets)) <> 0L then -1L
    else
        // Point size, diffuse and specular are 4 bytes each.
        let scalars = ((fvf >>> 5) &&& 1L) + ((fvf >>> 6) &&& 1L) + ((fvf >>> 7) &&& 1L)
        let mutable size = (if position = 4L then 16L else 12L) + normal * 12L + scalars * 4L
        let mutable i = 0L
        while i < sets do
            // D3DFVF_TEXTUREFORMAT2, 3, 4, 1
            let format = (fvf >>> int (16L + 2L * i)) &&& 3L
            size <- size + (if format = 3L then 4L else 8L + format * 4L)
            i <- i + 1L
        size

/// Where the colors of a valid FVF start: after position, normal and point size
let colorsOffset (fvf: int64) : int64 =
    (if (fvf &&& 0x400EL) = 4L then 16L else 12L) + ((fvf >>> 4) &&& 1L) * 12L + ((fvf >>> 5) &&& 1L) * 4L

let diffuseOffset (fvf: int64) : int64 = if (fvf &&& 0x40L) = 0L then -1L else colorsOffset fvf

let matrixElement (s: int64) (which: int64) (row: int64) (column: int64) : float =
    readSingle (s + Transforms + which * 64L + (row * 4L + column) * 4L)

let doubleAt (address: int64) : float = System.BitConverter.Int64BitsToDouble (ptrRead64 address)
let putDouble (address: int64) (value: float) : unit =
    ptrWrite64 address (System.BitConverter.DoubleToInt64Bits value)

/// Composite <- world * view * projection, for row vectors.
let compose (s: int64) : unit =
    let mutable i = 0L
    while i < 16L do
        let row = i >>> 2
        let column = i &&& 3L
        putDouble (s + Args + i * 8L)
            (matrixElement s 0L row 0L * matrixElement s 1L 0L column +
             matrixElement s 0L row 1L * matrixElement s 1L 1L column +
             matrixElement s 0L row 2L * matrixElement s 1L 2L column +
             matrixElement s 0L row 3L * matrixElement s 1L 3L column)
        i <- i + 1L
    i <- 0L
    while i < 16L do
        let row = s + Args + (i >>> 2) * 32L
        let column = i &&& 3L
        putDouble (s + Composite + i * 8L)
            (doubleAt row * matrixElement s 2L 0L column +
             doubleAt (row + 8L) * matrixElement s 2L 1L column +
             doubleAt (row + 16L) * matrixElement s 2L 2L column +
             doubleAt (row + 24L) * matrixElement s 2L 3L column)
        i <- i + 1L

/// value * the matrix coefficient at `address`. As in Direct3D 9, a zero coefficient (of either
/// sign) gives zero even for an infinity or NaN: applications leave components undefined that
/// their matrices drop. Any other coefficient propagates them, and the position is refused.
let scaled (value: float) (address: int64) : float =
    if (ptrRead64 address <<< 1) = 0L then 0.0 else value * doubleAt address

/// Dot product of (x, y, z, 1) and a column of Composite.
let project (s: int64) (column: int64) (x: float) (y: float) (z: float) : float =
    let m = s + Composite + column * 8L
    scaled x m + scaled y (m + 32L) + scaled z (m + 64L) + doubleAt (m + 96L)

/// An element of world * view as binary32, each step rounded.
let worldView (s: int64) (row: int64) (column: int64) : int64 =
    let a = round32 (matrixElement s 0L row 0L * matrixElement s 1L 0L column)
    let b = round32 (matrixElement s 0L row 1L * matrixElement s 1L 1L column)
    let c = round32 (matrixElement s 0L row 2L * matrixElement s 1L 2L column)
    let d = round32 (matrixElement s 0L row 3L * matrixElement s 1L 3L column)
    toSingle (round32 (round32 (a + b) + c) + d)

[<Literal>]
let FogEnable = 28L
[<Literal>]
let FogColor = 34L
[<Literal>]
let FogTableMode = 35L
[<Literal>]
let FogStart = 36L
[<Literal>]
let FogEnd = 37L
[<Literal>]
let FogDensity = 38L
[<Literal>]
let FogVertexMode = 140L
/// Only for vertexFog. Any value but 0 is TRUE.
[<Literal>]
let RangeFogEnable = 48L
/// D3DFOG_LINEAR. D3DFOG_EXP is 1 and D3DFOG_EXP2 is 2.
[<Literal>]
let FogLinear = 3L

/// The stored value of a state of inertDefault. Desktop DLL only.
let inertState (s: int64) (key: int64) : int64 = read32 (s + InertStates + key * 4L)

let fogEnabled (s: int64) : bool = inertState s FogEnable <> 0L

/// The D3DFOGMODE of the table fog in effect, or 0 if there is none. It overrides any FOGVERTEXMODE.
let tableFog (s: int64) : int64 = if fogEnabled s then inertState s FogTableMode else 0L

/// Does the projection leave w = 1, whatever the position? Then table fog takes the depth in clip space,
/// and otherwise the distance in eye space.
let affineProjection (s: int64) : bool =
    let column = s + Transforms + 140L // _14 of the projection
    ((read32 column ||| read32 (column + 16L) ||| read32 (column + 32L)) &&& 0x7FFFFFFFL) = 0L &&
    read32 (column + 48L) = One32

/// Does the GPU transform the vertices of the current draw? Only for draws without a vertex shader: it
/// goes by the FVF.
let gpuTransforms (s: int64) : bool = isFull s && get s Transformed = 0L

/// The D3DFOGMODE of the vertex fog in effect, or 0 if there is none. Only untransformed vertices of
/// draws without a vertex shader have it, and only without table fog. A draw with a vertex shader must
/// not ask, since this goes by the FVF.
let vertexFog (s: int64) : int64 =
    if gpuTransforms s && fogEnabled s && inertState s FogTableMode = 0L then inertState s FogVertexMode else 0L

/// Does vertex fog take the distance from the eye, rather than the depth?
let rangeFog (s: int64) : bool = vertexFog s <> 0L && inertState s RangeFogEnable <> 0L

/// The D3DFOGMODE of table or vertex fog for a draw without a vertex shader, or 0 if there is neither. Both
/// blend alike. They differ only in the depth: see fogEyeAxes.
let fixedFog (s: int64) : int64 =
    let table = tableFog s
    if table <> 0L then table else vertexFog s

[<Literal>]
let EyeZ = 4L
[<Literal>]
let EyeXYZ = 7L

/// Which eye-space coordinates of untransformed vertices the fog reads, as a mask: none, EyeZ or EyeXYZ.
/// Vertex fog takes them whatever the projection. Pixel shaders of model 3 ignore fog, but never come with
/// vertices that this module processes.
let fogEyeAxes (s: int64) : int64 =
    if rangeFog s then EyeXYZ
    elif vertexFog s <> 0L || (tableFog s <> 0L && not (affineProjection s)) then EyeZ
    else 0L

/// Pack the constants of the engine's transforming vertex shaders at Args: the columns of
/// world * view, then those of the projection with the half-pixel offset. The shaders transform
/// in these two stages, as a driver's do: the last bits decide coverage and depth ties.
///
/// A GPU multiplies a NaN or infinity by zero to NaN, where Direct3D 9 gives zero (see `scaled`).
/// So drop the eye coordinates that the projection ignores, unless fog reads them, and record in
/// UsedAxes which vertex coordinates still matter. False if a coefficient that matters is not finite:
/// then no position, or no fog, would be.
let packTransforms (s: int64) : bool =
    let stepX = round32 (1.0 / float (get s ViewW))
    let stepY = round32 (1.0 / float (get s ViewH))
    let fogAxes = fogEyeAxes s
    let mutable finite = true
    let mutable axes = 0L
    let mutable eye = 0L
    while eye < 4L do
        // This eye coordinate's row of the projection. x += w / width; y -= w / height
        let w = matrixElement s 2L eye 3L
        let xBits = toSingle (matrixElement s 2L eye 0L + round32 (w * stepX))
        let yBits = toSingle (matrixElement s 2L eye 1L - round32 (w * stepY))
        let zBits = toSingle (matrixElement s 2L eye 2L)
        let wBits = toSingle w
        let projection = s + Args + 64L + eye * 4L
        write32 projection xBits
        write32 (projection + 16L) yBits
        write32 (projection + 32L) zBits
        write32 (projection + 48L) wBits
        if not (finite32 xBits && finite32 yBits && finite32 zBits && finite32 wBits) then finite <- false
        let live = ((fogAxes >>> int eye) &&& 1L) <> 0L || ((xBits ||| yBits ||| zBits ||| wBits) &&& 0x7FFFFFFFL) <> 0L
        // Its column of world * view
        let mutable row = 0L
        while row < 4L do
            let bits = if live then worldView s row eye else 0L
            write32 (s + Args + eye * 16L + row * 4L) bits
            if not (finite32 bits) then finite <- false
            if row < 3L && (bits &&& 0x7FFFFFFFL) <> 0L then axes <- axes ||| (1L <<< int row)
            row <- row + 1L
        eye <- eye + 1L
    put s UsedAxes axes
    finite

/// The bits of a coordinate of an untransformed position, or zero if it has no effect.
let usedCoordinate (s: int64) (src: int64) (axis: int64) : int64 =
    if ((get s UsedAxes >>> int axis) &&& 1L) = 0L then 0L else read32 (src + axis * 4L)

let writePosition (dst: int64) (x: float) (y: float) (z: float) (w: float) : bool =
    let xBits = toSingle x
    let yBits = toSingle y
    let zBits = toSingle z
    let wBits = toSingle w
    write32 dst xBits
    write32 (dst + 4L) yBits
    write32 (dst + 8L) zBits
    write32 (dst + 12L) wBits
    finite32 xBits && finite32 yBits && finite32 zBits && finite32 wBits

/// Expand a D3DCOLOR constant to float4 RGBA.
let expandColor (color: int64) (dst: int64) : unit =
    write32 dst (channel color 16)
    write32 (dst + 4L) (channel color 8)
    write32 (dst + 8L) (channel color 0)
    write32 (dst + 12L) (channel color 24)

/// Expand a D3DCOLOR of an application's vertex to float4 RGBA.
let expandVertexColor (color: int64) (dst: int64) : unit =
    write32 dst (vertexChannel color 16)
    write32 (dst + 4L) (vertexChannel color 8)
    write32 (dst + 8L) (vertexChannel color 0)
    write32 (dst + 12L) (vertexChannel color 24)

/// Write the clear color of the corner at `dst`.
let writeColor (dst: int64) (color: int64) : unit = expandColor color (dst + 16L)

/// Write the diffuse color of the vertex at `dst`: white if the source vertex has none.
let writeDiffuse (s: int64) (src: int64) (dst: int64) : unit =
    let offset = get s DiffuseOffset
    expandVertexColor (if offset < 0L then 0xFFFFFFFFL else read32 (src + offset)) (dst + 16L)

/// Are the coordinates that the GPU will use finite?
let usableVertex (s: int64) (src: int64) : bool =
    finite32 (usedCoordinate s src 0L) && finite32 (usedCoordinate s src 1L) && finite32 (usedCoordinate s src 2L)

/// An eye-space coordinate of a usableVertex, each step rounded to binary32. Overflow gives an infinity.
let eyeCoordinate (s: int64) (src: int64) (axis: int64) : float =
    let column = s + Args + axis * 16L // c0 to c2 of packTransforms
    let x = round32 (toDouble (usedCoordinate s src 0L) * readSingle column)
    let y = round32 (toDouble (usedCoordinate s src 1L) * readSingle (column + 4L))
    let z = round32 (toDouble (usedCoordinate s src 2L) * readSingle (column + 8L))
    round32 (round32 (round32 (x + y) + z) + readSingle (column + 12L))

/// Is what the fog reads of a usableVertex finite? `axes` is EyeZ, or EyeXYZ for the squared distance, in
/// the order of the shader's DP3, which is finite only if all three coordinates are. An overflow would
/// spoil the fog, and even a position whose projection drops the coordinate: the GPU multiplies it by zero.
let finiteFogDepth (s: int64) (src: int64) (axes: int64) : bool =
    let z = eyeCoordinate s src 2L
    if axes = EyeZ then finite32 (toSingle z)
    else
        let x = eyeCoordinate s src 0L
        let y = eyeCoordinate s src 1L
        finite32 (toSingle (round32 (round32 (x * x) + round32 (y * y)) + round32 (z * z)))

/// Copy one untransformed vertex for the GPU: position with w = 1, and color.
let copyVertex (s: int64) (src: int64) (dst: int64) : unit =
    write32 dst (usedCoordinate s src 0L)
    write32 (dst + 4L) (usedCoordinate s src 1L)
    write32 (dst + 8L) (usedCoordinate s src 2L)
    write32 (dst + 12L) One32
    writeDiffuse s src dst

/// Turn one vertex into clip position (y up) and color. False if the position is unusable.
/// Not for draws that the GPU transforms.
let processVertex (s: int64) (src: int64) (dst: int64) : bool =
    writeDiffuse s src dst
    let viewW = float (get s ViewW)
    let viewH = float (get s ViewH)
    let x = readSingle src
    let y = readSingle (src + 4L)
    let z = readSingle (src + 8L)
    // Direct3D 9 pixel centers are at integers, the renderer's at halves: both
    // paths move the image half a pixel right and down.
    if get s Transformed <> 0L then
        let xBits = read32 src &&& 0x7FFFFFFFL
        let yBits = read32 (src + 4L) &&& 0x7FFFFFFFL
        let rhwBits = read32 (src + 12L)
        // |x| and |y| at most 32768; rhw positive and finite.
        if xBits > 0x47000000L || yBits > 0x47000000L || not (finite32 (read32 (src + 8L))) ||
           rhwBits = 0L || rhwBits >= 0x7F800000L then false
        else
            // Recover clip w, so that clipping and perspective interpolation work.
            let w = 1.0 / toDouble rhwBits
            let ndcX = (2.0 * (x - float (get s ViewX)) + 1.0) / viewW - 1.0
            let ndcY = 1.0 - (2.0 * (y - float (get s ViewY)) + 1.0) / viewH
            writePosition dst (ndcX * w) (ndcY * w) (z * w) w && read32 (dst + 12L) <> 0L
    else
        let w = project s 3L x y z
        writePosition dst (project s 0L x y z + w / viewW) (project s 1L x y z - w / viewH) (project s 2L x y z) w

/// Expand this many floats to float4. The other channels are 0, 0, 0, 1.
let expandFloats (src: int64) (channels: int64) (dst: int64) : unit =
    let mutable i = 0L
    while i < 4L do
        write32 (dst + i * 4L)
            (if i < channels then read32 (src + i * 4L) elif i = 3L then One32 else 0L)
        i <- i + 1L

/// Write the texture coordinates for stage 0: 0, 0, 0, 1 if the vertex has none.
let writeTexCoord (s: int64) (src: int64) (dst: int64) : unit =
    let offset = get s TexOffset
    expandFloats (src + offset) (if offset < 0L then 0L else get s TexChannels) dst

/// Write what the attribute table lists. A pixel shader reads an attribute that the vertex lacks as
/// zero, alpha or w included.
let writeAttributes (s: int64) (src: int64) (dst: int64) : unit =
    let entries = get s TexOffset + AttributeEntries
    let count = get s TexChannels
    let mutable i = 0L
    while i < count do
        let entry = entries + i * AttributeStride
        let source = src + get entry 0L
        let channels = get entry AttributeChannels
        let target = dst + i * AttributeBytes
        if channels = 0L then
            ptrWrite64 target 0L
            ptrWrite64 (target + 8L) 0L
        elif channels = ColorChannels then expandVertexColor (read32 source) target
        else expandFloats source channels target
        i <- i + 1L

/// Bytes per packed vertex of the current draw
let packedStride (s: int64) : int64 =
    let kind = get s Textured
    if kind = 0L then VertexBytes
    elif kind = SampledVertices then TexturedBytes
    else VertexBytes + get s TexChannels * AttributeBytes

/// Vertices, or indices if there are any, that a draw reads.
let elementCount (kind: int64) (primitives: int64) : int64 =
    if kind = 4L then primitives * 3L else primitives + 2L

/// The vertex number of an element of the current draw.
let vertexNumber (s: int64) (element: int64) : int64 =
    let indices = get s DrawIndices
    if indices = 0L then element
    elif get s DrawIndexSize = 2L then get s DrawBase + int64 (ptrRead16 (indices + element * 2L))
    else get s DrawBase + read32 (indices + element * 4L)

/// The element at a corner of a triangle. Odd strip triangles are reversed. Fan triangles are
/// 1 2 0, 2 3 0, ... as in Direct3D 9: the first corner, which provokes flat shading, is not
/// the shared center.
let cornerElement (kind: int64) (triangle: int64) (corner: int64) : int64 =
    if kind = 4L then triangle * 3L + corner
    elif kind = 5L then
        if (triangle &&& 1L) = 0L || corner = 0L then triangle + corner else triangle + 3L - corner
    elif corner = 2L then 0L
    else triangle + 1L + corner

/// Pipeline for the current render states.
let currentPipeline (s: int64) : int64 =
    // ALWAYS without writes has no effect, so it does not count as using depth.
    let depth = get s ZEnable <> 0L && (get s ZFunc <> 8L || get s ZWrite <> 0L)
    let blend = get s BlendEnable <> 0L
    let key =
        pipelineKey (get s Cull - 1L)
            (if depth then get s ZFunc else 0L)
            (if depth then get s ZWrite else 0L)
            (get s ColorWrite)
            (if blend then get s SrcBlend - 1L else 1L)
            (if blend then get s DestBlend - 1L else 0L)
            (if blend then get s BlendOp - 1L else 0L)
    findPipeline s key

/// Write the vertices of `count` triangles of the current draw, from triangle `first`.
let writeTriangles (s: int64) (kind: int64) (first: int64) (count: int64) (target: int64) : unit =
    let vertices = get s DrawVertices
    let stride = get s DrawStride
    let extra = get s Textured
    let untransformed = gpuTransforms s
    let bytes = packedStride s
    let mutable dst = target
    let mutable t = first
    while t < first + count do
        let mutable corner = 0L
        while corner < 3L do
            let src = vertices + vertexNumber s (cornerElement kind t corner) * stride
            if untransformed then copyVertex s src dst else processVertex s src dst |> ignore
            if extra = SampledVertices then writeTexCoord s src (dst + VertexBytes)
            elif extra = LinkedVertices then writeAttributes s src (dst + VertexBytes)
            dst <- dst + bytes
            corner <- corner + 1L
        t <- t + 1L

/// The next packet of the current draw, or Ok if there is none.
let packetStep (s: int64) : int =
    let first = get s DrawNext
    let extra = get s Textured
    let room =
        if extra = 0L then PacketTriangles
        elif extra = SampledVertices then TexturedTriangles
        else get (get s TexOffset) 0L
    let n = least (get s DrawCount - first) room
    if n <= 0L then Ok
    else
        writeTriangles s (get s DrawType) first n (get s Frame)
        put s PacketStride (packedStride s)
        put s PacketVertices (n * 3L)
        put s DrawNext (first + n)
        NeedFlush

/// Record as much of the current draw as may be pending. NeedFlush if some of it remains.
/// beginDraw has checked that the frame has room for all of it.
let recordStep (s: int64) : int =
    let pipeline = currentPipeline s
    if pipeline < 0L then OutOfVideoMemory
    else
        let first = get s DrawNext
        let left = get s DrawCount - first
        let n = least left ((chunkBytes s - pendingBytes s) / TriangleBytes)
        if n > 0L then
            writeTriangles s (get s DrawType) first n (get s Frame + get s Top - n * TriangleBytes)
            // Pretransformed depth is final; the viewport's range does not apply to it.
            let transformed = get s Transformed <> 0L
            appendDraw s pipeline (n * 3L) (get s ViewX) (get s ViewY) (get s ViewW) (get s ViewH)
                (if transformed then 0L else get s MinZ) (if transformed then One32 else get s MaxZ)
            put s DrawNext (first + n)
        if n = left then Ok else NeedFlush

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9DrawStep")>]
let drawStep (s: int64) : int = if isFull s then packetStep s else recordStep s

/// State and argument checks common to all draws.
let checkDraw (s: int64) (kind: int64) (primitives: int64) (stride: int64) : int =
    if get s InScene = 0L || get s Fvf = 0L || kind < 1L || kind > 6L ||
       primitives < 1L || primitives > (if isFull s then MaxFullPrimitives else MaxPrimitives) ||
       stride < get s VertexSize || stride > MaxStride then InvalidCall
    // Points and lines have no pipeline, and there is no lighting. Lighting never
    // applies to pretransformed vertices.
    elif kind < 4L || (get s Lighting <> 0L && get s Transformed = 0L) then NotAvailable
    else Ok

/// Does the frame have room for all of the current draw, split the way drawStep will?
let drawFits (s: int64) : bool =
    let pipeline = currentPipeline s
    if pipeline < 0L then false
    else
        let count = get s DrawCount
        let chunk = chunkBytes s / TriangleBytes
        let now = chunk - pendingBytes s / TriangleBytes
        // Count by subtraction: a variable divisor could throw, which --no-heap rejects.
        // One draw too many for the record table ends the loop, and frameHasRoom refuses it.
        let free = MaxRecords - get s RecordCount
        let mutable draws = if now > 0L then 1L else 0L
        let mutable left = count - now
        while left > 0L && draws <= free do
            left <- left - chunk
            draws <- draws + 1L
        frameHasRoom s pipeline draws (count * TriangleBytes)

/// Validate every index and vertex and check the space, so that a rejected draw records
/// nothing, then start recording.
/// `limit` is the number of bytes readable at `vertices`; indices must be in low .. high - 1.
let beginDraw (s: int64) (kind: int64) (primitives: int64) (vertices: int64) (limit: int64) (stride: int64)
              (indices: int64) (indexSize: int64) (baseVertex: int64) (low: int64) (high: int64) : int =
    put s DrawType kind
    put s DrawCount primitives
    put s DrawNext 0L
    put s DrawVertices vertices
    put s DrawStride stride
    put s DrawIndices indices
    put s DrawIndexSize indexSize
    put s DrawBase baseVertex
    let untransformed = gpuTransforms s
    if not untransformed && get s Transformed = 0L then compose s
    let elements = elementCount kind primitives
    let size = get s VertexSize
    let mutable valid = not untransformed || packTransforms s
    let fogAxes = if untransformed then fogEyeAxes s else 0L
    let mutable i = 0L
    while valid && i < elements do
        let vertex = vertexNumber s i
        let index = vertex - baseVertex
        if vertex < 0L || vertex * stride + size > limit || (indices <> 0L && (index < low || index >= high)) then
            valid <- false
        else
            let src = vertices + vertex * stride
            valid <-
                if untransformed then usableVertex s src && (fogAxes = 0L || finiteFogDepth s src fogAxes)
                else processVertex s src (s + Scratch)
        i <- i + 1L
    if not valid then InvalidCall
    elif isFull s then packetStep s
    elif drawFits s then recordStep s
    else OutOfVideoMemory

/// Does an application range of this size stay below the top of the address space?
let addressable (address: int64) (size: int64) : bool =
    address > 0L && address <= 0x7FFFFFFFFFFFFFFFL - size

// --- buffers -----------------------------------------------------------------

let bufferData (s: int64) (buffer: int64) : int64 = get s Arena + get buffer BufferOffset

/// Is it a live buffer of this kind?
let isBuffer (s: int64) (buffer: int64) (kind: int64) : bool =
    let offset = buffer - get s Buffers
    offset >= 0L && offset < get s BufferLimit * BufferStride && offset % BufferStride = 0L &&
    get buffer BufferLive <> 0L && get buffer BufferKind = kind

let releaseIfUnused (buffer: int64) : unit =
    if get buffer BufferRefs = 0L && get buffer BufferBound = 0L then put buffer BufferLive 0L

let bind (s: int64) (field: int64) (buffer: int64) : unit =
    let old = get s field
    if buffer <> 0L then put buffer BufferBound (get buffer BufferBound + 1L)
    put s field buffer
    if old <> 0L then
        put old BufferBound (get old BufferBound - 1L)
        releaseIfUnused old

let unbindAll (s: int64) : unit =
    bind s Stream 0L
    bind s Indices 0L
    put s StreamOffset 0L
    put s StreamStride 0L

let releaseDevice (s: int64) : int64 =
    let refs = get s DeviceRefs
    if refs = 0L then 0L
    else
        put s DeviceRefs (refs - 1L)
        if refs = 1L then
            unbindAll s
            put s Window 0L
            put s FactoryRefs (get s FactoryRefs - 1L)
        refs - 1L

/// References the application holds on a buffer, taken together, hold one on the device.
let addBufferRef (s: int64) (buffer: int64) : int64 =
    let refs = get buffer BufferRefs + 1L
    if refs = 1L then put s DeviceRefs (get s DeviceRefs + 1L)
    put buffer BufferRefs refs
    refs

let releaseBuffer (s: int64) (buffer: int64) : int64 =
    let refs = get buffer BufferRefs
    if refs = 0L then 0L
    else
        put buffer BufferRefs (refs - 1L)
        if refs = 1L then
            releaseIfUnused buffer
            releaseDevice s |> ignore
        refs - 1L

/// Arena space for a new buffer (first fit), or -1.
let allocate (s: int64) (size: int64) : int64 =
    let mutable offset = 0L
    let mutable i = 0L
    while i < get s BufferLimit do
        let buffer = get s Buffers + i * BufferStride
        let start = get buffer BufferOffset
        let finish = start + ((get buffer BufferLength + 15L) &&& -16L)
        if get buffer BufferLive <> 0L && start < offset + size && offset < finish then
            offset <- finish
            i <- 0L
        else i <- i + 1L
    if offset + size > get s ArenaBytes then -1L else offset

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9CreateBuffer")>]
let createBuffer (s: int64) (kind: int64) (length: int64) (usage: int64) (format: int64) (pool: int64)
                 (out: int64) (shared: int64) : int =
    if out = 0L then InvalidCall
    else
        ptrWrite64 out 0L
        // The smallest useful length also validates the format.
        let minimum =
            if kind = KindIndex then (if format = 101L then 2L elif format = 102L then 4L else -1L)
            elif format = 0L then 1L
            else fvfSize format
        // DYNAMIC, WRITEONLY, SOFTWAREPROCESSING, DONOTCLIP; not MANAGED with DYNAMIC
        if shared <> 0L || minimum < 0L || length < minimum || (usage &&& 0x238L) <> usage ||
           pool > 2L || (pool = 1L && (usage &&& 0x200L) <> 0L) then InvalidCall
        else
            let offset = allocate s ((length + 15L) &&& -16L)
            let mutable i = 0L
            while i < get s BufferLimit && get (get s Buffers + i * BufferStride) BufferLive <> 0L do
                i <- i + 1L
            if offset < 0L || i = get s BufferLimit then OutOfVideoMemory
            else
                let buffer = get s Buffers + i * BufferStride
                ptrWrite64 buffer (get s (Vtables + (kind - KindVertex) * 8L))
                put buffer BufferRefs 0L
                put buffer BufferBound 0L
                put buffer BufferKind kind
                put buffer BufferOffset offset
                put buffer BufferLength length
                put buffer BufferUsage usage
                put buffer BufferFormat format
                put buffer BufferPool pool
                put buffer BufferLocks 0L
                put buffer BufferVersion (get buffer BufferVersion + 1L)
                put buffer BufferLive 1L
                addBufferRef s buffer |> ignore
                ptrWrite64 out buffer
                Ok

/// Draws copy the vertices they use, so a lock never has to wait and DISCARD and
/// NOOVERWRITE need no renaming.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9Lock")>]
let lockBuffer (s: int64) (buffer: int64) (offset: int64) (size: int64) (out: int64) (flags: int64) : int =
    if out = 0L then InvalidCall
    else
        ptrWrite64 out 0L
        let length = get buffer BufferLength
        let bytes = if size = 0L then length - offset else size
        // READONLY, NOSYSLOCK, NOOVERWRITE, DISCARD, DONOTWAIT, NO_DIRTY_UPDATE
        if (flags &&& 0xF810L) <> flags || bytes <= 0L || offset + bytes > length ||
           ((flags &&& 0x3000L) <> 0L && (get buffer BufferUsage &&& 0x200L) = 0L) ||
           ((flags &&& 0x2000L) <> 0L && (flags &&& 0x10L) <> 0L) then InvalidCall
        else
            put buffer BufferLocks (get buffer BufferLocks + 1L)
            // Only READONLY promises not to write. NO_DIRTY_UPDATE does not.
            if (flags &&& 0x10L) = 0L then put buffer BufferVersion (get buffer BufferVersion + 1L)
            ptrWrite64 out (bufferData s buffer + offset)
            Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9Unlock")>]
let unlockBuffer (buffer: int64) : int =
    let locks = get buffer BufferLocks
    if locks = 0L then InvalidCall
    else
        put buffer BufferLocks (locks - 1L)
        Ok

/// D3DVERTEXBUFFER_DESC, or its prefix D3DINDEXBUFFER_DESC.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9BufferDesc")>]
let bufferDesc (buffer: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        let vertex = get buffer BufferKind = KindVertex
        write32 out (if vertex then 100L else get buffer BufferFormat) // D3DFMT_VERTEXDATA
        write32 (out + 4L) (if vertex then 6L else 7L)
        write32 (out + 8L) (get buffer BufferUsage)
        write32 (out + 12L) (get buffer BufferPool)
        write32 (out + 16L) (get buffer BufferLength)
        if vertex then write32 (out + 20L) (get buffer BufferFormat)
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9SetStream")>]
let setStream (s: int64) (stream: int64) (buffer: int64) (offset: int64) (stride: int64) : int =
    if stream <> 0L then InvalidCall
    elif buffer = 0L then
        bind s Stream 0L
        put s StreamOffset 0L
        put s StreamStride 0L
        Ok
    elif not (isBuffer s buffer KindVertex) || (offset &&& 3L) <> 0L ||
         offset >= get buffer BufferLength || stride > MaxStride then InvalidCall
    else
        bind s Stream buffer
        put s StreamOffset offset
        put s StreamStride stride
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9GetStream")>]
let getStream (s: int64) (stream: int64) (out: int64) (offset: int64) (stride: int64) : int =
    if stream <> 0L || out = 0L || offset = 0L || stride = 0L then InvalidCall
    else
        let buffer = get s Stream
        if buffer <> 0L then addBufferRef s buffer |> ignore
        ptrWrite64 out buffer
        write32 offset (get s StreamOffset)
        write32 stride (get s StreamStride)
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9SetIndices")>]
let setIndices (s: int64) (buffer: int64) : int =
    if buffer <> 0L && not (isBuffer s buffer KindIndex) then InvalidCall
    else
        bind s Indices buffer
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9GetIndices")>]
let getIndices (s: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        let buffer = get s Indices
        if buffer <> 0L then addBufferRef s buffer |> ignore
        ptrWrite64 out buffer
        Ok

// --- draws -------------------------------------------------------------------

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9DrawUP")>]
let drawUP (s: int64) (kind: int64) (primitives: int64) (data: int64) (stride: int64) : int =
    let checkedState = checkDraw s kind primitives stride
    if checkedState <> Ok then checkedState
    else
        let size = (elementCount kind primitives - 1L) * stride + get s VertexSize
        if not (addressable data size) then InvalidCall
        else
            // Direct3D leaves stream 0 unset after a UP draw.
            bind s Stream 0L
            put s StreamOffset 0L
            put s StreamStride 0L
            beginDraw s kind primitives data size stride 0L 0L 0L 0L 0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9DrawIndexedUP")>]
let drawIndexedUP (s: int64) (kind: int64) (low: int64) (vertices: int64) (primitives: int64)
                  (indices: int64) (format: int64) (data: int64) (stride: int64) : int =
    let checkedState = checkDraw s kind primitives stride
    if checkedState <> Ok then checkedState
    elif vertices = 0L || (format <> 101L && format <> 102L) then InvalidCall
    else
        let indexSize = if format = 101L then 2L else 4L
        let high = low + vertices
        let size = (high - 1L) * stride + get s VertexSize
        if not (addressable data size) || not (addressable indices (elementCount kind primitives * indexSize)) ||
           (indices &&& (indexSize - 1L)) <> 0L then InvalidCall
        else
            unbindAll s
            beginDraw s kind primitives data size stride indices indexSize 0L low high

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9DrawPrimitive")>]
let drawPrimitive (s: int64) (kind: int64) (start: int64) (primitives: int64) : int =
    let buffer = get s Stream
    let stride = get s StreamStride
    if buffer = 0L || get buffer BufferLocks <> 0L then InvalidCall
    else
        let checkedState = checkDraw s kind primitives stride
        if checkedState <> Ok then checkedState
        else
            let offset = get s StreamOffset + start * stride
            beginDraw s kind primitives (bufferData s buffer + offset) (get buffer BufferLength - offset) stride
                0L 0L 0L 0L 0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9DrawIndexed")>]
let drawIndexed (s: int64) (kind: int64) (baseVertex: int64) (low: int64) (vertices: int64)
                (start: int64) (primitives: int64) : int =
    let buffer = get s Stream
    let indices = get s Indices
    let stride = get s StreamStride
    if buffer = 0L || indices = 0L || get buffer BufferLocks <> 0L || get indices BufferLocks <> 0L then InvalidCall
    else
        let checkedState = checkDraw s kind primitives stride
        let indexSize = if get indices BufferFormat = 101L then 2L else 4L
        if checkedState <> Ok then checkedState
        elif (start + elementCount kind primitives) * indexSize > get indices BufferLength then InvalidCall
        else
            let offset = get s StreamOffset
            beginDraw s kind primitives (bufferData s buffer + offset) (get buffer BufferLength - offset) stride
                (bufferData s indices + start * indexSize) indexSize baseVertex low (low + vertices)

// --- clears ------------------------------------------------------------------

/// One corner of a cleared rectangle, given in pixel edges.
let writeCorner (s: int64) (dst: int64) (x: int64) (y: int64) (z: int64) (color: int64) : int64 =
    let width = get s TargetWidth
    let height = get s TargetHeight
    writePosition dst (float (2L * x - width) / float width) (float (height - 2L * y) / float height) (toDouble z) 1.0
    |> ignore
    writeColor dst color
    dst + VertexBytes

/// Write the two triangles that clear rectangle i of `count`, or the viewport if there are
/// none. False if nothing of it is inside the viewport. The engine applies the scissor test.
let writeRect (s: int64) (count: int64) (rects: int64) (i: int64) (fill: int64) (z: int64) (dst: int64) : bool =
    let left = get s ViewX
    let top = get s ViewY
    let right = left + get s ViewW
    let bottom = top + get s ViewH
    let rect = rects + i * 16L
    let x1 = if count = 0L then left else most left (signed32 (read32 rect))
    let y1 = if count = 0L then top else most top (signed32 (read32 (rect + 4L)))
    let x2 = if count = 0L then right else least right (signed32 (read32 (rect + 8L)))
    let y2 = if count = 0L then bottom else least bottom (signed32 (read32 (rect + 12L)))
    if x1 < x2 && y1 < y2 then
        let b = writeCorner s dst x1 y1 z fill
        let c = writeCorner s b x2 y1 z fill
        let d = writeCorner s c x1 y2 z fill
        let e = writeCorner s d x1 y2 z fill
        let f = writeCorner s e x2 y1 z fill
        writeCorner s f x2 y2 z fill |> ignore
        true
    else false

/// The engine reads viewport and render states from State. Keep the application's while the
/// packet of a clear needs others.
let savePass (s: int64) : unit = move (s + Saved) (s + ViewX) 128L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9RestorePass")>]
let restorePass (s: int64) : unit = move (s + ViewX) (s + Saved) 128L

/// The next packet that clears rectangles in the desktop DLL, or Ok if there is none. D3d9Clear
/// has checked the arguments and set DrawNext, the next rectangle, to zero.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ClearStep")>]
let clearStep (s: int64) (count: int64) (rects: int64) (flags: int64) (fill: int64) (z: int64) : int =
    let frame = get s Frame
    let mutable vertices = 0L
    let mutable i = get s DrawNext
    while i < count && (vertices + 6L) * VertexBytes <= Capacity do
        if writeRect s count rects i fill z (frame + vertices * VertexBytes) then vertices <- vertices + 6L
        i <- i + 1L
    put s DrawNext i
    // Without vertices, the loop only ends after the last rectangle.
    if vertices = 0L then Ok
    else
        let depth = flags >>> 1
        put s PacketVertices vertices
        put s PacketStride VertexBytes
        savePass s
        put s ViewX 0L
        put s ViewY 0L
        put s ViewW (get s TargetWidth)
        put s ViewH (get s TargetHeight)
        put s MinZ 0L
        put s MaxZ One32
        put s Cull 1L
        put s ZEnable depth
        put s ZWrite depth
        put s ZFunc 8L
        put s BlendEnable 0L
        put s ColorWrite (if (flags &&& 1L) <> 0L then 15L else 0L)
        NeedFlush

/// Clear part of the target with a draw: the renderer's own clears cover all of it.
let clearRects (s: int64) (count: int64) (rects: int64) (flags: int64) (fill: int64) (z: int64) : int =
    let rectangles = most count 1L
    let depth = flags >>> 1
    let key = pipelineKey 0L (if depth <> 0L then 8L else 0L) depth (if (flags &&& 1L) <> 0L then 15L else 0L) 1L 0L 0L
    let pipeline = findPipeline s key
    let needed = rectangles * 2L * TriangleBytes
    if pipeline < 0L || needed > chunkBytes s then OutOfVideoMemory
    else
        if not (frameHasRoom s pipeline 1L needed) then OutOfVideoMemory
        elif pendingBytes s + needed > chunkBytes s then NeedFlush
        else
            let bufferEnd = get s Frame + get s Top
            let mutable drawn = 0L
            let mutable i = 0L
            while i < rectangles do
                if writeRect s count rects i fill z (bufferEnd - (drawn + 1L) * 2L * TriangleBytes) then
                    drawn <- drawn + 1L
                i <- i + 1L
            if drawn > 0L then
                appendDraw s pipeline (drawn * 6L) 0L 0L (get s TargetWidth) (get s TargetHeight) 0L One32
            Ok

/// Choose how the desktop DLL clears. Rectangles are drawn, and a draw cannot clear stencil.
/// Without rectangles the engine clears the viewport, and refuses stencil unless that and the
/// scissor test leave all of the target.
let planClear (s: int64) (count: int64) (flags: int64) : int =
    if count = 0L then Ok
    elif (flags &&& 4L) <> 0L then NotAvailable
    else
        put s DrawNext 0L
        NeedFlush

/// In the desktop DLL this only checks: Ok means that EngineClear does the rest, and NeedFlush
/// that D3d9ClearStep provides the packets that clear the rectangles.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9Clear")>]
let clear (s: int64) (count: int64) (rects: int64) (flags: int64) (fill: int64) (z: int64) : int =
    let hasDepth = get s (if isFull s then TargetDepth else HasDepth) <> 0L
    let known = if isFull s && get s TargetStencil <> 0L then 7L else 3L
    if (count = 0L) <> (rects = 0L) || flags < 1L || flags > known ||
       ((flags &&& 2L) <> 0L && (not hasDepth || not (unit32 z))) then InvalidCall
    elif isFull s then planClear s count flags
    elif count <> 0L || get s ViewX <> 0L || get s ViewY <> 0L ||
         get s ViewW <> get s TargetWidth || get s ViewH <> get s TargetHeight then
        clearRects s count rects flags fill z
    else
        let records = get s RecordCount
        // Fold leading clears into the first pass.
        if records > 1L && (records >= MaxRecords || commandBytes s + templateSize s NextPass > Capacity) then
            OutOfVideoMemory
        else
            let record = if records = 1L then recordAt s 0L else recordAt s records
            if records = 1L then write32 (record + RecordFlags) (read32 (record + RecordFlags) ||| flags)
            else
                write32 (record + RecordVertices) 0L
                write32 (record + RecordFlags) flags
                write32 (record + RecordFill) 0L
                write32 (record + RecordDepth) One32
                put s RecordCount (records + 1L)
                put s Used (get s Used + templateSize s NextPass)
            if (flags &&& 1L) <> 0L then write32 (record + RecordFill) fill
            if (flags &&& 2L) <> 0L then write32 (record + RecordDepth) z
            Ok

// --- device state ------------------------------------------------------------

/// The State field of a render state that affects rendering, or 0.
let stateField (key: int64) : int64 =
    if key = 7L then ZEnable
    elif key = 14L then ZWrite
    elif key = 15L then AlphaTest
    elif key = 19L then SrcBlend
    elif key = 20L then DestBlend
    elif key = 22L then Cull
    elif key = 23L then ZFunc
    elif key = 27L then BlendEnable
    elif key = 137L then Lighting
    elif key = 168L then ColorWrite
    elif key = 171L then BlendOp
    elif key = 174L then ScissorTest
    else 0L

/// The only value supported for a render state whose behavior is fixed, or -1 if unknown. The
/// desktop DLL stores FOGENABLE and SPECULARENABLE instead: see inertDefault.
let fixedState (key: int64) : int64 =
    if key = 8L then 3L      // FILLMODE: SOLID
    elif key = 9L then 2L    // SHADEMODE: GOURAUD
    elif key = 16L           // LASTPIXEL
         || key = 136L       // CLIPPING
         || key = 161L then 1L // MULTISAMPLEANTIALIAS, without effect on one sample
    elif key = 26L           // DITHERENABLE
         || key = 28L        // FOGENABLE
         || key = 29L        // SPECULARENABLE
         || key = 52L        // STENCILENABLE
         || key = 151L       // VERTEXBLEND
         || key = 152L       // CLIPPLANEENABLE
         || key = 167L       // INDEXEDVERTEXBLENDENABLE
         || key = 176L       // ANTIALIASEDLINEENABLE
         || key = 194L       // SRGBWRITEENABLE
         || key = 206L then 0L // SEPARATEALPHABLENDENABLE
    else -1L

/// The default of a render state that is only stored here, or -1. Apart from ALPHAREF and
/// ALPHAFUNC, which the engine uses, these only refine features whose enabling state is fixed to
/// off, or lighting, which no draw can use. The desktop DLL stores them, since applications set
/// them regardless. SPECULARENABLE is another exception: while it is on, Engine.fs adds the specular
/// RGB after the fixed-function pixel stage's combine. It does not affect application pixel shaders.
/// So is FOGENABLE: Engine.fs then blends that RGB with FOGCOLOR. Table and vertex fog read FOGSTART and
/// FOGEND or FOGDENSITY, which fogSupported checks. RANGEFOGENABLE affects only vertex fog.
let inertDefault (key: int64) : int64 =
    if key = 24L             // ALPHAREF
       || key = 28L          // FOGENABLE
       || key = 29L          // SPECULARENABLE
       || key = 34L          // FOGCOLOR
       || key = 35L          // FOGTABLEMODE
       || key = 36L          // FOGSTART
       || key = 48L          // RANGEFOGENABLE
       || key = 57L          // STENCILREF
       || key = 139L         // AMBIENT
       || key = 140L         // FOGVERTEXMODE
       || key = 143L         // NORMALIZENORMALS
       || key = 147L         // AMBIENTMATERIALSOURCE
       || key = 148L         // EMISSIVEMATERIALSOURCE
       || key = 175L         // SLOPESCALEDEPTHBIAS
       || key = 185L         // TWOSIDEDSTENCILMODE
       || key = 195L then 0L // DEPTHBIAS
    elif (key >= 53L && key <= 55L)     // STENCILFAIL, STENCILZFAIL, STENCILPASS: KEEP
         || (key >= 186L && key <= 188L) // The same, CCW
         || key = 141L                  // COLORVERTEX
         || key = 142L                  // LOCALVIEWER
         || key = 145L                  // DIFFUSEMATERIALSOURCE
         || key = 208L                  // DESTBLENDALPHA: ZERO
         || key = 209L then 1L          // BLENDOPALPHA: ADD
    elif key = 146L                     // SPECULARMATERIALSOURCE
         || key = 207L then 2L          // SRCBLENDALPHA: ONE
    elif key = 25L                      // ALPHAFUNC: ALWAYS
         || key = 56L                   // STENCILFUNC
         || key = 189L then 8L          // CCW_STENCILFUNC
    elif key = 37L || key = 38L then One32 // FOGEND, FOGDENSITY
    elif key >= 190L && key <= 192L then 15L // COLORWRITEENABLE1 .. 3: only Engine.fs reads the first
    elif key = 58L || key = 59L         // STENCILMASK, STENCILWRITEMASK
         || key = 60L                   // TEXTUREFACTOR
         || key = 162L                  // MULTISAMPLEMASK
         || key = 193L then 0xFFFFFFFFL // BLENDFACTOR
    else -1L

/// Is it a state of inertDefault with a valid value? Those without effect take any, and so does
/// RANGEFOGENABLE. For the fog modes and parameters see fogSupported.
let validInert (key: int64) (value: int64) : bool =
    if key = 24L then value <= 255L                 // ALPHAREF: 8 bits
    elif key = 25L then value >= 1L && value <= 8L  // ALPHAFUNC: NEVER .. ALWAYS
    elif key = 28L || key = 29L then value <= 1L    // FOGENABLE, SPECULARENABLE
    else inertDefault key >= 0L

[<Literal>]
let InertCount = 210L

/// Can these values be in effect together? Both modes have to exist. The table mode, or without one the
/// vertex mode, needs finite parameters: `first` and `last`, in any order, or `density`. Those of the
/// other modes do not matter. This holds even if the draws to come ignore the mode: a vertex shader or
/// pretransformed vertices have no vertex fog.
let fogSupported (enabled: int64) (tableMode: int64) (vertexMode: int64) (first: int64) (last: int64)
                 (density: int64) : bool =
    let mode = if tableMode <> 0L then tableMode else vertexMode
    if enabled = 0L then true
    elif tableMode > FogLinear || vertexMode > FogLinear then false
    elif mode = 0L then true
    elif mode = FogLinear then finite32 first && finite32 last
    else finite32 density

/// The value of a state of inertDefault once `key` has been set to `value`
let inertAfter (s: int64) (key: int64) (value: int64) (state: int64) : int64 =
    if state = key then value else inertState s state

/// Would setting this render state enable fog that fogSupported refuses? Other states never do.
let breaksFog (s: int64) (key: int64) (value: int64) : bool =
    isFull s && (key = FogEnable || (key >= FogTableMode && key <= FogDensity) || key = FogVertexMode) &&
    not (fogSupported (inertAfter s key value FogEnable) (inertAfter s key value FogTableMode)
             (inertAfter s key value FogVertexMode) (inertAfter s key value FogStart)
             (inertAfter s key value FogEnd) (inertAfter s key value FogDensity))

let validState (s: int64) (field: int64) (value: int64) : bool =
    if field = Cull then value >= 1L && value <= 3L
    // The desktop DLL's depth surface can change after this.
    elif field = ZEnable then value = 0L || (value = 1L && (isFull s || get s HasDepth <> 0L))
    elif field = ZFunc then value >= 1L && value <= 8L
    elif field = SrcBlend || field = DestBlend then value >= 1L && value <= 10L
    elif field = BlendOp then value >= 1L && value <= 5L
    elif field = ColorWrite then value <= 15L
    elif field = ScissorTest || field = AlphaTest then value = 0L || (value = 1L && isFull s)
    else value <= 1L

/// Set a render state if the value is valid by itself. The caller has to see to breaksFog.
let storeRenderState (s: int64) (key: int64) (value: int64) : int =
    let field = stateField key
    if field <> 0L then
        if validState s field value then
            put s field value
            Ok
        else InvalidCall
    // Before fixedState, which also has FOGENABLE and SPECULARENABLE: turning those off must be
    // stored too.
    elif isFull s && validInert key value then
        write32 (s + InertStates + key * 4L) value
        Ok
    elif fixedState key = value then Ok
    else InvalidCall

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9SetRenderState")>]
let setRenderState (s: int64) (key: int64) (value: int64) : int =
    if breaksFog s key value then InvalidCall else storeRenderState s key value

/// The current value of a render state, or -1 if it is unknown.
let stateValue (s: int64) (key: int64) : int64 =
    let field = stateField key
    if field <> 0L then get s field
    elif isFull s && inertDefault key >= 0L then read32 (s + InertStates + key * 4L)
    else fixedState key

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9GetRenderState")>]
let getRenderState (s: int64) (key: int64) (out: int64) : int =
    let value = stateValue s key
    if out = 0L || value < 0L || isPure s then InvalidCall
    else
        write32 out value
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9SetFVF")>]
let setFVF (s: int64) (fvf: int64) : int =
    let size = fvfSize fvf
    if size < 0L then InvalidCall
    else
        put s Fvf fvf
        put s VertexSize size
        put s DiffuseOffset (diffuseOffset fvf)
        put s Transformed (flag ((fvf &&& 0x400EL) = 4L))
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9GetFVF")>]
let getFVF (s: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        write32 out (get s Fvf)
        Ok

/// All of the render target, which is also what SetRenderTarget selects.
let resetViewport (s: int64) : unit =
    put s ViewX 0L
    put s ViewY 0L
    put s ViewW (get s TargetWidth)
    put s ViewH (get s TargetHeight)
    put s MinZ 0L
    put s MaxZ One32

/// The whole target. This leaves the scissor test on or off.
let resetScissor (s: int64) : unit =
    write32 (s + Scissor) 0L
    write32 (s + Scissor + 4L) 0L
    write32 (s + Scissor + 8L) (get s TargetWidth)
    write32 (s + Scissor + 12L) (get s TargetHeight)

/// Record the size of the render target that SetRenderTarget has bound. This always resets the
/// viewport and scissor rectangle, even if the target was bound before.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9SetTarget")>]
let setTarget (s: int64) (width: int64) (height: int64) : unit =
    put s TargetWidth width
    put s TargetHeight height
    resetViewport s
    resetScissor s

/// Any rectangle is valid. The engine clips it to the target.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9SetScissor")>]
let setScissorRect (s: int64) (rect: int64) : int =
    if rect = 0L then InvalidCall
    else
        move (s + Scissor) rect 16L
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9GetScissor")>]
let getScissorRect (s: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        move out (s + Scissor) 16L
        Ok

/// Negative zero is zero.
let depthBound (bits: int64) : int64 = if bits = 0x80000000L then 0L else bits

/// Is the D3DVIEWPORT9 valid for some render target?
let validViewport (viewport: int64) : bool =
    let maxZ = depthBound (read32 (viewport + 20L))
    read32 (viewport + 8L) <> 0L && read32 (viewport + 12L) <> 0L &&
    maxZ <= One32 && depthBound (read32 (viewport + 16L)) <= maxZ

/// Is it inside the current one?
let viewportFits (s: int64) (viewport: int64) : bool =
    read32 viewport + read32 (viewport + 8L) <= get s TargetWidth &&
    read32 (viewport + 4L) + read32 (viewport + 12L) <= get s TargetHeight

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9SetViewport")>]
let setViewport (s: int64) (viewport: int64) : int =
    if viewport = 0L then InvalidCall
    elif not (validViewport viewport) || not (viewportFits s viewport) then InvalidCall
    else
        put s ViewX (read32 viewport)
        put s ViewY (read32 (viewport + 4L))
        put s ViewW (read32 (viewport + 8L))
        put s ViewH (read32 (viewport + 12L))
        put s MinZ (depthBound (read32 (viewport + 16L)))
        put s MaxZ (depthBound (read32 (viewport + 20L)))
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9GetViewport")>]
let getViewport (s: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        write32 out (get s ViewX)
        write32 (out + 4L) (get s ViewY)
        write32 (out + 8L) (get s ViewW)
        write32 (out + 12L) (get s ViewH)
        write32 (out + 16L) (get s MinZ)
        write32 (out + 20L) (get s MaxZ)
        Ok

/// The matrix for D3DTS_WORLD, VIEW or PROJECTION, or 0 for any other transform.
let transformAt (s: int64) (state: int64) : int64 =
    if state = 256L then s + Transforms
    elif state = 2L then s + Transforms + 64L
    elif state = 3L then s + Transforms + 128L
    else 0L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9SetTransform")>]
let setTransform (s: int64) (state: int64) (matrix: int64) : int =
    let target = transformAt s state
    if target = 0L || matrix = 0L then InvalidCall
    else
        move target matrix 64L
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9GetTransform")>]
let getTransform (s: int64) (state: int64) (out: int64) : int =
    let source = transformAt s state
    if source = 0L || out = 0L || isPure s then InvalidCall
    else
        move out source 64L
        Ok

/// transform <- matrix * transform
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9MultiplyTransform")>]
let multiplyTransform (s: int64) (state: int64) (matrix: int64) : int =
    let target = transformAt s state
    if target = 0L || matrix = 0L then InvalidCall
    else
        let mutable i = 0L
        while i < 16L do
            let row = matrix + (i >>> 2) * 16L
            let column = target + (i &&& 3L) * 4L
            write32 (s + Args + i * 4L)
                (toSingle (readSingle row * readSingle column +
                           readSingle (row + 4L) * readSingle (column + 16L) +
                           readSingle (row + 8L) * readSingle (column + 32L) +
                           readSingle (row + 12L) * readSingle (column + 48L)))
            i <- i + 1L
        move target (s + Args) 64L
        Ok

// --- state blocks (desktop DLL only) -------------------------------------------
// While Recording is set, d3d9.c calls the D3d9Record entries instead of the setters. They
// check a value as its setter does, but leave the device alone.

let cellAt (block: int64) (cell: int64) : int64 = block + BlockValues + cell * 4L
let isMarked (block: int64) (cell: int64) : bool = ptrRead8 (block + BlockMarks + cell) <> 0
let markCell (block: int64) (cell: int64) : unit = ptrWrite8 (block + BlockMarks + cell) 1

/// Record a value that has been checked.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9RecordCell")>]
let recordCell (s: int64) (cell: int64) (value: int64) : unit =
    let block = get s Recording
    write32 (cellAt block cell) value
    markCell block cell

/// Record a structure of `size` bytes.
let recordCells (s: int64) (cell: int64) (source: int64) (size: int64) : unit =
    let block = get s Recording
    move (cellAt block cell) source size
    markCell block cell

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9RecordRenderState")>]
let recordRenderState (s: int64) (key: int64) (value: int64) : int =
    let field = stateField key
    // Every known key is below InertCount, so it has a cell.
    let valid =
        if field <> 0L then validState s field value
        else fixedState key = value || validInert key value
    if not valid then InvalidCall
    else
        recordCell s key value
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9RecordFVF")>]
let recordFVF (s: int64) (fvf: int64) : int =
    if fvfSize fvf < 0L then InvalidCall
    else
        recordCell s CellFvf fvf
        Ok

/// The render target may be another one by the time the block is applied, so its size is
/// checked then.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9RecordViewport")>]
let recordViewport (s: int64) (viewport: int64) : int =
    if viewport = 0L then InvalidCall
    elif not (validViewport viewport) then InvalidCall
    else
        recordCells s CellViewport viewport 24L
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9RecordScissor")>]
let recordScissor (s: int64) (rect: int64) : int =
    if rect = 0L then InvalidCall
    else
        recordCells s CellScissor rect 16L
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9RecordTransform")>]
let recordTransform (s: int64) (state: int64) (matrix: int64) : int =
    let target = transformAt s state
    if target = 0L || matrix = 0L then InvalidCall
    else
        recordCells s (CellTransforms + ((target - (s + Transforms)) >>> 2)) matrix 64L
        Ok

/// The value of a state of inertDefault once the block has been applied
let inertAfterBlock (s: int64) (block: int64) (key: int64) : int64 =
    if isMarked block key then read32 (cellAt block key) else inertState s key

/// Apply the states that belong to this module. The recorded values are valid by themselves, but the
/// viewport may not fit the render target, and the fog states may not go together, or not with those
/// of the device that the block leaves alone. Then nothing changes.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9ApplyBlock")>]
let applyBlock (s: int64) (block: int64) : int =
    let viewport = isMarked block CellViewport
    if get s Recording <> 0L || (viewport && not (viewportFits s (cellAt block CellViewport))) ||
       not (fogSupported (inertAfterBlock s block FogEnable) (inertAfterBlock s block FogTableMode)
                (inertAfterBlock s block FogVertexMode) (inertAfterBlock s block FogStart)
                (inertAfterBlock s block FogEnd) (inertAfterBlock s block FogDensity)) then InvalidCall
    else
        let mutable key = 0L
        while key < InertCount do
            // Not setRenderState: only the final fog states have to go together, not those on the way.
            if isMarked block key then storeRenderState s key (read32 (cellAt block key)) |> ignore
            key <- key + 1L
        if viewport then setViewport s (cellAt block CellViewport) |> ignore
        if isMarked block CellScissor then setScissorRect s (cellAt block CellScissor) |> ignore
        let mutable i = 0L
        while i < 3L do
            let cell = CellTransforms + i * 16L
            if isMarked block cell then move (s + Transforms + i * 64L) (cellAt block cell) 64L
            i <- i + 1L
        if isMarked block CellFvf then
            let fvf = read32 (cellAt block CellFvf)
            // Captured before the application had set any
            if fvf = 0L then put s Fvf 0L else setFVF s fvf |> ignore
        Ok

/// Replace the values in the block with the current ones. This works on a pure device.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9CaptureBlock")>]
let captureBlock (s: int64) (block: int64) : int =
    if get s Recording <> 0L then InvalidCall
    else
        let mutable key = 0L
        while key < InertCount do
            if isMarked block key then write32 (cellAt block key) (stateValue s key)
            key <- key + 1L
        if isMarked block CellViewport then getViewport s (cellAt block CellViewport) |> ignore
        if isMarked block CellScissor then getScissorRect s (cellAt block CellScissor) |> ignore
        let mutable i = 0L
        while i < 3L do
            let cell = CellTransforms + i * 16L
            if isMarked block cell then move (cellAt block cell) (s + Transforms + i * 64L) 64L
            i <- i + 1L
        if isMarked block CellFvf then write32 (cellAt block CellFvf) (get s Fvf)
        Ok

/// Bind a texture or shader. None can be created, so only unbinding is possible.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9BindNothing")>]
let bindNothing (stage: int64) (object: int64) : int =
    if stage > 7L || object <> 0L then InvalidCall else Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9GetNothing")>]
let getNothing (stage: int64) (out: int64) : int =
    if stage > 7L || out = 0L then InvalidCall
    else
        ptrWrite64 out 0L
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9SetSoftwareVP")>]
let setSoftwareVP (s: int64) (software: int64) : int =
    // Only a mixed device, which cannot be created, may switch.
    let current = not (isFull s) || (get s CreationFlags &&& 0x20L) <> 0L
    if (software <> 0L) = current then Ok else InvalidCall

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9BeginScene")>]
let beginScene (s: int64) : int =
    if get s InScene <> 0L || get s Lost <> 0L then InvalidCall
    else
        put s InScene 1L
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9EndScene")>]
let endScene (s: int64) : int =
    if get s InScene = 0L then InvalidCall
    else
        put s InScene 0L
        Ok

/// Can the frame be presented this way? If so, d3d9.c submits it, after an upload if
/// NeedFlush says that the pending vertices do not fit beside the commands.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9CheckPresent")>]
let checkPresent (s: int64) (src: int64) (dst: int64) (target: int64) (dirty: int64) : int =
    if get s InScene <> 0L || src <> 0L || dst <> 0L || dirty <> 0L ||
       (target <> 0L && target <> get s Window) then InvalidCall
    elif isFull s then (if get s Lost <> 0L then DeviceLost else Ok)
    elif commandBytes s + pendingBytes s > Capacity then NeedFlush
    else Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9CooperativeLevel")>]
let cooperativeLevel (s: int64) (windowExists: int64) : int =
    if windowExists = 0L then DeviceLost
    elif get s Lost <> 0L then DeviceNotReset
    else Ok

// --- objects and lifetime ----------------------------------------------------

let addRefTo (s: int64) (self: int64) (kind: int64) : int64 =
    if kind = KindFactory then
        put s FactoryRefs (get s FactoryRefs + 1L)
        get s FactoryRefs
    elif kind = KindDevice then
        put s DeviceRefs (get s DeviceRefs + 1L)
        get s DeviceRefs
    elif kind = KindBlock then
        // d3d9.c holds the device reference of a block, from its creation to its end.
        put self BlockRefs (get self BlockRefs + 1L)
        get self BlockRefs
    else addBufferRef s self

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9AddRef")>]
let addRef (s: int64) (self: int64) (kind: int64) : int64 = addRefTo s self kind

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9Release")>]
let release (s: int64) (self: int64) (kind: int64) : int64 =
    if kind = KindFactory then
        let refs = get s FactoryRefs
        if refs = 0L then 0L
        else
            put s FactoryRefs (refs - 1L)
            refs - 1L
    elif kind = KindDevice then releaseDevice s
    elif kind = KindBlock then
        put self BlockRefs (get self BlockRefs - 1L)
        get self BlockRefs
    else releaseBuffer s self

let sameIid (s: int64) (iid: int64) (index: int64) : bool =
    let known = ptrRead64 (get s Iids + index * 8L)
    ptrRead64 iid = ptrRead64 known && ptrRead64 (iid + 8L) = ptrRead64 (known + 8L)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9Query")>]
let query (s: int64) (self: int64) (kind: int64) (iid: int64) (out: int64) : int =
    if out = 0L then BadPointer
    else
        ptrWrite64 out 0L
        if iid = 0L then BadPointer
        elif sameIid s iid 0L || sameIid s iid kind ||
             ((kind = KindVertex || kind = KindIndex) && sameIid s iid IidResource) then
            addRefTo s self kind |> ignore
            ptrWrite64 out self
            Ok
        else NoInterface

/// GetDirect3D and GetDevice.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9GetParent")>]
let getParent (s: int64) (kind: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        addRefTo s 0L kind |> ignore
        ptrWrite64 out (get s (if kind = KindFactory then Factory else Device))
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9CreateFactory")>]
let createFactory (s: int64) (version: int64) : int64 =
    if version <> 32L then 0L
    else
        addRefTo s 0L KindFactory |> ignore
        get s Factory

// --- capabilities ------------------------------------------------------------

/// D32F_LOCKABLE, D24X8 and D16 are all D32F in the renderer. An application cannot tell it from
/// the last two, neither of which can be locked, except by its greater precision. The desktop
/// DLL also has D24S8, whose stencil can be cleared but not tested.
let isDepthFormat (s: int64) (format: int64) : bool =
    format = 82L || format = 77L || format = 80L || (format = 75L && isFull s)

/// A depth format to report as supported. The desktop DLL can create D32F_LOCKABLE but not lock
/// it, so it does not advertise that format.
let private isQueryableDepth (s: int64) (format: int64) : bool =
    isDepthFormat s format && not (format = 82L && isFull s)

/// A back buffer format: X8R8G8B8, and in the desktop DLL A8R8G8B8.
let isColorFormat (s: int64) (format: int64) : bool = format = 22L || (format = 21L && isFull s)

/// A render target format: any of those, and in the desktop DLL A16B16G16R16F.
let isTargetFormat (s: int64) (format: int64) : bool = isColorFormat s format || (format = 113L && isFull s)

let deviceType (s: int64) (adapter: int64) (kind: int64) (display: int64) (buffer: int64) (windowed: int64) : int =
    if adapter <> 0L then InvalidCall
    elif kind = 1L && (windowed <> 0L || isFull s) && display = 22L && (buffer = 0L || isColorFormat s buffer) then Ok
    else NotAvailable

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9CheckType")>]
let checkType (s: int64) (adapter: int64) (kind: int64) (display: int64) (buffer: int64) (windowed: int64) : int =
    deviceType s adapter kind display buffer windowed

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9CheckFormat")>]
let checkFormat (s: int64) (adapter: int64) (kind: int64) (display: int64) (usage: int64) (resource: int64)
                (format: int64) : int =
    let supported = deviceType s adapter kind display display 1L
    if supported <> Ok then supported
    // Surfaces: RENDERTARGET or DEPTHSTENCIL
    elif resource = 1L && ((usage = 1L && isColorFormat s format) || (usage = 2L && isQueryableDepth s format)) then Ok
    else NotAvailable

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9CheckSamples")>]
let checkSamples (s: int64) (adapter: int64) (kind: int64) (format: int64) (windowed: int64) (samples: int64)
                 (levels: int64) : int =
    // Beyond D3DMULTISAMPLE_16_SAMPLES is not a sample type at all. The compact DLL does not
    // tell that from one it lacks.
    if adapter <> 0L || (isFull s && samples > 16L) then InvalidCall
    elif kind <> 1L || (windowed = 0L && not (isFull s)) || samples <> 0L ||
         not (isTargetFormat s format || isQueryableDepth s format) then NotAvailable
    else
        if levels <> 0L then write32 levels 1L
        Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9CheckDepth")>]
let checkDepth (s: int64) (adapter: int64) (kind: int64) (display: int64) (buffer: int64) (depth: int64) : int =
    let supported = deviceType s adapter kind display display 1L
    if supported <> Ok then supported
    elif isTargetFormat s buffer && isQueryableDepth s depth then Ok
    else NotAvailable

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9GetCaps")>]
let getCaps (s: int64) (adapter: int64) (kind: int64) (out: int64) (size: int64) : int =
    if out = 0L || adapter <> 0L then InvalidCall
    elif kind <> 1L then NotAvailable
    else
        move out (get s Caps) size
        Ok

/// Copy a structure that d3d9.c has filled in.
[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9CopyOut")>]
let copyOut (out: int64) (source: int64) (size: int64) : int =
    if out = 0L then InvalidCall
    else
        move out source size
        Ok

// --- device creation ---------------------------------------------------------

/// The back buffer size that a requested size selects. Zero is that of the client area; a
/// minimized window has none, but a back buffer needs at least one pixel.
let extent (s: int64) (requested: int64) (client: int64) (fixedSize: int64) : int64 =
    if not (isFull s) then (if requested = 0L then get s fixedSize else requested)
    elif requested = 0L then most 1L (get s client)
    else requested

/// Check D3DPRESENT_PARAMETERS against the one swap chain there is.
let checkParameters (s: int64) (pp: int64) (window: int64) : int =
    let width = extent s (read32 pp) ClientWidth BackWidth
    let height = extent s (read32 (pp + 4L)) ClientHeight BackHeight
    let validSize =
        if isFull s then width <= MaxWidth && height <= MaxHeight
        else width = get s BackWidth && height = get s BackHeight
    let target = ptrRead64 (pp + 32L)
    let interval = read32 (pp + 60L)
    if (target <> 0L && target <> window) ||
       read32 (pp + 12L) > 1L ||                     // BackBufferCount
       read32 (pp + 16L) <> 0L ||                    // MultiSampleType
       read32 (pp + 20L) <> 0L ||                    // MultiSampleQuality
       read32 (pp + 24L) <> 1L ||                    // SwapEffect: DISCARD
       // Flags: DISCARD_DEPTHSTENCIL is a permission, which is not used.
       (read32 (pp + 52L) &&& 0xFFFFFFFDL) <> 0L ||
       (read32 (pp + 56L) <> 0L && read32 (pp + 56L) <> 60L) || // FullScreen_RefreshRateInHz
       (interval <> 0L && interval <> 1L && interval <> 0x80000000L) then InvalidCall
    else
        let supported = deviceType s 0L 1L 22L (read32 (pp + 8L)) (read32 (pp + 40L))
        if supported <> Ok then supported
        elif not validSize ||
             (read32 (pp + 44L) <> 0L && not (isDepthFormat s (read32 (pp + 48L)))) then NotAvailable
        else Ok

/// Default state for a new or reset device, and the parameters actually in use.
let initialize (s: int64) (pp: int64) : unit =
    let depth = flag (read32 (pp + 44L) <> 0L)
    let width = extent s (read32 pp) ClientWidth BackWidth
    let height = extent s (read32 (pp + 4L)) ClientHeight BackHeight
    write32 pp width
    write32 (pp + 4L) height
    if read32 (pp + 8L) = 0L then write32 (pp + 8L) 22L
    write32 (pp + 12L) 1L
    put s BackWidth width
    put s BackHeight height
    put s TargetWidth width
    put s TargetHeight height
    put s TargetDepth depth
    put s Lost 0L
    put s InScene 0L
    put s HasDepth depth
    put s DepthValid 0L
    put s Fvf 0L
    resetViewport s
    resetScissor s
    put s ScissorTest 0L
    put s AlphaTest 0L
    put s Cull 3L
    put s ZEnable depth
    put s ZWrite 1L
    put s ZFunc 4L
    put s Lighting 1L
    put s BlendEnable 0L
    put s SrcBlend 2L
    put s DestBlend 1L
    put s BlendOp 1L
    put s ColorWrite 15L
    let mutable i = 0L
    while i < 48L do
        // Identity: elements 0, 5, 10 and 15 of each matrix
        let element = i &&& 15L
        let diagonal = element = 0L || element = 5L || element = 10L || element = 15L
        write32 (s + Transforms + i * 4L) (if diagonal then One32 else 0L)
        i <- i + 1L
    if isFull s then
        i <- 0L
        while i < InertCount do
            write32 (s + InertStates + i * 4L) (inertDefault i)
            i <- i + 1L
    else startFrame s

/// Are these D3DCREATE flags supported?
let validCreation (s: int64) (flags: int64) : bool =
    if isFull s then
        // One of SOFTWARE_ and HARDWARE_VERTEXPROCESSING, optionally with FPU_PRESERVE and
        // NOWINDOWCHANGES. PUREDEVICE needs HARDWARE_VERTEXPROCESSING. Nothing here locks, so
        // MULTITHREADED would be a false promise.
        let processing = flags &&& 0xF0L
        (processing = 0x20L || processing = 0x40L || processing = 0x50L || processing = 0x80L) && (flags &&& 0x8F6L) = flags
    else
        // SOFTWARE_VERTEXPROCESSING, optionally with FPU_PRESERVE and MULTITHREADED,
        // which one thread and SSE arithmetic satisfy.
        (flags &&& 0xFFFFFFF9L) = 0x20L

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9CreateDevice")>]
let createDevice (s: int64) (adapter: int64) (kind: int64) (window: int64) (windowExists: int64) (flags: int64)
                 (pp: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        ptrWrite64 out 0L
        if pp = 0L || windowExists = 0L || adapter <> 0L || not (validCreation s flags) then InvalidCall
        elif kind <> 1L then NotAvailable
        else
            let supported = checkParameters s pp window
            if supported <> Ok then supported
            elif get s DeviceRefs <> 0L then OutOfVideoMemory
            else
                put s Window window
                put s CreationFlags flags
                initialize s pp
                put s FactoryRefs (get s FactoryRefs + 1L)
                put s DeviceRefs 1L
                ptrWrite64 out (get s Device)
                Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9Reset")>]
let reset (s: int64) (pp: int64) : int =
    if pp = 0L then InvalidCall
    else
        let supported = checkParameters s pp (get s Window)
        // The application must first release everything in D3DPOOL_DEFAULT.
        let mutable held = false
        let mutable i = 0L
        while i < get s BufferLimit do
            let buffer = get s Buffers + i * BufferStride
            if get buffer BufferLive <> 0L && get buffer BufferRefs <> 0L && get buffer BufferPool = 0L then held <- true
            i <- i + 1L
        if supported <> Ok then supported
        elif held then InvalidCall
        else
            unbindAll s
            initialize s pp
            Ok

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="D3d9GetCreation")>]
let getCreation (s: int64) (out: int64) : int =
    if out = 0L then InvalidCall
    else
        write32 out 0L
        write32 (out + 4L) 1L
        ptrWrite64 (out + 8L) (get s (if isFull s then FocusWindow else Window))
        write32 (out + 16L) (get s CreationFlags)
        Ok
