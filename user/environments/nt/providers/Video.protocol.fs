/// Native RBT-OS Zero-Copy Video Codec Protocol (Video/1).
///
/// Matches RBT-OS `[<Protocol>]` / `Wire` / `SharedBuffer` conventions:
/// - Capability authority (`VideoGrant`) is assigned strictly at wiring time and never
///   decoded from untrusted client packets (mirroring `Presentation.Grant`).
/// - Bulk compressed bitstreams & slice payloads travel exclusively as off-heap
///   `SharedBuffer` references (never copied onto the moving GC heap).
/// - Decoded / encode-input frames travel exclusively as opaque VRAM `GpuImage` leases
///   (zero CPU readback unless `VideoGrant.AllowCpuReadback = true`).
/// - Stateless slice decoding (`VCS-IR`) validates every surface reference as a bounded
///   session-local slot ID (`0 <= slot < MaxSurfaces`), never a raw address.
module Video

open Wire

// ---- Directions, Codecs, Pixel Formats & Status Codes -----------------------

module VideoDirection =
    [<Literal>]
    let Decode = 1
    [<Literal>]
    let Encode = 2
    [<Literal>]
    let Both = 3

module VideoCodec =
    [<Literal>]
    let H264 = 1
    [<Literal>]
    let HEVC = 2
    [<Literal>]
    let VP9 = 4
    [<Literal>]
    let AV1 = 8
    [<Literal>]
    let All = 15

module VideoPixelFormat =
    [<Literal>]
    let NV12 = 1
    [<Literal>]
    let P010 = 2
    [<Literal>]
    let RGBA8 = 3
    [<Literal>]
    let BGRA8 = 4

module VideoDrmFourcc =
    [<Literal>]
    let NV12 = 0x3231564E   // 'N','V','1','2'
    [<Literal>]
    let P010 = 0x30313050   // 'P','0','1','0'
    [<Literal>]
    let ABGR8888 = 0x34324241 // 'A','B','2','4' (RGBA8 in little-endian memory)
    [<Literal>]
    let ARGB8888 = 0x34325241 // 'A','R','2','4' (BGRA8 in little-endian memory)

module VideoBackend =
    [<Literal>]
    let Auto = 0
    [<Literal>]
    let Software = 1
    [<Literal>]
    let IntelVdenc = 2
    [<Literal>]
    let HostHardware = 3    // Intel ARL QuickSync (iHD_drv_video.so) / host VA-API
    [<Literal>]
    let VirtioVideo = 4     // Paravirtual guest->host Video/1 bridge (Waydroid hv-vmm / QEMU)
    [<Literal>]
    let VideoToolbox = 5    // macOS host hardware codec

module VideoFlags =
    [<Literal>]
    let None = 0
    [<Literal>]
    let Keyframe = 1
    [<Literal>]
    let EndOfStream = 2
    [<Literal>]
    let StatelessVcs = 4
    [<Literal>]
    let Protected = 8

module VideoStatus =
    [<Literal>]
    let Ok = 0
    [<Literal>]
    let Denied = -1
    [<Literal>]
    let InvalidArg = -2
    [<Literal>]
    let UnsupportedCodec = -3
    [<Literal>]
    let ResolutionExceeded = -4
    [<Literal>]
    let SurfaceQuotaExceeded = -5
    [<Literal>]
    let BitstreamTooLarge = -6
    [<Literal>]
    let ReadbackDenied = -7
    [<Literal>]
    let StatelessDenied = -8
    [<Literal>]
    let InvalidSession = -9
    [<Literal>]
    let Revoked = -10
    [<Literal>]
    let InvalidSlot = -11
    [<Literal>]
    let InvalidRefSlot = -12
    [<Literal>]
    let NoFrameReady = -13
    [<Literal>]
    let InvalidLease = -14
    [<Literal>]
    let OutOfMemory = -15
    [<Literal>]
    let DirectionDenied = -16

// ---- Capability Grant (Assigned at Wiring Time Only) ------------------------

/// Authority granted to a Video/1 client connection at wiring time.
/// Never deserialized from client messages.
type VideoGrant = {
    Directions: int
    Codecs: int
    MaxWidth: int
    MaxHeight: int
    MaxSurfaces: int
    MaxBitstreamBytes: int
    AllowCpuReadback: bool
    AllowStatelessSlice: bool
}

// ---- Zero-Copy VRAM Image Lease Descriptor ----------------------------------

/// Opaque VRAM-resident image lease issued by the Video/1 broker.
/// Consumed directly zero-copy by Render/1, EGL/GLES/Vulkan (`VaApi.fs`),
/// and D3D9 (`Dxva2.fs`) in the unified single heap without any CPU pixel copy.
[<Struct>]
type GpuImage = {
    LeaseId: int
    Generation: int
    SessionId: int
    SurfaceSlot: int
    Width: int
    Height: int
    PixelFormat: int
    StrideY: int
    StrideUV: int
    DrmFourcc: int
    DrmModifier: int64
    PtsUs: int64
    Flags: int
    Protected: bool
}

// ---- Protocol Payload Records -----------------------------------------------

type DecodeSpec = {
    Codec: int
    Profile: int
    Width: int
    Height: int
    PixelFormat: int
    SurfaceCount: int
    Backend: int
    Flags: int
}

type EncodeSpec = {
    Codec: int
    Profile: int
    Width: int
    Height: int
    PixelFormat: int
    FpsNum: int
    FpsDen: int
    BitrateKbps: int
    GopLength: int
    Qp: int
    Backend: int
    Flags: int
}

type BitstreamSubmit = {
    Sid: int
    PtsUs: int64
    Flags: int
    ByteLen: int
    Bitstream: SharedBuffer
}

type EncodeSubmit = {
    Sid: int
    PtsUs: int64
    Flags: int
    Dx: int
    Dy: int
    Dw: int
    Dh: int
    Frame: GpuImage
}

type ReadbackSpec = {
    Sid: int
    LeaseId: int
    Generation: int
    TargetBytes: int
    Target: SharedBuffer
}

// ---- Validated Stateless Slice Sub-Protocol (VCS-IR) ------------------------

type VcsSurfaceSpec = {
    Sid: int
    Slot: int
    Width: int
    Height: int
    PixelFormat: int
}

/// Validated stateless picture & slice parameters.
/// All DPB reference frames are expressed strictly as session-local slot IDs
/// (`RefSlot0..RefSlot3` for `0 .. NumRefSlots-1`), never raw addresses.
type VcsCodecParams = {
    Codec: int
    Profile: int
    PictureType: int     // 0 = I/IDR, 1 = P, 2 = B
    SliceType: int
    Width: int
    Height: int
    Qp: int
    Poc: int
    NumRefSlots: int     // 0..4
    RefSlot0: int
    RefSlot1: int
    RefSlot2: int
    RefSlot3: int
    Flags: int
}

type VcsPictureSubmit = {
    Sid: int
    TargetSlot: int
    PtsUs: int64
    Params: VcsCodecParams
    SliceByteLen: int
    SliceBuf: SharedBuffer
}

// ---- Video/1 Wire Protocol Unions -------------------------------------------

[<RequireQualifiedAccess; Protocol>]
type Request =
    // Bitstream Session API
    | [<WireId(1)>] OpenDecode of spec: DecodeSpec
    | [<WireId(2)>] OpenEncode of spec: EncodeSpec
    | [<WireId(3)>] SubmitBitstream of submit: BitstreamSubmit
    | [<WireId(4)>] AcquireDecodedFrame of sid: int
    | [<WireId(5)>] SubmitEncodeFrame of submit: EncodeSubmit
    | [<WireId(6)>] AcquireEncodedBitstream of sid: int
    | [<WireId(7)>] ReadbackFrame of spec: ReadbackSpec
    | [<WireId(8)>] Flush of sid: int
    | [<WireId(9)>] Close of sid: int
    // Validated Stateless Slice Sub-Protocol (VCS-IR)
    | [<WireId(10)>] VcsCreateSurface of spec: VcsSurfaceSpec
    | [<WireId(11)>] VcsSubmitPicture of submit: VcsPictureSubmit
    | [<WireId(12)>] VcsExportGpuImage of sid: int * slot: int
    | [<WireId(13)>] VcsDestroySurface of sid: int * slot: int
    // Lease lifecycle
    | [<WireId(14)>] ReleaseGpuImage of leaseId: int * generation: int

[<RequireQualifiedAccess; Protocol>]
type Response =
    | [<WireId(1)>] SessionOpened of sid: int * maxSurfaces: int * codec: int
    | [<WireId(2)>] Accepted of sid: int * seq: int
    | [<WireId(3)>] DecodedFrame of frame: GpuImage
    | [<WireId(4)>] EncodedPacket of sid: int * seq: int * ptsUs: int64 * flags: int * byteLen: int * packet: SharedBuffer
    | [<WireId(5)>] ReadbackCompleted of sid: int * bytesWritten: int
    | [<WireId(6)>] SurfaceCreated of sid: int * slot: int
    | [<WireId(7)>] ExportedImage of frame: GpuImage
    | [<WireId(8)>] Completed of sid: int
    | [<WireId(9)>] Failed of status: int

// ---- Pure Protocol & Capability Validation Helpers --------------------------

[<Literal>]
let MaxAbsDimension = 16384

[<Literal>]
let MaxVcsRefSlots = 4

/// True iff `codec` selects exactly one known codec bit.
let isSingleCodec (codec: int) : bool =
    codec = VideoCodec.H264
    || codec = VideoCodec.HEVC
    || codec = VideoCodec.VP9
    || codec = VideoCodec.AV1

let isValidPixelFormat (fmt: int) : bool =
    fmt = VideoPixelFormat.NV12
    || fmt = VideoPixelFormat.P010
    || fmt = VideoPixelFormat.RGBA8
    || fmt = VideoPixelFormat.BGRA8

let drmFourccForFormat (fmt: int) : int =
    match fmt with
    | VideoPixelFormat.NV12 -> VideoDrmFourcc.NV12
    | VideoPixelFormat.P010 -> VideoDrmFourcc.P010
    | VideoPixelFormat.RGBA8 -> VideoDrmFourcc.ABGR8888
    | VideoPixelFormat.BGRA8 -> VideoDrmFourcc.ARGB8888
    | _ -> 0

let alignUp (v: int) (align: int) : int =
    let rem = v % align
    if rem = 0 then v else v + (align - rem)

/// Overflow-safe aligned strides & total byte footprint for a video surface.
/// Returns (strideY, strideUV, totalBytes) or (0, 0, 0L) on invalid dimensions.
let surfaceLayout (width: int) (height: int) (fmt: int) : struct (int * int * int64) =
    if width <= 0 || height <= 0 || width > MaxAbsDimension || height > MaxAbsDimension then
        struct (0, 0, 0L)
    else
        let alignedH = alignUp height 2
        match fmt with
        | VideoPixelFormat.NV12 ->
            let stride = alignUp width 64
            let yBytes = int64 stride * int64 alignedH
            let uvBytes = int64 stride * int64 (alignedH / 2)
            struct (stride, stride, yBytes + uvBytes)
        | VideoPixelFormat.P010 ->
            let stride = alignUp (width * 2) 64
            let yBytes = int64 stride * int64 alignedH
            let uvBytes = int64 stride * int64 (alignedH / 2)
            struct (stride, stride, yBytes + uvBytes)
        | VideoPixelFormat.RGBA8
        | VideoPixelFormat.BGRA8 ->
            let stride = alignUp (width * 4) 64
            let total = int64 stride * int64 height
            struct (stride, 0, total)
        | _ -> struct (0, 0, 0L)

let grantAllowsDirection (grant: VideoGrant) (dir: int) : bool =
    (grant.Directions &&& dir) = dir

let grantAllowsCodec (grant: VideoGrant) (codec: int) : bool =
    isSingleCodec codec && (grant.Codecs &&& codec) = codec

let grantAllowsResolution (grant: VideoGrant) (width: int) (height: int) : bool =
    width > 0
    && height > 0
    && width <= grant.MaxWidth
    && height <= grant.MaxHeight
    && width <= MaxAbsDimension
    && height <= MaxAbsDimension

let grantAllowsBitstream (grant: VideoGrant) (byteLen: int) : bool =
    byteLen > 0 && byteLen <= grant.MaxBitstreamBytes

let vcsRefSlotAt (p: VcsCodecParams) (idx: int) : int =
    match idx with
    | 0 -> p.RefSlot0
    | 1 -> p.RefSlot1
    | 2 -> p.RefSlot2
    | 3 -> p.RefSlot3
    | _ -> -1

let emptyGpuImage : GpuImage = {
    LeaseId = 0
    Generation = 0
    SessionId = 0
    SurfaceSlot = -1
    Width = 0
    Height = 0
    PixelFormat = 0
    StrideY = 0
    StrideUV = 0
    DrmFourcc = 0
    DrmModifier = 0L
    PtsUs = 0L
    Flags = 0
    Protected = false
}
