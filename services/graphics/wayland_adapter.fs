module WaylandAdapter

// ============================================================================
// ONE Pure-F# Transport-Agnostic Wayland Protocol Adapter
// (services/graphics/wayland_adapter.fs).
//
// Translates the Wayland wire protocol (wl_display, wl_registry, wl_compositor,
// wl_surface, xdg_wm_base, xdg_surface, xdg_toplevel, zwp_linux_dmabuf_v1,
// wl_shm, wl_shm_pool, wl_buffer, wl_seat, wl_pointer, wl_keyboard) 1:1 into
// CompositorCap / SurfaceCap operations.
//
// Parameterized strictly by `WaylandTransport`:
//   - ReadMsg         : unit -> byte[] option
//   - WriteMsg        : byte[] -> bool
//   - ResolveBufferId : uint32 -> MemRegionCap option  (zero-copy dmabuf/blob)
//   - ResolveShmPool  : uint32 -> MemRegionCap option  (zero-copy wl_shm pool)
//
// Because the adapter knows NOTHING about vsock, sockets, or virtio-gpu, the
// exact same adapter runs identically over:
//   1. virtio-gpu cross-domain (capset=5) — zero-copy RESOURCE_BLOB pass-through
//   2. Native OS IPC / socket channels
//   3. Legacy vsock RWL1 streams
//
// Zero ambient authority, zero global mutable state, zero [<NoAlloc>].
// ============================================================================

open MemRegionCap
open WaylandWire
open CompositorCap

let private resOk (v: 'T) : Result<'T, string> = Result.Ok v
let private resErr (e: string) : Result<'T, string> = Result.Error e

// ============================================================================
// Transport Abstraction (3-function boundary)
// ============================================================================

type WaylandTransport = {
    ReadMsg: unit -> byte[] option
    WriteMsg: byte[] -> bool
    ResolveBufferId: uint32 -> MemRegionCap option
    ResolveShmPool: uint32 -> MemRegionCap option
}

/// Construct a generic queue-backed WaylandTransport (used by cross-domain,
/// native IPC/socket, and legacy vsock bridges alike).
type QueuedTransport = {
    Inbound: ResizeArray<byte[]>
    Outbound: ResizeArray<byte[]>
    Transport: WaylandTransport
}

let createQueuedTransport
    (resolveBufferId: uint32 -> MemRegionCap option)
    (resolveShmPool: uint32 -> MemRegionCap option)
    : QueuedTransport =
    let inbound = ResizeArray<byte[]>()
    let outbound = ResizeArray<byte[]>()
    let t : WaylandTransport = {
        ReadMsg = fun () ->
            if inbound.Count = 0 then None
            else
                let m = inbound.[0]
                inbound.RemoveAt 0
                Some m
        WriteMsg = fun msg ->
            outbound.Add msg
            true
        ResolveBufferId = resolveBufferId
        ResolveShmPool = resolveShmPool
    }
    { Inbound = inbound; Outbound = outbound; Transport = t }

let enqueueInbound (qt: QueuedTransport) (msg: byte[]) : unit =
    qt.Inbound.Add msg

let drainOutbound (qt: QueuedTransport) : byte[][] =
    let arr = Array.init qt.Outbound.Count (fun i -> qt.Outbound.[i])
    qt.Outbound.Clear ()
    arr

// ============================================================================
// Adapter Object Table & Protocol State (per-connection, zero globals)
// ============================================================================

type WlObjKind =
    | KindDisplay
    | KindRegistry
    | KindCallback
    | KindCompositor
    | KindRegion
    | KindShm
    | KindShmPool
    | KindBuffer
    | KindSurface
    | KindXdgWmBase
    | KindXdgSurface
    | KindXdgToplevel
    | KindLinuxDmabuf
    | KindDmabufParams
    | KindSeat
    | KindPointer
    | KindKeyboard
    | KindOutput

type WlObject = {
    Id: uint32
    Kind: WlObjKind
}

type WlShmPoolEntry = {
    PoolId: uint32
    ResourceId: uint32
    mutable Size: int
    Region: MemRegionCap
}

type WlDmaParamsEntry = {
    ParamsId: uint32
    mutable Used: bool
    mutable HasPlane: bool
    mutable ResourceId: uint32
    mutable Stride: int
    mutable Offset: int
}

type WlBufferEntry = {
    BufferId: uint32
    Region: MemRegionCap
    Width: int
    Height: int
    Stride: int
    Format: PixelFormat
    IsDmabuf: bool
}

type WlSurfaceEntry = {
    WlSurfaceId: uint32
    Cap: SurfaceCap
    Host: SurfaceHostHandle
    mutable PendingBufferId: uint32
    mutable HasPendingBuffer: bool
    mutable Damage: DamageRect
    mutable HasDamage: bool
    mutable XdgSurfaceId: uint32
    mutable ToplevelId: uint32
    mutable LastConfigureSerial: uint32
    mutable LastAckedSerial: uint32
    mutable InitialConfigured: bool
    PendingCallbacks: ResizeArray<uint32>
}

type Adapter = {
    Compositor: CompositorCap
    Transport: WaylandTransport
    Objects: ResizeArray<WlObject>
    Pools: ResizeArray<WlShmPoolEntry>
    DmaParams: ResizeArray<WlDmaParamsEntry>
    Buffers: ResizeArray<WlBufferEntry>
    Surfaces: ResizeArray<WlSurfaceEntry>
    PointerIds: ResizeArray<uint32>
    KeyboardIds: ResizeArray<uint32>
    mutable StreamBuf: byte[]
    mutable StreamLen: int
    mutable NextSerial: uint32
    mutable TimestampMs: uint32
    mutable MessagesProcessed: int64
    mutable CommitsForwarded: int64
    mutable ZeroCopyExtBufferCommits: int64
    mutable ZeroCopyShmCommits: int64
    mutable EventsEmitted: int64
    mutable LastError: string option
}

let createAdapter (compositor: CompositorCap) (transport: WaylandTransport) : Adapter =
    let objs = ResizeArray<WlObject>()
    objs.Add { Id = WL_DISPLAY_ID; Kind = KindDisplay }
    {
        Compositor = compositor
        Transport = transport
        Objects = objs
        Pools = ResizeArray<WlShmPoolEntry>()
        DmaParams = ResizeArray<WlDmaParamsEntry>()
        Buffers = ResizeArray<WlBufferEntry>()
        Surfaces = ResizeArray<WlSurfaceEntry>()
        PointerIds = ResizeArray<uint32>()
        KeyboardIds = ResizeArray<uint32>()
        StreamBuf = Array.zeroCreate<byte> 4096
        StreamLen = 0
        NextSerial = 1u
        TimestampMs = 1u
        MessagesProcessed = 0L
        CommitsForwarded = 0L
        ZeroCopyExtBufferCommits = 0L
        ZeroCopyShmCommits = 0L
        EventsEmitted = 0L
        LastError = None
    }

let isAdapterLive (a: Adapter) : bool =
    isCompositorLive a.Compositor

let private nextSerial (a: Adapter) : uint32 =
    let s = a.NextSerial
    a.NextSerial <- s + 1u
    s

let private emitEvent (a: Adapter) (bytes: byte[]) : bool =
    if a.Transport.WriteMsg bytes then
        a.EventsEmitted <- a.EventsEmitted + 1L
        true
    else false

let private findObj (a: Adapter) (id: uint32) : WlObjKind option =
    let mutable found = None
    let mutable i = 0
    while i < a.Objects.Count && found.IsNone do
        if a.Objects.[i].Id = id then found <- Some a.Objects.[i].Kind
        i <- i + 1
    found

let private addObj (a: Adapter) (id: uint32) (kind: WlObjKind) : bool =
    if id = 0u || (findObj a id).IsSome then false
    else
        a.Objects.Add { Id = id; Kind = kind }
        true

let private removeObj (a: Adapter) (id: uint32) : unit =
    let mutable i = 0
    while i < a.Objects.Count do
        if a.Objects.[i].Id = id then
            a.Objects.RemoveAt i
            i <- a.Objects.Count
        else i <- i + 1

let private findPool (a: Adapter) (poolId: uint32) : WlShmPoolEntry option =
    let mutable found = None
    let mutable i = 0
    while i < a.Pools.Count && found.IsNone do
        if a.Pools.[i].PoolId = poolId then found <- Some a.Pools.[i]
        i <- i + 1
    found

let private findDmaParams (a: Adapter) (paramsId: uint32) : WlDmaParamsEntry option =
    let mutable found = None
    let mutable i = 0
    while i < a.DmaParams.Count && found.IsNone do
        if a.DmaParams.[i].ParamsId = paramsId then found <- Some a.DmaParams.[i]
        i <- i + 1
    found

let private findBuffer (a: Adapter) (bufId: uint32) : WlBufferEntry option =
    let mutable found = None
    let mutable i = 0
    while i < a.Buffers.Count && found.IsNone do
        if a.Buffers.[i].BufferId = bufId then found <- Some a.Buffers.[i]
        i <- i + 1
    found

let private findSurfaceByWlId (a: Adapter) (wlSurfId: uint32) : WlSurfaceEntry option =
    let mutable found = None
    let mutable i = 0
    while i < a.Surfaces.Count && found.IsNone do
        if a.Surfaces.[i].WlSurfaceId = wlSurfId then found <- Some a.Surfaces.[i]
        i <- i + 1
    found

let private findSurfaceByXdgId (a: Adapter) (xdgId: uint32) : WlSurfaceEntry option =
    let mutable found = None
    let mutable i = 0
    while i < a.Surfaces.Count && found.IsNone do
        if a.Surfaces.[i].XdgSurfaceId = xdgId then found <- Some a.Surfaces.[i]
        i <- i + 1
    found

let private findSurfaceByToplevelId (a: Adapter) (tlId: uint32) : WlSurfaceEntry option =
    let mutable found = None
    let mutable i = 0
    while i < a.Surfaces.Count && found.IsNone do
        if a.Surfaces.[i].ToplevelId = tlId then found <- Some a.Surfaces.[i]
        i <- i + 1
    found

let private failProtocol (a: Adapter) (objId: uint32) (code: uint32) (reason: string) : Result<unit, string> =
    a.LastError <- Some reason
    emitEvent a (encodeDisplayError objId code reason) |> ignore
    resErr reason

// ============================================================================
// Wayland Request Dispatch (1:1 -> CompositorCap / SurfaceCap)
// ============================================================================

let private handleDisplay (a: Adapter) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = WL_DISPLAY_OP_SYNC && size = 12 then
        let cbId = readU32Le msg (off + 8)
        let s = nextSerial a
        emitEvent a (encodeCallbackDone cbId s) |> ignore
        emitEvent a (encodeDisplayDeleteId cbId) |> ignore
        resOk ()
    elif opcode = WL_DISPLAY_OP_GET_REGISTRY && size = 12 then
        let regId = readU32Le msg (off + 8)
        if not (addObj a regId KindRegistry) then
            failProtocol a WL_DISPLAY_ID WL_DISPLAY_ERR_INVALID_OBJECT "duplicate_registry_id"
        else
            emitEvent a (encodeRegistryGlobal regId GLOBAL_COMPOSITOR "wl_compositor" VER_COMPOSITOR) |> ignore
            emitEvent a (encodeRegistryGlobal regId GLOBAL_SHM "wl_shm" VER_SHM) |> ignore
            emitEvent a (encodeRegistryGlobal regId GLOBAL_XDG_WM_BASE "xdg_wm_base" VER_XDG_WM_BASE) |> ignore
            emitEvent a (encodeRegistryGlobal regId GLOBAL_SEAT "wl_seat" VER_SEAT) |> ignore
            emitEvent a (encodeRegistryGlobal regId GLOBAL_OUTPUT "wl_output" VER_OUTPUT) |> ignore
            emitEvent a (encodeRegistryGlobal regId GLOBAL_LINUX_DMABUF "zwp_linux_dmabuf_v1" VER_LINUX_DMABUF) |> ignore
            resOk ()
    else failProtocol a WL_DISPLAY_ID WL_DISPLAY_ERR_INVALID_METHOD "bad_display_request"

let private handleRegistry (a: Adapter) (regId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode <> WL_REGISTRY_OP_BIND || size < 20 then
        failProtocol a regId WL_DISPLAY_ERR_INVALID_METHOD "bad_registry_bind"
    else
        let globalName = readU32Le msg (off + 8)
        match readWlString msg (off + 12) (off + size) with
        | Result.Error e -> failProtocol a regId WL_DISPLAY_ERR_INVALID_METHOD e
        | Result.Ok (struct (iface, nextOff)) ->
            if nextOff + 8 <> off + size then
                failProtocol a regId WL_DISPLAY_ERR_INVALID_METHOD "registry_bind_trailing"
            else
                let newId = readU32Le msg (nextOff + 4)
                let kindOpt =
                    if globalName = GLOBAL_COMPOSITOR && iface = "wl_compositor" then Some KindCompositor
                    elif globalName = GLOBAL_SHM && iface = "wl_shm" then Some KindShm
                    elif globalName = GLOBAL_XDG_WM_BASE && iface = "xdg_wm_base" then Some KindXdgWmBase
                    elif globalName = GLOBAL_SEAT && iface = "wl_seat" then Some KindSeat
                    elif globalName = GLOBAL_OUTPUT && iface = "wl_output" then Some KindOutput
                    elif globalName = GLOBAL_LINUX_DMABUF && iface = "zwp_linux_dmabuf_v1" then Some KindLinuxDmabuf
                    else None
                match kindOpt with
                | None -> failProtocol a regId WL_DISPLAY_ERR_INVALID_METHOD "unknown_global"
                | Some k ->
                    if not (addObj a newId k) then
                        failProtocol a regId WL_DISPLAY_ERR_INVALID_OBJECT "duplicate_bound_id"
                    else
                        match k with
                        | KindShm ->
                            emitEvent a (encodeShmFormat newId WL_SHM_FORMAT_ARGB8888) |> ignore
                            emitEvent a (encodeShmFormat newId WL_SHM_FORMAT_XRGB8888) |> ignore
                        | KindLinuxDmabuf ->
                            emitEvent a (encodeDmabufFormat newId DRM_FORMAT_ABGR8888) |> ignore
                            emitEvent a (encodeDmabufFormat newId DRM_FORMAT_XBGR8888) |> ignore
                            emitEvent a (encodeDmabufModifier newId DRM_FORMAT_ABGR8888 DRM_FORMAT_MOD_LINEAR_HI DRM_FORMAT_MOD_LINEAR_LO) |> ignore
                            emitEvent a (encodeDmabufModifier newId DRM_FORMAT_XBGR8888 DRM_FORMAT_MOD_LINEAR_HI DRM_FORMAT_MOD_LINEAR_LO) |> ignore
                        | KindSeat ->
                            emitEvent a (encodeSeatCapabilities newId (WL_SEAT_CAP_POINTER ||| WL_SEAT_CAP_KEYBOARD)) |> ignore
                            emitEvent a (encodeSeatName newId "rbt-seat0") |> ignore
                        | KindOutput ->
                            emitEvent a (encodeOutputGeometry newId 0 0 340 190 0 "RBT-OS" "Sumi-Display" 0) |> ignore
                            emitEvent a (encodeOutputMode newId 3u 1280 720 60000) |> ignore
                            emitEvent a (encodeOutputScale newId 1) |> ignore
                            emitEvent a (encodeOutputDone newId) |> ignore
                        | _ -> ()
                        resOk ()

let private handleCompositor (a: Adapter) (compId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = WL_COMPOSITOR_OP_CREATE_SURFACE && size = 12 then
        let newSurfId = readU32Le msg (off + 8)
        if not (isCompositorLive a.Compositor) then
            failProtocol a compId WL_DISPLAY_ERR_IMPLEMENTATION "compositor_revoked"
        elif (findObj a newSurfId).IsSome then
            failProtocol a compId WL_DISPLAY_ERR_INVALID_OBJECT "duplicate_surface_id"
        else
            match CompositorCap.createSurface a.Compositor with
            | CompositorResult.Err CompositorError.Revoked ->
                failProtocol a compId WL_DISPLAY_ERR_IMPLEMENTATION "compositor_revoked"
            | CompositorResult.Err CompositorError.SurfaceLimitExceeded ->
                failProtocol a compId WL_DISPLAY_ERR_NO_MEMORY "surface_limit_exceeded"
            | CompositorResult.Err _ ->
                failProtocol a compId WL_DISPLAY_ERR_IMPLEMENTATION "surface_create_failed"
            | CompositorResult.Ok (cap, host) ->
                addObj a newSurfId KindSurface |> ignore
                a.Surfaces.Add {
                    WlSurfaceId = newSurfId
                    Cap = cap
                    Host = host
                    PendingBufferId = 0u
                    HasPendingBuffer = false
                    Damage = { X = 0; Y = 0; W = 0; H = 0 }
                    HasDamage = false
                    XdgSurfaceId = 0u
                    ToplevelId = 0u
                    LastConfigureSerial = 0u
                    LastAckedSerial = 0u
                    InitialConfigured = false
                    PendingCallbacks = ResizeArray<uint32>()
                }
                resOk ()
    elif opcode = WL_COMPOSITOR_OP_CREATE_REGION && size = 12 then
        let regId = readU32Le msg (off + 8)
        if addObj a regId KindRegion then resOk ()
        else failProtocol a compId WL_DISPLAY_ERR_INVALID_OBJECT "duplicate_region_id"
    else failProtocol a compId WL_DISPLAY_ERR_INVALID_METHOD "bad_compositor_request"

let private handleShm (a: Adapter) (shmId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    // wl_shm.create_pool: new_id(4), size(4), optional resource_id(4) appended by transport
    if opcode = WL_SHM_OP_CREATE_POOL && (size = 16 || size = 20) then
        let poolId = readU32Le msg (off + 8)
        let poolSize = readI32Le msg (off + 12)
        let resId = if size = 20 then readU32Le msg (off + 16) else poolId
        if poolSize <= 0 then failProtocol a shmId WL_DISPLAY_ERR_INVALID_METHOD "bad_shm_pool_size"
        else
            match a.Transport.ResolveShmPool resId with
            | None -> failProtocol a shmId WL_DISPLAY_ERR_NO_MEMORY "shm_pool_unresolved"
            | Some region ->
                if not (MemRegionCap.isLive region) || int64 poolSize > region.Length then
                    failProtocol a shmId WL_DISPLAY_ERR_NO_MEMORY "shm_pool_bounds"
                else
                    match MemRegionCap.deriveRevocable region with
                    | MemResult.Err _ -> failProtocol a shmId WL_DISPLAY_ERR_NO_MEMORY "shm_pool_derive_failed"
                    | MemResult.Ok held ->
                        if not (addObj a poolId KindShmPool) then
                            MemRegionCap.release held
                            failProtocol a shmId WL_DISPLAY_ERR_INVALID_OBJECT "duplicate_pool_id"
                        else
                            a.Pools.Add { PoolId = poolId; ResourceId = resId; Size = poolSize; Region = held }
                            resOk ()
    else failProtocol a shmId WL_DISPLAY_ERR_INVALID_METHOD "bad_shm_request"

let private handleShmPool (a: Adapter) (poolId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    match findPool a poolId with
    | None -> failProtocol a poolId WL_DISPLAY_ERR_INVALID_OBJECT "unknown_shm_pool"
    | Some pool ->
        if opcode = WL_SHM_POOL_OP_CREATE_BUFFER && size = 32 then
            let bufId = readU32Le msg (off + 8)
            let bOff = readI32Le msg (off + 12)
            let w = readI32Le msg (off + 16)
            let h = readI32Le msg (off + 20)
            let stride = readI32Le msg (off + 24)
            let fmtWord = readU32Le msg (off + 28)
            match formatOfWaylandShm fmtWord with
            | None -> failProtocol a poolId WL_DISPLAY_ERR_INVALID_METHOD "unsupported_shm_format"
            | Some fmt ->
                let totalBytes = int64 stride * int64 h
                if bOff < 0 || w <= 0 || h <= 0 || stride < w * 4 || int64 bOff + totalBytes > int64 pool.Size then
                    failProtocol a poolId WL_DISPLAY_ERR_INVALID_METHOD "shm_buffer_oob"
                else
                    // Zero-copy slice directly out of the wl_shm_pool MemRegionCap!
                    match MemRegionCap.slice pool.Region (int64 bOff) totalBytes with
                    | MemResult.Err _ -> failProtocol a poolId WL_DISPLAY_ERR_NO_MEMORY "shm_slice_failed"
                    | MemResult.Ok sliced ->
                        if not (addObj a bufId KindBuffer) then
                            MemRegionCap.release sliced
                            failProtocol a poolId WL_DISPLAY_ERR_INVALID_OBJECT "duplicate_buffer_id"
                        else
                            a.Buffers.Add {
                                BufferId = bufId
                                Region = sliced
                                Width = w
                                Height = h
                                Stride = stride
                                Format = fmt
                                IsDmabuf = false
                            }
                            resOk ()
        elif opcode = WL_SHM_POOL_OP_RESIZE && size = 12 then
            let newSize = readI32Le msg (off + 8)
            if newSize < pool.Size || int64 newSize > pool.Region.Length then
                failProtocol a poolId WL_DISPLAY_ERR_INVALID_METHOD "bad_pool_resize"
            else
                pool.Size <- newSize
                resOk ()
        elif opcode = WL_SHM_POOL_OP_DESTROY && size = 8 then
            MemRegionCap.release pool.Region
            let mutable i = 0
            while i < a.Pools.Count do
                if a.Pools.[i].PoolId = poolId then
                    a.Pools.RemoveAt i
                    i <- a.Pools.Count
                else i <- i + 1
            removeObj a poolId
            emitEvent a (encodeDisplayDeleteId poolId) |> ignore
            resOk ()
        else failProtocol a poolId WL_DISPLAY_ERR_INVALID_METHOD "bad_shm_pool_request"

let private handleLinuxDmabuf (a: Adapter) (objId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = ZWP_LINUX_DMABUF_OP_CREATE_PARAMS && size = 12 then
        let paramsId = readU32Le msg (off + 8)
        if not (addObj a paramsId KindDmabufParams) then
            failProtocol a objId WL_DISPLAY_ERR_INVALID_OBJECT "duplicate_dmabuf_params"
        else
            a.DmaParams.Add { ParamsId = paramsId; Used = false; HasPlane = false; ResourceId = 0u; Stride = 0; Offset = 0 }
            resOk ()
    elif opcode = ZWP_LINUX_DMABUF_OP_DESTROY && size = 8 then
        removeObj a objId
        emitEvent a (encodeDisplayDeleteId objId) |> ignore
        resOk ()
    else failProtocol a objId WL_DISPLAY_ERR_INVALID_METHOD "bad_dmabuf_request"

let private handleDmabufParams (a: Adapter) (paramsId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    match findDmaParams a paramsId with
    | None -> failProtocol a paramsId WL_DISPLAY_ERR_INVALID_OBJECT "unknown_dmabuf_params"
    | Some p ->
        if opcode = ZWP_LINUX_BUFFER_PARAMS_OP_DESTROY && size = 8 then
            let mutable i = 0
            while i < a.DmaParams.Count do
                if a.DmaParams.[i].ParamsId = paramsId then
                    a.DmaParams.RemoveAt i
                    i <- a.DmaParams.Count
                else i <- i + 1
            removeObj a paramsId
            emitEvent a (encodeDisplayDeleteId paramsId) |> ignore
            resOk ()
        elif opcode = ZWP_LINUX_BUFFER_PARAMS_OP_ADD && size = ZWP_LINUX_BUFFER_PARAMS_ADD_SIZE then
            // plane_idx(4), offset(4), stride(4), mod_hi(4), mod_lo(4), resource_id(4)
            let planeIdx = readU32Le msg (off + 8)
            let bOff = readI32Le msg (off + 12)
            let stride = readI32Le msg (off + 16)
            let resId = readU32Le msg (off + 28)
            if p.Used then failProtocol a paramsId ZWP_LINUX_BUFFER_PARAMS_ERR_ALREADY_USED "params_already_used"
            elif planeIdx <> 0u then failProtocol a paramsId ZWP_LINUX_BUFFER_PARAMS_ERR_PLANE_IDX "unsupported_plane_idx"
            elif p.HasPlane then failProtocol a paramsId ZWP_LINUX_BUFFER_PARAMS_ERR_PLANE_SET "plane_already_set"
            else
                p.HasPlane <- true
                p.Offset <- bOff
                p.Stride <- stride
                p.ResourceId <- resId
                resOk ()
        elif opcode = ZWP_LINUX_BUFFER_PARAMS_OP_CREATE_IMMED && size = 28 then
            // buffer_id(4), width(4), height(4), format(4), flags(4)
            let bufId = readU32Le msg (off + 8)
            let w = readI32Le msg (off + 12)
            let h = readI32Le msg (off + 16)
            let fourcc = readU32Le msg (off + 20)
            if p.Used then failProtocol a paramsId ZWP_LINUX_BUFFER_PARAMS_ERR_ALREADY_USED "params_already_used"
            elif not p.HasPlane then failProtocol a paramsId ZWP_LINUX_BUFFER_PARAMS_ERR_INCOMPLETE "params_no_plane"
            elif w <= 0 || h <= 0 then failProtocol a paramsId ZWP_LINUX_BUFFER_PARAMS_ERR_INVALID_DIMENSIONS "bad_dmabuf_dims"
            else
                p.Used <- true
                match formatOfDrmFourcc fourcc with
                | None -> failProtocol a paramsId ZWP_LINUX_BUFFER_PARAMS_ERR_INVALID_FORMAT "unsupported_dmabuf_format"
                | Some fmt ->
                    // Zero-copy resolution: resolve guest resource_id -> host MemRegionCap!
                    match a.Transport.ResolveBufferId p.ResourceId with
                    | None -> failProtocol a paramsId ZWP_LINUX_BUFFER_PARAMS_ERR_INVALID_WL_BUFFER "dmabuf_resource_unresolved"
                    | Some region ->
                        let reqBytes = int64 p.Stride * int64 h
                        if not (MemRegionCap.isLive region) || not region.Rights.Read || p.Offset < 0 || int64 p.Offset + reqBytes > region.Length then
                            failProtocol a paramsId ZWP_LINUX_BUFFER_PARAMS_ERR_OUT_OF_BOUNDS "dmabuf_region_oob"
                        else
                            let derived =
                                if p.Offset = 0 && reqBytes = region.Length then MemRegionCap.deriveRevocable region
                                else MemRegionCap.slice region (int64 p.Offset) reqBytes
                            match derived with
                            | MemResult.Err _ -> failProtocol a paramsId ZWP_LINUX_BUFFER_PARAMS_ERR_INVALID_WL_BUFFER "dmabuf_derive_failed"
                            | MemResult.Ok held ->
                                if not (addObj a bufId KindBuffer) then
                                    MemRegionCap.release held
                                    failProtocol a paramsId WL_DISPLAY_ERR_INVALID_OBJECT "duplicate_dmabuf_buffer_id"
                                else
                                    a.Buffers.Add {
                                        BufferId = bufId
                                        Region = held
                                        Width = w
                                        Height = h
                                        Stride = p.Stride
                                        Format = fmt
                                        IsDmabuf = true
                                    }
                                    resOk ()
        else failProtocol a paramsId WL_DISPLAY_ERR_INVALID_METHOD "bad_dmabuf_params_request"

let private handleBuffer (a: Adapter) (bufId: uint32) (opcode: uint16) (size: int) : Result<unit, string> =
    if opcode = WL_BUFFER_OP_DESTROY && size = 8 then
        let mutable i = 0
        while i < a.Buffers.Count do
            if a.Buffers.[i].BufferId = bufId then
                MemRegionCap.release a.Buffers.[i].Region
                a.Buffers.RemoveAt i
                i <- a.Buffers.Count
            else i <- i + 1
        removeObj a bufId
        emitEvent a (encodeDisplayDeleteId bufId) |> ignore
        resOk ()
    else failProtocol a bufId WL_DISPLAY_ERR_INVALID_METHOD "bad_buffer_request"

let private handleXdgWmBase (a: Adapter) (wmId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = XDG_WM_BASE_OP_GET_XDG_SURFACE && size = 16 then
        let xdgId = readU32Le msg (off + 8)
        let surfId = readU32Le msg (off + 12)
        match findSurfaceByWlId a surfId with
        | None -> failProtocol a wmId WL_DISPLAY_ERR_INVALID_OBJECT "unknown_surface_for_xdg"
        | Some surf ->
            if not (addObj a xdgId KindXdgSurface) then
                failProtocol a wmId WL_DISPLAY_ERR_INVALID_OBJECT "duplicate_xdg_surface"
            else
                surf.XdgSurfaceId <- xdgId
                resOk ()
    elif opcode = XDG_WM_BASE_OP_PONG && size = 12 then
        resOk ()
    elif opcode = XDG_WM_BASE_OP_DESTROY && size = 8 then
        removeObj a wmId
        emitEvent a (encodeDisplayDeleteId wmId) |> ignore
        resOk ()
    else failProtocol a wmId WL_DISPLAY_ERR_INVALID_METHOD "bad_xdg_wm_base_request"

let private handleXdgSurface (a: Adapter) (xdgId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    match findSurfaceByXdgId a xdgId with
    | None -> failProtocol a xdgId WL_DISPLAY_ERR_INVALID_OBJECT "unknown_xdg_surface"
    | Some surf ->
        if opcode = XDG_SURFACE_OP_GET_TOPLEVEL && size = 12 then
            let tlId = readU32Le msg (off + 8)
            if not (addObj a tlId KindXdgToplevel) then
                failProtocol a xdgId WL_DISPLAY_ERR_INVALID_OBJECT "duplicate_xdg_toplevel"
            else
                surf.ToplevelId <- tlId
                resOk ()
        elif opcode = XDG_SURFACE_OP_ACK_CONFIGURE && size = 12 then
            surf.LastAckedSerial <- readU32Le msg (off + 8)
            resOk ()
        elif opcode = XDG_SURFACE_OP_SET_WINDOW_GEOMETRY && size = 24 then
            let gx = readI32Le msg (off + 8)
            let gy = readI32Le msg (off + 12)
            let meta = { surfaceMeta surf.Cap with X = gx; Y = gy }
            setSurfaceMeta surf.Cap meta |> ignore
            resOk ()
        elif opcode = XDG_SURFACE_OP_DESTROY && size = 8 then
            surf.XdgSurfaceId <- 0u
            removeObj a xdgId
            emitEvent a (encodeDisplayDeleteId xdgId) |> ignore
            resOk ()
        else failProtocol a xdgId WL_DISPLAY_ERR_INVALID_METHOD "bad_xdg_surface_request"

let private handleXdgToplevel (a: Adapter) (tlId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    match findSurfaceByToplevelId a tlId with
    | None -> failProtocol a tlId WL_DISPLAY_ERR_INVALID_OBJECT "unknown_xdg_toplevel"
    | Some surf ->
        if opcode = XDG_TOPLEVEL_OP_SET_TITLE then
            match readWlString msg (off + 8) (off + size) with
            | Result.Error e -> failProtocol a tlId WL_DISPLAY_ERR_INVALID_METHOD e
            | Result.Ok (struct (title, _)) ->
                let meta = { surfaceMeta surf.Cap with Title = title }
                setSurfaceMeta surf.Cap meta |> ignore
                resOk ()
        elif opcode = XDG_TOPLEVEL_OP_SET_APP_ID then
            match readWlString msg (off + 8) (off + size) with
            | Result.Error e -> failProtocol a tlId WL_DISPLAY_ERR_INVALID_METHOD e
            | Result.Ok (struct (appId, _)) ->
                let meta = { surfaceMeta surf.Cap with AppId = appId }
                setSurfaceMeta surf.Cap meta |> ignore
                resOk ()
        elif opcode = XDG_TOPLEVEL_OP_SET_MIN_SIZE && size = 16 then
            let mw = readI32Le msg (off + 8)
            let mh = readI32Le msg (off + 12)
            let meta = { surfaceMeta surf.Cap with MinW = max 0 mw; MinH = max 0 mh }
            setSurfaceMeta surf.Cap meta |> ignore
            resOk ()
        elif opcode = XDG_TOPLEVEL_OP_SET_MAX_SIZE && size = 16 then
            let mw = readI32Le msg (off + 8)
            let mh = readI32Le msg (off + 12)
            let meta = { surfaceMeta surf.Cap with MaxW = max 0 mw; MaxH = max 0 mh }
            setSurfaceMeta surf.Cap meta |> ignore
            resOk ()
        elif opcode = XDG_TOPLEVEL_OP_DESTROY && size = 8 then
            surf.ToplevelId <- 0u
            removeObj a tlId
            emitEvent a (encodeDisplayDeleteId tlId) |> ignore
            resOk ()
        else resOk ()

let private handleSeat (a: Adapter) (seatId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    if opcode = WL_SEAT_OP_GET_POINTER && size = 12 then
        let ptrId = readU32Le msg (off + 8)
        if not (addObj a ptrId KindPointer) then
            failProtocol a seatId WL_DISPLAY_ERR_INVALID_OBJECT "duplicate_pointer_id"
        else
            a.PointerIds.Add ptrId
            resOk ()
    elif opcode = WL_SEAT_OP_GET_KEYBOARD && size = 12 then
        let kbdId = readU32Le msg (off + 8)
        if not (addObj a kbdId KindKeyboard) then
            failProtocol a seatId WL_DISPLAY_ERR_INVALID_OBJECT "duplicate_keyboard_id"
        else
            a.KeyboardIds.Add kbdId
            emitEvent a (encodeKeyboardRepeatInfo kbdId 25 400) |> ignore
            resOk ()
    elif opcode = WL_SEAT_OP_RELEASE && size = 8 then
        removeObj a seatId
        emitEvent a (encodeDisplayDeleteId seatId) |> ignore
        resOk ()
    else failProtocol a seatId WL_DISPLAY_ERR_INVALID_METHOD "bad_seat_request"

let private handleSurface (a: Adapter) (surfId: uint32) (opcode: uint16) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    match findSurfaceByWlId a surfId with
    | None -> failProtocol a surfId WL_DISPLAY_ERR_INVALID_OBJECT "unknown_surface"
    | Some surf ->
        if opcode = WL_SURFACE_OP_ATTACH && size = 20 then
            let bufId = readU32Le msg (off + 8)
            surf.PendingBufferId <- bufId
            surf.HasPendingBuffer <- bufId <> 0u
            resOk ()
        elif (opcode = WL_SURFACE_OP_DAMAGE || opcode = WL_SURFACE_OP_DAMAGE_BUFFER) && size = 24 then
            let dx = readI32Le msg (off + 8)
            let dy = readI32Le msg (off + 12)
            let dw = readI32Le msg (off + 16)
            let dh = readI32Le msg (off + 20)
            surf.Damage <- { X = dx; Y = dy; W = dw; H = dh }
            surf.HasDamage <- true
            resOk ()
        elif opcode = WL_SURFACE_OP_FRAME && size = 12 then
            let cbId = readU32Le msg (off + 8)
            surf.PendingCallbacks.Add cbId
            resOk ()
        elif opcode = WL_SURFACE_OP_COMMIT && size = 8 then
            if not (isSurfaceLive surf.Cap) then
                failProtocol a surfId WL_DISPLAY_ERR_IMPLEMENTATION "surface_revoked"
            elif not surf.HasPendingBuffer then
                // Initial empty xdg_toplevel commit triggers initial configure sequence
                if surf.XdgSurfaceId <> 0u && surf.ToplevelId <> 0u && not surf.InitialConfigured then
                    surf.InitialConfigured <- true
                    let ser = nextSerial a
                    surf.LastConfigureSerial <- ser
                    emitEvent a (encodeXdgToplevelConfigure surf.ToplevelId 0 0 [| XDG_TOPLEVEL_STATE_ACTIVATED |]) |> ignore
                    emitEvent a (encodeXdgSurfaceConfigure surf.XdgSurfaceId ser) |> ignore
                resOk ()
            else
                match findBuffer a surf.PendingBufferId with
                | None -> failProtocol a surfId WL_DISPLAY_ERR_INVALID_OBJECT "commit_unknown_buffer"
                | Some buf ->
                    let dmg = if surf.HasDamage then surf.Damage else fullDamage buf.Width buf.Height
                    // 1:1 ZERO-COPY commit into SurfaceCap!
                    match commitSurface surf.Cap buf.Region buf.Format buf.Width buf.Height buf.Stride dmg Immediate with
                    | CompositorResult.Err CompositorError.Revoked | CompositorResult.Err CompositorError.SurfaceClosed ->
                        failProtocol a surfId WL_DISPLAY_ERR_IMPLEMENTATION "surface_revoked"
                    | CompositorResult.Err CompositorError.PixelLimitExceeded ->
                        failProtocol a surfId WL_DISPLAY_ERR_NO_MEMORY "pixel_limit_exceeded"
                    | CompositorResult.Err _ ->
                        failProtocol a surfId WL_DISPLAY_ERR_IMPLEMENTATION "commit_rejected"
                    | CompositorResult.Ok _ ->
                        a.CommitsForwarded <- a.CommitsForwarded + 1L
                        if buf.IsDmabuf then a.ZeroCopyExtBufferCommits <- a.ZeroCopyExtBufferCommits + 1L
                        else a.ZeroCopyShmCommits <- a.ZeroCopyShmCommits + 1L
                        surf.HasPendingBuffer <- false
                        surf.HasDamage <- false
                        // Release wl_buffer back to client & fire frame callbacks
                        emitEvent a (encodeBufferRelease buf.BufferId) |> ignore
                        a.TimestampMs <- a.TimestampMs + 16u
                        let mutable i = 0
                        while i < surf.PendingCallbacks.Count do
                            let cbId = surf.PendingCallbacks.[i]
                            emitEvent a (encodeCallbackDone cbId a.TimestampMs) |> ignore
                            emitEvent a (encodeDisplayDeleteId cbId) |> ignore
                            i <- i + 1
                        surf.PendingCallbacks.Clear ()
                        resOk ()
        elif opcode = WL_SURFACE_OP_DESTROY && size = 8 then
            closeSurface surf.Cap
            let mutable i = 0
            while i < a.Surfaces.Count do
                if a.Surfaces.[i].WlSurfaceId = surfId then
                    a.Surfaces.RemoveAt i
                    i <- a.Surfaces.Count
                else i <- i + 1
            removeObj a surfId
            emitEvent a (encodeDisplayDeleteId surfId) |> ignore
            resOk ()
        else resOk ()

let private dispatchOneMessage (a: Adapter) (msg: byte[]) (off: int) (size: int) : Result<unit, string> =
    let struct (objId, _, opcode) = readHeader msg off
    a.MessagesProcessed <- a.MessagesProcessed + 1L
    match findObj a objId with
    | None -> failProtocol a objId WL_DISPLAY_ERR_INVALID_OBJECT "unknown_object"
    | Some KindDisplay -> handleDisplay a opcode msg off size
    | Some KindRegistry -> handleRegistry a objId opcode msg off size
    | Some KindCompositor -> handleCompositor a objId opcode msg off size
    | Some KindShm -> handleShm a objId opcode msg off size
    | Some KindShmPool -> handleShmPool a objId opcode msg off size
    | Some KindLinuxDmabuf -> handleLinuxDmabuf a objId opcode msg off size
    | Some KindDmabufParams -> handleDmabufParams a objId opcode msg off size
    | Some KindBuffer -> handleBuffer a objId opcode size
    | Some KindSurface -> handleSurface a objId opcode msg off size
    | Some KindXdgWmBase -> handleXdgWmBase a objId opcode msg off size
    | Some KindXdgSurface -> handleXdgSurface a objId opcode msg off size
    | Some KindXdgToplevel -> handleXdgToplevel a objId opcode msg off size
    | Some KindSeat -> handleSeat a objId opcode msg off size
    | Some KindRegion ->
        if opcode = WL_REGION_OP_DESTROY then
            removeObj a objId
            emitEvent a (encodeDisplayDeleteId objId) |> ignore
        resOk ()
    | Some KindPointer ->
        if opcode = WL_POINTER_OP_RELEASE then
            removeObj a objId
            emitEvent a (encodeDisplayDeleteId objId) |> ignore
        resOk ()
    | Some KindKeyboard ->
        if opcode = WL_KEYBOARD_OP_RELEASE then
            removeObj a objId
            emitEvent a (encodeDisplayDeleteId objId) |> ignore
        resOk ()
    | Some KindOutput ->
        if opcode = 0us then
            removeObj a objId
            emitEvent a (encodeDisplayDeleteId objId) |> ignore
        resOk ()
    | Some KindCallback -> resOk ()

/// Feed raw Wayland wire bytes (one or more concatenated Wayland messages,
/// possibly split across chunks) into the adapter.
let feedWireBytes (a: Adapter) (chunk: byte[]) : Result<int, string> =
    if not (isCompositorLive a.Compositor) then
        resErr "compositor_revoked"
    elif chunk.Length = 0 then resOk 0
    else
        let needed = a.StreamLen + chunk.Length
        if needed > a.StreamBuf.Length then
            let mutable cap = a.StreamBuf.Length * 2
            while cap < needed do cap <- cap * 2
            let grown = Array.zeroCreate<byte> cap
            copyBytes a.StreamBuf 0 grown 0 a.StreamLen
            a.StreamBuf <- grown
        copyBytes chunk 0 a.StreamBuf a.StreamLen chunk.Length
        a.StreamLen <- needed
        let mutable off = 0
        let mutable count = 0
        let mutable err : string option = None
        while err.IsNone && a.StreamLen - off >= 8 do
            let struct (_, size, _) = readHeader a.StreamBuf off
            if size < 8 || (size &&& 3) <> 0 then
                err <- Some "malformed_wayland_header"
            elif off + size > a.StreamLen then
                // Incomplete message; wait for next chunk
                err <- Some ""
            else
                match dispatchOneMessage a a.StreamBuf off size with
                | Result.Ok () ->
                    off <- off + size
                    count <- count + 1
                | Result.Error e -> err <- Some e
        if off > 0 then
            let rem = a.StreamLen - off
            if rem > 0 then copyBytes a.StreamBuf off a.StreamBuf 0 rem
            a.StreamLen <- rem
        match err with
        | None | Some "" -> resOk count
        | Some e -> resErr e

/// Drain all pending messages from `a.Transport.ReadMsg` and dispatch them.
let pumpTransport (a: Adapter) : Result<int, string> =
    let mutable total = 0
    let mutable err : string option = None
    let mutable more = true
    while more && err.IsNone do
        match a.Transport.ReadMsg () with
        | None -> more <- false
        | Some chunk ->
            match feedWireBytes a chunk with
            | Result.Ok n -> total <- total + n
            | Result.Error e -> err <- Some e
    match err with
    | Some e -> resErr e
    | None -> resOk total

/// Translate typed host SurfaceEvents (Configure, Pointer, Key, Touch, FrameDone,
/// CloseRequested) on every live surface back into standard Wayland wire events
/// over `a.Transport.WriteMsg`.
let pumpSurfaceEvents (a: Adapter) : int =
    let mutable emitted = 0
    let mutable i = 0
    while i < a.Surfaces.Count do
        let surf = a.Surfaces.[i]
        let evs = drainSurfaceEvents surf.Cap
        for ev in evs do
            match ev with
            | Configure (serial, w, h, activated) ->
                if surf.ToplevelId <> 0u && surf.XdgSurfaceId <> 0u then
                    let states = if activated then [| XDG_TOPLEVEL_STATE_ACTIVATED |] else [||]
                    surf.LastConfigureSerial <- serial
                    emitEvent a (encodeXdgToplevelConfigure surf.ToplevelId w h states) |> ignore
                    emitEvent a (encodeXdgSurfaceConfigure surf.XdgSurfaceId serial) |> ignore
                    emitted <- emitted + 2
            | Pointer (x, y, buttons, timeMs) ->
                let mutable p = 0
                while p < a.PointerIds.Count do
                    let pid = a.PointerIds.[p]
                    let s = nextSerial a
                    emitEvent a (encodePointerEnter pid s surf.WlSurfaceId (toWlFixed x) (toWlFixed y)) |> ignore
                    emitEvent a (encodePointerMotion pid timeMs (toWlFixed x) (toWlFixed y)) |> ignore
                    if buttons <> 0u then
                        emitEvent a (encodePointerButton pid (nextSerial a) timeMs buttons 1u) |> ignore
                    emitEvent a (encodePointerFrame pid) |> ignore
                    emitted <- emitted + 3
                    p <- p + 1
            | Key (keycode, pressed, mods, timeMs) ->
                let mutable k = 0
                while k < a.KeyboardIds.Count do
                    let kid = a.KeyboardIds.[k]
                    let s = nextSerial a
                    emitEvent a (encodeKeyboardEnter kid s surf.WlSurfaceId [||]) |> ignore
                    emitEvent a (encodeKeyboardKey kid (nextSerial a) timeMs keycode (if pressed then 1u else 0u)) |> ignore
                    emitEvent a (encodeKeyboardModifiers kid (nextSerial a) mods 0u 0u 0u) |> ignore
                    emitted <- emitted + 3
                    k <- k + 1
            | Touch (_, x, y, _, timeMs) ->
                // Map touch pointer fallback cleanly when wl_pointer is bound
                let mutable p = 0
                while p < a.PointerIds.Count do
                    let pid = a.PointerIds.[p]
                    emitEvent a (encodePointerMotion pid timeMs (toWlFixed x) (toWlFixed y)) |> ignore
                    emitEvent a (encodePointerFrame pid) |> ignore
                    emitted <- emitted + 2
                    p <- p + 1
            | FrameDone ts ->
                let mutable c = 0
                while c < surf.PendingCallbacks.Count do
                    let cbId = surf.PendingCallbacks.[c]
                    emitEvent a (encodeCallbackDone cbId ts) |> ignore
                    emitEvent a (encodeDisplayDeleteId cbId) |> ignore
                    emitted <- emitted + 2
                    c <- c + 1
                surf.PendingCallbacks.Clear ()
            | CloseRequested ->
                if surf.ToplevelId <> 0u then
                    emitEvent a (encodeXdgToplevelClose surf.ToplevelId) |> ignore
                    emitted <- emitted + 1
        i <- i + 1
    emitted

/// Tear down adapter cleanly, closing all surfaces and releasing all held buffer/pool refs.
let closeAdapter (a: Adapter) : unit =
    let mutable i = a.Surfaces.Count - 1
    while i >= 0 do
        closeSurface a.Surfaces.[i].Cap
        i <- i - 1
    a.Surfaces.Clear ()
    let mutable b = a.Buffers.Count - 1
    while b >= 0 do
        MemRegionCap.release a.Buffers.[b].Region
        b <- b - 1
    a.Buffers.Clear ()
    let mutable p = a.Pools.Count - 1
    while p >= 0 do
        MemRegionCap.release a.Pools.[p].Region
        p <- p - 1
    a.Pools.Clear ()
    a.DmaParams.Clear ()
    a.Objects.Clear ()
