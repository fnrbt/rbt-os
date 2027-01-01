/// Pure-F# Media Foundation (`mfplat.dll`, `mf.dll`, `mfreadwrite.dll`)
/// hardware video codec provider for `rbt_nt.dll`, backed zero-copy by
/// RBT-OS Wave M6 `VideoCodec/1` (Intel VDBOX + AMD VCN) and `d3d11.dll`.
///
/// Architectural invariants (os/ARCHITECTURE.md):
///   - 100% pure idiomatic F#, ZERO C, ZERO `[<NoAlloc>]`, ZERO manual bail-free chains.
///   - ZERO ambient authority: hardware MFT enumeration and streaming are strictly
///     gated by the NT Environment's wired `VideoCodec/1` capability port. When absent
///     or revoked, `MFTEnumEx` returns 0 hardware MFTs cleanly (fail-closed) and live
///     revocation fails active MFT calls with `MF_E_HW_MFT_FAILED_START_STREAMING`
///     while releasing 100% of surfaces and off-heap buffers.
///   - ZERO-COPY data path (`bsCopies = 0`, `pxCopies = 0`):
///       * `ProcessInput` attaches off-heap `OffHeapBufRef` descriptors directly into
///         `VideoCodec/1` (no managed `byte[]`, no bitstream `memcpy`).
///       * `ProcessOutput` wraps `DecodedFrameLease` + `GpuSurfaceImportDesc` into
///         `IMFSample` + `IMFDXGIBuffer` (with cleaner-backed `EnvironmentBuffers.BufRef`
///         handoff straight into `d3d11.dll` `ID3D11Texture2D`), releasing the
///         `VideoCodec/1` lease automatically when COM refcount drops to 0 or on exit.
module Rbt.Nt.MfPlat

open System
open System.Runtime.InteropServices
open EnvironmentBuffers
open Rbt.Nt.D3dNativeMem
open Rbt.Nt.D3d11

// ---- Typed Address Domains (distinct VA / DMA / GPU GTT VA) ----------------

[<Measure>] type mfva
[<Measure>] type mfdma
[<Measure>] type mfgttva

let mfVaOf (raw: int64) : int64<mfva> = raw * 1L<mfva>
let mfVaRaw (v: int64<mfva>) : int64 = int64 v
let mfDmaOf (raw: int64) : int64<mfdma> = raw * 1L<mfdma>
let mfDmaRaw (v: int64<mfdma>) : int64 = int64 v
let mfGttVaOf (raw: int64) : int64<mfgttva> = raw * 1L<mfgttva>
let mfGttVaRaw (v: int64<mfgttva>) : int64 = int64 v

#if RBT_NT

[<CompilerIntrinsic("win64:CoTaskMemAlloc")>]
let private mfCoTaskMemAlloc (bytes: int64) : int64 = failwith "intrinsic"

#else

let private mfCoTaskMemAlloc (bytes: int64) : int64 =
    if bytes <= 0L then 0L
    else
        let h = Marshal.AllocHGlobal(nativeint bytes)
        let b = int64 h
        zeroMem b bytes
        b

#endif

// ---- Media Foundation HRESULTs (mferror.h / winerror.h) --------------------

let [<Literal>] MF_S_OK = 0
let [<Literal>] MF_S_FALSE = 1
let [<Literal>] MF_E_NOTIMPL = -2147467263                                // 0x80004001
let [<Literal>] MF_E_NOINTERFACE = -2147467262                            // 0x80004002
let [<Literal>] MF_E_POINTER = -2147467261                                // 0x80004003
let [<Literal>] MF_E_FAIL = -2147467259                                   // 0x80004005
let [<Literal>] MF_E_ACCESSDENIED = -2147024891                           // 0x80070005
let [<Literal>] MF_E_HANDLE = -2147024890                                 // 0x80070006
let [<Literal>] MF_E_OUTOFMEMORY = -2147024882                            // 0x8007000E
let [<Literal>] MF_E_INVALIDARG = -2147024809                             // 0x80070057
let [<Literal>] MF_E_PLATFORM_NOT_INITIALIZED = -1072875856               // 0xC00D36B0
let [<Literal>] MF_E_BUFFERTOOSMALL = -1072875855                         // 0xC00D36B1
let [<Literal>] MF_E_INVALIDREQUEST = -1072875854                         // 0xC00D36B2
let [<Literal>] MF_E_INVALIDSTREAMNUMBER = -1072875853                    // 0xC00D36B3
let [<Literal>] MF_E_INVALIDMEDIATYPE = -1072875852                       // 0xC00D36B4
let [<Literal>] MF_E_NOTACCEPTING = -1072875851                           // 0xC00D36B5
let [<Literal>] MF_E_NOT_INITIALIZED = -1072875850                        // 0xC00D36B6
let [<Literal>] MF_E_NO_MORE_TYPES = -1072875847                          // 0xC00D36B9
let [<Literal>] MF_E_INVALIDTYPE = -1072875843                            // 0xC00D36BD
let [<Literal>] MF_E_ATTRIBUTENOTFOUND = -1072875802                      // 0xC00D36E6
let [<Literal>] MF_E_HW_MFT_FAILED_START_STREAMING = -1072875772          // 0xC00D3704
let [<Literal>] MF_E_SHUTDOWN = -1072873851                               // 0xC00D3E85
let [<Literal>] MF_E_TRANSFORM_TYPE_NOT_SET = -1072861856                 // 0xC00D6D60
let [<Literal>] MF_E_TRANSFORM_STREAM_CHANGE = -1072861855                // 0xC00D6D61
let [<Literal>] MF_E_TRANSFORM_NEED_MORE_INPUT = -1072861838              // 0xC00D6D72
let [<Literal>] MF_E_DXGI_DEVICE_NOT_INITIALIZED = -2147217408            // 0x80041000
let [<Literal>] MF_E_DXGI_NEW_VIDEO_DEVICE = -2147217407                  // 0x80041001
let [<Literal>] MF_E_DXGI_VIDEO_DEVICE_LOCKED = -2147217406               // 0x80041002

// ---- MF & VideoCodec/1 Wire Constants --------------------------------------

let [<Literal>] MF_VERSION = 0x00020070u
let [<Literal>] MFSTARTUP_FULL = 0u
let [<Literal>] MFSTARTUP_LITE = 1u

let [<Literal>] MFT_ENUM_FLAG_SYNCMFT = 0x00000001u
let [<Literal>] MFT_ENUM_FLAG_ASYNCMFT = 0x00000002u
let [<Literal>] MFT_ENUM_FLAG_HARDWARE = 0x00000004u
let [<Literal>] MFT_ENUM_FLAG_LOCALMFT = 0x00000010u
let [<Literal>] MFT_ENUM_FLAG_ALL = 0x0000003Fu

let [<Literal>] MFT_MESSAGE_COMMAND_FLUSH = 0x00000000
let [<Literal>] MFT_MESSAGE_COMMAND_DRAIN = 0x00000001
let [<Literal>] MFT_MESSAGE_SET_D3D_MANAGER = 0x00000002
let [<Literal>] MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000
let [<Literal>] MFT_MESSAGE_NOTIFY_END_STREAMING = 0x10000001
let [<Literal>] MFT_MESSAGE_NOTIFY_END_OF_STREAM = 0x10000002
let [<Literal>] MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003

let [<Literal>] MFT_SET_TYPE_TEST_ONLY = 0x00000001
let [<Literal>] MFT_INPUT_STATUS_ACCEPT_DATA = 0x00000001
let [<Literal>] MFT_OUTPUT_STATUS_SAMPLE_READY = 0x00000001
let [<Literal>] MFT_INPUT_STREAM_WHOLE_SAMPLES = 0x00000001
let [<Literal>] MFT_OUTPUT_STREAM_WHOLE_SAMPLES = 0x00000001
let [<Literal>] MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x00000100

let [<Literal>] DXGI_FORMAT_NV12 = 103
let [<Literal>] DXGI_FORMAT_P010 = 104

let [<Literal>] FOURCC_NV12 = 0x3231564E
let [<Literal>] FOURCC_P010 = 0x30313050
let [<Literal>] FOURCC_ARGB32 = 21

// Matching VideoCodecWire wire IDs & masks
let [<Literal>] VC_CODEC_H264 = 1
let [<Literal>] VC_CODEC_HEVC = 2
let [<Literal>] VC_CODEC_VP9 = 3
let [<Literal>] VC_CODEC_AV1 = 4

let [<Literal>] VC_MASK_H264 = 1
let [<Literal>] VC_MASK_HEVC = 2
let [<Literal>] VC_MASK_VP9 = 4
let [<Literal>] VC_MASK_AV1 = 8

let [<Literal>] VC_MODE_DECODE = 1
let [<Literal>] VC_MODE_ENCODE = 2
let [<Literal>] VC_MODE_MASK_DECODE = 1
let [<Literal>] VC_MODE_MASK_ENCODE = 2

let [<Literal>] VC_PIXFMT_NV12 = 1
let [<Literal>] VC_PIXFMT_P010 = 2
let [<Literal>] VC_PIXFMT_BGRA8 = 3

let [<Literal>] VC_ERR_OK = 0
let [<Literal>] VC_ERR_DENIED = -1
let [<Literal>] VC_ERR_REVOKED = -2
let [<Literal>] VC_ERR_QUOTA = -3
let [<Literal>] VC_ERR_POOL_EXHAUSTED = -4
let [<Literal>] VC_ERR_UNSUPPORTED = -5
let [<Literal>] VC_ERR_INVALID = -6

// ---- Standard Media Foundation GUIDs ---------------------------------------

let writeGuidTo (dst: int64) (guid: int64 * int64) : unit =
    if dst <> 0L then
        let lo, hi = guid
        write64 dst lo
        write64 (dst + 8L) hi

let readGuidFrom (src: int64) : int64 * int64 =
    if src = 0L then (0L, 0L)
    else (read64 src, read64 (src + 8L))

let guidPairEq (a: int64 * int64) (b: int64 * int64) : bool =
    fst a = fst b && snd a = snd b

// Interface IIDs
let IID_IMFAttributes       = makeGuid 0x2cd2d921u 0xc447us 0x44a7us 0xa1uy 0x3cuy 0x4auy 0xdauy 0xbfuy 0xc2uy 0x47uy 0xe3uy
let IID_IMFMediaType        = makeGuid 0x44ae0fa8u 0xea31us 0x4109us 0x8duy 0x2euy 0x4cuy 0xaeuy 0x49uy 0x97uy 0xc5uy 0x55uy
let IID_IMFMediaBuffer      = makeGuid 0x045fa593u 0x8799us 0x42b8us 0xbcuy 0x8duy 0x89uy 0x68uy 0xc6uy 0x45uy 0x35uy 0x07uy
let IID_IMF2DBuffer         = makeGuid 0x7dc9d5f9u 0x9ed9us 0x44ecus 0x9buy 0xbfuy 0x06uy 0x00uy 0xbbuy 0x58uy 0x9fuy 0xbbuy
let IID_IMFDXGIBuffer       = makeGuid 0xe7174cfau 0x1c9eus 0x48b1us 0x88uy 0x66uy 0x62uy 0x62uy 0x26uy 0xbfuy 0xc2uy 0x58uy
let IID_IMFSample           = makeGuid 0xc40a00f2u 0xb93aus 0x4d80us 0xaeuy 0x8cuy 0x5auy 0x1cuy 0x63uy 0x4fuy 0x58uy 0xe4uy
let IID_IMFActivate         = makeGuid 0x7fee9e9au 0x4a89us 0x47a6us 0x89uy 0x9cuy 0xb6uy 0xa5uy 0x3auy 0x70uy 0xfbuy 0x67uy
let IID_IMFTransform        = makeGuid 0xbf94c121u 0x5b05us 0x4e6fus 0x80uy 0x00uy 0xbauy 0x59uy 0x89uy 0x61uy 0x41uy 0x4duy
let IID_IMFDXGIDeviceManager = makeGuid 0xeb533d5du 0x2db6us 0x40f8us 0x97uy 0xa9uy 0x49uy 0x46uy 0x92uy 0x01uy 0x4fuy 0x07uy
let IID_IMFSourceReader     = makeGuid 0x70ae66f2u 0xc809us 0x4e4fus 0x89uy 0x15uy 0xbduy 0xcbuy 0x40uy 0x6buy 0x79uy 0x93uy
let IID_IMFSinkWriter       = makeGuid 0x3137f1cdu 0xfe5eus 0x4805us 0xa5uy 0xd8uy 0xfbuy 0x47uy 0x74uy 0x48uy 0xcbuy 0x3duy

// Media major types & video format subtypes (FCC + MFVideoFormat_Base)
let MFMediaType_Video  = makeGuid 0x73646976u 0x0000us 0x0010us 0x80uy 0x00uy 0x00uy 0xaauy 0x00uy 0x38uy 0x9buy 0x71uy
let MFMediaType_Audio  = makeGuid 0x73647561u 0x0000us 0x0010us 0x80uy 0x00uy 0x00uy 0xaauy 0x00uy 0x38uy 0x9buy 0x71uy
let MFVideoFormat_H264 = makeGuid 0x34363248u 0x0000us 0x0010us 0x80uy 0x00uy 0x00uy 0xaauy 0x00uy 0x38uy 0x9buy 0x71uy
let MFVideoFormat_HEVC = makeGuid 0x43564548u 0x0000us 0x0010us 0x80uy 0x00uy 0x00uy 0xaauy 0x00uy 0x38uy 0x9buy 0x71uy
let MFVideoFormat_VP90 = makeGuid 0x30395056u 0x0000us 0x0010us 0x80uy 0x00uy 0x00uy 0xaauy 0x00uy 0x38uy 0x9buy 0x71uy
let MFVideoFormat_AV01 = makeGuid 0x31305641u 0x0000us 0x0010us 0x80uy 0x00uy 0x00uy 0xaauy 0x00uy 0x38uy 0x9buy 0x71uy
let MFVideoFormat_NV12 = makeGuid 0x3231564Eu 0x0000us 0x0010us 0x80uy 0x00uy 0x00uy 0xaauy 0x00uy 0x38uy 0x9buy 0x71uy
let MFVideoFormat_P010 = makeGuid 0x30313050u 0x0000us 0x0010us 0x80uy 0x00uy 0x00uy 0xaauy 0x00uy 0x38uy 0x9buy 0x71uy
let MFVideoFormat_ARGB32 = makeGuid 0x00000015u 0x0000us 0x0010us 0x80uy 0x00uy 0x00uy 0xaauy 0x00uy 0x38uy 0x9buy 0x71uy

// MFT Categories
let MFT_CATEGORY_VIDEO_DECODER = makeGuid 0xd6c02d4bu 0x6833us 0x45b4us 0x97uy 0x1auy 0x05uy 0xa4uy 0xb0uy 0x4buy 0xabuy 0x91uy
let MFT_CATEGORY_VIDEO_ENCODER = makeGuid 0xf79eac7du 0xe545us 0x4387us 0xbduy 0xeeuy 0xd6uy 0x47uy 0xd7uy 0xbduy 0xe4uy 0x2auy

// Standard Attribute Keys
let MF_MT_MAJOR_TYPE                 = makeGuid 0x48eba18eu 0xf8c9us 0x4687us 0xbfuy 0x11uy 0x0auy 0x74uy 0xc9uy 0xf9uy 0x6auy 0x8fuy
let MF_MT_SUBTYPE                    = makeGuid 0xf7e34c9au 0x42e8us 0x4714us 0xb7uy 0x4buy 0xcbuy 0x29uy 0xd7uy 0x2cuy 0x35uy 0xe5uy
let MF_MT_FRAME_SIZE                 = makeGuid 0x1652c33du 0xd6b2us 0x4012us 0xb8uy 0x34uy 0x72uy 0x03uy 0x08uy 0x49uy 0xa3uy 0x7duy
let MF_MT_FRAME_RATE                 = makeGuid 0xc459a2e8u 0x3d2cus 0x4e44us 0xb1uy 0x32uy 0xfeuy 0xe5uy 0x15uy 0x6cuy 0x7buy 0xb0uy
let MF_MT_AVG_BITRATE                = makeGuid 0x20332624u 0xfb0dus 0x4d9eus 0xbduy 0x0duy 0xcbuy 0xf6uy 0x78uy 0x6cuy 0x10uy 0x2euy
let MF_MT_INTERLACE_MODE             = makeGuid 0xe2724bb8u 0xe676us 0x4806us 0xb4uy 0xb2uy 0xa8uy 0xd6uy 0xefuy 0xb4uy 0x4cuy 0xcduy
let MF_MT_DEFAULT_STRIDE             = makeGuid 0x644b4e48u 0x1e02us 0x4516us 0xb0uy 0xebuy 0xc0uy 0x1cuy 0xa9uy 0xd4uy 0x9auy 0xc6uy
let MF_MT_ALL_SAMPLES_INDEPENDENT    = makeGuid 0xc9173739u 0x5e56us 0x461cus 0xb7uy 0x13uy 0x46uy 0xfbuy 0x99uy 0x5cuy 0xb9uy 0x5fuy
let MF_SA_D3D11_AWARE                = makeGuid 0x206b4fc8u 0xfcf9us 0x4c51us 0xafuy 0xe3uy 0x97uy 0x64uy 0x36uy 0x9euy 0x33uy 0xa0uy
let MF_SA_D3D11_SHARED               = makeGuid 0x7b8f32c3u 0x6d96us 0x4b89us 0x92uy 0x03uy 0xdduy 0x38uy 0xb6uy 0x14uy 0x14uy 0xf3uy
let MFT_SUPPORT_DYNAMIC_FORMAT_CHANGE = makeGuid 0x53476a11u 0x3f13us 0x49fbus 0xacuy 0x42uy 0xeeuy 0x27uy 0x33uy 0xc9uy 0x67uy 0x41uy
let MFT_FRIENDLY_NAME_Attribute      = makeGuid 0x314ffbaeu 0x5b41us 0x4c95us 0x9cuy 0x19uy 0x4euy 0x7duy 0x58uy 0x6fuy 0xacuy 0xe3uy
let MFT_ENUM_HARDWARE_URL_Attribute  = makeGuid 0x2fb866acu 0xb078us 0x4942us 0xabuy 0x6cuy 0x00uy 0x3duy 0x05uy 0xcduy 0xa6uy 0x74uy
let MFT_TRANSFORM_CLSID_Attribute    = makeGuid 0x6821c42bu 0x65a4us 0x4e82us 0x99uy 0xbcuy 0x9auy 0x88uy 0x20uy 0x5euy 0xcduy 0x0cuy
let MFSampleExtension_CleanPoint     = makeGuid 0x9cdf01d8u 0xa0f0us 0x43baus 0xb0uy 0x77uy 0xeauy 0xa0uy 0x6cuy 0xbduy 0x72uy 0x8auy

// Deterministic RBT-OS hardware MFT CLSIDs
let CLSID_RbtH264DecoderMft = makeGuid 0x52425401u 0x4d46us 0x4445us 0x43uy 0x01uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x01uy
let CLSID_RbtHevcDecoderMft = makeGuid 0x52425402u 0x4d46us 0x4445us 0x43uy 0x02uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x02uy
let CLSID_RbtVp9DecoderMft  = makeGuid 0x52425403u 0x4d46us 0x4445us 0x43uy 0x03uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x03uy
let CLSID_RbtAv1DecoderMft  = makeGuid 0x52425404u 0x4d46us 0x4445us 0x43uy 0x04uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x04uy
let CLSID_RbtH264EncoderMft = makeGuid 0x52425411u 0x4d46us 0x454eus 0x43uy 0x11uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x11uy
let CLSID_RbtHevcEncoderMft = makeGuid 0x52425412u 0x4d46us 0x454eus 0x43uy 0x12uy 0x00uy 0x00uy 0x00uy 0x00uy 0x00uy 0x12uy

// ---- Wired VideoCodec/1 Capability Port (ZERO ambient authority!) ----------

/// Zero-copy decoded frame lease returned by `VideoCodec/1`.
type MfDecodedFrame =
    { LeaseId: int64
      Generation: int64
      SessionId: int
      SurfaceSlot: int
      BufHandle: int
      Width: int
      Height: int
      YStride: int
      UvOffset: int
      UvStride: int
      PixelFmtWire: int
      PtsNs: int64
      GpuSurfaceToken: int64
      FrameVa: int64<mfva>
      FrameDma: int64<mfdma>
      FrameGpuVa: int64<mfgttva>
      SurfaceBytes: int }

/// Zero-copy GPU surface import descriptor returned by `VideoCodecSvc.importGpuSurface`.
type MfGpuSurfaceImport =
    { GpuSurfaceToken: int64
      Fourcc: int
      Width: int
      Height: int
      YStride: int
      UvOffset: int
      UvStride: int
      SurfaceDma: int64<mfdma>
      SurfaceGpuVa: int64<mfgttva>
      ReadOnly: bool }

/// Zero-copy encoded bitstream packet lease returned by `VideoCodec/1`.
type MfEncodedPacket =
    { LeaseId: int64
      Generation: int64
      SessionId: int
      Seq: int
      BufHandle: int
      Offset: int
      Length: int
      PtsNs: int64
      IsKeyframe: bool
      PacketVa: int64<mfva>
      PacketDma: int64<mfdma> }

/// Attenuated `VideoCodec/1` capability port wired into the NT Environment by the
/// composition root / launcher. Never forged from guest memory or ambient lookup.
type MfVideoCodecPort =
    { BackendName: string
      AllowedCodecsMask: int
      AllowedModesMask: int
      MaxWidth: int
      MaxHeight: int
      MaxDpbSurfaces: int
      MaxBitstreamBytes: int
      AllowGpuScanoutImport: bool
      IsRevoked: unit -> bool
      SupportsCodecMode: int -> int -> bool
      OpenSession: int -> int -> int -> int -> int -> int -> int -> int -> int -> Result<int, int>
      AttachSessionBuffer: int -> int -> int64<mfva> -> int -> Result<int, int>
      SubmitDecodeZeroCopy: int -> int -> int -> int -> int64 -> int -> Result<MfDecodedFrame, int>
      ImportGpuSurface: MfDecodedFrame -> Result<MfGpuSurfaceImport, int>
      SubmitEncodeZeroCopy: int -> int -> int -> int -> int -> int -> int -> int -> int -> int64 -> int -> Result<MfEncodedPacket, int>
      ReleaseDecodedLease: int -> int64 -> int64 -> Result<unit, int>
      CloseSession: int -> unit }

/// Telemetry counters observed directly at the Media Foundation <-> VideoCodec/1 boundary.
type MfTelemetrySnapshot =
    { BitstreamCopies: int64
      PixelCopies: int64
      DecodeCalls: int64
      EncodeCalls: int64
      DxgiBuffersCreated: int64
      GpuSurfaceImports: int64
      LeasesReleasedOnComDrop: int64
      RevokedRejects: int64
      LiveComObjects: int64 }

// ---- Internal COM Object Kinds (301..315, disjoint from DXGI/D3D11) --------

let [<Literal>] private KindAttributes = 301
let [<Literal>] private KindMediaType = 302
let [<Literal>] private KindSample = 303
let [<Literal>] private KindMediaBuffer = 304
let [<Literal>] private Kind2DBuffer = 305
let [<Literal>] private KindDxgiBuffer = 306
let [<Literal>] private KindDxgiDevMgr = 307
let [<Literal>] private KindActivate = 308
let [<Literal>] private KindTransform = 309
let [<Literal>] private KindGenericObj = 310

// ---- Attribute Store -------------------------------------------------------

[<NoEquality; NoComparison>]
type private AttrVal =
    | AttrU32 of uint32
    | AttrU64 of uint64
    | AttrDouble of float
    | AttrGuid of int64 * int64
    | AttrStr of string
    | AttrBlob of byte[]
    | AttrUnknown of int64

[<NoEquality; NoComparison>]
type private AttrEntry =
    { mutable Key: int64 * int64
      mutable Value: AttrVal }

[<NoEquality; NoComparison>]
type private AttrBag =
    { mutable Items: AttrEntry[]
      mutable Count: int }

let private makeAttrBag () : AttrBag =
    { Items = [||]; Count = 0 }

let private bagFind (bag: AttrBag) (key: int64 * int64) : int =
    let mutable found = -1
    let mutable i = 0
    while i < bag.Count && found < 0 do
        if guidPairEq bag.Items.[i].Key key then found <- i
        i <- i + 1
    found

let private bagSet (bag: AttrBag) (key: int64 * int64) (v: AttrVal) : unit =
    let idx = bagFind bag key
    if idx >= 0 then
        bag.Items.[idx].Value <- v
    else
        if bag.Count >= bag.Items.Length then
            let newCap = if bag.Items.Length < 8 then 16 else bag.Items.Length * 2
            let grown = Array.zeroCreate<AttrEntry> newCap
            for i = 0 to bag.Count - 1 do grown.[i] <- bag.Items.[i]
            bag.Items <- grown
        bag.Items.[bag.Count] <- { Key = key; Value = v }
        bag.Count <- bag.Count + 1

let private bagDelete (bag: AttrBag) (key: int64 * int64) : unit =
    let idx = bagFind bag key
    if idx >= 0 then
        let last = bag.Count - 1
        if idx <> last then bag.Items.[idx] <- bag.Items.[last]
        bag.Count <- last

let private bagCopyAll (src: AttrBag) (dst: AttrBag) : unit =
    dst.Count <- 0
    for i = 0 to src.Count - 1 do
        bagSet dst src.Items.[i].Key src.Items.[i].Value

let private bagGetU32 (bag: AttrBag) (key: int64 * int64) : uint32 option =
    let idx = bagFind bag key
    if idx < 0 then None
    else
        match bag.Items.[idx].Value with
        | AttrU32 v -> Some v
        | _ -> None

let private bagGetU64 (bag: AttrBag) (key: int64 * int64) : uint64 option =
    let idx = bagFind bag key
    if idx < 0 then None
    else
        match bag.Items.[idx].Value with
        | AttrU64 v -> Some v
        | _ -> None

let private bagGetGuid (bag: AttrBag) (key: int64 * int64) : (int64 * int64) option =
    let idx = bagFind bag key
    if idx < 0 then None
    else
        match bag.Items.[idx].Value with
        | AttrGuid (lo, hi) -> Some (lo, hi)
        | _ -> None

let private bagGetStr (bag: AttrBag) (key: int64 * int64) : string option =
    let idx = bagFind bag key
    if idx < 0 then None
    else
        match bag.Items.[idx].Value with
        | AttrStr s -> Some s
        | _ -> None

// ---- Internal State Records ------------------------------------------------

[<NoEquality; NoComparison>]
type private LeaseReleaseEntry =
    { mutable Active: bool
      mutable Cookie: int64
      mutable Port: MfVideoCodecPort option
      mutable SessionId: int
      mutable LeaseId: int64
      mutable Generation: int64 }

[<NoEquality; NoComparison>]
type private MfBufferState =
    { mutable Active: bool
      mutable RefCount: int
      mutable HeaderMain: int64
      mutable Header2D: int64
      mutable HeaderDxgi: int64
      mutable Buf: BufRef option
      mutable ExternalVa: int64<mfva>
      mutable ExternalHandle: int
      mutable ExternalOffset: int
      mutable MaxLength: int
      mutable CurrentLength: int
      mutable Locked: bool
      mutable Width: int
      mutable Height: int
      mutable Pitch: int
      mutable Fourcc: int
      mutable SubresourceIndex: uint32
      mutable SurfaceObj: int64
      mutable DeviceObj: int64
      mutable CachedTex2D: int64
      mutable DecodedFrame: MfDecodedFrame option
      mutable GpuImport: MfGpuSurfaceImport option
      mutable EncodedPacket: MfEncodedPacket option
      mutable ExtraUnknowns: AttrBag }

[<NoEquality; NoComparison>]
type private MfSampleState =
    { mutable Active: bool
      mutable Flags: uint32
      mutable SampleTime: int64
      mutable SampleDuration: int64
      mutable Buffers: int64[]
      mutable BufferCount: int
      mutable Attrs: AttrBag }

[<NoEquality; NoComparison>]
type private MfDevMgrState =
    { mutable Active: bool
      mutable ResetToken: uint32
      mutable DeviceObj: int64
      mutable NextHandle: int64
      mutable OpenHandle: int64
      mutable Locked: bool }

[<NoEquality; NoComparison>]
type private MfActivateState =
    { mutable Active: bool
      mutable CodecWire: int
      mutable ModeWire: int
      mutable Attrs: AttrBag
      mutable ActiveTransform: int64 }

[<NoEquality; NoComparison>]
type private PendingOutputItem =
    | PendingDecoded of MfDecodedFrame * MfGpuSurfaceImport option
    | PendingEncoded of MfEncodedPacket

[<NoEquality; NoComparison>]
type private MfTransformState =
    { mutable Active: bool
      mutable CodecWire: int
      mutable ModeWire: int
      mutable Port: MfVideoCodecPort option
      mutable SessionId: int
      mutable SessionOpen: bool
      mutable Revoked: bool
      mutable StreamingStarted: bool
      mutable DevMgrObj: int64
      mutable DeviceObj: int64
      mutable Width: int
      mutable Height: int
      mutable FpsNum: int
      mutable FpsDen: int
      mutable BitrateBps: int
      mutable PixelFmtWire: int
      mutable InputTypeObj: int64
      mutable OutputTypeObj: int64
      mutable Attrs: AttrBag
      mutable PendingQueue: PendingOutputItem[]
      mutable PendingHead: int
      mutable PendingCount: int
      mutable DefaultEncodeOutHandle: int }

[<NoEquality; NoComparison>]
type private ComSlot =
    { mutable Active: bool
      mutable RefCount: int
      mutable Kind: int
      mutable PayloadIdx: int
      mutable HeaderObj: int64 }

[<NoEquality; NoComparison>]
type private MfVtables =
    { mutable Ready: bool
      mutable PageBase: int64
      mutable Attributes: int64
      mutable MediaType: int64
      mutable Sample: int64
      mutable MediaBuffer: int64
      mutable Buffer2D: int64
      mutable DxgiBuffer: int64
      mutable DxgiDevMgr: int64
      mutable Activate: int64
      mutable Transform: int64
      mutable GenericObj: int64 }

[<NoEquality; NoComparison>]
type private MfEnvState =
    { mutable StartupCount: int
      mutable LockCount: int
      mutable NextResetToken: uint32
      mutable NextWorkQueueId: uint32
      mutable NextLeaseCookie: int64
      mutable CodecPort: MfVideoCodecPort option
      mutable ComSlots: ComSlot[]
      mutable ComSlotCount: int
      mutable LiveComCount: int64
      mutable AttrBags: AttrBag[]
      mutable AttrBagCount: int
      mutable Samples: MfSampleState[]
      mutable SampleCount: int
      mutable Buffers: MfBufferState[]
      mutable BufferCount: int
      mutable DevMgrs: MfDevMgrState[]
      mutable DevMgrCount: int
      mutable Activates: MfActivateState[]
      mutable ActivateCount: int
      mutable Transforms: MfTransformState[]
      mutable TransformCount: int
      mutable LeaseReleases: LeaseReleaseEntry[]
      mutable LeaseReleaseCount: int
      mutable Vtbl: MfVtables
      mutable BitstreamCopies: int64
      mutable PixelCopies: int64
      mutable DecodeCalls: int64
      mutable EncodeCalls: int64
      mutable DxgiBuffersCreated: int64
      mutable GpuSurfaceImports: int64
      mutable LeasesReleasedOnComDrop: int64
      mutable RevokedRejects: int64 }

let private createMfEnvState () : MfEnvState =
    { StartupCount = 0
      LockCount = 0
      NextResetToken = 1u
      NextWorkQueueId = 1u
      NextLeaseCookie = 1L
      CodecPort = None
      ComSlots = [||]
      ComSlotCount = 0
      LiveComCount = 0L
      AttrBags = [||]
      AttrBagCount = 0
      Samples = [||]
      SampleCount = 0
      Buffers = [||]
      BufferCount = 0
      DevMgrs = [||]
      DevMgrCount = 0
      Activates = [||]
      ActivateCount = 0
      Transforms = [||]
      TransformCount = 0
      LeaseReleases = [||]
      LeaseReleaseCount = 0
      Vtbl =
        { Ready = false
          PageBase = 0L
          Attributes = 0L
          MediaType = 0L
          Sample = 0L
          MediaBuffer = 0L
          Buffer2D = 0L
          DxgiBuffer = 0L
          DxgiDevMgr = 0L
          Activate = 0L
          Transform = 0L
          GenericObj = 0L }
      BitstreamCopies = 0L
      PixelCopies = 0L
      DecodeCalls = 0L
      EncodeCalls = 0L
      DxgiBuffersCreated = 0L
      GpuSurfaceImports = 0L
      LeasesReleasedOnComDrop = 0L
      RevokedRejects = 0L }

// Single immutable binding to the process-instance MF environment state (0 top-level mutables!)
let private envState = createMfEnvState ()

// ---- Helpers: Format / Codec Translation -----------------------------------

let private subtypeToCodecWire (sub: int64 * int64) : int =
    if guidPairEq sub MFVideoFormat_H264 then VC_CODEC_H264
    elif guidPairEq sub MFVideoFormat_HEVC then VC_CODEC_HEVC
    elif guidPairEq sub MFVideoFormat_VP90 then VC_CODEC_VP9
    elif guidPairEq sub MFVideoFormat_AV01 then VC_CODEC_AV1
    else 0

let private codecWireToSubtype (c: int) : int64 * int64 =
    match c with
    | VC_CODEC_H264 -> MFVideoFormat_H264
    | VC_CODEC_HEVC -> MFVideoFormat_HEVC
    | VC_CODEC_VP9 -> MFVideoFormat_VP90
    | VC_CODEC_AV1 -> MFVideoFormat_AV01
    | _ -> (0L, 0L)

let private codecWireToMask (c: int) : int =
    match c with
    | VC_CODEC_H264 -> VC_MASK_H264
    | VC_CODEC_HEVC -> VC_MASK_HEVC
    | VC_CODEC_VP9 -> VC_MASK_VP9
    | VC_CODEC_AV1 -> VC_MASK_AV1
    | _ -> 0

let private subtypeToPixFmtWire (sub: int64 * int64) : int =
    if guidPairEq sub MFVideoFormat_NV12 then VC_PIXFMT_NV12
    elif guidPairEq sub MFVideoFormat_P010 then VC_PIXFMT_P010
    elif guidPairEq sub MFVideoFormat_ARGB32 then VC_PIXFMT_BGRA8
    else 0

let private pixFmtWireToSubtype (f: int) : int64 * int64 =
    match f with
    | VC_PIXFMT_NV12 -> MFVideoFormat_NV12
    | VC_PIXFMT_P010 -> MFVideoFormat_P010
    | VC_PIXFMT_BGRA8 -> MFVideoFormat_ARGB32
    | _ -> MFVideoFormat_NV12

let private pixFmtWireToDxgiFmt (f: int) : int =
    match f with
    | VC_PIXFMT_NV12 -> DXGI_FORMAT_NV12
    | VC_PIXFMT_P010 -> DXGI_FORMAT_P010
    | VC_PIXFMT_BGRA8 -> DXGI_FORMAT_B8G8R8A8_UNORM
    | _ -> DXGI_FORMAT_NV12

let private pixFmtWireToFourcc (f: int) : int =
    match f with
    | VC_PIXFMT_NV12 -> FOURCC_NV12
    | VC_PIXFMT_P010 -> FOURCC_P010
    | VC_PIXFMT_BGRA8 -> FOURCC_ARGB32
    | _ -> FOURCC_NV12

let private fourccToPixFmtWire (fcc: int) : int =
    match fcc with
    | FOURCC_NV12 -> VC_PIXFMT_NV12
    | FOURCC_P010 -> VC_PIXFMT_P010
    | FOURCC_ARGB32 -> VC_PIXFMT_BGRA8
    | _ -> VC_PIXFMT_NV12

let private dxgiFmtToFourcc (fmt: int) : int =
    match fmt with
    | DXGI_FORMAT_NV12 -> FOURCC_NV12
    | DXGI_FORMAT_P010 -> FOURCC_P010
    | _ -> FOURCC_ARGB32

let private codecClsid (codecWire: int) (modeWire: int) : int64 * int64 =
    match modeWire, codecWire with
    | VC_MODE_DECODE, VC_CODEC_H264 -> CLSID_RbtH264DecoderMft
    | VC_MODE_DECODE, VC_CODEC_HEVC -> CLSID_RbtHevcDecoderMft
    | VC_MODE_DECODE, VC_CODEC_VP9 -> CLSID_RbtVp9DecoderMft
    | VC_MODE_DECODE, VC_CODEC_AV1 -> CLSID_RbtAv1DecoderMft
    | VC_MODE_ENCODE, VC_CODEC_H264 -> CLSID_RbtH264EncoderMft
    | VC_MODE_ENCODE, VC_CODEC_HEVC -> CLSID_RbtHevcEncoderMft
    | _ -> (0L, 0L)

let private codecFriendlyName (backendName: string) (codecWire: int) (modeWire: int) : string =
    let cname =
        match codecWire with
        | VC_CODEC_H264 -> "H264"
        | VC_CODEC_HEVC -> "HEVC"
        | VC_CODEC_VP9 -> "VP9"
        | VC_CODEC_AV1 -> "AV1"
        | _ -> "Video"
    let mname = if modeWire = VC_MODE_DECODE then "Decoder" else "Encoder"
    "RBT-OS " + backendName + " " + cname + " HW " + mname

let private packU32Pair (hi: int) (lo: int) : uint64 =
    ((uint64 (uint32 hi)) <<< 32) ||| (uint64 (uint32 lo))

let private unpackHi32 (v: uint64) : int = int (uint32 (v >>> 32))
let private unpackLo32 (v: uint64) : int = int (uint32 (v &&& 0xFFFFFFFFUL))

let private alignUpVal (v: int) (a: int) : int =
    if a <= 1 then v else ((v + a - 1) / a) * a

let private calc2DPlaneLayout (fourcc: int) (w: int) (h: int) : struct (int * int) =
    if w <= 0 || h <= 0 then struct (0, 0)
    else
        match fourcc with
        | FOURCC_NV12 ->
            let stride = alignUpVal w 64
            let total = stride * h + stride * ((h + 1) / 2)
            struct (stride, total)
        | FOURCC_P010 ->
            let stride = alignUpVal (w * 2) 64
            let total = stride * h + stride * ((h + 1) / 2)
            struct (stride, total)
        | _ ->
            let stride = alignUpVal (w * 4) 64
            struct (stride, stride * h)

// ---- Cleaner-Backed Lease Release Registry ---------------------------------

let private registerLeaseRelease (port: MfVideoCodecPort) (sessionId: int) (leaseId: int64) (gen: int64) : int64 =
    let cookie = envState.NextLeaseCookie
    envState.NextLeaseCookie <- cookie + 1L
    let mutable idx = -1
    let mutable i = 0
    while i < envState.LeaseReleaseCount && idx < 0 do
        if not envState.LeaseReleases.[i].Active then idx <- i
        i <- i + 1
    if idx < 0 then
        let cap = envState.LeaseReleases.Length
        if envState.LeaseReleaseCount >= cap then
            let newCap = if cap < 16 then 32 else cap * 2
            let grown = Array.zeroCreate<LeaseReleaseEntry> newCap
            for j = 0 to cap - 1 do grown.[j] <- envState.LeaseReleases.[j]
            envState.LeaseReleases <- grown
        idx <- envState.LeaseReleaseCount
        envState.LeaseReleaseCount <- envState.LeaseReleaseCount + 1
        envState.LeaseReleases.[idx] <-
            { Active = true; Cookie = cookie; Port = Some port; SessionId = sessionId; LeaseId = leaseId; Generation = gen }
    else
        let e = envState.LeaseReleases.[idx]
        e.Active <- true
        e.Cookie <- cookie
        e.Port <- Some port
        e.SessionId <- sessionId
        e.LeaseId <- leaseId
        e.Generation <- gen
    cookie

/// Top-level non-capturing callback invoked by `EnvironmentBuffers` when the last
/// `BufRef` reference to a zero-copy `DecodedFrameLease` drops to 0 (either on COM
/// `Release()` or automatically via Cheney GC cleaner!).
let private onMfLeaseBufZero (cookie: int64) : unit =
    let mutable i = 0
    let mutable doneFlag = false
    while i < envState.LeaseReleaseCount && not doneFlag do
        let e = envState.LeaseReleases.[i]
        if e.Active && e.Cookie = cookie then
            e.Active <- false
            let portOpt = e.Port
            let sid = e.SessionId
            let lid = e.LeaseId
            let gen = e.Generation
            e.Port <- None
            doneFlag <- true
            match portOpt with
            | Some port ->
                match port.ReleaseDecodedLease sid lid gen with
                | Ok () -> envState.LeasesReleasedOnComDrop <- envState.LeasesReleasedOnComDrop + 1L
                | Error _ -> ()
            | None -> ()
        i <- i + 1

// ---- COM Slot Table Management ---------------------------------------------

let private allocComSlot (vtbl: int64) (kind: int) (payloadIdx: int) : int64 =
    let mutable idx = -1
    let mutable i = 0
    while i < envState.ComSlotCount && idx < 0 do
        if not envState.ComSlots.[i].Active then idx <- i
        i <- i + 1
    if idx < 0 then
        let cap = envState.ComSlots.Length
        if envState.ComSlotCount >= cap then
            let newCap = if cap < 32 then 64 else cap * 2
            let grown = Array.zeroCreate<ComSlot> newCap
            for j = 0 to cap - 1 do grown.[j] <- envState.ComSlots.[j]
            envState.ComSlots <- grown
        idx <- envState.ComSlotCount
        envState.ComSlotCount <- envState.ComSlotCount + 1
        envState.ComSlots.[idx] <- { Active = false; RefCount = 0; Kind = 0; PayloadIdx = -1; HeaderObj = 0L }
    let slotId = idx + 1
    let hdr = allocComHeader vtbl slotId kind
    if hdr = 0L then 0L
    else
        let s = envState.ComSlots.[idx]
        s.Active <- true
        s.RefCount <- 1
        s.Kind <- kind
        s.PayloadIdx <- payloadIdx
        s.HeaderObj <- hdr
        envState.LiveComCount <- envState.LiveComCount + 1L
        hdr

let private tryGetComSlot (self: int64) : ComSlot option =
    if self = 0L then None
    else
        let k = comHeaderKind self
        if k < KindAttributes || k > KindGenericObj then None
        else
            let sid = comHeaderSlot self
            if sid <= 0 || sid > envState.ComSlotCount then None
            else
                let s = envState.ComSlots.[sid - 1]
                if s.Active && s.HeaderObj = self then Some s else None

let private freeComSlotByHeader (hdr: int64) : unit =
    match tryGetComSlot hdr with
    | None -> ()
    | Some s ->
        s.Active <- false
        s.RefCount <- 0
        s.Kind <- 0
        s.PayloadIdx <- -1
        s.HeaderObj <- 0L
        freeComHeader hdr
        if envState.LiveComCount > 0L then
            envState.LiveComCount <- envState.LiveComCount - 1L

let private allocAttrBagPayload () : int =
    let cap = envState.AttrBags.Length
    if envState.AttrBagCount >= cap then
        let newCap = if cap < 16 then 32 else cap * 2
        let grown = Array.zeroCreate<AttrBag> newCap
        for j = 0 to cap - 1 do grown.[j] <- envState.AttrBags.[j]
        envState.AttrBags <- grown
    let idx = envState.AttrBagCount
    envState.AttrBagCount <- idx + 1
    envState.AttrBags.[idx] <- makeAttrBag ()
    idx

let private allocBufferPayload () : int =
    let mutable idx = -1
    let mutable i = 0
    while i < envState.BufferCount && idx < 0 do
        if not envState.Buffers.[i].Active then idx <- i
        i <- i + 1
    if idx < 0 then
        let cap = envState.Buffers.Length
        if envState.BufferCount >= cap then
            let newCap = if cap < 16 then 32 else cap * 2
            let grown = Array.zeroCreate<MfBufferState> newCap
            for j = 0 to cap - 1 do grown.[j] <- envState.Buffers.[j]
            envState.Buffers <- grown
        idx <- envState.BufferCount
        envState.BufferCount <- idx + 1
    envState.Buffers.[idx] <-
        { Active = true
          RefCount = 1
          HeaderMain = 0L
          Header2D = 0L
          HeaderDxgi = 0L
          Buf = None
          ExternalVa = mfVaOf 0L
          ExternalHandle = 0
          ExternalOffset = 0
          MaxLength = 0
          CurrentLength = 0
          Locked = false
          Width = 0
          Height = 0
          Pitch = 0
          Fourcc = 0
          SubresourceIndex = 0u
          SurfaceObj = 0L
          DeviceObj = 0L
          CachedTex2D = 0L
          DecodedFrame = None
          GpuImport = None
          EncodedPacket = None
          ExtraUnknowns = makeAttrBag () }
    idx

let private allocSamplePayload () : int =
    let mutable idx = -1
    let mutable i = 0
    while i < envState.SampleCount && idx < 0 do
        if not envState.Samples.[i].Active then idx <- i
        i <- i + 1
    if idx < 0 then
        let cap = envState.Samples.Length
        if envState.SampleCount >= cap then
            let newCap = if cap < 16 then 32 else cap * 2
            let grown = Array.zeroCreate<MfSampleState> newCap
            for j = 0 to cap - 1 do grown.[j] <- envState.Samples.[j]
            envState.Samples <- grown
        idx <- envState.SampleCount
        envState.SampleCount <- idx + 1
    envState.Samples.[idx] <-
        { Active = true
          Flags = 0u
          SampleTime = 0L
          SampleDuration = 0L
          Buffers = Array.zeroCreate<int64> 4
          BufferCount = 0
          Attrs = makeAttrBag () }
    idx

let private allocDevMgrPayload (tok: uint32) : int =
    let mutable idx = -1
    let mutable i = 0
    while i < envState.DevMgrCount && idx < 0 do
        if not envState.DevMgrs.[i].Active then idx <- i
        i <- i + 1
    if idx < 0 then
        let cap = envState.DevMgrs.Length
        if envState.DevMgrCount >= cap then
            let newCap = if cap < 8 then 16 else cap * 2
            let grown = Array.zeroCreate<MfDevMgrState> newCap
            for j = 0 to cap - 1 do grown.[j] <- envState.DevMgrs.[j]
            envState.DevMgrs <- grown
        idx <- envState.DevMgrCount
        envState.DevMgrCount <- idx + 1
    envState.DevMgrs.[idx] <-
        { Active = true
          ResetToken = tok
          DeviceObj = 0L
          NextHandle = 0x100L
          OpenHandle = 0L
          Locked = false }
    idx

let private allocActivatePayload (codecWire: int) (modeWire: int) : int =
    let mutable idx = -1
    let mutable i = 0
    while i < envState.ActivateCount && idx < 0 do
        if not envState.Activates.[i].Active then idx <- i
        i <- i + 1
    if idx < 0 then
        let cap = envState.Activates.Length
        if envState.ActivateCount >= cap then
            let newCap = if cap < 8 then 16 else cap * 2
            let grown = Array.zeroCreate<MfActivateState> newCap
            for j = 0 to cap - 1 do grown.[j] <- envState.Activates.[j]
            envState.Activates <- grown
        idx <- envState.ActivateCount
        envState.ActivateCount <- idx + 1
    envState.Activates.[idx] <-
        { Active = true
          CodecWire = codecWire
          ModeWire = modeWire
          Attrs = makeAttrBag ()
          ActiveTransform = 0L }
    idx

let private allocTransformPayload (codecWire: int) (modeWire: int) (port: MfVideoCodecPort) : int =
    let mutable idx = -1
    let mutable i = 0
    while i < envState.TransformCount && idx < 0 do
        if not envState.Transforms.[i].Active then idx <- i
        i <- i + 1
    if idx < 0 then
        let cap = envState.Transforms.Length
        if envState.TransformCount >= cap then
            let newCap = if cap < 8 then 16 else cap * 2
            let grown = Array.zeroCreate<MfTransformState> newCap
            for j = 0 to cap - 1 do grown.[j] <- envState.Transforms.[j]
            envState.Transforms <- grown
        idx <- envState.TransformCount
        envState.TransformCount <- idx + 1
    let attrs = makeAttrBag ()
    bagSet attrs MF_SA_D3D11_AWARE (AttrU32 1u)
    bagSet attrs MF_SA_D3D11_SHARED (AttrU32 1u)
    bagSet attrs MFT_SUPPORT_DYNAMIC_FORMAT_CHANGE (AttrU32 1u)
    bagSet attrs MFT_FRIENDLY_NAME_Attribute (AttrStr (codecFriendlyName port.BackendName codecWire modeWire))
    bagSet attrs MFT_TRANSFORM_CLSID_Attribute (AttrGuid (codecClsid codecWire modeWire))
    envState.Transforms.[idx] <-
        { Active = true
          CodecWire = codecWire
          ModeWire = modeWire
          Port = Some port
          SessionId = 0
          SessionOpen = false
          Revoked = false
          StreamingStarted = false
          DevMgrObj = 0L
          DeviceObj = 0L
          Width = 1920
          Height = 1080
          FpsNum = 60
          FpsDen = 1
          BitrateBps = 4000000
          PixelFmtWire = VC_PIXFMT_NV12
          InputTypeObj = 0L
          OutputTypeObj = 0L
          Attrs = attrs
          PendingQueue = Array.zeroCreate<PendingOutputItem> 16
          PendingHead = 0
          PendingCount = 0
          DefaultEncodeOutHandle = 0 }
    idx

let private tryGetAttrBag (self: int64) : AttrBag option =
    match tryGetComSlot self with
    | Some s when (s.Kind = KindAttributes || s.Kind = KindMediaType) && s.PayloadIdx >= 0 && s.PayloadIdx < envState.AttrBagCount ->
        Some envState.AttrBags.[s.PayloadIdx]
    | Some s when s.Kind = KindSample && s.PayloadIdx >= 0 && s.PayloadIdx < envState.SampleCount ->
        Some envState.Samples.[s.PayloadIdx].Attrs
    | Some s when s.Kind = KindActivate && s.PayloadIdx >= 0 && s.PayloadIdx < envState.ActivateCount ->
        Some envState.Activates.[s.PayloadIdx].Attrs
    | _ -> None

let private tryGetBufferState (self: int64) : MfBufferState option =
    match tryGetComSlot self with
    | Some s when (s.Kind = KindMediaBuffer || s.Kind = Kind2DBuffer || s.Kind = KindDxgiBuffer)
                  && s.PayloadIdx >= 0 && s.PayloadIdx < envState.BufferCount ->
        let b = envState.Buffers.[s.PayloadIdx]
        if b.Active then Some b else None
    | _ -> None

let private bufferRawBase (b: MfBufferState) : int64 =
    match b.Buf with
    | Some r -> EnvironmentBuffers.addr r + int64 b.ExternalOffset
    | None ->
        let ext = mfVaRaw b.ExternalVa
        if ext <> 0L then ext + int64 b.ExternalOffset else 0L

// ---- Forward-mutually-recursive COM AddRef / Release / Teardown ------------

let private releasePendingOutputs (t: MfTransformState) : unit =
    while t.PendingCount > 0 do
        let item = t.PendingQueue.[t.PendingHead]
        t.PendingHead <- (t.PendingHead + 1) % t.PendingQueue.Length
        t.PendingCount <- t.PendingCount - 1
        match item, t.Port with
        | PendingDecoded (df, _), Some port ->
            port.ReleaseDecodedLease df.SessionId df.LeaseId df.Generation |> ignore
        | _ -> ()

let private teardownTransformSession (t: MfTransformState) : unit =
    releasePendingOutputs t
    if t.SessionOpen then
        t.SessionOpen <- false
        match t.Port with
        | Some port -> port.CloseSession t.SessionId
        | None -> ()
    t.SessionId <- 0

let rec private addRefCom (self: int64) : uint32 =
    match tryGetComSlot self with
    | None -> 0u
    | Some s ->
        if s.Kind = KindMediaBuffer || s.Kind = Kind2DBuffer || s.Kind = KindDxgiBuffer then
            let b = envState.Buffers.[s.PayloadIdx]
            b.RefCount <- b.RefCount + 1
            uint32 b.RefCount
        else
            s.RefCount <- s.RefCount + 1
            uint32 s.RefCount

and private releaseCom (self: int64) : uint32 =
    if self = 0L then 0u
    else
        match tryGetComSlot self with
        | None -> 0u
        | Some s ->
            if s.Kind = KindMediaBuffer || s.Kind = Kind2DBuffer || s.Kind = KindDxgiBuffer then
                let b = envState.Buffers.[s.PayloadIdx]
                b.RefCount <- b.RefCount - 1
                if b.RefCount > 0 then uint32 b.RefCount
                else
                    b.Active <- false
                    let hMain = b.HeaderMain
                    let h2D = b.Header2D
                    let hDxgi = b.HeaderDxgi
                    let bufOpt = b.Buf
                    let surfObj = b.SurfaceObj
                    let texObj = b.CachedTex2D
                    b.HeaderMain <- 0L
                    b.Header2D <- 0L
                    b.HeaderDxgi <- 0L
                    b.Buf <- None
                    b.SurfaceObj <- 0L
                    b.CachedTex2D <- 0L
                    b.DecodedFrame <- None
                    b.GpuImport <- None
                    b.EncodedPacket <- None
                    if hMain <> 0L then freeComSlotByHeader hMain
                    if h2D <> 0L then freeComSlotByHeader h2D
                    if hDxgi <> 0L then freeComSlotByHeader hDxgi
                    if texObj <> 0L then releaseD3dComPtr texObj |> ignore
                    if surfObj <> 0L then releaseD3dComPtr surfObj |> ignore
                    match bufOpt with
                    | Some r -> EnvironmentBuffers.release r
                    | None -> ()
                    0u
            else
                s.RefCount <- s.RefCount - 1
                if s.RefCount > 0 then uint32 s.RefCount
                else
                    let kind = s.Kind
                    let pIdx = s.PayloadIdx
                    freeComSlotByHeader self
                    match kind with
                    | KindSample when pIdx >= 0 && pIdx < envState.SampleCount ->
                        let sm = envState.Samples.[pIdx]
                        sm.Active <- false
                        for i = 0 to sm.BufferCount - 1 do
                            let bh = sm.Buffers.[i]
                            if bh <> 0L then releaseCom bh |> ignore
                            sm.Buffers.[i] <- 0L
                        sm.BufferCount <- 0
                    | KindDxgiDevMgr when pIdx >= 0 && pIdx < envState.DevMgrCount ->
                        let dm = envState.DevMgrs.[pIdx]
                        dm.Active <- false
                        if dm.DeviceObj <> 0L then
                            releaseD3dComPtr dm.DeviceObj |> ignore
                            dm.DeviceObj <- 0L
                    | KindActivate when pIdx >= 0 && pIdx < envState.ActivateCount ->
                        let ac = envState.Activates.[pIdx]
                        ac.Active <- false
                        ac.ActiveTransform <- 0L
                    | KindTransform when pIdx >= 0 && pIdx < envState.TransformCount ->
                        let tr = envState.Transforms.[pIdx]
                        tr.Active <- false
                        teardownTransformSession tr
                        if tr.InputTypeObj <> 0L then
                            releaseCom tr.InputTypeObj |> ignore
                            tr.InputTypeObj <- 0L
                        if tr.OutputTypeObj <> 0L then
                            releaseCom tr.OutputTypeObj |> ignore
                            tr.OutputTypeObj <- 0L
                        if tr.DevMgrObj <> 0L then
                            releaseCom tr.DevMgrObj |> ignore
                            tr.DevMgrObj <- 0L
                        if tr.DeviceObj <> 0L then
                            releaseD3dComPtr tr.DeviceObj |> ignore
                            tr.DeviceObj <- 0L
                        tr.Port <- None
                    | _ -> ()
                    0u

// ---- IUnknown Implementation -----------------------------------------------

[<NativeCallable>]
let private mfQueryInterface (self: int64) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then MF_E_POINTER
    else
        write64 ppv 0L
        match tryGetComSlot self with
        | None -> MF_E_NOINTERFACE
        | Some s ->
            match s.Kind with
            | KindMediaBuffer | Kind2DBuffer | KindDxgiBuffer ->
                let b = envState.Buffers.[s.PayloadIdx]
                if guidEquals riid IID_IUnknown || guidEquals riid IID_IMFMediaBuffer then
                    if b.HeaderMain = 0L then
                        b.HeaderMain <- allocComSlot envState.Vtbl.MediaBuffer KindMediaBuffer s.PayloadIdx
                    if b.HeaderMain = 0L then MF_E_OUTOFMEMORY
                    else
                        b.RefCount <- b.RefCount + 1
                        write64 ppv b.HeaderMain
                        MF_S_OK
                elif guidEquals riid IID_IMF2DBuffer && (b.Pitch > 0 || b.Width > 0) then
                    if b.Header2D = 0L then
                        b.Header2D <- allocComSlot envState.Vtbl.Buffer2D Kind2DBuffer s.PayloadIdx
                    if b.Header2D = 0L then MF_E_OUTOFMEMORY
                    else
                        b.RefCount <- b.RefCount + 1
                        write64 ppv b.Header2D
                        MF_S_OK
                elif guidEquals riid IID_IMFDXGIBuffer && (Option.isSome b.DecodedFrame || Option.isSome b.GpuImport || b.SurfaceObj <> 0L || b.HeaderDxgi <> 0L) then
                    if b.HeaderDxgi = 0L then
                        b.HeaderDxgi <- allocComSlot envState.Vtbl.DxgiBuffer KindDxgiBuffer s.PayloadIdx
                    if b.HeaderDxgi = 0L then MF_E_OUTOFMEMORY
                    else
                        b.RefCount <- b.RefCount + 1
                        write64 ppv b.HeaderDxgi
                        MF_S_OK
                else MF_E_NOINTERFACE
            | k ->
                let ok =
                    guidEquals riid IID_IUnknown
                    || match k with
                       | KindAttributes -> guidEquals riid IID_IMFAttributes
                       | KindMediaType -> guidEquals riid IID_IMFMediaType || guidEquals riid IID_IMFAttributes
                       | KindSample -> guidEquals riid IID_IMFSample || guidEquals riid IID_IMFAttributes
                       | KindDxgiDevMgr -> guidEquals riid IID_IMFDXGIDeviceManager
                       | KindActivate -> guidEquals riid IID_IMFActivate || guidEquals riid IID_IMFAttributes
                       | KindTransform -> guidEquals riid IID_IMFTransform
                       | _ -> false
                if ok then
                    s.RefCount <- s.RefCount + 1
                    write64 ppv self
                    MF_S_OK
                else MF_E_NOINTERFACE

[<NativeCallable>]
let private mfAddRef (self: int64) : uint32 = addRefCom self

[<NativeCallable>]
let private mfRelease (self: int64) : uint32 = releaseCom self

[<NativeCallable>]
let private mfStubNotImpl (_self: int64) : int = MF_E_NOTIMPL

[<NativeCallable>]
let private mfStubOk (_self: int64) : int = MF_S_OK

// ---- IMFAttributes Methods (slots 3..32) -----------------------------------

[<NativeCallable>]
let private attrGetUINT32 (self: int64) (guidKey: int64) (punValue: int64) : int =
    if guidKey = 0L || punValue = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag ->
            match bagGetU32 bag (readGuidFrom guidKey) with
            | Some v -> write32 punValue (int v); MF_S_OK
            | None -> MF_E_ATTRIBUTENOTFOUND

[<NativeCallable>]
let private attrGetUINT64 (self: int64) (guidKey: int64) (punValue: int64) : int =
    if guidKey = 0L || punValue = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag ->
            match bagGetU64 bag (readGuidFrom guidKey) with
            | Some v -> write64 punValue (int64 v); MF_S_OK
            | None -> MF_E_ATTRIBUTENOTFOUND

[<NativeCallable>]
let private attrGetDouble (self: int64) (guidKey: int64) (pfValue: int64) : int =
    if guidKey = 0L || pfValue = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag ->
            let idx = bagFind bag (readGuidFrom guidKey)
            if idx < 0 then MF_E_ATTRIBUTENOTFOUND
            else
                match bag.Items.[idx].Value with
                | AttrDouble d -> write64 pfValue (System.BitConverter.DoubleToInt64Bits(d)); MF_S_OK
                | _ -> MF_E_INVALIDTYPE

[<NativeCallable>]
let private attrGetGUID (self: int64) (guidKey: int64) (pguidValue: int64) : int =
    if guidKey = 0L || pguidValue = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag ->
            match bagGetGuid bag (readGuidFrom guidKey) with
            | Some g -> writeGuidTo pguidValue g; MF_S_OK
            | None -> MF_E_ATTRIBUTENOTFOUND

[<NativeCallable>]
let private attrGetStringLength (self: int64) (guidKey: int64) (pcchLength: int64) : int =
    if guidKey = 0L || pcchLength = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag ->
            match bagGetStr bag (readGuidFrom guidKey) with
            | Some s -> write32 pcchLength s.Length; MF_S_OK
            | None -> MF_E_ATTRIBUTENOTFOUND

[<NativeCallable>]
let private attrGetString (self: int64) (guidKey: int64) (pwszValue: int64) (cchBufSize: uint32) (pcchLength: int64) : int =
    if guidKey = 0L || pwszValue = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag ->
            match bagGetStr bag (readGuidFrom guidKey) with
            | None -> MF_E_ATTRIBUTENOTFOUND
            | Some s ->
                if int cchBufSize <= s.Length then MF_E_BUFFERTOOSMALL
                else
                    let written = writeWideString pwszValue (int cchBufSize) s
                    if pcchLength <> 0L then write32 pcchLength written
                    MF_S_OK

[<NativeCallable>]
let private attrGetAllocatedString (self: int64) (guidKey: int64) (ppwszValue: int64) (pcchLength: int64) : int =
    if guidKey = 0L || ppwszValue = 0L then MF_E_POINTER
    else
        write64 ppwszValue 0L
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag ->
            match bagGetStr bag (readGuidFrom guidKey) with
            | None -> MF_E_ATTRIBUTENOTFOUND
            | Some s ->
                let mem = mfCoTaskMemAlloc (int64 (s.Length + 1) * 2L)
                if mem = 0L then MF_E_OUTOFMEMORY
                else
                    let written = writeWideString mem (s.Length + 1) s
                    write64 ppwszValue mem
                    if pcchLength <> 0L then write32 pcchLength written
                    MF_S_OK

[<NativeCallable>]
let private attrGetBlobSize (self: int64) (guidKey: int64) (pcbBlobSize: int64) : int =
    if guidKey = 0L || pcbBlobSize = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag ->
            let idx = bagFind bag (readGuidFrom guidKey)
            if idx < 0 then MF_E_ATTRIBUTENOTFOUND
            else
                match bag.Items.[idx].Value with
                | AttrBlob arr -> write32 pcbBlobSize arr.Length; MF_S_OK
                | _ -> MF_E_INVALIDTYPE

[<NativeCallable>]
let private attrGetBlob (self: int64) (guidKey: int64) (pBuf: int64) (cbBufSize: uint32) (pcbBlobSize: int64) : int =
    if guidKey = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag ->
            let idx = bagFind bag (readGuidFrom guidKey)
            if idx < 0 then MF_E_ATTRIBUTENOTFOUND
            else
                match bag.Items.[idx].Value with
                | AttrBlob arr ->
                    if pcbBlobSize <> 0L then write32 pcbBlobSize arr.Length
                    if pBuf <> 0L then
                        if int cbBufSize < arr.Length then MF_E_BUFFERTOOSMALL
                        else
                            for i = 0 to arr.Length - 1 do write8 (pBuf + int64 i) (int arr.[i])
                            MF_S_OK
                    else MF_S_OK
                | _ -> MF_E_INVALIDTYPE

[<NativeCallable>]
let private attrGetUnknown (self: int64) (guidKey: int64) (riid: int64) (ppv: int64) : int =
    if guidKey = 0L || ppv = 0L then MF_E_POINTER
    else
        write64 ppv 0L
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag ->
            let idx = bagFind bag (readGuidFrom guidKey)
            if idx < 0 then MF_E_ATTRIBUTENOTFOUND
            else
                match bag.Items.[idx].Value with
                | AttrUnknown u when u <> 0L ->
                    if Option.isSome (tryGetComSlot u) then mfQueryInterface u riid ppv
                    else
                        addRefD3dComPtr u |> ignore
                        write64 ppv u
                        MF_S_OK
                | _ -> MF_E_ATTRIBUTENOTFOUND

[<NativeCallable>]
let private attrDeleteItem (self: int64) (guidKey: int64) : int =
    if guidKey = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag -> bagDelete bag (readGuidFrom guidKey); MF_S_OK

[<NativeCallable>]
let private attrDeleteAllItems (self: int64) : int =
    match tryGetAttrBag self with
    | None -> MF_E_INVALIDARG
    | Some bag -> bag.Count <- 0; MF_S_OK

[<NativeCallable>]
let private attrSetUINT32 (self: int64) (guidKey: int64) (unValue: uint32) : int =
    if guidKey = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag -> bagSet bag (readGuidFrom guidKey) (AttrU32 unValue); MF_S_OK

[<NativeCallable>]
let private attrSetUINT64 (self: int64) (guidKey: int64) (unValue: uint64) : int =
    if guidKey = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag -> bagSet bag (readGuidFrom guidKey) (AttrU64 unValue); MF_S_OK

[<NativeCallable>]
let private attrSetDouble (self: int64) (guidKey: int64) (fValue: float) : int =
    if guidKey = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag -> bagSet bag (readGuidFrom guidKey) (AttrDouble fValue); MF_S_OK

[<NativeCallable>]
let private attrSetGUID (self: int64) (guidKey: int64) (guidValue: int64) : int =
    if guidKey = 0L || guidValue = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag -> bagSet bag (readGuidFrom guidKey) (AttrGuid (readGuidFrom guidValue)); MF_S_OK

let private readWideStr (src: int64) (maxChars: int) : string =
    if src = 0L then ""
    else
        let mutable n = 0
        while n < maxChars && readU16 (src + int64 n * 2L) <> 0 do n <- n + 1
        let chars = Array.zeroCreate<char> n
        for i = 0 to n - 1 do chars.[i] <- char (readU16 (src + int64 i * 2L))
        String(chars)

[<NativeCallable>]
let private attrSetString (self: int64) (guidKey: int64) (wszValue: int64) : int =
    if guidKey = 0L || wszValue = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag -> bagSet bag (readGuidFrom guidKey) (AttrStr (readWideStr wszValue 2048)); MF_S_OK

[<NativeCallable>]
let private attrSetBlob (self: int64) (guidKey: int64) (pBuf: int64) (cbBufSize: uint32) : int =
    if guidKey = 0L then MF_E_POINTER
    elif cbBufSize > 0u && pBuf = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag ->
            let n = min (int cbBufSize) 4096
            let arr = Array.zeroCreate<byte> n
            for i = 0 to n - 1 do arr.[i] <- byte (readU8 (pBuf + int64 i))
            bagSet bag (readGuidFrom guidKey) (AttrBlob arr)
            MF_S_OK

[<NativeCallable>]
let private attrSetUnknown (self: int64) (guidKey: int64) (pUnknown: int64) : int =
    if guidKey = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag ->
            bagSet bag (readGuidFrom guidKey) (AttrUnknown pUnknown)
            MF_S_OK

[<NativeCallable>]
let private attrGetCount (self: int64) (pcItems: int64) : int =
    if pcItems = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag -> write32 pcItems bag.Count; MF_S_OK

[<NativeCallable>]
let private attrCopyAllItems (self: int64) (pDest: int64) : int =
    if pDest = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self, tryGetAttrBag pDest with
        | Some src, Some dst -> bagCopyAll src dst; MF_S_OK
        | _ -> MF_E_INVALIDARG

// ---- IMFMediaType Methods (slots 33..37) -----------------------------------

[<NativeCallable>]
let private mtGetMajorType (self: int64) (outMajorType: int64) : int =
    if outMajorType = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag ->
            match bagGetGuid bag MF_MT_MAJOR_TYPE with
            | Some g -> writeGuidTo outMajorType g; MF_S_OK
            | None -> MF_E_ATTRIBUTENOTFOUND

[<NativeCallable>]
let private mtIsCompressedFormat (self: int64) (pfCompressed: int64) : int =
    if pfCompressed = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self with
        | None -> MF_E_INVALIDARG
        | Some bag ->
            let compressed =
                match bagGetGuid bag MF_MT_SUBTYPE with
                | Some sub -> subtypeToCodecWire sub <> 0
                | None -> false
            write32 pfCompressed (if compressed then 1 else 0)
            MF_S_OK

[<NativeCallable>]
let private mtIsEqual (self: int64) (pIMediaType: int64) (pdwFlags: int64) : int =
    if pIMediaType = 0L then MF_E_POINTER
    else
        match tryGetAttrBag self, tryGetAttrBag pIMediaType with
        | Some a, Some b ->
            let majorEq =
                match bagGetGuid a MF_MT_MAJOR_TYPE, bagGetGuid b MF_MT_MAJOR_TYPE with
                | Some x, Some y -> guidPairEq x y
                | _ -> false
            let subEq =
                match bagGetGuid a MF_MT_SUBTYPE, bagGetGuid b MF_MT_SUBTYPE with
                | Some x, Some y -> guidPairEq x y
                | _ -> false
            let flags = (if majorEq then 1 else 0) ||| (if subEq then 2 else 0)
            if pdwFlags <> 0L then write32 pdwFlags flags
            if majorEq && subEq then MF_S_OK else MF_S_FALSE
        | _ -> MF_E_INVALIDARG

// ---- IMFMediaBuffer / IMF2DBuffer / IMFDXGIBuffer Methods ------------------

[<NativeCallable>]
let private bufLock (self: int64) (ppbBuffer: int64) (pcbMaxLength: int64) (pcbCurrentLength: int64) : int =
    if ppbBuffer = 0L then MF_E_POINTER
    else
        match tryGetBufferState self with
        | None -> MF_E_INVALIDARG
        | Some b ->
            let baseMem = bufferRawBase b
            if baseMem = 0L then MF_E_FAIL
            else
                b.Locked <- true
                write64 ppbBuffer baseMem
                if pcbMaxLength <> 0L then write32 pcbMaxLength b.MaxLength
                if pcbCurrentLength <> 0L then write32 pcbCurrentLength b.CurrentLength
                MF_S_OK

[<NativeCallable>]
let private bufUnlock (self: int64) : int =
    match tryGetBufferState self with
    | None -> MF_E_INVALIDARG
    | Some b -> b.Locked <- false; MF_S_OK

[<NativeCallable>]
let private bufGetCurrentLength (self: int64) (pcbCurrentLength: int64) : int =
    if pcbCurrentLength = 0L then MF_E_POINTER
    else
        match tryGetBufferState self with
        | None -> MF_E_INVALIDARG
        | Some b -> write32 pcbCurrentLength b.CurrentLength; MF_S_OK

[<NativeCallable>]
let private bufSetCurrentLength (self: int64) (cbCurrentLength: uint32) : int =
    match tryGetBufferState self with
    | None -> MF_E_INVALIDARG
    | Some b ->
        if int cbCurrentLength < 0 || int cbCurrentLength > b.MaxLength then MF_E_INVALIDARG
        else b.CurrentLength <- int cbCurrentLength; MF_S_OK

[<NativeCallable>]
let private bufGetMaxLength (self: int64) (pcbMaxLength: int64) : int =
    if pcbMaxLength = 0L then MF_E_POINTER
    else
        match tryGetBufferState self with
        | None -> MF_E_INVALIDARG
        | Some b -> write32 pcbMaxLength b.MaxLength; MF_S_OK

[<NativeCallable>]
let private buf2DLock (self: int64) (ppbScanline0: int64) (plPitch: int64) : int =
    if ppbScanline0 = 0L || plPitch = 0L then MF_E_POINTER
    else
        match tryGetBufferState self with
        | None -> MF_E_INVALIDARG
        | Some b ->
            let baseMem = bufferRawBase b
            if baseMem = 0L then MF_E_FAIL
            else
                b.Locked <- true
                write64 ppbScanline0 baseMem
                write32 plPitch b.Pitch
                MF_S_OK

[<NativeCallable>]
let private buf2DUnlock (self: int64) : int = bufUnlock self

[<NativeCallable>]
let private buf2DGetScanline0AndPitch (self: int64) (pbScanline0: int64) (plPitch: int64) : int =
    buf2DLock self pbScanline0 plPitch

[<NativeCallable>]
let private buf2DIsContiguous (self: int64) (pfIsContiguous: int64) : int =
    if pfIsContiguous = 0L then MF_E_POINTER
    else
        match tryGetBufferState self with
        | None -> MF_E_INVALIDARG
        | Some _ -> write32 pfIsContiguous 1; MF_S_OK

[<NativeCallable>]
let private buf2DGetContiguousLength (self: int64) (pcbLength: int64) : int =
    if pcbLength = 0L then MF_E_POINTER
    else
        match tryGetBufferState self with
        | None -> MF_E_INVALIDARG
        | Some b -> write32 pcbLength b.MaxLength; MF_S_OK

[<NativeCallable>]
let private buf2DContiguousCopyTo (self: int64) (pbDestBuffer: int64) (cbDestBuffer: uint32) : int =
    if pbDestBuffer = 0L then MF_E_POINTER
    else
        match tryGetBufferState self with
        | None -> MF_E_INVALIDARG
        | Some b ->
            if int cbDestBuffer < b.CurrentLength then MF_E_BUFFERTOOSMALL
            else
                let src = bufferRawBase b
                if src = 0L then MF_E_FAIL
                else
                    copyMem pbDestBuffer src (int64 b.CurrentLength)
                    MF_S_OK

[<NativeCallable>]
let private buf2DContiguousCopyFrom (self: int64) (pbSrcBuffer: int64) (cbSrcBuffer: uint32) : int =
    if pbSrcBuffer = 0L then MF_E_POINTER
    else
        match tryGetBufferState self with
        | None -> MF_E_INVALIDARG
        | Some b ->
            if int cbSrcBuffer > b.MaxLength then MF_E_BUFFERTOOSMALL
            else
                let dst = bufferRawBase b
                if dst = 0L then MF_E_FAIL
                else
                    copyMem dst pbSrcBuffer (int64 cbSrcBuffer)
                    b.CurrentLength <- int cbSrcBuffer
                    MF_S_OK

/// `IMFDXGIBuffer::GetResource` — hands out a ZERO-COPY `ID3D11Texture2D`
/// (`Rbt.Nt.D3d11`) backed by the EXACT SAME off-heap `VideoCodec/1` `BufRef`
/// (ZERO pixel copies!).
[<NativeCallable>]
let private dxgiBufGetResource (self: int64) (riid: int64) (ppvObject: int64) : int =
    if ppvObject = 0L then MF_E_POINTER
    else
        write64 ppvObject 0L
        match tryGetBufferState self with
        | None -> MF_E_INVALIDARG
        | Some b ->
            let wantTex =
                riid = 0L
                || guidEquals riid IID_ID3D11Texture2D
                || guidEquals riid IID_ID3D11Resource
                || guidEquals riid IID_IDXGISurface
                || guidEquals riid IID_IUnknown
            if not wantTex then MF_E_NOINTERFACE
            elif b.SurfaceObj <> 0L then
                addRefD3dComPtr b.SurfaceObj |> ignore
                write64 ppvObject b.SurfaceObj
                MF_S_OK
            elif b.CachedTex2D <> 0L then
                addRefD3dComPtr b.CachedTex2D |> ignore
                write64 ppvObject b.CachedTex2D
                MF_S_OK
            else
                match b.Buf with
                | None -> MF_E_FAIL
                | Some leaseBuf ->
                    match EnvironmentBuffers.tryRetain leaseBuf with
                    | None -> MF_E_FAIL
                    | Some retained ->
                        let dxgiFmt =
                            match b.DecodedFrame with
                            | Some df -> pixFmtWireToDxgiFmt df.PixelFmtWire
                            | None -> pixFmtWireToDxgiFmt (fourccToPixFmtWire b.Fourcc)
                        let tex = createZeroCopyVideoTexture2D b.DeviceObj b.Width b.Height dxgiFmt b.Pitch retained
                        if tex = 0L then
                            EnvironmentBuffers.release retained
                            MF_E_OUTOFMEMORY
                        else
                            b.CachedTex2D <- tex
                            addRefD3dComPtr tex |> ignore
                            write64 ppvObject tex
                            MF_S_OK

[<NativeCallable>]
let private dxgiBufGetSubresourceIndex (self: int64) (puSubresource: int64) : int =
    if puSubresource = 0L then MF_E_POINTER
    else
        match tryGetBufferState self with
        | None -> MF_E_INVALIDARG
        | Some b -> write32 puSubresource (int b.SubresourceIndex); MF_S_OK

[<NativeCallable>]
let private dxgiBufGetUnknown (self: int64) (guid: int64) (riid: int64) (ppvObject: int64) : int =
    if guid = 0L || ppvObject = 0L then MF_E_POINTER
    else
        write64 ppvObject 0L
        match tryGetBufferState self with
        | None -> MF_E_INVALIDARG
        | Some b ->
            let idx = bagFind b.ExtraUnknowns (readGuidFrom guid)
            if idx < 0 then MF_E_ATTRIBUTENOTFOUND
            else
                match b.ExtraUnknowns.Items.[idx].Value with
                | AttrUnknown u when u <> 0L ->
                    if Option.isSome (tryGetComSlot u) then mfQueryInterface u riid ppvObject
                    else
                        addRefD3dComPtr u |> ignore
                        write64 ppvObject u
                        MF_S_OK
                | _ -> MF_E_ATTRIBUTENOTFOUND

[<NativeCallable>]
let private dxgiBufSetUnknown (self: int64) (guid: int64) (pUnkData: int64) : int =
    if guid = 0L then MF_E_POINTER
    else
        match tryGetBufferState self with
        | None -> MF_E_INVALIDARG
        | Some b ->
            bagSet b.ExtraUnknowns (readGuidFrom guid) (AttrUnknown pUnkData)
            MF_S_OK

// ---- IMFSample Methods (slots 33..46) --------------------------------------

let private tryGetSample (self: int64) : MfSampleState option =
    match tryGetComSlot self with
    | Some s when s.Kind = KindSample && s.PayloadIdx >= 0 && s.PayloadIdx < envState.SampleCount ->
        let sm = envState.Samples.[s.PayloadIdx]
        if sm.Active then Some sm else None
    | _ -> None

[<NativeCallable>]
let private sampleGetFlags (self: int64) (pdwSampleFlags: int64) : int =
    if pdwSampleFlags = 0L then MF_E_POINTER
    else
        match tryGetSample self with
        | None -> MF_E_INVALIDARG
        | Some sm -> write32 pdwSampleFlags (int sm.Flags); MF_S_OK

[<NativeCallable>]
let private sampleSetFlags (self: int64) (dwSampleFlags: uint32) : int =
    match tryGetSample self with
    | None -> MF_E_INVALIDARG
    | Some sm -> sm.Flags <- dwSampleFlags; MF_S_OK

[<NativeCallable>]
let private sampleGetTime (self: int64) (phnsSampleTime: int64) : int =
    if phnsSampleTime = 0L then MF_E_POINTER
    else
        match tryGetSample self with
        | None -> MF_E_INVALIDARG
        | Some sm -> write64 phnsSampleTime sm.SampleTime; MF_S_OK

[<NativeCallable>]
let private sampleSetTime (self: int64) (hnsSampleTime: int64) : int =
    match tryGetSample self with
    | None -> MF_E_INVALIDARG
    | Some sm -> sm.SampleTime <- hnsSampleTime; MF_S_OK

[<NativeCallable>]
let private sampleGetDuration (self: int64) (phnsSampleDuration: int64) : int =
    if phnsSampleDuration = 0L then MF_E_POINTER
    else
        match tryGetSample self with
        | None -> MF_E_INVALIDARG
        | Some sm -> write64 phnsSampleDuration sm.SampleDuration; MF_S_OK

[<NativeCallable>]
let private sampleSetDuration (self: int64) (hnsSampleDuration: int64) : int =
    match tryGetSample self with
    | None -> MF_E_INVALIDARG
    | Some sm -> sm.SampleDuration <- hnsSampleDuration; MF_S_OK

[<NativeCallable>]
let private sampleGetBufferCount (self: int64) (pdwBufferCount: int64) : int =
    if pdwBufferCount = 0L then MF_E_POINTER
    else
        match tryGetSample self with
        | None -> MF_E_INVALIDARG
        | Some sm -> write32 pdwBufferCount sm.BufferCount; MF_S_OK

[<NativeCallable>]
let private sampleGetBufferByIndex (self: int64) (dwIndex: uint32) (ppBuffer: int64) : int =
    if ppBuffer = 0L then MF_E_POINTER
    else
        write64 ppBuffer 0L
        match tryGetSample self with
        | None -> MF_E_INVALIDARG
        | Some sm ->
            let idx = int dwIndex
            if idx < 0 || idx >= sm.BufferCount then MF_E_INVALIDARG
            else
                let bh = sm.Buffers.[idx]
                addRefCom bh |> ignore
                write64 ppBuffer bh
                MF_S_OK

[<NativeCallable>]
let private sampleConvertToContiguousBuffer (self: int64) (ppBuffer: int64) : int =
    if ppBuffer = 0L then MF_E_POINTER
    else
        write64 ppBuffer 0L
        match tryGetSample self with
        | None -> MF_E_INVALIDARG
        | Some sm ->
            if sm.BufferCount <= 0 then MF_E_INVALIDREQUEST
            else
                let bh = sm.Buffers.[0]
                addRefCom bh |> ignore
                write64 ppBuffer bh
                MF_S_OK

[<NativeCallable>]
let private sampleAddBuffer (self: int64) (pBuffer: int64) : int =
    if pBuffer = 0L then MF_E_POINTER
    else
        match tryGetSample self, tryGetBufferState pBuffer with
        | Some sm, Some _ ->
            if sm.BufferCount >= sm.Buffers.Length then
                let grown = Array.zeroCreate<int64> (sm.Buffers.Length * 2)
                for i = 0 to sm.BufferCount - 1 do grown.[i] <- sm.Buffers.[i]
                sm.Buffers <- grown
            addRefCom pBuffer |> ignore
            sm.Buffers.[sm.BufferCount] <- pBuffer
            sm.BufferCount <- sm.BufferCount + 1
            MF_S_OK
        | _ -> MF_E_INVALIDARG

[<NativeCallable>]
let private sampleRemoveBufferByIndex (self: int64) (dwIndex: uint32) : int =
    match tryGetSample self with
    | None -> MF_E_INVALIDARG
    | Some sm ->
        let idx = int dwIndex
        if idx < 0 || idx >= sm.BufferCount then MF_E_INVALIDARG
        else
            let old = sm.Buffers.[idx]
            for i = idx to sm.BufferCount - 2 do sm.Buffers.[i] <- sm.Buffers.[i + 1]
            sm.BufferCount <- sm.BufferCount - 1
            sm.Buffers.[sm.BufferCount] <- 0L
            if old <> 0L then releaseCom old |> ignore
            MF_S_OK

[<NativeCallable>]
let private sampleRemoveAllBuffers (self: int64) : int =
    match tryGetSample self with
    | None -> MF_E_INVALIDARG
    | Some sm ->
        for i = 0 to sm.BufferCount - 1 do
            if sm.Buffers.[i] <> 0L then releaseCom sm.Buffers.[i] |> ignore
            sm.Buffers.[i] <- 0L
        sm.BufferCount <- 0
        MF_S_OK

[<NativeCallable>]
let private sampleGetTotalLength (self: int64) (pcbTotalLength: int64) : int =
    if pcbTotalLength = 0L then MF_E_POINTER
    else
        match tryGetSample self with
        | None -> MF_E_INVALIDARG
        | Some sm ->
            let mutable total = 0
            for i = 0 to sm.BufferCount - 1 do
                match tryGetBufferState sm.Buffers.[i] with
                | Some b -> total <- total + b.CurrentLength
                | None -> ()
            write32 pcbTotalLength total
            MF_S_OK

[<NativeCallable>]
let private sampleCopyToBuffer (self: int64) (pBuffer: int64) : int =
    if pBuffer = 0L then MF_E_POINTER
    else
        match tryGetSample self, tryGetBufferState pBuffer with
        | Some sm, Some dstB ->
            let dst = bufferRawBase dstB
            if dst = 0L then MF_E_FAIL
            else
                let mutable written = 0
                let mutable ok = true
                for i = 0 to sm.BufferCount - 1 do
                    if ok then
                        match tryGetBufferState sm.Buffers.[i] with
                        | Some srcB ->
                            if written + srcB.CurrentLength > dstB.MaxLength then ok <- false
                            else
                                let src = bufferRawBase srcB
                                if src <> 0L && srcB.CurrentLength > 0 then
                                    copyMem (dst + int64 written) src (int64 srcB.CurrentLength)
                                    written <- written + srcB.CurrentLength
                        | None -> ()
                if not ok then MF_E_BUFFERTOOSMALL
                else
                    dstB.CurrentLength <- written
                    MF_S_OK
        | _ -> MF_E_INVALIDARG

// ---- IMFDXGIDeviceManager Methods (slots 3..9) -----------------------------

let private tryGetDevMgr (self: int64) : MfDevMgrState option =
    match tryGetComSlot self with
    | Some s when s.Kind = KindDxgiDevMgr && s.PayloadIdx >= 0 && s.PayloadIdx < envState.DevMgrCount ->
        let m = envState.DevMgrs.[s.PayloadIdx]
        if m.Active then Some m else None
    | _ -> None

[<NativeCallable>]
let private devMgrCloseDeviceHandle (self: int64) (hDevice: int64) : int =
    match tryGetDevMgr self with
    | None -> MF_E_INVALIDARG
    | Some m ->
        if hDevice = 0L || hDevice <> m.OpenHandle then MF_E_HANDLE
        else
            m.OpenHandle <- 0L
            m.Locked <- false
            MF_S_OK

[<NativeCallable>]
let private devMgrGetVideoService (self: int64) (hDevice: int64) (_riid: int64) (ppService: int64) : int =
    if ppService = 0L then MF_E_POINTER
    else
        write64 ppService 0L
        match tryGetDevMgr self with
        | None -> MF_E_INVALIDARG
        | Some m ->
            if hDevice = 0L || hDevice <> m.OpenHandle then MF_E_HANDLE
            elif m.DeviceObj = 0L then MF_E_DXGI_DEVICE_NOT_INITIALIZED
            else
                addRefD3dComPtr m.DeviceObj |> ignore
                write64 ppService m.DeviceObj
                MF_S_OK

[<NativeCallable>]
let private devMgrLockDevice (self: int64) (hDevice: int64) (_riid: int64) (ppUnkDevice: int64) (_fBlock: int) : int =
    if ppUnkDevice = 0L then MF_E_POINTER
    else
        write64 ppUnkDevice 0L
        match tryGetDevMgr self with
        | None -> MF_E_INVALIDARG
        | Some m ->
            if hDevice = 0L || hDevice <> m.OpenHandle then MF_E_HANDLE
            elif m.DeviceObj = 0L then MF_E_DXGI_DEVICE_NOT_INITIALIZED
            else
                m.Locked <- true
                addRefD3dComPtr m.DeviceObj |> ignore
                write64 ppUnkDevice m.DeviceObj
                MF_S_OK

[<NativeCallable>]
let private devMgrOpenDeviceHandle (self: int64) (phDevice: int64) : int =
    if phDevice = 0L then MF_E_POINTER
    else
        write64 phDevice 0L
        match tryGetDevMgr self with
        | None -> MF_E_INVALIDARG
        | Some m ->
            if m.DeviceObj = 0L then MF_E_DXGI_DEVICE_NOT_INITIALIZED
            else
                let h = m.NextHandle
                m.NextHandle <- h + 1L
                m.OpenHandle <- h
                write64 phDevice h
                MF_S_OK

[<NativeCallable>]
let private devMgrResetDevice (self: int64) (pUnkDevice: int64) (resetToken: uint32) : int =
    if pUnkDevice = 0L then MF_E_POINTER
    else
        match tryGetDevMgr self with
        | None -> MF_E_INVALIDARG
        | Some m ->
            if resetToken <> m.ResetToken then MF_E_INVALIDARG
            else
                if m.DeviceObj <> 0L then releaseD3dComPtr m.DeviceObj |> ignore
                addRefD3dComPtr pUnkDevice |> ignore
                m.DeviceObj <- pUnkDevice
                m.OpenHandle <- 0L
                m.Locked <- false
                MF_S_OK

[<NativeCallable>]
let private devMgrTestDevice (self: int64) (hDevice: int64) : int =
    match tryGetDevMgr self with
    | None -> MF_E_INVALIDARG
    | Some m ->
        if m.DeviceObj = 0L then MF_E_DXGI_DEVICE_NOT_INITIALIZED
        elif hDevice = 0L || hDevice <> m.OpenHandle then MF_E_DXGI_NEW_VIDEO_DEVICE
        else MF_S_OK

[<NativeCallable>]
let private devMgrUnlockDevice (self: int64) (hDevice: int64) (_fSaveState: int) : int =
    match tryGetDevMgr self with
    | None -> MF_E_INVALIDARG
    | Some m ->
        if hDevice = 0L || hDevice <> m.OpenHandle then MF_E_HANDLE
        else
            m.Locked <- false
            MF_S_OK

// ---- IMFTransform Zero-Copy VideoCodec/1 MFT Implementation ----------------

let private tryGetTransform (self: int64) : MfTransformState option =
    match tryGetComSlot self with
    | Some s when s.Kind = KindTransform && s.PayloadIdx >= 0 && s.PayloadIdx < envState.TransformCount ->
        let t = envState.Transforms.[s.PayloadIdx]
        if t.Active then Some t else None
    | _ -> None

let private createMediaTypeWithVideo (subtype: int64 * int64) (w: int) (h: int) (fpsNum: int) (fpsDen: int) (bitrateBps: int) : int64 =
    let idx = allocAttrBagPayload ()
    let bag = envState.AttrBags.[idx]
    bagSet bag MF_MT_MAJOR_TYPE (AttrGuid MFMediaType_Video)
    bagSet bag MF_MT_SUBTYPE (AttrGuid subtype)
    if w > 0 && h > 0 then
        bagSet bag MF_MT_FRAME_SIZE (AttrU64 (packU32Pair w h))
    if fpsNum > 0 && fpsDen > 0 then
        bagSet bag MF_MT_FRAME_RATE (AttrU64 (packU32Pair fpsNum fpsDen))
    if bitrateBps > 0 then
        bagSet bag MF_MT_AVG_BITRATE (AttrU32 (uint32 bitrateBps))
    bagSet bag MF_MT_INTERLACE_MODE (AttrU32 2u)
    bagSet bag MF_MT_ALL_SAMPLES_INDEPENDENT (AttrU32 1u)
    allocComSlot envState.Vtbl.MediaType KindMediaType idx

let private isTransformRevoked (t: MfTransformState) : bool =
    if t.Revoked then true
    else
        match t.Port with
        | None -> true
        | Some port ->
            if port.IsRevoked () then
                t.Revoked <- true
                teardownTransformSession t
                true
            else false

let private ensureTransformSession (t: MfTransformState) : int =
    if isTransformRevoked t then
        envState.RevokedRejects <- envState.RevokedRejects + 1L
        MF_E_HW_MFT_FAILED_START_STREAMING
    elif t.SessionOpen then MF_S_OK
    else
        match t.Port with
        | None ->
            envState.RevokedRejects <- envState.RevokedRejects + 1L
            MF_E_HW_MFT_FAILED_START_STREAMING
        | Some port ->
            let dpb = if t.ModeWire = VC_MODE_DECODE then min 4 port.MaxDpbSurfaces else 1
            let brKbps = max 64 (t.BitrateBps / 1000)
            match port.OpenSession t.CodecWire t.ModeWire t.PixelFmtWire t.Width t.Height t.FpsNum t.FpsDen brKbps dpb with
            | Ok sid ->
                t.SessionId <- sid
                t.SessionOpen <- true
                MF_S_OK
            | Error e when e = VC_ERR_REVOKED || e = VC_ERR_DENIED ->
                t.Revoked <- true
                envState.RevokedRejects <- envState.RevokedRejects + 1L
                MF_E_HW_MFT_FAILED_START_STREAMING
            | Error _ -> MF_E_FAIL

let private enqueuePendingOutput (t: MfTransformState) (item: PendingOutputItem) : bool =
    if t.PendingCount >= t.PendingQueue.Length then false
    else
        let tail = (t.PendingHead + t.PendingCount) % t.PendingQueue.Length
        t.PendingQueue.[tail] <- item
        t.PendingCount <- t.PendingCount + 1
        true

[<NativeCallable>]
let private mftGetStreamLimits (_self: int64) (pInMin: int64) (pInMax: int64) (pOutMin: int64) (pOutMax: int64) : int =
    if pInMin = 0L || pInMax = 0L || pOutMin = 0L || pOutMax = 0L then MF_E_POINTER
    else
        write32 pInMin 1
        write32 pInMax 1
        write32 pOutMin 1
        write32 pOutMax 1
        MF_S_OK

[<NativeCallable>]
let private mftGetStreamCount (_self: int64) (pcIn: int64) (pcOut: int64) : int =
    if pcIn = 0L || pcOut = 0L then MF_E_POINTER
    else
        write32 pcIn 1
        write32 pcOut 1
        MF_S_OK

[<NativeCallable>]
let private mftGetStreamIDs (_self: int64) (inSz: uint32) (pInIds: int64) (outSz: uint32) (pOutIds: int64) : int =
    if inSz = 0u || outSz = 0u || pInIds = 0L || pOutIds = 0L then MF_E_BUFFERTOOSMALL
    else
        write32 pInIds 0
        write32 pOutIds 0
        MF_S_OK

[<NativeCallable>]
let private mftGetInputStreamInfo (self: int64) (streamId: uint32) (pInfo: int64) : int =
    if pInfo = 0L then MF_E_POINTER
    elif streamId <> 0u then MF_E_INVALIDSTREAMNUMBER
    else
        match tryGetTransform self with
        | None -> MF_E_INVALIDARG
        | Some _ ->
            // MFT_INPUT_STREAM_INFO: +0 hnsMaxLatency(i64), +8 dwFlags(u32), +12 cbSize(u32), +16 cbMaxLookahead(u32), +20 cbAlignment(u32)
            write64 (pInfo + 0L) 0L
            write32 (pInfo + 8L) MFT_INPUT_STREAM_WHOLE_SAMPLES
            write32 (pInfo + 12L) 0
            write32 (pInfo + 16L) 0
            write32 (pInfo + 20L) 64
            MF_S_OK

[<NativeCallable>]
let private mftGetOutputStreamInfo (self: int64) (streamId: uint32) (pInfo: int64) : int =
    if pInfo = 0L then MF_E_POINTER
    elif streamId <> 0u then MF_E_INVALIDSTREAMNUMBER
    else
        match tryGetTransform self with
        | None -> MF_E_INVALIDARG
        | Some _ ->
            // MFT_OUTPUT_STREAM_INFO: +0 dwFlags(u32), +4 cbSize(u32), +8 cbAlignment(u32)
            write32 (pInfo + 0L) (MFT_OUTPUT_STREAM_WHOLE_SAMPLES ||| MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)
            write32 (pInfo + 4L) 0
            write32 (pInfo + 8L) 64
            MF_S_OK

[<NativeCallable>]
let private mftGetAttributes (self: int64) (ppAttrs: int64) : int =
    if ppAttrs = 0L then MF_E_POINTER
    else
        write64 ppAttrs 0L
        match tryGetTransform self with
        | None -> MF_E_INVALIDARG
        | Some t ->
            let idx = allocAttrBagPayload ()
            bagCopyAll t.Attrs envState.AttrBags.[idx]
            let aObj = allocComSlot envState.Vtbl.Attributes KindAttributes idx
            if aObj = 0L then MF_E_OUTOFMEMORY
            else
                write64 ppAttrs aObj
                MF_S_OK

[<NativeCallable>]
let private mftGetInputAvailableType (self: int64) (streamId: uint32) (typeIndex: uint32) (ppType: int64) : int =
    if ppType = 0L then MF_E_POINTER
    elif streamId <> 0u then MF_E_INVALIDSTREAMNUMBER
    else
        write64 ppType 0L
        match tryGetTransform self with
        | None -> MF_E_INVALIDARG
        | Some t ->
            if t.ModeWire = VC_MODE_DECODE then
                if typeIndex <> 0u then MF_E_NO_MORE_TYPES
                else
                    let mt = createMediaTypeWithVideo (codecWireToSubtype t.CodecWire) t.Width t.Height t.FpsNum t.FpsDen 0
                    if mt = 0L then MF_E_OUTOFMEMORY else write64 ppType mt; MF_S_OK
            else
                let subOpt =
                    match typeIndex with
                    | 0u -> Some MFVideoFormat_NV12
                    | 1u -> Some MFVideoFormat_P010
                    | 2u -> Some MFVideoFormat_ARGB32
                    | _ -> None
                match subOpt with
                | None -> MF_E_NO_MORE_TYPES
                | Some sub ->
                    let mt = createMediaTypeWithVideo sub t.Width t.Height t.FpsNum t.FpsDen 0
                    if mt = 0L then MF_E_OUTOFMEMORY else write64 ppType mt; MF_S_OK

[<NativeCallable>]
let private mftGetOutputAvailableType (self: int64) (streamId: uint32) (typeIndex: uint32) (ppType: int64) : int =
    if ppType = 0L then MF_E_POINTER
    elif streamId <> 0u then MF_E_INVALIDSTREAMNUMBER
    else
        write64 ppType 0L
        match tryGetTransform self with
        | None -> MF_E_INVALIDARG
        | Some t ->
            if t.ModeWire = VC_MODE_DECODE then
                let subOpt =
                    match typeIndex with
                    | 0u -> Some MFVideoFormat_NV12
                    | 1u -> Some MFVideoFormat_P010
                    | _ -> None
                match subOpt with
                | None -> MF_E_NO_MORE_TYPES
                | Some sub ->
                    let mt = createMediaTypeWithVideo sub t.Width t.Height t.FpsNum t.FpsDen 0
                    if mt = 0L then MF_E_OUTOFMEMORY else write64 ppType mt; MF_S_OK
            else
                if typeIndex <> 0u then MF_E_NO_MORE_TYPES
                else
                    let mt = createMediaTypeWithVideo (codecWireToSubtype t.CodecWire) t.Width t.Height t.FpsNum t.FpsDen t.BitrateBps
                    if mt = 0L then MF_E_OUTOFMEMORY else write64 ppType mt; MF_S_OK

[<NativeCallable>]
let private mftSetInputType (self: int64) (streamId: uint32) (pType: int64) (dwFlags: uint32) : int =
    if streamId <> 0u then MF_E_INVALIDSTREAMNUMBER
    else
        match tryGetTransform self with
        | None -> MF_E_INVALIDARG
        | Some t ->
            if isTransformRevoked t then
                envState.RevokedRejects <- envState.RevokedRejects + 1L
                MF_E_HW_MFT_FAILED_START_STREAMING
            elif pType = 0L then
                if (int dwFlags &&& MFT_SET_TYPE_TEST_ONLY) = 0 then
                    if t.InputTypeObj <> 0L then releaseCom t.InputTypeObj |> ignore
                    t.InputTypeObj <- 0L
                MF_S_OK
            else
                match tryGetAttrBag pType with
                | None -> MF_E_INVALIDMEDIATYPE
                | Some bag ->
                    let majorOk =
                        match bagGetGuid bag MF_MT_MAJOR_TYPE with
                        | Some g -> guidPairEq g MFMediaType_Video
                        | None -> false
                    let subOpt = bagGetGuid bag MF_MT_SUBTYPE
                    if not majorOk || Option.isNone subOpt then MF_E_INVALIDMEDIATYPE
                    else
                        let sub = subOpt.Value
                        let typeOk =
                            if t.ModeWire = VC_MODE_DECODE then subtypeToCodecWire sub = t.CodecWire
                            else subtypeToPixFmtWire sub <> 0
                        if not typeOk then MF_E_INVALIDMEDIATYPE
                        else
                            let w, h =
                                match bagGetU64 bag MF_MT_FRAME_SIZE with
                                | Some packed -> unpackHi32 packed, unpackLo32 packed
                                | None -> t.Width, t.Height
                            let portOk =
                                match t.Port with
                                | Some port -> w >= 16 && h >= 16 && w <= port.MaxWidth && h <= port.MaxHeight
                                | None -> false
                            if not portOk then MF_E_INVALIDMEDIATYPE
                            elif (int dwFlags &&& MFT_SET_TYPE_TEST_ONLY) <> 0 then MF_S_OK
                            else
                                t.Width <- w
                                t.Height <- h
                                match bagGetU64 bag MF_MT_FRAME_RATE with
                                | Some fr ->
                                    let fn = unpackHi32 fr
                                    let fd = unpackLo32 fr
                                    if fn > 0 && fd > 0 then t.FpsNum <- fn; t.FpsDen <- fd
                                | None -> ()
                                if t.ModeWire = VC_MODE_ENCODE then
                                    t.PixelFmtWire <- subtypeToPixFmtWire sub
                                if t.InputTypeObj <> 0L then releaseCom t.InputTypeObj |> ignore
                                addRefCom pType |> ignore
                                t.InputTypeObj <- pType
                                MF_S_OK

[<NativeCallable>]
let private mftSetOutputType (self: int64) (streamId: uint32) (pType: int64) (dwFlags: uint32) : int =
    if streamId <> 0u then MF_E_INVALIDSTREAMNUMBER
    else
        match tryGetTransform self with
        | None -> MF_E_INVALIDARG
        | Some t ->
            if isTransformRevoked t then
                envState.RevokedRejects <- envState.RevokedRejects + 1L
                MF_E_HW_MFT_FAILED_START_STREAMING
            elif pType = 0L then
                if (int dwFlags &&& MFT_SET_TYPE_TEST_ONLY) = 0 then
                    if t.OutputTypeObj <> 0L then releaseCom t.OutputTypeObj |> ignore
                    t.OutputTypeObj <- 0L
                MF_S_OK
            else
                match tryGetAttrBag pType with
                | None -> MF_E_INVALIDMEDIATYPE
                | Some bag ->
                    let majorOk =
                        match bagGetGuid bag MF_MT_MAJOR_TYPE with
                        | Some g -> guidPairEq g MFMediaType_Video
                        | None -> false
                    let subOpt = bagGetGuid bag MF_MT_SUBTYPE
                    if not majorOk || Option.isNone subOpt then MF_E_INVALIDMEDIATYPE
                    else
                        let sub = subOpt.Value
                        let typeOk =
                            if t.ModeWire = VC_MODE_DECODE then
                                let pf = subtypeToPixFmtWire sub
                                pf = VC_PIXFMT_NV12 || pf = VC_PIXFMT_P010
                            else
                                subtypeToCodecWire sub = t.CodecWire
                        if not typeOk then MF_E_INVALIDMEDIATYPE
                        elif (int dwFlags &&& MFT_SET_TYPE_TEST_ONLY) <> 0 then MF_S_OK
                        else
                            match bagGetU64 bag MF_MT_FRAME_SIZE with
                            | Some packed ->
                                let w = unpackHi32 packed
                                let h = unpackLo32 packed
                                if w >= 16 && h >= 16 then t.Width <- w; t.Height <- h
                            | None -> ()
                            match bagGetU32 bag MF_MT_AVG_BITRATE with
                            | Some br when br > 0u -> t.BitrateBps <- int br
                            | _ -> ()
                            if t.ModeWire = VC_MODE_DECODE then
                                t.PixelFmtWire <- subtypeToPixFmtWire sub
                            if t.OutputTypeObj <> 0L then releaseCom t.OutputTypeObj |> ignore
                            addRefCom pType |> ignore
                            t.OutputTypeObj <- pType
                            MF_S_OK

[<NativeCallable>]
let private mftGetInputCurrentType (self: int64) (streamId: uint32) (ppType: int64) : int =
    if ppType = 0L then MF_E_POINTER
    elif streamId <> 0u then MF_E_INVALIDSTREAMNUMBER
    else
        write64 ppType 0L
        match tryGetTransform self with
        | None -> MF_E_INVALIDARG
        | Some t ->
            if t.InputTypeObj = 0L then MF_E_TRANSFORM_TYPE_NOT_SET
            else
                addRefCom t.InputTypeObj |> ignore
                write64 ppType t.InputTypeObj
                MF_S_OK

[<NativeCallable>]
let private mftGetOutputCurrentType (self: int64) (streamId: uint32) (ppType: int64) : int =
    if ppType = 0L then MF_E_POINTER
    elif streamId <> 0u then MF_E_INVALIDSTREAMNUMBER
    else
        write64 ppType 0L
        match tryGetTransform self with
        | None -> MF_E_INVALIDARG
        | Some t ->
            if t.OutputTypeObj = 0L then MF_E_TRANSFORM_TYPE_NOT_SET
            else
                addRefCom t.OutputTypeObj |> ignore
                write64 ppType t.OutputTypeObj
                MF_S_OK

[<NativeCallable>]
let private mftGetInputStatus (self: int64) (streamId: uint32) (pdwFlags: int64) : int =
    if pdwFlags = 0L then MF_E_POINTER
    elif streamId <> 0u then MF_E_INVALIDSTREAMNUMBER
    else
        match tryGetTransform self with
        | None -> MF_E_INVALIDARG
        | Some t ->
            let f = if not (isTransformRevoked t) && t.PendingCount < t.PendingQueue.Length then MFT_INPUT_STATUS_ACCEPT_DATA else 0
            write32 pdwFlags f
            MF_S_OK

[<NativeCallable>]
let private mftGetOutputStatus (self: int64) (pdwFlags: int64) : int =
    if pdwFlags = 0L then MF_E_POINTER
    else
        match tryGetTransform self with
        | None -> MF_E_INVALIDARG
        | Some t ->
            write32 pdwFlags (if t.PendingCount > 0 then MFT_OUTPUT_STATUS_SAMPLE_READY else 0)
            MF_S_OK

[<NativeCallable>]
let private mftProcessMessage (self: int64) (eMessage: int) (ulParam: int64) : int =
    match tryGetTransform self with
    | None -> MF_E_INVALIDARG
    | Some t ->
        match eMessage with
        | MFT_MESSAGE_SET_D3D_MANAGER ->
            if t.DevMgrObj <> 0L then
                releaseCom t.DevMgrObj |> ignore
                t.DevMgrObj <- 0L
            if t.DeviceObj <> 0L then
                releaseD3dComPtr t.DeviceObj |> ignore
                t.DeviceObj <- 0L
            if ulParam <> 0L then
                match tryGetDevMgr ulParam with
                | None -> MF_E_INVALIDARG
                | Some dm ->
                    addRefCom ulParam |> ignore
                    t.DevMgrObj <- ulParam
                    if dm.DeviceObj <> 0L then
                        addRefD3dComPtr dm.DeviceObj |> ignore
                        t.DeviceObj <- dm.DeviceObj
                    MF_S_OK
            else MF_S_OK
        | MFT_MESSAGE_NOTIFY_BEGIN_STREAMING
        | MFT_MESSAGE_NOTIFY_START_OF_STREAM ->
            t.StreamingStarted <- true
            if t.InputTypeObj <> 0L && t.OutputTypeObj <> 0L then ensureTransformSession t
            elif isTransformRevoked t then
                envState.RevokedRejects <- envState.RevokedRejects + 1L
                MF_E_HW_MFT_FAILED_START_STREAMING
            else MF_S_OK
        | MFT_MESSAGE_COMMAND_FLUSH ->
            releasePendingOutputs t
            MF_S_OK
        | MFT_MESSAGE_COMMAND_DRAIN ->
            MF_S_OK
        | MFT_MESSAGE_NOTIFY_END_STREAMING
        | MFT_MESSAGE_NOTIFY_END_OF_STREAM ->
            t.StreamingStarted <- false
            MF_S_OK
        | _ -> MF_S_OK

/// `IMFTransform::ProcessInput`: attaches off-heap bitstream or NV12/P010 frame
/// `OffHeapBufRef` directly into `VideoCodec/1` (`bsCopies = 0`, `pxCopies = 0`!).
[<NativeCallable>]
let private mftProcessInput (self: int64) (streamId: uint32) (pSample: int64) (_dwFlags: uint32) : int =
    if streamId <> 0u then MF_E_INVALIDSTREAMNUMBER
    elif pSample = 0L then MF_E_POINTER
    else
        match tryGetTransform self, tryGetSample pSample with
        | Some t, Some sm ->
            if isTransformRevoked t then
                envState.RevokedRejects <- envState.RevokedRejects + 1L
                MF_E_HW_MFT_FAILED_START_STREAMING
            elif t.InputTypeObj = 0L || t.OutputTypeObj = 0L then
                MF_E_TRANSFORM_TYPE_NOT_SET
            elif sm.BufferCount <= 0 then
                MF_E_INVALIDARG
            else
                let hrOpen = ensureTransformSession t
                if hrOpen <> MF_S_OK then hrOpen
                else
                    match t.Port, tryGetBufferState sm.Buffers.[0] with
                    | Some port, Some inBuf ->
                        let ptsNs = sm.SampleTime * 100L
                        let cleanPt =
                            match bagGetU32 sm.Attrs MFSampleExtension_CleanPoint with
                            | Some v when v <> 0u -> 1
                            | _ -> 1
                        if t.ModeWire = VC_MODE_DECODE then
                            // Zero-copy bitstream path: pass exact off-heap BufHandle + offset + length directly!
                            let hdlRes =
                                if inBuf.ExternalHandle > 0 then Ok inBuf.ExternalHandle
                                else
                                    let va = mfVaOf (bufferRawBase inBuf)
                                    port.AttachSessionBuffer t.SessionId 0 va inBuf.MaxLength
                            match hdlRes with
                            | Error e when e = VC_ERR_REVOKED || e = VC_ERR_DENIED ->
                                t.Revoked <- true
                                teardownTransformSession t
                                envState.RevokedRejects <- envState.RevokedRejects + 1L
                                MF_E_HW_MFT_FAILED_START_STREAMING
                            | Error _ -> MF_E_FAIL
                            | Ok bsHandle ->
                                if inBuf.ExternalHandle = 0 then inBuf.ExternalHandle <- bsHandle
                                match port.SubmitDecodeZeroCopy t.SessionId bsHandle inBuf.ExternalOffset inBuf.CurrentLength ptsNs cleanPt with
                                | Error e when e = VC_ERR_REVOKED || e = VC_ERR_DENIED ->
                                    t.Revoked <- true
                                    teardownTransformSession t
                                    envState.RevokedRejects <- envState.RevokedRejects + 1L
                                    MF_E_HW_MFT_FAILED_START_STREAMING
                                | Error e when e = VC_ERR_POOL_EXHAUSTED -> MF_E_NOTACCEPTING
                                | Error _ -> MF_E_FAIL
                                | Ok decFrame ->
                                    envState.DecodeCalls <- envState.DecodeCalls + 1L
                                    let gpuImp =
                                        if port.AllowGpuScanoutImport then
                                            match port.ImportGpuSurface decFrame with
                                            | Ok imp ->
                                                envState.GpuSurfaceImports <- envState.GpuSurfaceImports + 1L
                                                Some imp
                                            | Error _ -> None
                                        else None
                                    if enqueuePendingOutput t (PendingDecoded (decFrame, gpuImp)) then MF_S_OK
                                    else
                                        port.ReleaseDecodedLease decFrame.SessionId decFrame.LeaseId decFrame.Generation |> ignore
                                        MF_E_NOTACCEPTING
                        else
                            // Zero-copy encode path: pass off-heap NV12/P010 frame handle + output bitstream handle directly!
                            let inHdlRes =
                                if inBuf.ExternalHandle > 0 then Ok inBuf.ExternalHandle
                                else
                                    let va = mfVaOf (bufferRawBase inBuf)
                                    port.AttachSessionBuffer t.SessionId 0 va inBuf.MaxLength
                            match inHdlRes with
                            | Error e when e = VC_ERR_REVOKED || e = VC_ERR_DENIED ->
                                t.Revoked <- true
                                teardownTransformSession t
                                envState.RevokedRejects <- envState.RevokedRejects + 1L
                                MF_E_HW_MFT_FAILED_START_STREAMING
                            | Error _ -> MF_E_FAIL
                            | Ok inHandle ->
                                let yStride = if inBuf.Pitch > 0 then inBuf.Pitch else alignUpVal t.Width 64
                                let uvOff = yStride * (alignUpVal t.Height 32)
                                match port.SubmitEncodeZeroCopy t.SessionId inHandle t.DefaultEncodeOutHandle t.Width t.Height yStride uvOff yStride t.PixelFmtWire ptsNs cleanPt with
                                | Error e when e = VC_ERR_REVOKED || e = VC_ERR_DENIED ->
                                    t.Revoked <- true
                                    teardownTransformSession t
                                    envState.RevokedRejects <- envState.RevokedRejects + 1L
                                    MF_E_HW_MFT_FAILED_START_STREAMING
                                | Error _ -> MF_E_FAIL
                                | Ok pkt ->
                                    envState.EncodeCalls <- envState.EncodeCalls + 1L
                                    if enqueuePendingOutput t (PendingEncoded pkt) then MF_S_OK
                                    else MF_E_NOTACCEPTING
                    | _ -> MF_E_INVALIDARG
        | _ -> MF_E_INVALIDARG

/// Wrap a zero-copy `DecodedFrameLease` + `GpuSurfaceImportDesc` into an `IMFSample`
/// + `IMFDXGIBuffer` (with cleaner-backed automatic lease release and zero pixel copies).
let private buildDecodedOutputSample (t: MfTransformState) (port: MfVideoCodecPort) (df: MfDecodedFrame) (impOpt: MfGpuSurfaceImport option) : int64 =
    let cookie = registerLeaseRelease port df.SessionId df.LeaseId df.Generation
    let totalBytes = if df.SurfaceBytes > 0 then int64 df.SurfaceBytes else int64 (max 4096 (df.YStride * df.Height * 2))
    let frameBase = mfVaRaw df.FrameVa
    match EnvironmentBuffers.wrapExternal frameBase totalBytes cookie onMfLeaseBufZero with
    | None ->
        onMfLeaseBufZero cookie
        0L
    | Some leaseBuf ->
        let bIdx = allocBufferPayload ()
        let b = envState.Buffers.[bIdx]
        b.Buf <- Some leaseBuf
        b.ExternalVa <- df.FrameVa
        b.ExternalHandle <- df.BufHandle
        b.ExternalOffset <- 0
        b.MaxLength <- int totalBytes
        b.CurrentLength <- int totalBytes
        b.Width <- df.Width
        b.Height <- df.Height
        b.Pitch <- df.YStride
        b.Fourcc <- pixFmtWireToFourcc df.PixelFmtWire
        b.SubresourceIndex <- uint32 df.SurfaceSlot
        b.DeviceObj <- t.DeviceObj
        b.DecodedFrame <- Some df
        b.GpuImport <- impOpt
        let dxgiHdr = allocComSlot envState.Vtbl.DxgiBuffer KindDxgiBuffer bIdx
        if dxgiHdr = 0L then
            b.Active <- false
            EnvironmentBuffers.release leaseBuf
            0L
        else
            b.HeaderDxgi <- dxgiHdr
            envState.DxgiBuffersCreated <- envState.DxgiBuffersCreated + 1L
            let sIdx = allocSamplePayload ()
            let sm = envState.Samples.[sIdx]
            sm.SampleTime <- df.PtsNs / 100L
            sm.SampleDuration <- if t.FpsNum > 0 then (10000000L * int64 t.FpsDen) / int64 t.FpsNum else 166667L
            sm.Buffers.[0] <- dxgiHdr
            sm.BufferCount <- 1
            bagSet sm.Attrs MFSampleExtension_CleanPoint (AttrU32 1u)
            let sHdr = allocComSlot envState.Vtbl.Sample KindSample sIdx
            if sHdr = 0L then
                sm.Active <- false
                releaseCom dxgiHdr |> ignore
                0L
            else sHdr

let private buildEncodedOutputSample (t: MfTransformState) (pkt: MfEncodedPacket) : int64 =
    let bIdx = allocBufferPayload ()
    let b = envState.Buffers.[bIdx]
    b.ExternalVa <- pkt.PacketVa
    b.ExternalHandle <- pkt.BufHandle
    b.ExternalOffset <- pkt.Offset
    b.MaxLength <- pkt.Length
    b.CurrentLength <- pkt.Length
    b.EncodedPacket <- Some pkt
    let bHdr = allocComSlot envState.Vtbl.MediaBuffer KindMediaBuffer bIdx
    if bHdr = 0L then
        b.Active <- false
        0L
    else
        b.HeaderMain <- bHdr
        let sIdx = allocSamplePayload ()
        let sm = envState.Samples.[sIdx]
        sm.SampleTime <- pkt.PtsNs / 100L
        sm.SampleDuration <- if t.FpsNum > 0 then (10000000L * int64 t.FpsDen) / int64 t.FpsNum else 166667L
        sm.Buffers.[0] <- bHdr
        sm.BufferCount <- 1
        if pkt.IsKeyframe then bagSet sm.Attrs MFSampleExtension_CleanPoint (AttrU32 1u)
        let sHdr = allocComSlot envState.Vtbl.Sample KindSample sIdx
        if sHdr = 0L then
            sm.Active <- false
            releaseCom bHdr |> ignore
            0L
        else sHdr

/// `IMFTransform::ProcessOutput`: wraps `DecodedFrameLease` / `EncodedPacketLease`
/// into zero-copy `IMFSample` + `IMFDXGIBuffer` (`pxCopies = 0`, `bsCopies = 0`).
[<NativeCallable>]
let private mftProcessOutput (self: int64) (_dwFlags: uint32) (cOutputBufferCount: uint32) (pOutputSamples: int64) (pdwStatus: int64) : int =
    if pOutputSamples = 0L || pdwStatus = 0L then MF_E_POINTER
    elif cOutputBufferCount = 0u then MF_E_INVALIDARG
    else
        write32 pdwStatus 0
        match tryGetTransform self with
        | None -> MF_E_INVALIDARG
        | Some t ->
            if isTransformRevoked t then
                envState.RevokedRejects <- envState.RevokedRejects + 1L
                MF_E_HW_MFT_FAILED_START_STREAMING
            elif t.PendingCount <= 0 then
                MF_E_TRANSFORM_NEED_MORE_INPUT
            else
                let item = t.PendingQueue.[t.PendingHead]
                t.PendingHead <- (t.PendingHead + 1) % t.PendingQueue.Length
                t.PendingCount <- t.PendingCount - 1
                match item, t.Port with
                | PendingDecoded (df, impOpt), Some port ->
                    let sampleObj = buildDecodedOutputSample t port df impOpt
                    if sampleObj = 0L then MF_E_OUTOFMEMORY
                    else
                        // MFT_OUTPUT_DATA_BUFFER: +0 dwStreamID, +8 pSample, +16 dwStatus, +24 pEvents
                        write64 (pOutputSamples + 8L) sampleObj
                        write32 (pOutputSamples + 16L) 0
                        write64 (pOutputSamples + 24L) 0L
                        MF_S_OK
                | PendingEncoded pkt, _ ->
                    let sampleObj = buildEncodedOutputSample t pkt
                    if sampleObj = 0L then MF_E_OUTOFMEMORY
                    else
                        write64 (pOutputSamples + 8L) sampleObj
                        write32 (pOutputSamples + 16L) 0
                        write64 (pOutputSamples + 24L) 0L
                        MF_S_OK
                | _ ->
                    envState.RevokedRejects <- envState.RevokedRejects + 1L
                    MF_E_HW_MFT_FAILED_START_STREAMING

// ---- IMFActivate Methods (slots 33..35) ------------------------------------

[<NativeCallable>]
let private activateObject (self: int64) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then MF_E_POINTER
    else
        write64 ppv 0L
        if riid <> 0L && not (guidEquals riid IID_IMFTransform) && not (guidEquals riid IID_IUnknown) then
            MF_E_NOINTERFACE
        else
            match tryGetComSlot self with
            | Some s when s.Kind = KindActivate && s.PayloadIdx >= 0 && s.PayloadIdx < envState.ActivateCount ->
                let ac = envState.Activates.[s.PayloadIdx]
                match envState.CodecPort with
                | None ->
                    envState.RevokedRejects <- envState.RevokedRejects + 1L
                    MF_E_HW_MFT_FAILED_START_STREAMING
                | Some port ->
                    let modeBit = if ac.ModeWire = VC_MODE_DECODE then VC_MODE_MASK_DECODE else VC_MODE_MASK_ENCODE
                    if port.IsRevoked ()
                       || (port.AllowedCodecsMask &&& codecWireToMask ac.CodecWire) = 0
                       || (port.AllowedModesMask &&& modeBit) = 0
                       || not (port.SupportsCodecMode ac.CodecWire ac.ModeWire) then
                        envState.RevokedRejects <- envState.RevokedRejects + 1L
                        MF_E_HW_MFT_FAILED_START_STREAMING
                    else
                        let tIdx = allocTransformPayload ac.CodecWire ac.ModeWire port
                        let tHdr = allocComSlot envState.Vtbl.Transform KindTransform tIdx
                        if tHdr = 0L then
                            envState.Transforms.[tIdx].Active <- false
                            MF_E_OUTOFMEMORY
                        else
                            ac.ActiveTransform <- tHdr
                            write64 ppv tHdr
                            MF_S_OK
            | _ -> MF_E_INVALIDARG

[<NativeCallable>]
let private activateShutdownObject (self: int64) : int =
    match tryGetComSlot self with
    | Some s when s.Kind = KindActivate && s.PayloadIdx >= 0 && s.PayloadIdx < envState.ActivateCount ->
        let ac = envState.Activates.[s.PayloadIdx]
        if ac.ActiveTransform <> 0L then
            match tryGetTransform ac.ActiveTransform with
            | Some t -> teardownTransformSession t
            | None -> ()
            ac.ActiveTransform <- 0L
        MF_S_OK
    | _ -> MF_E_INVALIDARG

[<NativeCallable>]
let private activateDetachObject (self: int64) : int =
    match tryGetComSlot self with
    | Some s when s.Kind = KindActivate && s.PayloadIdx >= 0 && s.PayloadIdx < envState.ActivateCount ->
        envState.Activates.[s.PayloadIdx].ActiveTransform <- 0L
        MF_S_OK
    | _ -> MF_E_INVALIDARG

// ---- Vtable Initialization (100% Pure F#, lazy on first use) ---------------

let private populateAttrVtblSlots (vt: int64) : unit =
    setVtblSlot vt 0 (nativeFnPtr mfQueryInterface)
    setVtblSlot vt 1 (nativeFnPtr mfAddRef)
    setVtblSlot vt 2 (nativeFnPtr mfRelease)
    setVtblSlot vt 3 (nativeFnPtr mfStubNotImpl)           // GetItem
    setVtblSlot vt 4 (nativeFnPtr mfStubNotImpl)           // GetItemType
    setVtblSlot vt 5 (nativeFnPtr mfStubNotImpl)           // CompareItem
    setVtblSlot vt 6 (nativeFnPtr mfStubNotImpl)           // Compare
    setVtblSlot vt 7 (nativeFnPtr attrGetUINT32)
    setVtblSlot vt 8 (nativeFnPtr attrGetUINT64)
    setVtblSlot vt 9 (nativeFnPtr attrGetDouble)
    setVtblSlot vt 10 (nativeFnPtr attrGetGUID)
    setVtblSlot vt 11 (nativeFnPtr attrGetStringLength)
    setVtblSlot vt 12 (nativeFnPtr attrGetString)
    setVtblSlot vt 13 (nativeFnPtr attrGetAllocatedString)
    setVtblSlot vt 14 (nativeFnPtr attrGetBlobSize)
    setVtblSlot vt 15 (nativeFnPtr attrGetBlob)
    setVtblSlot vt 16 (nativeFnPtr mfStubNotImpl)          // GetAllocatedBlob
    setVtblSlot vt 17 (nativeFnPtr attrGetUnknown)
    setVtblSlot vt 18 (nativeFnPtr mfStubNotImpl)          // SetItem
    setVtblSlot vt 19 (nativeFnPtr attrDeleteItem)
    setVtblSlot vt 20 (nativeFnPtr attrDeleteAllItems)
    setVtblSlot vt 21 (nativeFnPtr attrSetUINT32)
    setVtblSlot vt 22 (nativeFnPtr attrSetUINT64)
    setVtblSlot vt 23 (nativeFnPtr attrSetDouble)
    setVtblSlot vt 24 (nativeFnPtr attrSetGUID)
    setVtblSlot vt 25 (nativeFnPtr attrSetString)
    setVtblSlot vt 26 (nativeFnPtr attrSetBlob)
    setVtblSlot vt 27 (nativeFnPtr attrSetUnknown)
    setVtblSlot vt 28 (nativeFnPtr mfStubOk)               // LockStore
    setVtblSlot vt 29 (nativeFnPtr mfStubOk)               // UnlockStore
    setVtblSlot vt 30 (nativeFnPtr attrGetCount)
    setVtblSlot vt 31 (nativeFnPtr mfStubNotImpl)          // GetItemByIndex
    setVtblSlot vt 32 (nativeFnPtr attrCopyAllItems)

let private ensureMfVtables () : bool =
    let v = envState.Vtbl
    if v.Ready then true
    else
        // 33 + 38 + 47 + 8 + 10 + 8 + 10 + 36 + 26 + 8 = 224 slots -> 4096 bytes
        let mem = allocNativePages 4096L
        if mem = 0L then false
        else
            let mutable cur = mem
            let allocV (slots: int) : int64 =
                let baseSlot = cur
                cur <- cur + int64 slots * 8L
                let un = nativeFnPtr mfStubNotImpl
                for i = 0 to slots - 1 do setVtblSlot baseSlot i un
                setVtblSlot baseSlot 0 (nativeFnPtr mfQueryInterface)
                setVtblSlot baseSlot 1 (nativeFnPtr mfAddRef)
                setVtblSlot baseSlot 2 (nativeFnPtr mfRelease)
                baseSlot

            let vAttr = allocV 33
            populateAttrVtblSlots vAttr

            let vMt = allocV 38
            populateAttrVtblSlots vMt
            setVtblSlot vMt 33 (nativeFnPtr mtGetMajorType)
            setVtblSlot vMt 34 (nativeFnPtr mtIsCompressedFormat)
            setVtblSlot vMt 35 (nativeFnPtr mtIsEqual)

            let vSample = allocV 47
            populateAttrVtblSlots vSample
            setVtblSlot vSample 33 (nativeFnPtr sampleGetFlags)
            setVtblSlot vSample 34 (nativeFnPtr sampleSetFlags)
            setVtblSlot vSample 35 (nativeFnPtr sampleGetTime)
            setVtblSlot vSample 36 (nativeFnPtr sampleSetTime)
            setVtblSlot vSample 37 (nativeFnPtr sampleGetDuration)
            setVtblSlot vSample 38 (nativeFnPtr sampleSetDuration)
            setVtblSlot vSample 39 (nativeFnPtr sampleGetBufferCount)
            setVtblSlot vSample 40 (nativeFnPtr sampleGetBufferByIndex)
            setVtblSlot vSample 41 (nativeFnPtr sampleConvertToContiguousBuffer)
            setVtblSlot vSample 42 (nativeFnPtr sampleAddBuffer)
            setVtblSlot vSample 43 (nativeFnPtr sampleRemoveBufferByIndex)
            setVtblSlot vSample 44 (nativeFnPtr sampleRemoveAllBuffers)
            setVtblSlot vSample 45 (nativeFnPtr sampleGetTotalLength)
            setVtblSlot vSample 46 (nativeFnPtr sampleCopyToBuffer)

            let vBuf = allocV 8
            setVtblSlot vBuf 3 (nativeFnPtr bufLock)
            setVtblSlot vBuf 4 (nativeFnPtr bufUnlock)
            setVtblSlot vBuf 5 (nativeFnPtr bufGetCurrentLength)
            setVtblSlot vBuf 6 (nativeFnPtr bufSetCurrentLength)
            setVtblSlot vBuf 7 (nativeFnPtr bufGetMaxLength)

            let v2D = allocV 10
            setVtblSlot v2D 3 (nativeFnPtr buf2DLock)
            setVtblSlot v2D 4 (nativeFnPtr buf2DUnlock)
            setVtblSlot v2D 5 (nativeFnPtr buf2DGetScanline0AndPitch)
            setVtblSlot v2D 6 (nativeFnPtr buf2DIsContiguous)
            setVtblSlot v2D 7 (nativeFnPtr buf2DGetContiguousLength)
            setVtblSlot v2D 8 (nativeFnPtr buf2DContiguousCopyTo)
            setVtblSlot v2D 9 (nativeFnPtr buf2DContiguousCopyFrom)

            let vDxgi = allocV 8
            setVtblSlot vDxgi 3 (nativeFnPtr dxgiBufGetResource)
            setVtblSlot vDxgi 4 (nativeFnPtr dxgiBufGetSubresourceIndex)
            setVtblSlot vDxgi 5 (nativeFnPtr dxgiBufGetUnknown)
            setVtblSlot vDxgi 6 (nativeFnPtr dxgiBufSetUnknown)

            let vMgr = allocV 10
            setVtblSlot vMgr 3 (nativeFnPtr devMgrCloseDeviceHandle)
            setVtblSlot vMgr 4 (nativeFnPtr devMgrGetVideoService)
            setVtblSlot vMgr 5 (nativeFnPtr devMgrLockDevice)
            setVtblSlot vMgr 6 (nativeFnPtr devMgrOpenDeviceHandle)
            setVtblSlot vMgr 7 (nativeFnPtr devMgrResetDevice)
            setVtblSlot vMgr 8 (nativeFnPtr devMgrTestDevice)
            setVtblSlot vMgr 9 (nativeFnPtr devMgrUnlockDevice)

            let vAct = allocV 36
            populateAttrVtblSlots vAct
            setVtblSlot vAct 33 (nativeFnPtr activateObject)
            setVtblSlot vAct 34 (nativeFnPtr activateShutdownObject)
            setVtblSlot vAct 35 (nativeFnPtr activateDetachObject)

            let vMft = allocV 26
            setVtblSlot vMft 3 (nativeFnPtr mftGetStreamLimits)
            setVtblSlot vMft 4 (nativeFnPtr mftGetStreamCount)
            setVtblSlot vMft 5 (nativeFnPtr mftGetStreamIDs)
            setVtblSlot vMft 6 (nativeFnPtr mftGetInputStreamInfo)
            setVtblSlot vMft 7 (nativeFnPtr mftGetOutputStreamInfo)
            setVtblSlot vMft 8 (nativeFnPtr mftGetAttributes)
            setVtblSlot vMft 9 (nativeFnPtr mfStubNotImpl)
            setVtblSlot vMft 10 (nativeFnPtr mfStubNotImpl)
            setVtblSlot vMft 11 (nativeFnPtr mfStubNotImpl)
            setVtblSlot vMft 12 (nativeFnPtr mfStubNotImpl)
            setVtblSlot vMft 13 (nativeFnPtr mftGetInputAvailableType)
            setVtblSlot vMft 14 (nativeFnPtr mftGetOutputAvailableType)
            setVtblSlot vMft 15 (nativeFnPtr mftSetInputType)
            setVtblSlot vMft 16 (nativeFnPtr mftSetOutputType)
            setVtblSlot vMft 17 (nativeFnPtr mftGetInputCurrentType)
            setVtblSlot vMft 18 (nativeFnPtr mftGetOutputCurrentType)
            setVtblSlot vMft 19 (nativeFnPtr mftGetInputStatus)
            setVtblSlot vMft 20 (nativeFnPtr mftGetOutputStatus)
            setVtblSlot vMft 21 (nativeFnPtr mfStubNotImpl)
            setVtblSlot vMft 22 (nativeFnPtr mfStubOk)
            setVtblSlot vMft 23 (nativeFnPtr mftProcessMessage)
            setVtblSlot vMft 24 (nativeFnPtr mftProcessInput)
            setVtblSlot vMft 25 (nativeFnPtr mftProcessOutput)

            let vGen = allocV 8

            v.PageBase <- mem
            v.Attributes <- vAttr
            v.MediaType <- vMt
            v.Sample <- vSample
            v.MediaBuffer <- vBuf
            v.Buffer2D <- v2D
            v.DxgiBuffer <- vDxgi
            v.DxgiDevMgr <- vMgr
            v.Activate <- vAct
            v.Transform <- vMft
            v.GenericObj <- vGen
            v.Ready <- true
            true

// ---- Public Capability Wiring & Telemetry API ------------------------------

/// Wire an attenuated `VideoCodec/1` capability port into this NT Environment.
let bindVideoCodecPort (port: MfVideoCodecPort) : unit =
    envState.CodecPort <- Some port

/// Remove the `VideoCodec/1` capability port (NT Environment becomes unprivileged/no-codec).
let unbindVideoCodecPort () : unit =
    envState.CodecPort <- None

/// Reset all MF environment COM state & counters (for clean test isolation).
let resetEnvironment () : unit =
    for i = 0 to envState.TransformCount - 1 do
        if envState.Transforms.[i].Active then
            teardownTransformSession envState.Transforms.[i]
            envState.Transforms.[i].Active <- false
    for i = 0 to envState.BufferCount - 1 do
        if envState.Buffers.[i].Active then
            let b = envState.Buffers.[i]
            b.Active <- false
            if b.CachedTex2D <> 0L then releaseD3dComPtr b.CachedTex2D |> ignore
            if b.SurfaceObj <> 0L then releaseD3dComPtr b.SurfaceObj |> ignore
            match b.Buf with
            | Some r -> EnvironmentBuffers.release r
            | None -> ()
            b.Buf <- None
    for i = 0 to envState.ComSlotCount - 1 do
        if envState.ComSlots.[i].Active then
            freeComHeader envState.ComSlots.[i].HeaderObj
            envState.ComSlots.[i].Active <- false
    envState.StartupCount <- 0
    envState.LockCount <- 0
    envState.NextResetToken <- 1u
    envState.NextWorkQueueId <- 1u
    envState.CodecPort <- None
    envState.ComSlotCount <- 0
    envState.LiveComCount <- 0L
    envState.AttrBagCount <- 0
    envState.SampleCount <- 0
    envState.BufferCount <- 0
    envState.DevMgrCount <- 0
    envState.ActivateCount <- 0
    envState.TransformCount <- 0
    envState.LeaseReleaseCount <- 0
    envState.BitstreamCopies <- 0L
    envState.PixelCopies <- 0L
    envState.DecodeCalls <- 0L
    envState.EncodeCalls <- 0L
    envState.DxgiBuffersCreated <- 0L
    envState.GpuSurfaceImports <- 0L
    envState.LeasesReleasedOnComDrop <- 0L
    envState.RevokedRejects <- 0L

let mfTelemetry () : MfTelemetrySnapshot =
    { BitstreamCopies = envState.BitstreamCopies
      PixelCopies = envState.PixelCopies
      DecodeCalls = envState.DecodeCalls
      EncodeCalls = envState.EncodeCalls
      DxgiBuffersCreated = envState.DxgiBuffersCreated
      GpuSurfaceImports = envState.GpuSurfaceImports
      LeasesReleasedOnComDrop = envState.LeasesReleasedOnComDrop
      RevokedRejects = envState.RevokedRejects
      LiveComObjects = envState.LiveComCount }

// ---- Core `mfplat.dll` Public Implementations ------------------------------

let MFStartup (_version: uint32) (_dwFlags: uint32) : int =
    if not (ensureMfVtables ()) then MF_E_OUTOFMEMORY
    else
        envState.StartupCount <- envState.StartupCount + 1
        MF_S_OK

let MFShutdown () : int =
    if envState.StartupCount <= 0 then MF_E_PLATFORM_NOT_INITIALIZED
    else
        envState.StartupCount <- envState.StartupCount - 1
        if envState.StartupCount = 0 then
            for i = 0 to envState.TransformCount - 1 do
                if envState.Transforms.[i].Active then
                    teardownTransformSession envState.Transforms.[i]
        MF_S_OK

let MFCreateAttributes (ppMFAttributes: int64) (_cInitialSize: uint32) : int =
    if ppMFAttributes = 0L then MF_E_POINTER
    else
        write64 ppMFAttributes 0L
        if not (ensureMfVtables ()) then MF_E_OUTOFMEMORY
        else
            let idx = allocAttrBagPayload ()
            let hdr = allocComSlot envState.Vtbl.Attributes KindAttributes idx
            if hdr = 0L then MF_E_OUTOFMEMORY
            else write64 ppMFAttributes hdr; MF_S_OK

let MFCreateMediaType (ppMFType: int64) : int =
    if ppMFType = 0L then MF_E_POINTER
    else
        write64 ppMFType 0L
        if not (ensureMfVtables ()) then MF_E_OUTOFMEMORY
        else
            let idx = allocAttrBagPayload ()
            let hdr = allocComSlot envState.Vtbl.MediaType KindMediaType idx
            if hdr = 0L then MF_E_OUTOFMEMORY
            else write64 ppMFType hdr; MF_S_OK

let MFCreateSample (ppIMFSample: int64) : int =
    if ppIMFSample = 0L then MF_E_POINTER
    else
        write64 ppIMFSample 0L
        if not (ensureMfVtables ()) then MF_E_OUTOFMEMORY
        else
            let idx = allocSamplePayload ()
            let hdr = allocComSlot envState.Vtbl.Sample KindSample idx
            if hdr = 0L then
                envState.Samples.[idx].Active <- false
                MF_E_OUTOFMEMORY
            else write64 ppIMFSample hdr; MF_S_OK

let MFCreateAlignedMemoryBuffer (cbMaxLength: uint32) (_cbAlignment: uint32) (ppBuffer: int64) : int =
    if ppBuffer = 0L then MF_E_POINTER
    elif cbMaxLength = 0u then MF_E_INVALIDARG
    else
        write64 ppBuffer 0L
        if not (ensureMfVtables ()) then MF_E_OUTOFMEMORY
        else
            match EnvironmentBuffers.allocRaw (int64 cbMaxLength) with
            | None -> MF_E_OUTOFMEMORY
            | Some r ->
                let bIdx = allocBufferPayload ()
                let b = envState.Buffers.[bIdx]
                b.Buf <- Some r
                b.MaxLength <- int cbMaxLength
                b.CurrentLength <- 0
                let hdr = allocComSlot envState.Vtbl.MediaBuffer KindMediaBuffer bIdx
                if hdr = 0L then
                    b.Active <- false
                    EnvironmentBuffers.release r
                    MF_E_OUTOFMEMORY
                else
                    b.HeaderMain <- hdr
                    write64 ppBuffer hdr
                    MF_S_OK

let MFCreateMemoryBuffer (cbMaxLength: uint32) (ppBuffer: int64) : int =
    MFCreateAlignedMemoryBuffer cbMaxLength 64u ppBuffer

let MFCreate2DMediaBuffer (dwWidth: uint32) (dwHeight: uint32) (dwFourCC: uint32) (_fBottomUp: int) (ppBuffer: int64) : int =
    if ppBuffer = 0L then MF_E_POINTER
    elif dwWidth = 0u || dwHeight = 0u then MF_E_INVALIDARG
    else
        write64 ppBuffer 0L
        if not (ensureMfVtables ()) then MF_E_OUTOFMEMORY
        else
            let struct (pitch, total) = calc2DPlaneLayout (int dwFourCC) (int dwWidth) (int dwHeight)
            if total <= 0 then MF_E_INVALIDARG
            else
                match EnvironmentBuffers.allocRaw (int64 total) with
                | None -> MF_E_OUTOFMEMORY
                | Some r ->
                    let bIdx = allocBufferPayload ()
                    let b = envState.Buffers.[bIdx]
                    b.Buf <- Some r
                    b.MaxLength <- total
                    b.CurrentLength <- total
                    b.Width <- int dwWidth
                    b.Height <- int dwHeight
                    b.Pitch <- pitch
                    b.Fourcc <- int dwFourCC
                    let hdr = allocComSlot envState.Vtbl.MediaBuffer KindMediaBuffer bIdx
                    if hdr = 0L then
                        b.Active <- false
                        EnvironmentBuffers.release r
                        MF_E_OUTOFMEMORY
                    else
                        b.HeaderMain <- hdr
                        write64 ppBuffer hdr
                        MF_S_OK

let MFCreateDXGISurfaceBuffer (riid: int64) (punkSurface: int64) (uSubresourceIndex: uint32) (_fBottomUpWhenLinear: int) (ppBuffer: int64) : int =
    if ppBuffer = 0L || punkSurface = 0L then MF_E_POINTER
    else
        write64 ppBuffer 0L
        if riid <> 0L && not (guidEquals riid IID_ID3D11Texture2D) && not (guidEquals riid IID_IDXGISurface) && not (guidEquals riid IID_IUnknown) then
            MF_E_NOINTERFACE
        elif not (ensureMfVtables ()) then MF_E_OUTOFMEMORY
        else
            let bIdx = allocBufferPayload ()
            let b = envState.Buffers.[bIdx]
            b.SubresourceIndex <- uSubresourceIndex
            b.SurfaceObj <- punkSurface
            addRefD3dComPtr punkSurface |> ignore
            match tryGetTexture2DInfo punkSurface with
            | Some (texBuf, w, h, fmt, rowPitch) ->
                match EnvironmentBuffers.tryRetain texBuf with
                | Some retained ->
                    let len = int (EnvironmentBuffers.length retained)
                    b.Buf <- Some retained
                    b.MaxLength <- len
                    b.CurrentLength <- len
                    b.Width <- w
                    b.Height <- h
                    b.Pitch <- rowPitch
                    b.Fourcc <- dxgiFmtToFourcc fmt
                | None -> ()
            | None -> ()
            let hdr = allocComSlot envState.Vtbl.MediaBuffer KindMediaBuffer bIdx
            if hdr = 0L then
                b.Active <- false
                releaseD3dComPtr punkSurface |> ignore
                match b.Buf with | Some r -> EnvironmentBuffers.release r | None -> ()
                MF_E_OUTOFMEMORY
            else
                b.HeaderMain <- hdr
                envState.DxgiBuffersCreated <- envState.DxgiBuffersCreated + 1L
                write64 ppBuffer hdr
                MF_S_OK

let MFCreateDXGIDeviceManager (pResetToken: int64) (ppDeviceManager: int64) : int =
    if pResetToken = 0L || ppDeviceManager = 0L then MF_E_POINTER
    else
        write64 ppDeviceManager 0L
        if not (ensureMfVtables ()) then MF_E_OUTOFMEMORY
        else
            let tok = envState.NextResetToken
            envState.NextResetToken <- tok + 1u
            let idx = allocDevMgrPayload tok
            let hdr = allocComSlot envState.Vtbl.DxgiDevMgr KindDxgiDevMgr idx
            if hdr = 0L then
                envState.DevMgrs.[idx].Active <- false
                MF_E_OUTOFMEMORY
            else
                write32 pResetToken (int tok)
                write64 ppDeviceManager hdr
                MF_S_OK

let MFTEnumEx (guidCategory: int64) (_flags: uint32) (pInputType: int64) (pOutputType: int64) (pppMFTActivate: int64) (pnumMFTActivate: int64) : int =
    if pppMFTActivate = 0L || pnumMFTActivate = 0L then MF_E_POINTER
    else
        write64 pppMFTActivate 0L
        write32 pnumMFTActivate 0
        if envState.StartupCount <= 0 then MF_E_PLATFORM_NOT_INITIALIZED
        elif not (ensureMfVtables ()) then MF_E_OUTOFMEMORY
        elif guidCategory = 0L then MF_E_INVALIDARG
        else
            // Strictly gated by NT Environment's attenuated VideoCodec/1 capability!
            match envState.CodecPort with
            | None -> MF_S_OK
            | Some port when port.IsRevoked () -> MF_S_OK
            | Some port ->
                let modeWireOpt =
                    if guidEquals guidCategory MFT_CATEGORY_VIDEO_DECODER then Some VC_MODE_DECODE
                    elif guidEquals guidCategory MFT_CATEGORY_VIDEO_ENCODER then Some VC_MODE_ENCODE
                    else None
                match modeWireOpt with
                | None -> MF_S_OK
                | Some modeWire ->
                    let modeBit = if modeWire = VC_MODE_DECODE then VC_MODE_MASK_DECODE else VC_MODE_MASK_ENCODE
                    if (port.AllowedModesMask &&& modeBit) = 0 then MF_S_OK
                    else
                        let filterCodec =
                            if modeWire = VC_MODE_DECODE && pInputType <> 0L then
                                subtypeToCodecWire (readGuidFrom (pInputType + 16L))
                            elif modeWire = VC_MODE_ENCODE && pOutputType <> 0L then
                                subtypeToCodecWire (readGuidFrom (pOutputType + 16L))
                            else 0
                        let filterPixFmt =
                            if modeWire = VC_MODE_DECODE && pOutputType <> 0L then
                                subtypeToPixFmtWire (readGuidFrom (pOutputType + 16L))
                            elif modeWire = VC_MODE_ENCODE && pInputType <> 0L then
                                subtypeToPixFmtWire (readGuidFrom (pInputType + 16L))
                            else 0
                        let pixOk = filterPixFmt = 0 || filterPixFmt = VC_PIXFMT_NV12 || filterPixFmt = VC_PIXFMT_P010 || filterPixFmt = VC_PIXFMT_BGRA8
                        if not pixOk then MF_S_OK
                        else
                            let candidates = [| VC_CODEC_H264; VC_CODEC_HEVC; VC_CODEC_VP9; VC_CODEC_AV1 |]
                            let matched = Array.zeroCreate<int> 4
                            let mutable count = 0
                            for i = 0 to candidates.Length - 1 do
                                let c = candidates.[i]
                                if (filterCodec = 0 || filterCodec = c)
                                   && (port.AllowedCodecsMask &&& codecWireToMask c) <> 0
                                   && port.SupportsCodecMode c modeWire then
                                    matched.[count] <- c
                                    count <- count + 1
                            if count = 0 then MF_S_OK
                            else
                                let arrMem = mfCoTaskMemAlloc (int64 count * 8L)
                                if arrMem = 0L then MF_E_OUTOFMEMORY
                                else
                                    for i = 0 to count - 1 do
                                        let c = matched.[i]
                                        let aIdx = allocActivatePayload c modeWire
                                        let ac = envState.Activates.[aIdx]
                                        bagSet ac.Attrs MFT_FRIENDLY_NAME_Attribute (AttrStr (codecFriendlyName port.BackendName c modeWire))
                                        bagSet ac.Attrs MFT_ENUM_HARDWARE_URL_Attribute (AttrStr ("rbt://VideoCodec/1/" + port.BackendName))
                                        bagSet ac.Attrs MFT_TRANSFORM_CLSID_Attribute (AttrGuid (codecClsid c modeWire))
                                        bagSet ac.Attrs MF_SA_D3D11_AWARE (AttrU32 1u)
                                        let aHdr = allocComSlot envState.Vtbl.Activate KindActivate aIdx
                                        write64 (arrMem + int64 i * 8L) aHdr
                                    write64 pppMFTActivate arrMem
                                    write32 pnumMFTActivate count
                                    MF_S_OK

let MFTEnum (guidCategory: int64) (flags: uint32) (pInputType: int64) (pOutputType: int64) (_pAttributes: int64) (ppclsidMFT: int64) (pcMFTs: int64) : int =
    if ppclsidMFT = 0L || pcMFTs = 0L then MF_E_POINTER
    else
        write64 ppclsidMFT 0L
        write32 pcMFTs 0
        if envState.StartupCount <= 0 then MF_E_PLATFORM_NOT_INITIALIZED
        elif guidCategory = 0L then MF_E_INVALIDARG
        else
            let _ = flags
            match envState.CodecPort with
            | None -> MF_S_OK
            | Some port when port.IsRevoked () -> MF_S_OK
            | Some port ->
                let modeWire =
                    if guidEquals guidCategory MFT_CATEGORY_VIDEO_DECODER then VC_MODE_DECODE
                    elif guidEquals guidCategory MFT_CATEGORY_VIDEO_ENCODER then VC_MODE_ENCODE
                    else 0
                let modeBit = if modeWire = VC_MODE_DECODE then VC_MODE_MASK_DECODE elif modeWire = VC_MODE_ENCODE then VC_MODE_MASK_ENCODE else 0
                if modeWire = 0 || (port.AllowedModesMask &&& modeBit) = 0 then MF_S_OK
                else
                    let filterCodec =
                        if modeWire = VC_MODE_DECODE && pInputType <> 0L then subtypeToCodecWire (readGuidFrom (pInputType + 16L))
                        elif modeWire = VC_MODE_ENCODE && pOutputType <> 0L then subtypeToCodecWire (readGuidFrom (pOutputType + 16L))
                        else 0
                    let candidates = [| VC_CODEC_H264; VC_CODEC_HEVC; VC_CODEC_VP9; VC_CODEC_AV1 |]
                    let matched = Array.zeroCreate<int> 4
                    let mutable count = 0
                    for i = 0 to candidates.Length - 1 do
                        let c = candidates.[i]
                        if (filterCodec = 0 || filterCodec = c)
                           && (port.AllowedCodecsMask &&& codecWireToMask c) <> 0
                           && port.SupportsCodecMode c modeWire then
                            matched.[count] <- c
                            count <- count + 1
                    if count = 0 then MF_S_OK
                    else
                        let mem = mfCoTaskMemAlloc (int64 count * 16L)
                        if mem = 0L then MF_E_OUTOFMEMORY
                        else
                            for i = 0 to count - 1 do
                                writeGuidTo (mem + int64 i * 16L) (codecClsid matched.[i] modeWire)
                            write64 ppclsidMFT mem
                            write32 pcMFTs count
                            MF_S_OK

let MFCreateAsyncResult (_punkObject: int64) (_pCallback: int64) (_punkState: int64) (ppAsyncResult: int64) : int =
    if ppAsyncResult = 0L then MF_E_POINTER
    else
        write64 ppAsyncResult 0L
        if not (ensureMfVtables ()) then MF_E_OUTOFMEMORY
        else
            let hdr = allocComSlot envState.Vtbl.GenericObj KindGenericObj 0
            if hdr = 0L then MF_E_OUTOFMEMORY else write64 ppAsyncResult hdr; MF_S_OK

let MFCreateEventQueue (ppMediaEventQueue: int64) : int =
    if ppMediaEventQueue = 0L then MF_E_POINTER
    else
        write64 ppMediaEventQueue 0L
        if not (ensureMfVtables ()) then MF_E_OUTOFMEMORY
        else
            let hdr = allocComSlot envState.Vtbl.GenericObj KindGenericObj 0
            if hdr = 0L then MF_E_OUTOFMEMORY else write64 ppMediaEventQueue hdr; MF_S_OK

let MFGetStrideForBitmapInfoHeader (format: uint32) (dwWidth: uint32) (pStride: int64) : int =
    if pStride = 0L then MF_E_POINTER
    elif dwWidth = 0u then MF_E_INVALIDARG
    else
        let stride =
            match int format with
            | FOURCC_NV12 -> int dwWidth
            | FOURCC_P010 -> int dwWidth * 2
            | _ -> int dwWidth * 4
        write32 pStride stride
        MF_S_OK

let MFCalculateImageSize (guidSubtype: int64) (unWidth: uint32) (unHeight: uint32) (pcbImageSize: int64) : int =
    if guidSubtype = 0L || pcbImageSize = 0L then MF_E_POINTER
    elif unWidth = 0u || unHeight = 0u then MF_E_INVALIDARG
    else
        let sub = readGuidFrom guidSubtype
        let fcc =
            if guidPairEq sub MFVideoFormat_NV12 then FOURCC_NV12
            elif guidPairEq sub MFVideoFormat_P010 then FOURCC_P010
            else FOURCC_ARGB32
        let struct (_, total) = calc2DPlaneLayout fcc (int unWidth) (int unHeight)
        write32 pcbImageSize total
        MF_S_OK

let MFLockPlatform () : int =
    envState.LockCount <- envState.LockCount + 1
    MF_S_OK

let MFUnlockPlatform () : int =
    if envState.LockCount > 0 then envState.LockCount <- envState.LockCount - 1
    MF_S_OK

let MFCreateMediaBufferWrapper (pBuffer: int64) (cbOffset: uint32) (cbLength: uint32) (ppBuffer: int64) : int =
    if pBuffer = 0L || ppBuffer = 0L then MF_E_POINTER
    else
        write64 ppBuffer 0L
        match tryGetBufferState pBuffer with
        | None -> MF_E_INVALIDARG
        | Some src ->
            if int cbOffset + int cbLength > src.MaxLength then MF_E_INVALIDARG
            else
                let bIdx = allocBufferPayload ()
                let b = envState.Buffers.[bIdx]
                b.Buf <- match src.Buf with | Some r -> EnvironmentBuffers.tryRetain r | None -> None
                b.ExternalVa <- src.ExternalVa
                b.ExternalHandle <- src.ExternalHandle
                b.ExternalOffset <- src.ExternalOffset + int cbOffset
                b.MaxLength <- int cbLength
                b.CurrentLength <- int cbLength
                let hdr = allocComSlot envState.Vtbl.MediaBuffer KindMediaBuffer bIdx
                if hdr = 0L then
                    b.Active <- false
                    match b.Buf with | Some r -> EnvironmentBuffers.release r | None -> ()
                    MF_E_OUTOFMEMORY
                else
                    b.HeaderMain <- hdr
                    write64 ppBuffer hdr
                    MF_S_OK

let MFAllocateWorkQueue (pdwWorkQueue: int64) : int =
    if pdwWorkQueue = 0L then MF_E_POINTER
    else
        let q = envState.NextWorkQueueId
        envState.NextWorkQueueId <- q + 1u
        write32 pdwWorkQueue (int q)
        MF_S_OK

let MFUnlockWorkQueue (_dwWorkQueue: uint32) : int = MF_S_OK

// ---- `mf.dll` Facade Implementations ---------------------------------------

let private allocGenericMfObj (ppOut: int64) : int =
    if ppOut = 0L then MF_E_POINTER
    else
        write64 ppOut 0L
        if not (ensureMfVtables ()) then MF_E_OUTOFMEMORY
        else
            let hdr = allocComSlot envState.Vtbl.GenericObj KindGenericObj 0
            if hdr = 0L then MF_E_OUTOFMEMORY else write64 ppOut hdr; MF_S_OK

let MFCreateMediaSession (_pConfiguration: int64) (ppMediaSession: int64) : int = allocGenericMfObj ppMediaSession
let MFCreateSourceResolver (ppISourceResolver: int64) : int = allocGenericMfObj ppISourceResolver
let MFCreateTopology (ppTopology: int64) : int = allocGenericMfObj ppTopology
let MFCreateTopologyNode (_nodeType: int) (ppNode: int64) : int = allocGenericMfObj ppNode
let MFCreateAudioRendererActivate (ppActivate: int64) : int = allocGenericMfObj ppActivate
let MFCreateVideoRendererActivate (_hwndVideo: int64) (ppActivate: int64) : int = allocGenericMfObj ppActivate
let MFCreatePresentationClock (ppPresentationClock: int64) : int = allocGenericMfObj ppPresentationClock
let MFCreateSystemTimeSource (ppSystemTimeSource: int64) : int = allocGenericMfObj ppSystemTimeSource
let MFCreateTranscodeProfile (outProfile: int64) : int = allocGenericMfObj outProfile
let MFCreateTranscodeTopology (_pSrc: int64) (_pwszOut: int64) (_pProfile: int64) (ppTopo: int64) : int = allocGenericMfObj ppTopo

let MFGetService (punkObject: int64) (_guidService: int64) (riid: int64) (ppvObject: int64) : int =
    if punkObject = 0L || ppvObject = 0L then MF_E_POINTER
    else
        write64 ppvObject 0L
        if Option.isSome (tryGetComSlot punkObject) then mfQueryInterface punkObject riid ppvObject
        else MF_E_NOINTERFACE

let MFEnumDeviceSources (_pAttributes: int64) (pppSourceActivate: int64) (pcSourceActivate: int64) : int =
    if pppSourceActivate = 0L || pcSourceActivate = 0L then MF_E_POINTER
    else
        write64 pppSourceActivate 0L
        write32 pcSourceActivate 0
        MF_S_OK

// ---- `mfreadwrite.dll` Facade Implementations ------------------------------

let MFCreateSourceReaderFromURL (_pwszURL: int64) (_pAttributes: int64) (ppSourceReader: int64) : int =
    allocGenericMfObj ppSourceReader

let MFCreateSourceReaderFromByteStream (_pByteStream: int64) (_pAttributes: int64) (ppSourceReader: int64) : int =
    allocGenericMfObj ppSourceReader

let MFCreateSourceReaderFromMediaSource (_pMediaSource: int64) (_pAttributes: int64) (ppSourceReader: int64) : int =
    allocGenericMfObj ppSourceReader

let MFCreateSinkWriterFromURL (_pwszOutputURL: int64) (_pByteStream: int64) (_pAttributes: int64) (ppSinkWriter: int64) : int =
    allocGenericMfObj ppSinkWriter

let MFCreateSinkWriterFromMediaSink (_pMediaSink: int64) (_pAttributes: int64) (ppSinkWriter: int64) : int =
    allocGenericMfObj ppSinkWriter

// ---- Zero-Copy Off-Heap Buffer Attachment & Direct FSI Helpers -------------

/// Create a zero-copy `IMFMediaBuffer` directly wrapping a pre-registered
/// `VideoCodec/1` off-heap `OffHeapBufRef` bitstream slice (`bsCopies = 0`).
let mfCreateOffHeapBitstreamBuffer (bufHandle: int) (baseVa: int64<mfva>) (offset: int) (length: int) (capacity: int) : int64 =
    if not (ensureMfVtables ()) || bufHandle <= 0 || length < 0 || offset + length > capacity then 0L
    else
        let bIdx = allocBufferPayload ()
        let b = envState.Buffers.[bIdx]
        b.ExternalVa <- baseVa
        b.ExternalHandle <- bufHandle
        b.ExternalOffset <- offset
        b.MaxLength <- capacity
        b.CurrentLength <- length
        let hdr = allocComSlot envState.Vtbl.MediaBuffer KindMediaBuffer bIdx
        if hdr = 0L then b.Active <- false; 0L
        else
            b.HeaderMain <- hdr
            hdr

/// Create a zero-copy `IMFMediaBuffer` / `IMFDXGIBuffer` directly wrapping a
/// pre-registered `VideoCodec/1` off-heap NV12/P010 frame for encode (`pxCopies = 0`).
let mfCreateOffHeapFrameBuffer (bufHandle: int) (baseVa: int64<mfva>) (width: int) (height: int) (pitch: int) (fourcc: int) (capacity: int) : int64 =
    if not (ensureMfVtables ()) || bufHandle <= 0 || capacity <= 0 then 0L
    else
        let bIdx = allocBufferPayload ()
        let b = envState.Buffers.[bIdx]
        b.ExternalVa <- baseVa
        b.ExternalHandle <- bufHandle
        b.ExternalOffset <- 0
        b.MaxLength <- capacity
        b.CurrentLength <- capacity
        b.Width <- width
        b.Height <- height
        b.Pitch <- pitch
        b.Fourcc <- fourcc
        let hdr = allocComSlot envState.Vtbl.DxgiBuffer KindDxgiBuffer bIdx
        if hdr = 0L then b.Active <- false; 0L
        else
            b.HeaderDxgi <- hdr
            hdr

/// Bind a pre-registered off-heap output bitstream `BufHandle` to an encode MFT (0 copies!).
let mfTransformBindEncodeOutputBuf (mftObj: int64) (outBufHandle: int) : bool =
    match tryGetTransform mftObj with
    | Some t when t.ModeWire = VC_MODE_ENCODE ->
        t.DefaultEncodeOutHandle <- outBufHandle
        true
    | _ -> false

/// Inspect the `VideoCodec/1` session ID opened by a live `IMFTransform`.
let mfTransformGetSessionId (mftObj: int64) : int =
    match tryGetTransform mftObj with
    | Some t when t.SessionOpen -> t.SessionId
    | _ -> 0

/// Inspect the zero-copy `MfGpuSurfaceImport` carried by an `IMFDXGIBuffer`.
let mfDxgiBufTryGetGpuImport (bufObj: int64) : MfGpuSurfaceImport option =
    match tryGetBufferState bufObj with
    | Some b -> b.GpuImport
    | None -> None

/// Inspect the zero-copy `MfDecodedFrame` carried by an `IMFDXGIBuffer`.
let mfDxgiBufTryGetDecodedFrame (bufObj: int64) : MfDecodedFrame option =
    match tryGetBufferState bufObj with
    | Some b -> b.DecodedFrame
    | None -> None

/// Inspect the zero-copy `MfEncodedPacket` carried by an encode output `IMFMediaBuffer`.
let mfBufTryGetEncodedPacket (bufObj: int64) : MfEncodedPacket option =
    match tryGetBufferState bufObj with
    | Some b -> b.EncodedPacket
    | None -> None

// Direct managed COM method wrappers (invoking the exact same NativeCallable methods!)
let mfComQueryInterface self riid ppv = mfQueryInterface self riid ppv
let mfComAddRef self = mfAddRef self
let mfComRelease self = mfRelease self
let mfAttrGetU32 self k p = attrGetUINT32 self k p
let mfAttrSetU32 self k v = attrSetUINT32 self k v
let mfAttrGetU64 self k p = attrGetUINT64 self k p
let mfAttrSetU64 self k v = attrSetUINT64 self k v
let mfAttrGetGuid self k p = attrGetGUID self k p
let mfAttrSetGuid self k v = attrSetGUID self k v
let mfAttrGetStrLen self k p = attrGetStringLength self k p
let mfAttrGetStr self k buf cap len = attrGetString self k buf cap len
let mfAttrSetStr self k v = attrSetString self k v
let mfAttrGetCount self p = attrGetCount self p
let mfMtGetMajorType self p = mtGetMajorType self p
let mfMtIsCompressed self p = mtIsCompressedFormat self p
let mfSampleGetTime self p = sampleGetTime self p
let mfSampleSetTime self t = sampleSetTime self t
let mfSampleGetBufCount self p = sampleGetBufferCount self p
let mfSampleGetBufByIdx self i p = sampleGetBufferByIndex self i p
let mfSampleAddBuf self b = sampleAddBuffer self b
let mfSampleGetTotalLen self p = sampleGetTotalLength self p
let mfBufLock self pb pm pc = bufLock self pb pm pc
let mfBufUnlock self = bufUnlock self
let mfBufGetCurLen self p = bufGetCurrentLength self p
let mfBufSetCurLen self n = bufSetCurrentLength self n
let mfBufGetMaxLen self p = bufGetMaxLength self p
let mf2DLock self pb pp = buf2DLock self pb pp
let mf2DUnlock self = buf2DUnlock self
let mfDxgiBufGetRes self riid ppv = dxgiBufGetResource self riid ppv
let mfDxgiBufGetSubres self p = dxgiBufGetSubresourceIndex self p
let mfDevMgrReset self dev tok = devMgrResetDevice self dev tok
let mfDevMgrOpen self ph = devMgrOpenDeviceHandle self ph
let mfDevMgrClose self h = devMgrCloseDeviceHandle self h
let mfDevMgrLock self h riid pp blk = devMgrLockDevice self h riid pp blk
let mfDevMgrUnlock self h sv = devMgrUnlockDevice self h sv
let mfDevMgrTest self h = devMgrTestDevice self h
let mfActivateObj self riid ppv = activateObject self riid ppv
let mfActivateShutdown self = activateShutdownObject self
let mfMftGetStreamLimits self a b c d = mftGetStreamLimits self a b c d
let mfMftGetStreamCount self a b = mftGetStreamCount self a b
let mfMftGetStreamIDs self a b c d = mftGetStreamIDs self a b c d
let mfMftGetInStreamInfo self s p = mftGetInputStreamInfo self s p
let mfMftGetOutStreamInfo self s p = mftGetOutputStreamInfo self s p
let mfMftGetAttrs self p = mftGetAttributes self p
let mfMftGetInAvailType self s i p = mftGetInputAvailableType self s i p
let mfMftGetOutAvailType self s i p = mftGetOutputAvailableType self s i p
let mfMftSetInType self s t f = mftSetInputType self s t f
let mfMftSetOutType self s t f = mftSetOutputType self s t f
let mfMftGetInCurType self s p = mftGetInputCurrentType self s p
let mfMftGetOutCurType self s p = mftGetOutputCurrentType self s p
let mfMftProcessMsg self m u = mftProcessMessage self m u
let mfMftProcessIn self s sm f = mftProcessInput self s sm f
let mfMftProcessOut self f c os st = mftProcessOutput self f c os st

// ---- Win64 Canonical `rbt_nt.dll` C ABI Exports ----------------------------

#if RBT_NT

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFStartup")>]
let expMFStartup (v: uint32) (f: uint32) : int = MFStartup v f

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFShutdown")>]
let expMFShutdown () : int = MFShutdown ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateAttributes")>]
let expMFCreateAttributes (pp: int64) (c: uint32) : int = MFCreateAttributes pp c

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateMediaType")>]
let expMFCreateMediaType (pp: int64) : int = MFCreateMediaType pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateSample")>]
let expMFCreateSample (pp: int64) : int = MFCreateSample pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateMemoryBuffer")>]
let expMFCreateMemoryBuffer (cb: uint32) (pp: int64) : int = MFCreateMemoryBuffer cb pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateAlignedMemoryBuffer")>]
let expMFCreateAlignedMemoryBuffer (cb: uint32) (al: uint32) (pp: int64) : int = MFCreateAlignedMemoryBuffer cb al pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreate2DMediaBuffer")>]
let expMFCreate2DMediaBuffer (w: uint32) (h: uint32) (fcc: uint32) (bu: int) (pp: int64) : int = MFCreate2DMediaBuffer w h fcc bu pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateDXGISurfaceBuffer")>]
let expMFCreateDXGISurfaceBuffer (riid: int64) (surf: int64) (sub: uint32) (bu: int) (pp: int64) : int = MFCreateDXGISurfaceBuffer riid surf sub bu pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateDXGIDeviceManager")>]
let expMFCreateDXGIDeviceManager (tok: int64) (pp: int64) : int = MFCreateDXGIDeviceManager tok pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFTEnumEx")>]
let expMFTEnumEx (cat: int64) (fl: uint32) (pIn: int64) (pOut: int64) (ppp: int64) (pn: int64) : int = MFTEnumEx cat fl pIn pOut ppp pn

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFTEnum")>]
let expMFTEnum (cat: int64) (fl: uint32) (pIn: int64) (pOut: int64) (pAt: int64) (ppCls: int64) (pc: int64) : int = MFTEnum cat fl pIn pOut pAt ppCls pc

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateAsyncResult")>]
let expMFCreateAsyncResult (o: int64) (cb: int64) (st: int64) (pp: int64) : int = MFCreateAsyncResult o cb st pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateEventQueue")>]
let expMFCreateEventQueue (pp: int64) : int = MFCreateEventQueue pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFGetStrideForBitmapInfoHeader")>]
let expMFGetStrideForBitmapInfoHeader (fmt: uint32) (w: uint32) (ps: int64) : int = MFGetStrideForBitmapInfoHeader fmt w ps

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCalculateImageSize")>]
let expMFCalculateImageSize (sub: int64) (w: uint32) (h: uint32) (ps: int64) : int = MFCalculateImageSize sub w h ps

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFLockPlatform")>]
let expMFLockPlatform () : int = MFLockPlatform ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFUnlockPlatform")>]
let expMFUnlockPlatform () : int = MFUnlockPlatform ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateMediaBufferWrapper")>]
let expMFCreateMediaBufferWrapper (b: int64) (o: uint32) (l: uint32) (pp: int64) : int = MFCreateMediaBufferWrapper b o l pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFAllocateWorkQueue")>]
let expMFAllocateWorkQueue (p: int64) : int = MFAllocateWorkQueue p

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFUnlockWorkQueue")>]
let expMFUnlockWorkQueue (q: uint32) : int = MFUnlockWorkQueue q

// mf.dll exports
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateMediaSession")>]
let expMFCreateMediaSession (c: int64) (pp: int64) : int = MFCreateMediaSession c pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateSourceResolver")>]
let expMFCreateSourceResolver (pp: int64) : int = MFCreateSourceResolver pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateTopology")>]
let expMFCreateTopology (pp: int64) : int = MFCreateTopology pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateTopologyNode")>]
let expMFCreateTopologyNode (t: int) (pp: int64) : int = MFCreateTopologyNode t pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateAudioRendererActivate")>]
let expMFCreateAudioRendererActivate (pp: int64) : int = MFCreateAudioRendererActivate pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateVideoRendererActivate")>]
let expMFCreateVideoRendererActivate (h: int64) (pp: int64) : int = MFCreateVideoRendererActivate h pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFGetService")>]
let expMFGetService (o: int64) (s: int64) (r: int64) (pp: int64) : int = MFGetService o s r pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFEnumDeviceSources")>]
let expMFEnumDeviceSources (a: int64) (pp: int64) (pc: int64) : int = MFEnumDeviceSources a pp pc

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreatePresentationClock")>]
let expMFCreatePresentationClock (pp: int64) : int = MFCreatePresentationClock pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateSystemTimeSource")>]
let expMFCreateSystemTimeSource (pp: int64) : int = MFCreateSystemTimeSource pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateTranscodeProfile")>]
let expMFCreateTranscodeProfile (pp: int64) : int = MFCreateTranscodeProfile pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateTranscodeTopology")>]
let expMFCreateTranscodeTopology (s: int64) (w: int64) (p: int64) (pp: int64) : int = MFCreateTranscodeTopology s w p pp

// mfreadwrite.dll exports
[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateSourceReaderFromURL")>]
let expMFCreateSourceReaderFromURL (u: int64) (a: int64) (pp: int64) : int = MFCreateSourceReaderFromURL u a pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateSourceReaderFromByteStream")>]
let expMFCreateSourceReaderFromByteStream (b: int64) (a: int64) (pp: int64) : int = MFCreateSourceReaderFromByteStream b a pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateSourceReaderFromMediaSource")>]
let expMFCreateSourceReaderFromMediaSource (s: int64) (a: int64) (pp: int64) : int = MFCreateSourceReaderFromMediaSource s a pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateSinkWriterFromURL")>]
let expMFCreateSinkWriterFromURL (u: int64) (b: int64) (a: int64) (pp: int64) : int = MFCreateSinkWriterFromURL u b a pp

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_MFCreateSinkWriterFromMediaSink")>]
let expMFCreateSinkWriterFromMediaSink (s: int64) (a: int64) (pp: int64) : int = MFCreateSinkWriterFromMediaSink s a pp

#endif
