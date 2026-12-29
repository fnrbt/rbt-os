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

let RENDER_SLOTS_PER_CLIENT = 16
let RENDER_MAX_CLIENTS = 64
let RENDER_MAX_GENERATION = 0x00FFFFFF

// Explicit resource target allowlist.
let RENDER_TARGET_BUFFER = 0
let RENDER_TARGET_TEX2D = 2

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
let RENDER_MAX_SUBMIT_BYTES = 65504 // 65536 - 32 byte VirtIO-GPU SUBMIT_3D header (16376 dwords)
let RENDER_MAX_USER3D_RESOURCES = 16
let RENDER_MAX_OBJECTS_PER_SUBMIT = 128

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
let RENDER_CACHE_SLOTS = 64
let RENDER_CACHE_MAX_BYTES = 256 * 1024 * 1024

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

// One persistent attachment, named by the client's own key (0 = free slot).
// Only a completed submission fills a slot, so its contents are initialized.
type RenderCacheSlot = {
    mutable CacheKey: int
    mutable CacheDevice: int
    mutable CacheFormat: int
    mutable CacheBind: int
    mutable CacheWidth: int
    mutable CacheHeight: int
    mutable CacheBytes: int
}

type RenderClientTable = {
    mutable Retired: bool
    // Empty unless renderGrantCache was called: no grant, no persistence.
    mutable Cache: RenderCacheSlot[]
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

let renderTableCreate (clientCount: int) =
    let count =
        if clientCount < 1 then 1
        elif clientCount > RENDER_MAX_CLIENTS then RENDER_MAX_CLIENTS
        else clientCount
    let clients =
        Array.init count (fun _ ->
            { Retired = false
              Cache = [||]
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
    ((generation - 1) <<< 4) ||| slotIdx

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

let renderValidateGpu1Create (req: RenderCreateReq) =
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
// Persistent Gpu/1 attachments.
//
// A descriptor with UploadBytes = 0 and UploadOffset = -key (key 1..INT_MAX)
// names a GPU-only texture that outlives its submission. Keys belong to one
// client of one table and never reach the device. Device IDs are the driver's.
// ============================================================================

// The key named by a descriptor, or 0. INT_MIN has no positive counterpart.
let renderCacheKey (r: RenderUser3dResource) =
    if r.UploadBytes = 0 && r.UploadOffset < 0 && r.UploadOffset <> 0x80000000 then -r.UploadOffset
    else 0

let renderGrantCache (table: RenderTable) (client: int) =
    if not (renderClientValid table client) then RENDER_ERR_BAD_CLIENT
    else
        let conn = table.Clients.[client]
        if conn.Retired then RENDER_ERR_RETIRED
        else
            if conn.Cache.Length = 0 then
                conn.Cache <-
                    Array.init RENDER_CACHE_SLOTS (fun _ ->
                        { CacheKey = 0
                          CacheDevice = 0
                          CacheFormat = 0
                          CacheBind = 0
                          CacheWidth = 0
                          CacheHeight = 0
                          CacheBytes = 0 })
            RENDER_OK

// Slot holding a key, or -1. Key 0 finds a free slot.
let private renderCacheFind (cache: RenderCacheSlot[]) (key: int) =
    let mutable found = -1
    let mutable i = 0
    while i < cache.Length && found < 0 do
        if cache.[i].CacheKey = key then found <- i
        i <- i + 1
    found

let renderCacheLive (table: RenderTable) (client: int) =
    let mutable live = 0
    if renderClientValid table client then
        let cache = table.Clients.[client].Cache
        for i = 0 to cache.Length - 1 do
            if cache.[i].CacheKey <> 0 then live <- live + 1
    live

let renderCacheBytes (table: RenderTable) (client: int) =
    let mutable bytes = 0L
    if renderClientValid table client then
        let cache = table.Clients.[client].Cache
        for i = 0 to cache.Length - 1 do
            if cache.[i].CacheKey <> 0 then bytes <- bytes + int64 cache.[i].CacheBytes
    bytes

// Driver-private device ID of a live key, or 0.
let renderCacheDevice (table: RenderTable) (client: int) (key: int) =
    if key <= 0 || not (renderClientValid table client) || table.Clients.[client].Retired then 0
    else
        let cache = table.Clients.[client].Cache
        let i = renderCacheFind cache key
        if i < 0 then 0 else cache.[i].CacheDevice

// A valid descriptor is also an attachment the driver can clear, and repeats
// the creating descriptor exactly if its key is live.
let private renderCacheCheck (cache: RenderCacheSlot[]) (r: RenderUser3dResource) =
    let key = renderCacheKey r
    if cache.Length = 0 || key = 0 || r.Target <> RENDER_TARGET_TEX2D then RENDER_ERR_BAD_ARG
    elif not (renderIsDepthFormat r.Format) && (r.Bind &&& RENDER_BIND_RENDER_TARGET) = 0 then RENDER_ERR_BAD_BIND
    else
        let i = renderCacheFind cache key
        if i < 0 then RENDER_OK
        else
            let slot = cache.[i]
            if slot.CacheFormat <> r.Format then RENDER_ERR_BAD_FORMAT
            elif slot.CacheBind <> r.Bind then RENDER_ERR_BAD_BIND
            elif slot.CacheWidth <> r.Width || slot.CacheHeight <> r.Height then RENDER_ERR_BAD_DIMS
            elif slot.CacheBytes <> r.ByteSize then RENDER_ERR_BAD_BOUNDS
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
    elif nRes < 1 || nRes > RENDER_MAX_USER3D_RESOURCES || sliceOff.Length < nRes then struct (RENDER_ERR_BAD_ARG, 0L)
    elif readbackIdx < -1 || readbackIdx >= nRes || outputIdx < -1 || outputIdx >= nRes ||
         (readbackIdx >= 0 && outputIdx >= 0) then struct (RENDER_ERR_BAD_ARG, 0L)
    // A retained target must have no backing: its unref would come too late.
    elif outputIdx >= 0 && resources.[outputIdx].UploadBytes <> 0 then struct (RENDER_ERR_BAD_ARG, 0L)
    elif uploadLen < 0L || uploadLen > int64 RENDER_GPU1_MAX_BACKED_BYTES then struct (RENDER_ERR_BAD_BOUNDS, 0L)
    else
        let cache = table.Clients.[client].Cache
        let mutable rc = RENDER_OK
        let mutable backed = 0L
        let mutable newSlots = 0
        let mutable newBytes = 0L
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
                if r.UploadBytes > 0 then
                    if uploadLen = 0L then rc <- RENDER_ERR_BAD_ARG
                    elif r.UploadOffset < 0 || int64 r.UploadOffset + int64 r.UploadBytes > uploadLen ||
                         r.UploadBytes > r.ByteSize then rc <- RENDER_ERR_BAD_BOUNDS
                    elif r.Target = RENDER_TARGET_BUFFER then
                        if r.UploadBytes > r.Width then rc <- RENDER_ERR_BAD_BOUNDS
                    elif int64 r.UploadBytes < int64 r.Width * int64 r.Height * 4L then rc <- RENDER_ERR_BAD_BOUNDS
                elif r.UploadOffset < 0 then
                    // GPU-only: it is neither read back nor handed out itself.
                    if i = readbackIdx || i = outputIdx then rc <- RENDER_ERR_BAD_ARG
                    else
                        rc <- renderCacheCheck cache r
                        if rc = RENDER_OK && renderCacheFind cache key < 0 then
                            newSlots <- newSlots + 1
                            newBytes <- newBytes + int64 r.ByteSize
            // Refused here, before the driver, whose transfers assume 4-byte texels.
            if rc = RENDER_OK && r.Format = RENDER_FMT_RGBA16_FLOAT &&
               (r.UploadBytes > 0 || i = readbackIdx || i = outputIdx) then
                rc <- RENDER_ERR_BAD_FORMAT
            if rc = RENDER_OK && i = readbackIdx && (r.Target <> RENDER_TARGET_TEX2D || renderIsDepthFormat r.Format) then
                rc <- RENDER_ERR_BAD_FORMAT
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
        if rc = RENDER_OK then struct (RENDER_OK, backed) else struct (rc, 0L)

// Publish a new attachment once its first submission has completed.
let renderCacheCommit (table: RenderTable) (client: int) (r: RenderUser3dResource) (deviceId: int) =
    if not (renderClientValid table client) then RENDER_ERR_BAD_CLIENT
    elif table.Clients.[client].Retired then RENDER_ERR_RETIRED
    else
        let cache = table.Clients.[client].Cache
        let key = renderCacheKey r
        let rc = renderCacheCheck cache r
        if rc <> RENDER_OK then rc
        elif deviceId <= 0 || renderCacheFind cache key >= 0 then RENDER_ERR_BAD_HANDLE
        else
            let free = renderCacheFind cache 0
            if free < 0 || renderCacheBytes table client + int64 r.ByteSize > int64 RENDER_CACHE_MAX_BYTES then
                RENDER_ERR_TABLE_FULL
            else
                let slot = cache.[free]
                slot.CacheDevice <- deviceId
                slot.CacheFormat <- r.Format
                slot.CacheBind <- r.Bind
                slot.CacheWidth <- r.Width
                slot.CacheHeight <- r.Height
                slot.CacheBytes <- r.ByteSize
                slot.CacheKey <- key
                RENDER_OK

// The key is dead before release sees its device ID.
let private renderCacheClear (slot: RenderCacheSlot) (release: int -> unit) =
    let device = slot.CacheDevice
    slot.CacheKey <- 0
    slot.CacheDevice <- 0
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
        let cache = table.Clients.[client].Cache
        let i = renderCacheFind cache key
        if i < 0 then RENDER_ERR_BAD_HANDLE
        else
            renderCacheClear cache.[i] release
            RENDER_OK

// Expire every key of a client, retired or not. The grant itself remains.
let renderCacheDrop (table: RenderTable) (client: int) (release: int -> unit) =
    let mutable dropped = 0
    if renderClientValid table client then
        let cache = table.Clients.[client].Cache
        for i = 0 to cache.Length - 1 do
            if cache.[i].CacheKey <> 0 then
                renderCacheClear cache.[i] release
                dropped <- dropped + 1
    dropped

// Zero a new target in its own submission, before any client command, then
// leave the context as it was: nothing bound and no object handle in use.
let renderInitialClear (deviceId: int) (format: int) : int[] =
    let surface = VIRGL_CCMD_CREATE_OBJECT ||| (VIRGL_OBJ_SURFACE <<< 8) ||| (5 <<< 16)
    let destroy = VIRGL_CCMD_DESTROY_OBJECT ||| (VIRGL_OBJ_SURFACE <<< 8) ||| (1 <<< 16)
    if renderIsDepthFormat format then
        // PIPE_CLEAR_DEPTH = 1, PIPE_CLEAR_STENCIL = 2.
        let buffers = if format = RENDER_FMT_DEPTH24_STENCIL8 then 3 else 1
        [| surface
           1; deviceId; renderVirglFormat format; 0; 0
           VIRGL_CCMD_SET_FRAMEBUFFER_STATE ||| (2 <<< 16)
           0; 1
           VIRGL_CCMD_CLEAR ||| (8 <<< 16)
           buffers; 0; 0; 0; 0; 0; 0; 0 // depth 0.0, stencil 0
           VIRGL_CCMD_SET_FRAMEBUFFER_STATE ||| (2 <<< 16)
           0; 0
           destroy
           1 |]
    else
        [| surface
           1; deviceId; renderVirglFormat format; 0; 0
           VIRGL_CCMD_SET_FRAMEBUFFER_STATE ||| (3 <<< 16)
           1; 0; 1
           VIRGL_CCMD_CLEAR ||| (8 <<< 16)
           4; 0; 0; 0; 0; 0; 0; 0 // color attachment 0, transparent black
           VIRGL_CCMD_SET_FRAMEBUFFER_STATE ||| (2 <<< 16)
           0; 0
           destroy
           1 |]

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
        // Never let a new connection inherit its predecessor's textures.
        elif renderCacheLive table client > 0 then RENDER_ERR_BAD_ARG
        else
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

let renderValidateAndRewriteStream (words: int[]) (resources: RenderUser3dResource[]) (deviceResIds: int[]) (outWords: int[]) =
    if words.Length < 1 || words.Length * 4 > RENDER_MAX_SUBMIT_BYTES then RENDER_ERR_BAD_BOUNDS
    elif outWords.Length < words.Length || resources.Length <> deviceResIds.Length then RENDER_ERR_BAD_ARG
    else
        let objHandles = Array.zeroCreate<int> RENDER_MAX_OBJECTS_PER_SUBMIT
        let objTypes = Array.zeroCreate<int> RENDER_MAX_OBJECTS_PER_SUBMIT
        let total = words.Length
        let mutable pos = 0
        let mutable rc = RENDER_OK
        while pos < total && rc = RENDER_OK do
            let cmd0 = words.[pos]
            let ccmd = cmd0 &&& 0xFF
            let objType = (cmd0 >>> 8) &&& 0xFF
            let len = (cmd0 >>> 16) &&& 0xFFFF
            let remaining = total - pos - 1
            if len > remaining then
                rc <- RENDER_ERR_BAD_STREAM
            else
                outWords.[pos] <- cmd0
                let p = pos + 1
                for i = 0 to len - 1 do
                    outWords.[p + i] <- words.[p + i]
                if ccmd = VIRGL_CCMD_NOP then ()
                elif ccmd = VIRGL_CCMD_CREATE_OBJECT then
                    if objType < 1 || objType > VIRGL_OBJ_MAX || len < 1 then
                        rc <- RENDER_ERR_BAD_OBJECT
                    else
                        let handle = words.[p]
                        if handle = 0 || renderFindObj objHandles handle >= 0 then
                            rc <- RENDER_ERR_BAD_OBJECT
                        else
                            let freeIdx = renderFindObj objHandles 0
                            if freeIdx < 0 then
                                rc <- RENDER_ERR_TABLE_FULL
                            else
                                if objType = VIRGL_OBJ_SURFACE then
                                    if len <> 5 then rc <- RENDER_ERR_BAD_STREAM
                                    else
                                        let res = renderFindRes resources deviceResIds words.[p + 1]
                                        if res < 0 then rc <- RENDER_ERR_BAD_HANDLE
                                        elif not (renderValidateSurfaceFormat words.[p + 2]) then rc <- RENDER_ERR_BAD_FORMAT
                                        else
                                            rc <- renderCheckFloatView resources res words.[p + 2] RENDER_BIND_RENDER_TARGET
                                            if rc = RENDER_OK then outWords.[p + 1] <- deviceResIds.[res]
                                elif objType = VIRGL_OBJ_SAMPLER_VIEW then
                                    if len < 2 then rc <- RENDER_ERR_BAD_STREAM
                                    else
                                        let res = renderFindRes resources deviceResIds words.[p + 1]
                                        // A view too short to name its format has format 0.
                                        let viewFmt = if len >= 3 then words.[p + 2] &&& 0x00FFFFFF else 0
                                        if res < 0 then rc <- RENDER_ERR_BAD_HANDLE
                                        elif len >= 3 && not (renderValidateSamplerViewFormat viewFmt) then
                                            rc <- RENDER_ERR_BAD_FORMAT
                                        else
                                            // A sampled float texture is a render target too.
                                            rc <- renderCheckFloatView resources res viewFmt RENDER_BIND_OFFSCREEN_MASK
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
                elif ccmd = VIRGL_CCMD_BIND_OBJECT then
                    if objType < 1 || objType > VIRGL_OBJ_MAX || len <> 1 then
                        rc <- RENDER_ERR_BAD_STREAM
                    elif not (renderCheckObj objHandles objTypes words.[p] objType) then
                        rc <- RENDER_ERR_BAD_OBJECT
                elif ccmd = VIRGL_CCMD_DESTROY_OBJECT then
                    if len <> 1 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let idx = renderFindObj objHandles words.[p]
                        if idx < 0 then rc <- RENDER_ERR_BAD_OBJECT
                        else
                            objHandles.[idx] <- 0
                            objTypes.[idx] <- 0
                elif ccmd = VIRGL_CCMD_SET_VIEWPORT_STATE then
                    if len < 7 || ((len - 1) % 6) <> 0 then rc <- RENDER_ERR_BAD_STREAM
                elif ccmd = VIRGL_CCMD_SET_FRAMEBUFFER_STATE then
                    if len < 2 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let nrCbufs = words.[p]
                        if nrCbufs < 0 || nrCbufs > VIRGL_MAX_COLOR_BUFS || len <> 2 + nrCbufs then
                            rc <- RENDER_ERR_BAD_STREAM
                        elif not (renderCheckObj objHandles objTypes words.[p + 1] VIRGL_OBJ_SURFACE) then
                            rc <- RENDER_ERR_BAD_OBJECT
                        else
                            let mutable i = 0
                            while i < nrCbufs && rc = RENDER_OK do
                                if not (renderCheckObj objHandles objTypes words.[p + 2 + i] VIRGL_OBJ_SURFACE) then
                                    rc <- RENDER_ERR_BAD_OBJECT
                                i <- i + 1
                elif ccmd = VIRGL_CCMD_SET_VERTEX_BUFFERS then
                    if len < 3 || (len % 3) <> 0 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let mutable i = 0
                        while i < len && rc = RENDER_OK do
                            let resId = words.[p + i + 2]
                            if resId <> 0 then
                                let res = renderFindRes resources deviceResIds resId
                                if res < 0 then rc <- RENDER_ERR_BAD_HANDLE
                                elif renderResIsFloat resources res then rc <- RENDER_ERR_BAD_BIND
                                else outWords.[p + i + 2] <- deviceResIds.[res]
                            i <- i + 3
                elif ccmd = VIRGL_CCMD_CLEAR then
                    if len <> 8 then rc <- RENDER_ERR_BAD_STREAM
                elif ccmd = VIRGL_CCMD_DRAW_VBO then
                    if len <> 12 && len <> 14 then rc <- RENDER_ERR_BAD_STREAM
                elif ccmd = VIRGL_CCMD_RESOURCE_INLINE_WRITE then
                    if len < 11 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let res = renderFindRes resources deviceResIds words.[p]
                        if res < 0 then rc <- RENDER_ERR_BAD_HANDLE
                        // Float targets are never uploaded, inline or otherwise.
                        elif renderResIsFloat resources res then rc <- RENDER_ERR_BAD_FORMAT
                        else outWords.[p] <- deviceResIds.[res]
                elif ccmd = VIRGL_CCMD_SET_SAMPLER_VIEWS then
                    if len < 2 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let mutable i = 2
                        while i < len && rc = RENDER_OK do
                            if not (renderCheckObj objHandles objTypes words.[p + i] VIRGL_OBJ_SAMPLER_VIEW) then
                                rc <- RENDER_ERR_BAD_OBJECT
                            i <- i + 1
                elif ccmd = VIRGL_CCMD_SET_INDEX_BUFFER then
                    if len <> 1 && len <> 3 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let resId = words.[p]
                        if resId <> 0 then
                            let res = renderFindRes resources deviceResIds resId
                            if res < 0 then rc <- RENDER_ERR_BAD_HANDLE
                            elif renderResIsFloat resources res then rc <- RENDER_ERR_BAD_BIND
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
                        let dst = renderFindRes resources deviceResIds words.[p + 3]
                        let src = renderFindRes resources deviceResIds words.[p + 12]
                        if dst < 0 || src < 0 then rc <- RENDER_ERR_BAD_HANDLE
                        elif not (renderValidateVirglFormat words.[p + 5]) || not (renderValidateVirglFormat words.[p + 14]) then
                            rc <- RENDER_ERR_BAD_FORMAT
                        elif renderResIsFloat resources dst || renderResIsFloat resources src then rc <- RENDER_ERR_BAD_FORMAT
                        else
                            outWords.[p + 3] <- deviceResIds.[dst]
                            outWords.[p + 12] <- deviceResIds.[src]
                elif ccmd = VIRGL_CCMD_RESOURCE_COPY_REGION then
                    if len <> 13 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let dst = renderFindRes resources deviceResIds words.[p]
                        let src = renderFindRes resources deviceResIds words.[p + 5]
                        if dst < 0 || src < 0 then rc <- RENDER_ERR_BAD_HANDLE
                        elif renderResIsFloat resources dst || renderResIsFloat resources src then rc <- RENDER_ERR_BAD_FORMAT
                        else
                            outWords.[p] <- deviceResIds.[dst]
                            outWords.[p + 5] <- deviceResIds.[src]
                elif ccmd = VIRGL_CCMD_BIND_SAMPLER_STATES then
                    if len < 2 then rc <- RENDER_ERR_BAD_STREAM
                    else
                        let mutable i = 2
                        while i < len && rc = RENDER_OK do
                            if not (renderCheckObj objHandles objTypes words.[p + i] VIRGL_OBJ_SAMPLER_STATE) then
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
                            let res = renderFindRes resources deviceResIds resId
                            if res < 0 then rc <- RENDER_ERR_BAD_HANDLE
                            elif renderResIsFloat resources res then rc <- RENDER_ERR_BAD_BIND
                            else outWords.[p + 4] <- deviceResIds.[res]
                elif ccmd = VIRGL_CCMD_BIND_SHADER then
                    if len <> 2 then rc <- RENDER_ERR_BAD_STREAM
                    elif words.[p + 1] <> 0 && words.[p + 1] <> 1 then rc <- RENDER_ERR_BAD_ARG
                    elif not (renderCheckObj objHandles objTypes words.[p] VIRGL_OBJ_SHADER) then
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
