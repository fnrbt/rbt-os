/// Zero-copy VideoCodec/1 wire types, cleaner-backed off-heap buffer descriptors,
/// SPSC scalar descriptor pipe, GPU surface lease types, and capability grants.
///
/// Architectural invariants (os/ARCHITECTURE.md):
///   - All compressed bitstreams and decoded/encode NV12/P010/BGRA8 frames live
///     strictly in off-heap reference-counted BufH slabs (zero managed byte[]).
///   - SPSC rings carry only compact 64-byte scalar descriptors referencing BufH
///     handles + measured byte offsets/lengths (zero bitstream/pixel copies).
///   - Authority (VideoCodecGrant) is bound at wiring time and never forged from
///     untrusted client messages.
module VideoCodecWire

// ---- Typed GPU virtual address (GGTT/PPGTT/GART/VRAM domain) ---------------

[<Measure>] type gttva
type GttVa = int64<gttva>

let gttVaOf (raw: int64) : GttVa = raw * 1L<gttva>
let gttVaRaw (va: GttVa) : int64 = int64 va
let gttVaAdd (va: GttVa) (off: int64<bytes>) : GttVa = gttVaOf (int64 va + int64 off)
let gttVaAddI32 (va: GttVa) (off: int<bytes>) : GttVa = gttVaOf (int64 va + int64 (int off))
let gttVaLo32 (va: GttVa) : int = sx32 (int64 va)
let gttVaHi32 (va: GttVa) : int = sx32 (int64 va >>> 32)
let gttVaFromDma (d: DmaAddr) : GttVa = gttVaOf (dmaRaw d)

// ---- Codec, mode, pixel format, and hardware backend enums -----------------

type VideoCodecId =
    | H264
    | Hevc
    | Vp9
    | Av1

type VideoCodecMode =
    | Decode
    | Encode

type VideoPixelFormat =
    | Nv12
    | P010
    | Bgra8

type CodecBackendKind =
    | IntelVdboxGen9
    | IntelVdboxGen12
    | AmdVcn22
    | AmdVcn30
    | SoftwareFallback
    | SandboxedSw

[<Literal>]
let BACKEND_WIRE_INTEL_VDBOX_GEN9 = 1
[<Literal>]
let BACKEND_WIRE_INTEL_VDBOX_GEN12 = 2
[<Literal>]
let BACKEND_WIRE_AMD_VCN_22 = 3
[<Literal>]
let BACKEND_WIRE_AMD_VCN_30 = 4
[<Literal>]
let BACKEND_WIRE_SOFTWARE_FALLBACK = 5
[<Literal>]
let BACKEND_WIRE_SANDBOXED_SW = 6

let backendKindToWire (k: CodecBackendKind) : int =
    match k with
    | IntelVdboxGen9 -> BACKEND_WIRE_INTEL_VDBOX_GEN9
    | IntelVdboxGen12 -> BACKEND_WIRE_INTEL_VDBOX_GEN12
    | AmdVcn22 -> BACKEND_WIRE_AMD_VCN_22
    | AmdVcn30 -> BACKEND_WIRE_AMD_VCN_30
    | SoftwareFallback -> BACKEND_WIRE_SOFTWARE_FALLBACK
    | SandboxedSw -> BACKEND_WIRE_SANDBOXED_SW

let backendKindFromWire (v: int) : CodecBackendKind option =
    match v with
    | BACKEND_WIRE_INTEL_VDBOX_GEN9 -> Some IntelVdboxGen9
    | BACKEND_WIRE_INTEL_VDBOX_GEN12 -> Some IntelVdboxGen12
    | BACKEND_WIRE_AMD_VCN_22 -> Some AmdVcn22
    | BACKEND_WIRE_AMD_VCN_30 -> Some AmdVcn30
    | BACKEND_WIRE_SOFTWARE_FALLBACK -> Some SoftwareFallback
    | BACKEND_WIRE_SANDBOXED_SW -> Some SandboxedSw
    | _ -> None

let backendKindName (k: CodecBackendKind) : string =
    match k with
    | IntelVdboxGen9 -> "Intel-VDBOX-Gen9"
    | IntelVdboxGen12 -> "Intel-VDBOX-Gen12"
    | AmdVcn22 -> "AMD-VCN-2.2"
    | AmdVcn30 -> "AMD-VCN-3.0"
    | SoftwareFallback -> "SoftwareFallback"
    | SandboxedSw -> "SandboxedSw-Ring3"

let isSoftwareBackend (k: CodecBackendKind) : bool =
    match k with
    | SandboxedSw | SoftwareFallback -> true
    | _ -> false

[<Literal>]
let CODEC_WIRE_H264 = 1
[<Literal>]
let CODEC_WIRE_HEVC = 2
[<Literal>]
let CODEC_WIRE_VP9 = 3
[<Literal>]
let CODEC_WIRE_AV1 = 4

[<Literal>]
let CODEC_MASK_H264 = 1
[<Literal>]
let CODEC_MASK_HEVC = 2
[<Literal>]
let CODEC_MASK_VP9 = 4
[<Literal>]
let CODEC_MASK_AV1 = 8
[<Literal>]
let CODEC_MASK_ALL = 15

[<Literal>]
let MODE_WIRE_DECODE = 1
[<Literal>]
let MODE_WIRE_ENCODE = 2

[<Literal>]
let MODE_MASK_DECODE = 1
[<Literal>]
let MODE_MASK_ENCODE = 2
[<Literal>]
let MODE_MASK_BOTH = 3

[<Literal>]
let PIXFMT_WIRE_NV12 = 1
[<Literal>]
let PIXFMT_WIRE_P010 = 2
[<Literal>]
let PIXFMT_WIRE_BGRA8 = 3

[<Literal>]
let DRM_FOURCC_NV12 = 0x3231564E
[<Literal>]
let DRM_FOURCC_P010 = 0x30313050
[<Literal>]
let DRM_FOURCC_ARGB8888 = 0x34325241

[<Literal>]
let SUBMIT_FLAG_NONE = 0
[<Literal>]
let SUBMIT_FLAG_KEYFRAME = 1
[<Literal>]
let SUBMIT_FLAG_EOS = 2
[<Literal>]
let SUBMIT_FLAG_FORCE_IDR = 4

let codecToWire (c: VideoCodecId) : int =
    match c with
    | H264 -> CODEC_WIRE_H264
    | Hevc -> CODEC_WIRE_HEVC
    | Vp9 -> CODEC_WIRE_VP9
    | Av1 -> CODEC_WIRE_AV1

let codecFromWire (v: int) : VideoCodecId option =
    match v with
    | CODEC_WIRE_H264 -> Some H264
    | CODEC_WIRE_HEVC -> Some Hevc
    | CODEC_WIRE_VP9 -> Some Vp9
    | CODEC_WIRE_AV1 -> Some Av1
    | _ -> None

let codecMaskBit (c: VideoCodecId) : int =
    match c with
    | H264 -> CODEC_MASK_H264
    | Hevc -> CODEC_MASK_HEVC
    | Vp9 -> CODEC_MASK_VP9
    | Av1 -> CODEC_MASK_AV1

let modeToWire (m: VideoCodecMode) : int =
    match m with
    | Decode -> MODE_WIRE_DECODE
    | Encode -> MODE_WIRE_ENCODE

let modeFromWire (v: int) : VideoCodecMode option =
    match v with
    | MODE_WIRE_DECODE -> Some Decode
    | MODE_WIRE_ENCODE -> Some Encode
    | _ -> None

let modeMaskBit (m: VideoCodecMode) : int =
    match m with
    | Decode -> MODE_MASK_DECODE
    | Encode -> MODE_MASK_ENCODE

let pixelFormatToWire (f: VideoPixelFormat) : int =
    match f with
    | Nv12 -> PIXFMT_WIRE_NV12
    | P010 -> PIXFMT_WIRE_P010
    | Bgra8 -> PIXFMT_WIRE_BGRA8

let pixelFormatFromWire (v: int) : VideoPixelFormat option =
    match v with
    | PIXFMT_WIRE_NV12 -> Some Nv12
    | PIXFMT_WIRE_P010 -> Some P010
    | PIXFMT_WIRE_BGRA8 -> Some Bgra8
    | _ -> None

let pixelFormatFourcc (f: VideoPixelFormat) : int =
    match f with
    | Nv12 -> DRM_FOURCC_NV12
    | P010 -> DRM_FOURCC_P010
    | Bgra8 -> DRM_FOURCC_ARGB8888

let alignUp (v: int) (align: int) : int =
    if align <= 1 then v
    else ((v + align - 1) / align) * align

/// Compute planar surface layout (yStride, uvOffset, uvStride, totalBytes)
/// aligned to 64 bytes horizontally and 32 rows vertically for VDBOX & VCN DMA.
let surfaceLayout (fmt: VideoPixelFormat) (width: int) (height: int) : struct (int * int * int * int) =
    if width <= 0 || height <= 0 then struct (0, 0, 0, 0)
    else
        match fmt with
        | Nv12 ->
            let yStride = alignUp width 64
            let yRows = alignUp height 32
            let uvOffset = yStride * yRows
            let uvRows = alignUp ((height + 1) / 2) 16
            let total = alignUp (uvOffset + yStride * uvRows) 4096
            struct (yStride, uvOffset, yStride, total)
        | P010 ->
            let yStride = alignUp (width * 2) 64
            let yRows = alignUp height 32
            let uvOffset = yStride * yRows
            let uvRows = alignUp ((height + 1) / 2) 16
            let total = alignUp (uvOffset + yStride * uvRows) 4096
            struct (yStride, uvOffset, yStride, total)
        | Bgra8 ->
            let stride = alignUp (width * 4) 64
            let rows = alignUp height 16
            let total = alignUp (stride * rows) 4096
            struct (stride, 0, 0, total)

// ---- Typed errors & capability grants --------------------------------------

type CodecError =
    | DeniedAmbient
    | CodecNotAllowed
    | ModeNotAllowed
    | ResolutionExceeded
    | SurfaceQuotaExceeded
    | BitstreamQuotaExceeded
    | ForeignHandleRejected
    | SessionNotFound
    | SessionRevoked
    | InvalidBitstream
    | InvalidSurfaceLayout
    | PoolExhausted
    | PipeFull
    | PipeEmpty
    | HardwareUnsupported
    | HardwareFault

type CodecResult<'T> =
    | CodecOk of 'T
    | CodecErr of CodecError

/// Capability grant wired into a VideoCodec/1 client session by the composition
/// root or Powerbox broker. Never deserialized from untrusted client payloads.
type VideoCodecGrant =
    { GrantId: int64
      Generation: int64
      OwnerPid: int
      AllowedCodecsMask: int
      AllowedModesMask: int
      MaxWidth: int
      MaxHeight: int
      MaxDpbSurfaces: int
      MaxBitstreamBytes: int
      AllowGpuScanoutImport: bool
      AuthorityTag: int64 }

// ---- Cleaner-backed off-heap buffer handle ---------------------------------

/// Reference-counted off-heap buffer handle wrapping physical/DMA/GPU addresses
/// of a pre-mapped BufH slab. Heap cleaners drop references automatically when
/// the handle or owning process exits (0 manual bail-cleanup chains).
type OffHeapBufRef =
    { Handle: BufH
      OwnerSessionId: int
      Kva: KPtr
      Paddr: PAddr
      Dma: DmaAddr
      GpuVa: GttVa
      CapacityBytes: int<bytes>
      mutable RefCount: int
      mutable Released: bool }

let offHeapRetain (b: OffHeapBufRef) : bool =
    if b.Released || b.RefCount <= 0 then false
    else
        b.RefCount <- b.RefCount + 1
        true

let offHeapRelease (b: OffHeapBufRef) : bool =
    if b.Released || b.RefCount <= 0 then false
    else
        b.RefCount <- b.RefCount - 1
        if b.RefCount = 0 then
            b.Released <- true
            true
        else false

// ---- Zero-copy scalar descriptors & leases ---------------------------------

/// Scalar bitstream submission descriptor sent over SPSC Rbt.Pipe (0 copies).
[<Struct>]
type BitstreamSliceDesc =
    { SessionId: int
      BufHandle: BufH
      Offset: int<bytes>
      Length: int<bytes>
      PtsNs: int64<ns>
      Flags: int }

/// Scalar encode-frame submission descriptor referencing an off-heap NV12/BGRA8 BufH.
[<Struct>]
type EncodeFrameDesc =
    { SessionId: int
      BufHandle: BufH
      Width: int
      Height: int
      YStride: int
      UvOffset: int
      UvStride: int
      PixelFormat: VideoPixelFormat
      PtsNs: int64<ns>
      Flags: int }

/// Read-only zero-copy lease over a hardware-decoded off-heap NV12/P010 surface.
/// Directly importable by rbt-gpu / rbt-composit without CPU pixel copies.
type DecodedFrameLease =
    { LeaseId: int64
      Generation: int64
      SessionId: int
      SurfaceSlot: int
      BufHandle: BufH
      Width: int
      Height: int
      YStride: int
      UvOffset: int
      UvStride: int
      PixelFormat: VideoPixelFormat
      PtsNs: int64<ns>
      GpuSurfaceToken: int64
      FrameKva: KPtr
      FrameDma: DmaAddr
      FrameGpuVa: GttVa }

/// Zero-copy lease over a hardware-encoded compressed bitstream in an off-heap BufH.
type EncodedPacketLease =
    { LeaseId: int64
      Generation: int64
      SessionId: int
      Seq: int
      BufHandle: BufH
      Offset: int<bytes>
      Length: int<bytes>
      PtsNs: int64<ns>
      IsKeyframe: bool
      PacketKva: KPtr
      PacketDma: DmaAddr }

/// Descriptor returned to rbt-gpu / rbt-composit for direct zero-copy texture
/// or display-plane scanout import of a DecodedFrameLease.
type GpuSurfaceImportDesc =
    { GpuSurfaceToken: int64
      Fourcc: int
      Width: int
      Height: int
      YStride: int
      UvOffset: int
      UvStride: int
      SurfaceDma: DmaAddr
      SurfaceGpuVa: GttVa
      ReadOnly: bool }

// ---- Zero-copy SPSC scalar descriptor pipe (Rbt.Pipe layout) ---------------
// Header layout (64 bytes):
//   +0  Magic       (0x56434431 = "VCD1")
//   +4  Capacity    (power-of-two slot count)
//   +8  Generation  (int64; bumped on revoke)
//   +16 WriteIdx    (int64)
//   +24 ReadIdx     (int64)
//   +32 Flags       (bit 0 = revoked)
//   +36 SessionId
// Slot layout (64 bytes each, starting at +64):
//   +0  SessionId   (int32)
//   +4  BufHandle   (int32)
//   +8  Offset      (int32)
//   +12 Length      (int32)
//   +16 PtsNs       (int64)
//   +24 Flags       (int32)
//   +28 Extra0      (int32)
//   +32 Extra1      (int64)
//   +40 Extra2      (int64)

[<Literal>]
let VCODEC_PIPE_MAGIC = 0x56434431
[<Literal>]
let VCODEC_PIPE_HDR_BYTES = 64
[<Literal>]
let VCODEC_PIPE_SLOT_BYTES = 64
[<Literal>]
let VCODEC_PIPE_FLAG_REVOKED = 1

let vcodecPipeBytes (capacity: int) : int<bytes> =
    (VCODEC_PIPE_HDR_BYTES + capacity * VCODEC_PIPE_SLOT_BYTES) * 1<bytes>

let vcodecPipeInit (pipeKva: KPtr) (capacity: int) (sessionId: int) (generation: int64) : bool =
    let isPow2 = capacity >= 2 && (capacity &&& (capacity - 1)) = 0
    if kIsNull pipeKva || not isPow2 || capacity > 1024 then false
    else
        kZero pipeKva (vcodecPipeBytes capacity)
        kWr32 pipeKva 0<bytes> VCODEC_PIPE_MAGIC
        kWr32 pipeKva 4<bytes> capacity
        kWr64 pipeKva 8<bytes> generation
        kWr64 pipeKva 16<bytes> 0L
        kWr64 pipeKva 24<bytes> 0L
        kWr32 pipeKva 32<bytes> 0
        kWr32 pipeKva 36<bytes> sessionId
        true

let vcodecPipePushBitstream (pipeKva: KPtr) (generation: int64) (desc: BitstreamSliceDesc) : CodecResult<unit> =
    if kIsNull pipeKva || kRd32 pipeKva 0<bytes> <> VCODEC_PIPE_MAGIC then CodecErr SessionRevoked
    elif (kRd32 pipeKva 32<bytes> &&& VCODEC_PIPE_FLAG_REVOKED) <> 0 || kRd64 pipeKva 8<bytes> <> generation then
        CodecErr SessionRevoked
    else
        let cap = kRd32 pipeKva 4<bytes>
        let wr = kRd64 pipeKva 16<bytes>
        let rd = kRd64 pipeKva 24<bytes>
        if wr - rd >= int64 cap then CodecErr PipeFull
        else
            let slotIdx = int (wr &&& int64 (cap - 1))
            let off = VCODEC_PIPE_HDR_BYTES + slotIdx * VCODEC_PIPE_SLOT_BYTES
            kWr32 pipeKva (off * 1<bytes>) desc.SessionId
            kWr32 pipeKva ((off + 4) * 1<bytes>) (bufRaw desc.BufHandle)
            kWr32 pipeKva ((off + 8) * 1<bytes>) (int desc.Offset)
            kWr32 pipeKva ((off + 12) * 1<bytes>) (int desc.Length)
            kWr64 pipeKva ((off + 16) * 1<bytes>) (int64 desc.PtsNs)
            kWr32 pipeKva ((off + 24) * 1<bytes>) desc.Flags
            kWr64 pipeKva 16<bytes> (wr + 1L)
            CodecOk ()

let vcodecPipePopBitstream (pipeKva: KPtr) (generation: int64) : CodecResult<BitstreamSliceDesc> =
    if kIsNull pipeKva || kRd32 pipeKva 0<bytes> <> VCODEC_PIPE_MAGIC then CodecErr SessionRevoked
    elif (kRd32 pipeKva 32<bytes> &&& VCODEC_PIPE_FLAG_REVOKED) <> 0 || kRd64 pipeKva 8<bytes> <> generation then
        CodecErr SessionRevoked
    else
        let cap = kRd32 pipeKva 4<bytes>
        let wr = kRd64 pipeKva 16<bytes>
        let rd = kRd64 pipeKva 24<bytes>
        if rd >= wr then CodecErr PipeEmpty
        else
            let slotIdx = int (rd &&& int64 (cap - 1))
            let off = VCODEC_PIPE_HDR_BYTES + slotIdx * VCODEC_PIPE_SLOT_BYTES
            let desc : BitstreamSliceDesc =
                { SessionId = kRd32 pipeKva (off * 1<bytes>)
                  BufHandle = bufH (kRd32 pipeKva ((off + 4) * 1<bytes>))
                  Offset = kRd32 pipeKva ((off + 8) * 1<bytes>) * 1<bytes>
                  Length = kRd32 pipeKva ((off + 12) * 1<bytes>) * 1<bytes>
                  PtsNs = kRd64 pipeKva ((off + 16) * 1<bytes>) * 1L<ns>
                  Flags = kRd32 pipeKva ((off + 24) * 1<bytes>) }
            kWr64 pipeKva 24<bytes> (rd + 1L)
            CodecOk desc

let vcodecPipeRevoke (pipeKva: KPtr) (newGeneration: int64) : unit =
    if not (kIsNull pipeKva) && kRd32 pipeKva 0<bytes> = VCODEC_PIPE_MAGIC then
        let cap = kRd32 pipeKva 4<bytes>
        kWr32 pipeKva 32<bytes> VCODEC_PIPE_FLAG_REVOKED
        kWr64 pipeKva 8<bytes> newGeneration
        if cap >= 2 && cap <= 1024 then
            kZero (kAdd pipeKva (VCODEC_PIPE_HDR_BYTES * 1<bytes>)) ((cap * VCODEC_PIPE_SLOT_BYTES) * 1<bytes>)
