module HvGpuCross

// ============================================================================
// Virtio-GPU Cross-Domain (VIRTIO_GPU_CAPSET_CROSS_DOMAIN = 5) Host Engine
// (services/virtualization/hv_gpu_cross.fs).
//
// Bridges guest Wayland clients over virtio-gpu `cross-domain` straight into
// the ONE transport-agnostic `WaylandAdapter` -> `SurfaceCap` with ZERO pixel
// copies:
//   - Guest allocates framebuffers via Venus `CMD_RESOURCE_CREATE_BLOB`
//   - Guest sends Wayland wire bytes + attached `resource_id`s inside
//     `CROSS_DOMAIN_CMD_SEND` (via `VIRTIO_GPU_CMD_SUBMIT_3D`)
//   - `HvGpuCross` resolves `resource_id` -> host `MemRegionCap` (the exact
//     backing already allocated for the Venus `RESOURCE_BLOB`) and passes it
//     directly into `WaylandAdapter` -> `SurfaceCap.Commit(...)` with 0 copies!
//   - Outbound Wayland events (configure, buffer.release, pointer, keyboard,
//     frame.done, close) are written back into the guest's channel ring
//     `MemRegionCap`.
//
// Zero ambient authority, zero global mutable state, zero [<NoAlloc>].
// Compiles cleanly under both rbtc --kernel and dotnet fsi --define:HOST_TEST.
// ============================================================================

open MemRegionCap
open CompositorCap
open WaylandWire
open WaylandAdapter

// ============================================================================
// Standard Rutabaga / Virtio-GPU Cross-Domain Wire Constants
// ============================================================================

[<Literal>]
let VIRTIO_GPU_CAPSET_CROSS_DOMAIN = 5u

[<Literal>]
let CROSS_DOMAIN_CHANNEL_TYPE_WAYLAND = 0x10u

[<Literal>]
let CROSS_DOMAIN_CMD_INIT = 1u

[<Literal>]
let CROSS_DOMAIN_CMD_GET_IMAGE_REQUIREMENTS = 2u

[<Literal>]
let CROSS_DOMAIN_CMD_POLL = 3u

[<Literal>]
let CROSS_DOMAIN_CMD_SEND = 4u

[<Literal>]
let CROSS_DOMAIN_CMD_RECEIVE = 5u

[<Literal>]
let CROSS_DOMAIN_ID_TYPE_VIRTGPU_BLOB = 1u

[<Literal>]
let CROSS_DOMAIN_MAX_IDENTIFIERS = 28

[<Literal>]
let CROSS_DOMAIN_CAPSET_SIZE = 16

// ============================================================================
// Little-Endian Wire Helpers
// ============================================================================

let private rdU32 (b: byte[]) (off: int) : uint32 =
    uint32 (int b.[off] &&& 0xFF)
    ||| (uint32 (int b.[off + 1] &&& 0xFF) <<< 8)
    ||| (uint32 (int b.[off + 2] &&& 0xFF) <<< 16)
    ||| (uint32 (int b.[off + 3] &&& 0xFF) <<< 24)

let private wrU32 (b: byte[]) (off: int) (v: uint32) : unit =
    b.[off] <- byte (v &&& 0xFFu)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

/// Build the 16-byte `cross_domain_capset` payload returned by `GET_CAPSET`.
/// Layout: version(u32), supported_channels(u32), supports_dmabuf(u32), supports_external_gpu_memory(u32).
let buildCrossDomainCapset () : byte[] =
    let out = Array.zeroCreate<byte> CROSS_DOMAIN_CAPSET_SIZE
    wrU32 out 0 1u
    wrU32 out 4 (1u <<< 4) // bit 4 = Wayland channel
    wrU32 out 8 1u         // supports_dmabuf = true (zero-copy RESOURCE_BLOB)
    wrU32 out 12 1u        // supports_external_gpu_memory = true
    out

// ============================================================================
// Cross-Domain Context State (owns ONE WaylandAdapter over WaylandTransport)
// ============================================================================

type CrossDomainContext = {
    ContextId: uint32
    Compositor: CompositorCap
    ResolveBlob: uint32 -> MemRegionCap option
    QueueTransport: QueuedTransport
    Wayland: Adapter
    mutable Initialized: bool
    mutable ChannelType: uint32
    mutable QueryRingResId: uint32
    mutable ChannelRingResId: uint32
    mutable ChannelWritePos: int64
    mutable CommandsHandled: int64
    mutable ZeroCopyFramesDelivered: int64
    mutable OutboundBytesWritten: int64
    mutable LastError: string option
}

/// Create a cross-domain context wired strictly to `compositor` and `resolveBlob`
/// (zero ambient lookup). Uses the ONE transport-agnostic `WaylandAdapter`.
let createContext
    (ctxId: uint32)
    (compositor: CompositorCap)
    (resolveBlob: uint32 -> MemRegionCap option)
    : CrossDomainContext =
    let qt = createQueuedTransport resolveBlob resolveBlob
    let adapter = createAdapter compositor qt.Transport
    {
        ContextId = ctxId
        Compositor = compositor
        ResolveBlob = resolveBlob
        QueueTransport = qt
        Wayland = adapter
        Initialized = false
        ChannelType = 0u
        QueryRingResId = 0u
        ChannelRingResId = 0u
        ChannelWritePos = 0L
        CommandsHandled = 0L
        ZeroCopyFramesDelivered = 0L
        OutboundBytesWritten = 0L
        LastError = None
    }

/// Flush all queued outbound Wayland wire events from `WaylandAdapter` into the
/// guest's `ChannelRingResId` `MemRegionCap` (prefixed with `[count: u32, byteLen: u32]`
/// at offset 0 of the channel ring so the guest reads a complete batch).
let flushOutboundToRing (ctx: CrossDomainContext) : int =
    pumpSurfaceEvents ctx.Wayland |> ignore
    let events = drainOutbound ctx.QueueTransport
    if events.Length = 0 then 0
    elif ctx.ChannelRingResId = 0u then events.Length
    else
        match ctx.ResolveBlob ctx.ChannelRingResId with
        | None -> 0
        | Some ringRegion ->
            if not (MemRegionCap.isLive ringRegion) || not ringRegion.Rights.Write then 0
            else
                let mutable totalBytes = 0
                let mutable i = 0
                while i < events.Length do
                    totalBytes <- totalBytes + events.[i].Length
                    i <- i + 1
                let packetLen = 8 + totalBytes
                if int64 packetLen > ringRegion.Length then 0
                else
                    let flat = Array.zeroCreate<byte> packetLen
                    wrU32 flat 0 (uint32 events.Length)
                    wrU32 flat 4 (uint32 totalBytes)
                    let mutable pos = 8
                    let mutable j = 0
                    while j < events.Length do
                        let ev = events.[j]
                        copyBytes ev 0 flat pos ev.Length
                        pos <- pos + ev.Length
                        j <- j + 1
                    match MemRegionCap.writeBytes ringRegion 0L flat 0 packetLen with
                    | MemResult.Ok () ->
                        ctx.ChannelWritePos <- int64 packetLen
                        ctx.OutboundBytesWritten <- ctx.OutboundBytesWritten + int64 totalBytes
                        events.Length
                    | MemResult.Err _ -> 0

/// Execute one `VIRTIO_GPU_CMD_SUBMIT_3D` payload targeting a `cross-domain` context.
///
/// Supported wire commands (little-endian):
///   - `CROSS_DOMAIN_CMD_INIT (1)` [16..20 bytes]:
///       `[cmd:u32, cmd_size:u32, query_ring_id:u32, channel_ring_id:u32, channel_type:u32]`
///   - `CROSS_DOMAIN_CMD_GET_IMAGE_REQUIREMENTS (2)` [24 bytes]:
///       `[cmd:u32, cmd_size:u32, width:u32, height:u32, drm_format:u32, flags:u32]`
///       Writes `[stride:u32, offset:u32, size:u64, modifier_lo:u32, modifier_hi:u32]`
///       into `QueryRingResId`.
///   - `CROSS_DOMAIN_CMD_POLL (3)` [8 bytes]:
///       Pumps host `SurfaceEvent`s and flushes outbound Wayland events to `ChannelRingResId`.
///   - `CROSS_DOMAIN_CMD_SEND (4)` [16 + num_ids*8 + opaque_bytes]:
///       `[cmd:u32, cmd_size:u32, num_identifiers:u32, opaque_data_size:u32,
///         identifiers[num_identifiers]: (res_id:u32, id_type:u32),
///         opaque_data[opaque_data_size]: raw Wayland wire bytes]`
///       Validates every attached `resource_id` exists in the host blob table,
///       feeds `opaque_data` directly into `WaylandAdapter` (which resolves
///       attached `resource_id` -> host `MemRegionCap` with 0 pixel copies!),
///       and flushes outbound Wayland events back to `ChannelRingResId`.
let submitCommand (ctx: CrossDomainContext) (payload: byte[]) : Result<int, string> =
    if not (isCompositorLive ctx.Compositor) then
        Result.Error "cross_domain_compositor_revoked"
    elif payload.Length < 8 then
        Result.Error "cross_domain_cmd_truncated"
    else
        let cmd = rdU32 payload 0
        let cmdSize = int (rdU32 payload 4)
        if cmdSize < 8 || cmdSize > payload.Length then
            Result.Error "cross_domain_cmd_size_invalid"
        else
            ctx.CommandsHandled <- ctx.CommandsHandled + 1L
            if cmd = CROSS_DOMAIN_CMD_INIT then
                if cmdSize < 20 then Result.Error "cross_domain_init_truncated"
                else
                    let queryId = rdU32 payload 8
                    let chanId = rdU32 payload 12
                    let chanType = rdU32 payload 16
                    if chanType <> CROSS_DOMAIN_CHANNEL_TYPE_WAYLAND then
                        Result.Error "cross_domain_unsupported_channel"
                    else
                        ctx.QueryRingResId <- queryId
                        ctx.ChannelRingResId <- chanId
                        ctx.ChannelType <- chanType
                        ctx.Initialized <- true
                        Result.Ok 0
            elif cmd = CROSS_DOMAIN_CMD_GET_IMAGE_REQUIREMENTS then
                if not ctx.Initialized then Result.Error "cross_domain_not_initialized"
                elif cmdSize < 24 then Result.Error "cross_domain_img_req_truncated"
                else
                    let w = int (rdU32 payload 8)
                    let h = int (rdU32 payload 12)
                    let fourcc = rdU32 payload 16
                    if w <= 0 || h <= 0 || w > 16384 || h > 16384 then
                        Result.Error "cross_domain_bad_image_dims"
                    elif (formatOfDrmFourcc fourcc).IsNone then
                        Result.Error "cross_domain_bad_drm_format"
                    else
                        // Linear 64-byte-aligned stride for zero-copy scanout/compositor import
                        let rawStride = w * 4
                        let stride = (rawStride + 63) &&& ~~~63
                        let sizeBytes = uint64 stride * uint64 h
                        if ctx.QueryRingResId <> 0u then
                            match ctx.ResolveBlob ctx.QueryRingResId with
                            | Some qReg when MemRegionCap.isLive qReg && qReg.Rights.Write && qReg.Length >= 24L ->
                                let reply = Array.zeroCreate<byte> 24
                                wrU32 reply 0 (uint32 stride)
                                wrU32 reply 4 0u // offset
                                wrU32 reply 8 (uint32 (sizeBytes &&& 0xFFFFFFFFUL))
                                wrU32 reply 12 (uint32 ((sizeBytes >>> 32) &&& 0xFFFFFFFFUL))
                                wrU32 reply 16 0u // modifier_lo (LINEAR)
                                wrU32 reply 20 0u // modifier_hi (LINEAR)
                                MemRegionCap.writeBytes qReg 0L reply 0 24 |> ignore
                            | _ -> ()
                        Result.Ok 0
            elif cmd = CROSS_DOMAIN_CMD_POLL then
                if not ctx.Initialized then Result.Error "cross_domain_not_initialized"
                else Result.Ok (flushOutboundToRing ctx)
            elif cmd = CROSS_DOMAIN_CMD_SEND then
                if not ctx.Initialized then Result.Error "cross_domain_not_initialized"
                elif cmdSize < 16 then Result.Error "cross_domain_send_truncated"
                else
                    let numIds = int (rdU32 payload 8)
                    let opaqueSize = int (rdU32 payload 12)
                    let idsOff = 16
                    let opaqueOff = idsOff + numIds * 8
                    if numIds < 0 || numIds > CROSS_DOMAIN_MAX_IDENTIFIERS || opaqueSize < 0 || opaqueOff + opaqueSize > cmdSize then
                        Result.Error "cross_domain_send_bounds"
                    else
                        // Validate all attached guest resource_ids resolve to live host MemRegionCaps
                        let mutable validIds = true
                        let mutable i = 0
                        while i < numIds && validIds do
                            let resId = rdU32 payload (idsOff + i * 8)
                            let idType = rdU32 payload (idsOff + i * 8 + 4)
                            if idType = CROSS_DOMAIN_ID_TYPE_VIRTGPU_BLOB then
                                match ctx.ResolveBlob resId with
                                | Some reg when MemRegionCap.isLive reg -> ()
                                | _ -> validIds <- false
                            i <- i + 1
                        if not validIds then
                            Result.Error "cross_domain_unresolved_blob_identifier"
                        else
                            let beforeCommits = ctx.Wayland.CommitsForwarded
                            let wireBytes =
                                if opaqueSize = 0 then [||]
                                else
                                    let arr = Array.zeroCreate<byte> opaqueSize
                                    copyBytes payload opaqueOff arr 0 opaqueSize
                                    arr
                            if wireBytes.Length > 0 then
                                enqueueInbound ctx.QueueTransport wireBytes
                            match pumpTransport ctx.Wayland with
                            | Result.Error e ->
                                ctx.LastError <- Some e
                                Result.Error e
                            | Result.Ok _ ->
                                let newCommits = ctx.Wayland.CommitsForwarded - beforeCommits
                                if newCommits > 0L then
                                    ctx.ZeroCopyFramesDelivered <- ctx.ZeroCopyFramesDelivered + newCommits
                                let flushed = flushOutboundToRing ctx
                                Result.Ok flushed
            else
                Result.Error "cross_domain_unknown_cmd"

/// Tear down cross-domain context cleanly, closing its WaylandAdapter & all surfaces.
let destroyContext (ctx: CrossDomainContext) : unit =
    closeAdapter ctx.Wayland
    ctx.Initialized <- false

// ============================================================================
// Wire Command Builders (for guests and tests)
// ============================================================================

let encodeInitCmd (queryRingResId: uint32) (channelRingResId: uint32) : byte[] =
    let buf = Array.zeroCreate<byte> 20
    wrU32 buf 0 CROSS_DOMAIN_CMD_INIT
    wrU32 buf 4 20u
    wrU32 buf 8 queryRingResId
    wrU32 buf 12 channelRingResId
    wrU32 buf 16 CROSS_DOMAIN_CHANNEL_TYPE_WAYLAND
    buf

let encodeGetImageRequirementsCmd (w: int) (h: int) (fourcc: uint32) : byte[] =
    let buf = Array.zeroCreate<byte> 24
    wrU32 buf 0 CROSS_DOMAIN_CMD_GET_IMAGE_REQUIREMENTS
    wrU32 buf 4 24u
    wrU32 buf 8 (uint32 w)
    wrU32 buf 12 (uint32 h)
    wrU32 buf 16 fourcc
    wrU32 buf 20 0u
    buf

let encodePollCmd () : byte[] =
    let buf = Array.zeroCreate<byte> 8
    wrU32 buf 0 CROSS_DOMAIN_CMD_POLL
    wrU32 buf 4 8u
    buf

let encodeSendCmd (attachedBlobResIds: uint32[]) (waylandWireBytes: byte[]) : byte[] =
    let total = 16 + attachedBlobResIds.Length * 8 + waylandWireBytes.Length
    let buf = Array.zeroCreate<byte> total
    wrU32 buf 0 CROSS_DOMAIN_CMD_SEND
    wrU32 buf 4 (uint32 total)
    wrU32 buf 8 (uint32 attachedBlobResIds.Length)
    wrU32 buf 12 (uint32 waylandWireBytes.Length)
    let mutable i = 0
    while i < attachedBlobResIds.Length do
        wrU32 buf (16 + i * 8) attachedBlobResIds.[i]
        wrU32 buf (16 + i * 8 + 4) CROSS_DOMAIN_ID_TYPE_VIRTGPU_BLOB
        i <- i + 1
    if waylandWireBytes.Length > 0 then
        copyBytes waylandWireBytes 0 buf (16 + attachedBlobResIds.Length * 8) waylandWireBytes.Length
    buf
