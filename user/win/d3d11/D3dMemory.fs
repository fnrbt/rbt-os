/// Raw memory, the layout of the static block owned by abi.c, and its byte arena.
/// `s` is always the address of that block. Nothing here or above allocates on the F# heap.
module D3dMemory

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let read8 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read32")>]
let read32 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read64")>]
let read64 (address: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write8")>]
let write8 (address: int64) (value: int) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write16")>]
let write16 (address: int64) (value: int) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write32")>]
let write32 (address: int64) (value: int) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write64")>]
let write64 (address: int64) (value: int64) : unit = failwith "intrinsic"

// Leaf functions in abi.c. None may call back into this library.
[<CompilerIntrinsic("win64:RbtD3d11IsWindow")>]
let isWindow (window: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtD3d11WindowSize")>]
let windowSize (window: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtD3d11Alloc")>]
let hostAlloc (bytes: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtD3d11Free")>]
let hostFree (ptr: int64) : unit = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtD3d11Submit")>]
let submitFrame (window: int64) (frame: int64) (bytes: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtD3d11SubmitPresent1")>]
let submitFramePresent1 (window: int64) (frame: int64) (bytes: int64) (surface: int64) (extentWH: int64) (dirtyFlags: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtD3d11DmaAlloc")>]
let dmaAlloc (bytes: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtD3d11DmaUploadBuf")>]
let dmaUploadBuf (gpuHandle: int64) (cpuPtr: int64) (bytes: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtD3d11DmaUploadTex")>]
let dmaUploadTex (gpuHandle: int64) (cpuPtr: int64) (xy: int64) (wh: int64) (pitchFmt: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtD3d11DirectCacheLookup")>]
let directCacheLookup (keyA: int64) (keyB: int64) (keyC: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtD3d11DirectCacheInsert")>]
let directCacheInsert (keyA: int64) (keyB: int64) (keyC: int64) (slotPlusOne: int64) : unit = failwith "intrinsic"

// --- HRESULT ---------------------------------------------------------------

let [<Literal>] Ok = 0
let [<Literal>] False = 1
let [<Literal>] NotImplemented = 0x80004001
let [<Literal>] NoInterface = 0x80004002
let [<Literal>] BadPointer = 0x80004003
let [<Literal>] Failure = 0x80004005
let [<Literal>] AccessDenied = 0x80070005
let [<Literal>] OutOfMemory = 0x8007000E
let [<Literal>] InvalidArgument = 0x80070057
let [<Literal>] InvalidCall = 0x887A0001
let [<Literal>] NotFound = 0x887A0002
let [<Literal>] Unsupported = 0x887A0004
let [<Literal>] DeviceRemoved = 0x887A0005
let [<Literal>] DeviceHung = 0x887A0006
let [<Literal>] DriverError = 0x887A0020
let [<Literal>] NotAvailable = 0x887A0022
let [<Literal>] SdkMissing = 0x887A002D

// --- struct State (abi.c asserts every offset) ------------------------------

let [<Literal>] SHandle = 0L
let [<Literal>] SAdapter = 8L
let [<Literal>] SFactory = 16L
let [<Literal>] SDevice = 24L
let [<Literal>] SContext = 32L
let [<Literal>] SChain = 40L
let [<Literal>] SPass = 48L
let [<Literal>] SRemoved = 56L
let [<Literal>] SCommands = 60L
let [<Literal>] SStreamBytes = 64L
let [<Literal>] SPayloadBytes = 68L
let [<Literal>] SGrants = 72L
let [<Literal>] SNextPipeline = 76L
let [<Literal>] SFlags = 80L
let [<Literal>] SLevel = 84L
let [<Literal>] STopology = 92L
let [<Literal>] SVertexShader = 96L
let [<Literal>] SPixelShader = 104L
let [<Literal>] SLayout = 112L
let [<Literal>] STarget = 120L
let [<Literal>] SIndexBuffer = 128L
let [<Literal>] SIndexFormat = 136L
let [<Literal>] SIndexOffset = 140L
let [<Literal>] SViewports = 144L
let [<Literal>] SScissors = 148L
let [<Literal>] SSampleMask = 152L
let [<Literal>] SStencilRef = 156L
let [<Literal>] SVtables = 160L
let [<Literal>] SInterfaces = 168L
let [<Literal>] SBlend = 176L
let [<Literal>] SVertex = 192L       // 32 x { u64 buffer; u32 stride, offset }
let [<Literal>] SViewport = 704L     // 16 x 6 floats
let [<Literal>] SScissor = 1088L     // 16 x 4 ints
let [<Literal>] SGrantBytes = 1344L  // 256 x u32
let [<Literal>] SPipelines = 2368L   // 32 x { u64 gpu, vs, ps, layout; u32 topology, stateHash, stride[16]; u64 bgl }
// D3D11.1 + DXGI 1.2 state block
let [<Literal>] SMaxFrameLatency = 5952L
let [<Literal>] SGpuThreadPriority = 5956L
let [<Literal>] SMtProtected = 5960L
let [<Literal>] SMtDepth = 5964L
let [<Literal>] SQueryClock = 5968L
let [<Literal>] SContextState = 5976L
let [<Literal>] SChainScaling = 5984L
let [<Literal>] SChainAlpha = 5988L
let [<Literal>] SChainStereo = 5992L
let [<Literal>] SChainRotation = 5996L
let [<Literal>] SChainBgColor = 6000L       // 4 x f32 bits
let [<Literal>] SChainDirtyCount = 6016L
let [<Literal>] SChainPresentFlags = 6020L
let [<Literal>] SChainDirtyRect = 6024L     // 4 x i32: left, top, right, bottom
let [<Literal>] SCBuf = 6040L               // 3 stages x 14 slots x { u64 buffer; u32 first, count }
// ANGLE / D3D11.1 pipeline state & resource bindings
let [<Literal>] SBlendState = 6712L
let [<Literal>] SDepthState = 6720L
let [<Literal>] SRasterState = 6728L
let [<Literal>] SDepthTarget = 6736L
let [<Literal>] SDrawCount = 6744L
let [<Literal>] SPresentCount = 6752L
let [<Literal>] SSrv = 6760L                // 2 stages (VS, PS) x 16 slots x u64
let [<Literal>] SSampler = 7016L            // 2 stages (VS, PS) x 16 slots x u64
// 7272..7280 padding
let [<Literal>] SObjects = 7280L            // 512 x struct Object
let [<Literal>] SStream = 89200L            // 65536 bytes
let [<Literal>] SPayload = 154736L          // 65536 bytes
let [<Literal>] SFrame = 220272L            // 65536 bytes
let [<Literal>] SArena = 285808L            // 65536 bytes

let [<Literal>] MaxGrants = 256
let [<Literal>] MaxPipelines = 32
let [<Literal>] PipelineBytes = 112L
let [<Literal>] MaxObjects = 512
let [<Literal>] ObjectBytes = 160L
let [<Literal>] FrameBytes = 65536L
let [<Literal>] ArenaBytes = 65536L
/// Largest buffer or shader when host VirtualAlloc is available (16 MiB); compact arena still caps fallback.
let [<Literal>] MaxDataBytes = 16777216L
/// Largest 2D texture backing allocation (64 MiB).
let [<Literal>] MaxTexBytes = 67108864L

let [<Literal>] StageVS = 0
let [<Literal>] StagePS = 1
let [<Literal>] StageCS = 2
let [<Literal>] MaxCBufSlots = 14
let [<Literal>] CBufSlotBytes = 16L
let [<Literal>] CBufStageBytes = 224L // 14 * 16
let [<Literal>] MaxSrvSlots = 16
let [<Literal>] MaxSamplerSlots = 16

// --- struct Object ----------------------------------------------------------

let [<Literal>] OVtable = 0L
let [<Literal>] ODxgi = 8L      // Device only: its IDXGIDevice2 interface.
let [<Literal>] OKind = 16L
let [<Literal>] ORefs = 20L     // References held by the application.
let [<Literal>] OBinds = 24L    // References held by the context or another object.
let [<Literal>] OFlags = 28L    // Buffer/Texture: active map mode. Vertex shader: input count. Query: state.
let [<Literal>] OGpu = 32L      // Wire handle, zero until first used. Query: monotonic timestamp.
let [<Literal>] OData = 40L     // Arena, DMA, or VirtualAlloc block.
let [<Literal>] OSize = 48L     // Bytes, or input layout element count.
let [<Literal>] ODirty = 52L    // Buffer: needs upload. Texture: bit0=clear pending, bit1=data dirty.
let [<Literal>] OLink = 56L     // View and swap chain: texture/resource. Texture: wire view handle.
let [<Literal>] ODesc = 64L     // 72 bytes: resource/view/chain/query/state descriptor.
let [<Literal>] OExtra = 136L   // Swap chain: present count. Resource: eviction priority.
let [<Literal>] OExtra2 = 140L  // ContextState: flags. Allocation source: bit0 = host VirtualAlloc.
let [<Literal>] OMultithread = 144L // Device & Context: ID3D10Multithread interface.

// Texture fields inside ODesc (64..136, 72 bytes)
let [<Literal>] OTexWidth = 64L
let [<Literal>] OTexHeight = 68L
let [<Literal>] OTexMips = 72L
let [<Literal>] OTexArray = 76L
let [<Literal>] OTexFormat = 80L
let [<Literal>] OTexSampleCount = 84L
let [<Literal>] OTexSampleQuality = 88L
let [<Literal>] OTexUsage = 92L
let [<Literal>] OTexBind = 96L
let [<Literal>] OTexCpuAccess = 100L
let [<Literal>] OTexMisc = 104L
let [<Literal>] OTexClearColor = 108L // 16 bytes: 4 x float32 bits (or depth+stencil for DS textures)
let [<Literal>] OTexPitch = 124L      // row pitch in bytes
let [<Literal>] OTexBpp = 128L        // bytes per pixel (or 0 for block-compressed)
let [<Literal>] OTexFlags = 132L      // bit 0: swapchain backbuffer

let [<Literal>] KDevice = 1
let [<Literal>] KContext = 2
let [<Literal>] KChain = 3
let [<Literal>] KTexture = 4
let [<Literal>] KView = 5
let [<Literal>] KBuffer = 6
let [<Literal>] KLayout = 7
let [<Literal>] KVertexShader = 8
let [<Literal>] KPixelShader = 9
let [<Literal>] KQuery = 10
let [<Literal>] KContextState = 11
let [<Literal>] VtableMultithread = 12
let [<Literal>] KSrv = 13
let [<Literal>] KDsv = 14
let [<Literal>] KBlendState = 15
let [<Literal>] KDepthState = 16
let [<Literal>] KRasterState = 17
let [<Literal>] KSamplerState = 18
let [<Literal>] VtableDxgiResource = 19

// Input layout elements: i32 location (-1 = unused by the shader), slot,
// offset, wire format, step mode, size.
let [<Literal>] ElementBytes = 24L

let [<Literal>] Width = 320
let [<Literal>] Height = 200

let readU32 (address: int64) : int64 = int64 (read32 address) &&& 0xffffffffL

let copy (target: int64) (source: int64) (count: int64) : unit =
    let mutable i = 0L
    while i + 8L <= count do
        write64 (target + i) (read64 (source + i))
        i <- i + 8L
    while i < count do
        write8 (target + i) (read8 (source + i))
        i <- i + 1L

/// Overlap-safe byte copy (memmove semantics) for CopySubresourceRegion.
let copyMove (target: int64) (source: int64) (count: int64) : unit =
    if target = source || count <= 0L then ()
    elif target < source || target >= source + count then copy target source count
    else
        let mutable i = count - 1L
        while i >= 0L do
            write8 (target + i) (read8 (source + i))
            i <- i - 1L

/// Accepts a null address, as optional out parameters do.
let zero (target: int64) (count: int64) : unit =
    if target <> 0L then
        let mutable i = 0L
        while i + 8L <= count do
            write64 (target + i) 0L
            i <- i + 8L
        while i < count do
            write8 (target + i) 0
            i <- i + 1L

// --- arena & host allocator -------------------------------------------------
// Consecutive blocks, each with a 16-byte header: u32 size including the
// header, u32 used. Free neighbours are merged while searching.
// On desktop builds, allocations that don't fit in the compact arena fall back
// transparently to hostAlloc (VirtualAlloc).

let allocateArena (s: int64) (bytes: int64) : int64 =
    let start = s + SArena
    let finish = start + ArenaBytes
    if read32 start = 0 then write32 start (int ArenaBytes)
    let need = ((bytes + 15L) &&& -16L) + 16L
    let mutable p = start
    let mutable found = 0L
    while found = 0L && p < finish do
        if read32 (p + 4L) = 0 then
            let mutable next = p + readU32 p
            while next < finish && read32 (next + 4L) = 0 do
                write32 p (int (readU32 p + readU32 next))
                next <- p + readU32 p
            let size = readU32 p
            if size >= need then
                if size > need then
                    write32 (p + need) (int (size - need))
                    write32 (p + need + 4L) 0
                    write32 p (int need)
                write32 (p + 4L) 1
                found <- p + 16L
        p <- p + readU32 p
    found

/// First fit in static arena for small blocks; VirtualAlloc for large/overflow blocks in desktop mode.
let allocate (s: int64) (bytes: int64) : int64 =
    if bytes <= 0L then 0L
    elif bytes <= 32768L then
        let a = allocateArena s bytes
        if a <> 0L then a else hostAlloc bytes
    else
        let h = hostAlloc bytes
        if h <> 0L then h else allocateArena s bytes

let release (s: int64) (data: int64) : unit =
    if data <> 0L then
        let start = s + SArena
        if data >= start && data < start + ArenaBytes then write32 (data - 12L) 0
        else hostFree data
