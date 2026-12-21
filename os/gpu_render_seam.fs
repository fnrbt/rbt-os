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

// Explicit bind-flag allowlist.
let RENDER_BIND_RENDER_TARGET = 0x00002
let RENDER_BIND_SAMPLER_VIEW = 0x00008
let RENDER_BIND_VERTEX_BUFFER = 0x00010
let RENDER_BIND_SCANOUT = 0x40000
let RENDER_BIND_ALLOWED_MASK = 0x4001A

// Explicit bounds for validated render resources and command streams.
let RENDER_MAX_WIDTH = 1024
let RENDER_MAX_HEIGHT = 1024
let RENDER_MAX_BYTES = 4 * 1024 * 1024
let RENDER_MAX_VERTEX_BYTES = 65536
let RENDER_MAX_COMMANDS = 4
let RENDER_MAX_SUBMIT_BYTES = 3552 // 3584 - 32 byte VirtIO-GPU SUBMIT_3D header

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
type RenderDrawReq = {
    TargetHandle: int
    VertexHandle: int
    ClearRgb: int
    CommandCount: int
    StreamBytes: int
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

type RenderClientTable = {
    mutable Retired: bool
    Slots: RenderResourceSlot[]
}

type RenderTable = {
    Clients: RenderClientTable[]
    mutable NextDeviceId: int
    mutable NextFence: int64
    mutable LiveResources: int
    mutable ReleasedCount: int
    mutable PendingDmaCount: int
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
              Slots = Array.init RENDER_SLOTS_PER_CLIENT (fun _ -> renderEmptySlot ()) })
    { Clients = clients
      NextDeviceId = 3
      NextFence = 0L
      LiveResources = 0
      ReleasedCount = 0
      PendingDmaCount = 0 }

let renderFormatBpp (format: int) =
    if format = RENDER_FMT_BGRA8_UNORM || format = RENDER_FMT_RGBA8_UNORM then 4
    elif format = RENDER_FMT_R8_UNORM then 1
    else 0

// Driver-private mapping from allowlisted format enum to VirGL pipe_format.
let renderVirglFormat (format: int) =
    if format = RENDER_FMT_BGRA8_UNORM then 1
    elif format = RENDER_FMT_RGBA8_UNORM then 67
    elif format = RENDER_FMT_R8_UNORM then 64
    else 0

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

let renderValidateCreate (req: RenderCreateReq) =
    let bpp = renderFormatBpp req.Format
    if bpp = 0 then RENDER_ERR_BAD_FORMAT
    elif req.Bind = 0 || (req.Bind &&& ~~~RENDER_BIND_ALLOWED_MASK) <> 0 then RENDER_ERR_BAD_BIND
    elif req.Target = RENDER_TARGET_BUFFER then
        if req.Format <> RENDER_FMT_R8_UNORM then RENDER_ERR_BAD_FORMAT
        elif req.Bind <> RENDER_BIND_VERTEX_BUFFER then RENDER_ERR_BAD_BIND
        elif req.Width < 1 || req.Width > RENDER_MAX_VERTEX_BYTES || req.Height <> 1 then RENDER_ERR_BAD_DIMS
        elif req.ByteSize < req.Width || req.ByteSize > RENDER_MAX_VERTEX_BYTES then RENDER_ERR_BAD_BOUNDS
        else RENDER_OK
    elif req.Target = RENDER_TARGET_TEX2D then
        if bpp <> 4 then RENDER_ERR_BAD_FORMAT
        elif (req.Bind &&& RENDER_BIND_VERTEX_BUFFER) <> 0 then RENDER_ERR_BAD_BIND
        elif req.Width < 1 || req.Width > RENDER_MAX_WIDTH || req.Height < 1 || req.Height > RENDER_MAX_HEIGHT then
            RENDER_ERR_BAD_DIMS
        else
            let needed = int64 req.Width * int64 req.Height * int64 bpp
            if needed > int64 RENDER_MAX_BYTES then RENDER_ERR_BAD_DIMS
            elif int64 req.ByteSize < needed || req.ByteSize > RENDER_MAX_BYTES then RENDER_ERR_BAD_BOUNDS
            else RENDER_OK
    else RENDER_ERR_BAD_ARG

let renderCreate (table: RenderTable) (client: int) (req: RenderCreateReq) (backingRef: int) =
    if not (renderClientValid table client) then struct (RENDER_ERR_BAD_CLIENT, -1)
    else
        let conn = table.Clients.[client]
        if conn.Retired then struct (RENDER_ERR_RETIRED, -1)
        elif backingRef < 0 then struct (RENDER_ERR_BAD_ARG, -1)
        else
            let rc = renderValidateCreate req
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
                table.PendingDmaCount <- table.PendingDmaCount + 1
                RENDER_OK

let renderEndUpload (table: RenderTable) (client: int) (handle: int) =
    let struct (rc, idx) = renderResolveIdx table client handle
    if rc <> RENDER_OK then rc
    else
        let slot = table.Clients.[client].Slots.[idx]
        if not slot.PendingDma || slot.FenceState = RENDER_FENCE_ACQUIRE_ACTIVE then RENDER_ERR_BAD_FENCE
        else
            slot.PendingDma <- false
            table.PendingDmaCount <- table.PendingDmaCount - 1
            RENDER_OK

let renderBeginDraw (table: RenderTable) (client: int) (req: RenderDrawReq) =
    let struct (trc, tidx) = renderResolveIdx table client req.TargetHandle
    if trc <> RENDER_OK then trc
    else
        let struct (vrc, vidx) = renderResolveIdx table client req.VertexHandle
        if vrc <> RENDER_OK then vrc
        else
            let target = table.Clients.[client].Slots.[tidx]
            let verts = table.Clients.[client].Slots.[vidx]
            if target.Target <> RENDER_TARGET_TEX2D || (target.Bind &&& RENDER_BIND_RENDER_TARGET) = 0 then
                RENDER_ERR_BAD_BIND
            elif verts.Target <> RENDER_TARGET_BUFFER || (verts.Bind &&& RENDER_BIND_VERTEX_BUFFER) = 0 then
                RENDER_ERR_BAD_BIND
            elif target.FenceState = RENDER_FENCE_ACQUIRE_ACTIVE || target.PendingDma then
                RENDER_ERR_FENCE_BUSY
            elif verts.FenceState = RENDER_FENCE_ACQUIRE_ACTIVE || verts.PendingDma then
                RENDER_ERR_FENCE_BUSY
            elif (req.ClearRgb >>> 24) <> 0 then RENDER_ERR_BAD_ARG
            elif req.CommandCount < 1 || req.CommandCount > RENDER_MAX_COMMANDS then RENDER_ERR_BAD_ARG
            elif req.StreamBytes < 1 || req.StreamBytes > RENDER_MAX_SUBMIT_BYTES || (req.StreamBytes &&& 3) <> 0 then
                RENDER_ERR_BAD_BOUNDS
            elif int64 verts.ByteSize < int64 (req.CommandCount * 6 * 32) then
                RENDER_ERR_BAD_BOUNDS
            else
                target.PendingDma <- true
                table.PendingDmaCount <- table.PendingDmaCount + 1
                RENDER_OK

let renderEndDraw (table: RenderTable) (client: int) (targetHandle: int) =
    let struct (rc, idx) = renderResolveIdx table client targetHandle
    if rc <> RENDER_OK then rc
    else
        let slot = table.Clients.[client].Slots.[idx]
        if not slot.PendingDma || slot.FenceState = RENDER_FENCE_ACQUIRE_ACTIVE then RENDER_ERR_BAD_FENCE
        else
            slot.PendingDma <- false
            table.PendingDmaCount <- table.PendingDmaCount - 1
            RENDER_OK

let renderAcquirePresent (table: RenderTable) (client: int) (req: RenderPresentReq) =
    let struct (rc, idx) = renderResolveIdx table client req.Handle
    if rc <> RENDER_OK then struct (rc, 0L)
    else
        let slot = table.Clients.[client].Slots.[idx]
        let bpp = renderFormatBpp req.Format
        if slot.Target <> RENDER_TARGET_TEX2D then struct (RENDER_ERR_BAD_BIND, 0L)
        elif bpp <> 4 || req.Format <> slot.Format then struct (RENDER_ERR_BAD_FORMAT, 0L)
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
            table.PendingDmaCount <- table.PendingDmaCount + 1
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
                table.PendingDmaCount <- table.PendingDmaCount - 1
            RENDER_OK

let private renderClearSlot (table: RenderTable) (slot: RenderResourceSlot) =
    let info =
        { DeviceId = slot.DeviceId
          BackingRef = slot.BackingRef
          HadPendingDma = slot.PendingDma
          HadActiveFence = slot.FenceState = RENDER_FENCE_ACQUIRE_ACTIVE }
    if slot.PendingDma then table.PendingDmaCount <- table.PendingDmaCount - 1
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
        else
            conn.Retired <- false
            RENDER_OK
