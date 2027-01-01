[<AutoOpen>]
module GpuRenderSeam

// ============================================================================
// Bounded per-connection VirGL / 3D render-grant seam.
//
// Pure validation and resource-slot bookkeeping used inside the GPU driver
// (gpu_virtio.fs / gpu_comp.fs). Clients hold only opaque per-connection
// resource handles and fence cookies; device resource IDs, DMA addresses,
// backing references, and native command streams remain strictly private.
//
// Handle encoding: ((generation - 1) <<< 4) ||| slotIndex
//   - Slot index is strictly scoped to the requesting client's table.
//   - Generations increment monotonically on every create and destroy/retire.
//   - Once a slot reaches RENDER_MAX_GENERATION it is permanently retired.
// ============================================================================

let RENDER_SLOTS_PER_CLIENT = 128
let RENDER_MAX_CLIENTS = 64
let RENDER_MAX_GENERATION = 0x00FFFFFF

// Explicit resource target allowlist.
let RENDER_TARGET_BUFFER = 0
let RENDER_TARGET_TEX2D = 2
// Gpu/1 only: six square, tightly packed faces that fragment shaders sample. It is
// either uploaded in full or persistent, and then filled by copies to single faces.
let RENDER_TARGET_CUBE = 4

// Explicit pixel/buffer format allowlist (mapped to VirGL formats inside driver).
let RENDER_FMT_BGRA8_UNORM = 1
let RENDER_FMT_RGBA8_UNORM = 2
let RENDER_FMT_R8_UNORM = 3
let RENDER_FMT_DEPTH32F = 4
let RENDER_FMT_DEPTH24_STENCIL8 = 5
// Gpu/1 only: an offscreen color target that may be sampled. Never uploaded,
// scanned out, presented, read back or exported.
let RENDER_FMT_RGBA16_FLOAT = 6

// Depth formats share every rule: depth attachments only, never presented,
// read back or exported.
let renderIsDepthFormat (format: int) =
    format = RENDER_FMT_DEPTH32F || format = RENDER_FMT_DEPTH24_STENCIL8

// Explicit bind-flag allowlist (matches Gallium PIPE_BIND_* bits).
let RENDER_BIND_DEPTH_STENCIL = 0x00001
let RENDER_BIND_RENDER_TARGET = 0x00002
let RENDER_BIND_SAMPLER_VIEW = 0x00008
let RENDER_BIND_VERTEX_BUFFER = 0x00010
let RENDER_BIND_INDEX_BUFFER = 0x00020
let RENDER_BIND_CONSTANT_BUFFER = 0x00040
let RENDER_BIND_SCANOUT = 0x40000
let RENDER_BIND_BUFFER_MASK = 0x00070
let RENDER_BIND_DEPTH_MASK = 0x00009
let RENDER_BIND_COLOR_MASK = 0x4000A
let RENDER_BIND_OFFSCREEN_MASK = 0x0000A
let RENDER_BIND_ALLOWED_MASK = 0x4007B

// Explicit bounds for validated render resources and command streams.
let RENDER_MAX_WIDTH = 1024
let RENDER_MAX_HEIGHT = 1024
let RENDER_MAX_BYTES = 4 * 1024 * 1024
let RENDER_MAX_VERTEX_BYTES = 65536
let RENDER_MAX_BUFFER_BYTES = 262144
let RENDER_MAX_SUBMIT_BYTES = 262112 // 262144 - 32 byte VirtIO-GPU SUBMIT_3D header (65528 dwords)
let RENDER_MAX_STREAM_BYTES = 262112 // 256 KiB VirGL stream in a retained context (65528 dwords)
let RENDER_MAX_USER3D_RESOURCES = 128
// All descriptors of one submission under renderGrantContext. Persistent textures
// and already-leased geometry buffers bypass transient slot allocation.
let RENDER_MAX_SCOPED_USER3D_RESOURCES = 512
let RENDER_MAX_OBJECTS_PER_SUBMIT = 2048

// Gpu/1 submit3d has its own bounds. The desktop path keeps the smaller
// RENDER_MAX_* limits above.
let RENDER_GPU1_MAX_SIDE = 4096
let RENDER_GPU1_MAX_TEXTURE_BYTES = 64 * 1024 * 1024
let RENDER_GPU1_MAX_BUFFER_BYTES = 4 * 1024 * 1024
// Page-rounded guest backing of one submission: all uploads plus the readback.
let RENDER_GPU1_MAX_BACKED_BYTES = 64 * 1024 * 1024

// A layered window frame: base pixels, this header, then application pixels.
let RENDER_SCENE_HEADER = 2048
let RENDER_SCENE_MAX_BYTES = 8 * 1024 * 1024

// Persistent GPU-only attachments, per granted client.
let RENDER_CACHE_SLOTS = 4096
let RENDER_CACHE_MAX_BYTES = 1024 * 1024 * 1024

// Immutable geometry leases, whose bytes are counted in whole pages: the limits of
// one granted client, and those that the PAL enforces over all of them.
let RENDER_LEASE_CLIENT_SLOTS = 8192
let RENDER_LEASE_CLIENT_BYTES = 512 * 1024 * 1024
let RENDER_LEASE_SLOTS = 8192
let RENDER_LEASE_MAX_BYTES = 512 * 1024 * 1024

// Real VirGL3D context command opcodes (virgl_protocol.h).
let VIRGL_CCMD_NOP = 0
let VIRGL_CCMD_CREATE_OBJECT = 1
let VIRGL_CCMD_BIND_OBJECT = 2
let VIRGL_CCMD_DESTROY_OBJECT = 3
let VIRGL_CCMD_SET_VIEWPORT_STATE = 4
let VIRGL_CCMD_SET_FRAMEBUFFER_STATE = 5
let VIRGL_CCMD_SET_VERTEX_BUFFERS = 6
let VIRGL_CCMD_CLEAR = 7
let VIRGL_CCMD_DRAW_VBO = 8
let VIRGL_CCMD_RESOURCE_INLINE_WRITE = 9
let VIRGL_CCMD_SET_SAMPLER_VIEWS = 10
let VIRGL_CCMD_SET_INDEX_BUFFER = 11
let VIRGL_CCMD_SET_CONSTANT_BUFFER = 12
let VIRGL_CCMD_SET_STENCIL_REF = 13
let VIRGL_CCMD_SET_BLEND_COLOR = 14
let VIRGL_CCMD_SET_SCISSOR_STATE = 15
let VIRGL_CCMD_BLIT = 16
let VIRGL_CCMD_RESOURCE_COPY_REGION = 17
let VIRGL_CCMD_BIND_SAMPLER_STATES = 18
let VIRGL_CCMD_SET_CLIP_STATE = 23
let VIRGL_CCMD_SET_SAMPLE_MASK = 24
let VIRGL_CCMD_SET_UNIFORM_BUFFER = 27
let VIRGL_CCMD_BIND_SHADER = 31
let VIRGL_CCMD_SET_MIN_SAMPLES = 33
let VIRGL_CCMD_END_TRANSFERS = 44

// VirGL3D object types (virgl_protocol.h).
let VIRGL_OBJ_BLEND = 1
let VIRGL_OBJ_RASTERIZER = 2
let VIRGL_OBJ_DSA = 3
let VIRGL_OBJ_SHADER = 4
let VIRGL_OBJ_VERTEX_ELEMENTS = 5
let VIRGL_OBJ_SAMPLER_VIEW = 6
let VIRGL_OBJ_SAMPLER_STATE = 7
let VIRGL_OBJ_SURFACE = 8
let VIRGL_OBJ_QUERY = 9
let VIRGL_OBJ_STREAMOUT_TARGET = 10
let VIRGL_OBJ_MSAA_SURFACE = 11
let VIRGL_OBJ_MAX = 11

let VIRGL_MAX_COLOR_BUFS = 8

// Explicit acquire/release fence lifecycle states.
let RENDER_FENCE_IDLE = 0
let RENDER_FENCE_ACQUIRE_ACTIVE = 1
let RENDER_FENCE_RELEASED = 2

// Explicit status codes (negative on rejection; zero-side-effect guarantee).
let RENDER_OK = 0
let RENDER_ERR_RETIRED = -1
let RENDER_ERR_BAD_CLIENT = -2
let RENDER_ERR_BAD_HANDLE = -3
let RENDER_ERR_BAD_FORMAT = -4
let RENDER_ERR_BAD_DIMS = -5
let RENDER_ERR_BAD_BOUNDS = -6
let RENDER_ERR_BAD_BIND = -7
let RENDER_ERR_TABLE_FULL = -8
let RENDER_ERR_FENCE_BUSY = -9
let RENDER_ERR_BAD_FENCE = -10
let RENDER_ERR_BAD_ARG = -11
let RENDER_ERR_GEN_EXHAUSTED = -12
let RENDER_ERR_BAD_STREAM = -13
let RENDER_ERR_BAD_OPCODE = -14
let RENDER_ERR_BAD_OBJECT = -15
// The named geometry lease is not live: create it again under a new key. (-16 is
// HW_ERR_UNSUPPORTED. The hardware seam below has its own meaning for -17.)
let RENDER_ERR_LEASE_MISS = -17

[<Struct>]
type RenderUser3dResource = {
    ClientResId: int
    Target: int
    Format: int
    Bind: int
    Width: int
    Height: int
    ByteSize: int
    UploadOffset: int
    UploadBytes: int
}

[<Struct>]
type RenderCreateReq = {
    Target: int
    Format: int
    Bind: int
    Width: int
    Height: int
    ByteSize: int
}

[<Struct>]
type RenderUploadReq = {
    Handle: int
    Offset: int
    Length: int
    SrcBytes: int
    RowStride: int
    Width: int
    Height: int
}

[<Struct>]
type RenderPresentReq = {
    Handle: int
    Offset: int
    Length: int
    Stride: int
    Format: int
}

[<Struct>]
type RenderReleaseInfo = {
    DeviceId: int
    BackingRef: int
    HadPendingDma: bool
    HadActiveFence: bool
}

type RenderResourceSlot = {
    mutable Live: bool
    mutable Generation: int
    mutable DeviceId: int
    mutable Target: int
    mutable Format: int
    mutable Bind: int
    mutable Width: int
    mutable Height: int
    mutable ByteSize: int
    mutable BackingRef: int
    mutable PendingDma: bool
    mutable FenceState: int
    mutable AcquireFence: int64
}

// One persistent attachment or geometry lease, named by the client's own key
// (0 = free slot). Only a completed submission fills a slot, so its contents are
// initialized.
type RenderCacheSlot = {
    mutable CacheKey: int
    mutable CacheDevice: int
    mutable CacheTarget: int
    mutable CacheFormat: int
    mutable CacheBind: int
    mutable CacheWidth: int
    mutable CacheHeight: int
    mutable CacheBytes: int
}

// The immutable objects alive in a client's persistent VirGL context: their
// CREATE_OBJECT packets, back to back, plus an O(1) open-addressed handle index
// so repeated submissions reuse already-compiled shaders and state objects
// without destroying and recompiling them on every batch switch.
type RenderReplay = {
    ReplayWords: int[]
    ReplayCount: int
    ReplayPos: int[]
    ReplayIndex: int[]
}

type RenderClientTable = {
    mutable Retired: bool
    // Empty unless renderGrantCache was called: no grant, no persistence.
    mutable Cache: RenderCacheSlot[]
    mutable CacheHash: int[]
    mutable CacheCount: int
    mutable CacheBytes: int64
    mutable CacheFreeHint: int
    // Geometry leases. Empty until renderGrantContext, and usable only while it holds.
    mutable LeaseSlots: RenderCacheSlot[]
    mutable LeaseHash: int[]
    mutable LeaseCount: int
    mutable LeaseBytes: int64
    mutable LeaseFreeHint: int
    // The highest lease key ever committed. Like slot generations, it never goes
    // back, so a stale key cannot name newer bytes.
    mutable LeaseHighKey: int
    // Set only by renderGrantContext: without it, every submission has its own context.
    mutable ContextGranted: bool
    // The live device context, 0 = none. Set only by the driver, which must destroy
    // it even after the client has retired.
    mutable ContextSerial: int64
    mutable ContextId: int
    // What that context holds after its last completed submission.
    mutable Replay: RenderReplay
    Slots: RenderResourceSlot[]
}

type RenderTable = {
    Clients: RenderClientTable[]
    mutable NextDeviceId: int
    mutable NextFence: int64
    mutable LiveResources: int
    mutable ReleasedCount: int
    mutable PendingOps: int
    // Retained GPU images live in the driver's own table. The seam carries only
    // its scalar session there (0 = none yet) and the last ticket it was issued.
    mutable ImageSession: int64
    mutable LastImageTicket: int
}

let private renderEmptySlot () =
    { Live = false
      Generation = 0
      DeviceId = 0
      Target = 0
      Format = 0
      Bind = 0
      Width = 0
      Height = 0
      ByteSize = 0
      BackingRef = 0
      PendingDma = false
      FenceState = RENDER_FENCE_IDLE
      AcquireFence = 0L }

// The replay state of a new context.
let renderEmptyReplay () : RenderReplay =
    { ReplayWords = [||]; ReplayCount = 0; ReplayPos = [||]; ReplayIndex = [||] }

let renderTableCreate (clientCount: int) =
    let count =
        if clientCount < 1 then 1
        elif clientCount > RENDER_MAX_CLIENTS then RENDER_MAX_CLIENTS
        else clientCount
    let clients =
        Array.init count (fun _ ->
            { Retired = false
              Cache = [||]
              CacheHash = [||]
              CacheCount = 0
              CacheBytes = 0L
              CacheFreeHint = 0
              LeaseSlots = [||]
              LeaseHash = [||]
              LeaseCount = 0
              LeaseBytes = 0L
              LeaseFreeHint = 0
              LeaseHighKey = 0
              ContextGranted = false
              ContextSerial = 0L
              ContextId = 0
              Replay = renderEmptyReplay ()
              Slots = Array.init RENDER_SLOTS_PER_CLIENT (fun _ -> renderEmptySlot ()) })
    { Clients = clients
      NextDeviceId = 3
      NextFence = 0L
      LiveResources = 0
      ReleasedCount = 0
      PendingOps = 0
      ImageSession = 0L
      LastImageTicket = 0 }

let renderFormatBpp (format: int) =
    if format = RENDER_FMT_BGRA8_UNORM || format = RENDER_FMT_RGBA8_UNORM || renderIsDepthFormat format then 4
    elif format = RENDER_FMT_R8_UNORM then 1
    elif format = RENDER_FMT_RGBA16_FLOAT then 8
    else 0

// Driver-private mapping from allowlisted format enum to VirGL pipe_format (virgl_hw.h).
let renderVirglFormat (format: int) =
    if format = RENDER_FMT_BGRA8_UNORM then 1
    elif format = RENDER_FMT_RGBA8_UNORM then 67
    elif format = RENDER_FMT_R8_UNORM then 64
    elif format = RENDER_FMT_DEPTH32F then 18 // VIRGL_FORMAT_Z32_FLOAT (16 is Z16_UNORM)
    elif format = RENDER_FMT_DEPTH24_STENCIL8 then 20 // VIRGL_FORMAT_S8_UINT_Z24_UNORM (virglrenderer lacks 19, Z24_UNORM_S8_UINT)
    elif format = RENDER_FMT_RGBA16_FLOAT then 94 // VIRGL_FORMAT_R16G16B16A16_FLOAT
    else 0

// Allowlisted VirGL wire formats accepted inside userland 3D command streams.
let renderValidateVirglFormat (virglFmt: int) =
    virglFmt = 1 || virglFmt = 2 || virglFmt = 18 || virglFmt = 20 || virglFmt = 64 || virglFmt = 67 || virglFmt = 134

// Surfaces and sampler views may also be R16G16B16A16_FLOAT (94). Blits may not.
let private renderValidateSurfaceFormat (virglFmt: int) =
    renderValidateVirglFormat virglFmt || virglFmt = 94

// Sampler views may also decode sRGB: B8G8R8A8_SRGB (100) and R8G8B8A8_SRGB (104).
// Resources, surfaces and blits may not use these formats.
let private renderValidateSamplerViewFormat (virglFmt: int) =
    renderValidateSurfaceFormat virglFmt || virglFmt = 100 || virglFmt = 104

let private renderHandleOf (slotIdx: int) (generation: int) =
    ((generation - 1) <<< 7) ||| slotIdx

let private renderNextFence (table: RenderTable) =
    // Keep fence cookies nonzero and within 32 bits for VirGL context-zero compatibility.
    let next = if table.NextFence >= 0xFFFFFFFFL then 1L else table.NextFence + 1L
    table.NextFence <- next
    next

let private renderNextDeviceId (table: RenderTable) =
    let id = table.NextDeviceId
    table.NextDeviceId <- if id >= 0x7FFFFFFE then 0x7FFFFFFF else id + 1
    id

let private renderClientValid (table: RenderTable) (client: int) =
    client >= 0 && client < table.Clients.Length

let private renderResolveIdx (table: RenderTable) (client: int) (handle: int) =
    if not (renderClientValid table client) then struct (RENDER_ERR_BAD_CLIENT, -1)
    else
        let conn = table.Clients.[client]
        if conn.Retired then struct (RENDER_ERR_RETIRED, -1)
        elif handle < 0 then struct (RENDER_ERR_BAD_HANDLE, -1)
        else
            let idx = handle &&& (RENDER_SLOTS_PER_CLIENT - 1)
            let slot = conn.Slots.[idx]
            if slot.Live && slot.Generation > 0 && renderHandleOf idx slot.Generation = handle then
                struct (RENDER_OK, idx)
            else
                struct (RENDER_ERR_BAD_HANDLE, -1)

let private renderValidateCreateWithin maxWidth maxHeight maxTexBytes maxVertexBytes maxBufferBytes (req: RenderCreateReq) =
    let bpp = renderFormatBpp req.Format
    if bpp = 0 then RENDER_ERR_BAD_FORMAT
    elif req.Bind = 0 || (req.Bind &&& ~~~RENDER_BIND_ALLOWED_MASK) <> 0 then RENDER_ERR_BAD_BIND
    elif req.Target = RENDER_TARGET_BUFFER then
        if req.Format <> RENDER_FMT_R8_UNORM then RENDER_ERR_BAD_FORMAT
        elif (req.Bind &&& ~~~RENDER_BIND_BUFFER_MASK) <> 0 then RENDER_ERR_BAD_BIND
        else
            let maxBytes =
                if (req.Bind &&& RENDER_BIND_VERTEX_BUFFER) <> 0 then maxVertexBytes
                else maxBufferBytes
            if req.Width < 1 || req.Width > maxBytes || req.Height <> 1 then RENDER_ERR_BAD_DIMS
            elif req.ByteSize < req.Width || req.ByteSize > maxBytes then RENDER_ERR_BAD_BOUNDS
            else RENDER_OK
    elif req.Target = RENDER_TARGET_TEX2D then
        if bpp <> 4 && req.Format <> RENDER_FMT_RGBA16_FLOAT then RENDER_ERR_BAD_FORMAT
        elif req.Format = RENDER_FMT_RGBA16_FLOAT &&
             ((req.Bind &&& RENDER_BIND_RENDER_TARGET) = 0 || (req.Bind &&& ~~~RENDER_BIND_OFFSCREEN_MASK) <> 0) then
            RENDER_ERR_BAD_BIND
        elif renderIsDepthFormat req.Format &&
             ((req.Bind &&& RENDER_BIND_DEPTH_STENCIL) = 0 || (req.Bind &&& ~~~RENDER_BIND_DEPTH_MASK) <> 0) then
            RENDER_ERR_BAD_BIND
        elif not (renderIsDepthFormat req.Format) && (req.Bind &&& ~~~RENDER_BIND_COLOR_MASK) <> 0 then
            RENDER_ERR_BAD_BIND
        elif req.Width < 1 || req.Width > maxWidth || req.Height < 1 || req.Height > maxHeight then
            RENDER_ERR_BAD_DIMS
        else
            let needed = int64 req.Width * int64 req.Height * int64 bpp
            if needed > int64 maxTexBytes then RENDER_ERR_BAD_DIMS
            elif int64 req.ByteSize < needed || req.ByteSize > maxTexBytes then RENDER_ERR_BAD_BOUNDS
            else RENDER_OK
    else RENDER_ERR_BAD_ARG

let renderValidateCreate (req: RenderCreateReq) =
    // The desktop path has no use for float targets.
    if req.Format = RENDER_FMT_RGBA16_FLOAT then RENDER_ERR_BAD_FORMAT
    else
        renderValidateCreateWithin RENDER_MAX_WIDTH RENDER_MAX_HEIGHT RENDER_MAX_BYTES
                                   RENDER_MAX_VERTEX_BYTES RENDER_MAX_BUFFER_BYTES req

let private renderValidateCube (req: RenderCreateReq) =
    if req.Format <> RENDER_FMT_BGRA8_UNORM && req.Format <> RENDER_FMT_RGBA8_UNORM then RENDER_ERR_BAD_FORMAT
    elif req.Bind <> RENDER_BIND_SAMPLER_VIEW then RENDER_ERR_BAD_BIND
    elif req.Width < 1 || req.Width > RENDER_GPU1_MAX_SIDE || req.Height <> req.Width then RENDER_ERR_BAD_DIMS
    else
        let needed = 6L * int64 req.Width * int64 req.Height * 4L
        if needed > int64 RENDER_GPU1_MAX_TEXTURE_BYTES then RENDER_ERR_BAD_DIMS
        elif int64 req.ByteSize <> needed then RENDER_ERR_BAD_BOUNDS
        else RENDER_OK

let renderValidateGpu1Create (req: RenderCreateReq) =
    if req.Target = RENDER_TARGET_CUBE then renderValidateCube req
    // virglrenderer creates a buffer for exactly one use, and refuses a combined mask
    // such as vertex | index. Data with two uses needs two resources.
    elif req.Target = RENDER_TARGET_BUFFER && req.Format = RENDER_FMT_R8_UNORM &&
         (req.Bind &&& (req.Bind - 1)) <> 0 then RENDER_ERR_BAD_BIND
    else
        renderValidateCreateWithin RENDER_GPU1_MAX_SIDE RENDER_GPU1_MAX_SIDE RENDER_GPU1_MAX_TEXTURE_BYTES
                                   RENDER_GPU1_MAX_BUFFER_BYTES RENDER_GPU1_MAX_BUFFER_BYTES req

// Bytes of a tightly packed BGRA8 Gpu/1 target, or 0 if its size is not allowed.
// A readback of it has the same limit: its staging buffer is only copied, so the
// bound on vertex, index and constant buffers does not apply.
let renderGpu1TargetBytes (width: int) (height: int) =
    if width < 1 || width > RENDER_GPU1_MAX_SIDE || height < 1 || height > RENDER_GPU1_MAX_SIDE then 0
    else
        let bytes = int64 width * int64 height * 4L
        if bytes > int64 RENDER_GPU1_MAX_TEXTURE_BYTES then 0 else int bytes

// Exact bytes of a layered frame, or 0 if either image or the total is too large.
// Application rows are packed, whatever the stride of their source.
let renderSceneBytes (width: int) (height: int) (appWidth: int) (appHeight: int) =
    let size = renderGpu1TargetBytes width height
    let app = renderGpu1TargetBytes appWidth appHeight
    if size = 0 || app = 0 then 0
    else
        let total = int64 size + int64 RENDER_SCENE_HEADER + int64 app
        if total > int64 RENDER_SCENE_MAX_BYTES then 0 else int total

// A hosted output owns two spare frames. One is free while its parent holds no
// reference to it. Returns the spare to send with `need` bytes, or -1.
let renderPickSpare (need: int) (firstFree: bool) (firstCap: int) (secondFree: bool) (secondCap: int) =
    if firstFree && firstCap >= need then 0
    elif secondFree && secondCap >= need then 1
    else -1

// The free spare to enlarge before sending `need` bytes. -1 = none: one already
// fits, or the parent holds both and the sender has to wait.
let renderGrowSpare (need: int) (firstFree: bool) (firstCap: int) (secondFree: bool) (secondCap: int) =
    if renderPickSpare need firstFree firstCap secondFree secondCap >= 0 then -1
    elif firstFree then 0
    elif secondFree then 1
    else -1

let private renderCreateWith (validate: RenderCreateReq -> int) (table: RenderTable) (client: int) (req: RenderCreateReq) (backingRef: int) =
    if not (renderClientValid table client) then struct (RENDER_ERR_BAD_CLIENT, -1)
    else
        let conn = table.Clients.[client]
        if conn.Retired then struct (RENDER_ERR_RETIRED, -1)
        elif backingRef < 0 then struct (RENDER_ERR_BAD_ARG, -1)
        else
            let rc = validate req
            if rc <> RENDER_OK then struct (rc, -1)
            elif table.NextDeviceId >= 0x7FFFFFFF then struct (RENDER_ERR_GEN_EXHAUSTED, -1)
            else
                let mutable freeIdx = -1
                let mutable exhausted = 0
                let mutable i = 0
                while i < RENDER_SLOTS_PER_CLIENT do
                    let slot = conn.Slots.[i]
                    if not slot.Live then
                        if slot.Generation >= RENDER_MAX_GENERATION then exhausted <- exhausted + 1
                        elif freeIdx < 0 then freeIdx <- i
                    i <- i + 1
                if freeIdx < 0 then
                    let err = if exhausted = RENDER_SLOTS_PER_CLIENT then RENDER_ERR_GEN_EXHAUSTED else RENDER_ERR_TABLE_FULL
                    struct (err, -1)
                else
                    let slot = conn.Slots.[freeIdx]
                    let gen = slot.Generation + 1
                    slot.Live <- true
                    slot.Generation <- gen
                    slot.DeviceId <- renderNextDeviceId table
                    slot.Target <- req.Target
                    slot.Format <- req.Format
                    slot.Bind <- req.Bind
                    slot.Width <- req.Width
                    slot.Height <- req.Height
                    slot.ByteSize <- req.ByteSize
                    slot.BackingRef <- backingRef
                    slot.PendingDma <- false
                    slot.FenceState <- RENDER_FENCE_IDLE
                    slot.AcquireFence <- 0L
                    table.LiveResources <- table.LiveResources + 1
                    struct (RENDER_OK, renderHandleOf freeIdx gen)

let renderCreate (table: RenderTable) (client: int) (req: RenderCreateReq) (backingRef: int) =
    renderCreateWith renderValidateCreate table client req backingRef

// The same slot table under the Gpu/1 submit3d bounds.
let renderCreateGpu1 (table: RenderTable) (client: int) (req: RenderCreateReq) (backingRef: int) =
    renderCreateWith renderValidateGpu1Create table client req backingRef

// ============================================================================
// Persistent Gpu/1 attachments and geometry leases.
//
// A texture descriptor with UploadBytes = 0 and UploadOffset = -key (key
// 1..INT_MAX) names a GPU-only texture that outlives its submission. Keys belong
// to one client of one table and never reach the device. Device IDs are the
// driver's.
//
// A buffer descriptor with UploadOffset = -key names a geometry lease: a vertex
// or index buffer that is written once, by the submission that creates it, and
// only read after that. With UploadBytes = ByteSize it creates the lease under a
// key above all earlier ones; with UploadBytes = 0 it uses a live one, and a miss
// is an error. Both kinds share one key namespace.
//
// The offset field of a new lease holds its key, so its data follows that of the
// resources before it: in such a submission all uploads are packed in order.
// ============================================================================

// The key named by a descriptor, or 0. INT_MIN has no positive counterpart.
let renderCacheKey (r: RenderUser3dResource) =
    if r.UploadOffset < 0 && r.UploadOffset <> 0x80000000 &&
       (r.UploadBytes = 0 || r.Target = RENDER_TARGET_BUFFER) then -r.UploadOffset
    else 0

let private renderCacheSlots (count: int) =
    Array.init count (fun _ ->
        { CacheKey = 0
          CacheDevice = 0
          CacheTarget = 0
          CacheFormat = 0
          CacheBind = 0
          CacheWidth = 0
          CacheHeight = 0
          CacheBytes = 0 })

let renderGrantCache (table: RenderTable) (client: int) =
    if not (renderClientValid table client) then RENDER_ERR_BAD_CLIENT
    else
        let conn = table.Clients.[client]
        if conn.Retired then RENDER_ERR_RETIRED
        else
            if conn.Cache.Length = 0 then
                conn.Cache <- renderCacheSlots RENDER_CACHE_SLOTS
                conn.CacheHash <- Array.zeroCreate<int> 4096
                conn.CacheCount <- 0
                conn.CacheBytes <- 0L
                conn.CacheFreeHint <- 0
            RENDER_OK

// Let the driver keep one VirGL context for this client between submissions, and
// let the client lease geometry. Only for clients that already hold the persistent
// texture grant.
let renderGrantContext (table: RenderTable) (client: int) : int =
    if not (renderClientValid table client) then RENDER_ERR_BAD_CLIENT
    else
        let conn = table.Clients.[client]
        if conn.Retired then RENDER_ERR_RETIRED
        elif conn.Cache.Length = 0 then RENDER_ERR_BAD_ARG
        else
            if conn.LeaseSlots.Length = 0 then
                conn.LeaseSlots <- renderCacheSlots RENDER_LEASE_CLIENT_SLOTS
                conn.LeaseHash <- Array.zeroCreate<int> 16384
                conn.LeaseCount <- 0
                conn.LeaseBytes <- 0L
                conn.LeaseFreeHint <- 0
            conn.ContextGranted <- true
            RENDER_OK

// Whether a client holds both grants now. Never inferred from a capability's number.
let renderIsScoped (table: RenderTable) (client: int) : bool =
    if not (renderClientValid table client) then false
    else
        let conn = table.Clients.[client]
        not conn.Retired && conn.ContextGranted && conn.Cache.Length > 0

// The most descriptors one submission of this client may have.
let renderUser3dLimit (table: RenderTable) (client: int) : int =
    if renderIsScoped table client then RENDER_MAX_SCOPED_USER3D_RESOURCES else RENDER_MAX_USER3D_RESOURCES

// Whether a descriptor has the form of a persistent texture: a key and no upload.
// Only renderPlanUser3d decides whether it is a valid one.
let renderIsPersistentTexture (r: RenderUser3dResource) : bool =
    (r.Target = RENDER_TARGET_TEX2D || r.Target = RENDER_TARGET_CUBE) && renderCacheKey r <> 0

// Whether a planned descriptor takes one of the client's transient slots. A scoped
// persistent texture or an already-uploaded geometry lease has no backing, upload or
// fence to track, and its own quotas.
let renderIsPresentLease (r: RenderUser3dResource) : bool =
    r.Target = RENDER_TARGET_BUFFER && renderCacheKey r <> 0 && r.UploadBytes = 0

let renderNeedsHandle (table: RenderTable) (client: int) (r: RenderUser3dResource) : bool =
    not ((renderIsPersistentTexture r || renderIsPresentLease r) && renderIsScoped table client)

// O(1) open-addressing hash lookup for Cache/LeaseSlots. Hash entries store (slotIdx + 1); 0 = empty, -1 = tombstone.
let private renderHashSlot (ht: int[]) (key: int) =
    let h = ((key * 0x45d9f3b) >>> 16) ^^^ (key * 0x45d9f3b)
    h &&& (ht.Length - 1)

let private renderHashFind (slots: RenderCacheSlot[]) (ht: int[]) (key: int) =
    if ht.Length = 0 || key = 0 then -1
    else
        let mask = ht.Length - 1
        let mutable pos = renderHashSlot ht key
        let mutable steps = 0
        let mutable found = -1
        while steps < ht.Length && found < 0 do
            let v = ht.[pos]
            if v = 0 then steps <- ht.Length
            elif v > 0 && slots.[v - 1].CacheKey = key then found <- v - 1
            else
                pos <- (pos + 1) &&& mask
                steps <- steps + 1
        found

let private renderHashInsert (ht: int[]) (key: int) (slotIdx: int) =
    let mask = ht.Length - 1
    let mutable pos = renderHashSlot ht key
    let mutable steps = 0
    while steps < ht.Length do
        if ht.[pos] <= 0 then
            ht.[pos] <- slotIdx + 1
            steps <- ht.Length
        else
            pos <- (pos + 1) &&& mask
            steps <- steps + 1

let private renderHashRemove (slots: RenderCacheSlot[]) (ht: int[]) (key: int) =
    if ht.Length > 0 && key <> 0 then
        let mask = ht.Length - 1
        let mutable pos = renderHashSlot ht key
        let mutable steps = 0
        while steps < ht.Length do
            let v = ht.[pos]
            if v = 0 then steps <- ht.Length
            elif v > 0 && slots.[v - 1].CacheKey = key then
                ht.[pos] <- -1
                steps <- ht.Length
            else
                pos <- (pos + 1) &&& mask
                steps <- steps + 1

let private renderFindFree (slots: RenderCacheSlot[]) (hint: int) =
    let n = slots.Length
    if n = 0 then -1
    else
        let mutable i = if hint >= 0 && hint < n then hint else 0
        let mutable left = n
        let mutable found = -1
        while left > 0 && found < 0 do
            if slots.[i].CacheKey = 0 then found <- i
            else
                i <- i + 1
                if i = n then i <- 0
                left <- left - 1
        found

let renderCacheLive (table: RenderTable) (client: int) =
    if renderClientValid table client then table.Clients.[client].CacheCount else 0

let renderCacheBytes (table: RenderTable) (client: int) =
    if renderClientValid table client then table.Clients.[client].CacheBytes else 0L

// What a lease of byteSize bytes counts against the lease limits: whole pages.
let renderLeaseCharge (byteSize: int) : int =
    if byteSize < 1 then 0
    elif byteSize > 0x7FFFF000 then 0x7FFFFFFF // over every limit, and no overflow
    else (byteSize + 4095) &&& ~~~4095

let renderLeaseLive (table: RenderTable) (client: int) : int =
    if renderClientValid table client then table.Clients.[client].LeaseCount else 0

// Page-rounded, unlike renderCacheBytes.
let renderLeaseBytes (table: RenderTable) (client: int) : int64 =
    if renderClientValid table client then table.Clients.[client].LeaseBytes else 0L

// Where the data of a new lease starts in the upload grant. Only for the index of
// such a descriptor in a submission that renderPlanUser3d accepted, which bounds
// the sum.
let renderLeaseSourceOffset (resources: RenderUser3dResource[]) (index: int) : int =
    let mutable offset = 0
    for i = 0 to index - 1 do
        offset <- offset + resources.[i].UploadBytes
    offset

// Driver-private device ID of a live key of either kind, or 0.
let renderCacheDevice (table: RenderTable) (client: int) (key: int) =
    if key <= 0 || not (renderClientValid table client) || table.Clients.[client].Retired then 0
    else
        let conn = table.Clients.[client]
        let i = renderHashFind conn.Cache conn.CacheHash key
        if i >= 0 then conn.Cache.[i].CacheDevice
        else
            let j = renderHashFind conn.LeaseSlots conn.LeaseHash key
            if j < 0 then 0 else conn.LeaseSlots.[j].CacheDevice

// Whether a descriptor repeats the one that created a live key.
let private renderCacheSame (slot: RenderCacheSlot) (r: RenderUser3dResource) =
    if slot.CacheTarget <> r.Target then RENDER_ERR_BAD_BIND
    elif slot.CacheFormat <> r.Format then RENDER_ERR_BAD_FORMAT
    elif slot.CacheBind <> r.Bind then RENDER_ERR_BAD_BIND
    elif slot.CacheWidth <> r.Width || slot.CacheHeight <> r.Height then RENDER_ERR_BAD_DIMS
    elif slot.CacheBytes <> r.ByteSize then RENDER_ERR_BAD_BOUNDS
    else RENDER_OK

// A valid descriptor is also an attachment the driver can clear, and repeats
// the creating descriptor exactly if its key is live. A cube is only sampled: the
// driver adds the bind it needs to clear one.
let private renderCacheCheck (conn: RenderClientTable) (r: RenderUser3dResource) =
    let key = renderCacheKey r
    if conn.Cache.Length = 0 || not (renderIsPersistentTexture r) then RENDER_ERR_BAD_ARG
    elif r.Target = RENDER_TARGET_CUBE && r.Bind <> RENDER_BIND_SAMPLER_VIEW then RENDER_ERR_BAD_BIND
    elif r.Target <> RENDER_TARGET_CUBE && not (renderIsDepthFormat r.Format) && (r.Bind &&& RENDER_BIND_RENDER_TARGET) = 0 then RENDER_ERR_BAD_BIND
    else
        let i = renderHashFind conn.Cache conn.CacheHash key
        if i >= 0 then renderCacheSame conn.Cache.[i] r
        elif renderHashFind conn.LeaseSlots conn.LeaseHash key >= 0 then RENDER_ERR_BAD_BIND // names geometry
        else RENDER_OK

// Check a geometry descriptor, but not the quotas or its place in the upload. A new
// lease needs a key above highKey.
let private renderLeaseCheck (conn: RenderClientTable) (r: RenderUser3dResource) (highKey: int) =
    let key = renderCacheKey r
    if not conn.ContextGranted || conn.LeaseSlots.Length = 0 || key = 0 || r.Target <> RENDER_TARGET_BUFFER then
        RENDER_ERR_BAD_ARG
    elif r.Format <> RENDER_FMT_R8_UNORM then RENDER_ERR_BAD_FORMAT
    elif r.Bind <> RENDER_BIND_VERTEX_BUFFER && r.Bind <> RENDER_BIND_INDEX_BUFFER then RENDER_ERR_BAD_BIND
    elif r.Width < 1 || r.Height <> 1 then RENDER_ERR_BAD_DIMS
    elif r.ByteSize <> r.Width || r.ByteSize > RENDER_GPU1_MAX_BUFFER_BYTES then RENDER_ERR_BAD_BOUNDS
    elif renderHashFind conn.Cache conn.CacheHash key >= 0 then RENDER_ERR_BAD_BIND // names a texture
    elif r.UploadBytes = 0 then
        let i = renderHashFind conn.LeaseSlots conn.LeaseHash key
        if i < 0 then RENDER_ERR_LEASE_MISS else renderCacheSame conn.LeaseSlots.[i] r
    elif r.UploadBytes <> r.ByteSize then RENDER_ERR_BAD_BOUNDS
    // Every live lease has a key up to LeaseHighKey, so none is ever replaced.
    elif key <= highKey then RENDER_ERR_BAD_HANDLE
    else RENDER_OK

// Check every descriptor of one submission before anything is allocated.
// uploadLen is the readable size of the upload grant (0 = none). Fills sliceOff
// with each resource's offset in the guest backing, or -1 if it has none, and
// returns struct (status, page-rounded backing bytes). Changes no table.
let renderPlanUser3d (table: RenderTable) (client: int) (resources: RenderUser3dResource[]) (uploadLen: int64)
                     (readbackIdx: int) (outputIdx: int) (sliceOff: int[]) =
    let nRes = resources.Length
    if not (renderClientValid table client) then struct (RENDER_ERR_BAD_CLIENT, 0L)
    elif table.Clients.[client].Retired then struct (RENDER_ERR_RETIRED, 0L)
    elif nRes < 1 || nRes > renderUser3dLimit table client || sliceOff.Length < nRes then struct (RENDER_ERR_BAD_ARG, 0L)
    elif readbackIdx < -1 || readbackIdx >= nRes || outputIdx < -1 || outputIdx >= nRes ||
         (readbackIdx >= 0 && outputIdx >= 0) then struct (RENDER_ERR_BAD_ARG, 0L)
    // A retained target must have no backing: its unref would come too late.
    elif outputIdx >= 0 && resources.[outputIdx].UploadBytes <> 0 then struct (RENDER_ERR_BAD_ARG, 0L)
    elif uploadLen < 0L || uploadLen > int64 RENDER_GPU1_MAX_BACKED_BYTES then struct (RENDER_ERR_BAD_BOUNDS, 0L)
    else
        let conn = table.Clients.[client]
        let mutable rc = RENDER_OK
        let mutable backed = 0L
        let mutable newSlots = 0
        let mutable newBytes = 0L
        let mutable newLeases = 0
        let mutable newLeaseBytes = 0L
        let mutable highKey = conn.LeaseHighKey
        let mutable uploaded = 0L // by the resources so far
        let mutable packed = true // each of them starts where the last one ended
        let mutable transient = 0 // descriptors that take a slot
        let mutable i = 0
        while rc = RENDER_OK && i < nRes do
            let r = resources.[i]
            let key = renderCacheKey r
            sliceOff.[i] <- -1
            if r.ClientResId <= 0 then rc <- RENDER_ERR_BAD_HANDLE
            elif r.UploadBytes < 0 then rc <- RENDER_ERR_BAD_BOUNDS
            else
                let req : RenderCreateReq =
                    { Target = r.Target
                      Format = r.Format
                      Bind = r.Bind
                      Width = r.Width
                      Height = r.Height
                      ByteSize = r.ByteSize }
                rc <- renderValidateGpu1Create req
            let mutable j = 0
            while rc = RENDER_OK && j < i do
                if resources.[j].ClientResId = r.ClientResId || (key <> 0 && renderCacheKey resources.[j] = key) then
                    rc <- RENDER_ERR_BAD_HANDLE
                j <- j + 1
            if rc = RENDER_OK then
                if key <> 0 && r.Target = RENDER_TARGET_BUFFER then
                    // Geometry: only draws read it.
                    if i = readbackIdx || i = outputIdx then rc <- RENDER_ERR_BAD_ARG
                    else
                        rc <- renderLeaseCheck conn r highKey
                        if rc = RENDER_OK && r.UploadBytes > 0 then
                            if uploadLen = 0L then rc <- RENDER_ERR_BAD_ARG
                            elif uploaded + int64 r.UploadBytes > uploadLen then rc <- RENDER_ERR_BAD_BOUNDS
                            else
                                highKey <- key
                                newLeases <- newLeases + 1
                                newLeaseBytes <- newLeaseBytes + int64 (renderLeaseCharge r.ByteSize)
                elif r.UploadBytes > 0 then
                    if int64 r.UploadOffset <> uploaded then packed <- false
                    if uploadLen = 0L then rc <- RENDER_ERR_BAD_ARG
                    elif r.UploadOffset < 0 || int64 r.UploadOffset + int64 r.UploadBytes > uploadLen ||
                         r.UploadBytes > r.ByteSize then rc <- RENDER_ERR_BAD_BOUNDS
                    elif r.Target = RENDER_TARGET_BUFFER then
                        if r.UploadBytes > r.Width then rc <- RENDER_ERR_BAD_BOUNDS
                    elif r.Target = RENDER_TARGET_CUBE then
                        if r.UploadBytes <> r.ByteSize then rc <- RENDER_ERR_BAD_BOUNDS
                    elif int64 r.UploadBytes < int64 r.Width * int64 r.Height * 4L then rc <- RENDER_ERR_BAD_BOUNDS
                elif r.UploadOffset < 0 then
                    // GPU-only: it is neither read back nor handed out itself.
                    if i = readbackIdx || i = outputIdx then rc <- RENDER_ERR_BAD_ARG
                    else
                        rc <- renderCacheCheck conn r
                        if rc = RENDER_OK && renderHashFind conn.Cache conn.CacheHash key < 0 then
                            newSlots <- newSlots + 1
                            newBytes <- newBytes + int64 r.ByteSize
                // Nothing could ever fill an unnamed cube without an upload.
                elif r.Target = RENDER_TARGET_CUBE then rc <- RENDER_ERR_BAD_ARG
                uploaded <- uploaded + int64 r.UploadBytes
            // Refused here, before the driver, whose transfers assume 4-byte texels.
            if rc = RENDER_OK && r.Format = RENDER_FMT_RGBA16_FLOAT &&
               (r.UploadBytes > 0 || i = readbackIdx || i = outputIdx) then
                rc <- RENDER_ERR_BAD_FORMAT
            if rc = RENDER_OK && i = readbackIdx && (r.Target <> RENDER_TARGET_TEX2D || renderIsDepthFormat r.Format) then
                rc <- RENDER_ERR_BAD_FORMAT
            // Any key has been checked by now, so a bad one never escapes this count.
            if rc = RENDER_OK && renderNeedsHandle table client r then
                transient <- transient + 1
                if transient > RENDER_MAX_USER3D_RESOURCES then rc <- RENDER_ERR_BAD_ARG
            if rc = RENDER_OK && (r.UploadBytes > 0 || i = readbackIdx) then
                let aligned = (int64 r.ByteSize + 4095L) &&& ~~~4095L
                if backed + aligned > int64 RENDER_GPU1_MAX_BACKED_BYTES then rc <- RENDER_ERR_BAD_BOUNDS
                else
                    sliceOff.[i] <- int backed
                    backed <- backed + aligned
            i <- i + 1
        if rc = RENDER_OK && newSlots > 0 &&
           (renderCacheLive table client + newSlots > RENDER_CACHE_SLOTS ||
            renderCacheBytes table client + newBytes > int64 RENDER_CACHE_MAX_BYTES) then
            rc <- RENDER_ERR_TABLE_FULL
        if rc = RENDER_OK && newLeases > 0 then
            // Wherever the new lease stands, every upload must be where it is expected.
            if not packed then rc <- RENDER_ERR_BAD_BOUNDS
            elif renderLeaseLive table client + newLeases > RENDER_LEASE_CLIENT_SLOTS ||
                 renderLeaseBytes table client + newLeaseBytes > int64 RENDER_LEASE_CLIENT_BYTES then
                rc <- RENDER_ERR_TABLE_FULL
        if rc = RENDER_OK then struct (RENDER_OK, backed) else struct (rc, 0L)

let private renderCacheStore (slot: RenderCacheSlot) (r: RenderUser3dResource) (deviceId: int) =
    slot.CacheDevice <- deviceId
    slot.CacheTarget <- r.Target
    slot.CacheFormat <- r.Format
    slot.CacheBind <- r.Bind
    slot.CacheWidth <- r.Width
    slot.CacheHeight <- r.Height
    slot.CacheBytes <- r.ByteSize
    slot.CacheKey <- renderCacheKey r

// Publish a new attachment or lease once its first submission has completed. Commit
// the new leases of one submission in the order of their descriptors.
let renderCacheCommit (table: RenderTable) (client: int) (r: RenderUser3dResource) (deviceId: int) =
    if not (renderClientValid table client) then RENDER_ERR_BAD_CLIENT
    elif table.Clients.[client].Retired then RENDER_ERR_RETIRED
    else
        let conn = table.Clients.[client]
        let key = renderCacheKey r
        if r.Target = RENDER_TARGET_BUFFER then
            let rc = renderLeaseCheck conn r conn.LeaseHighKey
            if rc <> RENDER_OK then rc
            // Without an upload it names a lease that is live already.
            elif deviceId <= 0 || r.UploadBytes = 0 then RENDER_ERR_BAD_HANDLE
            else
                let free = renderFindFree conn.LeaseSlots conn.LeaseFreeHint
                let charge = int64 (renderLeaseCharge r.ByteSize)
                if free < 0 || conn.LeaseBytes + charge > int64 RENDER_LEASE_CLIENT_BYTES then
                    RENDER_ERR_TABLE_FULL
                else
                    conn.LeaseHighKey <- key
                    renderCacheStore conn.LeaseSlots.[free] r deviceId
                    renderHashInsert conn.LeaseHash key free
                    conn.LeaseCount <- conn.LeaseCount + 1
                    conn.LeaseBytes <- conn.LeaseBytes + charge
                    conn.LeaseFreeHint <- (free + 1) % conn.LeaseSlots.Length
                    RENDER_OK
        else
            let rc = renderCacheCheck conn r
            if rc <> RENDER_OK then rc
            elif deviceId <= 0 || renderHashFind conn.Cache conn.CacheHash key >= 0 then RENDER_ERR_BAD_HANDLE
            else
                let free = renderFindFree conn.Cache conn.CacheFreeHint
                if free < 0 || conn.CacheBytes + int64 r.ByteSize > int64 RENDER_CACHE_MAX_BYTES then
                    RENDER_ERR_TABLE_FULL
                else
                    renderCacheStore conn.Cache.[free] r deviceId
                    renderHashInsert conn.CacheHash key free
                    conn.CacheCount <- conn.CacheCount + 1
                    conn.CacheBytes <- conn.CacheBytes + int64 r.ByteSize
                    conn.CacheFreeHint <- (free + 1) % conn.Cache.Length
                    RENDER_OK

// The key is dead before release sees its device ID.
let private renderCacheClear (slot: RenderCacheSlot) (release: int -> unit) =
    let device = slot.CacheDevice
    slot.CacheKey <- 0
    slot.CacheDevice <- 0
    slot.CacheTarget <- 0
    slot.CacheFormat <- 0
    slot.CacheBind <- 0
    slot.CacheWidth <- 0
    slot.CacheHeight <- 0
    slot.CacheBytes <- 0
    release device

let renderCacheRelease (table: RenderTable) (client: int) (key: int) (release: int -> unit) =
    if not (renderClientValid table client) then RENDER_ERR_BAD_CLIENT
    elif table.Clients.[client].Retired then RENDER_ERR_RETIRED
    elif key <= 0 then RENDER_ERR_BAD_ARG
    else
        let conn = table.Clients.[client]
        let i = renderHashFind conn.Cache conn.CacheHash key
        if i >= 0 then
            let bytes = int64 conn.Cache.[i].CacheBytes
            renderHashRemove conn.Cache conn.CacheHash key
            conn.CacheCount <- conn.CacheCount - 1
            conn.CacheBytes <- conn.CacheBytes - bytes
            conn.CacheFreeHint <- i
            renderCacheClear conn.Cache.[i] release
            RENDER_OK
        else
            let j = renderHashFind conn.LeaseSlots conn.LeaseHash key
            if j < 0 then RENDER_ERR_BAD_HANDLE
            else
                let charge = int64 (renderLeaseCharge conn.LeaseSlots.[j].CacheBytes)
                renderHashRemove conn.LeaseSlots conn.LeaseHash key
                conn.LeaseCount <- conn.LeaseCount - 1
                conn.LeaseBytes <- conn.LeaseBytes - charge
                conn.LeaseFreeHint <- j
                renderCacheClear conn.LeaseSlots.[j] release
                RENDER_OK

let private renderCacheClearAll (slots: RenderCacheSlot[]) (ht: int[]) (release: int -> unit) =
    let mutable cleared = 0
    for i = 0 to slots.Length - 1 do
        if slots.[i].CacheKey <> 0 then
            renderCacheClear slots.[i] release
            cleared <- cleared + 1
    for i = 0 to ht.Length - 1 do ht.[i] <- 0
    cleared

// Expire every key of a client, retired or not: textures and leases. The grant
// itself remains, and so does the highest lease key.
let renderCacheDrop (table: RenderTable) (client: int) (release: int -> unit) =
    if not (renderClientValid table client) then 0
    else
        let conn = table.Clients.[client]
        let textures = renderCacheClearAll conn.Cache conn.CacheHash release
        let leases = renderCacheClearAll conn.LeaseSlots conn.LeaseHash release
        conn.CacheCount <- 0
        conn.CacheBytes <- 0L
        conn.CacheFreeHint <- 0
        conn.LeaseCount <- 0
        conn.LeaseBytes <- 0L
        conn.LeaseFreeHint <- 0
        textures + leases

// The driver's own object handle. A persistent context may hold client objects
// under any other handle, so renderPrepareReplay refuses this one.
let RENDER_INTERNAL_SURFACE = -1

// Zero a new target in its own submission, before any client command, then
// leave the context as it was: nothing bound and the surface destroyed.
let renderInitialClear (deviceId: int) (format: int) : int[] =
    let handle = RENDER_INTERNAL_SURFACE
    let surface = VIRGL_CCMD_CREATE_OBJECT ||| (VIRGL_OBJ_SURFACE <<< 8) ||| (5 <<< 16)
    let destroy = VIRGL_CCMD_DESTROY_OBJECT ||| (VIRGL_OBJ_SURFACE <<< 8) ||| (1 <<< 16)
    if renderIsDepthFormat format then
        // PIPE_CLEAR_DEPTH = 1, PIPE_CLEAR_STENCIL = 2.
        let buffers = if format = RENDER_FMT_DEPTH24_STENCIL8 then 3 else 1
        [| surface
           handle; deviceId; renderVirglFormat format; 0; 0
           VIRGL_CCMD_SET_FRAMEBUFFER_STATE ||| (2 <<< 16)
           0; handle
           VIRGL_CCMD_CLEAR ||| (8 <<< 16)
           buffers; 0; 0; 0; 0; 0; 0; 0 // depth 0.0, stencil 0
           VIRGL_CCMD_SET_FRAMEBUFFER_STATE ||| (2 <<< 16)
           0; 0
           destroy
           handle |]
    else
        [| surface
           handle; deviceId; renderVirglFormat format; 0; 0
           VIRGL_CCMD_SET_FRAMEBUFFER_STATE ||| (3 <<< 16)
           1; 0; handle
           VIRGL_CCMD_CLEAR ||| (8 <<< 16)
           4; 0; 0; 0; 0; 0; 0; 0 // color attachment 0, transparent black
           VIRGL_CCMD_SET_FRAMEBUFFER_STATE ||| (2 <<< 16)
           0; 0
           destroy
           handle |]

// The initial clear of any new texture: for a cube, that of each face in turn.
let renderInitialResourceClear (deviceId: int) (r: RenderUser3dResource) : int[] =
    let clear = renderInitialClear deviceId r.Format
    if r.Target <> RENDER_TARGET_CUBE then clear
    else
        let words = Array.zeroCreate<int> (6 * clear.Length)
        for face = 0 to 5 do
            let at = face * clear.Length
            for i = 0 to clear.Length - 1 do
                words.[at + i] <- clear.[i]
            // The surface's last word: first and last layer.
            words.[at + 5] <- face ||| (face <<< 16)
        words

// Driver-private lookup of the internal VirGL device ID for a validated handle.
let renderDeviceId (table: RenderTable) (client: int) (handle: int) =
    let struct (rc, idx) = renderResolveIdx table client handle
    if rc <> RENDER_OK then 0
    else table.Clients.[client].Slots.[idx].DeviceId

let renderCanReuse (table: RenderTable) (client: int) (handle: int) =
    let struct (rc, idx) = renderResolveIdx table client handle
    if rc <> RENDER_OK then false
    else table.Clients.[client].Slots.[idx].FenceState <> RENDER_FENCE_ACQUIRE_ACTIVE

let renderFenceState (table: RenderTable) (client: int) (handle: int) =
    let struct (rc, idx) = renderResolveIdx table client handle
    if rc <> RENDER_OK then RENDER_ERR_BAD_HANDLE
    else table.Clients.[client].Slots.[idx].FenceState

let renderValidateUpload (slot: RenderResourceSlot) (req: RenderUploadReq) =
    let bpp = renderFormatBpp slot.Format
    if bpp = 0 then RENDER_ERR_BAD_FORMAT
    elif slot.FenceState = RENDER_FENCE_ACQUIRE_ACTIVE then RENDER_ERR_FENCE_BUSY
    elif req.Offset < 0 || req.Length <= 0 || req.SrcBytes < 0 then RENDER_ERR_BAD_BOUNDS
    elif req.Length > req.SrcBytes then RENDER_ERR_BAD_BOUNDS
    elif int64 req.Offset + int64 req.Length > int64 slot.ByteSize then RENDER_ERR_BAD_BOUNDS
    elif slot.Target = RENDER_TARGET_BUFFER then
        if req.Height <> 1 || req.Width < 1 || req.Width > req.Length then RENDER_ERR_BAD_DIMS
        elif req.RowStride < req.Width || req.RowStride > req.Length then RENDER_ERR_BAD_BOUNDS
        else RENDER_OK
    elif slot.Target = RENDER_TARGET_TEX2D then
        if req.Width < 1 || req.Width > slot.Width || req.Height < 1 || req.Height > slot.Height then
            RENDER_ERR_BAD_DIMS
        else
            let minStride = int64 req.Width * int64 bpp
            if int64 req.RowStride < minStride || (req.RowStride % bpp) <> 0 then RENDER_ERR_BAD_BOUNDS
            elif int64 req.RowStride * int64 req.Height > int64 req.Length then RENDER_ERR_BAD_BOUNDS
            else RENDER_OK
    elif slot.Target = RENDER_TARGET_CUBE then
        // All six faces at once. The dimensions are those of one.
        if req.Width <> slot.Width || req.Height <> slot.Height then RENDER_ERR_BAD_DIMS
        elif req.Offset <> 0 || req.Length <> slot.ByteSize || req.RowStride <> slot.Width * 4 then RENDER_ERR_BAD_BOUNDS
        else RENDER_OK
    else RENDER_ERR_BAD_ARG

let renderBeginUpload (table: RenderTable) (client: int) (req: RenderUploadReq) =
    let struct (rc, idx) = renderResolveIdx table client req.Handle
    if rc <> RENDER_OK then rc
    else
        let slot = table.Clients.[client].Slots.[idx]
        if slot.PendingDma then RENDER_ERR_FENCE_BUSY
        else
            let valid = renderValidateUpload slot req
            if valid <> RENDER_OK then valid
            else
                slot.PendingDma <- true
                table.PendingOps <- table.PendingOps + 1
                RENDER_OK

let renderEndUpload (table: RenderTable) (client: int) (handle: int) =
    let struct (rc, idx) = renderResolveIdx table client handle
    if rc <> RENDER_OK then rc
    else
        let slot = table.Clients.[client].Slots.[idx]
        if not slot.PendingDma || slot.FenceState = RENDER_FENCE_ACQUIRE_ACTIVE then RENDER_ERR_BAD_FENCE
        else
            slot.PendingDma <- false
            table.PendingOps <- table.PendingOps - 1
            RENDER_OK

let renderAcquirePresent (table: RenderTable) (client: int) (req: RenderPresentReq) =
    let struct (rc, idx) = renderResolveIdx table client req.Handle
    if rc <> RENDER_OK then struct (rc, 0L)
    else
        let slot = table.Clients.[client].Slots.[idx]
        let bpp = renderFormatBpp req.Format
        if slot.Target <> RENDER_TARGET_TEX2D then struct (RENDER_ERR_BAD_BIND, 0L)
        elif bpp <> 4 || req.Format <> slot.Format || renderIsDepthFormat slot.Format then
            struct (RENDER_ERR_BAD_FORMAT, 0L)
        elif slot.FenceState = RENDER_FENCE_ACQUIRE_ACTIVE || slot.PendingDma then struct (RENDER_ERR_FENCE_BUSY, 0L)
        elif req.Offset < 0 || req.Length <= 0 || int64 req.Offset + int64 req.Length > int64 slot.ByteSize then
            struct (RENDER_ERR_BAD_BOUNDS, 0L)
        elif int64 req.Stride < int64 slot.Width * 4L || (req.Stride &&& 3) <> 0 ||
             int64 req.Stride * int64 slot.Height > int64 req.Length then
            struct (RENDER_ERR_BAD_BOUNDS, 0L)
        else
            let fence = renderNextFence table
            slot.FenceState <- RENDER_FENCE_ACQUIRE_ACTIVE
            slot.AcquireFence <- fence
            slot.PendingDma <- true
            table.PendingOps <- table.PendingOps + 1
            struct (RENDER_OK, fence)

let renderReleaseFence (table: RenderTable) (client: int) (handle: int) (fence: int64) =
    let struct (rc, idx) = renderResolveIdx table client handle
    if rc <> RENDER_OK then rc
    else
        let slot = table.Clients.[client].Slots.[idx]
        if slot.FenceState <> RENDER_FENCE_ACQUIRE_ACTIVE || fence <= 0L || slot.AcquireFence <> fence then
            RENDER_ERR_BAD_FENCE
        else
            slot.FenceState <- RENDER_FENCE_RELEASED
            slot.AcquireFence <- 0L
            if slot.PendingDma then
                slot.PendingDma <- false
                table.PendingOps <- table.PendingOps - 1
            RENDER_OK

let private renderClearSlot (table: RenderTable) (slot: RenderResourceSlot) =
    let info =
        { DeviceId = slot.DeviceId
          BackingRef = slot.BackingRef
          HadPendingDma = slot.PendingDma
          HadActiveFence = slot.FenceState = RENDER_FENCE_ACQUIRE_ACTIVE }
    if slot.PendingDma then table.PendingOps <- table.PendingOps - 1
    let nextGen = if slot.Generation < RENDER_MAX_GENERATION then slot.Generation + 1 else slot.Generation
    slot.Live <- false
    slot.Generation <- nextGen
    slot.DeviceId <- 0
    slot.Target <- 0
    slot.Format <- 0
    slot.Bind <- 0
    slot.Width <- 0
    slot.Height <- 0
    slot.ByteSize <- 0
    slot.BackingRef <- 0
    slot.PendingDma <- false
    slot.FenceState <- RENDER_FENCE_IDLE
    slot.AcquireFence <- 0L
    table.LiveResources <- table.LiveResources - 1
    table.ReleasedCount <- table.ReleasedCount + 1
    info

let renderDestroy (table: RenderTable) (client: int) (handle: int) (onRelease: RenderReleaseInfo -> unit) =
    let struct (rc, idx) = renderResolveIdx table client handle
    if rc <> RENDER_OK then rc
    else
        let slot = table.Clients.[client].Slots.[idx]
        if slot.FenceState = RENDER_FENCE_ACQUIRE_ACTIVE || slot.PendingDma then RENDER_ERR_FENCE_BUSY
        else
            let info = renderClearSlot table slot
            onRelease info
            RENDER_OK

// Force-retire a disconnected or dead client connection: reject future work,
// clear every live slot, advance generations, cancel pending DMA / fences,
// and invoke onRelease exactly once per live slot without disturbing siblings.
let renderRetireClient (table: RenderTable) (client: int) (onRelease: RenderReleaseInfo -> unit) =
    if not (renderClientValid table client) then RENDER_ERR_BAD_CLIENT
    else
        let conn = table.Clients.[client]
        conn.Retired <- true
        // ContextSerial and ContextId stay for the driver, which still has to
        // destroy the context.
        conn.ContextGranted <- false
        conn.Replay <- renderEmptyReplay ()
        let mutable retired = 0
        for i = 0 to RENDER_SLOTS_PER_CLIENT - 1 do
            let slot = conn.Slots.[i]
            if slot.Live then
                let info = renderClearSlot table slot
                onRelease info
                retired <- retired + 1
        retired

// Reopen a retired client slot for a newly launched connection while keeping
// every slot's monotonically increasing generation intact.
let renderResetClient (table: RenderTable) (client: int) =
    if not (renderClientValid table client) then RENDER_ERR_BAD_CLIENT
    else
        let conn = table.Clients.[client]
        if not conn.Retired then RENDER_ERR_BAD_ARG
        // Never let a new connection inherit its predecessor's textures or geometry.
        elif renderCacheLive table client > 0 || renderLeaseLive table client > 0 then RENDER_ERR_BAD_ARG
        // Nor its context, which the driver has yet to destroy.
        elif conn.ContextSerial <> 0L || conn.ContextId <> 0 then RENDER_ERR_BAD_ARG
        else
            conn.ContextGranted <- false
            conn.Replay <- renderEmptyReplay ()
            conn.Retired <- false
            RENDER_OK

// ============================================================================
// Pure VirGL3D command-stream validator & resource-ID rewriter (zero BCL deps).
//
// Validates packet framing, opcode allowlist, payload lengths, object handle
// uniqueness/types/bounds, shader stages (VS/FS), scissor ranges, and
// resource ownership. Every client resource ID is rewritten in outWords to
// the caller's private driver device ID; raw device IDs are never trusted.
// resources are the submission's planned descriptors, parallel to deviceResIds.
// ============================================================================

// Index of the descriptor a client ID names, or -1 if it has no device ID.
let private renderFindRes (resources: RenderUser3dResource[]) (deviceResIds: int[]) (clientId: int) =
    let mutable found = -1
    let mutable i = 0
    while i < resources.Length && found < 0 do
        if resources.[i].ClientResId = clientId && deviceResIds.[i] <> 0 then found <- i
        i <- i + 1
    found

let private renderResIsFloat (resources: RenderUser3dResource[]) (idx: int) =
    resources.[idx].Format = RENDER_FMT_RGBA16_FLOAT

// Leased geometry, new or live. Draws may read it as vertices or indices; no command
// may write it or read it in any other way.
let private renderResIsLease (resources: RenderUser3dResource[]) (idx: int) =
    resources.[idx].UploadOffset < 0 && resources.[idx].Target = RENDER_TARGET_BUFFER

// Leases and cubes: only the commands that check for them by name may use them.
let private renderResIsRestricted (resources: RenderUser3dResource[]) (idx: int) =
    renderResIsLease resources idx || resources.[idx].Target = RENDER_TARGET_CUBE

// Whether a resource is not restricted, or has one of the given binds.
let private renderBufferAllows (resources: RenderUser3dResource[]) (idx: int) (binds: int) =
    not (renderResIsRestricted resources idx) || (resources.[idx].Bind &&& binds) <> 0

// A cube has exactly one kind of sampler view: all faces of its only level, in its
// own format, unswizzled. No other resource may be viewed as a cube.
let private renderCheckCubeView (words: int[]) (p: int) (len: int) (r: RenderUser3dResource) =
    let isCube = r.Target = RENDER_TARGET_CUBE
    if (len >= 3 && (words.[p + 2] >>> 24) = RENDER_TARGET_CUBE) <> isCube then RENDER_ERR_BAD_ARG
    elif not isCube then RENDER_OK
    elif len <> 6 then RENDER_ERR_BAD_STREAM
    elif words.[p + 2] <> ((RENDER_TARGET_CUBE <<< 24) ||| renderVirglFormat r.Format) then RENDER_ERR_BAD_FORMAT
    elif words.[p + 3] <> (5 <<< 16) || words.[p + 4] <> 0 || words.[p + 5] <> 0x688 then RENDER_ERR_BAD_ARG
    else RENDER_OK

// R16G16B16A16_FLOAT (94) views name RGBA16_FLOAT targets with the needed binds,
// and those targets have no other views. Other formats may alias as before.
let private renderCheckFloatView (resources: RenderUser3dResource[]) (idx: int) (virglFmt: int) (bind: int) =
    if virglFmt = 94 then
        if not (renderResIsFloat resources idx) then RENDER_ERR_BAD_FORMAT
        elif resources.[idx].Target <> RENDER_TARGET_TEX2D || (resources.[idx].Bind &&& bind) <> bind then RENDER_ERR_BAD_BIND
        else RENDER_OK
    elif renderResIsFloat resources idx then RENDER_ERR_BAD_FORMAT
    else RENDER_OK

let private renderFindObj (objHandles: int[]) (handle: int) =
    let mutable found = -1
    let mutable i = 0
    while i < objHandles.Length && found < 0 do
        if objHandles.[i] = handle then found <- i
        i <- i + 1
    found

let private renderCheckObj (objHandles: int[]) (objTypes: int[]) (handle: int) (expectedType: int) =
    if handle = 0 then true
    else
        let idx = renderFindObj objHandles handle
        idx >= 0 && objTypes.[idx] = expectedType

let private renderIsColor2D (r: RenderUser3dResource) =
    r.Target = RENDER_TARGET_TEX2D && not (renderIsDepthFormat r.Format)

let private renderSpanFits (start: int) (size: int) (limit: int) =
    start >= 0 && size > 0 && size <= limit && start <= limit - size

// RESOURCE_COPY_REGION into one face of a persistent cube: all of a texture that this
// submission uploaded for it, tightly packed.
let private renderCheckFaceCopy (words: int[]) (p: int) (dst: RenderUser3dResource) (src: RenderUser3dResource) =
    let w = words.[p + 10]
    let h = words.[p + 11]
    if not (renderIsPersistentTexture dst) || src.Target <> RENDER_TARGET_TEX2D ||
       src.Bind <> RENDER_BIND_SAMPLER_VIEW || src.UploadOffset < 0 then RENDER_ERR_BAD_BIND
    elif src.Format <> dst.Format then RENDER_ERR_BAD_FORMAT
    elif words.[p + 1] <> 0 || words.[p + 4] < 0 || words.[p + 4] > 5 || words.[p + 6] <> 0 ||
         words.[p + 7] <> 0 || words.[p + 8] <> 0 || words.[p + 9] <> 0 || words.[p + 12] <> 1 then RENDER_ERR_BAD_ARG
    elif w <> src.Width || h <> src.Height || src.UploadBytes <> src.ByteSize ||
         int64 src.UploadBytes <> int64 w * int64 h * 4L then RENDER_ERR_BAD_BOUNDS
    elif renderSpanFits words.[p + 2] w dst.Width && renderSpanFits words.[p + 3] h dst.Height then RENDER_OK
    else RENDER_ERR_BAD_BOUNDS

// RESOURCE_COPY_REGION between two color textures, whose payload starts at p: one
// rectangle inside both, between different resources. Other copies are the host's
// to check, as before, except those that involve a cube.
let private renderCheckCopy (words: int[]) (p: int) (resources: RenderUser3dResource[]) (dst: int) (src: int) =
    if resources.[src].Target = RENDER_TARGET_CUBE then RENDER_ERR_BAD_BIND
    elif resources.[dst].Target = RENDER_TARGET_CUBE then renderCheckFaceCopy words p resources.[dst] resources.[src]
    elif not (renderIsColor2D resources.[dst] && renderIsColor2D resources.[src]) then
        // Only cubes have layers. renderScanCopy cannot tell, and relies on this.
        if words.[p + 4] <> 0 then RENDER_ERR_BAD_ARG else RENDER_OK
    elif dst = src then RENDER_ERR_BAD_HANDLE
    elif words.[p + 1] <> 0 || words.[p + 4] <> 0 || words.[p + 6] <> 0 || words.[p + 9] <> 0 || words.[p + 12] <> 1 then
        RENDER_ERR_BAD_ARG // a mip level, layer or depth
    else
        let w = words.[p + 10]
        let h = words.[p + 11]
        if renderSpanFits words.[p + 2] w resources.[dst].Width && renderSpanFits words.[p + 3] h resources.[dst].Height &&
           renderSpanFits words.[p + 7] w resources.[src].Width && renderSpanFits words.[p + 8] h resources.[src].Height then
            RENDER_OK
        else RENDER_ERR_BAD_BOUNDS

let renderValidateAndRewriteStream (words: int[]) (resources: RenderUser3dResource[]) (deviceResIds: int[]) (outWords: int[]) =
    if words.Length < 1 || words.Length * 4 > RENDER_MAX_STREAM_BYTES then RENDER_ERR_BAD_BOUNDS
    elif outWords.Length < words.Length || resources.Length <> deviceResIds.Length then RENDER_ERR_BAD_ARG
    else
        let objHandles = Array.zeroCreate<int> RENDER_MAX_OBJECTS_PER_SUBMIT
        let objTypes = Array.zeroCreate<int> RENDER_MAX_OBJECTS_PER_SUBMIT
        let objStages = Array.zeroCreate<int> RENDER_MAX_OBJECTS_PER_SUBMIT // of shaders; 1 (fragment) for cube views
        // O(1) open-addressed index for object handles (0 = empty, -1 = tombstone, >0 = slot + 1)
        let objIdxSize = 4096
        let objIdxMask = objIdxSize - 1
        let objIndex = Array.zeroCreate<int> objIdxSize
        let mutable objNextFree = 0
        let mutable objFreed = false
        let findObjFast (handle: int) =
            if handle = 0 then -1
            else
                let mutable s = (handle * -1640531527) &&& objIdxMask
                let mutable found = -1
                let mutable searching = true
                while searching do
                    let v = objIndex.[s]
                    if v = 0 then searching <- false
                    elif v > 0 && objHandles.[v - 1] = handle then
                        found <- v - 1
                        searching <- false
                    else s <- (s + 1) &&& objIdxMask
                found
        let checkObjFast (handle: int) (expectedType: int) =
            if handle = 0 then true
            else
                let idx = findObjFast handle
                idx >= 0 && objTypes.[idx] = expectedType
        let insertObjFast (handle: int) (idx: int) =
            let mutable s = (handle * -1640531527) &&& objIdxMask
            let mutable placed = false
            while not placed do
                let v = objIndex.[s]
                if v <= 0 then
                    objIndex.[s] <- idx + 1
                    placed <- true
                else s <- (s + 1) &&& objIdxMask
        let removeObjFast (handle: int) =
            let mutable s = (handle * -1640531527) &&& objIdxMask
            let mutable searching = true
            while searching do
                let v = objIndex.[s]
                if v = 0 then searching <- false
                elif v > 0 && objHandles.[v - 1] = handle then
                    objIndex.[s] <- -1
                    searching <- false
                else s <- (s + 1) &&& objIdxMask
        // O(1) open-addressed index for client resource IDs (resources.Length <= 512)
        let resIdxMask = 1023
        let resIndex = Array.zeroCreate<int> 1024
        for ri = 0 to resources.Length - 1 do
            if deviceResIds.[ri] <> 0 then
                let cid = resources.[ri].ClientResId
                let mutable rs = (cid * -1640531527) &&& resIdxMask
                while resIndex.[rs] <> 0 do rs <- (rs + 1) &&& resIdxMask
                resIndex.[rs] <- ri + 1
        let findResFast (clientId: int) =
            let mutable rs = (clientId * -1640531527) &&& resIdxMask
            let mutable found = -1
            let mutable searching = true
            while searching do
                let v = resIndex.[rs]
                if v = 0 then searching <- false
                elif resources.[v - 1].ClientResId = clientId then
                    found <- v - 1
                    searching <- false
                else rs <- (rs + 1) &&& resIdxMask
            found
        let total = words.Length
        let mutable pos = 0
        let mutable rc = RENDER_OK
        while pos < total && rc = RENDER_OK do
            let cmd0 = words.[pos]
            let ccmd = cmd0 &&& 0xFF
            let objType = (cmd0 >>> 8) &&& 0xFF
            let len = (cmd0 >>> 16) &&& 0xFFFF
            let remaining = total - pos - 1
            if len > remaining || 1 + len > RENDER_MAX_SUBMIT_BYTES / 4 then
                rc <- RENDER_ERR_BAD_STREAM
            else
                outWords.[pos] <- cmd0
                let p = pos + 1
                for i = 0 to len - 1 do
                    outWords.[p + i] <- words.[p + i]
                if ccmd = VIRGL_CCMD_NOP then ()
                elif ccmd = VIRGL_CCMD_CREATE_OBJECT then
                    // Queries, stream output targets and MSAA surfaces (the types above
                    // SURFACE) name resources that are not rewritten here.
                    if objType < 1 || objType > VIRGL_OBJ_SURFACE || len < 1 then
                        rc <- RENDER_ERR_BAD_OBJECT
                    else
                        let handle = words.[p]
                        if handle = 0 || findObjFast handle >= 0 then
                            rc <- RENDER_ERR_BAD_OBJECT
                        else
                            let freeIdx =
                                if objNextFree < RENDER_MAX_OBJECTS_PER_SUBMIT then
                                    let idx = objNextFree
                                    objNextFree <- objNextFree + 1
                                    idx
                                elif objFreed then renderFindObj objHandles 0
                                else -1
                            if freeIdx < 0 then
                                rc <- RENDER_ERR_TABLE_FULL
                            else
                                if objType = VIRGL_OBJ_SURFACE then
                                    if len <> 5 then rc <- RENDER_ERR_BAD_STREAM
                                    else
                                        let res = findResFast words.[p + 1]
                                        if res < 0 then rc <- RENDER_ERR_BAD_HANDLE
                                        elif renderResIsRestricted resources res then rc <- RENDER_ERR_BAD_BIND
                                        elif not (renderValidateSurfaceFormat words.[p + 2]) then rc <- RENDER_ERR_BAD_FORMAT
                                        else
                                            rc <- renderCheckFloatView resources res words.[p + 2] RENDER_BIND_RENDER_TARGET
                                            if rc = RENDER_OK then outWords.[p + 1] <- deviceResIds.[res]
                                elif objType = VIRGL_OBJ_SAMPLER_VIEW then
                                    if len < 2 then rc <- RENDER_ERR_BAD_STREAM
                                    else
                                        let res = findResFast words.[p + 1]
                                        // A view too short to name its format has format 0.
                                        let viewFmt = if len >= 3 then words.[p + 2] &&& 0x00FFFFFF else 0
                                        if res < 0 then rc <- RENDER_ERR_BAD_HANDLE
                                        elif renderResIsLease resources res then rc <- RENDER_ERR_BAD_BIND
                                        elif len >= 3 && not (renderValidateSamplerViewFormat viewFmt) then
                                            rc <- RENDER_ERR_BAD_FORMAT
                                        else
                                            // A sampled float texture is a render target too.
                                            rc <- renderCheckFloatView resources res viewFmt RENDER_BIND_OFFSCREEN_MASK
                                            if rc = RENDER_OK then rc <- renderCheckCubeView words p len resources.[res]
                                            if rc = RENDER_OK then outWords.[p + 1] <- deviceResIds.[res]
                                elif objType = VIRGL_OBJ_SHADER then
                                    if len < 5 then rc <- RENDER_ERR_BAD_STREAM
                                    else
                                        let stage = words.[p + 1]
                                        let textLen = words.[p + 2]
                                        if stage <> 0 && stage <> 1 then rc <- RENDER_ERR_BAD_ARG
                                        elif (textLen &&& 0x80000000) = 0 && (textLen < 1 || textLen > (len - 5) * 4) then
                                            rc <- RENDER_ERR_BAD_STREAM
                                if rc = RENDER_OK then
                                    objHandles.[freeIdx] <- handle
                                    objTypes.[freeIdx] <- objType
                                    objStages.[freeIdx] <-
                                        if objType = VIRGL_OBJ_SHADER then words.[p + 1]
                                        elif objType = VIRGL_OBJ_SAMPLER_VIEW && len = 6 &&
                                             (words.[p + 2] >>> 24) = RENDER_TARGET_CUBE then 1
                                        else 0
                                    insertObjFast handle freeIdx
                elif ccmd = VIRGL_CCMD_BIND_OBJECT then
                    if objType < 1 || objType > VIRGL_OBJ_MAX || len <> 1 then
                        rc <- RENDER_ERR_BAD_STREAM
                    elif not (checkObjFast words.[p] objType) then
                        rc <- RENDER_ERR_BAD_OBJECT
                elif ccmd = VIRGL_CCMD_DESTROY_OBJECT then
                    if len <> 1 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        // Handle 0 marks free table entries.
                        let idx = if words.[p] = 0 then -1 else findObjFast words.[p]
                        if idx < 0 || objTypes.[idx] <> objType then rc <- RENDER_ERR_BAD_OBJECT
                        else
                            removeObjFast words.[p]
                            objHandles.[idx] <- 0
                            objTypes.[idx] <- 0
                            objFreed <- true
                elif ccmd = VIRGL_CCMD_SET_VIEWPORT_STATE then
                    if len < 7 || ((len - 1) % 6) <> 0 then rc <- RENDER_ERR_BAD_STREAM
                elif ccmd = VIRGL_CCMD_SET_FRAMEBUFFER_STATE then
                    if len < 2 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let nrCbufs = words.[p]
                        if nrCbufs < 0 || nrCbufs > VIRGL_MAX_COLOR_BUFS || len <> 2 + nrCbufs then
                            rc <- RENDER_ERR_BAD_STREAM
                        elif not (checkObjFast words.[p + 1] VIRGL_OBJ_SURFACE) then
                            rc <- RENDER_ERR_BAD_OBJECT
                        else
                            let mutable i = 0
                            while i < nrCbufs && rc = RENDER_OK do
                                if not (checkObjFast words.[p + 2 + i] VIRGL_OBJ_SURFACE) then
                                    rc <- RENDER_ERR_BAD_OBJECT
                                i <- i + 1
                elif ccmd = VIRGL_CCMD_SET_VERTEX_BUFFERS then
                    if len < 3 || (len % 3) <> 0 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let mutable i = 0
                        while i < len && rc = RENDER_OK do
                            let resId = words.[p + i + 2]
                            if resId <> 0 then
                                let res = findResFast resId
                                if res < 0 then rc <- RENDER_ERR_BAD_HANDLE
                                elif renderResIsFloat resources res ||
                                     not (renderBufferAllows resources res RENDER_BIND_VERTEX_BUFFER) then
                                    rc <- RENDER_ERR_BAD_BIND
                                else outWords.[p + i + 2] <- deviceResIds.[res]
                            i <- i + 3
                elif ccmd = VIRGL_CCMD_CLEAR then
                    if len <> 8 then rc <- RENDER_ERR_BAD_STREAM
                elif ccmd = VIRGL_CCMD_DRAW_VBO then
                    if len <> 12 && len <> 14 then rc <- RENDER_ERR_BAD_STREAM
                elif ccmd = VIRGL_CCMD_RESOURCE_INLINE_WRITE then
                    if len < 11 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let res = findResFast words.[p]
                        if res < 0 then rc <- RENDER_ERR_BAD_HANDLE
                        // Float targets are never uploaded, inline or otherwise.
                        elif renderResIsFloat resources res then rc <- RENDER_ERR_BAD_FORMAT
                        elif renderResIsRestricted resources res then rc <- RENDER_ERR_BAD_BIND
                        else outWords.[p] <- deviceResIds.[res]
                elif ccmd = VIRGL_CCMD_SET_SAMPLER_VIEWS then
                    if len < 2 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let mutable i = 2
                        while i < len && rc = RENDER_OK do
                            let handle = words.[p + i]
                            if handle <> 0 then
                                let idx = findObjFast handle
                                if idx < 0 || objTypes.[idx] <> VIRGL_OBJ_SAMPLER_VIEW then
                                    rc <- RENDER_ERR_BAD_OBJECT
                                elif words.[p] <> 1 && objStages.[idx] = 1 then
                                    rc <- RENDER_ERR_BAD_BIND // a cube outside the fragment stage
                            i <- i + 1
                elif ccmd = VIRGL_CCMD_SET_INDEX_BUFFER then
                    if len <> 1 && len <> 3 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let resId = words.[p]
                        if resId <> 0 then
                            let res = findResFast resId
                            if res < 0 then rc <- RENDER_ERR_BAD_HANDLE
                            // Leased vertices and indices may share one buffer.
                            elif renderResIsFloat resources res ||
                                 not (renderBufferAllows resources res (RENDER_BIND_VERTEX_BUFFER ||| RENDER_BIND_INDEX_BUFFER)) then
                                rc <- RENDER_ERR_BAD_BIND
                            else outWords.[p] <- deviceResIds.[res]
                elif ccmd = VIRGL_CCMD_SET_CONSTANT_BUFFER then
                    if len < 2 then rc <- RENDER_ERR_BAD_STREAM
                    elif words.[p] <> 0 && words.[p] <> 1 then rc <- RENDER_ERR_BAD_ARG
                elif ccmd = VIRGL_CCMD_SET_STENCIL_REF then
                    if len <> 1 then rc <- RENDER_ERR_BAD_STREAM
                elif ccmd = VIRGL_CCMD_SET_BLEND_COLOR then
                    if len <> 4 then rc <- RENDER_ERR_BAD_STREAM
                elif ccmd = VIRGL_CCMD_SET_SCISSOR_STATE then
                    if len < 3 || ((len - 1) % 2) <> 0 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let mutable i = 1
                        while i < len && rc = RENDER_OK do
                            let minXY = words.[p + i]
                            let maxXY = words.[p + i + 1]
                            let minX = minXY &&& 0xFFFF
                            let minY = (minXY >>> 16) &&& 0xFFFF
                            let maxX = maxXY &&& 0xFFFF
                            let maxY = (maxXY >>> 16) &&& 0xFFFF
                            if minX > maxX || minY > maxY then rc <- RENDER_ERR_BAD_BOUNDS
                            i <- i + 2
                elif ccmd = VIRGL_CCMD_BLIT then
                    if len <> 21 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let dst = findResFast words.[p + 3]
                        let src = findResFast words.[p + 12]
                        if dst < 0 || src < 0 then rc <- RENDER_ERR_BAD_HANDLE
                        elif renderResIsRestricted resources dst || renderResIsRestricted resources src then rc <- RENDER_ERR_BAD_BIND
                        elif not (renderValidateVirglFormat words.[p + 5]) || not (renderValidateVirglFormat words.[p + 14]) then
                            rc <- RENDER_ERR_BAD_FORMAT
                        elif renderResIsFloat resources dst || renderResIsFloat resources src then rc <- RENDER_ERR_BAD_FORMAT
                        else
                            outWords.[p + 3] <- deviceResIds.[dst]
                            outWords.[p + 12] <- deviceResIds.[src]
                elif ccmd = VIRGL_CCMD_RESOURCE_COPY_REGION then
                    if len <> 13 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let dst = findResFast words.[p]
                        let src = findResFast words.[p + 5]
                        if dst < 0 || src < 0 then rc <- RENDER_ERR_BAD_HANDLE
                        elif renderResIsLease resources dst || renderResIsLease resources src then rc <- RENDER_ERR_BAD_BIND
                        elif renderResIsFloat resources dst || renderResIsFloat resources src then rc <- RENDER_ERR_BAD_FORMAT
                        else
                            rc <- renderCheckCopy words p resources dst src
                            if rc = RENDER_OK then
                                outWords.[p] <- deviceResIds.[dst]
                                outWords.[p + 5] <- deviceResIds.[src]
                elif ccmd = VIRGL_CCMD_BIND_SAMPLER_STATES then
                    if len < 2 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let mutable i = 2
                        while i < len && rc = RENDER_OK do
                            if not (checkObjFast words.[p + i] VIRGL_OBJ_SAMPLER_STATE) then
                                rc <- RENDER_ERR_BAD_OBJECT
                            i <- i + 1
                elif ccmd = VIRGL_CCMD_SET_CLIP_STATE then
                    if len <> 32 then rc <- RENDER_ERR_BAD_STREAM
                elif ccmd = VIRGL_CCMD_SET_SAMPLE_MASK then
                    if len <> 1 then rc <- RENDER_ERR_BAD_STREAM
                elif ccmd = VIRGL_CCMD_SET_UNIFORM_BUFFER then
                    if len <> 5 then rc <- RENDER_ERR_BAD_STREAM
                    elif words.[p] <> 0 && words.[p] <> 1 then rc <- RENDER_ERR_BAD_ARG
                    else
                        let resId = words.[p + 4]
                        if resId <> 0 then
                            let res = findResFast resId
                            if res < 0 then rc <- RENDER_ERR_BAD_HANDLE
                            elif renderResIsFloat resources res || renderResIsRestricted resources res then
                                rc <- RENDER_ERR_BAD_BIND
                            else outWords.[p + 4] <- deviceResIds.[res]
                elif ccmd = VIRGL_CCMD_BIND_SHADER then
                    if len <> 2 then rc <- RENDER_ERR_BAD_STREAM
                    elif words.[p + 1] <> 0 && words.[p + 1] <> 1 then rc <- RENDER_ERR_BAD_ARG
                    elif words.[p] <> 0 then
                        let idx = findObjFast words.[p]
                        if idx < 0 || objTypes.[idx] <> VIRGL_OBJ_SHADER || objStages.[idx] <> words.[p + 1] then
                            rc <- RENDER_ERR_BAD_OBJECT
                elif ccmd = VIRGL_CCMD_SET_MIN_SAMPLES then
                    if len <> 1 then rc <- RENDER_ERR_BAD_STREAM
                elif ccmd = VIRGL_CCMD_END_TRANSFERS then
                    if len <> 0 then rc <- RENDER_ERR_BAD_STREAM
                else
                    rc <- RENDER_ERR_BAD_OPCODE
                pos <- pos + 1 + len
        rc

// ============================================================================
// Command-state reuse in a persistent context.
//
// Input is a stream that renderValidateAndRewriteStream accepted for this one
// submission, so it creates everything it uses. Output has the same effect in a
// context that still holds the previous submission's immutable objects:
//   1. destroy those that this stream does not create again, word for word. If it
//      creates no immutable object (a clear or copy pass), destroy only those whose
//      handles it takes, unless keeping the others would exceed the quotas;
//   2. the stream, without the CREATE_OBJECT packets of those it does;
//   3. unbind all that was bound, reset the blend color and stencil reference,
//      and destroy surfaces and sampler views, which refer to resources.
// So nothing is bound between submissions, and no object outlives its resource.
// Only the packets that rbt-gpu generates are accepted, and a draw or clear must
// not depend on state that this stream did not set.
// ============================================================================

let RENDER_REPLAY_INDEX = 4096 // a power of two, over RENDER_MAX_OBJECTS_PER_SUBMIT
let RENDER_REPLAY_SLOTS = 32  // vertex, uniform, sampler and sampler view slots
let RENDER_REPLAY_MAX_CACHED = 4096 // immutable VirGL objects retained across submissions
let RENDER_REPLAY_CACHE_INDEX = 8192 // power of two >= 2 * RENDER_REPLAY_MAX_CACHED
let RENDER_REPLAY_MAX_CACHED_WORDS = 1048576 // 4 MiB of retained CREATE_OBJECT packets

// State bits. 1 <<< objType is a bound blend, rasterizer, DSA or vertex layout,
// and RENDER_STATE_SHADER <<< stage a shader.
let RENDER_STATE_SHADER = 0x100
let RENDER_STATE_FRAMEBUFFER = 0x400
let RENDER_STATE_VERTICES = 0x800
let RENDER_STATE_INDICES = 0x1000
let RENDER_STATE_VIEWPORT = 0x2000
let RENDER_STATE_SCISSOR = 0x4000
let RENDER_STATE_CONSTANTS = 0x8000
let RENDER_STATE_BLEND_COLOR = 0x10000
let RENDER_STATE_STENCIL_REF = 0x20000
// Everything a draw needs besides buffers: the four objects, both shaders, the
// framebuffer, viewport, scissor and viewport correction.
let RENDER_STATE_DRAW = 0xE72E

// The most words renderPrepareReplay may return: a full client stream and all that
// it may add, which is
//   2 words to destroy each stale object, and each surface or view of this stream;
//   6 to unbind each uniform buffer slot of both stages;
//   one packet for the sampler and one for the view slots of each stage;
//   27, rounded up, for the other state.
// This is no client limit: every input is still bound by RENDER_MAX_SUBMIT_BYTES, as
// is each SUBMIT_3D (see renderNextSlice).
let RENDER_REPLAY_MAX_WORDS =
    RENDER_MAX_STREAM_BYTES / 4 +
    2 * RENDER_REPLAY_MAX_CACHED + 2 * RENDER_MAX_OBJECTS_PER_SUBMIT +
    2 * RENDER_REPLAY_SLOTS * 6 +
    4 * (2 + RENDER_REPLAY_SLOTS + 1) +
    64

// What one stream creates, binds and touches. Objects are numbered in stream order.
type private RenderReplayScan = {
    ScanIndex: int[]    // open-addressed by handle: object number + 1, or 0
    ScanAt: int[]       // position of the object's CREATE_OBJECT packet
    ScanInfo: int[]     // a shader's stage; the vertex buffers a layout reads
    ScanKept: bool[]    // already in the context
    ScanViews: int[]    // per stage: sampler view slots used
    ScanSamplers: int[] // per stage: sampler slots used
    ScanUniforms: int[] // per stage: mask of uniform buffer slots used
    mutable ScanCount: int
    mutable ScanTouched: int // state to undo at the end
    mutable ScanReady: int   // state set now
    mutable ScanLayoutBuffers: int
    mutable ScanVertexBuffers: int
}

let private renderPacketLength (header: int) = (header >>> 16) &&& 0xFFFF
let private renderPacketObject (header: int) = (header >>> 8) &&& 0xFF

// How many words of a validated stream the next SUBMIT_3D takes, from a packet
// boundary at `offset`: all that remain if they fit, or else as many whole packets as
// do. 0 = nothing remains, or the next packet alone is too long; submit no more then.
// Any two slices in a row exceed one SUBMIT_3D, so RENDER_REPLAY_MAX_WORDS need at
// most three. Allocates nothing.
let renderNextSlice (words: int[]) (offset: int) : int =
    let limit = RENDER_MAX_SUBMIT_BYTES / 4
    if offset < 0 || offset >= words.Length then 0
    elif words.Length - offset <= limit then words.Length - offset
    else
        // More than `limit` words remain, so every header read here is inside.
        let mutable count = 0
        let mutable size = 1 + renderPacketLength words.[offset]
        while count + size <= limit do
            count <- count + size
            size <- 1 + renderPacketLength words.[offset + count]
        count

// Surfaces and sampler views refer to resources. All other objects are immutable.
let private renderIsResourceObject (objType: int) =
    objType = VIRGL_OBJ_SURFACE || objType = VIRGL_OBJ_SAMPLER_VIEW

// Number of the object this stream created under a handle, or -1.
let private renderScanFind (scan: RenderReplayScan) (words: int[]) (handle: int) =
    let mutable slot = handle &&& (RENDER_REPLAY_INDEX - 1)
    let mutable found = -1
    let mutable looking = true
    while looking do
        let entry = scan.ScanIndex.[slot]
        if entry = 0 then looking <- false
        elif words.[scan.ScanAt.[entry - 1] + 1] = handle then
            found <- entry - 1
            looking <- false
        else slot <- (slot + 1) &&& (RENDER_REPLAY_INDEX - 1)
    found

// Number of a live object of the given type, or -1.
let private renderScanObject (scan: RenderReplayScan) (words: int[]) (handle: int) (objType: int) =
    let found = if handle = 0 then -1 else renderScanFind scan words handle
    if found >= 0 && renderPacketObject words.[scan.ScanAt.[found]] = objType then found else -1

// Check the shape of a CREATE_OBJECT payload at p. Returns its ScanInfo or an error.
let private renderScanShape (words: int[]) (p: int) (objType: int) (len: int) =
    if objType = VIRGL_OBJ_SHADER then
        let textWords = len - 5
        if textWords < 1 then RENDER_ERR_BAD_STREAM
        elif words.[p + 1] <> 0 && words.[p + 1] <> 1 then RENDER_ERR_BAD_ARG
        // One packet holds the whole text. A continuation has the high bit set.
        elif words.[p + 2] <= (textWords - 1) * 4 || words.[p + 2] > textWords * 4 then RENDER_ERR_BAD_STREAM
        elif words.[p + 4] <> 0 then RENDER_ERR_BAD_STREAM // stream output
        else words.[p + 1]
    elif objType = VIRGL_OBJ_VERTEX_ELEMENTS then
        let count = (len - 1) / 4
        if len < 1 || (len - 1) % 4 <> 0 || count > RENDER_REPLAY_SLOTS then RENDER_ERR_BAD_STREAM
        else
            // Each element is offset, divisor, vertex buffer and format.
            let mutable buffers = 0
            let mutable i = 0
            while i < count && buffers >= 0 do
                let buffer = words.[p + 3 + i * 4]
                if buffer < 0 || buffer >= RENDER_REPLAY_SLOTS then buffers <- RENDER_ERR_BAD_ARG
                elif buffer >= buffers then buffers <- buffer + 1
                i <- i + 1
            buffers
    else
        let expected =
            if objType = VIRGL_OBJ_BLEND then 11
            elif objType = VIRGL_OBJ_RASTERIZER || objType = VIRGL_OBJ_SAMPLER_STATE then 9
            elif objType = VIRGL_OBJ_DSA || objType = VIRGL_OBJ_SURFACE then 5
            elif objType = VIRGL_OBJ_SAMPLER_VIEW then 6
            else 0
        if expected = 0 then RENDER_ERR_BAD_OBJECT
        elif len <> expected then RENDER_ERR_BAD_STREAM
        else 0

let private renderScanCreate (scan: RenderReplayScan) (words: int[]) (p: int) (objType: int) (len: int) =
    let info = renderScanShape words p objType len
    if info < 0 then info
    elif words.[p] = 0 || words.[p] = RENDER_INTERNAL_SURFACE then RENDER_ERR_BAD_HANDLE
    elif renderScanFind scan words words.[p] >= 0 then RENDER_ERR_BAD_OBJECT
    elif scan.ScanCount >= RENDER_MAX_OBJECTS_PER_SUBMIT then RENDER_ERR_TABLE_FULL
    else
        let mutable slot = words.[p] &&& (RENDER_REPLAY_INDEX - 1)
        while scan.ScanIndex.[slot] <> 0 do
            slot <- (slot + 1) &&& (RENDER_REPLAY_INDEX - 1)
        scan.ScanAt.[scan.ScanCount] <- p - 1
        scan.ScanInfo.[scan.ScanCount] <- info
        scan.ScanCount <- scan.ScanCount + 1
        scan.ScanIndex.[slot] <- scan.ScanCount
        RENDER_OK

let private renderScanSet (scan: RenderReplayScan) (bit: int) (live: bool) =
    if live then
        scan.ScanReady <- scan.ScanReady ||| bit
        scan.ScanTouched <- scan.ScanTouched ||| bit
    else scan.ScanReady <- scan.ScanReady &&& ~~~bit

// SET_SAMPLER_VIEWS or BIND_SAMPLER_STATES: stage, first slot (0), handles.
let private renderScanSlots (scan: RenderReplayScan) (words: int[]) (p: int) (len: int) (objType: int) (used: int[]) =
    let count = len - 2
    if count < 0 || count > RENDER_REPLAY_SLOTS then RENDER_ERR_BAD_STREAM
    elif (words.[p] <> 0 && words.[p] <> 1) || words.[p + 1] <> 0 then RENDER_ERR_BAD_ARG
    else
        let mutable rc = RENDER_OK
        let mutable i = 0
        while i < count && rc = RENDER_OK do
            let handle = words.[p + 2 + i]
            if handle <> 0 && renderScanObject scan words handle objType < 0 then rc <- RENDER_ERR_BAD_OBJECT
            i <- i + 1
        if count > used.[words.[p]] then used.[words.[p]] <- count
        rc

// Check a RESOURCE_COPY_REGION payload of `len` words at p. The validator knows the
// resources, and has checked the rectangles, and that only a cube has a layer but 0.
let private renderScanCopy (words: int[]) (p: int) (len: int) =
    if len <> 13 then RENDER_ERR_BAD_STREAM
    elif words.[p + 1] <> 0 || words.[p + 4] < 0 || words.[p + 4] > 5 || words.[p + 6] <> 0 || words.[p + 9] <> 0 ||
         words.[p + 10] < 1 || words.[p + 11] < 1 || words.[p + 12] <> 1 then RENDER_ERR_BAD_ARG
    else RENDER_OK

// Whether the stream is nothing but well-formed copies. Allocates nothing.
let private renderIsCopyStream (words: int[]) =
    let mutable copies = true
    let mutable pos = 0
    while copies && pos < words.Length do
        copies <-
            words.[pos] = (VIRGL_CCMD_RESOURCE_COPY_REGION ||| (13 <<< 16)) &&
            words.Length - pos > 13 &&
            renderScanCopy words (pos + 1) 13 = RENDER_OK
        pos <- pos + 14
    copies

// Check one packet, whose payload starts at p and lies inside the stream.
let private renderScanPacket(scan: RenderReplayScan) (words: int[]) (p: int) =
    let header = words.[p - 1]
    let ccmd = header &&& 0xFF
    let objType = renderPacketObject header
    let len = renderPacketLength header
    if ccmd = VIRGL_CCMD_CREATE_OBJECT then renderScanCreate scan words p objType len
    elif ccmd = VIRGL_CCMD_BIND_OBJECT then
        if len <> 1 then RENDER_ERR_BAD_STREAM
        elif objType <> VIRGL_OBJ_BLEND && objType <> VIRGL_OBJ_RASTERIZER && objType <> VIRGL_OBJ_DSA &&
             objType <> VIRGL_OBJ_VERTEX_ELEMENTS then RENDER_ERR_BAD_OBJECT
        else
            let found = renderScanObject scan words words.[p] objType
            if words.[p] <> 0 && found < 0 then RENDER_ERR_BAD_OBJECT
            else
                renderScanSet scan (1 <<< objType) (found >= 0)
                if found >= 0 && objType = VIRGL_OBJ_VERTEX_ELEMENTS then
                    scan.ScanLayoutBuffers <- scan.ScanInfo.[found]
                RENDER_OK
    // Only renderReplayEmit destroys objects.
    elif ccmd = VIRGL_CCMD_DESTROY_OBJECT then RENDER_ERR_BAD_OPCODE
    elif objType <> 0 then RENDER_ERR_BAD_STREAM
    elif ccmd = VIRGL_CCMD_BIND_SHADER then
        if len <> 2 then RENDER_ERR_BAD_STREAM
        elif words.[p + 1] <> 0 && words.[p + 1] <> 1 then RENDER_ERR_BAD_ARG
        else
            let stage = words.[p + 1]
            let found = renderScanObject scan words words.[p] VIRGL_OBJ_SHADER
            if words.[p] <> 0 && (found < 0 || scan.ScanInfo.[found] <> stage) then RENDER_ERR_BAD_OBJECT
            else
                // A depth-only pipeline binds no fragment shader, explicitly.
                renderScanSet scan (RENDER_STATE_SHADER <<< stage) (found >= 0 || stage = 1)
                RENDER_OK
    elif ccmd = VIRGL_CCMD_SET_FRAMEBUFFER_STATE then
        if len < 2 || words.[p] <> len - 2 || words.[p] > VIRGL_MAX_COLOR_BUFS then RENDER_ERR_BAD_STREAM
        else
            let mutable rc = RENDER_OK
            let mutable live = false
            let mutable i = 1
            while i < len && rc = RENDER_OK do
                let handle = words.[p + i]
                if handle <> 0 then
                    if renderScanObject scan words handle VIRGL_OBJ_SURFACE < 0 then rc <- RENDER_ERR_BAD_OBJECT
                    else live <- true
                i <- i + 1
            renderScanSet scan RENDER_STATE_FRAMEBUFFER live
            rc
    elif ccmd = VIRGL_CCMD_SET_VERTEX_BUFFERS then
        if len < 3 || len % 3 <> 0 || len / 3 > RENDER_REPLAY_SLOTS then RENDER_ERR_BAD_STREAM
        else
            scan.ScanVertexBuffers <- len / 3
            renderScanSet scan RENDER_STATE_VERTICES true
            RENDER_OK
    elif ccmd = VIRGL_CCMD_SET_INDEX_BUFFER then
        if len <> 3 && (len <> 1 || words.[p] <> 0) then RENDER_ERR_BAD_STREAM
        else
            renderScanSet scan RENDER_STATE_INDICES (words.[p] <> 0)
            RENDER_OK
    elif ccmd = VIRGL_CCMD_SET_UNIFORM_BUFFER then
        if len <> 5 then RENDER_ERR_BAD_STREAM
        elif (words.[p] <> 0 && words.[p] <> 1) || words.[p + 1] < 0 || words.[p + 1] >= RENDER_REPLAY_SLOTS ||
             words.[p + 2] < 0 || words.[p + 3] < 0 then RENDER_ERR_BAD_ARG
        else
            if words.[p + 4] <> 0 then
                scan.ScanUniforms.[words.[p]] <- scan.ScanUniforms.[words.[p]] ||| (1 <<< words.[p + 1])
            RENDER_OK
    elif ccmd = VIRGL_CCMD_SET_SAMPLER_VIEWS then
        renderScanSlots scan words p len VIRGL_OBJ_SAMPLER_VIEW scan.ScanViews
    elif ccmd = VIRGL_CCMD_BIND_SAMPLER_STATES then
        renderScanSlots scan words p len VIRGL_OBJ_SAMPLER_STATE scan.ScanSamplers
    elif ccmd = VIRGL_CCMD_SET_VIEWPORT_STATE then
        if len <> 7 || words.[p] <> 0 then RENDER_ERR_BAD_STREAM
        else
            renderScanSet scan RENDER_STATE_VIEWPORT true
            RENDER_OK
    elif ccmd = VIRGL_CCMD_SET_SCISSOR_STATE then
        if len <> 3 || words.[p] <> 0 then RENDER_ERR_BAD_STREAM
        else
            renderScanSet scan RENDER_STATE_SCISSOR true
            RENDER_OK
    elif ccmd = VIRGL_CCMD_SET_CONSTANT_BUFFER then
        // Only the vertex shader's viewport correction.
        if len <> 6 || words.[p] <> 0 || words.[p + 1] <> 0 then RENDER_ERR_BAD_STREAM
        else
            renderScanSet scan RENDER_STATE_CONSTANTS true
            RENDER_OK
    elif ccmd = VIRGL_CCMD_SET_BLEND_COLOR then
        if len <> 4 then RENDER_ERR_BAD_STREAM
        else
            renderScanSet scan RENDER_STATE_BLEND_COLOR true
            RENDER_OK
    elif ccmd = VIRGL_CCMD_SET_STENCIL_REF then
        if len <> 1 then RENDER_ERR_BAD_STREAM
        else
            renderScanSet scan RENDER_STATE_STENCIL_REF true
            RENDER_OK
    elif ccmd = VIRGL_CCMD_CLEAR then
        if len <> 8 || (scan.ScanReady &&& RENDER_STATE_FRAMEBUFFER) = 0 then RENDER_ERR_BAD_STREAM
        else RENDER_OK
    elif ccmd = VIRGL_CCMD_DRAW_VBO then
        if len <> 12 || words.[p + 11] <> 0 then RENDER_ERR_BAD_STREAM // count from stream output
        elif (scan.ScanReady &&& RENDER_STATE_DRAW) <> RENDER_STATE_DRAW ||
             scan.ScanLayoutBuffers > scan.ScanVertexBuffers then RENDER_ERR_BAD_STREAM
        elif words.[p + 3] <> 0 && (scan.ScanReady &&& RENDER_STATE_INDICES) = 0 then RENDER_ERR_BAD_STREAM
        else RENDER_OK
    elif ccmd = VIRGL_CCMD_RESOURCE_COPY_REGION then renderScanCopy words p len
    elif ccmd = VIRGL_CCMD_BLIT then
        if len <> 21 then RENDER_ERR_BAD_STREAM else RENDER_OK
    else RENDER_ERR_BAD_OPCODE

// Whether the packets at a.[i] and b.[j] are equal, headers included.
let private renderSamePacket (a: int[]) (i: int) (b: int[]) (j: int) =
    let size = 1 + renderPacketLength a.[i]
    let mutable k = 0
    while k < size && a.[i + k] = b.[j + k] do
        k <- k + 1
    k = size

// Write a packet of zeros but for its first two payload words, and return the
// position after it. Counts without writing if `out` is empty.
let private renderPutPacket (out: int[]) (at: int) (ccmd: int) (objType: int) (len: int) (first: int) (second: int) =
    if out.Length > 0 then
        out.[at] <- ccmd ||| (objType <<< 8) ||| (len <<< 16)
        if len > 0 then out.[at + 1] <- first
        if len > 1 then out.[at + 2] <- second
    at + 1 + len

let private renderReplayBuild (words: int[]) (count: int) : RenderReplay =
    if count <= 0 || words.Length = 0 then renderEmptyReplay ()
    else
        let positions = Array.zeroCreate<int> count
        let index = Array.zeroCreate<int> RENDER_REPLAY_CACHE_INDEX
        let mask = RENDER_REPLAY_CACHE_INDEX - 1
        let mutable pos = 0
        let mutable k = 0
        while pos < words.Length && k < count do
            positions.[k] <- pos
            let handle = words.[pos + 1]
            let mutable slot = handle &&& mask
            while index.[slot] <> 0 do
                slot <- (slot + 1) &&& mask
            index.[slot] <- k + 1
            pos <- pos + 1 + renderPacketLength words.[pos]
            k <- k + 1
        { ReplayWords = words; ReplayCount = k; ReplayPos = positions; ReplayIndex = index }

let private renderReplayFind (r: RenderReplay) (handle: int) : int =
    if r.ReplayCount = 0 || r.ReplayIndex.Length = 0 then -1
    else
        let mask = RENDER_REPLAY_CACHE_INDEX - 1
        let mutable slot = handle &&& mask
        let mutable found = -1
        let mutable looking = true
        while looking do
            let entry = r.ReplayIndex.[slot]
            if entry = 0 then looking <- false
            else
                let pos = r.ReplayPos.[entry - 1]
                if r.ReplayWords.[pos + 1] = handle then
                    found <- pos
                    looking <- false
                else slot <- (slot + 1) &&& mask
        found

// Write the submission into a zeroed array, or only measure it if that is empty.
// Returns its length. `keepOthers` spares held objects whose handles are not in the stream.
let private renderReplayEmit (scan: RenderReplayScan) (previous: RenderReplay) (keepOthers: bool) (replacedCount: int) (words: int[]) (out: int[]) =
    let mutable at = 0
    // Nothing is bound yet, so stale objects can go. A replacement under the same
    // handle, whatever its type, comes later.
    if keepOthers then
        if replacedCount > 0 then
            let prevWords = previous.ReplayWords
            for i = 0 to scan.ScanCount - 1 do
                if not scan.ScanKept.[i] then
                    let handle = words.[scan.ScanAt.[i] + 1]
                    let prevPos = renderReplayFind previous handle
                    if prevPos >= 0 then
                        at <- renderPutPacket out at VIRGL_CCMD_DESTROY_OBJECT (renderPacketObject prevWords.[prevPos]) 1 handle 0
    else
        let prevWords = previous.ReplayWords
        let mutable pos = 0
        while pos < prevWords.Length do
            let found = renderScanFind scan words prevWords.[pos + 1]
            if found < 0 || not scan.ScanKept.[found] then
                at <- renderPutPacket out at VIRGL_CCMD_DESTROY_OBJECT (renderPacketObject prevWords.[pos]) 1 prevWords.[pos + 1] 0
            pos <- pos + 1 + renderPacketLength prevWords.[pos]

    let mutable pos = 0
    let mutable next = 0
    while pos < words.Length do
        let size = 1 + renderPacketLength words.[pos]
        let mutable skip = false
        if (words.[pos] &&& 0xFF) = VIRGL_CCMD_CREATE_OBJECT then
            skip <- scan.ScanKept.[next]
            next <- next + 1
        if not skip then
            if out.Length > 0 then
                for i = 0 to size - 1 do
                    out.[at + i] <- words.[pos + i]
            at <- at + size
        pos <- pos + size

    let touched = scan.ScanTouched
    if (touched &&& RENDER_STATE_FRAMEBUFFER) <> 0 then
        at <- renderPutPacket out at VIRGL_CCMD_SET_FRAMEBUFFER_STATE 0 2 0 0
    if (touched &&& RENDER_STATE_VERTICES) <> 0 then
        at <- renderPutPacket out at VIRGL_CCMD_SET_VERTEX_BUFFERS 0 0 0 0
    if (touched &&& RENDER_STATE_INDICES) <> 0 then
        at <- renderPutPacket out at VIRGL_CCMD_SET_INDEX_BUFFER 0 1 0 0
    for stage = 0 to 1 do
        for slot = 0 to RENDER_REPLAY_SLOTS - 1 do
            if ((scan.ScanUniforms.[stage] >>> slot) &&& 1) <> 0 then
                at <- renderPutPacket out at VIRGL_CCMD_SET_UNIFORM_BUFFER 0 5 stage slot
        if scan.ScanViews.[stage] > 0 then
            at <- renderPutPacket out at VIRGL_CCMD_SET_SAMPLER_VIEWS 0 (2 + scan.ScanViews.[stage]) stage 0
        if scan.ScanSamplers.[stage] > 0 then
            at <- renderPutPacket out at VIRGL_CCMD_BIND_SAMPLER_STATES 0 (2 + scan.ScanSamplers.[stage]) stage 0
        if (touched &&& (RENDER_STATE_SHADER <<< stage)) <> 0 then
            at <- renderPutPacket out at VIRGL_CCMD_BIND_SHADER 0 2 0 stage
    for objType = VIRGL_OBJ_BLEND to VIRGL_OBJ_VERTEX_ELEMENTS do
        if (touched &&& (1 <<< objType)) <> 0 then
            at <- renderPutPacket out at VIRGL_CCMD_BIND_OBJECT objType 1 0 0
    if (touched &&& RENDER_STATE_BLEND_COLOR) <> 0 then
        at <- renderPutPacket out at VIRGL_CCMD_SET_BLEND_COLOR 0 4 0 0
    if (touched &&& RENDER_STATE_STENCIL_REF) <> 0 then
        at <- renderPutPacket out at VIRGL_CCMD_SET_STENCIL_REF 0 1 0 0

    for i = 0 to scan.ScanCount - 1 do
        let packet = scan.ScanAt.[i]
        let objType = renderPacketObject words.[packet]
        if renderIsResourceObject objType then
            at <- renderPutPacket out at VIRGL_CCMD_DESTROY_OBJECT objType 1 words.[packet + 1] 0
    at

// Copies of the stream's immutable CREATE_OBJECT packets, `size` words in all.
let private renderReplayRetain (scan: RenderReplayScan) (words: int[]) (size: int) =
    let kept = Array.zeroCreate<int> size
    let mutable at = 0
    for i = 0 to scan.ScanCount - 1 do
        let packet = scan.ScanAt.[i]
        if not (renderIsResourceObject (renderPacketObject words.[packet])) then
            let length = 1 + renderPacketLength words.[packet]
            for k = 0 to length - 1 do
                kept.[at + k] <- words.[packet + k]
            at <- at + length
    kept

// Union of surviving held packets and this stream's newly created immutable packets.
let private renderReplayMerge (scan: RenderReplayScan) (previous: int[]) (words: int[]) (size: int) =
    let merged = Array.zeroCreate<int> size
    let mutable at = 0
    let mutable pos = 0
    while pos < previous.Length do
        let length = 1 + renderPacketLength previous.[pos]
        let found = renderScanFind scan words previous.[pos + 1]
        if found < 0 || scan.ScanKept.[found] then
            for k = 0 to length - 1 do
                merged.[at + k] <- previous.[pos + k]
            at <- at + length
        pos <- pos + length
    for i = 0 to scan.ScanCount - 1 do
        if not scan.ScanKept.[i] then
            let packet = scan.ScanAt.[i]
            if not (renderIsResourceObject (renderPacketObject words.[packet])) then
                let length = 1 + renderPacketLength words.[packet]
                for k = 0 to length - 1 do
                    merged.[at + k] <- words.[packet + k]
                at <- at + length
    merged

// Returns struct (status, words to submit, new replay). Commit the new replay only
// after the submission's last fence has completed; if any part fails, the context's
// state is unknown and it must be destroyed. The output may exceed one SUBMIT_3D, up to
// RENDER_REPLAY_MAX_WORDS: submit it in order, as renderNextSlice divides it. After any
// error the stream must not be submitted. The output is one NOP if the stream only creates
// objects that are already there: a submission needs a word to be fenced. `rewritten`
// is not changed, and the replay never refers to it, but it is itself the output if it
// holds only copies.
let renderPrepareReplay (previous: RenderReplay) (rewritten: int[]) : struct (int * int[] * RenderReplay) =
    if rewritten.Length < 1 || rewritten.Length > RENDER_MAX_STREAM_BYTES / 4 then
        struct (RENDER_ERR_BAD_STREAM, [||], previous)
    // Copies use no objects or bindings: nothing to add, replace or undo.
    elif renderIsCopyStream rewritten then struct (RENDER_OK, rewritten, previous)
    else
        let scan : RenderReplayScan =
            { ScanIndex = Array.zeroCreate<int> RENDER_REPLAY_INDEX
              ScanAt = Array.zeroCreate<int> RENDER_MAX_OBJECTS_PER_SUBMIT
              ScanInfo = Array.zeroCreate<int> RENDER_MAX_OBJECTS_PER_SUBMIT
              ScanKept = Array.zeroCreate<bool> RENDER_MAX_OBJECTS_PER_SUBMIT
              ScanViews = Array.zeroCreate<int> 2
              ScanSamplers = Array.zeroCreate<int> 2
              ScanUniforms = Array.zeroCreate<int> 2
              ScanCount = 0
              ScanTouched = 0
              ScanReady = 0
              ScanLayoutBuffers = 0
              ScanVertexBuffers = 0 }
        let mutable rc = RENDER_OK
        let mutable pos = 0
        while pos < rewritten.Length && rc = RENDER_OK do
            let len = renderPacketLength rewritten.[pos]
            if len > rewritten.Length - pos - 1 then rc <- RENDER_ERR_BAD_STREAM
            else rc <- renderScanPacket scan rewritten (pos + 1)
            pos <- pos + 1 + len
        if rc <> RENDER_OK then struct (rc, [||], previous)
        else
            // Match each object created by this stream against the persistent context cache in O(1).
            let old = previous.ReplayWords
            let mutable replacedCount = 0
            let mutable replacedWords = 0
            let mutable newImmCount = 0
            let mutable newImmWords = 0
            let mutable immCount = 0
            let mutable immWords = 0
            for i = 0 to scan.ScanCount - 1 do
                let at = scan.ScanAt.[i]
                let header = rewritten.[at]
                let length = 1 + renderPacketLength header
                let isRes = renderIsResourceObject (renderPacketObject header)
                let handle = rewritten.[at + 1]
                if not isRes then
                    immCount <- immCount + 1
                    immWords <- immWords + length
                let prevPos = renderReplayFind previous handle
                if prevPos >= 0 then
                    if not isRes && renderSamePacket old prevPos rewritten at then
                        scan.ScanKept.[i] <- true
                    else
                        replacedCount <- replacedCount + 1
                        replacedWords <- replacedWords + 1 + renderPacketLength old.[prevPos]
                        if not isRes then
                            newImmCount <- newImmCount + 1
                            newImmWords <- newImmWords + length
                elif not isRes then
                    newImmCount <- newImmCount + 1
                    newImmWords <- newImmWords + length

            // Retain the union of immutable VirGL objects across submissions within bounded
            // cache capacity so shaders and pipeline state stay compiled across multi-batch frames.
            let mergedCount = previous.ReplayCount - replacedCount + newImmCount
            let mergedWords = old.Length - replacedWords + newImmWords
            let keepOthers =
                mergedCount <= RENDER_REPLAY_MAX_CACHED &&
                mergedWords <= RENDER_REPLAY_MAX_CACHED_WORDS

            let size = renderReplayEmit scan previous keepOthers replacedCount rewritten [||]
            // The bound covers every case; this only guards against an error in it.
            if size > RENDER_REPLAY_MAX_WORDS then struct (RENDER_ERR_BAD_BOUNDS, [||], previous)
            else
                // Zeroed, so an otherwise empty output is a single NOP.
                let out = Array.zeroCreate<int> (if size = 0 then 1 else size)
                renderReplayEmit scan previous keepOthers replacedCount rewritten out |> ignore
                let replay =
                    if keepOthers && replacedCount = 0 && newImmCount = 0 then previous
                    elif keepOthers then renderReplayBuild (renderReplayMerge scan old rewritten mergedWords) mergedCount
                    else renderReplayBuild (renderReplayRetain scan rewritten immWords) immCount
                struct (RENDER_OK, out, replay)

// ============================================================================
// Desktop image blit encoder, shared by the VirtIO GPU driver and host tests.
// ============================================================================

let RENDER_IMAGE_BLIT_WORDS = 22 // command header + VIRGL_CMD_BLIT_SIZE

// Encode one blit in place at words.[q]. The caller validates everything:
// IDs are device resource IDs, formats are VirGL wire formats, coordinates
// are top-left, and RENDER_IMAGE_BLIT_WORDS words are available. Every word
// is written, so the buffer need not be zeroed. Allocates nothing.
let renderEncodeImageBlit (words: int[]) (q: int) (srcId: int) (srcFmt: int) (dstId: int) (dstFmt: int)
                          (sx: int) (sy: int) (dx: int) (dy: int) (width: int) (height: int) : unit =
    words.[q] <- VIRGL_CCMD_BLIT ||| ((RENDER_IMAGE_BLIT_WORDS - 1) <<< 16)
    // Nearest, unblended, RGB mask. An RGBA mask lets virglrenderer
    // use glCopyImageSubData for equal formats, which ignores that
    // the 2D desktop is Y_0_TOP and the image is not. Its framebuffer
    // blit converts both origins, so these are top-left coordinates.
    // Both formats must be the resources' own, and BGRA8 or RGBA8: mixing
    // in an X8 format selects a shader fallback that ignores Y_0_TOP and
    // draws the image mirrored at the wrong rows.
    words.[q + 1] <- 7
    // Disabled scissor.
    words.[q + 2] <- 0
    words.[q + 3] <- 0
    // Destination: resource, level, format, box x/y/z, box w/h/d.
    words.[q + 4] <- dstId
    words.[q + 5] <- 0
    words.[q + 6] <- dstFmt
    words.[q + 7] <- dx
    words.[q + 8] <- dy
    words.[q + 9] <- 0
    words.[q + 10] <- width
    words.[q + 11] <- height
    words.[q + 12] <- 1
    // Source, in the same layout.
    words.[q + 13] <- srcId
    words.[q + 14] <- 0
    words.[q + 15] <- srcFmt
    words.[q + 16] <- sx
    words.[q + 17] <- sy
    words.[q + 18] <- 0
    words.[q + 19] <- width
    words.[q + 20] <- height
    words.[q + 21] <- 1

// Allocating form of renderEncodeImageBlit for host tests and scripts.
let renderImageBlit (srcId: int) (srcFmt: int) (dstId: int) (dstFmt: int)
                    (sx: int) (sy: int) (dx: int) (dy: int) (width: int) (height: int) : int[] =
    let words = Array.zeroCreate<int> RENDER_IMAGE_BLIT_WORDS
    renderEncodeImageBlit words 0 srcId srcFmt dstId dstFmt sx sy dx dy width height
    words

// ============================================================================
// Track 2: Real-hardware GPU capability seam (per-client PPGTT/VMID BOs,
// raw Intel Gen12 batch & AMD GCN3 PM4 validation, zero-copy present plan).
//
// ZERO shader compiler lives here or in the OS GPU driver. Clients allocate
// BOs in their own isolated PPGTT/VMID address space and submit raw pre-compiled
// command streams (compatible with rbt-gpu IntelGen12Device / AmdGcn3Device).
// ============================================================================

let GPU_HW_NONE = 0
let GPU_HW_VIRTIO = 1
let GPU_HW_INTEL_GEN12 = 2
let GPU_HW_AMD_GCN3 = 3

let GPU_HW_CAP_BO_ALLOC = 1
let GPU_HW_CAP_INTEL_BATCH = 2
let GPU_HW_CAP_AMD_PM4 = 4
let GPU_HW_CAP_ZERO_COPY_PRESENT = 8
let GPU_HW_CAP_COMPUTE_ISA = 16

let HW_BO_SLOTS_PER_CLIENT = 32
let HW_MAX_CLIENTS = 64
let HW_MAX_GENERATION = 0x00FFFFFF
let HW_PAGE_BYTES = 4096L
let HW_VA_GUARD_BYTES = 0x10000L
let HW_MIN_VA_BASE = 0x0000000100000000L
let HW_MAX_VA_LIMIT = 0x0000FFFFFFFF0000L
let HW_MAX_BO_BYTES = 64L * 1024L * 1024L
let HW_MAX_CLIENT_BO_BYTES = 256L * 1024L * 1024L
let HW_MAX_BATCH_BYTES = 65536
let HW_MAX_BATCH_BOS = 16
let HW_MAX_ISA_BYTES = 262144

// BO allocation flags.
let HW_BO_FLAG_CPU_ACCESS = 1
let HW_BO_FLAG_SCANOUT = 2
let HW_BO_FLAG_EXEC = 4
let HW_BO_FLAG_LOCAL = 8
let HW_BO_FLAGS_MASK = 0x0F

// Raw command stream kinds.
let HW_STREAM_INTEL_BATCH = 1
let HW_STREAM_AMD_PM4 = 2

// Hardware seam error codes (negative on rejection; zero-side-effect guarantee).
let HW_OK = RENDER_OK
let HW_ERR_RETIRED = RENDER_ERR_RETIRED
let HW_ERR_BAD_CLIENT = RENDER_ERR_BAD_CLIENT
let HW_ERR_BAD_HANDLE = RENDER_ERR_BAD_HANDLE
let HW_ERR_BAD_BOUNDS = RENDER_ERR_BAD_BOUNDS
let HW_ERR_BAD_ARG = RENDER_ERR_BAD_ARG
let HW_ERR_TABLE_FULL = RENDER_ERR_TABLE_FULL
let HW_ERR_FENCE_BUSY = RENDER_ERR_FENCE_BUSY
let HW_ERR_BAD_FENCE = RENDER_ERR_BAD_FENCE
let HW_ERR_BAD_STREAM = RENDER_ERR_BAD_STREAM
let HW_ERR_BAD_OPCODE = RENDER_ERR_BAD_OPCODE
let HW_ERR_GEN_EXHAUSTED = RENDER_ERR_GEN_EXHAUSTED
let HW_ERR_UNSUPPORTED = -16
let HW_ERR_OWNERSHIP = -17
let HW_ERR_BAD_ALIGNMENT = -18
let HW_ERR_QUOTA = -19

// Zero-copy present backend markers.
let HW_ZC_NONE = 0
let HW_ZC_VIRTIO_VIRGL = 1
let HW_ZC_INTEL_SCANOUT = 2
let HW_ZC_AMD_DCN = 3

[<Struct>]
type HwBoAllocReq = {
    SizeBytes: int64
    Alignment: int64
    Flags: int
}

[<Struct>]
type HwBoInfo = {
    Handle: int
    VmId: int
    BackingBoId: int
    GpuVaBase: int64
    SizeBytes: int64
    Flags: int
}

[<Struct>]
type HwBatchSubmitReq = {
    BatchBo: int
    BatchOffset: int64
    BatchBytes: int
    StreamKind: int
    BoundBos: int[]
    BoundCount: int
}

[<Struct>]
type HwBatchSubmitResult = {
    Status: int
    VmId: int
    BatchBackingId: int
    BatchGpuVa: int64
    BatchBytes: int
    FenceCookie: int64
}

[<Struct>]
type HwZeroCopyPresentReq = {
    BoHandle: int
    ResourceId: int
    Width: int
    Height: int
    Stride: int
    Format: int
    BackendKind: int
    HasShmFallback: bool
}

[<Struct>]
type HwZeroCopyPresentPlan = {
    Status: int
    UseZeroCopy: bool
    UsedReadback: bool
    FallbackBgra32: bool
    ResourceId: int
    BackingBoId: int
    GpuVaBase: int64
    Width: int
    Height: int
    Stride: int
}

type HwBoSlot = {
    mutable Live: bool
    mutable Generation: int
    mutable BackingBoId: int
    mutable VmId: int
    mutable GpuVaBase: int64
    mutable SizeBytes: int64
    mutable MappedPages: int
    mutable Flags: int
    mutable FenceBusy: bool
    mutable ActiveFence: int64
}

type HwClientVm = {
    mutable Retired: bool
    VmId: int
    mutable NextVa: int64
    mutable UsedBytes: int64
    Slots: HwBoSlot[]
}

type HwCapTable = {
    BackendKind: int
    Caps: int
    Clients: HwClientVm[]
    mutable NextBackingId: int
    mutable NextFence: int64
    mutable LiveBos: int
    mutable TotalBytes: int64
    mutable Submissions: int
}

let private hwEmptyBoSlot () =
    { Live = false
      Generation = 0
      BackingBoId = 0
      VmId = 0
      GpuVaBase = 0L
      SizeBytes = 0L
      MappedPages = 0
      Flags = 0
      FenceBusy = false
      ActiveFence = 0L }

let hwCapTableCreate (clientCount: int) (backendKind: int) (caps: int) =
    let count =
        if clientCount < 1 then 1
        elif clientCount > HW_MAX_CLIENTS then HW_MAX_CLIENTS
        else clientCount
    let clients =
        Array.init count (fun ci ->
            { Retired = false
              VmId = ci + 1
              NextVa = HW_MIN_VA_BASE
              UsedBytes = 0L
              Slots = Array.init HW_BO_SLOTS_PER_CLIENT (fun _ -> hwEmptyBoSlot ()) })
    { BackendKind = backendKind
      Caps = caps
      Clients = clients
      NextBackingId = 1
      NextFence = 0L
      LiveBos = 0
      TotalBytes = 0L
      Submissions = 0 }

let hwDefaultCapsForBackend (backendKind: int) =
    if backendKind = GPU_HW_INTEL_GEN12 then
        GPU_HW_CAP_BO_ALLOC ||| GPU_HW_CAP_INTEL_BATCH ||| GPU_HW_CAP_ZERO_COPY_PRESENT ||| GPU_HW_CAP_COMPUTE_ISA
    elif backendKind = GPU_HW_AMD_GCN3 then
        GPU_HW_CAP_BO_ALLOC ||| GPU_HW_CAP_AMD_PM4 ||| GPU_HW_CAP_ZERO_COPY_PRESENT ||| GPU_HW_CAP_COMPUTE_ISA
    elif backendKind = GPU_HW_VIRTIO then
        GPU_HW_CAP_BO_ALLOC ||| GPU_HW_CAP_ZERO_COPY_PRESENT
    else 0

let private hwBoHandleOf (slotIdx: int) (gen: int) =
    ((gen - 1) <<< 5) ||| slotIdx

let private hwIsPow2 (v: int64) =
    v > 0L && (v &&& (v - 1L)) = 0L

let private hwAlignUp64 (v: int64) (a: int64) =
    let mask = a - 1L
    if v > 0x7FFFFFFFFFFFFFFFL - mask then -1L
    else (v + mask) &&& ~~~mask

let private hwClientValid (table: HwCapTable) (client: int) =
    client >= 0 && client < table.Clients.Length

let private hwResolveBoIdx (table: HwCapTable) (client: int) (handle: int) =
    if not (hwClientValid table client) then struct (HW_ERR_BAD_CLIENT, -1)
    else
        let vm = table.Clients.[client]
        if vm.Retired then struct (HW_ERR_RETIRED, -1)
        elif handle < 0 then struct (HW_ERR_BAD_HANDLE, -1)
        else
            let idx = handle &&& (HW_BO_SLOTS_PER_CLIENT - 1)
            let slot = vm.Slots.[idx]
            if slot.Live && slot.Generation > 0 && hwBoHandleOf idx slot.Generation = handle && slot.VmId = vm.VmId then
                struct (HW_OK, idx)
            else
                struct (HW_ERR_OWNERSHIP, -1)

let private hwNextFence (table: HwCapTable) =
    let next = if table.NextFence >= 0x7FFFFFFFL then 1L else table.NextFence + 1L
    table.NextFence <- next
    next

let private hwNextBackingId (table: HwCapTable) =
    let id = table.NextBackingId
    table.NextBackingId <- if id >= 0x7FFFFFFE then 0x7FFFFFFF else id + 1
    id

let hwValidateBoRange (slot: HwBoSlot) (offset: int64) (length: int64) (alignReq: int64) =
    if offset < 0L || length <= 0L then HW_ERR_BAD_BOUNDS
    elif alignReq > 0L && (offset % alignReq) <> 0L then HW_ERR_BAD_ALIGNMENT
    elif offset > slot.SizeBytes || length > slot.SizeBytes - offset then HW_ERR_BAD_BOUNDS
    else HW_OK

let hwAllocBo (table: HwCapTable) (client: int) (req: HwBoAllocReq) =
    let empty = { Handle = -1; VmId = 0; BackingBoId = 0; GpuVaBase = 0L; SizeBytes = 0L; Flags = 0 }
    if (table.Caps &&& GPU_HW_CAP_BO_ALLOC) = 0 then struct (HW_ERR_UNSUPPORTED, empty)
    elif not (hwClientValid table client) then struct (HW_ERR_BAD_CLIENT, empty)
    else
        let vm = table.Clients.[client]
        if vm.Retired then struct (HW_ERR_RETIRED, empty)
        elif req.SizeBytes <= 0L || req.SizeBytes > HW_MAX_BO_BYTES then struct (HW_ERR_BAD_BOUNDS, empty)
        elif (req.Flags &&& ~~~HW_BO_FLAGS_MASK) <> 0 then struct (HW_ERR_BAD_ARG, empty)
        else
            let rawAlign = if req.Alignment = 0L then HW_PAGE_BYTES else req.Alignment
            if not (hwIsPow2 rawAlign) || rawAlign < HW_PAGE_BYTES || rawAlign > HW_MAX_BO_BYTES then
                struct (HW_ERR_BAD_ALIGNMENT, empty)
            else
                let alignedSize = hwAlignUp64 req.SizeBytes HW_PAGE_BYTES
                if alignedSize <= 0L || alignedSize > HW_MAX_BO_BYTES then
                    struct (HW_ERR_BAD_BOUNDS, empty)
                elif vm.UsedBytes + alignedSize > HW_MAX_CLIENT_BO_BYTES then
                    struct (HW_ERR_QUOTA, empty)
                elif table.NextBackingId >= 0x7FFFFFFF then
                    struct (HW_ERR_GEN_EXHAUSTED, empty)
                else
                    let vaBase = hwAlignUp64 vm.NextVa rawAlign
                    if vaBase < HW_MIN_VA_BASE || vaBase > HW_MAX_VA_LIMIT - alignedSize - HW_VA_GUARD_BYTES then
                        struct (HW_ERR_QUOTA, empty)
                    else
                        let mutable freeIdx = -1
                        let mutable exhausted = 0
                        let mutable i = 0
                        while i < HW_BO_SLOTS_PER_CLIENT do
                            let slot = vm.Slots.[i]
                            if not slot.Live then
                                if slot.Generation >= HW_MAX_GENERATION then exhausted <- exhausted + 1
                                elif freeIdx < 0 then freeIdx <- i
                            i <- i + 1
                        if freeIdx < 0 then
                            let err = if exhausted = HW_BO_SLOTS_PER_CLIENT then HW_ERR_GEN_EXHAUSTED else HW_ERR_TABLE_FULL
                            struct (err, empty)
                        else
                            let slot = vm.Slots.[freeIdx]
                            let gen = slot.Generation + 1
                            let backing = hwNextBackingId table
                            let pages = int (alignedSize / HW_PAGE_BYTES)
                            slot.Live <- true
                            slot.Generation <- gen
                            slot.BackingBoId <- backing
                            slot.VmId <- vm.VmId
                            slot.GpuVaBase <- vaBase
                            slot.SizeBytes <- alignedSize
                            slot.MappedPages <- pages
                            slot.Flags <- req.Flags
                            slot.FenceBusy <- false
                            slot.ActiveFence <- 0L
                            vm.NextVa <- vaBase + alignedSize + HW_VA_GUARD_BYTES
                            vm.UsedBytes <- vm.UsedBytes + alignedSize
                            table.LiveBos <- table.LiveBos + 1
                            table.TotalBytes <- table.TotalBytes + alignedSize
                            let h = hwBoHandleOf freeIdx gen
                            struct (HW_OK,
                                    { Handle = h
                                      VmId = vm.VmId
                                      BackingBoId = backing
                                      GpuVaBase = vaBase
                                      SizeBytes = alignedSize
                                      Flags = req.Flags })

let hwLookupBo (table: HwCapTable) (client: int) (handle: int) =
    let empty = { Handle = -1; VmId = 0; BackingBoId = 0; GpuVaBase = 0L; SizeBytes = 0L; Flags = 0 }
    let struct (rc, idx) = hwResolveBoIdx table client handle
    if rc <> HW_OK then struct (rc, empty)
    else
        let slot = table.Clients.[client].Slots.[idx]
        struct (HW_OK,
                { Handle = handle
                  VmId = slot.VmId
                  BackingBoId = slot.BackingBoId
                  GpuVaBase = slot.GpuVaBase
                  SizeBytes = slot.SizeBytes
                  Flags = slot.Flags })

let hwFreeBo (table: HwCapTable) (client: int) (handle: int) =
    let struct (rc, idx) = hwResolveBoIdx table client handle
    if rc <> HW_OK then rc
    else
        let vm = table.Clients.[client]
        let slot = vm.Slots.[idx]
        if slot.FenceBusy then HW_ERR_FENCE_BUSY
        else
            let nextGen = if slot.Generation < HW_MAX_GENERATION then slot.Generation + 1 else slot.Generation
            vm.UsedBytes <- vm.UsedBytes - slot.SizeBytes
            table.TotalBytes <- table.TotalBytes - slot.SizeBytes
            table.LiveBos <- table.LiveBos - 1
            slot.Live <- false
            slot.Generation <- nextGen
            slot.BackingBoId <- 0
            slot.VmId <- 0
            slot.GpuVaBase <- 0L
            slot.SizeBytes <- 0L
            slot.MappedPages <- 0
            slot.Flags <- 0
            slot.FenceBusy <- false
            slot.ActiveFence <- 0L
            HW_OK

let hwReleaseFence (table: HwCapTable) (client: int) (handle: int) (fence: int64) =
    let struct (rc, idx) = hwResolveBoIdx table client handle
    if rc <> HW_OK then rc
    else
        let slot = table.Clients.[client].Slots.[idx]
        if not slot.FenceBusy || fence <= 0L || slot.ActiveFence <> fence then HW_ERR_BAD_FENCE
        else
            slot.FenceBusy <- false
            slot.ActiveFence <- 0L
            HW_OK

let hwRetireClient (table: HwCapTable) (client: int) =
    if not (hwClientValid table client) then HW_ERR_BAD_CLIENT
    else
        let vm = table.Clients.[client]
        vm.Retired <- true
        let mutable freed = 0
        for i = 0 to HW_BO_SLOTS_PER_CLIENT - 1 do
            let slot = vm.Slots.[i]
            if slot.Live then
                let nextGen = if slot.Generation < HW_MAX_GENERATION then slot.Generation + 1 else slot.Generation
                vm.UsedBytes <- vm.UsedBytes - slot.SizeBytes
                table.TotalBytes <- table.TotalBytes - slot.SizeBytes
                table.LiveBos <- table.LiveBos - 1
                slot.Live <- false
                slot.Generation <- nextGen
                slot.BackingBoId <- 0
                slot.VmId <- 0
                slot.GpuVaBase <- 0L
                slot.SizeBytes <- 0L
                slot.MappedPages <- 0
                slot.Flags <- 0
                slot.FenceBusy <- false
                slot.ActiveFence <- 0L
                freed <- freed + 1
        freed

// Pure Intel Gen12 raw batch validator (NO shader compiler, fail-closed).
// Validates packet framing, allowlisted MI/BLT/GPGPU opcodes, rejects raw
// MMIO writes (MI_LOAD_REGISTER_IMM) and unvalidated chaining (MI_BB_START),
// and requires an explicit MI_BATCH_BUFFER_END terminator.
let hwValidateIntelBatch (words: int[]) (byteLen: int) =
    if byteLen < 4 || byteLen > HW_MAX_BATCH_BYTES || (byteLen &&& 3) <> 0 then HW_ERR_BAD_BOUNDS
    elif words.Length < byteLen / 4 then HW_ERR_BAD_BOUNDS
    else
        let nWords = byteLen / 4
        let mutable pos = 0
        let mutable sawEnd = false
        let mutable rc = HW_OK
        while pos < nWords && rc = HW_OK do
            let hdr = words.[pos]
            if sawEnd then
                // Only MI_NOOP (0) padding is allowed after MI_BATCH_BUFFER_END.
                if hdr <> 0 then rc <- HW_ERR_BAD_STREAM
                else pos <- pos + 1
            else
                let cmdType = (hdr >>> 29) &&& 7
                if cmdType = 0 then
                    let op = (hdr >>> 23) &&& 0x3F
                    if op = 0x00 || op = 0x02 || op = 0x05 then
                        // MI_NOOP, MI_USER_INTERRUPT, MI_ARB_CHECK
                        pos <- pos + 1
                    elif op = 0x0A then
                        // MI_BATCH_BUFFER_END
                        sawEnd <- true
                        pos <- pos + 1
                    elif op = 0x20 || op = 0x26 then
                        // MI_STORE_DWORD_IMM (0x20), MI_FLUSH_DW (0x26)
                        let len = (hdr &&& 0xFF) + 2
                        if len < 3 || pos + len > nWords then rc <- HW_ERR_BAD_STREAM
                        else pos <- pos + len
                    else
                        // Reject MI_LOAD_REGISTER_IMM (0x22), MI_BATCH_BUFFER_START (0x31), etc.
                        rc <- HW_ERR_BAD_OPCODE
                elif cmdType = 2 then
                    // 2D BLT commands: XY_FAST_COPY_BLT (0x42), XY_FAST_COLOR_BLT (0x44)
                    let op = (hdr >>> 22) &&& 0x7F
                    let len = (hdr &&& 0xFF) + 2
                    if op <> 0x42 && op <> 0x44 then rc <- HW_ERR_BAD_OPCODE
                    elif len < 4 || pos + len > nWords then rc <- HW_ERR_BAD_STREAM
                    else pos <- pos + len
                elif cmdType = 3 then
                    let sub = (hdr >>> 16) &&& 0xFFFF
                    if sub = 0x6904 then
                        // PIPELINE_SELECT (1 dword)
                        pos <- pos + 1
                    elif sub = 0x6101 || sub = 0x7000 || sub = 0x7001 || sub = 0x7002 || sub = 0x7004 || sub = 0x7105 || sub = 0x7A00 then
                        // STATE_BASE_ADDRESS, MEDIA_VFE_STATE, MEDIA_CURBE_LOAD,
                        // MEDIA_INTERFACE_DESCRIPTOR_LOAD, MEDIA_STATE_FLUSH,
                        // GPGPU_WALKER, PIPE_CONTROL
                        let len = (hdr &&& 0xFF) + 2
                        if len < 2 || pos + len > nWords then rc <- HW_ERR_BAD_STREAM
                        else pos <- pos + len
                    else
                        rc <- HW_ERR_BAD_OPCODE
                else
                    rc <- HW_ERR_BAD_OPCODE
        if rc = HW_OK && not sawEnd then HW_ERR_BAD_STREAM
        else rc

// Pure AMD GCN3 PM4 Type-3 compute packet validator (NO shader compiler, fail-closed).
// Rejects Type 0/1/2 packets (raw MMIO), validates packet lengths, and restricts
// SET_SH_REG strictly to the compute shader register window (0x0200..0x02FF).
let hwValidateAmdPm4 (words: int[]) (byteLen: int) =
    if byteLen < 4 || byteLen > HW_MAX_BATCH_BYTES || (byteLen &&& 3) <> 0 then HW_ERR_BAD_BOUNDS
    elif words.Length < byteLen / 4 then HW_ERR_BAD_BOUNDS
    else
        let nWords = byteLen / 4
        let mutable pos = 0
        let mutable rc = HW_OK
        while pos < nWords && rc = HW_OK do
            let hdr = words.[pos]
            let pktType = (hdr >>> 30) &&& 3
            if pktType <> 3 then
                rc <- HW_ERR_BAD_OPCODE
            else
                let count = (hdr >>> 16) &&& 0x3FFF
                let bodyWords = count + 1
                if pos + 1 + bodyWords > nWords then
                    rc <- HW_ERR_BAD_STREAM
                else
                    let op = (hdr >>> 8) &&& 0xFF
                    if op = 0x10 || op = 0x28 || op = 0x46 || op = 0x47 || op = 0x49 || op = 0x58 then
                        // NOP, CONTEXT_CONTROL, EVENT_WRITE, EVENT_WRITE_EOP, RELEASE_MEM, ACQUIRE_MEM
                        pos <- pos + 1 + bodyWords
                    elif op = 0x15 then
                        // DISPATCH_DIRECT (dimX, dimY, dimZ, initiator)
                        if bodyWords < 4 then rc <- HW_ERR_BAD_STREAM
                        else pos <- pos + 1 + bodyWords
                    elif op = 0x16 then
                        // DISPATCH_INDIRECT (dataOffset, initiator)
                        if bodyWords < 2 then rc <- HW_ERR_BAD_STREAM
                        else pos <- pos + 1 + bodyWords
                    elif op = 0x76 then
                        // SET_SH_REG: restrict strictly to compute SH register window [0x0200, 0x0300)
                        if bodyWords < 2 then rc <- HW_ERR_BAD_STREAM
                        else
                            let regOff = words.[pos + 1] &&& 0xFFFF
                            let regCount = bodyWords - 1
                            if regOff < 0x0200 || regOff + regCount > 0x0300 then
                                rc <- HW_ERR_BAD_BOUNDS
                            else
                                pos <- pos + 1 + bodyWords
                    else
                        rc <- HW_ERR_BAD_OPCODE
        rc

let hwValidateStream (streamKind: int) (words: int[]) (byteLen: int) =
    if streamKind = HW_STREAM_INTEL_BATCH then hwValidateIntelBatch words byteLen
    elif streamKind = HW_STREAM_AMD_PM4 then hwValidateAmdPm4 words byteLen
    else HW_ERR_BAD_ARG

let hwSubmitBatch (table: HwCapTable) (client: int) (req: HwBatchSubmitReq) (words: int[]) =
    let failRc code =
        { Status = code; VmId = 0; BatchBackingId = 0; BatchGpuVa = 0L; BatchBytes = 0; FenceCookie = 0L }
    if req.StreamKind = HW_STREAM_INTEL_BATCH && (table.Caps &&& GPU_HW_CAP_INTEL_BATCH) = 0 then
        failRc HW_ERR_UNSUPPORTED
    elif req.StreamKind = HW_STREAM_AMD_PM4 && (table.Caps &&& GPU_HW_CAP_AMD_PM4) = 0 then
        failRc HW_ERR_UNSUPPORTED
    elif req.StreamKind <> HW_STREAM_INTEL_BATCH && req.StreamKind <> HW_STREAM_AMD_PM4 then
        failRc HW_ERR_BAD_ARG
    elif req.BoundCount < 0 || req.BoundCount > HW_MAX_BATCH_BOS || req.BoundCount > req.BoundBos.Length then
        failRc HW_ERR_BAD_ARG
    else
        let struct (brc, bidx) = hwResolveBoIdx table client req.BatchBo
        if brc <> HW_OK then failRc brc
        else
            let vm = table.Clients.[client]
            let batchSlot = vm.Slots.[bidx]
            if batchSlot.FenceBusy then failRc HW_ERR_FENCE_BUSY
            elif (batchSlot.Flags &&& HW_BO_FLAG_EXEC) = 0 then failRc HW_ERR_OWNERSHIP
            else
                let rngRc = hwValidateBoRange batchSlot req.BatchOffset (int64 req.BatchBytes) 4L
                if rngRc <> HW_OK then failRc rngRc
                else
                    // Validate every bound BO belongs strictly to this client's PPGTT/VMID.
                    let mutable i = 0
                    let mutable boundRc = HW_OK
                    while i < req.BoundCount && boundRc = HW_OK do
                        let struct (rc, _) = hwResolveBoIdx table client req.BoundBos.[i]
                        if rc <> HW_OK then boundRc <- rc
                        i <- i + 1
                    if boundRc <> HW_OK then failRc boundRc
                    else
                        let srcRc = hwValidateStream req.StreamKind words req.BatchBytes
                        if srcRc <> HW_OK then failRc srcRc
                        else
                            let fence = hwNextFence table
                            batchSlot.FenceBusy <- true
                            batchSlot.ActiveFence <- fence
                            table.Submissions <- table.Submissions + 1
                            { Status = HW_OK
                              VmId = vm.VmId
                              BatchBackingId = batchSlot.BackingBoId
                              BatchGpuVa = batchSlot.GpuVaBase + req.BatchOffset
                              BatchBytes = req.BatchBytes
                              FenceCookie = fence }

// Plan a zero-copy GPU BO/texture presentation into the compositor without CPU
// TRANSFER_FROM_HOST_3D readback when the backend supports direct scanout.
// Falls back cleanly to BGRA32 present when unsupported or no scanout BO exists.
let hwPlanZeroCopyPresent (table: HwCapTable) (client: int) (req: HwZeroCopyPresentReq) =
    let deny code =
        { Status = code; UseZeroCopy = false; UsedReadback = false; FallbackBgra32 = false
          ResourceId = 0; BackingBoId = 0; GpuVaBase = 0L; Width = 0; Height = 0; Stride = 0 }
    if req.Width < 1 || req.Width > RENDER_MAX_WIDTH || req.Height < 1 || req.Height > RENDER_MAX_HEIGHT then
        deny HW_ERR_BAD_BOUNDS
    elif req.Format <> RENDER_FMT_BGRA8_UNORM && req.Format <> RENDER_FMT_RGBA8_UNORM then
        deny RENDER_ERR_BAD_FORMAT
    elif req.Stride < req.Width * 4 || (req.Stride &&& 3) <> 0 then
        deny HW_ERR_BAD_ALIGNMENT
    else
        let neededBytes = int64 req.Stride * int64 req.Height
        if neededBytes <= 0L || neededBytes > int64 RENDER_MAX_BYTES then
            deny HW_ERR_BAD_BOUNDS
        else
            let zcSupported =
                (table.Caps &&& GPU_HW_CAP_ZERO_COPY_PRESENT) <> 0 &&
                req.BackendKind <> HW_ZC_NONE &&
                req.ResourceId > 0
            if req.BoHandle >= 0 then
                let struct (rc, idx) = hwResolveBoIdx table client req.BoHandle
                if rc <> HW_OK then deny rc
                else
                    let slot = table.Clients.[client].Slots.[idx]
                    if (slot.Flags &&& HW_BO_FLAG_SCANOUT) = 0 then deny HW_ERR_OWNERSHIP
                    elif slot.SizeBytes < neededBytes then deny HW_ERR_BAD_BOUNDS
                    elif zcSupported then
                        { Status = HW_OK; UseZeroCopy = true; UsedReadback = false; FallbackBgra32 = false
                          ResourceId = req.ResourceId; BackingBoId = slot.BackingBoId; GpuVaBase = slot.GpuVaBase
                          Width = req.Width; Height = req.Height; Stride = req.Stride }
                    elif req.HasShmFallback then
                        { Status = HW_OK; UseZeroCopy = false; UsedReadback = false; FallbackBgra32 = true
                          ResourceId = 0; BackingBoId = slot.BackingBoId; GpuVaBase = slot.GpuVaBase
                          Width = req.Width; Height = req.Height; Stride = req.Stride }
                    else deny HW_ERR_UNSUPPORTED
            elif req.HasShmFallback then
                { Status = HW_OK; UseZeroCopy = false; UsedReadback = false; FallbackBgra32 = true
                  ResourceId = 0; BackingBoId = 0; GpuVaBase = 0L
                  Width = req.Width; Height = req.Height; Stride = req.Stride }
            else deny HW_ERR_BAD_HANDLE
