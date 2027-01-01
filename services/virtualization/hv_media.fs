module HvMedia

// ============================================================================
// Pure-F# virtio-media (V4L2-over-virtio, Device ID 44, PCI 0x106C).
//
// Built strictly on non-special capabilities (os/ARCHITECTURE.md):
//   - PciSlotCap + ShmWindowCap (HvCaps / HvVirtioPci)
//   - Powerbox-gated, revocable CameraCap (Camera/1 zero-copy capture)
//   - Attenuated, revocable VideoCodecCap (VideoCodec/1 -> Intel VDBOX / AMD VCN)
//
// Zero ambient authority, zero global mutable state, zero [<NoAlloc>],
// zero manual free/bail chains, zero bitstream/pixel copies (bsCopies=0, pxCopies=0).
//
// Wire protocol: upstream Linux virtio-media (CMD_OPEN, CMD_CLOSE, CMD_IOCTL,
// CMD_MMAP, CMD_MUNMAP, EVENT_ERROR, EVENT_DQBUF, EVENT_SESSION_ERROR) with
// zero-copy SHM BAR buffer mapping (MMAP & DMABUF) over ShmWindowCap.
// ============================================================================

open MemRegionCap
open HvCaps
open HvVirtioPci
open MediaCaptureWire
open VideoCodecWire
open VideoCodecSvc

// ============================================================================
// VirtIO 1.2 & virtio-media Protocol Constants (Device ID 44, PCI 0x106C)
// ============================================================================

[<Literal>]
let VIRTIO_ID_MEDIA = 44

[<Literal>]
let VIRTIO_MEDIA_PCI_DEV_ID = 0x106C // 0x1040 + 44

[<Literal>]
let VIRTIO_MEDIA_PCI_CLASS = 0x048000 // Multimedia controller

[<Literal>]
let VIRTIO_MEDIA_CMD_QUEUE = 0

[<Literal>]
let VIRTIO_MEDIA_EVT_QUEUE = 1

[<Literal>]
let VIRTIO_MEDIA_QUEUE_MAX = 64

[<Literal>]
let VIRTIO_MEDIA_SHM_ID = 0uy

[<Literal>]
let VIRTIO_MEDIA_CONFIG_SIZE = 40 // device_caps(4) + device_type(4) + card(32)

[<Literal>]
let VIRTIO_MEDIA_TYPE_VIDEO = 0u

// virtio-media command codes
[<Literal>]
let VIRTIO_MEDIA_CMD_OPEN = 1u

[<Literal>]
let VIRTIO_MEDIA_CMD_CLOSE = 2u

[<Literal>]
let VIRTIO_MEDIA_CMD_IOCTL = 3u

[<Literal>]
let VIRTIO_MEDIA_CMD_MMAP = 4u

[<Literal>]
let VIRTIO_MEDIA_CMD_MUNMAP = 5u

// virtio-media event codes
[<Literal>]
let VIRTIO_MEDIA_EVT_ERROR = 0u

[<Literal>]
let VIRTIO_MEDIA_EVT_DQBUF = 1u

[<Literal>]
let VIRTIO_MEDIA_EVT_EVENT = 2u

[<Literal>]
let VIRTIO_MEDIA_EVT_SESSION_ERROR = 3u

// virtio-media MMAP flags
[<Literal>]
let VIRTIO_MEDIA_MMAP_FLAG_RW = 1u

// Positive Linux errno values carried in virtio_media_resp_header.errno
[<Literal>]
let ERRNO_OK = 0u

[<Literal>]
let ERRNO_ENOENT = 2u

[<Literal>]
let ERRNO_EIO = 5u

[<Literal>]
let ERRNO_ENOMEM = 12u

[<Literal>]
let ERRNO_EACCES = 13u

[<Literal>]
let ERRNO_EBUSY = 16u

[<Literal>]
let ERRNO_ENODEV = 19u

[<Literal>]
let ERRNO_EINVAL = 22u

[<Literal>]
let ERRNO_ENOTTY = 25u

[<Literal>]
let ERRNO_ENOSPC = 28u

[<Literal>]
let ERRNO_EPIPE = 32u

// Standard Linux V4L2 _IOC_NR codes used in virtio_media_cmd_ioctl.code
[<Literal>]
let VIDIOC_QUERYCAP = 0u

[<Literal>]
let VIDIOC_ENUM_FMT = 2u

[<Literal>]
let VIDIOC_G_FMT = 4u

[<Literal>]
let VIDIOC_S_FMT = 5u

[<Literal>]
let VIDIOC_REQBUFS = 8u

[<Literal>]
let VIDIOC_QUERYBUF = 9u

[<Literal>]
let VIDIOC_QBUF = 15u

[<Literal>]
let VIDIOC_EXPBUF = 16u

[<Literal>]
let VIDIOC_STREAMON = 18u

[<Literal>]
let VIDIOC_STREAMOFF = 19u

[<Literal>]
let VIDIOC_TRY_FMT = 64u

// V4L2 buffer types (v4l2_buf_type)
[<Literal>]
let V4L2_BUF_TYPE_VIDEO_CAPTURE = 1u

[<Literal>]
let V4L2_BUF_TYPE_VIDEO_OUTPUT = 2u

[<Literal>]
let V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE = 9u

[<Literal>]
let V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE = 10u

// V4L2 memory types (v4l2_memory)
[<Literal>]
let V4L2_MEMORY_MMAP = 1u

[<Literal>]
let V4L2_MEMORY_DMABUF = 4u

// V4L2 capability bits
[<Literal>]
let V4L2_CAP_VIDEO_CAPTURE = 0x00000001u

[<Literal>]
let V4L2_CAP_VIDEO_M2M_MPLANE = 0x00004000u

[<Literal>]
let V4L2_CAP_STREAMING = 0x04000000u

[<Literal>]
let V4L2_CAP_DEVICE_CAPS = 0x80000000u

// V4L2 buffer flags
[<Literal>]
let V4L2_BUF_FLAG_MAPPED = 0x0001u

[<Literal>]
let V4L2_BUF_FLAG_QUEUED = 0x0002u

[<Literal>]
let V4L2_BUF_FLAG_DONE = 0x0004u

[<Literal>]
let V4L2_BUF_FLAG_KEYFRAME = 0x0008u

[<Literal>]
let V4L2_BUF_FLAG_ERROR = 0x0040u

// V4L2 FourCC pixel formats
[<Literal>]
let V4L2_PIX_FMT_NV12 = 0x3231564Eu

[<Literal>]
let V4L2_PIX_FMT_P010 = 0x30313050u

[<Literal>]
let V4L2_PIX_FMT_YUYV = 0x56595559u

[<Literal>]
let V4L2_PIX_FMT_MJPEG = 0x47504A4Du

[<Literal>]
let V4L2_PIX_FMT_H264 = 0x34363248u

[<Literal>]
let V4L2_PIX_FMT_HEVC = 0x43564548u

[<Literal>]
let V4L2_PIX_FMT_VP9 = 0x30395056u

[<Literal>]
let V4L2_PIX_FMT_AV1 = 0x31305641u

// V4L2 format description flags
[<Literal>]
let V4L2_FMT_FLAG_COMPRESSED = 0x0001u

[<Literal>]
let MAX_MEDIA_SESSIONS = 8

[<Literal>]
let MAX_QUEUE_BUFFERS = 16

[<Literal>]
let MAX_PENDING_EVENTS = 64

// ============================================================================
// Pure Little-Endian Byte Helpers
// ============================================================================

let private rdU32 (b: byte[]) (off: int) : uint32 =
    uint32 b.[off]
    ||| (uint32 b.[off + 1] <<< 8)
    ||| (uint32 b.[off + 2] <<< 16)
    ||| (uint32 b.[off + 3] <<< 24)

let private rdU64 (b: byte[]) (off: int) : uint64 =
    uint64 (rdU32 b off) ||| (uint64 (rdU32 b (off + 4)) <<< 32)

let private wrU32 (b: byte[]) (off: int) (v: uint32) : unit =
    b.[off] <- byte (v &&& 0xFFu)
    b.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private wrU64 (b: byte[]) (off: int) (v: uint64) : unit =
    wrU32 b off (uint32 (v &&& 0xFFFFFFFFUL))
    wrU32 b (off + 4) (uint32 ((v >>> 32) &&& 0xFFFFFFFFUL))

let private writeAsciiFixed (dst: byte[]) (off: int) (cap: int) (s: string) : unit =
    let n = if s.Length < cap - 1 then s.Length else cap - 1
    let mutable i = 0
    while i < cap do
        dst.[off + i] <- if i < n then byte (int s.[i] &&& 0x7F) else 0uy
        i <- i + 1

let private pageAlign64 (n: int64) : int64 =
    if n <= 0L then PageSize64
    else ((n + PageSize64 - 1L) / PageSize64) * PageSize64

// ============================================================================
// FourCC <-> Codec / PixelFormat Mapping
// ============================================================================

let codecOfFourcc (fourcc: uint32) : VideoCodecId option =
    if fourcc = V4L2_PIX_FMT_H264 then Some H264
    elif fourcc = V4L2_PIX_FMT_HEVC then Some Hevc
    elif fourcc = V4L2_PIX_FMT_VP9 then Some Vp9
    elif fourcc = V4L2_PIX_FMT_AV1 then Some Av1
    else None

let fourccOfCodec (codec: VideoCodecId) : uint32 =
    match codec with
    | H264 -> V4L2_PIX_FMT_H264
    | Hevc -> V4L2_PIX_FMT_HEVC
    | Vp9 -> V4L2_PIX_FMT_VP9
    | Av1 -> V4L2_PIX_FMT_AV1

let pixelFormatOfFourcc (fourcc: uint32) : VideoPixelFormat option =
    if fourcc = V4L2_PIX_FMT_NV12 then Some Nv12
    elif fourcc = V4L2_PIX_FMT_P010 then Some P010
    else None

let fourccOfPixelFormat (fmt: VideoPixelFormat) : uint32 =
    match fmt with
    | Nv12 -> V4L2_PIX_FMT_NV12
    | P010 -> V4L2_PIX_FMT_P010
    | Bgra8 -> uint32 DRM_FOURCC_ARGB8888

let cameraFourccOfWire (wireFmt: int) : uint32 =
    match wireFmt with
    | VIDEO_FMT_NV12 -> V4L2_PIX_FMT_NV12
    | VIDEO_FMT_YUY2 -> V4L2_PIX_FMT_YUYV
    | VIDEO_FMT_MJPEG -> V4L2_PIX_FMT_MJPEG
    | _ -> V4L2_PIX_FMT_NV12

// ============================================================================
// Powerbox-Gated CameraCap (Camera/1 Zero-Copy Capture Authority)
// ============================================================================

type CameraFrameSlab = {
    SlotIndex: int
    Region: MemRegionCap
    PayloadBytes: int
    Width: int
    Height: int
    FormatFourcc: uint32
    Seq: uint32
    PtsNs: uint64
}

type CameraCap = {
    GrantId: int64
    DeviceId: int
    CardName: string
    FormatFourcc: uint32
    Width: int
    Height: int
    Fps: int
    MaxBuffers: int
    SlotBytes: int
    RevNode: RevocationNode
    GetSlotRegion: int -> HvCapResult<MemRegionCap>
    AcquireNextFrame: unit -> HvCapResult<CameraFrameSlab option>
    ReleaseFrameSlot: int -> unit
}

let cameraCapIsLive (cap: CameraCap) : bool =
    isNodeLive cap.RevNode

/// Construct a Powerbox-gated CameraCap. Holds ZERO ambient camera/USB access.
let createCameraCap
    (grantId: int64)
    (deviceId: int)
    (cardName: string)
    (formatFourcc: uint32)
    (width: int)
    (height: int)
    (fps: int)
    (maxBuffers: int)
    (slotBytes: int)
    (getSlotRegion: int -> HvCapResult<MemRegionCap>)
    (acquireNextFrame: unit -> HvCapResult<CameraFrameSlab option>)
    (releaseFrameSlot: int -> unit)
    (onRevoked: unit -> unit)
    : HvCapResult<CameraCap> =
    if grantId <= 0L || width <= 0 || height <= 0 || fps <= 0 || maxBuffers <= 0 || maxBuffers > MAX_QUEUE_BUFFERS || slotBytes <= 0 then
        Err InvalidArg
    else
        let rev = createRootRevocation ()
        match registerRevocationHook rev onRevoked with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok () ->
            Ok {
                GrantId = grantId
                DeviceId = deviceId
                CardName = cardName
                FormatFourcc = formatFourcc
                Width = width
                Height = height
                Fps = fps
                MaxBuffers = maxBuffers
                SlotBytes = int (pageAlign64 (int64 slotBytes))
                RevNode = rev
                GetSlotRegion = getSlotRegion
                AcquireNextFrame = acquireNextFrame
                ReleaseFrameSlot = releaseFrameSlot
            }

/// Monotonically attenuate a CameraCap (narrower buffer quota + independent child revocation).
let attenuateCameraCap (parent: CameraCap) (subMaxBuffers: int) : HvCapResult<CameraCap> =
    if not (cameraCapIsLive parent) then Err Revoked
    elif subMaxBuffers <= 0 || subMaxBuffers > parent.MaxBuffers then Err NonMonotonicAttenuation
    else
        match deriveRevocationChild parent.RevNode with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok childRev ->
            Ok { parent with MaxBuffers = subMaxBuffers; RevNode = childRev }

/// Live Prism/Powerbox camera revocation: atomically revokes CameraCap and fires
/// all registered unmap + EVENT_SESSION_ERROR hooks immediately.
let revokeCameraCap (cap: CameraCap) : unit =
    revokeNode cap.RevNode

// ============================================================================
// Attenuated VideoCodecCap (VideoCodec/1 -> Bare-Metal Intel VDBOX / AMD VCN)
// ============================================================================

/// Zero-copy binding between a MemRegionCap (mapped into guest SHM BAR) and
/// its exact off-heap VideoCodec/1 buffer coordinates (Kva / Paddr / Dma / GpuVa).
type CodecSlabBinding = {
    Handle: BufH
    Region: MemRegionCap
    Kva: KPtr
    Paddr: PAddr
    Dma: DmaAddr
    GpuVa: GttVa
    CapacityBytes: int<bytes>
}

type VideoCodecCap = {
    CardName: string
    Broker: VideoCodecBroker
    Grant: VideoCodecGrant
    AllowedCodecsMask: int
    AllowedModesMask: int
    MaxWidth: int
    MaxHeight: int
    MaxBuffers: int
    MaxBitstreamBytes: int
    RevNode: RevocationNode
    AllocZeroCopySlab: int -> int -> bool -> HvCapResult<CodecSlabBinding>
    RevokeBrokerSession: int -> unit
}

let videoCodecCapIsLive (cap: VideoCodecCap) : bool =
    isNodeLive cap.RevNode

/// Construct a VideoCodecCap strictly from a minted VideoCodecGrant (no ambient broker lookup).
let createVideoCodecCap
    (cardName: string)
    (broker: VideoCodecBroker)
    (grant: VideoCodecGrant)
    (maxBuffers: int)
    (allocZeroCopySlab: int -> int -> bool -> HvCapResult<CodecSlabBinding>)
    (revokeBrokerSession: int -> unit)
    : HvCapResult<VideoCodecCap> =
    if grant.GrantId <= 0L || maxBuffers <= 0 || maxBuffers > MAX_QUEUE_BUFFERS then Err InvalidArg
    else
        let effMaxBufs = if maxBuffers < grant.MaxDpbSurfaces then maxBuffers else grant.MaxDpbSurfaces
        Ok {
            CardName = cardName
            Broker = broker
            Grant = grant
            AllowedCodecsMask = grant.AllowedCodecsMask
            AllowedModesMask = grant.AllowedModesMask
            MaxWidth = grant.MaxWidth
            MaxHeight = grant.MaxHeight
            MaxBuffers = effMaxBufs
            MaxBitstreamBytes = grant.MaxBitstreamBytes
            RevNode = createRootRevocation ()
            AllocZeroCopySlab = allocZeroCopySlab
            RevokeBrokerSession = revokeBrokerSession
        }

/// Strictly monotonic narrowing of a VideoCodecCap (subset of codecs/modes, smaller limits).
let attenuateVideoCodecCap
    (parent: VideoCodecCap)
    (subCodecsMask: int)
    (subModesMask: int)
    (subMaxWidth: int)
    (subMaxHeight: int)
    (subMaxBuffers: int)
    (subMaxBitstreamBytes: int)
    : HvCapResult<VideoCodecCap> =
    if not (videoCodecCapIsLive parent) then Err Revoked
    elif (subCodecsMask &&& ~~~parent.AllowedCodecsMask) <> 0 || subCodecsMask = 0 then Err NonMonotonicAttenuation
    elif (subModesMask &&& ~~~parent.AllowedModesMask) <> 0 || subModesMask = 0 then Err NonMonotonicAttenuation
    elif subMaxWidth <= 0 || subMaxWidth > parent.MaxWidth || subMaxHeight <= 0 || subMaxHeight > parent.MaxHeight then
        Err NonMonotonicAttenuation
    elif subMaxBuffers <= 0 || subMaxBuffers > parent.MaxBuffers then Err NonMonotonicAttenuation
    elif subMaxBitstreamBytes <= 0 || subMaxBitstreamBytes > parent.MaxBitstreamBytes then Err NonMonotonicAttenuation
    else
        match deriveRevocationChild parent.RevNode with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok childRev ->
            Ok {
                parent with
                    AllowedCodecsMask = subCodecsMask
                    AllowedModesMask = subModesMask
                    MaxWidth = subMaxWidth
                    MaxHeight = subMaxHeight
                    MaxBuffers = subMaxBuffers
                    MaxBitstreamBytes = subMaxBitstreamBytes
                    RevNode = childRev
            }

/// Live revocation of VideoCodecCap: atomically unmaps all SHM buffers, destroys
/// hardware codec sessions (0 leaked DPB surfaces/buffers), and emits EVENT_SESSION_ERROR.
let revokeVideoCodecCap (cap: VideoCodecCap) : unit =
    revokeNode cap.RevNode

// ============================================================================
// Device Node Backend & Zero-Copy Telemetry
// ============================================================================

type MediaNodeBackend =
    | CaptureNode of CameraCap
    | M2mCodecNode of VideoCodecCap

type MediaTelemetry = {
    mutable BitstreamCopies: int64
    mutable PixelCopies: int64
    mutable FramesCaptured: int64
    mutable FramesDecoded: int64
    mutable FramesEncoded: int64
    mutable ShmMapsSucceeded: int64
    mutable ShmUnmapsSucceeded: int64
    mutable RevocationEventsEmitted: int64
    mutable RejectedQuotaOps: int64
    mutable RejectedRevokedOps: int64
}

// ============================================================================
// Per-Session & Per-Queue Buffer State (Zero Global Mutable State)
// ============================================================================

type MediaBufferSlot = {
    Index: uint32
    BufType: uint32
    MemoryType: uint32
    MmapCookie: uint64
    Length: uint32
    mutable Mapped: bool
    mutable ShmOffset: uint64
    mutable Queued: bool
    mutable Done: bool
    mutable BytesUsed: uint32
    mutable Flags: uint32
    mutable TimestampNs: uint64
    mutable Region: MemRegionCap option
    mutable CodecSlab: CodecSlabBinding option
    mutable ActiveLease: DecodedFrameLease option
}

type MediaQueueState = {
    BufType: uint32
    mutable Fourcc: uint32
    mutable Width: int
    mutable Height: int
    mutable BytesPerLine: int
    mutable SizeImage: int
    mutable NumPlanes: int
    mutable Plane1BytesPerLine: int
    mutable Plane1SizeImage: int
    mutable MemoryType: uint32
    mutable Streaming: bool
    mutable Sequence: uint32
    Buffers: ResizeArray<MediaBufferSlot>
    QueuedOrder: ResizeArray<int>
}

type MediaSession = {
    SessionId: uint32
    mutable Active: bool
    mutable Revoked: bool
    mutable CodecSessionId: int
    mutable CodecMode: VideoCodecMode
    mutable CodecId: VideoCodecId
    mutable PixelFmt: VideoPixelFormat
    OutputQueue: MediaQueueState
    CaptureQueue: MediaQueueState
}

type VirtioMediaDevice = {
    Backend: MediaNodeBackend
    SlotCap: PciSlotCap
    ConfigBytes: byte[]
    Sessions: ResizeArray<MediaSession>
    PendingEvents: ResizeArray<byte[]>
    Telemetry: MediaTelemetry
    mutable NextSessionId: uint32
    mutable NextShmCursor: int64
    mutable BackendRevoked: bool
}

// ============================================================================
// Event Encoding Helpers
// ============================================================================

let private encodeEventError (errnoVal: uint32) : byte[] =
    let buf = Array.zeroCreate<byte> 8
    wrU32 buf 0 VIRTIO_MEDIA_EVT_ERROR
    wrU32 buf 4 errnoVal
    buf

let private encodeEventSessionError (sessionId: uint32) (errnoVal: uint32) : byte[] =
    let buf = Array.zeroCreate<byte> 16
    wrU32 buf 0 VIRTIO_MEDIA_EVT_SESSION_ERROR
    wrU32 buf 4 sessionId
    wrU32 buf 8 errnoVal
    wrU32 buf 12 0u
    buf

let private encodeEventDqbuf
    (sessionId: uint32)
    (bufType: uint32)
    (index: uint32)
    (bytesUsed: uint32)
    (flags: uint32)
    (sequence: uint32)
    (timestampNs: uint64)
    (shmOffset: uint64)
    : byte[] =
    let buf = Array.zeroCreate<byte> 44
    wrU32 buf 0 VIRTIO_MEDIA_EVT_DQBUF
    wrU32 buf 4 sessionId
    wrU32 buf 8 bufType
    wrU32 buf 12 index
    wrU32 buf 16 bytesUsed
    wrU32 buf 20 flags
    wrU32 buf 24 sequence
    wrU64 buf 28 timestampNs
    wrU64 buf 36 shmOffset
    buf

let private pushPendingEvent (dev: VirtioMediaDevice) (ev: byte[]) : unit =
    if dev.PendingEvents.Count < MAX_PENDING_EVENTS then
        dev.PendingEvents.Add ev

// ============================================================================
// Backend Liveness & SHM Unmap / Session Cleanup Helpers
// ============================================================================

let private isBackendLive (dev: VirtioMediaDevice) : bool =
    if dev.BackendRevoked || not (pciSlotIsLive dev.SlotCap) then false
    else
        match dev.Backend with
        | CaptureNode cam -> cameraCapIsLive cam
        | M2mCodecNode codec -> videoCodecCapIsLive codec

let private unmapSlotShm (dev: VirtioMediaDevice) (slot: MediaBufferSlot) : unit =
    if slot.Mapped then
        slot.Mapped <- false
        match dev.SlotCap.ShmWindow with
        | Some win ->
            match shmUnmap win (int64 slot.ShmOffset) with
            | Ok () -> dev.Telemetry.ShmUnmapsSucceeded <- dev.Telemetry.ShmUnmapsSucceeded + 1L
            | Err _ -> ()
        | None -> ()
        slot.ShmOffset <- 0UL

let private releaseSlotBacking (dev: VirtioMediaDevice) (session: MediaSession) (slot: MediaBufferSlot) : unit =
    unmapSlotShm dev slot
    match slot.ActiveLease with
    | Some lease ->
        slot.ActiveLease <- None
        match dev.Backend with
        | M2mCodecNode cap ->
            onHeapCleanerDropLease cap.Broker lease |> ignore
        | CaptureNode _ -> ()
    | None -> ()
    match slot.Region with
    | Some reg ->
        slot.Region <- None
        MemRegionCap.release reg
    | None -> ()
    match slot.CodecSlab with
    | Some slab ->
        slot.CodecSlab <- None
        MemRegionCap.release slab.Region
    | None -> ()
    slot.Queued <- false
    slot.Done <- false
    ignore session

let private clearQueueBuffers (dev: VirtioMediaDevice) (session: MediaSession) (q: MediaQueueState) : unit =
    q.Streaming <- false
    q.QueuedOrder.Clear ()
    let mutable i = q.Buffers.Count - 1
    while i >= 0 do
        releaseSlotBacking dev session q.Buffers.[i]
        i <- i - 1
    q.Buffers.Clear ()

let private teardownSessionInternal (dev: VirtioMediaDevice) (session: MediaSession) (emitSessionError: bool) : unit =
    if session.Active then
        session.Active <- false
        clearQueueBuffers dev session session.OutputQueue
        clearQueueBuffers dev session session.CaptureQueue
        if session.CodecSessionId > 0 then
            let sid = session.CodecSessionId
            session.CodecSessionId <- 0
            match dev.Backend with
            | M2mCodecNode cap -> cap.RevokeBrokerSession sid
            | CaptureNode _ -> ()
        if emitSessionError then
            session.Revoked <- true
            pushPendingEvent dev (encodeEventSessionError session.SessionId ERRNO_ENODEV)
            dev.Telemetry.RevocationEventsEmitted <- dev.Telemetry.RevocationEventsEmitted + 1L

/// Atomic live revocation handler invoked immediately when CameraCap or VideoCodecCap
/// is revoked mid-stream (e.g., user clicks Revoke in Prism/Powerbox).
let private handleBackendRevoked (dev: VirtioMediaDevice) : unit =
    if not dev.BackendRevoked then
        dev.BackendRevoked <- true
        let mutable hadSessions = false
        let mutable i = 0
        while i < dev.Sessions.Count do
            let s = dev.Sessions.[i]
            if s.Active then
                hadSessions <- true
                teardownSessionInternal dev s true
            i <- i + 1
        if not hadSessions then
            pushPendingEvent dev (encodeEventError ERRNO_ENODEV)
            dev.Telemetry.RevocationEventsEmitted <- dev.Telemetry.RevocationEventsEmitted + 1L
        // Ensure zero residual mappings remain in ShmWindowCap.
        match dev.SlotCap.ShmWindow with
        | Some win ->
            let mutable k = win.Mappings.Count - 1
            while k >= 0 do
                let e = win.Mappings.[k]
                if e.Active then
                    shmUnmap win e.WindowOffset |> ignore
                k <- k - 1
        | None -> ()

// ============================================================================
// Queue / Format Initialization Helpers
// ============================================================================

let private makeQueueState (bufType: uint32) (fourcc: uint32) (w: int) (h: int) (bpl: int) (sz: int) (planes: int) (p1Bpl: int) (p1Sz: int) : MediaQueueState =
    { BufType = bufType
      Fourcc = fourcc
      Width = w
      Height = h
      BytesPerLine = bpl
      SizeImage = sz
      NumPlanes = planes
      Plane1BytesPerLine = p1Bpl
      Plane1SizeImage = p1Sz
      MemoryType = V4L2_MEMORY_MMAP
      Streaming = false
      Sequence = 0u
      Buffers = ResizeArray<MediaBufferSlot>()
      QueuedOrder = ResizeArray<int>() }

let private makeCookie (sessionId: uint32) (bufType: uint32) (index: uint32) : uint64 =
    // Page-aligned unique cookie encoding (sessionId, bufType, index)
    ((uint64 sessionId <<< 32) ||| (uint64 bufType <<< 24) ||| (uint64 index <<< 12))

let private findSession (dev: VirtioMediaDevice) (sessionId: uint32) : MediaSession option =
    let mutable found = None
    let mutable i = 0
    while i < dev.Sessions.Count && found.IsNone do
        let s = dev.Sessions.[i]
        if s.SessionId = sessionId && s.Active then found <- Some s
        i <- i + 1
    found

let private selectSessionQueue (dev: VirtioMediaDevice) (s: MediaSession) (bufType: uint32) : MediaQueueState option =
    match dev.Backend with
    | CaptureNode _ ->
        if bufType = V4L2_BUF_TYPE_VIDEO_CAPTURE then Some s.CaptureQueue
        else None
    | M2mCodecNode _ ->
        if bufType = V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE || bufType = V4L2_BUF_TYPE_VIDEO_OUTPUT then Some s.OutputQueue
        elif bufType = V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE || bufType = V4L2_BUF_TYPE_VIDEO_CAPTURE then Some s.CaptureQueue
        else None

// ============================================================================
// Camera Capture Delivery (Zero-Copy Camera/1 MemRegionCap -> Guest SHM BAR)
// ============================================================================

/// Pump one available Camera/1 frame directly into a queued V4L2 capture buffer.
/// Zero frame copies: the Camera/1 MemRegionCap is already mapped directly into
/// guest SHM BAR via ShmWindowCap.
let deliverNextCameraFrame (dev: VirtioMediaDevice) : HvCapResult<bool> =
    if not (isBackendLive dev) then
        handleBackendRevoked dev
        Err Revoked
    else
        match dev.Backend with
        | M2mCodecNode _ -> Err InvalidArg
        | CaptureNode cam ->
            let mutable delivered = false
            let mutable errOpt : HvCapError option = None
            let mutable i = 0
            while i < dev.Sessions.Count && not delivered && errOpt.IsNone do
                let s = dev.Sessions.[i]
                if s.Active && s.CaptureQueue.Streaming && s.CaptureQueue.QueuedOrder.Count > 0 then
                    match cam.AcquireNextFrame () with
                    | Err Revoked ->
                        handleBackendRevoked dev
                        errOpt <- Some Revoked
                    | Err e -> errOpt <- Some e
                    | Ok None -> ()
                    | Ok (Some frame) ->
                        let bufIdx = s.CaptureQueue.QueuedOrder.[0]
                        s.CaptureQueue.QueuedOrder.RemoveAt 0
                        let slot = s.CaptureQueue.Buffers.[bufIdx]
                        slot.Queued <- false
                        slot.Done <- true
                        slot.BytesUsed <- uint32 frame.PayloadBytes
                        slot.TimestampNs <- frame.PtsNs
                        slot.Flags <- (if slot.Mapped then V4L2_BUF_FLAG_MAPPED else 0u) ||| V4L2_BUF_FLAG_DONE ||| V4L2_BUF_FLAG_KEYFRAME
                        let seq = s.CaptureQueue.Sequence
                        s.CaptureQueue.Sequence <- seq + 1u
                        dev.Telemetry.FramesCaptured <- dev.Telemetry.FramesCaptured + 1L
                        pushPendingEvent dev (encodeEventDqbuf s.SessionId s.CaptureQueue.BufType slot.Index slot.BytesUsed slot.Flags seq slot.TimestampNs slot.ShmOffset)
                        cam.ReleaseFrameSlot frame.SlotIndex
                        delivered <- true
                i <- i + 1
            match errOpt with
            | Some e -> Err e
            | None -> Ok delivered

// ============================================================================
// M2M Hardware Video Codec Execution (Zero-Copy VideoCodec/1 -> VDBOX / VCN)
// ============================================================================

let private ensureCodecSessionOpen (dev: VirtioMediaDevice) (cap: VideoCodecCap) (s: MediaSession) (requestedSurfaces: int) : uint32 =
    if s.CodecSessionId > 0 then ERRNO_OK
    else
        let outIsCompressed = Option.isSome (codecOfFourcc s.OutputQueue.Fourcc)
        let capIsCompressed = Option.isSome (codecOfFourcc s.CaptureQueue.Fourcc)
        let modeOpt =
            if outIsCompressed && not capIsCompressed then
                match codecOfFourcc s.OutputQueue.Fourcc, pixelFormatOfFourcc s.CaptureQueue.Fourcc with
                | Some c, Some pf -> Some (Decode, c, pf)
                | _ -> None
            elif not outIsCompressed && capIsCompressed then
                match codecOfFourcc s.CaptureQueue.Fourcc, pixelFormatOfFourcc s.OutputQueue.Fourcc with
                | Some c, Some pf -> Some (Encode, c, pf)
                | _ -> None
            else None
        match modeOpt with
        | None -> ERRNO_EINVAL
        | Some (mode, codec, pixFmt) ->
            if (cap.AllowedCodecsMask &&& codecMaskBit codec) = 0 || (cap.AllowedModesMask &&& modeMaskBit mode) = 0 then
                dev.Telemetry.RejectedQuotaOps <- dev.Telemetry.RejectedQuotaOps + 1L
                ERRNO_EACCES
            else
                let w = if mode = Decode then s.OutputQueue.Width else s.OutputQueue.Width
                let h = if mode = Decode then s.OutputQueue.Height else s.OutputQueue.Height
                if w <= 0 || h <= 0 || w > cap.MaxWidth || h > cap.MaxHeight then
                    dev.Telemetry.RejectedQuotaOps <- dev.Telemetry.RejectedQuotaOps + 1L
                    ERRNO_EINVAL
                else
                    let dpbReq = if requestedSurfaces < 1 then 1 else requestedSurfaces
                    match openSession cap.Broker cap.Grant codec mode pixFmt w h 60 1 4000 dpbReq kptrNull 0 with
                    | CodecErr CodecNotAllowed | CodecErr ModeNotAllowed | CodecErr DeniedAmbient ->
                        dev.Telemetry.RejectedQuotaOps <- dev.Telemetry.RejectedQuotaOps + 1L
                        ERRNO_EACCES
                    | CodecErr ResolutionExceeded | CodecErr SurfaceQuotaExceeded | CodecErr BitstreamQuotaExceeded ->
                        dev.Telemetry.RejectedQuotaOps <- dev.Telemetry.RejectedQuotaOps + 1L
                        ERRNO_ENOSPC
                    | CodecErr HardwareUnsupported -> ERRNO_ENOTTY
                    | CodecErr SessionRevoked -> ERRNO_ENODEV
                    | CodecErr _ -> ERRNO_EIO
                    | CodecOk sid ->
                        s.CodecSessionId <- sid
                        s.CodecMode <- mode
                        s.CodecId <- codec
                        s.PixelFmt <- pixFmt
                        ERRNO_OK

let private tryRunM2mStep (dev: VirtioMediaDevice) (cap: VideoCodecCap) (s: MediaSession) : unit =
    if s.OutputQueue.Streaming && s.CaptureQueue.Streaming &&
       s.OutputQueue.QueuedOrder.Count > 0 && s.CaptureQueue.QueuedOrder.Count > 0 then
        let outIdx = s.OutputQueue.QueuedOrder.[0]
        let capIdx = s.CaptureQueue.QueuedOrder.[0]
        let outSlot = s.OutputQueue.Buffers.[outIdx]
        let capSlot = s.CaptureQueue.Buffers.[capIdx]
        s.OutputQueue.QueuedOrder.RemoveAt 0
        s.CaptureQueue.QueuedOrder.RemoveAt 0
        outSlot.Queued <- false
        capSlot.Queued <- false
        match outSlot.CodecSlab, capSlot.CodecSlab with
        | Some outSlab, Some capSlab ->
            match s.CodecMode with
            | Decode ->
                // Zero-copy decode: VideoCodecSvc parses & hands exact off-heap slab
                // straight to bare-metal Intel VDBOX / AMD VCN (bsCopies=0, pxCopies=0!).
                let bsLen = int outSlot.BytesUsed
                if bsLen <= 0 || bsLen > cap.MaxBitstreamBytes then
                    dev.Telemetry.RejectedQuotaOps <- dev.Telemetry.RejectedQuotaOps + 1L
                    outSlot.Flags <- V4L2_BUF_FLAG_DONE ||| V4L2_BUF_FLAG_ERROR
                    capSlot.Flags <- V4L2_BUF_FLAG_DONE ||| V4L2_BUF_FLAG_ERROR
                    pushPendingEvent dev (encodeEventSessionError s.SessionId ERRNO_EINVAL)
                else
                    let desc : BitstreamSliceDesc = {
                        SessionId = s.CodecSessionId
                        BufHandle = outSlab.Handle
                        Offset = 0<bytes>
                        Length = bsLen * 1<bytes>
                        PtsNs = int64 outSlot.TimestampNs * 1L<ns>
                        Flags = SUBMIT_FLAG_KEYFRAME
                    }
                    match decodeBitstreamDirect cap.Broker desc with
                    | CodecErr SessionRevoked ->
                        handleBackendRevoked dev
                    | CodecErr _ ->
                        outSlot.Flags <- V4L2_BUF_FLAG_DONE ||| V4L2_BUF_FLAG_ERROR
                        capSlot.Flags <- V4L2_BUF_FLAG_DONE ||| V4L2_BUF_FLAG_ERROR
                        pushPendingEvent dev (encodeEventSessionError s.SessionId ERRNO_EIO)
                    | CodecOk lease ->
                        // Find the capture buffer slot matching the hardware-selected DPB surface BufH
                        // (so the DQBUF event points the guest at the exact SHM BAR buffer!).
                        let mutable targetSlot = capSlot
                        let mutable k = 0
                        while k < s.CaptureQueue.Buffers.Count do
                            match s.CaptureQueue.Buffers.[k].CodecSlab with
                            | Some sl when sl.Handle = lease.BufHandle -> targetSlot <- s.CaptureQueue.Buffers.[k]
                            | _ -> ()
                            k <- k + 1
                        targetSlot.ActiveLease <- Some lease
                        outSlot.Done <- true
                        outSlot.Flags <- (if outSlot.Mapped then V4L2_BUF_FLAG_MAPPED else 0u) ||| V4L2_BUF_FLAG_DONE
                        let outSeq = s.OutputQueue.Sequence
                        s.OutputQueue.Sequence <- outSeq + 1u
                        pushPendingEvent dev (encodeEventDqbuf s.SessionId s.OutputQueue.BufType outSlot.Index outSlot.BytesUsed outSlot.Flags outSeq outSlot.TimestampNs outSlot.ShmOffset)

                        targetSlot.Done <- true
                        targetSlot.BytesUsed <- uint32 s.CaptureQueue.SizeImage
                        targetSlot.TimestampNs <- outSlot.TimestampNs
                        targetSlot.Flags <- (if targetSlot.Mapped then V4L2_BUF_FLAG_MAPPED else 0u) ||| V4L2_BUF_FLAG_DONE ||| V4L2_BUF_FLAG_KEYFRAME
                        let capSeq = s.CaptureQueue.Sequence
                        s.CaptureQueue.Sequence <- capSeq + 1u
                        dev.Telemetry.FramesDecoded <- dev.Telemetry.FramesDecoded + 1L
                        pushPendingEvent dev (encodeEventDqbuf s.SessionId s.CaptureQueue.BufType targetSlot.Index targetSlot.BytesUsed targetSlot.Flags capSeq targetSlot.TimestampNs targetSlot.ShmOffset)
            | Encode ->
                // Zero-copy encode: raw NV12 input slab -> Intel VDEnc / AMD VCN -> compressed capture slab.
                let struct (yStride, uvOff, uvStride, _) = surfaceLayout s.PixelFmt s.OutputQueue.Width s.OutputQueue.Height
                let encFrame : EncodeFrameDesc = {
                    SessionId = s.CodecSessionId
                    BufHandle = outSlab.Handle
                    Width = s.OutputQueue.Width
                    Height = s.OutputQueue.Height
                    YStride = yStride
                    UvOffset = uvOff
                    UvStride = uvStride
                    PixelFormat = s.PixelFmt
                    PtsNs = int64 outSlot.TimestampNs * 1L<ns>
                    Flags = SUBMIT_FLAG_KEYFRAME
                }
                match encodeFrameDirect cap.Broker encFrame capSlab.Handle with
                | CodecErr SessionRevoked ->
                    handleBackendRevoked dev
                | CodecErr _ ->
                    outSlot.Flags <- V4L2_BUF_FLAG_DONE ||| V4L2_BUF_FLAG_ERROR
                    capSlot.Flags <- V4L2_BUF_FLAG_DONE ||| V4L2_BUF_FLAG_ERROR
                    pushPendingEvent dev (encodeEventSessionError s.SessionId ERRNO_EIO)
                | CodecOk pkt ->
                    outSlot.Done <- true
                    outSlot.Flags <- (if outSlot.Mapped then V4L2_BUF_FLAG_MAPPED else 0u) ||| V4L2_BUF_FLAG_DONE
                    let outSeq = s.OutputQueue.Sequence
                    s.OutputQueue.Sequence <- outSeq + 1u
                    pushPendingEvent dev (encodeEventDqbuf s.SessionId s.OutputQueue.BufType outSlot.Index outSlot.BytesUsed outSlot.Flags outSeq outSlot.TimestampNs outSlot.ShmOffset)

                    capSlot.Done <- true
                    capSlot.BytesUsed <- uint32 (int pkt.Length)
                    capSlot.TimestampNs <- outSlot.TimestampNs
                    capSlot.Flags <- (if capSlot.Mapped then V4L2_BUF_FLAG_MAPPED else 0u) ||| V4L2_BUF_FLAG_DONE ||| (if pkt.IsKeyframe then V4L2_BUF_FLAG_KEYFRAME else 0u)
                    let capSeq = s.CaptureQueue.Sequence
                    s.CaptureQueue.Sequence <- capSeq + 1u
                    dev.Telemetry.FramesEncoded <- dev.Telemetry.FramesEncoded + 1L
                    pushPendingEvent dev (encodeEventDqbuf s.SessionId s.CaptureQueue.BufType capSlot.Index capSlot.BytesUsed capSlot.Flags capSeq capSlot.TimestampNs capSlot.ShmOffset)
        | _ ->
            pushPendingEvent dev (encodeEventSessionError s.SessionId ERRNO_EINVAL)

// ============================================================================
// V4L2 IOCTL Handlers
// ============================================================================

let private writeFmtPayload (dst: byte[]) (off: int) (q: MediaQueueState) : unit =
    wrU32 dst (off + 0) q.BufType
    wrU32 dst (off + 4) (uint32 q.Width)
    wrU32 dst (off + 8) (uint32 q.Height)
    wrU32 dst (off + 12) q.Fourcc
    wrU32 dst (off + 16) (uint32 q.BytesPerLine)
    wrU32 dst (off + 20) (uint32 q.SizeImage)
    wrU32 dst (off + 24) (uint32 q.NumPlanes)
    wrU32 dst (off + 28) (uint32 q.Plane1BytesPerLine)
    wrU32 dst (off + 32) (uint32 q.Plane1SizeImage)
    wrU32 dst (off + 36) 1u // V4L2_FIELD_NONE

let private writeBufPayload (dst: byte[]) (off: int) (slot: MediaBufferSlot) : unit =
    wrU32 dst (off + 0) slot.Index
    wrU32 dst (off + 4) slot.BufType
    wrU32 dst (off + 8) slot.BytesUsed
    wrU32 dst (off + 12) slot.Flags
    wrU32 dst (off + 16) slot.MemoryType
    wrU32 dst (off + 20) slot.Length
    wrU64 dst (off + 24) slot.MmapCookie
    wrU64 dst (off + 32) slot.TimestampNs

let private handleIoctl (dev: VirtioMediaDevice) (sessionId: uint32) (ioctlCode: uint32) (req: byte[]) (reqOff: int) (reqLen: int) (resp: byte[]) : int =
    if not (isBackendLive dev) then
        dev.Telemetry.RejectedRevokedOps <- dev.Telemetry.RejectedRevokedOps + 1L
        handleBackendRevoked dev
        wrU32 resp 0 ERRNO_ENODEV
        8
    else
        match findSession dev sessionId with
        | None ->
            wrU32 resp 0 ERRNO_EINVAL
            8
        | Some s ->
            if ioctlCode = VIDIOC_QUERYCAP then
                if resp.Length < 8 + 64 then
                    wrU32 resp 0 ERRNO_EINVAL
                    8
                else
                    wrU32 resp 0 ERRNO_OK
                    let card, caps =
                        match dev.Backend with
                        | CaptureNode cam ->
                            cam.CardName, (V4L2_CAP_VIDEO_CAPTURE ||| V4L2_CAP_STREAMING)
                        | M2mCodecNode cod ->
                            cod.CardName, (V4L2_CAP_VIDEO_M2M_MPLANE ||| V4L2_CAP_STREAMING)
                    writeAsciiFixed resp (8 + 0) 16 "virtio-media"
                    writeAsciiFixed resp (8 + 16) 16 card
                    writeAsciiFixed resp (8 + 32) 16 "virtio:pci"
                    wrU32 resp (8 + 48) 0x00060C00u
                    wrU32 resp (8 + 52) (caps ||| V4L2_CAP_DEVICE_CAPS)
                    wrU32 resp (8 + 56) caps
                    wrU32 resp (8 + 60) 0u
                    72

            elif ioctlCode = VIDIOC_ENUM_FMT then
                if reqLen < 8 || resp.Length < 8 + 32 then
                    wrU32 resp 0 ERRNO_EINVAL
                    8
                else
                    let idx = int (rdU32 req (reqOff + 0))
                    let bufType = rdU32 req (reqOff + 4)
                    let fmtOpt =
                        match dev.Backend with
                        | CaptureNode cam ->
                            if bufType = V4L2_BUF_TYPE_VIDEO_CAPTURE && idx = 0 then
                                Some (0u, cam.FormatFourcc, "Camera/1")
                            else None
                        | M2mCodecNode cod ->
                            if bufType = V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE || bufType = V4L2_BUF_TYPE_VIDEO_OUTPUT then
                                let candidates = ResizeArray<uint32 * uint32 * string>()
                                if (cod.AllowedModesMask &&& MODE_MASK_DECODE) <> 0 then
                                    if (cod.AllowedCodecsMask &&& CODEC_MASK_H264) <> 0 then candidates.Add (V4L2_FMT_FLAG_COMPRESSED, V4L2_PIX_FMT_H264, "H.264")
                                    if (cod.AllowedCodecsMask &&& CODEC_MASK_HEVC) <> 0 then candidates.Add (V4L2_FMT_FLAG_COMPRESSED, V4L2_PIX_FMT_HEVC, "HEVC")
                                    if (cod.AllowedCodecsMask &&& CODEC_MASK_VP9) <> 0 then candidates.Add (V4L2_FMT_FLAG_COMPRESSED, V4L2_PIX_FMT_VP9, "VP9")
                                    if (cod.AllowedCodecsMask &&& CODEC_MASK_AV1) <> 0 then candidates.Add (V4L2_FMT_FLAG_COMPRESSED, V4L2_PIX_FMT_AV1, "AV1")
                                if (cod.AllowedModesMask &&& MODE_MASK_ENCODE) <> 0 then
                                    candidates.Add (0u, V4L2_PIX_FMT_NV12, "NV12")
                                if idx >= 0 && idx < candidates.Count then Some candidates.[idx] else None
                            elif bufType = V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE || bufType = V4L2_BUF_TYPE_VIDEO_CAPTURE then
                                let candidates = ResizeArray<uint32 * uint32 * string>()
                                if (cod.AllowedModesMask &&& MODE_MASK_DECODE) <> 0 then
                                    candidates.Add (0u, V4L2_PIX_FMT_NV12, "NV12")
                                    candidates.Add (0u, V4L2_PIX_FMT_P010, "P010")
                                if (cod.AllowedModesMask &&& MODE_MASK_ENCODE) <> 0 then
                                    if (cod.AllowedCodecsMask &&& CODEC_MASK_H264) <> 0 then candidates.Add (V4L2_FMT_FLAG_COMPRESSED, V4L2_PIX_FMT_H264, "H.264")
                                    if (cod.AllowedCodecsMask &&& CODEC_MASK_HEVC) <> 0 then candidates.Add (V4L2_FMT_FLAG_COMPRESSED, V4L2_PIX_FMT_HEVC, "HEVC")
                                if idx >= 0 && idx < candidates.Count then Some candidates.[idx] else None
                            else None
                    match fmtOpt with
                    | None ->
                        wrU32 resp 0 ERRNO_EINVAL
                        8
                    | Some (flags, fcc, desc) ->
                        wrU32 resp 0 ERRNO_OK
                        wrU32 resp (8 + 0) (uint32 idx)
                        wrU32 resp (8 + 4) bufType
                        wrU32 resp (8 + 8) flags
                        wrU32 resp (8 + 12) fcc
                        writeAsciiFixed resp (8 + 16) 16 desc
                        40

            elif ioctlCode = VIDIOC_G_FMT then
                if reqLen < 4 || resp.Length < 8 + 40 then
                    wrU32 resp 0 ERRNO_EINVAL
                    8
                else
                    let bufType = rdU32 req (reqOff + 0)
                    match selectSessionQueue dev s bufType with
                    | None ->
                        wrU32 resp 0 ERRNO_EINVAL
                        8
                    | Some q ->
                        wrU32 resp 0 ERRNO_OK
                        writeFmtPayload resp 8 q
                        48

            elif ioctlCode = VIDIOC_S_FMT || ioctlCode = VIDIOC_TRY_FMT then
                if reqLen < 16 || resp.Length < 8 + 40 then
                    wrU32 resp 0 ERRNO_EINVAL
                    8
                else
                    let bufType = rdU32 req (reqOff + 0)
                    let reqW = int (rdU32 req (reqOff + 4))
                    let reqH = int (rdU32 req (reqOff + 8))
                    let reqFcc = rdU32 req (reqOff + 12)
                    match selectSessionQueue dev s bufType with
                    | None ->
                        wrU32 resp 0 ERRNO_EINVAL
                        8
                    | Some q ->
                        if q.Streaming && ioctlCode = VIDIOC_S_FMT then
                            wrU32 resp 0 ERRNO_EBUSY
                            8
                        else
                            match dev.Backend with
                            | CaptureNode cam ->
                                if reqFcc <> cam.FormatFourcc then
                                    wrU32 resp 0 ERRNO_EINVAL
                                    8
                                else
                                    if ioctlCode = VIDIOC_S_FMT then
                                        q.Width <- cam.Width
                                        q.Height <- cam.Height
                                        q.Fourcc <- cam.FormatFourcc
                                        q.SizeImage <- cam.SlotBytes
                                    wrU32 resp 0 ERRNO_OK
                                    writeFmtPayload resp 8 q
                                    48
                            | M2mCodecNode cod ->
                                if reqW < 16 || reqH < 16 || reqW > cod.MaxWidth || reqH > cod.MaxHeight then
                                    dev.Telemetry.RejectedQuotaOps <- dev.Telemetry.RejectedQuotaOps + 1L
                                    wrU32 resp 0 ERRNO_EINVAL
                                    8
                                else
                                    let validFmt =
                                        match codecOfFourcc reqFcc with
                                        | Some c ->
                                            if (cod.AllowedCodecsMask &&& codecMaskBit c) = 0 then None
                                            else
                                                let bsCap = int (pageAlign64 (int64 (min cod.MaxBitstreamBytes 65536)))
                                                Some (bsCap, bsCap, 1, 0, 0)
                                        | None ->
                                            match pixelFormatOfFourcc reqFcc with
                                            | Some pf ->
                                                let struct (yStr, uvOff, uvStr, total) = surfaceLayout pf reqW reqH
                                                Some (yStr, total, 2, uvStr, total - uvOff)
                                            | None -> None
                                    match validFmt with
                                    | None ->
                                        dev.Telemetry.RejectedQuotaOps <- dev.Telemetry.RejectedQuotaOps + 1L
                                        wrU32 resp 0 ERRNO_EINVAL
                                        8
                                    | Some (bpl, sz, planes, p1Bpl, p1Sz) ->
                                        if ioctlCode = VIDIOC_S_FMT then
                                            q.Width <- reqW
                                            q.Height <- reqH
                                            q.Fourcc <- reqFcc
                                            q.BytesPerLine <- bpl
                                            q.SizeImage <- sz
                                            q.NumPlanes <- planes
                                            q.Plane1BytesPerLine <- p1Bpl
                                            q.Plane1SizeImage <- p1Sz
                                            wrU32 resp 0 ERRNO_OK
                                            writeFmtPayload resp 8 q
                                            48
                                        else
                                            let tmp = makeQueueState bufType reqFcc reqW reqH bpl sz planes p1Bpl p1Sz
                                            wrU32 resp 0 ERRNO_OK
                                            writeFmtPayload resp 8 tmp
                                            48

            elif ioctlCode = VIDIOC_REQBUFS then
                if reqLen < 12 || resp.Length < 8 + 16 then
                    wrU32 resp 0 ERRNO_EINVAL
                    8
                else
                    let reqCount = int (rdU32 req (reqOff + 0))
                    let bufType = rdU32 req (reqOff + 4)
                    let memory = rdU32 req (reqOff + 8)
                    if memory <> V4L2_MEMORY_MMAP && memory <> V4L2_MEMORY_DMABUF then
                        wrU32 resp 0 ERRNO_EINVAL
                        8
                    else
                        match selectSessionQueue dev s bufType with
                        | None ->
                            wrU32 resp 0 ERRNO_EINVAL
                            8
                        | Some q ->
                            if q.Streaming then
                                wrU32 resp 0 ERRNO_EBUSY
                                8
                            elif reqCount = 0 then
                                clearQueueBuffers dev s q
                                wrU32 resp 0 ERRNO_OK
                                wrU32 resp (8 + 0) 0u
                                wrU32 resp (8 + 4) bufType
                                wrU32 resp (8 + 8) memory
                                wrU32 resp (8 + 12) 0u
                                24
                            else
                                let maxAllowed =
                                    match dev.Backend with
                                    | CaptureNode cam -> cam.MaxBuffers
                                    | M2mCodecNode cod -> cod.MaxBuffers
                                if reqCount < 0 || reqCount > maxAllowed then
                                    dev.Telemetry.RejectedQuotaOps <- dev.Telemetry.RejectedQuotaOps + 1L
                                    wrU32 resp 0 ERRNO_ENOSPC
                                    8
                                else
                                    clearQueueBuffers dev s q
                                    q.MemoryType <- memory
                                    match dev.Backend with
                                    | CaptureNode cam ->
                                        let mutable errNo = ERRNO_OK
                                        let mutable idx = 0
                                        while idx < reqCount && errNo = ERRNO_OK do
                                            match cam.GetSlotRegion idx with
                                            | Err Revoked ->
                                                handleBackendRevoked dev
                                                errNo <- ERRNO_ENODEV
                                            | Err _ -> errNo <- ERRNO_ENOMEM
                                            | Ok slotReg ->
                                                // Attenuate camera region strictly to ReadOnly + MapGuest for guest!
                                                match MemRegionCap.attenuateRights slotReg rightsGuestMapRo with
                                                | MemResult.Err _ ->
                                                    MemRegionCap.release slotReg
                                                    errNo <- ERRNO_EACCES
                                                | MemResult.Ok roReg ->
                                                    MemRegionCap.release slotReg
                                                    let slot : MediaBufferSlot = {
                                                        Index = uint32 idx
                                                        BufType = q.BufType
                                                        MemoryType = memory
                                                        MmapCookie = makeCookie s.SessionId q.BufType (uint32 idx)
                                                        Length = uint32 roReg.Length
                                                        Mapped = false
                                                        ShmOffset = 0UL
                                                        Queued = false
                                                        Done = false
                                                        BytesUsed = 0u
                                                        Flags = 0u
                                                        TimestampNs = 0UL
                                                        Region = Some roReg
                                                        CodecSlab = None
                                                        ActiveLease = None
                                                    }
                                                    q.Buffers.Add slot
                                                    idx <- idx + 1
                                        if errNo <> ERRNO_OK then
                                            clearQueueBuffers dev s q
                                            wrU32 resp 0 errNo
                                            8
                                        else
                                            wrU32 resp 0 ERRNO_OK
                                            wrU32 resp (8 + 0) (uint32 q.Buffers.Count)
                                            wrU32 resp (8 + 4) bufType
                                            wrU32 resp (8 + 8) memory
                                            wrU32 resp (8 + 12) 0x00000001u
                                            24
                                    | M2mCodecNode cod ->
                                        let openErr = ensureCodecSessionOpen dev cod s reqCount
                                        if openErr <> ERRNO_OK then
                                            wrU32 resp 0 openErr
                                            8
                                        else
                                            let isOutput = (q.BufType = s.OutputQueue.BufType)
                                            let isDecodeCapture = (s.CodecMode = Decode && not isOutput)
                                            let slabBytes = int (pageAlign64 (int64 q.SizeImage))
                                            let mutable errNo = ERRNO_OK
                                            let mutable idx = 0
                                            while idx < reqCount && errNo = ERRNO_OK do
                                                match cod.AllocZeroCopySlab s.CodecSessionId slabBytes isOutput with
                                                | Err Revoked ->
                                                    handleBackendRevoked dev
                                                    errNo <- ERRNO_ENODEV
                                                | Err QuotaExceeded ->
                                                    dev.Telemetry.RejectedQuotaOps <- dev.Telemetry.RejectedQuotaOps + 1L
                                                    errNo <- ERRNO_ENOSPC
                                                | Err _ -> errNo <- ERRNO_ENOMEM
                                                | Ok slab ->
                                                    match registerOffHeapBuffer cod.Broker s.CodecSessionId slab.Handle slab.Kva slab.Paddr slab.Dma slab.GpuVa slab.CapacityBytes with
                                                    | CodecErr SessionRevoked ->
                                                        MemRegionCap.release slab.Region
                                                        handleBackendRevoked dev
                                                        errNo <- ERRNO_ENODEV
                                                    | CodecErr _ ->
                                                        MemRegionCap.release slab.Region
                                                        errNo <- ERRNO_ENOMEM
                                                    | CodecOk bufRef ->
                                                        let attachOk =
                                                            if isDecodeCapture then
                                                                match attachDpbSurface cod.Broker s.CodecSessionId bufRef with
                                                                | CodecOk _ -> true
                                                                | CodecErr _ -> false
                                                            else true
                                                        if not attachOk then
                                                            MemRegionCap.release slab.Region
                                                            dev.Telemetry.RejectedQuotaOps <- dev.Telemetry.RejectedQuotaOps + 1L
                                                            errNo <- ERRNO_ENOSPC
                                                        else
                                                            let slot : MediaBufferSlot = {
                                                                Index = uint32 idx
                                                                BufType = q.BufType
                                                                MemoryType = memory
                                                                MmapCookie = makeCookie s.SessionId q.BufType (uint32 idx)
                                                                Length = uint32 slab.Region.Length
                                                                Mapped = false
                                                                ShmOffset = 0UL
                                                                Queued = false
                                                                Done = false
                                                                BytesUsed = 0u
                                                                Flags = 0u
                                                                TimestampNs = 0UL
                                                                Region = None
                                                                CodecSlab = Some slab
                                                                ActiveLease = None
                                                            }
                                                            q.Buffers.Add slot
                                                            idx <- idx + 1
                                            if errNo <> ERRNO_OK then
                                                clearQueueBuffers dev s q
                                                wrU32 resp 0 errNo
                                                8
                                            else
                                                wrU32 resp 0 ERRNO_OK
                                                wrU32 resp (8 + 0) (uint32 q.Buffers.Count)
                                                wrU32 resp (8 + 4) bufType
                                                wrU32 resp (8 + 8) memory
                                                wrU32 resp (8 + 12) 0x00000001u
                                                24

            elif ioctlCode = VIDIOC_QUERYBUF then
                if reqLen < 8 || resp.Length < 8 + 40 then
                    wrU32 resp 0 ERRNO_EINVAL
                    8
                else
                    let idx = int (rdU32 req (reqOff + 0))
                    let bufType = rdU32 req (reqOff + 4)
                    match selectSessionQueue dev s bufType with
                    | None ->
                        wrU32 resp 0 ERRNO_EINVAL
                        8
                    | Some q ->
                        if idx < 0 || idx >= q.Buffers.Count then
                            wrU32 resp 0 ERRNO_EINVAL
                            8
                        else
                            wrU32 resp 0 ERRNO_OK
                            writeBufPayload resp 8 q.Buffers.[idx]
                            48

            elif ioctlCode = VIDIOC_QBUF then
                if reqLen < 40 || resp.Length < 8 + 40 then
                    wrU32 resp 0 ERRNO_EINVAL
                    8
                else
                    let idx = int (rdU32 req (reqOff + 0))
                    let bufType = rdU32 req (reqOff + 4)
                    let bytesUsed = rdU32 req (reqOff + 8)
                    let tsNs = rdU64 req (reqOff + 32)
                    match selectSessionQueue dev s bufType with
                    | None ->
                        wrU32 resp 0 ERRNO_EINVAL
                        8
                    | Some q ->
                        if idx < 0 || idx >= q.Buffers.Count then
                            wrU32 resp 0 ERRNO_EINVAL
                            8
                        else
                            let slot = q.Buffers.[idx]
                            if slot.Queued then
                                wrU32 resp 0 ERRNO_EINVAL
                                8
                            elif bytesUsed > slot.Length then
                                dev.Telemetry.RejectedQuotaOps <- dev.Telemetry.RejectedQuotaOps + 1L
                                wrU32 resp 0 ERRNO_EINVAL
                                8
                            else
                                // If returning a previously decoded DPB capture buffer, release its lease cleanly!
                                match slot.ActiveLease with
                                | Some lease ->
                                    slot.ActiveLease <- None
                                    match dev.Backend with
                                    | M2mCodecNode cod ->
                                        releaseDecodedLease cod.Broker s.CodecSessionId lease.LeaseId lease.Generation |> ignore
                                    | CaptureNode _ -> ()
                                | None -> ()
                                slot.Queued <- true
                                slot.Done <- false
                                slot.BytesUsed <- bytesUsed
                                slot.TimestampNs <- tsNs
                                slot.Flags <- (if slot.Mapped then V4L2_BUF_FLAG_MAPPED else 0u) ||| V4L2_BUF_FLAG_QUEUED
                                q.QueuedOrder.Add idx
                                wrU32 resp 0 ERRNO_OK
                                writeBufPayload resp 8 slot
                                match dev.Backend with
                                | M2mCodecNode cod -> tryRunM2mStep dev cod s
                                | CaptureNode _ -> ()
                                48

            elif ioctlCode = VIDIOC_STREAMON then
                if reqLen < 4 then
                    wrU32 resp 0 ERRNO_EINVAL
                    8
                else
                    let bufType = rdU32 req (reqOff + 0)
                    match selectSessionQueue dev s bufType with
                    | None ->
                        wrU32 resp 0 ERRNO_EINVAL
                        8
                    | Some q ->
                        if q.Buffers.Count = 0 then
                            wrU32 resp 0 ERRNO_EINVAL
                            8
                        else
                            q.Streaming <- true
                            match dev.Backend with
                            | M2mCodecNode cod -> tryRunM2mStep dev cod s
                            | CaptureNode _ -> ()
                            wrU32 resp 0 ERRNO_OK
                            8

            elif ioctlCode = VIDIOC_STREAMOFF then
                if reqLen < 4 then
                    wrU32 resp 0 ERRNO_EINVAL
                    8
                else
                    let bufType = rdU32 req (reqOff + 0)
                    match selectSessionQueue dev s bufType with
                    | None ->
                        wrU32 resp 0 ERRNO_EINVAL
                        8
                    | Some q ->
                        q.Streaming <- false
                        q.QueuedOrder.Clear ()
                        let mutable i = 0
                        while i < q.Buffers.Count do
                            q.Buffers.[i].Queued <- false
                            q.Buffers.[i].Flags <- if q.Buffers.[i].Mapped then V4L2_BUF_FLAG_MAPPED else 0u
                            i <- i + 1
                        wrU32 resp 0 ERRNO_OK
                        8

            else
                wrU32 resp 0 ERRNO_ENOTTY
                8

// ============================================================================
// CMD_MMAP / CMD_MUNMAP (Zero-Copy Guest SHM BAR Mapping via ShmWindowCap)
// ============================================================================

let private findSlotByCookie (s: MediaSession) (cookie: uint64) : MediaBufferSlot option =
    let mutable found = None
    let mutable i = 0
    while i < s.CaptureQueue.Buffers.Count && found.IsNone do
        if s.CaptureQueue.Buffers.[i].MmapCookie = cookie then found <- Some s.CaptureQueue.Buffers.[i]
        i <- i + 1
    let mutable j = 0
    while j < s.OutputQueue.Buffers.Count && found.IsNone do
        if s.OutputQueue.Buffers.[j].MmapCookie = cookie then found <- Some s.OutputQueue.Buffers.[j]
        j <- j + 1
    found

let private handleMmap (dev: VirtioMediaDevice) (sessionId: uint32) (flags: uint32) (cookie: uint64) (resp: byte[]) : int =
    if not (isBackendLive dev) then
        dev.Telemetry.RejectedRevokedOps <- dev.Telemetry.RejectedRevokedOps + 1L
        handleBackendRevoked dev
        wrU32 resp 0 ERRNO_ENODEV
        8
    else
        match dev.SlotCap.ShmWindow, findSession dev sessionId with
        | None, _ ->
            wrU32 resp 0 ERRNO_ENODEV
            8
        | _, None ->
            wrU32 resp 0 ERRNO_EINVAL
            8
        | Some win, Some s ->
            match findSlotByCookie s cookie with
            | None ->
                // Foreign or invalid cookie rejected fail-closed!
                wrU32 resp 0 ERRNO_EACCES
                8
            | Some slot ->
                if slot.Mapped then
                    wrU32 resp 0 ERRNO_OK
                    wrU64 resp 8 slot.ShmOffset
                    wrU64 resp 16 (uint64 slot.Length)
                    24
                else
                    let baseRegOpt =
                        match slot.Region, slot.CodecSlab with
                        | Some r, _ -> Some r
                        | None, Some sl -> Some sl.Region
                        | None, None -> None
                    match baseRegOpt with
                    | None ->
                        wrU32 resp 0 ERRNO_ENOMEM
                        8
                    | Some reg ->
                        // Enforce guest write-permission attenuation: if guest requests RW on a RO region, reject!
                        if (flags &&& VIRTIO_MEDIA_MMAP_FLAG_RW) <> 0u && not reg.Rights.Write then
                            dev.Telemetry.RejectedQuotaOps <- dev.Telemetry.RejectedQuotaOps + 1L
                            wrU32 resp 0 ERRNO_EACCES
                            8
                        else
                            let winOff = dev.NextShmCursor
                            let alignedLen = pageAlign64 reg.Length
                            if winOff + alignedLen > int64 win.MaxBytes then
                                dev.Telemetry.RejectedQuotaOps <- dev.Telemetry.RejectedQuotaOps + 1L
                                wrU32 resp 0 ERRNO_ENOSPC
                                8
                            else
                                match shmMap win winOff reg with
                                | Err Revoked ->
                                    handleBackendRevoked dev
                                    wrU32 resp 0 ERRNO_ENODEV
                                    8
                                | Err OutOfBounds | Err Overlap ->
                                    dev.Telemetry.RejectedQuotaOps <- dev.Telemetry.RejectedQuotaOps + 1L
                                    wrU32 resp 0 ERRNO_ENOSPC
                                    8
                                | Err MissingRight | Err Denied ->
                                    wrU32 resp 0 ERRNO_EACCES
                                    8
                                | Err _ ->
                                    wrU32 resp 0 ERRNO_ENOMEM
                                    8
                                | Ok _mappedGpa ->
                                    dev.NextShmCursor <- winOff + alignedLen
                                    slot.Mapped <- true
                                    slot.ShmOffset <- uint64 winOff
                                    slot.Flags <- slot.Flags ||| V4L2_BUF_FLAG_MAPPED
                                    dev.Telemetry.ShmMapsSucceeded <- dev.Telemetry.ShmMapsSucceeded + 1L
                                    wrU32 resp 0 ERRNO_OK
                                    wrU64 resp 8 slot.ShmOffset
                                    wrU64 resp 16 (uint64 reg.Length)
                                    24

let private handleMunmap (dev: VirtioMediaDevice) (driverOffset: uint64) (resp: byte[]) : int =
    let mutable foundSlot : MediaBufferSlot option = None
    let mutable i = 0
    while i < dev.Sessions.Count && foundSlot.IsNone do
        let s = dev.Sessions.[i]
        if s.Active then
            let mutable j = 0
            while j < s.CaptureQueue.Buffers.Count && foundSlot.IsNone do
                let sl = s.CaptureQueue.Buffers.[j]
                if sl.Mapped && sl.ShmOffset = driverOffset then foundSlot <- Some sl
                j <- j + 1
            let mutable k = 0
            while k < s.OutputQueue.Buffers.Count && foundSlot.IsNone do
                let sl = s.OutputQueue.Buffers.[k]
                if sl.Mapped && sl.ShmOffset = driverOffset then foundSlot <- Some sl
                k <- k + 1
        i <- i + 1
    match foundSlot with
    | None ->
        wrU32 resp 0 ERRNO_EINVAL
        8
    | Some slot ->
        unmapSlotShm dev slot
        slot.Flags <- slot.Flags &&& ~~~V4L2_BUF_FLAG_MAPPED
        wrU32 resp 0 ERRNO_OK
        8

// ============================================================================
// Command Queue (Queue 0) & Event Queue (Queue 1) Dispatch
// ============================================================================

let private handleCommandBuffer (dev: VirtioMediaDevice) (req: byte[]) (respCap: int) : byte[] * int =
    let respLen = if respCap < 8 then 8 else respCap
    let resp = Array.zeroCreate<byte> respLen
    if req.Length < 8 then
        wrU32 resp 0 ERRNO_EINVAL
        resp, 8
    else
        let cmd = rdU32 req 0
        if cmd = VIRTIO_MEDIA_CMD_OPEN then
            if not (isBackendLive dev) then
                dev.Telemetry.RejectedRevokedOps <- dev.Telemetry.RejectedRevokedOps + 1L
                handleBackendRevoked dev
                wrU32 resp 0 ERRNO_ENODEV
                resp, 8
            else
                let mutable activeCount = 0
                for i = 0 to dev.Sessions.Count - 1 do
                    if dev.Sessions.[i].Active then activeCount <- activeCount + 1
                if activeCount >= MAX_MEDIA_SESSIONS || respLen < 16 then
                    dev.Telemetry.RejectedQuotaOps <- dev.Telemetry.RejectedQuotaOps + 1L
                    wrU32 resp 0 ERRNO_ENOSPC
                    resp, 8
                else
                    let sid = dev.NextSessionId
                    dev.NextSessionId <- sid + 1u
                    let outQ, capQ =
                        match dev.Backend with
                        | CaptureNode cam ->
                            let emptyOut = makeQueueState V4L2_BUF_TYPE_VIDEO_OUTPUT 0u 0 0 0 0 0 0 0
                            let bpl = cam.Width * 2
                            let cap = makeQueueState V4L2_BUF_TYPE_VIDEO_CAPTURE cam.FormatFourcc cam.Width cam.Height bpl cam.SlotBytes 1 0 0
                            emptyOut, cap
                        | M2mCodecNode cod ->
                            let defW = min 1920 cod.MaxWidth
                            let defH = min 1080 cod.MaxHeight
                            let bsCap = int (pageAlign64 (int64 (min cod.MaxBitstreamBytes 65536)))
                            let struct (yStr, uvOff, uvStr, total) = surfaceLayout Nv12 defW defH
                            let out = makeQueueState V4L2_BUF_TYPE_VIDEO_OUTPUT_MPLANE V4L2_PIX_FMT_H264 defW defH bsCap bsCap 1 0 0
                            let cap = makeQueueState V4L2_BUF_TYPE_VIDEO_CAPTURE_MPLANE V4L2_PIX_FMT_NV12 defW defH yStr total 2 uvStr (total - uvOff)
                            out, cap
                    let session : MediaSession = {
                        SessionId = sid
                        Active = true
                        Revoked = false
                        CodecSessionId = 0
                        CodecMode = Decode
                        CodecId = H264
                        PixelFmt = Nv12
                        OutputQueue = outQ
                        CaptureQueue = capQ
                    }
                    dev.Sessions.Add session
                    wrU32 resp 0 ERRNO_OK
                    wrU32 resp 8 sid
                    wrU32 resp 12 0u
                    resp, 16

        elif cmd = VIRTIO_MEDIA_CMD_CLOSE then
            if req.Length < 12 then
                wrU32 resp 0 ERRNO_EINVAL
                resp, 8
            else
                let sid = rdU32 req 8
                match findSession dev sid with
                | None ->
                    wrU32 resp 0 ERRNO_EINVAL
                    resp, 8
                | Some s ->
                    teardownSessionInternal dev s false
                    wrU32 resp 0 ERRNO_OK
                    resp, 8

        elif cmd = VIRTIO_MEDIA_CMD_IOCTL then
            if req.Length < 16 then
                wrU32 resp 0 ERRNO_EINVAL
                resp, 8
            else
                let sid = rdU32 req 8
                let code = rdU32 req 12
                let written = handleIoctl dev sid code req 16 (req.Length - 16) resp
                resp, written

        elif cmd = VIRTIO_MEDIA_CMD_MMAP then
            if req.Length < 24 || respLen < 24 then
                wrU32 resp 0 ERRNO_EINVAL
                resp, 8
            else
                let sid = rdU32 req 8
                let flags = rdU32 req 12
                let cookie = rdU64 req 16
                let written = handleMmap dev sid flags cookie resp
                resp, written

        elif cmd = VIRTIO_MEDIA_CMD_MUNMAP then
            if req.Length < 16 then
                wrU32 resp 0 ERRNO_EINVAL
                resp, 8
            else
                let driverOffset = rdU64 req 8
                let written = handleMunmap dev driverOffset resp
                resp, written

        else
            wrU32 resp 0 ERRNO_EINVAL
            resp, 8

let private processCommandChain (dev: VirtioMediaDevice) (dma: DmaViewCap) (chain: VirtqChain) : VirtioDeviceResponse =
    if not (dmaIsLive dma) then DeviceFailed "dma view revoked"
    else
        // Gather read-only request descriptors and calculate writable response capacity.
        let mutable reqTotal = 0
        let mutable respTotal = 0
        for b in chain.Buffers do
            if b.Writable then respTotal <- respTotal + int b.Len
            else reqTotal <- reqTotal + int b.Len
        if reqTotal < 8 || reqTotal > 4096 || respTotal < 8 || respTotal > 4096 then
            UsedBytes 0u
        else
            let reqBuf = Array.zeroCreate<byte> reqTotal
            let mutable rOff = 0
            let mutable rdOk = true
            for b in chain.Buffers do
                if not b.Writable && rdOk then
                    match dmaRead dma b.Gpa reqBuf rOff (int b.Len) with
                    | Ok () -> rOff <- rOff + int b.Len
                    | Err _ -> rdOk <- false
            if not rdOk then DeviceFailed "dma read error on commandq"
            else
                let respBuf, written = handleCommandBuffer dev reqBuf respTotal
                let mutable wPos = 0
                let mutable wrOk = true
                for b in chain.Buffers do
                    if b.Writable && wrOk && wPos < written then
                        let chunk = min (written - wPos) (int b.Len)
                        match dmaWrite dma b.Gpa respBuf wPos chunk with
                        | Ok () -> wPos <- wPos + chunk
                        | Err _ -> wrOk <- false
                if not wrOk then DeviceFailed "dma write error on commandq"
                else UsedBytes (uint32 wPos)

let private processEventChain (dev: VirtioMediaDevice) (dma: DmaViewCap) (chain: VirtqChain) : VirtioDeviceResponse =
    if not (dmaIsLive dma) then DeviceFailed "dma view revoked"
    elif dev.PendingEvents.Count = 0 then UsedBytes 0u
    else
        let ev = dev.PendingEvents.[0]
        dev.PendingEvents.RemoveAt 0
        let mutable wPos = 0
        let mutable wrOk = true
        for b in chain.Buffers do
            if b.Writable && wrOk && wPos < ev.Length then
                let chunk = min (ev.Length - wPos) (int b.Len)
                match dmaWrite dma b.Gpa ev wPos chunk with
                | Ok () -> wPos <- wPos + chunk
                | Err _ -> wrOk <- false
        if not wrOk then DeviceFailed "dma write error on eventq"
        else UsedBytes (uint32 wPos)

// ============================================================================
// Device Construction, Transport Attachment & Non-Special PciDeviceFactory
// ============================================================================

let private buildConfigBytes (backend: MediaNodeBackend) : byte[] =
    let cfg = Array.zeroCreate<byte> VIRTIO_MEDIA_CONFIG_SIZE
    let caps, card =
        match backend with
        | CaptureNode cam ->
            (V4L2_CAP_VIDEO_CAPTURE ||| V4L2_CAP_STREAMING), cam.CardName
        | M2mCodecNode cod ->
            (V4L2_CAP_VIDEO_M2M_MPLANE ||| V4L2_CAP_STREAMING), cod.CardName
    wrU32 cfg 0 caps
    wrU32 cfg 4 VIRTIO_MEDIA_TYPE_VIDEO
    writeAsciiFixed cfg 8 32 card
    cfg

let private readConfigU64 (cfg: byte[]) (off: int) (size: int) : uint64 =
    let mutable v = 0UL
    let mutable i = 0
    while i < size && off + i < cfg.Length do
        v <- v ||| (uint64 cfg.[off + i] <<< (i * 8))
        i <- i + 1
    v

let private resetAllSessions (dev: VirtioMediaDevice) : unit =
    let mutable i = 0
    while i < dev.Sessions.Count do
        teardownSessionInternal dev dev.Sessions.[i] false
        i <- i + 1
    dev.Sessions.Clear ()
    dev.PendingEvents.Clear ()
    dev.NextShmCursor <- 0L

/// Bind a virtio-media device strictly to PciSlotCap (with ShmWindowCap) +
/// either a Powerbox-gated CameraCap or an attenuated VideoCodecCap.
let attachToSlot
    (backend: MediaNodeBackend)
    (slotCap: PciSlotCap)
    (vectorIrqs: IrqInjectCap[])
    (bar0Base: int64)
    : HvCapResult<VirtioMediaDevice * VirtioPciTransport> =
    if not (pciSlotIsLive slotCap) then Err Revoked
    else
        match slotCap.ShmWindow with
        | None -> Err MissingRight // virtio-media requires ShmWindowCap for zero-copy MMAP/DMABUF
        | Some win when not (shmWindowIsLive win) -> Err Revoked
        | Some win ->
            let backendRevNode =
                match backend with
                | CaptureNode cam -> cam.RevNode
                | M2mCodecNode cod -> cod.RevNode
            if not (isNodeLive backendRevNode) then Err Revoked
            else
                let dev : VirtioMediaDevice = {
                    Backend = backend
                    SlotCap = slotCap
                    ConfigBytes = buildConfigBytes backend
                    Sessions = ResizeArray<MediaSession>()
                    PendingEvents = ResizeArray<byte[]>()
                    Telemetry = {
                        BitstreamCopies = 0L
                        PixelCopies = 0L
                        FramesCaptured = 0L
                        FramesDecoded = 0L
                        FramesEncoded = 0L
                        ShmMapsSucceeded = 0L
                        ShmUnmapsSucceeded = 0L
                        RevocationEventsEmitted = 0L
                        RejectedQuotaOps = 0L
                        RejectedRevokedOps = 0L
                    }
                    NextSessionId = 1u
                    NextShmCursor = 0L
                    BackendRevoked = false
                }
                match registerRevocationHook backendRevNode (fun () -> handleBackendRevoked dev) with
                | MemResult.Err e -> Err (mapMemError e)
                | MemResult.Ok () ->
                    let spec : VirtioDeviceSpec = {
                        VirtioDeviceId = VIRTIO_ID_MEDIA
                        PciClassCode = VIRTIO_MEDIA_PCI_CLASS
                        DeviceFeatures = VIRTIO_F_VERSION_1
                        QueueSizes = [| VIRTIO_MEDIA_QUEUE_MAX; VIRTIO_MEDIA_QUEUE_MAX |]
                        ConfigSpaceSize = VIRTIO_MEDIA_CONFIG_SIZE
                        ShmRegions = [| { ShmId = VIRTIO_MEDIA_SHM_ID; Offset = 0L; Length = int64 win.MaxBytes } |]
                        Handle = fun req ->
                            match req with
                            | Reset ->
                                resetAllSessions dev
                                Ack
                            | FeaturesNegotiated _ -> Ack
                            | ConfigRead (off, sz) -> ConfigValue (readConfigU64 dev.ConfigBytes off sz)
                            | ConfigWrite _ -> Ack
                            | QueueNotify (0, chain, dma, _) -> processCommandChain dev dma chain
                            | QueueNotify (1, chain, dma, _) -> processEventChain dev dma chain
                            | QueueNotify _ -> DeviceFailed "invalid virtio-media queue"
                            | ShmMapRequest (shmId, off, region) ->
                                if shmId <> VIRTIO_MEDIA_SHM_ID then DeviceFailed "bad shm id"
                                elif not (isBackendLive dev) then DeviceFailed "backend revoked"
                                else
                                    match shmMap win off region with
                                    | Ok gpa -> ShmMapped gpa
                                    | Err _ -> DeviceFailed "shmMap denied"
                            | ShmUnmapRequest (shmId, off) ->
                                if shmId <> VIRTIO_MEDIA_SHM_ID then DeviceFailed "bad shm id"
                                else
                                    match shmUnmap win off with
                                    | Ok () -> Ack
                                    | Err _ -> DeviceFailed "shmUnmap failed"
                    }
                    match createTransport spec slotCap vectorIrqs bar0Base with
                    | Err e -> Err e
                    | Ok transport -> Ok (dev, transport)

/// Non-special PciDeviceFactory for VmSpec composition.
let makeFactory
    (name: string)
    (backend: MediaNodeBackend)
    (shmBarBytes: int64<bytes>)
    (onAttached: VirtioMediaDevice * VirtioPciTransport -> unit)
    : PciDeviceFactory =
    { Name = name
      Kind = VirtioMedia name
      NeedsShmBar = true
      ShmBarBytes = shmBarBytes
      Instantiate = fun slotCap ->
          match attachToSlot backend slotCap [| slotCap.Irq |] 0xD0020000L with
          | Err e -> Err e
          | Ok pair ->
              onAttached pair
              Ok () }

let activeSessionCount (dev: VirtioMediaDevice) : int =
    let mutable n = 0
    for i = 0 to dev.Sessions.Count - 1 do
        if dev.Sessions.[i].Active then n <- n + 1
    n

let pendingEventCount (dev: VirtioMediaDevice) : int =
    dev.PendingEvents.Count
