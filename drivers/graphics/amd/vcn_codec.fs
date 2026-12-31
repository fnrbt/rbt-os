/// Bare-metal AMD VCN hardware video decode & encode driver for:
///   - VCN 2.2 (Cezanne 1002:1638 — EliteBook 845 G8):
///       Decode: H.264, HEVC, VP9 | Encode: H.264, HEVC
///   - VCN 3.0 (Navi 22 1002:73DF — RX 6700 XT):
///       Decode: H.264, HEVC, VP9, AV1 | Encode: H.264, HEVC
///
/// Reference: Linux drivers/gpu/drm/amd/amdgpu/{vcn_v2_0.c,vcn_v2_5.c,vcn_v3_0.c,amdgpu_vcn.c}
///            Mesa src/gallium/drivers/radeonsi/radeon_vcn_{dec,enc}.c.
///
/// Architectural invariants (os/ARCHITECTURE.md):
///   - 100% pure idiomatic F#, zero C, zero #if, zero module-level mutable state,
///     zero [<NoAlloc>] on driver code, zero managed byte[] bitstream/frame copies.
///   - All message buffers, IBs, rings, bitstreams, DPB surfaces, and NV12/P010
///     decode/encode targets use exact off-heap BufH KPtr + GART/VRAM DmaAddr.
module AmdVcnCodec

open VideoCodecWire
open IntelVdboxDecode

// ---- AMD PCI IDs & VCN generation profiles ---------------------------------

[<Literal>]
let AMD_VENDOR_ID = 0x1002
[<Literal>]
let AMD_DID_CEZANNE = 0x1638       // VCN 2.2 (EliteBook 845 G8)
[<Literal>]
let AMD_DID_RENOIR = 0x1636        // VCN 2.2
[<Literal>]
let AMD_DID_NAVI22 = 0x73DF        // VCN 3.0 (RX 6700 XT)
[<Literal>]
let AMD_DID_NAVI21 = 0x73BF        // VCN 3.0
[<Literal>]
let AMD_DID_NAVI23 = 0x73FF        // VCN 3.0

// ---- VCN 2.x / 3.0 MMIO register offsets (dword indices -> byte regoff) ----
// Matches Linux vcn_v2_0.c / vcn_v2_5.c / vcn_v3_0.c UVD segment offsets.

[<Literal>]
let VCN22_UVD_BASE_DW = 0x7800
[<Literal>]
let VCN30_UVD_BASE_DW = 0x7800

// Common UVD decode RBC + GPCOM + encode ring register dword indices
[<Literal>]
let REG_UVD_GPCOM_VCPU_CMD = 0x7873
[<Literal>]
let REG_UVD_GPCOM_VCPU_DATA0 = 0x7874
[<Literal>]
let REG_UVD_GPCOM_VCPU_DATA1 = 0x7875
[<Literal>]
let REG_UVD_LMI_RBC_RB_64BIT_BAR_LOW = 0x7A21
[<Literal>]
let REG_UVD_LMI_RBC_RB_64BIT_BAR_HIGH = 0x7A22
[<Literal>]
let REG_UVD_RBC_RB_RPTR = 0x7A23
[<Literal>]
let REG_UVD_RBC_RB_WPTR = 0x7A24
[<Literal>]
let REG_UVD_RBC_RB_CNTL = 0x7A25
[<Literal>]
let REG_UVD_LMI_RBC_IB_64BIT_BAR_LOW = 0x7A29
[<Literal>]
let REG_UVD_LMI_RBC_IB_64BIT_BAR_HIGH = 0x7A2A
[<Literal>]
let REG_UVD_RBC_IB_SIZE = 0x7A2B
[<Literal>]
let REG_UVD_LMI_RBC_IB_VMID = 0x7A2C
[<Literal>]
let REG_UVD_CONTEXT_ID = 0x7A30
[<Literal>]
let REG_UVD_NO_OP = 0x78FF

// Encode ring 0 registers
[<Literal>]
let REG_UVD_RB_RPTR = 0x7869
[<Literal>]
let REG_UVD_RB_WPTR = 0x786A
[<Literal>]
let REG_UVD_RB_BASE_LO = 0x7867
[<Literal>]
let REG_UVD_RB_BASE_HI = 0x7868
[<Literal>]
let REG_UVD_RB_SIZE = 0x786B

// Doorbell byte offsets (within BAR2 doorbell aperture)
let VCN22_DOORBELL_DEC : int<regoff> = 0x1000<regoff>
let VCN22_DOORBELL_ENC0 : int<regoff> = 0x1008<regoff>
let VCN30_DOORBELL_DEC : int<regoff> = 0x1400<regoff>
let VCN30_DOORBELL_ENC0 : int<regoff> = 0x1408<regoff>

// ---- VCN Decode Ring Commands (amdgpu_vcn.h) -------------------------------

[<Literal>]
let VCN_DEC_CMD_FENCE = 0x00000000
[<Literal>]
let VCN_DEC_CMD_TRAP = 0x00000001
[<Literal>]
let VCN_DEC_CMD_WRITE_REG = 0x00000004
[<Literal>]
let VCN_DEC_CMD_REG_READ_COND_WAIT = 0x00000006
[<Literal>]
let VCN_DEC_CMD_PACKET_START = 0x0000000A
[<Literal>]
let VCN_DEC_CMD_PACKET_END = 0x0000000B

// ---- VCN Decode IB Parameter Types (radeon_vcn_dec.h) ----------------------

[<Literal>]
let RDECODE_IB_PARAM_MSG_HEADER = 0x00000001
[<Literal>]
let RDECODE_IB_PARAM_MSG_BUFFER = 0x00000000
[<Literal>]
let RDECODE_IB_PARAM_DPB_BUFFER = 0x00000001
[<Literal>]
let RDECODE_IB_PARAM_DECODE_TARGET_BUFFER = 0x00000002
[<Literal>]
let RDECODE_IB_PARAM_BITSTREAM_BUFFER = 0x00000003
[<Literal>]
let RDECODE_IB_PARAM_FEEDBACK_BUFFER = 0x00000004
[<Literal>]
let RDECODE_IB_PARAM_CONTEXT_BUFFER = 0x00000005
[<Literal>]
let RDECODE_IB_PARAM_END = 0x0000FFFF

// ---- VCN Decode Message Types & Codec Stream IDs ---------------------------

[<Literal>]
let RDECODE_MSG_CREATE = 0x00000000
[<Literal>]
let RDECODE_MSG_DECODE = 0x00000001
[<Literal>]
let RDECODE_MSG_DESTROY = 0x00000002

[<Literal>]
let RDECODE_MESSAGE_CREATE = 0x00000001
[<Literal>]
let RDECODE_MESSAGE_DECODE = 0x00000002
[<Literal>]
let RDECODE_MESSAGE_AVC = 0x00000006
[<Literal>]
let RDECODE_MESSAGE_HEVC = 0x00000007
[<Literal>]
let RDECODE_MESSAGE_VP9 = 0x0000000A
[<Literal>]
let RDECODE_MESSAGE_AV1 = 0x00000011

[<Literal>]
let RDECODE_CODEC_H264_PERF = 0x00000001
[<Literal>]
let RDECODE_CODEC_HEVC = 0x00000007
[<Literal>]
let RDECODE_CODEC_VP9 = 0x00000009
[<Literal>]
let RDECODE_CODEC_AV1 = 0x00000010

[<Literal>]
let RDECODE_FEEDBACK_STATUS_OK = 0x00000000

// ---- VCN Encode Ring & IB Packet Types (radeon_vcn_enc.h) ------------------

[<Literal>]
let VCN_ENC_CMD_NO_OP = 0x00000000
[<Literal>]
let VCN_ENC_CMD_END = 0x00000001
[<Literal>]
let VCN_ENC_CMD_IB = 0x00000002
[<Literal>]
let VCN_ENC_CMD_FENCE = 0x00000003
[<Literal>]
let VCN_ENC_CMD_TRAP = 0x00000004
[<Literal>]
let VCN_ENC_CMD_SESSION_INFO = 0x00000001

[<Literal>]
let RENCODE_IB_PARAM_SESSION_INFO = 0x00000001
[<Literal>]
let RENCODE_IB_PARAM_TASK_INFO = 0x00000002
[<Literal>]
let RENCODE_IB_PARAM_SESSION_INIT = 0x00000003
[<Literal>]
let RENCODE_IB_PARAM_LAYER_CONTROL = 0x00000004
[<Literal>]
let RENCODE_IB_PARAM_RATE_CONTROL_SESSION_INIT = 0x00000006
[<Literal>]
let RENCODE_IB_PARAM_SPEC_MISC_H264 = 0x0000000B
[<Literal>]
let RENCODE_IB_PARAM_SPEC_MISC_HEVC = 0x00200001
[<Literal>]
let RENCODE_IB_PARAM_ENCODE_PARAMS = 0x0000000F
[<Literal>]
let RENCODE_IB_PARAM_VIDEO_BITSTREAM_BUFFER = 0x00000011
[<Literal>]
let RENCODE_IB_PARAM_FEEDBACK_BUFFER = 0x00000012
[<Literal>]
let RENCODE_IB_PARAM_OP_INITIALIZE = 0x01000001
[<Literal>]
let RENCODE_IB_PARAM_OP_CLOSE_SESSION = 0x01000002
[<Literal>]
let RENCODE_IB_PARAM_OP_ENCODE = 0x01000003

[<Literal>]
let RENCODE_ENCODE_STANDARD_HEVC = 0
[<Literal>]
let RENCODE_ENCODE_STANDARD_H264 = 1

// ---- Hardware Profile Table ------------------------------------------------

type VcnHardwareProfile =
    { Name: string
      DeviceId: int
      VcnMajor: int
      VcnMinor: int
      DecDoorbell: int<regoff>
      EncDoorbell: int<regoff>
      Av1DecodeSupported: bool
      HevcEncodeSupported: bool
      BackendKind: CodecBackendKind }

let vcnProfileForDevice (deviceId: int) : VcnHardwareProfile option =
    match deviceId with
    | AMD_DID_CEZANNE | AMD_DID_RENOIR ->
        Some
            { Name = "AMD-VCN-2.2-Cezanne"
              DeviceId = deviceId
              VcnMajor = 2
              VcnMinor = 2
              DecDoorbell = VCN22_DOORBELL_DEC
              EncDoorbell = VCN22_DOORBELL_ENC0
              Av1DecodeSupported = false
              HevcEncodeSupported = true
              BackendKind = AmdVcn22 }
    | AMD_DID_NAVI22 | AMD_DID_NAVI21 | AMD_DID_NAVI23 ->
        Some
            { Name = "AMD-VCN-3.0-Navi22"
              DeviceId = deviceId
              VcnMajor = 3
              VcnMinor = 0
              DecDoorbell = VCN30_DOORBELL_DEC
              EncDoorbell = VCN30_DOORBELL_ENC0
              Av1DecodeSupported = true
              HevcEncodeSupported = true
              BackendKind = AmdVcn30 }
    | _ -> None

let vcnSupportsCodec (prof: VcnHardwareProfile) (codec: VideoCodecId) (mode: VideoCodecMode) : bool =
    match mode, codec with
    | Decode, H264 -> true
    | Decode, Hevc -> true
    | Decode, Vp9 -> true
    | Decode, Av1 -> prof.Av1DecodeSupported
    | Encode, H264 -> true
    | Encode, Hevc -> prof.HevcEncodeSupported
    | Encode, _ -> false

let vcnDecodeStreamType (codec: VideoCodecId) : int =
    match codec with
    | H264 -> RDECODE_CODEC_H264_PERF
    | Hevc -> RDECODE_CODEC_HEVC
    | Vp9 -> RDECODE_CODEC_VP9
    | Av1 -> RDECODE_CODEC_AV1

let vcnDecodeMessageId (codec: VideoCodecId) : int =
    match codec with
    | H264 -> RDECODE_MESSAGE_AVC
    | Hevc -> RDECODE_MESSAGE_HEVC
    | Vp9 -> RDECODE_MESSAGE_VP9
    | Av1 -> RDECODE_MESSAGE_AV1

// ---- Low-level off-heap dword writer helpers -------------------------------

let private wr32 (baseKva: KPtr) (dwIdx: int) (v: int) =
    kWr32 baseKva ((dwIdx * 4) * 1<bytes>) v

let private wrDma64 (baseKva: KPtr) (dwIdx: int) (d: DmaAddr) =
    wr32 baseKva dwIdx (dmaLo32 d)
    wr32 baseKva (dwIdx + 1) (dmaHi32 d)

/// Encode a PACKET0 header writing `count` consecutive registers starting at `regDw`.
let vcnPacket0Header (regDw: int) (count: int) : int =
    ((count - 1) <<< 16) ||| (regDw &&& 0xFFFF)

// ============================================================================
// VCN Decode Message Buffer & IB Builders (Zero-Copy GART/VRAM DmaAddr!)
// ============================================================================

type VcnDecodeJob =
    { SessionHandle: int
      Codec: VideoCodecId
      Picture: ParsedPictureInfo
      PixelFormat: VideoPixelFormat
      MsgKva: KPtr
      MsgDma: DmaAddr
      BitstreamDma: DmaAddr
      BitstreamLen: int<bytes>
      DpbDma: DmaAddr
      DpbSizeBytes: int<bytes>
      TargetDma: DmaAddr
      TargetYStride: int
      TargetUvOffset: int
      TargetSizeBytes: int<bytes>
      FeedbackDma: DmaAddr
      FenceDma: DmaAddr }

type VcnEncodeJob =
    { SessionHandle: int
      Codec: VideoCodecId
      Width: int
      Height: int
      YStride: int
      UvOffset: int
      Qp: int
      BitrateBps: int
      FpsNum: int
      FpsDen: int
      IsKeyframe: bool
      TaskId: int
      InputDma: DmaAddr
      OutputBitstreamDma: DmaAddr
      OutputMaxBytes: int<bytes>
      FeedbackDma: DmaAddr
      ContextDma: DmaAddr
      FenceDma: DmaAddr }

/// Write a VCN RDECODE_MSG_CREATE message buffer directly into off-heap MsgKva.
let vcnWriteDecodeCreateMsg
    (msgKva: KPtr)
    (sessionHandle: int)
    (codec: VideoCodecId)
    (width: int)
    (height: int)
    : int<bytes> =
    kZero msgKva 128<bytes>
    // RDECODE_IB_PARAM_MSG_HEADER (32 bytes = 8 dwords)
    wr32 msgKva 0 128                            // size
    wr32 msgKva 1 RDECODE_IB_PARAM_MSG_HEADER    // header_type
    wr32 msgKva 2 RDECODE_MSG_CREATE             // msg_type
    wr32 msgKva 3 sessionHandle                  // stream_handle
    wr32 msgKva 4 1                              // num_buffers (1: CREATE)
    // Buffer descriptor 0: RDECODE_MESSAGE_CREATE at byte offset 64
    wr32 msgKva 5 RDECODE_MESSAGE_CREATE         // index[0].message_id
    wr32 msgKva 6 64                             // index[0].offset
    wr32 msgKva 7 64                             // index[0].size
    // RDECODE_MESSAGE_CREATE body at dword 16 (byte 64)
    wr32 msgKva 16 (vcnDecodeStreamType codec)   // stream_type
    wr32 msgKva 17 0                             // session_flags
    wr32 msgKva 18 width                         // width_in_samples
    wr32 msgKva 19 height                        // height_in_samples
    128<bytes>

/// Write a VCN RDECODE_MSG_DESTROY message buffer directly into off-heap MsgKva.
let vcnWriteDecodeDestroyMsg (msgKva: KPtr) (sessionHandle: int) : int<bytes> =
    kZero msgKva 64<bytes>
    wr32 msgKva 0 64
    wr32 msgKva 1 RDECODE_IB_PARAM_MSG_HEADER
    wr32 msgKva 2 RDECODE_MSG_DESTROY
    wr32 msgKva 3 sessionHandle
    wr32 msgKva 4 0
    64<bytes>

/// Write a VCN RDECODE_MSG_DECODE message buffer + codec-specific block directly
/// into off-heap MsgKva (zero managed byte[] allocations or copies).
let vcnWriteDecodeMsg (job: VcnDecodeJob) : int<bytes> =
    let m = job.MsgKva
    let pic = job.Picture
    kZero m 256<bytes>
    // Header (dwords 0..11)
    wr32 m 0 256                                 // total message size
    wr32 m 1 RDECODE_IB_PARAM_MSG_HEADER
    wr32 m 2 RDECODE_MSG_DECODE
    wr32 m 3 job.SessionHandle
    wr32 m 4 2                                   // num_buffers: DECODE + codec-specific
    // Index 0: RDECODE_MESSAGE_DECODE at +64, size 96
    wr32 m 5 RDECODE_MESSAGE_DECODE
    wr32 m 6 64
    wr32 m 7 96
    // Index 1: codec-specific (AVC/HEVC/VP9/AV1) at +160, size 96
    wr32 m 8 (vcnDecodeMessageId job.Codec)
    wr32 m 9 160
    wr32 m 10 96

    // RDECODE_MESSAGE_DECODE body at dword 16 (+64)
    wr32 m 16 (vcnDecodeStreamType job.Codec)    // stream_type
    wr32 m 17 (if pic.IsKeyframe then 1 else 0)  // decode_flags
    wr32 m 18 pic.Width                          // width_in_samples
    wr32 m 19 pic.Height                         // height_in_samples
    wr32 m 20 (int job.BitstreamLen)             // bsd_size
    wr32 m 21 (int job.DpbSizeBytes)             // dpb_size
    wr32 m 22 (int job.TargetSizeBytes)          // dt_size
    wr32 m 23 job.TargetYStride                  // dt_pitch
    wr32 m 24 job.TargetUvOffset                 // dt_uv_offset
    wr32 m 25 0                                  // dt_luma_top_offset
    wr32 m 26 job.TargetUvOffset                 // dt_chroma_top_offset
    let tileCfg = if job.PixelFormat = P010 || pic.BitDepth > 8 then 0x00000100 else 0x00000000
    wr32 m 27 tileCfg                            // dt_surf_tile_config (linear NV12/P010)
    wr32 m 28 pic.BitDepth                       // bit_depth

    // Codec-specific message block at dword 40 (+160)
    wr32 m 40 (vcnDecodeStreamType job.Codec)
    wr32 m 41 pic.Width
    wr32 m 42 pic.Height
    wr32 m 43 pic.BitDepth
    wr32 m 44 (if pic.IsKeyframe then 1 else 0)
    wr32 m 45 pic.Qp
    wr32 m 46 pic.MaxRefFrames
    wr32 m 47 (int pic.SliceOffset)
    wr32 m 48 (int pic.SliceLength)
    wr32 m 49 (if pic.Cabac then 1 else 0)
    256<bytes>

/// Build a VCN decode IB referencing exact off-heap GART/VRAM DmaAddrs:
///   - RDECODE_IB_PARAM_MSG_BUFFER
///   - RDECODE_IB_PARAM_BITSTREAM_BUFFER (zero-copy client BufH!)
///   - RDECODE_IB_PARAM_DPB_BUFFER
///   - RDECODE_IB_PARAM_DECODE_TARGET_BUFFER (zero-copy NV12/P010 BufH!)
///   - RDECODE_IB_PARAM_FEEDBACK_BUFFER
/// Returns IB size in dwords.
let vcnBuildDecodeIb
    (ibKva: KPtr)
    (msgDma: DmaAddr)
    (bitstreamDma: DmaAddr)
    (bitstreamLen: int<bytes>)
    (dpbDma: DmaAddr)
    (targetDma: DmaAddr)
    (feedbackDma: DmaAddr)
    (includeDataBuffers: bool)
    : int =
    let mutable p = 0
    let emitParam (paramType: int) (addr: DmaAddr) (sizeBytes: int) =
        // Write GPCOM_VCPU_DATA0/DATA1 (0x7874..0x7875), then trigger GPCOM_VCPU_CMD (0x7873).
        wr32 ibKva p (vcnPacket0Header REG_UVD_GPCOM_VCPU_DATA0 2)
        wr32 ibKva (p + 1) (dmaLo32 addr)
        wr32 ibKva (p + 2) (dmaHi32 addr)
        wr32 ibKva (p + 3) (vcnPacket0Header REG_UVD_GPCOM_VCPU_CMD 1)
        wr32 ibKva (p + 4) ((paramType <<< 1) ||| ((sizeBytes &&& 0xFFFF) <<< 16))
        p <- p + 5
    emitParam RDECODE_IB_PARAM_MSG_BUFFER msgDma 256
    if includeDataBuffers then
        emitParam RDECODE_IB_PARAM_BITSTREAM_BUFFER bitstreamDma (int bitstreamLen)
        emitParam RDECODE_IB_PARAM_DPB_BUFFER dpbDma 0
        emitParam RDECODE_IB_PARAM_DECODE_TARGET_BUFFER targetDma 0
        emitParam RDECODE_IB_PARAM_FEEDBACK_BUFFER feedbackDma 64
    p

// ============================================================================
// VCN Encode IB Builder (H.264 & HEVC Zero-Copy Encode!)
// ============================================================================

/// Build a VCN encode IB directly into off-heap IbKva for OP_INITIALIZE, OP_ENCODE,
/// or OP_CLOSE_SESSION, referencing client NV12 input & output bitstream DmaAddrs
/// directly with zero pixel or bitstream copies. Returns IB size in dwords.
let vcnBuildEncodeIb (ibKva: KPtr) (opCode: int) (job: VcnEncodeJob) : int =
    let mutable p = 0
    let beginPkt (pktType: int) (bodyDwords: int) =
        let totalBytes = (bodyDwords + 2) * 4
        wr32 ibKva p totalBytes
        wr32 ibKva (p + 1) pktType
        let bodyStart = p + 2
        p <- p + bodyDwords + 2
        bodyStart

    // 1. RENCODE_IB_PARAM_SESSION_INFO (handle + context DMA)
    let s0 = beginPkt RENCODE_IB_PARAM_SESSION_INFO 4
    wr32 ibKva s0 0x00010000 // interface_version = 1.0
    wr32 ibKva (s0 + 1) job.SessionHandle
    wrDma64 ibKva (s0 + 2) job.ContextDma

    // 2. RENCODE_IB_PARAM_TASK_INFO
    let s1 = beginPkt RENCODE_IB_PARAM_TASK_INFO 3
    wr32 ibKva s1 0          // total_size_of_all_packages (patched below)
    wr32 ibKva (s1 + 1) job.TaskId
    wr32 ibKva (s1 + 2) 1    // allowed_max_num_feedbacks

    if opCode = RENCODE_IB_PARAM_OP_INITIALIZE then
        // 3a. RENCODE_IB_PARAM_SESSION_INIT
        let s2 = beginPkt RENCODE_IB_PARAM_SESSION_INIT 6
        let std = if job.Codec = Hevc then RENCODE_ENCODE_STANDARD_HEVC else RENCODE_ENCODE_STANDARD_H264
        wr32 ibKva s2 std
        wr32 ibKva (s2 + 1) job.Width
        wr32 ibKva (s2 + 2) job.Height
        wr32 ibKva (s2 + 3) 0 // pre_encode_mode
        wr32 ibKva (s2 + 4) 0 // pre_encode_chroma_enabled
        wr32 ibKva (s2 + 5) 0 // slice_output_enabled

        // 3b. RENCODE_IB_PARAM_RATE_CONTROL_SESSION_INIT
        let s3 = beginPkt RENCODE_IB_PARAM_RATE_CONTROL_SESSION_INIT 4
        wr32 ibKva s3 0 // CQP/CBR mode
        wr32 ibKva (s3 + 1) job.BitrateBps
        wr32 ibKva (s3 + 2) job.FpsNum
        wr32 ibKva (s3 + 3) job.FpsDen

        // 3c. Codec-specific spec misc
        let miscType = if job.Codec = Hevc then RENCODE_IB_PARAM_SPEC_MISC_HEVC else RENCODE_IB_PARAM_SPEC_MISC_H264
        let s4 = beginPkt miscType 2
        wr32 ibKva s4 1 // CABAC enabled
        wr32 ibKva (s4 + 1) job.Qp

        let _ = beginPkt RENCODE_IB_PARAM_OP_INITIALIZE 0
        ()
    elif opCode = RENCODE_IB_PARAM_OP_ENCODE then
        // 3a. RENCODE_IB_PARAM_ENCODE_PARAMS (zero-copy NV12 input DmaAddr!)
        let s2 = beginPkt RENCODE_IB_PARAM_ENCODE_PARAMS 9
        wr32 ibKva s2 (if job.IsKeyframe then 2 else 0) // pic_type: 2=IDR, 0=P
        wr32 ibKva (s2 + 1) job.Width
        wr32 ibKva (s2 + 2) job.Height
        wrDma64 ibKva (s2 + 3) job.InputDma             // luma DMA
        wrDma64 ibKva (s2 + 5) (dmaAdd job.InputDma (int64 job.UvOffset * 1L<bytes>)) // chroma DMA
        wr32 ibKva (s2 + 7) job.YStride
        wr32 ibKva (s2 + 8) job.Qp

        // 3b. RENCODE_IB_PARAM_VIDEO_BITSTREAM_BUFFER (zero-copy output BufH DmaAddr!)
        let s3 = beginPkt RENCODE_IB_PARAM_VIDEO_BITSTREAM_BUFFER 4
        wr32 ibKva s3 0 // linear mode
        wrDma64 ibKva (s3 + 1) job.OutputBitstreamDma
        wr32 ibKva (s3 + 3) (int job.OutputMaxBytes)

        // 3c. RENCODE_IB_PARAM_FEEDBACK_BUFFER
        let s4 = beginPkt RENCODE_IB_PARAM_FEEDBACK_BUFFER 4
        wr32 ibKva s4 0
        wrDma64 ibKva (s4 + 1) job.FeedbackDma
        wr32 ibKva (s4 + 3) 64

        let _ = beginPkt RENCODE_IB_PARAM_OP_ENCODE 0
        ()
    else
        let _ = beginPkt RENCODE_IB_PARAM_OP_CLOSE_SESSION 0
        ()

    // Patch total_size_of_all_packages in TASK_INFO
    wr32 ibKva s1 (p * 4)
    p

// ============================================================================
// VCN Decode & Encode Ring Submission (MMIO + Doorbell)
// ============================================================================

type VcnRingState =
    { Profile: VcnHardwareProfile
      Mmio: MmioBase
      Doorbell: MmioBase
      DecRingKva: KPtr
      DecRingDwords: int
      EncRingKva: KPtr
      EncRingDwords: int
      mutable DecWriteIdx: int
      mutable EncWriteIdx: int
      mutable NextDecFence: int
      mutable NextEncFence: int
      mutable DecSubmissions: int64
      mutable EncSubmissions: int64 }

let vcnRingCreate
    (prof: VcnHardwareProfile)
    (mmio: MmioBase)
    (doorbell: MmioBase)
    (decRingKva: KPtr)
    (decRingDwords: int)
    (encRingKva: KPtr)
    (encRingDwords: int)
    : VcnRingState =
    { Profile = prof
      Mmio = mmio
      Doorbell = doorbell
      DecRingKva = decRingKva
      DecRingDwords = decRingDwords
      EncRingKva = encRingKva
      EncRingDwords = encRingDwords
      DecWriteIdx = 0
      EncWriteIdx = 0
      NextDecFence = 1
      NextEncFence = 1
      DecSubmissions = 0L
      EncSubmissions = 0L }

let private decRingEmit (st: VcnRingState) (v: int) : unit =
    let mask = st.DecRingDwords - 1
    let idx = st.DecWriteIdx &&& mask
    wr32 st.DecRingKva idx v
    st.DecWriteIdx <- (st.DecWriteIdx + 1) &&& mask

let private encRingEmit (st: VcnRingState) (v: int) : unit =
    let mask = st.EncRingDwords - 1
    let idx = st.EncWriteIdx &&& mask
    wr32 st.EncRingKva idx v
    st.EncWriteIdx <- (st.EncWriteIdx + 1) &&& mask

/// Submit a VCN decode IB + VCN_DEC_CMD_FENCE + VCN_DEC_CMD_TRAP on the decode ring,
/// updating UVD_RBC_RB_WPTR and ringing the VCN decode doorbell.
let vcnSubmitDecodeIb (st: VcnRingState) (ibDma: DmaAddr) (ibDwords: int) (fenceDma: DmaAddr) : int =
    let seq = st.NextDecFence
    st.NextDecFence <- seq + 1

    // 1. IB address + size via PACKET0
    decRingEmit st (vcnPacket0Header REG_UVD_LMI_RBC_IB_64BIT_BAR_LOW 4)
    decRingEmit st (dmaLo32 ibDma)
    decRingEmit st (dmaHi32 ibDma)
    decRingEmit st ibDwords
    decRingEmit st 0 // VMID 0

    // 2. Fence seqno in UVD_CONTEXT_ID + GPCOM fence write
    decRingEmit st (vcnPacket0Header REG_UVD_CONTEXT_ID 1)
    decRingEmit st seq
    decRingEmit st (vcnPacket0Header REG_UVD_GPCOM_VCPU_DATA0 2)
    decRingEmit st (dmaLo32 fenceDma)
    decRingEmit st (dmaHi32 fenceDma)
    decRingEmit st (vcnPacket0Header REG_UVD_GPCOM_VCPU_CMD 1)
    decRingEmit st (VCN_DEC_CMD_FENCE <<< 1)

    // 3. Interrupt trap
    decRingEmit st (vcnPacket0Header REG_UVD_GPCOM_VCPU_CMD 1)
    decRingEmit st (VCN_DEC_CMD_TRAP <<< 1)

    st.DecSubmissions <- st.DecSubmissions + 1L
    if int64 st.Mmio <> 0L then
        regWr32 st.Mmio ((REG_UVD_RBC_RB_WPTR * 4) * 1<regoff>) st.DecWriteIdx
    if int64 st.Doorbell <> 0L then
        regWr32 st.Doorbell st.Profile.DecDoorbell st.DecWriteIdx
    seq

/// Submit a VCN encode IB + VCN_ENC_CMD_FENCE + VCN_ENC_CMD_TRAP on encode ring 0,
/// updating UVD_RB_WPTR and ringing the VCN encode doorbell.
let vcnSubmitEncodeIb (st: VcnRingState) (ibDma: DmaAddr) (ibDwords: int) (fenceDma: DmaAddr) : int =
    let seq = st.NextEncFence
    st.NextEncFence <- seq + 1

    // 1. VCN_ENC_CMD_IB (5 dwords: cmd, ib_lo, ib_hi, ib_size, vmid)
    encRingEmit st VCN_ENC_CMD_IB
    encRingEmit st (dmaLo32 ibDma)
    encRingEmit st (dmaHi32 ibDma)
    encRingEmit st ibDwords
    encRingEmit st 0

    // 2. VCN_ENC_CMD_FENCE (4 dwords: cmd, fence_lo, fence_hi, seqno)
    encRingEmit st VCN_ENC_CMD_FENCE
    encRingEmit st (dmaLo32 fenceDma)
    encRingEmit st (dmaHi32 fenceDma)
    encRingEmit st seq

    // 3. VCN_ENC_CMD_TRAP (1 dword)
    encRingEmit st VCN_ENC_CMD_TRAP

    st.EncSubmissions <- st.EncSubmissions + 1L
    if int64 st.Mmio <> 0L then
        regWr32 st.Mmio ((REG_UVD_RB_WPTR * 4) * 1<regoff>) st.EncWriteIdx
    if int64 st.Doorbell <> 0L then
        regWr32 st.Doorbell st.Profile.EncDoorbell st.EncWriteIdx
    seq
