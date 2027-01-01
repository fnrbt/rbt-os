// dotnet fsi -d:HOST_TEST scripts/test_video_codec_0copy.fsx
// End-to-end verification of Stream MEDIA-CODEC-0COPY:
//   1. Pure-F# off-heap bitstream parsers (H.264 Annex-B SPS/PPS/IDR/P with EPB,
//      HEVC 10-bit NAL, VP9 uncompressed header, AV1 OBU LEB128) — 0 byte[] copies.
//   2. Bare-metal Intel VDBOX decode (Gen9 Coffee Lake 0x3E98 VCS0 @ 0x12000 MFX/HCP;
//      Gen12/Xe-LPG Arrow Lake 0x7D67 VCS0 @ 0x1C0000 MFX/HCP/AVP) + 0-copy VDEnc encode.
//   3. Bare-metal AMD VCN 2.2 (Cezanne 1002:1638) & VCN 3.0 (Navi 22 1002:73DF)
//      decode + encode message/IB/ring/doorbell builders.
//   4. End-to-end 0-copy VideoCodec/1 pipeline:
//      App/Browser -> off-heap BufH -> SPSC Rbt.Pipe -> VideoCodecSvc ->
//      Intel VDBOX / AMD VCN -> DecodedFrameLease -> rbt-gpu / rbt-composit import
//      proving bitstreamCopies = 0 and pixelCopies = 0.
//   5. Security & cleaner lifetime: ambient denial, forged grants, quotas,
//      foreign-handle rejection, cleaner drop reuse, client death 0-leak teardown.
#load "../tools/hostbuild/layer/HostPrelude.fs"
#load "../os/rc_attrs.fs"
#load "../os/units.fs"
#load "../tools/hostbuild/layer/HostMem.fs"
#load "../tools/hostbuild/layer/VirtualClock.fs"
#load "../tools/hostbuild/layer/HostIrq.fs"
#load "../tools/hostbuild/layer/Raw.fs"
#load "../os/addr.fs"
#load "../os/arch/x64/hw.fs"
#load "../os/arch/x64/pci.fs"
#load "../os/time.fs"
#load "../os/hw.fs"
#load "../os/mem.fs"
#load "../lib/protocols/VideoCodecWire.fs"
#load "../drivers/graphics/intel/vdbox_decode.fs"
#load "../drivers/graphics/amd/vcn_codec.fs"
#load "../services/media/VideoCodecSvc.fs"

open System
open HostLayer
open VideoCodecWire
open IntelVdboxDecode
open AmdVcnCodec
open VideoCodecSvc

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let allocZeroed (bytes: int) : struct (PAddr * KPtr * DmaAddr * GttVa) =
    let p = HostMem.allocPhys (int64 bytes)
    let k = HostMem.physToKva p
    kZero (kptrOf k) (bytes * 1<bytes>)
    let pa = paddrOf p
    let kva = kptrOf k
    let dma = dmaOfPaddr pa
    let gtt = gttVaFromDma dma
    struct (pa, kva, dma, gtt)

let writeOffHeapBytes (kva: KPtr) (off: int) (data: byte[]) =
    for i = 0 to data.Length - 1 do
        kWr8 kva ((off + i) * 1<bytes>) (int data.[i])

// Helper to pack bits (MSB-first) + Exp-Golomb for building exact real bitstreams in tests
type TestBitPacker() =
    let bytes = ResizeArray<byte>()
    let mutable cur = 0
    let mutable bits = 0
    member _.WriteBits(v: int, n: int) =
        for i = n - 1 downto 0 do
            cur <- (cur <<< 1) ||| ((v >>> i) &&& 1)
            bits <- bits + 1
            if bits = 8 then
                bytes.Add(byte cur)
                cur <- 0
                bits <- 0
    member this.WriteUE(v: int) =
        let code = v + 1
        let mutable len = 0
        let mutable t = code
        while t > 0 do
            len <- len + 1
            t <- t >>> 1
        let zeros = len - 1
        if zeros > 0 then this.WriteBits(0, zeros)
        this.WriteBits(code, len)
    member this.WriteSE(v: int) =
        let code = if v <= 0 then -2 * v else 2 * v - 1
        this.WriteUE(code)
    member _.ToBytes() =
        if bits > 0 then
            bytes.Add(byte (cur <<< (8 - bits)))
            cur <- 0
            bits <- 0
        bytes.ToArray()

// Build real H.264 Annex-B 1920x1080 High Profile SPS + PPS (CABAC) + IDR slice (with EPB!)
let buildH264IdrAccessUnit (width: int) (height: int) (qpDelta: int) : byte[] =
    let mbW = (width + 15) / 16
    let mbH = (height + 15) / 16
    let cropR = (mbW * 16 - width) / 2
    let cropB = (mbH * 16 - height) / 2
    let sps = TestBitPacker()
    sps.WriteBits(100, 8)   // High Profile
    sps.WriteBits(0, 8)     // constraints
    sps.WriteBits(40, 8)    // level 4.0
    sps.WriteUE(0)          // sps_id
    sps.WriteUE(1)          // chroma_format_idc = 4:2:0
    sps.WriteUE(0)          // bit_depth_luma_minus8
    sps.WriteUE(0)          // bit_depth_chroma_minus8
    sps.WriteBits(0, 1)     // qpprime_y_zero_transform_bypass
    sps.WriteBits(0, 1)     // seq_scaling_matrix_present
    sps.WriteUE(0)          // log2_max_frame_num_minus4 (4 bits)
    sps.WriteUE(0)          // pic_order_cnt_type = 0
    sps.WriteUE(0)          // log2_max_pic_order_cnt_lsb_minus4
    sps.WriteUE(4)          // max_num_ref_frames = 4
    sps.WriteBits(0, 1)     // gaps_in_frame_num_allowed
    sps.WriteUE(mbW - 1)    // pic_width_in_mbs_minus1
    sps.WriteUE(mbH - 1)    // pic_height_in_map_units_minus1
    sps.WriteBits(1, 1)     // frame_mbs_only_flag = 1
    sps.WriteBits(1, 1)     // direct_8x8_inference_flag
    if cropR > 0 || cropB > 0 then
        sps.WriteBits(1, 1)
        sps.WriteUE(0); sps.WriteUE(cropR); sps.WriteUE(0); sps.WriteUE(cropB)
    else
        sps.WriteBits(0, 1)
    sps.WriteBits(0, 1)     // vui_parameters_present = 0

    let pps = TestBitPacker()
    pps.WriteUE(0)          // pps_id
    pps.WriteUE(0)          // sps_id
    pps.WriteBits(1, 1)     // entropy_coding_mode_flag = CABAC
    pps.WriteBits(0, 1)     // bottom_field_pic_order_in_frame_present
    pps.WriteUE(0)          // num_slice_groups_minus1 = 0
    pps.WriteUE(0)          // num_ref_idx_l0_default_active_minus1
    pps.WriteUE(0)          // num_ref_idx_l1_default_active_minus1
    pps.WriteBits(0, 1)     // weighted_pred_flag
    pps.WriteBits(0, 2)     // weighted_bipred_idc
    pps.WriteSE(-2)         // pic_init_qp_minus26 -> initQp = 24
    pps.WriteSE(0)          // pic_init_qs_minus26
    pps.WriteSE(0)          // chroma_qp_index_offset
    pps.WriteBits(1, 1)     // deblocking_filter_control_present_flag

    let sl = TestBitPacker()
    sl.WriteUE(0)           // first_mb_in_slice
    sl.WriteUE(7)           // slice_type = 7 (% 5 = 2 = I-slice)
    sl.WriteUE(0)           // pps_id
    sl.WriteBits(0, 4)      // frame_num
    sl.WriteUE(1)           // idr_pic_id
    sl.WriteSE(qpDelta)     // slice_qp_delta
    sl.WriteBits(0xAB, 8)   // slice payload

    let out = ResizeArray<byte>()
    let emitNal (nalHdr: byte) (rbsp: byte[]) =
        out.AddRange([| 0uy; 0uy; 0uy; 1uy; nalHdr |])
        let mutable zeros = 0
        for b in rbsp do
            if zeros = 2 && b <= 3uy then
                out.Add(3uy) // Real Annex-B emulation prevention byte!
                zeros <- 0
            out.Add(b)
            zeros <- if b = 0uy then zeros + 1 else 0
    emitNal 0x67uy (sps.ToBytes())
    emitNal 0x68uy (pps.ToBytes())
    emitNal 0x65uy (sl.ToBytes())
    out.ToArray()

// Build real HEVC Annex-B 3840x2160 10-bit SPS + IDR_W_RADL access unit
let buildHevcIdrAccessUnit (width: int) (height: int) (bitDepth: int) : byte[] =
    let sps = TestBitPacker()
    sps.WriteBits(0, 4) // vps_id
    sps.WriteBits(0, 3) // max_sub_layers_minus1 = 0
    sps.WriteBits(1, 1) // temporal_id_nesting_flag
    // 96-bit profile_tier_level(1, 0)
    for _ = 0 to 11 do sps.WriteBits(0, 8)
    sps.WriteUE(0)            // sps_id
    sps.WriteUE(1)            // chroma_format_idc = 4:2:0
    sps.WriteUE(width)        // pic_width_in_luma_samples
    sps.WriteUE(height)       // pic_height_in_luma_samples
    sps.WriteBits(0, 1)       // conformance_window_flag = 0
    sps.WriteUE(bitDepth - 8) // bit_depth_luma_minus8
    sps.WriteUE(bitDepth - 8) // bit_depth_chroma_minus8
    sps.WriteBits(0x80, 8)
    let out = ResizeArray<byte>()
    // SPS NAL type 33 -> b0 = (33 << 1) = 0x42, b1 = 0x01
    out.AddRange([| 0uy; 0uy; 0uy; 1uy; 0x42uy; 0x01uy |])
    out.AddRange(sps.ToBytes())
    // IDR_W_RADL NAL type 19 -> b0 = (19 << 1) = 0x26, b1 = 0x01
    out.AddRange([| 0uy; 0uy; 0uy; 1uy; 0x26uy; 0x01uy; 0xAFuy; 0x08uy; 0x11uy; 0x22uy |])
    out.ToArray()

// Build real VP9 uncompressed keyframe header (profile 0 8-bit or profile 2 10-bit)
let buildVp9Keyframe (width: int) (height: int) (profile: int) : byte[] =
    let bp = TestBitPacker()
    bp.WriteBits(2, 2)               // frame_marker = 0b10
    bp.WriteBits(profile &&& 1, 1)   // profile_low_bit
    bp.WriteBits((profile >>> 1) &&& 1, 1) // profile_high_bit
    if profile = 3 then bp.WriteBits(0, 1)
    bp.WriteBits(0, 1)               // show_existing_frame = 0
    bp.WriteBits(0, 1)               // frame_type = 0 (KEY_FRAME)
    bp.WriteBits(1, 1)               // show_frame = 1
    bp.WriteBits(0, 1)               // error_resilient_mode = 0
    bp.WriteBits(0x49, 8)            // sync byte 0
    bp.WriteBits(0x83, 8)            // sync byte 1
    bp.WriteBits(0x42, 8)            // sync byte 2
    if profile >= 2 then bp.WriteBits(0, 1) // ten_or_twelve_bit = 0 (10-bit)
    bp.WriteBits(2, 3)               // color_space = BT.709
    bp.WriteBits(0, 1)               // color_range
    bp.WriteBits(width - 1, 16)
    bp.WriteBits(height - 1, 16)
    bp.WriteBits(0x55, 8)
    bp.ToBytes()

// Build real AV1 OBU stream: OBU_SEQUENCE_HEADER + OBU_FRAME (keyframe)
let buildAv1Keyframe (width: int) (height: int) : byte[] =
    let seq = TestBitPacker()
    seq.WriteBits(0, 3)   // seq_profile = 0 (Main 8-bit)
    seq.WriteBits(0, 1)   // still_picture = 0
    seq.WriteBits(1, 1)   // reduced_still_picture_header = 1
    seq.WriteBits(8, 5)   // seq_level_idx[0]
    seq.WriteBits(11, 4)  // frame_width_bits_minus_1 = 11 -> 12 bits
    seq.WriteBits(11, 4)  // frame_height_bits_minus_1 = 11 -> 12 bits
    seq.WriteBits(width - 1, 12)
    seq.WriteBits(height - 1, 12)
    let seqBytes = seq.ToBytes()

    let frm = TestBitPacker()
    frm.WriteBits(0, 1)   // show_existing_frame = 0
    frm.WriteBits(0, 2)   // frame_type = KEY_FRAME (0)
    frm.WriteBits(1, 1)   // show_frame = 1
    frm.WriteBits(0x3C, 8)
    let frmBytes = frm.ToBytes()

    let out = ResizeArray<byte>()
    // OBU_SEQUENCE_HEADER (type=1, has_size=1): (1 <<< 3) ||| 2 = 0x0A
    out.Add(0x0Auy)
    out.Add(byte seqBytes.Length)
    out.AddRange(seqBytes)
    // OBU_FRAME (type=6, has_size=1): (6 <<< 3) ||| 2 = 0x32
    out.Add(0x32uy)
    out.Add(byte frmBytes.Length)
    out.AddRange(frmBytes)
    out.ToArray()

// ============================================================================
// Simulated MMIO Window for capturing VCS0 RING_TAIL & VCN WPTR/Doorbell kicks
// ============================================================================
type CaptureMmioWindow() =
    let regs = System.Collections.Generic.Dictionary<int64, int>()
    let mutable writes = 0
    let mutable lastOff = -1L
    let mutable lastVal = 0
    member _.WriteCount = writes
    member _.LastOffset = lastOff
    member _.LastValue = lastVal
    member _.ReadReg(off: int64) = match regs.TryGetValue off with true, v -> v | _ -> 0
    interface IIoWindow with
        member _.Read(off, _width) = int64 (match regs.TryGetValue off with true, v -> v | _ -> 0)
        member _.Write(off, _width, v) =
            regs.[off] <- int v
            writes <- writes + 1
            lastOff <- off
            lastVal <- int v

// ============================================================================
// TEST 1: Pure-F# Zero-Copy Off-Heap Bitstream Parsers (0 byte[] copies!)
// ============================================================================
let struct (_bsP, bsKva, _bsDma, _bsGtt) = allocZeroed 65536

let h264Au = buildH264IdrAccessUnit 1920 1080 2
writeOffHeapBytes bsKva 0 h264Au
match parseH264AccessUnit bsKva 0<bytes> (h264Au.Length * 1<bytes>) 0 0 with
| Some pic ->
    check "H.264 parser extracts 1920x1080 with crop" (pic.Width = 1920 && pic.Height = 1080)
    check "H.264 parser extracts IDR + CABAC + QP=26" (pic.IsKeyframe && pic.Cabac && pic.Qp = 26)
    check "H.264 parser extracts maxRefFrames=4 & slice bounds" (pic.MaxRefFrames = 4 && int pic.SliceOffset > 0 && int pic.SliceLength >= 4)
| None -> check "H.264 parser succeeded" false

let hevcAu = buildHevcIdrAccessUnit 3840 2160 10
writeOffHeapBytes bsKva 4096 hevcAu
match parseHevcAccessUnit bsKva 4096<bytes> (hevcAu.Length * 1<bytes>) 0 0 with
| Some pic ->
    check "HEVC parser extracts 3840x2160 10-bit IDR" (pic.Width = 3840 && pic.Height = 2160 && pic.BitDepth = 10 && pic.IsKeyframe)
| None -> check "HEVC parser succeeded" false

let vp9Au = buildVp9Keyframe 1280 720 2
writeOffHeapBytes bsKva 8192 vp9Au
match parseVp9FrameHeader bsKva 8192<bytes> (vp9Au.Length * 1<bytes>) 0 0 with
| Some pic ->
    check "VP9 parser extracts 1280x720 10-bit keyframe" (pic.Width = 1280 && pic.Height = 720 && pic.BitDepth = 10 && pic.IsKeyframe)
| None -> check "VP9 parser succeeded" false

// Corrupt VP9 sync code must be rejected
kWr8 bsKva 8194<bytes> 0x00
check "VP9 parser rejects bad sync code" (Option.isNone (parseVp9FrameHeader bsKva 8192<bytes> (vp9Au.Length * 1<bytes>) 0 0))
writeOffHeapBytes bsKva 8192 vp9Au // restore

let av1Au = buildAv1Keyframe 2560 1440
writeOffHeapBytes bsKva 12288 av1Au
match parseAv1ObuStream bsKva 12288<bytes> (av1Au.Length * 1<bytes>) 0 0 with
| Some pic ->
    check "AV1 OBU parser extracts 2560x1440 keyframe" (pic.Width = 2560 && pic.Height = 1440 && pic.IsKeyframe)
| None -> check "AV1 OBU parser succeeded" false

// AV1 forbidden bit (0x80) must be rejected
kWr8 bsKva 12288<bytes> 0x8A
check "AV1 OBU parser rejects forbidden bit" (Option.isNone (parseAv1ObuStream bsKva 12288<bytes> (av1Au.Length * 1<bytes>) 0 0))
writeOffHeapBytes bsKva 12288 av1Au // restore

// ============================================================================
// TEST 2: Bare-Metal Intel VDBOX Decode (Gen9 CFL 0x3E98 & Gen12 ARL 0x7D67)
//         + Zero-Copy VDEnc Encode + VCS0 Ring Submission
// ============================================================================
let gen9Plat = (vdboxPlatformForDevice INTEL_DID_CFL_EVANS).Value
let gen12Plat = (vdboxPlatformForDevice INTEL_DID_ARL_VST).Value
check "Gen9 CFL evans 0x3E98 VCS0 base = 0x12000 & no AV1" (gen9Plat.Vcs0Base = 0x12000<regoff> && not gen9Plat.AvpSupported && gen9Plat.MfxSupported && gen9Plat.HcpSupported)
check "Gen12 ARL vst 0x7D67 VCS0 base = 0x1C0000 & AV1 AVP" (gen12Plat.Vcs0Base = 0x1C0000<regoff> && gen12Plat.AvpSupported && gen12Plat.VdencSupported)

let struct (_, batchKva, _, batchGtt) = allocZeroed 8192
let struct (_, rowStoreKva, _, rowStoreGtt) = allocZeroed (512 * 1024)
let struct (_, outSurfKva, outSurfDma, outSurfGtt) = allocZeroed (4 * 1024 * 1024)
let struct (_, fenceKva, _, fenceGtt) = allocZeroed 4096
let struct (_, vcsRingKva, _, _) = allocZeroed 4096

let h264Pic = (parseH264AccessUnit bsKva 0<bytes> (h264Au.Length * 1<bytes>) 1920 1080).Value
let h264Job : VdboxDecodeJob =
    { Codec = H264; Picture = h264Pic; PixelFormat = Nv12
      BitstreamVa = _bsGtt; BitstreamCapacity = 65536<bytes>
      OutputSurfaceVa = outSurfGtt; OutputYStride = 1920; OutputUvRow = 1088
      RowStoreVa = rowStoreGtt; DpbRefVas = [| gttVaAddI32 outSurfGtt 4096<bytes> |]
      FenceVa = fenceGtt; FenceSeqno = 1L }

match buildDecodeBatch gen9Plat batchKva 8192<bytes> h264Job with
| CodecOk r ->
    check "Gen9 MFX H.264 batch builds cleanly" (r.PipelineOpcode = MFX_PIPE_MODE_SELECT && r.BatchDwords > 120)
    // Verify MFX_WAIT + MFX_PIPE_MODE_SELECT at head & MI_BATCH_BUFFER_END at tail
    check "Gen9 MFX H.264 batch opcodes & terminator valid" (kRd32 batchKva 0<bytes> = MFX_WAIT && (kRd32 batchKva 4<bytes> &&& 0xFFFF0000) = MFX_PIPE_MODE_SELECT && kRd32 batchKva ((r.BatchDwords - 1) * 4 * 1<bytes>) = MI_BATCH_BUFFER_END)
| CodecErr _ -> check "Gen9 MFX H.264 batch ok" false

let hevcPic = (parseHevcAccessUnit bsKva 4096<bytes> (hevcAu.Length * 1<bytes>) 3840 2160).Value
match buildDecodeBatch gen9Plat batchKva 8192<bytes> { h264Job with Codec = Hevc; Picture = hevcPic; PixelFormat = P010 } with
| CodecOk r -> check "Gen9 HCP HEVC 10-bit batch builds cleanly" (r.PipelineOpcode = HCP_PIPE_MODE_SELECT && r.BatchDwords > 150)
| CodecErr _ -> check "Gen9 HCP HEVC batch ok" false

let vp9Pic = (parseVp9FrameHeader bsKva 8192<bytes> (vp9Au.Length * 1<bytes>) 1280 720).Value
match buildDecodeBatch gen9Plat batchKva 8192<bytes> { h264Job with Codec = Vp9; Picture = vp9Pic } with
| CodecOk r -> check "Gen9 HCP VP9 batch builds cleanly" (r.PipelineOpcode = HCP_PIPE_MODE_SELECT && r.BatchDwords > 120)
| CodecErr _ -> check "Gen9 HCP VP9 batch ok" false

let av1Pic = (parseAv1ObuStream bsKva 12288<bytes> (av1Au.Length * 1<bytes>) 2560 1440).Value
check "Gen9 rejects AV1 AVP decode fail-closed" (match buildDecodeBatch gen9Plat batchKva 8192<bytes> { h264Job with Codec = Av1; Picture = av1Pic } with CodecErr HardwareUnsupported -> true | _ -> false)

match buildDecodeBatch gen12Plat batchKva 8192<bytes> { h264Job with Codec = Av1; Picture = av1Pic } with
| CodecOk r ->
    check "Gen12 ARL AV1 AVP batch builds cleanly" (r.PipelineOpcode = AVP_PIPE_MODE_SELECT && r.BatchDwords > 120)
    check "Gen12 ARL AV1 batch header + MI_BATCH_BUFFER_END" ((kRd32 batchKva 0<bytes> &&& 0xFFFF0000) = AVP_PIPE_MODE_SELECT && kRd32 batchKva ((r.BatchDwords - 1) * 4 * 1<bytes>) = MI_BATCH_BUFFER_END)
| CodecErr _ -> check "Gen12 ARL AV1 batch ok" false

// Zero-copy VDEnc AVC encode batch on Gen12 ARL
let encJob : VdboxEncodeJob =
    { Codec = H264; Width = 1920; Height = 1080; YStride = 1920; UvRow = 1088; Qp = 24; IsIdr = true
      InputSurfaceVa = outSurfGtt; ReconSurfaceVa = rowStoreGtt; RefSurfaceVa = rowStoreGtt
      OutputBitstreamVa = _bsGtt; OutputCapacity = 65536<bytes>; FenceVa = fenceGtt; FenceSeqno = 9L }
match buildAvcEncodeBatchZeroCopy gen12Plat batchKva 8192<bytes> encJob with
| CodecOk r -> check "Gen12 0-copy VDEnc batch builds cleanly" (r.PipelineOpcode = VDENC_PIPE_MODE_SELECT && r.BatchDwords > 200)
| CodecErr _ -> check "Gen12 0-copy VDEnc batch ok" false

let mapIoWindow (size: int64) (w: IIoWindow) : MmioBase =
    let p = HostMem.addWindow size w
    mmioOf (HostMem.mmioMap p size)

// VCS0 Ring submission + MMIO tail doorbell check on Gen9 (0x12030) and Gen12 (0x1C0030)
let intelMmioWin = CaptureMmioWindow()
let intelMmioBase = mapIoWindow 0x200000L intelMmioWin
let gen9Ring = vcs0RingCreate gen9Plat intelMmioBase vcsRingKva 4096<bytes>
let seq9 = vcs0SubmitBatch gen9Ring batchGtt fenceGtt
check "Gen9 VCS0 ring submits & writes RING_TAIL @ 0x12030" (seq9 = 1L && intelMmioWin.LastOffset = 0x12030L && intelMmioWin.LastValue = 40)

let gen12Ring = vcs0RingCreate gen12Plat intelMmioBase vcsRingKva 4096<bytes>
let seq12 = vcs0SubmitBatch gen12Ring batchGtt fenceGtt
check "Gen12 VCS0 ring submits & writes RING_TAIL @ 0x1C0030" (seq12 = 1L && intelMmioWin.LastOffset = 0x1C0030L && intelMmioWin.LastValue = 40)

// ============================================================================
// TEST 3: Bare-Metal AMD VCN 2.2 (Cezanne 1002:1638) & VCN 3.0 (Navi 22 1002:73DF)
// ============================================================================
let vcn22 = (vcnProfileForDevice AMD_DID_CEZANNE).Value
let vcn30 = (vcnProfileForDevice AMD_DID_NAVI22).Value
check "AMD VCN 2.2 Cezanne profile: H264/HEVC/VP9 dec, H264/HEVC enc, no AV1"
    (vcnSupportsCodec vcn22 H264 Decode && vcnSupportsCodec vcn22 Hevc Decode && vcnSupportsCodec vcn22 Vp9 Decode &&
     not (vcnSupportsCodec vcn22 Av1 Decode) && vcnSupportsCodec vcn22 H264 Encode && vcnSupportsCodec vcn22 Hevc Encode)
check "AMD VCN 3.0 Navi 22 profile: H264/HEVC/VP9/AV1 dec + H264/HEVC enc"
    (vcnSupportsCodec vcn30 Av1 Decode && vcnSupportsCodec vcn30 H264 Encode && vcnSupportsCodec vcn30 Hevc Encode)

let vcnMmioWin = CaptureMmioWindow()
let vcnDbWin = CaptureMmioWindow()
let vcnMmio = mapIoWindow 0x40000L vcnMmioWin
let vcnDb = mapIoWindow 0x10000L vcnDbWin
let struct (_, vcnDecRingKva, _, _) = allocZeroed 4096
let struct (_, vcnEncRingKva, _, _) = allocZeroed 4096
let struct (_, vcnIbKva, vcnIbDma, _) = allocZeroed 4096
let struct (_, vcnMsgKva, vcnMsgDma, _) = allocZeroed 4096
let struct (_, vcnFbKva, vcnFbDma, _) = allocZeroed 4096
let struct (_, vcnFenceKva, vcnFenceDma, _) = allocZeroed 4096

let vcn30Ring = vcnRingCreate vcn30 vcnMmio vcnDb vcnDecRingKva 256 vcnEncRingKva 256
let createBytes = vcnWriteDecodeCreateMsg vcnMsgKva 42 Av1 2560 1440
check "VCN 3.0 RDECODE_MSG_CREATE writes AV1 stream_type" (int createBytes = 128 && kRd32 vcnMsgKva 64<bytes> = RDECODE_CODEC_AV1)

let vcnDecJob : VcnDecodeJob =
    { SessionHandle = 42; Codec = Av1; Picture = av1Pic; PixelFormat = P010
      MsgKva = vcnMsgKva; MsgDma = vcnMsgDma
      BitstreamDma = _bsDma; BitstreamLen = av1Au.Length * 1<bytes>
      DpbDma = outSurfDma; DpbSizeBytes = (4 * 1024 * 1024) * 1<bytes>
      TargetDma = outSurfDma; TargetYStride = 5120; TargetUvOffset = 5120 * 1440; TargetSizeBytes = (12 * 1024 * 1024) * 1<bytes>
      FeedbackDma = vcnFbDma; FenceDma = vcnFenceDma }
let decMsgLen = vcnWriteDecodeMsg vcnDecJob
let decIbDw = vcnBuildDecodeIb vcnIbKva vcnMsgDma _bsDma (av1Au.Length * 1<bytes>) outSurfDma outSurfDma vcnFbDma true
check "VCN 3.0 decode msg + IB reference exact zero-copy bitstream & target DmaAddr"
    (int decMsgLen = 256 && decIbDw = 25 &&
     kRd32 vcnIbKva 24<bytes> = dmaLo32 _bsDma &&
     kRd32 vcnIbKva 64<bytes> = dmaLo32 outSurfDma)

let decFenceSeq = vcnSubmitDecodeIb vcn30Ring vcnIbDma decIbDw vcnFenceDma
check "VCN 3.0 decode ring submits & rings BAR2 doorbell @ 0x1400"
    (decFenceSeq = 1 && vcnDbWin.LastOffset = int64 (int VCN30_DOORBELL_DEC) && vcnMmioWin.ReadReg(int64 (REG_UVD_RBC_RB_WPTR * 4)) = vcn30Ring.DecWriteIdx)

let vcnEncJob : VcnEncodeJob =
    { SessionHandle = 77; Codec = Hevc; Width = 1920; Height = 1080; YStride = 1920; UvOffset = 1920 * 1088
      Qp = 24; BitrateBps = 6000000; FpsNum = 60; FpsDen = 1; IsKeyframe = true; TaskId = 1
      InputDma = outSurfDma; OutputBitstreamDma = _bsDma; OutputMaxBytes = 65536<bytes>
      FeedbackDma = vcnFbDma; ContextDma = vcnMsgDma; FenceDma = vcnFenceDma }
let encIbDw = vcnBuildEncodeIb vcnIbKva RENCODE_IB_PARAM_OP_ENCODE vcnEncJob
let encFenceSeq = vcnSubmitEncodeIb vcn30Ring vcnIbDma encIbDw vcnFenceDma
check "VCN 3.0 HEVC encode IB + ring submission rings doorbell @ 0x1408"
    (encIbDw >= 30 && encFenceSeq = 1 && vcnDbWin.LastOffset = int64 (int VCN30_DOORBELL_ENC0))

// ============================================================================
// TEST 4: End-to-End 0-Copy VideoCodec/1 Service (Intel VDBOX & AMD VCN)
//         Proving bitstreamCopies = 0, pixelCopies = 0, exact DMA/GttVa handoff!
// ============================================================================
let mutable lastHwBitstreamDma = dmaOfDevice 0L
let mutable lastHwOutputDma = dmaOfDevice 0L
let mutable lastHwBatchOpcode = 0
let mutable hwDestroyedSessions = 0

let makeIntelVdboxBackend (plat: VdboxPlatform) (ring: Vcs0RingState) : HardwareCodecAdapter =
    { BackendKind = plat.BackendKind
      Supports = fun c m -> vdboxSupportsCodec plat c m
      SubmitDecode = fun codec pic pixFmt bsBuf bsOff bsLen outBuf yStride uvRow refs ->
          lastHwBitstreamDma <- dmaAdd bsBuf.Dma (bytesI64 bsOff)
          lastHwOutputDma <- outBuf.Dma
          let job : VdboxDecodeJob =
              { Codec = codec; Picture = pic; PixelFormat = pixFmt
                BitstreamVa = gttVaAdd bsBuf.GpuVa (bytesI64 bsOff)
                BitstreamCapacity = bsLen
                OutputSurfaceVa = outBuf.GpuVa
                OutputYStride = yStride
                OutputUvRow = uvRow
                RowStoreVa = rowStoreGtt
                DpbRefVas = refs
                FenceVa = fenceGtt
                FenceSeqno = ring.NextFenceSeqno }
          match buildDecodeBatch plat batchKva 8192<bytes> job with
          | CodecErr e -> CodecErr e
          | CodecOk r ->
              lastHwBatchOpcode <- r.PipelineOpcode
              let seq = vcs0SubmitBatch ring batchGtt fenceGtt
              // Hardware DMA writes decoded NV12/P010 directly into outBuf.Kva (0 CPU pixel copies!)
              kWr8 outBuf.Kva 0<bytes> 0x7A
              kWr8 outBuf.Kva ((yStride * uvRow) * 1<bytes>) 0x84
              CodecOk seq
      SubmitEncode = fun codec frame inBuf outBuf ->
          lastHwBitstreamDma <- outBuf.Dma
          lastHwOutputDma <- inBuf.Dma
          let job : VdboxEncodeJob =
              { Codec = codec; Width = frame.Width; Height = frame.Height
                YStride = frame.YStride; UvRow = frame.UvOffset / max 1 frame.YStride
                Qp = 24; IsIdr = (frame.Flags &&& SUBMIT_FLAG_KEYFRAME) <> 0
                InputSurfaceVa = inBuf.GpuVa; ReconSurfaceVa = rowStoreGtt; RefSurfaceVa = rowStoreGtt
                OutputBitstreamVa = outBuf.GpuVa; OutputCapacity = outBuf.CapacityBytes
                FenceVa = fenceGtt; FenceSeqno = ring.NextFenceSeqno }
          match buildAvcEncodeBatchZeroCopy plat batchKva 8192<bytes> job with
          | CodecErr e -> CodecErr e
          | CodecOk _ ->
              vcs0SubmitBatch ring batchGtt fenceGtt |> ignore
              writeOffHeapBytes outBuf.Kva 0 [| 0uy; 0uy; 0uy; 1uy; 0x65uy; 0x88uy; 0x84uy; 0x21uy |]
              CodecOk (struct (8<bytes>, true))
      DestroySession = fun _ _ -> hwDestroyedSessions <- hwDestroyedSessions + 1 }

let makeAmdVcnBackend (prof: VcnHardwareProfile) (ring: VcnRingState) : HardwareCodecAdapter =
    { BackendKind = prof.BackendKind
      Supports = fun c m -> vcnSupportsCodec prof c m
      SubmitDecode = fun codec pic pixFmt bsBuf bsOff bsLen outBuf yStride uvRow _refs ->
          lastHwBitstreamDma <- dmaAdd bsBuf.Dma (bytesI64 bsOff)
          lastHwOutputDma <- outBuf.Dma
          let job : VcnDecodeJob =
              { SessionHandle = outBuf.OwnerSessionId; Codec = codec; Picture = pic; PixelFormat = pixFmt
                MsgKva = vcnMsgKva; MsgDma = vcnMsgDma
                BitstreamDma = dmaAdd bsBuf.Dma (bytesI64 bsOff); BitstreamLen = bsLen
                DpbDma = outBuf.Dma; DpbSizeBytes = outBuf.CapacityBytes
                TargetDma = outBuf.Dma; TargetYStride = yStride; TargetUvOffset = yStride * uvRow; TargetSizeBytes = outBuf.CapacityBytes
                FeedbackDma = vcnFbDma; FenceDma = vcnFenceDma }
          vcnWriteDecodeMsg job |> ignore
          let ibDw = vcnBuildDecodeIb vcnIbKva vcnMsgDma job.BitstreamDma bsLen outBuf.Dma outBuf.Dma vcnFbDma true
          let seq = vcnSubmitDecodeIb ring vcnIbDma ibDw vcnFenceDma
          kWr8 outBuf.Kva 0<bytes> 0x6B
          kWr8 outBuf.Kva ((yStride * uvRow) * 1<bytes>) 0x92
          CodecOk (int64 seq)
      SubmitEncode = fun codec frame inBuf outBuf ->
          lastHwBitstreamDma <- outBuf.Dma
          lastHwOutputDma <- inBuf.Dma
          let job : VcnEncodeJob =
              { SessionHandle = inBuf.OwnerSessionId; Codec = codec; Width = frame.Width; Height = frame.Height
                YStride = frame.YStride; UvOffset = frame.UvOffset; Qp = 24; BitrateBps = 4000000
                FpsNum = 60; FpsDen = 1; IsKeyframe = (frame.Flags &&& SUBMIT_FLAG_KEYFRAME) <> 0; TaskId = 1
                InputDma = inBuf.Dma; OutputBitstreamDma = outBuf.Dma; OutputMaxBytes = outBuf.CapacityBytes
                FeedbackDma = vcnFbDma; ContextDma = vcnMsgDma; FenceDma = vcnFenceDma }
          let ibDw = vcnBuildEncodeIb vcnIbKva RENCODE_IB_PARAM_OP_ENCODE job
          vcnSubmitEncodeIb ring vcnIbDma ibDw vcnFenceDma |> ignore
          writeOffHeapBytes outBuf.Kva 0 [| 0uy; 0uy; 0uy; 1uy; 0x26uy; 0x01uy; 0xAAuy; 0xBBuy |]
          CodecOk (struct (8<bytes>, true))
      DestroySession = fun _ _ -> hwDestroyedSessions <- hwDestroyedSessions + 1 }

// Run end-to-end 0-copy decode across Intel Gen12 ARL (H264/HEVC/VP9/AV1) & AMD VCN 3.0
let struct (intelBroker, intelAuth) = createBroker 0x11223344L (makeIntelVdboxBackend gen12Plat gen12Ring)

// Ambient request MUST fail closed!
check "Ambient VideoCodec/1 request denied" (match requestAmbientCodec intelBroker 100 with CodecErr DeniedAmbient -> true | _ -> false)

let grantA =
    match mintCodecGrant intelBroker intelAuth 100 CODEC_MASK_ALL MODE_MASK_BOTH 3840 2160 4 262144 true with
    | CodecOk g -> g
    | CodecErr _ -> failwith "mint grantA failed"

// Forged grant MUST be rejected!
let forgedGrant = { grantA with AuthorityTag = grantA.AuthorityTag ^^^ 1L }
let struct (_, pipeAKva, _, _) = allocZeroed (int (vcodecPipeBytes 16))
check "Forged VideoCodecGrant rejected" (match clientOpen intelBroker forgedGrant H264 Decode Nv12 1920 1080 60 1 0 3 pipeAKva 16 with CodecErr DeniedAmbient -> true | _ -> false)

// Quota checks on open
check "Resolution > grant.MaxWidth rejected" (match clientOpen intelBroker grantA H264 Decode Nv12 7680 4320 60 1 0 2 pipeAKva 16 with CodecErr ResolutionExceeded -> true | _ -> false)
check "DPB surfaces > grant.MaxDpbSurfaces rejected" (match clientOpen intelBroker grantA H264 Decode Nv12 1920 1080 60 1 0 8 pipeAKva 16 with CodecErr SurfaceQuotaExceeded -> true | _ -> false)

// Open 4-codec decode sessions & test 0-copy end-to-end for H.264, HEVC, VP9, AV1 on Intel Gen12 ARL!
for (label, codec, pixFmt, w, h, auBytes, expectOp) in
    [ ("H264-1080p", H264, Nv12, 1920, 1080, h264Au, MFX_PIPE_MODE_SELECT)
      ("HEVC-4K-P010", Hevc, P010, 3840, 2160, hevcAu, HCP_PIPE_MODE_SELECT)
      ("VP9-720p-P010", Vp9, P010, 1280, 720, vp9Au, HCP_PIPE_MODE_SELECT)
      ("AV1-1440p", Av1, Nv12, 2560, 1440, av1Au, AVP_PIPE_MODE_SELECT) ] do
    let struct (_, pKva, _, _) = allocZeroed (int (vcodecPipeBytes 8))
    let cli =
        match clientOpen intelBroker grantA codec Decode pixFmt w h 60 1 0 2 pKva 8 with
        | CodecOk c -> c
        | CodecErr e -> failwithf "open %s failed: %A" label e
    let struct (cBsPa, cBsKva, cBsDma, cBsGtt) = allocZeroed 65536
    writeOffHeapBytes cBsKva 64 auBytes // non-zero offset inside BufH to prove offset-exact DMA!
    let bsHandle = bufH (1000 + cli.SessionId * 10)
    let _ = (registerOffHeapBuffer intelBroker cli.SessionId bsHandle cBsKva cBsPa cBsDma cBsGtt 65536<bytes>)
    let struct (_, _, _, surfBytes) = surfaceLayout pixFmt w h
    let struct (sPa0, sKva0, sDma0, sGtt0) = allocZeroed surfBytes
    let sRef0 =
        match registerOffHeapBuffer intelBroker cli.SessionId (bufH (2000 + cli.SessionId * 10)) sKva0 sPa0 sDma0 sGtt0 (surfBytes * 1<bytes>) with
        | CodecOk r -> r | CodecErr e -> failwithf "reg surf %A" e
    check $"Intel ARL {label} attach DPB slot 0" (match attachDpbSurface intelBroker cli.SessionId sRef0 with CodecOk 0 -> true | _ -> false)

    match clientSubmitBitstreamZeroCopy cli bsHandle 64<bytes> (auBytes.Length * 1<bytes>) 16666666L<ns> SUBMIT_FLAG_KEYFRAME with
    | CodecOk lease ->
        check $"Intel ARL {label} 0-copy DMA exact bitstream addr" (lastHwBitstreamDma = dmaAdd cBsDma 64L<bytes>)
        check $"Intel ARL {label} 0-copy DMA exact output surface addr" (lastHwOutputDma = sDma0 && lease.FrameDma = sDma0)
        check $"Intel ARL {label} expected VDBOX pipeline opcode" (lastHwBatchOpcode = expectOp)
        check $"Intel ARL {label} hardware wrote NV12/P010 directly" (kRd8 lease.FrameKva 0<bytes> = 0x7A)
        match clientImportForCompositor cli lease with
        | CodecOk gpuImp ->
            check $"Intel ARL {label} GPU import zero-copy FourCC & ReadOnly"
                (gpuImp.Fourcc = pixelFormatFourcc pixFmt && gpuImp.SurfaceDma = sDma0 && gpuImp.ReadOnly)
        | CodecErr _ -> check $"Intel ARL {label} GPU import ok" false
        check $"Intel ARL {label} cleaner drop releases slot" (onHeapCleanerDropLease intelBroker lease)
    | CodecErr e -> check $"Intel ARL {label} decode ok ({e})" false

// Verify AMD VCN 3.0 Navi 22 through the exact same VideoCodec/1 service (decode AV1 + encode HEVC!)
let struct (amdBroker, amdAuth) = createBroker 0x55667788L (makeAmdVcnBackend vcn30 vcn30Ring)
let amdGrant =
    match mintCodecGrant amdBroker amdAuth 200 CODEC_MASK_ALL MODE_MASK_BOTH 3840 2160 3 262144 true with
    | CodecOk g -> g | CodecErr _ -> failwith "amdGrant failed"
let struct (_, amdPipeKva, _, _) = allocZeroed (int (vcodecPipeBytes 8))
let amdDecCli =
    match clientOpen amdBroker amdGrant Av1 Decode P010 2560 1440 60 1 0 2 amdPipeKva 8 with
    | CodecOk c -> c | CodecErr e -> failwithf "amd dec open failed %A" e
let struct (aBsPa, aBsKva, aBsDma, aBsGtt) = allocZeroed 65536
writeOffHeapBytes aBsKva 0 av1Au
let aBsH = bufH 3001
let _ = registerOffHeapBuffer amdBroker amdDecCli.SessionId aBsH aBsKva aBsPa aBsDma aBsGtt 65536<bytes>
let struct (_, _, _, av1SurfBytes) = surfaceLayout P010 2560 1440
let struct (aS0Pa, aS0Kva, aS0Dma, aS0Gtt) = allocZeroed av1SurfBytes
let aS0Ref = match registerOffHeapBuffer amdBroker amdDecCli.SessionId (bufH 3002) aS0Kva aS0Pa aS0Dma aS0Gtt (av1SurfBytes * 1<bytes>) with CodecOk r -> r | _ -> failwith "aS0"
attachDpbSurface amdBroker amdDecCli.SessionId aS0Ref |> ignore

match clientSubmitBitstreamZeroCopy amdDecCli aBsH 0<bytes> (av1Au.Length * 1<bytes>) 33333333L<ns> SUBMIT_FLAG_KEYFRAME with
| CodecOk lease ->
    check "AMD VCN 3.0 AV1 0-copy decode exact DMA handoff" (lastHwBitstreamDma = aBsDma && lastHwOutputDma = aS0Dma && kRd8 lease.FrameKva 0<bytes> = 0x6B)
    check "AMD VCN 3.0 GPU import OK" (match clientImportForCompositor amdDecCli lease with CodecOk d -> d.Fourcc = DRM_FOURCC_P010 && d.SurfaceDma = aS0Dma | _ -> false)
    check "AMD VCN 3.0 explicit lease release OK" (match clientReleaseLease amdDecCli lease with CodecOk () -> true | _ -> false)
| CodecErr e -> check $"AMD VCN 3.0 AV1 decode ok ({e})" false

// Zero-copy AMD VCN 3.0 HEVC encode!
let amdEncCli =
    match clientOpen amdBroker amdGrant Hevc Encode Nv12 1920 1080 60 1 6000 1 kptrNull 0 with
    | CodecOk c -> c | CodecErr e -> failwithf "amd enc open failed %A" e
let struct (eYPa, eYKva, eYDma, eYGtt) = allocZeroed (4 * 1024 * 1024)
let struct (eOPa, eOKva, eODma, eOGtt) = allocZeroed 65536
let _ = registerOffHeapBuffer amdBroker amdEncCli.SessionId (bufH 4001) eYKva eYPa eYDma eYGtt ((4 * 1024 * 1024) * 1<bytes>)
let _ = registerOffHeapBuffer amdBroker amdEncCli.SessionId (bufH 4002) eOKva eOPa eODma eOGtt 65536<bytes>
let encDesc : EncodeFrameDesc =
    { SessionId = amdEncCli.SessionId; BufHandle = bufH 4001; Width = 1920; Height = 1080
      YStride = 1920; UvOffset = 1920 * 1088; UvStride = 1920; PixelFormat = Nv12; PtsNs = 50000000L<ns>; Flags = SUBMIT_FLAG_KEYFRAME }
match clientEncodeZeroCopy amdEncCli encDesc (bufH 4002) with
| CodecOk pkt ->
    check "AMD VCN 3.0 HEVC 0-copy encode exact DMA & Annex-B output"
        (pkt.IsKeyframe && int pkt.Length = 8 && pkt.PacketDma = eODma && lastHwOutputDma = eYDma && kRd8 pkt.PacketKva 4<bytes> = 0x26)
| CodecErr e -> check $"AMD VCN 3.0 HEVC encode ok ({e})" false

// Zero-copy Intel VDEnc H.264 encode!
let intelEncCli =
    match clientOpen intelBroker grantA H264 Encode Nv12 1920 1080 60 1 8000 1 kptrNull 0 with
    | CodecOk c -> c | CodecErr e -> failwithf "intel enc open failed %A" e
let _ = registerOffHeapBuffer intelBroker intelEncCli.SessionId (bufH 4101) eYKva eYPa eYDma eYGtt ((4 * 1024 * 1024) * 1<bytes>)
let _ = registerOffHeapBuffer intelBroker intelEncCli.SessionId (bufH 4102) eOKva eOPa eODma eOGtt 65536<bytes>
match clientEncodeZeroCopy intelEncCli { encDesc with SessionId = intelEncCli.SessionId; BufHandle = bufH 4101 } (bufH 4102) with
| CodecOk pkt ->
    check "Intel VDEnc H.264 0-copy encode exact DMA & IDR output"
        (pkt.IsKeyframe && int pkt.Length = 8 && pkt.PacketDma = eODma && lastHwOutputDma = eYDma && kRd8 pkt.PacketKva 4<bytes> = 0x65)
| CodecErr e -> check $"Intel VDEnc H.264 encode ok ({e})" false

// Verify AMD VCN 2.2 Cezanne broker rejects AV1 fail-closed when no SW fallback is wired,
// AND transparently falls back to SandboxedSw Ring-3 worker when fallback is wired!
let vcn22Ring = vcnRingCreate vcn22 vcnMmio vcnDb vcnDecRingKva 256 vcnEncRingKva 256
let struct (cezBroker, cezAuth) = createBroker 0x778899AAL (makeAmdVcnBackend vcn22 vcn22Ring)
let cezGrant = match mintCodecGrant cezBroker cezAuth 250 CODEC_MASK_ALL MODE_MASK_BOTH 1920 1080 2 131072 true with CodecOk g -> g | _ -> failwith "cezGrant"
check "AMD VCN 2.2 Cezanne rejects AV1 decode HardwareUnsupported without fallback"
    (match clientOpen cezBroker cezGrant Av1 Decode Nv12 1920 1080 60 1 0 2 kptrNull 0 with CodecErr HardwareUnsupported -> true | _ -> false)

let mutable cezSwClosed = 0
let cezSwPort : Ring3MediaWorkerPort =
    { SupportedCodecsMask = CODEC_MASK_ALL; SupportedModesMask = MODE_MASK_DECODE
      MaxWidth = 8192; MaxHeight = 4320
      OpenWorkerSession = fun sid _ _ _ -> CodecOk (int64 sid)
      DecodeToOffHeapSurface = fun _ _ _ pic pixFmt _ _ bsLen outBuf yStride uvRow ->
          let ok = convertBgra32ReaderToSurface (fun _ -> 0xFFE8E8E8u) (min pic.Width 8) (min pic.Height 8) pixFmt outBuf yStride uvRow
          if ok then CodecOk { Width = pic.Width; Height = pic.Height; PixelFormat = pixFmt; LoanedInputPages = max 1 ((int bsLen + 4095) / 4096); FenceSeq = 1L }
          else CodecErr InvalidSurfaceLayout
      EncodeFromOffHeapSurface = None
      CloseWorkerSession = fun _ _ -> cezSwClosed <- cezSwClosed + 1 }
let struct (cezFbBroker, cezFbAuth) = createBrokerWithFallback 0x778899BBL (Some (makeAmdVcnBackend vcn22 vcn22Ring)) (createSandboxedSwAdapter cezSwPort)
let cezFbGrant = match mintCodecGrant cezFbBroker cezFbAuth 251 CODEC_MASK_ALL MODE_MASK_BOTH 2560 1440 2 131072 true with CodecOk g -> g | _ -> failwith "cezFbGrant"
let struct (_, cezFbPipe, _, _) = allocZeroed (int (vcodecPipeBytes 8))
let cezFbCli = match clientOpen cezFbBroker cezFbGrant Av1 Decode Nv12 2560 1440 60 1 0 2 cezFbPipe 8 with CodecOk c -> c | CodecErr e -> failwithf "cezFb open %A" e
let struct (cfBsPa, cfBsKva, cfBsDma, cfBsGtt) = allocZeroed 65536
writeOffHeapBytes cfBsKva 0 av1Au
let _ = registerOffHeapBuffer cezFbBroker cezFbCli.SessionId (bufH 4901) cfBsKva cfBsPa cfBsDma cfBsGtt 65536<bytes>
let struct (_, _, _, cfSurfBytes) = surfaceLayout Nv12 2560 1440
let struct (cfSPa, cfSKva, cfSDma, cfSGtt) = allocZeroed cfSurfBytes
let cfSRef = match registerOffHeapBuffer cezFbBroker cezFbCli.SessionId (bufH 4902) cfSKva cfSPa cfSDma cfSGtt (cfSurfBytes * 1<bytes>) with CodecOk r -> r | _ -> failwith "cfSRef"
attachDpbSurface cezFbBroker cezFbCli.SessionId cfSRef |> ignore
match clientSubmitBitstreamZeroCopy cezFbCli (bufH 4901) 0<bytes> (av1Au.Length * 1<bytes>) 16666666L<ns> SUBMIT_FLAG_KEYFRAME with
| CodecOk lease ->
    let tFb = telemetrySnapshot cezFbBroker
    check "AMD VCN 2.2 Cezanne + SandboxedSw transparently decodes AV1 (bsCopies=0)"
        (sessionBackendKind cezFbBroker cezFbCli.SessionId = Some SandboxedSw &&
         tFb.HwFramesDecoded = 0L && tFb.SwFallbackFramesDecoded = 1L &&
         tFb.SwFallbackSessions = 1L && tFb.BitstreamCopies = 0L &&
         lease.FrameDma = cfSDma && kRd8 lease.FrameKva 0<bytes> >= 200)
    check "AMD VCN 2.2 Cezanne + SandboxedSw revoke closes Ring-3 worker (0 leaks)"
        (revokeSession cezFbBroker cezFbAuth cezFbCli.SessionId &&
         cezSwClosed = 1 && activeLeasedSurfaces cezFbBroker = 0 && activeBufferCount cezFbBroker = 0)
| CodecErr e -> check $"AMD VCN 2.2 + SandboxedSw AV1 decode ok ({e})" false

// ============================================================================
// TEST 5: Security Confinement, Foreign-Handle Denial & Client Death 0-Leak
// ============================================================================
let struct (secBroker, secAuth) = createBroker 0x99AABBCCL (makeIntelVdboxBackend gen12Plat gen12Ring)
let grantPid1 = match mintCodecGrant secBroker secAuth 501 CODEC_MASK_H264 MODE_MASK_DECODE 1920 1080 2 16384 true with CodecOk g -> g | _ -> failwith "g1"
let grantPid2 = match mintCodecGrant secBroker secAuth 502 CODEC_MASK_H264 MODE_MASK_DECODE 1920 1080 2 16384 true with CodecOk g -> g | _ -> failwith "g2"

// Disallowed codec/mode on grantPid1
check "Disallowed HEVC codec rejected by grant" (match clientOpen secBroker grantPid1 Hevc Decode Nv12 1920 1080 60 1 0 2 kptrNull 0 with CodecErr CodecNotAllowed -> true | _ -> false)
check "Disallowed Encode mode rejected by grant" (match clientOpen secBroker grantPid1 H264 Encode Nv12 1920 1080 60 1 0 1 kptrNull 0 with CodecErr ModeNotAllowed -> true | _ -> false)

let struct (_, pipe1Kva, _, _) = allocZeroed (int (vcodecPipeBytes 8))
let struct (_, pipe2Kva, _, _) = allocZeroed (int (vcodecPipeBytes 8))
let cli1 = match clientOpen secBroker grantPid1 H264 Decode Nv12 1920 1080 60 1 0 2 pipe1Kva 8 with CodecOk c -> c | _ -> failwith "c1"
let cli2 = match clientOpen secBroker grantPid2 H264 Decode Nv12 1920 1080 60 1 0 2 pipe2Kva 8 with CodecOk c -> c | _ -> failwith "c2"

let struct (b1Pa, b1Kva, b1Dma, b1Gtt) = allocZeroed 32768
writeOffHeapBytes b1Kva 0 h264Au
let _ = registerOffHeapBuffer secBroker cli1.SessionId (bufH 5001) b1Kva b1Pa b1Dma b1Gtt 32768<bytes>
let struct (b2Pa, b2Kva, b2Dma, b2Gtt) = allocZeroed 32768
writeOffHeapBytes b2Kva 0 h264Au
let _ = registerOffHeapBuffer secBroker cli2.SessionId (bufH 5002) b2Kva b2Pa b2Dma b2Gtt 32768<bytes>

let struct (_, _, _, s1080Bytes) = surfaceLayout Nv12 1920 1080
let attachSurf (cli: VideoCodecClient) (hid: int) =
    let struct (sp, sk, sd, sg) = allocZeroed s1080Bytes
    let r = match registerOffHeapBuffer secBroker cli.SessionId (bufH hid) sk sp sd sg (s1080Bytes * 1<bytes>) with CodecOk x -> x | _ -> failwith "surf"
    attachDpbSurface secBroker cli.SessionId r

check "Session 1 attach DPB slot 0" (match attachSurf cli1 6001 with CodecOk 0 -> true | _ -> false)
check "Session 1 attach DPB slot 1" (match attachSurf cli1 6002 with CodecOk 1 -> true | _ -> false)
// 3rd DPB surface exceeds grantPid1.MaxDpbSurfaces = 2!
check "Session 1 3rd DPB surface rejected (SurfaceQuotaExceeded)" (match attachSurf cli1 6003 with CodecErr SurfaceQuotaExceeded -> true | _ -> false)
check "Session 2 attach DPB slot 0" (match attachSurf cli2 6011 with CodecOk 0 -> true | _ -> false)

// Bitstream quota overflow (> 16384 bytes)
check "Bitstream > MaxBitstreamBytes rejected"
    (match clientSubmitBitstreamZeroCopy cli1 (bufH 5001) 0<bytes> 20000<bytes> 0L<ns> 0 with CodecErr BitstreamQuotaExceeded -> true | _ -> false)

// Foreign handle attack: cli2 tries to submit cli1's BufH 5001!
check "Foreign bitstream BufH rejected fail-closed"
    (match clientSubmitBitstreamZeroCopy cli2 (bufH 5001) 0<bytes> (h264Au.Length * 1<bytes>) 0L<ns> 0 with CodecErr ForeignHandleRejected -> true | _ -> false)

// Session 1 decodes 2 frames holding BOTH DPB slots; 3rd decode fails with PoolExhausted until released!
let lease1A = match clientSubmitBitstreamZeroCopy cli1 (bufH 5001) 0<bytes> (h264Au.Length * 1<bytes>) 1000L<ns> 1 with CodecOk l -> l | _ -> failwith "l1a"
let lease1B = match clientSubmitBitstreamZeroCopy cli1 (bufH 5001) 0<bytes> (h264Au.Length * 1<bytes>) 2000L<ns> 1 with CodecOk l -> l | _ -> failwith "l1b"
check "PoolExhausted when all DPB slots leased"
    (match clientSubmitBitstreamZeroCopy cli1 (bufH 5001) 0<bytes> (h264Au.Length * 1<bytes>) 3000L<ns> 1 with CodecErr PoolExhausted -> true | _ -> false)

// Forged GPU surface token rejected!
check "Forged GpuSurfaceToken rejected"
    (match clientImportForCompositor cli1 { lease1A with GpuSurfaceToken = lease1A.GpuSurfaceToken ^^^ 0xFFL } with CodecErr ForeignHandleRejected -> true | _ -> false)

// Cross-session lease release rejected!
check "Cross-session releaseDecodedLease rejected"
    (match releaseDecodedLease secBroker cli2.SessionId lease1A.LeaseId lease1A.Generation with CodecErr ForeignHandleRejected -> true | _ -> false)

// Client 1 dies with 2 active leased DPB surfaces -> automatic 0-leak teardown!
let hwBeforeDeath = hwDestroyedSessions
let reclaimed1 = onClientDeath secBroker 501
check "Client 1 death reclaims all leased surfaces + buffers & calls HW destroy"
    (reclaimed1 >= 5 && hwDestroyedSessions = hwBeforeDeath + 1 && activeLeasedSurfaces secBroker = 0)
check "Dead client 1 subsequent decode rejected SessionRevoked"
    (match clientSubmitBitstreamZeroCopy cli1 (bufH 5001) 0<bytes> (h264Au.Length * 1<bytes>) 4000L<ns> 0 with CodecErr SessionRevoked -> true | _ -> false)
check "Dead client 1 lease GPU import rejected SessionRevoked"
    (match clientImportForCompositor cli1 lease1A with CodecErr SessionRevoked -> true | _ -> false)

// Independent Client 2 continues unaffected after Client 1's death!
match clientSubmitBitstreamZeroCopy cli2 (bufH 5002) 0<bytes> (h264Au.Length * 1<bytes>) 5000L<ns> 1 with
| CodecOk lease2 ->
    check "Client 2 continues unaffected after Client 1 death" (lease2.Width = 1920 && lease2.Height = 1080)
    // Now authority revokes Client 2 -> total active leases & buffers drop to 0 (0 leaks!)
    check "Authority revokes Client 2 cleanly" (revokeSession secBroker secAuth cli2.SessionId)
    check "ZERO leaked DPB surfaces & ZERO leaked off-heap buffers after teardown"
        (activeLeasedSurfaces secBroker = 0 && activeBufferCount secBroker = 0)
| CodecErr e -> check $"Client 2 decode ok ({e})" false

// ============================================================================
// FINAL 0-COPY TELEMETRY PROOF ACROSS ALL BROKERS
// ============================================================================
let tIntel = telemetrySnapshot intelBroker
let tAmd = telemetrySnapshot amdBroker
let tSec = telemetrySnapshot secBroker
check "PROOF: 0 bitstream copies across Intel + AMD + Security brokers"
    (tIntel.BitstreamCopies = 0L && tAmd.BitstreamCopies = 0L && tSec.BitstreamCopies = 0L)
check "PROOF: 0 pixel copies across Intel + AMD + Security brokers"
    (tIntel.PixelCopies = 0L && tAmd.PixelCopies = 0L && tSec.PixelCopies = 0L)
check "PROOF: Frames decoded & encoded > 0 with GPU imports verified"
    (tIntel.FramesDecoded = 4L && tIntel.FramesEncoded = 1L && tIntel.GpuSurfaceImports = 4L &&
     tAmd.FramesDecoded = 1L && tAmd.FramesEncoded = 1L && tAmd.GpuSurfaceImports = 1L &&
     tSec.RejectedForeignHandles >= 3L && tSec.RejectedQuotaOverflows >= 4L && tSec.RejectedRevokedOps >= 2L)

printfn "=== VIDEO-CODEC-0COPY FSI TEST SUMMARY: %d passed, %d failed ===" passed failed
printfn "  Telemetry Intel: decoded=%d encoded=%d gpuImports=%d bsCopies=%d pxCopies=%d"
    tIntel.FramesDecoded tIntel.FramesEncoded tIntel.GpuSurfaceImports tIntel.BitstreamCopies tIntel.PixelCopies
printfn "  Telemetry AMD:   decoded=%d encoded=%d gpuImports=%d bsCopies=%d pxCopies=%d"
    tAmd.FramesDecoded tAmd.FramesEncoded tAmd.GpuSurfaceImports tAmd.BitstreamCopies tAmd.PixelCopies
printfn "  Telemetry Sec:   foreignRej=%d quotaRej=%d revokedRej=%d activeSurfaces=%d activeBufs=%d"
    tSec.RejectedForeignHandles tSec.RejectedQuotaOverflows tSec.RejectedRevokedOps (activeLeasedSurfaces secBroker) (activeBufferCount secBroker)
if failed > 0 then exit 1
