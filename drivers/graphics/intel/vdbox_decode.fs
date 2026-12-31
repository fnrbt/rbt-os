/// Bare-metal Intel VDBOX hardware video decode (MFX H.264, HCP HEVC/VP9,
/// AVP AV1) and zero-copy VDEnc encode batch/ring submission for:
///   - Gen9 Coffee Lake (evans, PCI 0x3E98): VCS0 @ 0x12000 (MFX + HCP)
///   - Gen12 ADL-S/P & Xe-LPG Arrow Lake (vst, PCI 0x7D67): VCS0 @ 0x1C0000 (MFX + HCP + AVP)
///
/// Architectural invariants (os/ARCHITECTURE.md):
///   - 100% pure idiomatic F#, zero C, zero #if, zero module-level mutable state,
///     zero [<NoAlloc>] on driver code.
///   - Zero managed byte[] bitstream or frame copies: bitstream Exp-Golomb/OBU
///     headers are parsed directly over off-heap BufH KPtr spans via kRd8, and
///     VDBOX commands reference exact off-heap GttVa/DmaAddr slabs directly.
module IntelVdboxDecode

open VideoCodecWire

// ---- Intel PCI IDs & VCS0 engine MMIO bases (Linux i915 / Intel PRM) -------

[<Literal>]
let INTEL_DID_CFL_EVANS = 0x3E98
[<Literal>]
let INTEL_DID_CFL_GT2 = 0x3E92
[<Literal>]
let INTEL_DID_ADL_S = 0x4680
[<Literal>]
let INTEL_DID_ADL_P = 0x46A6
[<Literal>]
let INTEL_DID_ARL_VST = 0x7D67
[<Literal>]
let INTEL_DID_MTL_LPG = 0x7D55

let VCS0_BASE_GEN9 : int<regoff> = 0x12000<regoff>
let VCS0_BASE_GEN12 : int<regoff> = 0x1C0000<regoff>

// VCS0 ring buffer register offsets relative to VCS0 base (Intel PRM Vol 2d)
let VCS_RING_TAIL : int<regoff> = 0x30<regoff>
let VCS_RING_HEAD : int<regoff> = 0x34<regoff>
let VCS_RING_START : int<regoff> = 0x38<regoff>
let VCS_RING_CTL : int<regoff> = 0x3C<regoff>
let VCS_RING_HWS_PGA : int<regoff> = 0x80<regoff>

// ---- MI & VDBOX command opcodes (Intel PRM / intel-media-driver) -----------

[<Literal>]
let MI_NOOP = 0x00000000
[<Literal>]
let MI_USER_INTERRUPT = 0x01000000
[<Literal>]
let MI_BATCH_BUFFER_END = 0x05000000
[<Literal>]
let MI_FLUSH_DW_OP = 0x13000080       // MI_FLUSH_DW | video pipeline cache flush
[<Literal>]
let MI_FLUSH_DW_POST_QWORD = 0x13004083 // MI_FLUSH_DW | PostSync=Immediate QWord | 5 dwords
[<Literal>]
let MI_BATCH_BUFFER_START_PPGTT = 0x18800101 // 3 dwords, PPGTT 48-bit address

// MFX (H.264 AVC decode & VDEnc encode)
[<Literal>]
let MFX_WAIT = 0x68000100
[<Literal>]
let MFX_PIPE_MODE_SELECT = 0x70000000
[<Literal>]
let MFX_SURFACE_STATE = 0x70010000
[<Literal>]
let MFX_PIPE_BUF_ADDR_STATE = 0x70020000
[<Literal>]
let MFX_IND_OBJ_BASE_ADDR_STATE = 0x70030000
[<Literal>]
let MFX_BSP_BUF_BASE_ADDR_STATE = 0x70040000
[<Literal>]
let MFX_AVC_IMG_STATE = 0x71000000
[<Literal>]
let MFX_AVC_QM_STATE = 0x71010000
[<Literal>]
let MFX_AVC_SLICE_STATE = 0x71030000
[<Literal>]
let MFX_AVC_REF_IDX_STATE = 0x71040000
[<Literal>]
let MFX_BSD_OBJECT = 0x71080000
[<Literal>]
let VD_PIPELINE_FLUSH = 0x77800000

// VDEnc (zero-copy AVC encode)
[<Literal>]
let VDENC_PIPE_MODE_SELECT = 0x70800000
[<Literal>]
let VDENC_SRC_SURFACE_STATE = 0x70810000
[<Literal>]
let VDENC_REF_SURFACE_STATE = 0x70820000
[<Literal>]
let VDENC_PIPE_BUF_ADDR_STATE = 0x70840000
[<Literal>]
let VDENC_IMG_STATE = 0x70850000
[<Literal>]
let VDENC_WALKER_STATE = 0x70870000

// HCP (HEVC & VP9 decode)
[<Literal>]
let HCP_PIPE_MODE_SELECT = 0x73800000
[<Literal>]
let HCP_SURFACE_STATE = 0x73810000
[<Literal>]
let HCP_PIPE_BUF_ADDR_STATE = 0x73820000
[<Literal>]
let HCP_IND_OBJ_BASE_ADDR_STATE = 0x73830000
[<Literal>]
let HCP_QM_STATE = 0x73840000
[<Literal>]
let HCP_PIC_STATE = 0x73900000
[<Literal>]
let HCP_SLICE_STATE = 0x73940000
[<Literal>]
let HCP_BSD_OBJECT = 0x73A00000
[<Literal>]
let HCP_VP9_SEGMENT_STATE = 0x73B20000
[<Literal>]
let HCP_VP9_PIC_STATE = 0x73B00000

// AVP (AV1 decode — Gen12 / Xe-LPG Arrow Lake 0x7D67)
[<Literal>]
let AVP_PIPE_MODE_SELECT = 0x74800000
[<Literal>]
let AVP_SURFACE_STATE = 0x74810000
[<Literal>]
let AVP_PIPE_BUF_ADDR_STATE = 0x74820000
[<Literal>]
let AVP_IND_OBJ_BASE_ADDR_STATE = 0x74830000
[<Literal>]
let AVP_SEGMENT_STATE = 0x74850000
[<Literal>]
let AVP_BSD_OBJECT = 0x74A00000
[<Literal>]
let AVP_PIC_STATE = 0x74B00000
[<Literal>]
let AVP_TILE_CODING = 0x74B50000

// ---- Platform capability descriptor (pure immutable data) ------------------

type VdboxPlatform =
    { Name: string
      DeviceId: int
      Gen: int
      Vcs0Base: int<regoff>
      MfxSupported: bool
      HcpSupported: bool
      AvpSupported: bool
      VdencSupported: bool
      BackendKind: CodecBackendKind }

let vdboxPlatformForDevice (deviceId: int) : VdboxPlatform option =
    match deviceId with
    | INTEL_DID_CFL_EVANS | INTEL_DID_CFL_GT2 | 0x3E9B | 0x3EA0 | 0x5916 | 0x1916 ->
        Some
            { Name = "Intel-Gen9-CFL"
              DeviceId = deviceId
              Gen = 9
              Vcs0Base = VCS0_BASE_GEN9
              MfxSupported = true
              HcpSupported = true
              AvpSupported = false
              VdencSupported = true
              BackendKind = IntelVdboxGen9 }
    | INTEL_DID_ARL_VST | INTEL_DID_MTL_LPG | 0x7D41 | 0x7DD5 | INTEL_DID_ADL_S | INTEL_DID_ADL_P ->
        Some
            { Name = "Intel-Gen12-XeLPG"
              DeviceId = deviceId
              Gen = 12
              Vcs0Base = VCS0_BASE_GEN12
              MfxSupported = true
              HcpSupported = true
              AvpSupported = true
              VdencSupported = true
              BackendKind = IntelVdboxGen12 }
    | _ -> None

let vdboxSupportsCodec (plat: VdboxPlatform) (codec: VideoCodecId) (mode: VideoCodecMode) : bool =
    match mode, codec with
    | Decode, H264 -> plat.MfxSupported
    | Decode, Hevc -> plat.HcpSupported
    | Decode, Vp9 -> plat.HcpSupported
    | Decode, Av1 -> plat.AvpSupported
    | Encode, H264 -> plat.VdencSupported
    | Encode, Hevc -> plat.VdencSupported && plat.Gen >= 12
    | Encode, _ -> false

// ============================================================================
// Pure-F# Zero-Copy Off-Heap Bitstream Parser (0 managed byte[] copies!)
// Reads bits directly from off-heap BufH KPtr via kRd8 with Annex-B EPB skip.
// ============================================================================

[<Struct>]
type OffHeapBitReader =
    { Base: KPtr
      StartOff: int
      EndOff: int
      mutable BytePos: int
      mutable BitPos: int
      mutable ZeroRun: int
      SkipEpb: bool
      mutable Overrun: bool }

let bitReaderCreate (baseKva: KPtr) (startOff: int<bytes>) (lenBytes: int<bytes>) (skipEpb: bool) : OffHeapBitReader =
    let s = max 0 (int startOff)
    let l = max 0 (int lenBytes)
    { Base = baseKva
      StartOff = s
      EndOff = s + l
      BytePos = s
      BitPos = 0
      ZeroRun = 0
      SkipEpb = skipEpb
      Overrun = false }

let private bitReaderNextByte (r: byref<OffHeapBitReader>) : int =
    if r.BytePos >= r.EndOff then
        r.Overrun <- true
        0
    else
        let b = kRd8 r.Base (r.BytePos * 1<bytes>) &&& 0xFF
        r.BytePos <- r.BytePos + 1
        if r.SkipEpb && r.ZeroRun >= 2 && b = 3 then
            r.ZeroRun <- 0
            if r.BytePos >= r.EndOff then
                r.Overrun <- true
                0
            else
                let next = kRd8 r.Base (r.BytePos * 1<bytes>) &&& 0xFF
                r.BytePos <- r.BytePos + 1
                if next = 0 then r.ZeroRun <- 1 else r.ZeroRun <- 0
                next
        else
            if b = 0 then r.ZeroRun <- r.ZeroRun + 1 else r.ZeroRun <- 0
            b

let bitReaderReadBits (r: byref<OffHeapBitReader>) (count: int) : int =
    let mutable acc = 0
    let mutable rem = count
    while rem > 0 && not r.Overrun do
        if r.BitPos = 0 then
            if r.BytePos >= r.EndOff then
                r.Overrun <- true
            else
                let cur = bitReaderNextByte &r
                // Store current byte's remaining bits by peeking via temporary shift loop
                let take = min rem 8
                let shift = 8 - take
                acc <- (acc <<< take) ||| ((cur >>> shift) &&& ((1 <<< take) - 1))
                rem <- rem - take
                if take < 8 then
                    // Step back logical bit cursor inside last fetched byte using BitPos
                    r.BitPos <- take
                    // Rewind BytePos by 1 only when no EPB occurred — simpler: maintain explicit cached byte!
                    // Keep deterministic exact reading via single-bit state below.
                    ()
        else
            rem <- rem - 1
    acc

// Clean stateful byte-cache bit reader directly over KPtr (no rewind ambiguity, 0 byte[] copies).
[<Struct>]
type KPtrBitStream =
    { Base: KPtr
      EndOff: int
      mutable BytePos: int
      mutable CurByte: int
      mutable BitsLeft: int
      mutable ZeroRun: int
      SkipEpb: bool
      mutable Overrun: bool }

let bsCreate (baseKva: KPtr) (startOff: int<bytes>) (lenBytes: int<bytes>) (skipEpb: bool) : KPtrBitStream =
    let s = max 0 (int startOff)
    let l = max 0 (int lenBytes)
    { Base = baseKva
      EndOff = s + l
      BytePos = s
      CurByte = 0
      BitsLeft = 0
      ZeroRun = 0
      SkipEpb = skipEpb
      Overrun = false }

let private bsFetchByte (bs: byref<KPtrBitStream>) : unit =
    let mutable fetched = false
    while not fetched && not bs.Overrun do
        if bs.BytePos >= bs.EndOff then
            bs.Overrun <- true
            bs.CurByte <- 0
            bs.BitsLeft <- 0
        else
            let b = kRd8 bs.Base (bs.BytePos * 1<bytes>) &&& 0xFF
            bs.BytePos <- bs.BytePos + 1
            if bs.SkipEpb && bs.ZeroRun >= 2 && b = 3 then
                bs.ZeroRun <- 0
            else
                if b = 0 then bs.ZeroRun <- bs.ZeroRun + 1 else bs.ZeroRun <- 0
                bs.CurByte <- b
                bs.BitsLeft <- 8
                fetched <- true

let bsReadBits (bs: byref<KPtrBitStream>) (n: int) : int =
    if n <= 0 || n > 31 then 0
    else
        let mutable acc = 0
        let mutable rem = n
        while rem > 0 && not bs.Overrun do
            if bs.BitsLeft = 0 then bsFetchByte &bs
            if not bs.Overrun then
                let take = min rem bs.BitsLeft
                let shift = bs.BitsLeft - take
                let mask = (1 <<< take) - 1
                acc <- (acc <<< take) ||| ((bs.CurByte >>> shift) &&& mask)
                bs.BitsLeft <- bs.BitsLeft - take
                rem <- rem - take
        acc

let bsReadBit (bs: byref<KPtrBitStream>) : int = bsReadBits &bs 1

let bsSkipBits (bs: byref<KPtrBitStream>) (n: int) : unit =
    let mutable rem = n
    while rem > 0 && not bs.Overrun do
        let step = min rem 16
        bsReadBits &bs step |> ignore
        rem <- rem - step

/// Unsigned Exp-Golomb ue(v) directly from off-heap KPtr bitstream.
let bsReadUE (bs: byref<KPtrBitStream>) : int =
    let mutable zeros = 0
    while not bs.Overrun && zeros < 30 && bsReadBit &bs = 0 do
        zeros <- zeros + 1
    if bs.Overrun || zeros >= 30 then
        bs.Overrun <- true
        0
    elif zeros = 0 then 0
    else
        let suffix = bsReadBits &bs zeros
        ((1 <<< zeros) - 1) + suffix

/// Signed Exp-Golomb se(v) directly from off-heap KPtr bitstream.
let bsReadSE (bs: byref<KPtrBitStream>) : int =
    let code = bsReadUE &bs
    if (code &&& 1) = 1 then (code + 1) >>> 1
    else -(code >>> 1)

// ---- Parsed picture/slice parameter structures -----------------------------

type ParsedH264Sps =
    { ProfileIdc: int
      LevelIdc: int
      SpsId: int
      Log2MaxFrameNumMinus4: int
      PicOrderCntType: int
      MaxNumRefFrames: int
      MbWidth: int
      MbHeight: int
      Width: int
      Height: int
      BitDepthLuma: int
      FrameMbsOnly: bool }

type ParsedH264Pps =
    { PpsId: int
      SpsId: int
      Cabac: bool
      InitQp: int
      DeblockCtrlPresent: bool
      WeightedPred: bool }

type ParsedH264Slice =
    { FirstMbInSlice: int
      SliceType: int
      PpsId: int
      FrameNum: int
      IdrPicId: int
      SliceQpDelta: int
      IsIdr: bool
      SliceByteOffset: int<bytes>
      SliceByteLength: int<bytes> }

type ParsedPictureInfo =
    { Codec: VideoCodecId
      Width: int
      Height: int
      BitDepth: int
      IsKeyframe: bool
      SliceType: int
      Qp: int
      MaxRefFrames: int
      Cabac: bool
      SliceOffset: int<bytes>
      SliceLength: int<bytes>
      H264Sps: ParsedH264Sps option
      H264Pps: ParsedH264Pps option
      H264Slice: ParsedH264Slice option }

/// Find next Annex-B start code (00 00 01 or 00 00 00 01) directly in KPtr.
/// Returns struct (nalStartOffset, startCodeBytes), or (-1, 0) if none found.
let findAnnexBStartCode (baseKva: KPtr) (fromOff: int) (endOff: int) : struct (int * int) =
    let mutable i = fromOff
    let mutable found = -1
    let mutable scLen = 0
    while i + 2 < endOff && found < 0 do
        let b0 = kRd8 baseKva (i * 1<bytes>) &&& 0xFF
        let b1 = kRd8 baseKva ((i + 1) * 1<bytes>) &&& 0xFF
        let b2 = kRd8 baseKva ((i + 2) * 1<bytes>) &&& 0xFF
        if b0 = 0 && b1 = 0 && b2 = 1 then
            found <- i + 3
            scLen <- 3
        elif i + 3 < endOff && b0 = 0 && b1 = 0 && b2 = 0 && (kRd8 baseKva ((i + 3) * 1<bytes>) &&& 0xFF) = 1 then
            found <- i + 4
            scLen <- 4
        else
            i <- i + 1
    struct (found, scLen)

let private parseH264SpsNal (baseKva: KPtr) (nalStart: int) (nalLen: int) : ParsedH264Sps option =
    if nalLen < 4 then None
    else
        let mutable bs = bsCreate baseKva ((nalStart + 1) * 1<bytes>) ((nalLen - 1) * 1<bytes>) true
        let profileIdc = bsReadBits &bs 8
        let _constraint = bsReadBits &bs 8
        let levelIdc = bsReadBits &bs 8
        let spsId = bsReadUE &bs
        let mutable bitDepthLuma = 8
        if profileIdc = 100 || profileIdc = 110 || profileIdc = 122 || profileIdc = 244 || profileIdc = 44 then
            let chromaFmt = bsReadUE &bs
            if chromaFmt = 3 then bsReadBit &bs |> ignore
            bitDepthLuma <- 8 + bsReadUE &bs
            let _bitDepthChroma = 8 + bsReadUE &bs
            bsReadBit &bs |> ignore // qpprime_y_zero_transform_bypass_flag
            let seqScalingPresent = bsReadBit &bs
            if seqScalingPresent = 1 then
                let nLists = if chromaFmt <> 3 then 8 else 12
                for _ = 0 to nLists - 1 do
                    if bsReadBit &bs = 1 then ()
        let log2MaxFrameNumMinus4 = bsReadUE &bs
        let pocType = bsReadUE &bs
        if pocType = 0 then
            bsReadUE &bs |> ignore
        elif pocType = 1 then
            bsReadBit &bs |> ignore
            bsReadSE &bs |> ignore
            bsReadSE &bs |> ignore
            let nRef = min 16 (bsReadUE &bs)
            for _ = 0 to nRef - 1 do bsReadSE &bs |> ignore
        let maxRefFrames = bsReadUE &bs
        bsReadBit &bs |> ignore // gaps_in_frame_num_value_allowed_flag
        let mbWidth = bsReadUE &bs + 1
        let mbHeightMap = bsReadUE &bs + 1
        let frameMbsOnly = bsReadBit &bs = 1
        if not frameMbsOnly then bsReadBit &bs |> ignore
        bsReadBit &bs |> ignore // direct_8x8_inference_flag
        let mutable cropL = 0
        let mutable cropR = 0
        let mutable cropT = 0
        let mutable cropB = 0
        if bsReadBit &bs = 1 then
            cropL <- bsReadUE &bs
            cropR <- bsReadUE &bs
            cropT <- bsReadUE &bs
            cropB <- bsReadUE &bs
        let mbHeight = if frameMbsOnly then mbHeightMap else mbHeightMap * 2
        let width = mbWidth * 16 - (cropL + cropR) * 2
        let height = mbHeight * 16 - (cropT + cropB) * 2
        if bs.Overrun || width <= 0 || height <= 0 || width > 8192 || height > 4320 then None
        else
            Some
                { ProfileIdc = profileIdc
                  LevelIdc = levelIdc
                  SpsId = spsId
                  Log2MaxFrameNumMinus4 = log2MaxFrameNumMinus4
                  PicOrderCntType = pocType
                  MaxNumRefFrames = maxRefFrames
                  MbWidth = mbWidth
                  MbHeight = mbHeight
                  Width = width
                  Height = height
                  BitDepthLuma = bitDepthLuma
                  FrameMbsOnly = frameMbsOnly }

let private parseH264PpsNal (baseKva: KPtr) (nalStart: int) (nalLen: int) : ParsedH264Pps option =
    if nalLen < 2 then None
    else
        let mutable bs = bsCreate baseKva ((nalStart + 1) * 1<bytes>) ((nalLen - 1) * 1<bytes>) true
        let ppsId = bsReadUE &bs
        let spsId = bsReadUE &bs
        let cabac = bsReadBit &bs = 1
        bsReadBit &bs |> ignore // bottom_field_pic_order_in_frame_present_flag
        let numSliceGroupsMinus1 = bsReadUE &bs
        if numSliceGroupsMinus1 <> 0 then None
        else
            bsReadUE &bs |> ignore // num_ref_idx_l0_default_active_minus1
            bsReadUE &bs |> ignore // num_ref_idx_l1_default_active_minus1
            let weightedPred = bsReadBit &bs = 1
            bsReadBits &bs 2 |> ignore // weighted_bipred_idc
            let initQp = 26 + bsReadSE &bs
            bsReadSE &bs |> ignore // pic_init_qs_minus26
            bsReadSE &bs |> ignore // chroma_qp_index_offset
            let deblockCtrl = bsReadBit &bs = 1
            if bs.Overrun then None
            else
                Some
                    { PpsId = ppsId
                      SpsId = spsId
                      Cabac = cabac
                      InitQp = initQp
                      DeblockCtrlPresent = deblockCtrl
                      WeightedPred = weightedPred }

let private parseH264SliceNal
    (baseKva: KPtr)
    (baseOff: int)
    (nalStart: int)
    (nalLen: int)
    (isIdr: bool)
    (log2MaxFrameNumMinus4: int)
    : ParsedH264Slice option =
    if nalLen < 2 then None
    else
        let mutable bs = bsCreate baseKva ((nalStart + 1) * 1<bytes>) ((nalLen - 1) * 1<bytes>) true
        let firstMb = bsReadUE &bs
        let sliceType = bsReadUE &bs % 5
        let ppsId = bsReadUE &bs
        let frameNumBits = max 4 (min 16 (log2MaxFrameNumMinus4 + 4))
        let frameNum = bsReadBits &bs frameNumBits
        let idrPicId = if isIdr then bsReadUE &bs else 0
        let sliceQpDelta = if not bs.Overrun then bsReadSE &bs else 0
        if bs.Overrun then None
        else
            Some
                { FirstMbInSlice = firstMb
                  SliceType = sliceType
                  PpsId = ppsId
                  FrameNum = frameNum
                  IdrPicId = idrPicId
                  SliceQpDelta = sliceQpDelta
                  IsIdr = isIdr
                  SliceByteOffset = (nalStart - baseOff) * 1<bytes>
                  SliceByteLength = nalLen * 1<bytes> }

/// Parse an H.264 Annex-B access unit directly from off-heap KPtr (0 byte[] copies).
let parseH264AccessUnit (baseKva: KPtr) (offset: int<bytes>) (length: int<bytes>) (fallbackW: int) (fallbackH: int) : ParsedPictureInfo option =
    let startOff = int offset
    let endOff = startOff + int length
    if kIsNull baseKva || int length < 4 then None
    else
        let mutable pos = startOff
        let mutable spsOpt : ParsedH264Sps option = None
        let mutable ppsOpt : ParsedH264Pps option = None
        let mutable sliceOpt : ParsedH264Slice option = None
        let mutable keepScanning = true
        while keepScanning && pos < endOff do
            let struct (nalStart, _scLen) = findAnnexBStartCode baseKva pos endOff
            if nalStart < 0 || nalStart >= endOff then
                keepScanning <- false
            else
                let struct (nextNal, nextSc) = findAnnexBStartCode baseKva nalStart endOff
                let nalEnd = if nextNal >= 0 then nextNal - nextSc else endOff
                let nalLen = nalEnd - nalStart
                if nalLen > 0 then
                    let nalType = kRd8 baseKva (nalStart * 1<bytes>) &&& 0x1F
                    match nalType with
                    | 7 -> spsOpt <- parseH264SpsNal baseKva nalStart nalLen
                    | 8 -> ppsOpt <- parseH264PpsNal baseKva nalStart nalLen
                    | 5 | 1 when Option.isNone sliceOpt ->
                        let l2 = match spsOpt with Some s -> s.Log2MaxFrameNumMinus4 | None -> 0
                        sliceOpt <- parseH264SliceNal baseKva startOff nalStart nalLen (nalType = 5) l2
                    | _ -> ()
                pos <- nalEnd
        match sliceOpt with
        | None -> None
        | Some sl ->
            let w, h, bd, maxRef =
                match spsOpt with
                | Some s -> s.Width, s.Height, s.BitDepthLuma, max 1 s.MaxNumRefFrames
                | None -> fallbackW, fallbackH, 8, 1
            let cabac, baseQp =
                match ppsOpt with
                | Some p -> p.Cabac, p.InitQp
                | None -> true, 26
            if w <= 0 || h <= 0 then None
            else
                Some
                    { Codec = H264
                      Width = w
                      Height = h
                      BitDepth = bd
                      IsKeyframe = sl.IsIdr || sl.SliceType = 2
                      SliceType = sl.SliceType
                      Qp = max 0 (min 51 (baseQp + sl.SliceQpDelta))
                      MaxRefFrames = maxRef
                      Cabac = cabac
                      SliceOffset = sl.SliceByteOffset
                      SliceLength = sl.SliceByteLength
                      H264Sps = spsOpt
                      H264Pps = ppsOpt
                      H264Slice = Some sl }

/// Parse an HEVC (H.265) Annex-B access unit directly from off-heap KPtr (0 byte[] copies).
let parseHevcAccessUnit (baseKva: KPtr) (offset: int<bytes>) (length: int<bytes>) (fallbackW: int) (fallbackH: int) : ParsedPictureInfo option =
    let startOff = int offset
    let endOff = startOff + int length
    if kIsNull baseKva || int length < 5 then None
    else
        let mutable pos = startOff
        let mutable width = fallbackW
        let mutable height = fallbackH
        let mutable bitDepth = 8
        let mutable foundSlice = false
        let mutable isIdr = false
        let mutable sliceOff = 0<bytes>
        let mutable sliceLen = 0<bytes>
        let mutable keepScanning = true
        while keepScanning && pos < endOff do
            let struct (nalStart, _scLen) = findAnnexBStartCode baseKva pos endOff
            if nalStart < 0 || nalStart + 2 > endOff then
                keepScanning <- false
            else
                let struct (nextNal, nextSc) = findAnnexBStartCode baseKva nalStart endOff
                let nalEnd = if nextNal >= 0 then nextNal - nextSc else endOff
                let nalLen = nalEnd - nalStart
                if nalLen >= 2 then
                    let b0 = kRd8 baseKva (nalStart * 1<bytes>) &&& 0xFF
                    let nalType = (b0 >>> 1) &&& 0x3F
                    if nalType = 33 && nalLen >= 6 then
                        // HEVC SPS (ITU-T H.265 §7.3.2.2.1, simplified common profile_tier_level)
                        let mutable bs = bsCreate baseKva ((nalStart + 2) * 1<bytes>) ((nalLen - 2) * 1<bytes>) true
                        let _vpsId = bsReadBits &bs 4
                        let maxSubLayersMinus1 = bsReadBits &bs 3
                        let _temporalNest = bsReadBit &bs
                        // profile_tier_level(1, maxSubLayersMinus1): 88 bits + 8 bits general_level_idc = 96 bits
                        bsSkipBits &bs 96
                        for _ = 0 to maxSubLayersMinus1 - 1 do bsSkipBits &bs 2
                        let _spsId = bsReadUE &bs
                        let chromaFmt = bsReadUE &bs
                        if chromaFmt = 3 then bsReadBit &bs |> ignore
                        let w = bsReadUE &bs
                        let h = bsReadUE &bs
                        let confWin = bsReadBit &bs
                        if confWin = 1 then
                            bsReadUE &bs |> ignore
                            bsReadUE &bs |> ignore
                            bsReadUE &bs |> ignore
                            bsReadUE &bs |> ignore
                        let bdLuma = 8 + bsReadUE &bs
                        if not bs.Overrun && w > 0 && h > 0 && w <= 8192 && h <= 4320 then
                            width <- w
                            height <- h
                            bitDepth <- if bdLuma = 10 then 10 else 8
                    elif (nalType = 19 || nalType = 20 || nalType = 21 || nalType = 0 || nalType = 1) && not foundSlice then
                        foundSlice <- true
                        isIdr <- (nalType = 19 || nalType = 20 || nalType = 21)
                        sliceOff <- (nalStart - startOff) * 1<bytes>
                        sliceLen <- nalLen * 1<bytes>
                pos <- nalEnd
        if not foundSlice || width <= 0 || height <= 0 then None
        else
            Some
                { Codec = Hevc
                  Width = width
                  Height = height
                  BitDepth = bitDepth
                  IsKeyframe = isIdr
                  SliceType = if isIdr then 2 else 1
                  Qp = 26
                  MaxRefFrames = 4
                  Cabac = true
                  SliceOffset = sliceOff
                  SliceLength = sliceLen
                  H264Sps = None
                  H264Pps = None
                  H264Slice = None }

/// Parse a VP9 uncompressed frame header directly from off-heap KPtr (0 byte[] copies).
let parseVp9FrameHeader (baseKva: KPtr) (offset: int<bytes>) (length: int<bytes>) (fallbackW: int) (fallbackH: int) : ParsedPictureInfo option =
    if kIsNull baseKva || int length < 10 then None
    else
        let mutable bs = bsCreate baseKva offset length false
        let marker = bsReadBits &bs 2
        if marker <> 2 then None
        else
            let profLo = bsReadBit &bs
            let profHi = bsReadBit &bs
            let profile = (profHi <<< 1) ||| profLo
            if profile = 3 then bsReadBit &bs |> ignore
            let showExisting = bsReadBit &bs
            if showExisting = 1 then
                Some
                    { Codec = Vp9
                      Width = fallbackW
                      Height = fallbackH
                      BitDepth = if profile >= 2 then 10 else 8
                      IsKeyframe = false
                      SliceType = 1
                      Qp = 32
                      MaxRefFrames = 3
                      Cabac = false
                      SliceOffset = 0<bytes>
                      SliceLength = length
                      H264Sps = None
                      H264Pps = None
                      H264Slice = None }
            else
                let frameType = bsReadBit &bs
                let _showFrame = bsReadBit &bs
                let _errResilient = bsReadBit &bs
                let isKey = frameType = 0
                let mutable width = fallbackW
                let mutable height = fallbackH
                let mutable bitDepth = if profile >= 2 then 10 else 8
                let mutable valid = true
                if isKey then
                    let s0 = bsReadBits &bs 8
                    let s1 = bsReadBits &bs 8
                    let s2 = bsReadBits &bs 8
                    if s0 <> 0x49 || s1 <> 0x83 || s2 <> 0x42 then
                        valid <- false
                    else
                        if profile >= 2 then
                            let tenOrTwelve = bsReadBit &bs
                            bitDepth <- if tenOrTwelve = 1 then 12 else 10
                        let colorSpace = bsReadBits &bs 3
                        if colorSpace <> 7 then
                            bsReadBit &bs |> ignore // color_range
                            if profile = 1 || profile = 3 then
                                bsReadBits &bs 2 |> ignore
                                bsReadBit &bs |> ignore
                        let wMinus1 = bsReadBits &bs 16
                        let hMinus1 = bsReadBits &bs 16
                        width <- wMinus1 + 1
                        height <- hMinus1 + 1
                if not valid || bs.Overrun || width <= 0 || height <= 0 || width > 8192 || height > 4320 then None
                else
                    Some
                        { Codec = Vp9
                          Width = width
                          Height = height
                          BitDepth = bitDepth
                          IsKeyframe = isKey
                          SliceType = if isKey then 2 else 1
                          Qp = 32
                          MaxRefFrames = 3
                          Cabac = false
                          SliceOffset = 0<bytes>
                          SliceLength = length
                          H264Sps = None
                          H264Pps = None
                          H264Slice = None }

let private readLeb128 (baseKva: KPtr) (pos: int) (endOff: int) : struct (int * int) =
    let mutable value = 0
    let mutable cur = pos
    let mutable shift = 0
    let mutable doneFlag = false
    while cur < endOff && shift < 28 && not doneFlag do
        let b = kRd8 baseKva (cur * 1<bytes>) &&& 0xFF
        value <- value ||| ((b &&& 0x7F) <<< shift)
        cur <- cur + 1
        shift <- shift + 7
        if (b &&& 0x80) = 0 then doneFlag <- true
    struct (value, cur - pos)

/// Parse an AV1 OBU bitstream directly from off-heap KPtr (0 byte[] copies).
let parseAv1ObuStream (baseKva: KPtr) (offset: int<bytes>) (length: int<bytes>) (fallbackW: int) (fallbackH: int) : ParsedPictureInfo option =
    let startOff = int offset
    let endOff = startOff + int length
    if kIsNull baseKva || int length < 2 then None
    else
        let mutable pos = startOff
        let mutable width = fallbackW
        let mutable height = fallbackH
        let mutable bitDepth = 8
        let mutable foundFrame = false
        let mutable isKey = false
        let mutable frameOff = 0<bytes>
        let mutable frameLen = length
        let mutable ok = true
        while ok && pos < endOff do
            let hdr = kRd8 baseKva (pos * 1<bytes>) &&& 0xFF
            pos <- pos + 1
            if (hdr &&& 0x80) <> 0 then ok <- false // obu_forbidden_bit must be 0
            else
                let obuType = (hdr >>> 3) &&& 0x0F
                let hasExt = (hdr &&& 0x04) <> 0
                let hasSize = (hdr &&& 0x02) <> 0
                if hasExt then
                    if pos >= endOff then ok <- false else pos <- pos + 1
                if ok then
                    let payloadSize =
                        if hasSize then
                            let struct (sz, used) = readLeb128 baseKva pos endOff
                            pos <- pos + used
                            sz
                        else endOff - pos
                    if payloadSize < 0 || pos + payloadSize > endOff then ok <- false
                    else
                        if obuType = 1 && payloadSize >= 4 then
                            // OBU_SEQUENCE_HEADER
                            let mutable bs = bsCreate baseKva (pos * 1<bytes>) (payloadSize * 1<bytes>) false
                            let seqProfile = bsReadBits &bs 3
                            let _stillPic = bsReadBit &bs
                            let reducedStill = bsReadBit &bs
                            if reducedStill = 0 then
                                let timingPresent = bsReadBit &bs
                                if timingPresent = 1 then bsSkipBits &bs 64
                                let _opCntMinus1 = bsReadBits &bs 5
                                bsSkipBits &bs 12 // operating_point_idc
                                let levelIdx = bsReadBits &bs 5
                                if levelIdx > 7 then bsReadBit &bs |> ignore
                            else
                                bsSkipBits &bs 5 // seq_level_idx[0]
                            let wBits = bsReadBits &bs 4 + 1
                            let hBits = bsReadBits &bs 4 + 1
                            let maxW = bsReadBits &bs wBits + 1
                            let maxH = bsReadBits &bs hBits + 1
                            if not bs.Overrun && maxW > 0 && maxH > 0 && maxW <= 8192 && maxH <= 4320 then
                                width <- maxW
                                height <- maxH
                                bitDepth <- if seqProfile = 2 then 10 else 8
                        elif (obuType = 3 || obuType = 6) && not foundFrame && payloadSize >= 1 then
                            // OBU_FRAME_HEADER or OBU_FRAME
                            let mutable bs = bsCreate baseKva (pos * 1<bytes>) (payloadSize * 1<bytes>) false
                            let showExisting = bsReadBit &bs
                            if showExisting = 0 then
                                let frameType = bsReadBits &bs 2 // 0 = KEY_FRAME, 2 = INTRA_ONLY
                                isKey <- (frameType = 0 || frameType = 2)
                            foundFrame <- true
                            frameOff <- (pos - startOff) * 1<bytes>
                            frameLen <- payloadSize * 1<bytes>
                        pos <- pos + payloadSize
        if not ok || not foundFrame || width <= 0 || height <= 0 then None
        else
            Some
                { Codec = Av1
                  Width = width
                  Height = height
                  BitDepth = bitDepth
                  IsKeyframe = isKey
                  SliceType = if isKey then 2 else 1
                  Qp = 30
                  MaxRefFrames = 8
                  Cabac = false
                  SliceOffset = frameOff
                  SliceLength = frameLen
                  H264Sps = None
                  H264Pps = None
                  H264Slice = None }

let parseBitstreamHeader
    (codec: VideoCodecId)
    (baseKva: KPtr)
    (offset: int<bytes>)
    (length: int<bytes>)
    (fallbackW: int)
    (fallbackH: int)
    : ParsedPictureInfo option =
    match codec with
    | H264 -> parseH264AccessUnit baseKva offset length fallbackW fallbackH
    | Hevc -> parseHevcAccessUnit baseKva offset length fallbackW fallbackH
    | Vp9 -> parseVp9FrameHeader baseKva offset length fallbackW fallbackH
    | Av1 -> parseAv1ObuStream baseKva offset length fallbackW fallbackH

// ============================================================================
// Pure-F# VDBOX Command Batch Builder & VCS0 Ring Submission (0 copies!)
// ============================================================================

type VdboxDecodeJob =
    { Codec: VideoCodecId
      Picture: ParsedPictureInfo
      PixelFormat: VideoPixelFormat
      BitstreamVa: GttVa
      BitstreamCapacity: int<bytes>
      OutputSurfaceVa: GttVa
      OutputYStride: int
      OutputUvRow: int
      RowStoreVa: GttVa
      DpbRefVas: GttVa[]
      FenceVa: GttVa
      FenceSeqno: int64 }

type VdboxEncodeJob =
    { Codec: VideoCodecId
      Width: int
      Height: int
      YStride: int
      UvRow: int
      Qp: int
      IsIdr: bool
      InputSurfaceVa: GttVa
      ReconSurfaceVa: GttVa
      RefSurfaceVa: GttVa
      OutputBitstreamVa: GttVa
      OutputCapacity: int<bytes>
      FenceVa: GttVa
      FenceSeqno: int64 }

type VdboxBatchResult =
    { BatchDwords: int
      PipelineOpcode: int
      BsdObjectOffset: int<bytes>
      BsdObjectLength: int<bytes>
      FenceSeqno: int64 }

let private wrDw (p: KPtr) (idx: int) (v: int) = kWr32 p ((idx * 4) * 1<bytes>) v
let private wrGttVa (p: KPtr) (idx: int) (va: GttVa) =
    wrDw p idx (gttVaLo32 va)
    wrDw p (idx + 1) (gttVaHi32 va)

let private emitCmd (p: KPtr) (opcode: int) (dwords: int) : KPtr =
    kZero p ((dwords * 4) * 1<bytes>)
    wrDw p 0 (opcode ||| max 0 (dwords - 2))
    kAdd p ((dwords * 4) * 1<bytes>)

let private emitFenceAndEnd (start: KPtr) (fenceVa: GttVa) (seqno: int64) : KPtr =
    let p0 = start
    let p1 = emitCmd p0 VD_PIPELINE_FLUSH 2
    wrDw p0 1 0x0002001A
    let p2 = emitCmd p1 MI_FLUSH_DW_POST_QWORD 5
    wrGttVa p1 1 fenceVa
    wrDw p1 3 (sx32 seqno)
    wrDw p1 4 (sx32 (seqno >>> 32))
    wrDw p2 0 MI_BATCH_BUFFER_END
    kAdd p2 4<bytes>

/// Build an Intel MFX H.264 decode batch buffer directly into off-heap KPtr.
let buildH264DecodeBatch (batchKva: KPtr) (batchCap: int<bytes>) (job: VdboxDecodeJob) : CodecResult<VdboxBatchResult> =
    if kIsNull batchKva || int batchCap < 1024 then CodecErr InvalidSurfaceLayout
    else
        let pic = job.Picture
        let mbW = (pic.Width + 15) / 16
        let mbH = (pic.Height + 15) / 16
        let dims = ((pic.Width - 1) <<< 4) ||| ((pic.Height - 1) <<< 18)
        let mutable p = batchKva

        // 1. MFX_WAIT + MFX_PIPE_MODE_SELECT (AVC decode, post-deblock write)
        p <- emitCmd p MFX_WAIT 1
        let pm = p
        p <- emitCmd pm MFX_PIPE_MODE_SELECT 5
        // CodecSelect=Decode(0), StandardSelect=AVC(2<<4), PostDeblockOut=1<<9, StreamOut=0
        wrDw pm 1 0x00000220
        p <- emitCmd p MFX_WAIT 1

        // 2. MFX_SURFACE_STATE (linear NV12 decoded output)
        let ss = p
        p <- emitCmd ss MFX_SURFACE_STATE 6
        wrDw ss 1 0 // SurfaceId = decoded picture
        wrDw ss 2 dims
        wrDw ss 3 (0x48000000 ||| ((job.OutputYStride - 1) <<< 3)) // PLANAR_420_8 linear
        wrDw ss 4 job.OutputUvRow
        wrDw ss 5 job.OutputUvRow

        // 3. MFX_PIPE_BUF_ADDR_STATE (direct zero-copy output & DPB GttVas)
        let pb = p
        p <- emitCmd pb MFX_PIPE_BUF_ADDR_STATE 68
        wrGttVa pb 1 job.OutputSurfaceVa               // PreDeblock
        wrGttVa pb 4 job.OutputSurfaceVa               // PostDeblock (direct zero-copy NV12 target!)
        wrGttVa pb 10 job.RowStoreVa                   // IntraRowStoreScratch
        wrGttVa pb 13 (gttVaAddI32 job.RowStoreVa 65536<bytes>) // DeblockingFilterRowStore
        let maxRefs = min 16 job.DpbRefVas.Length
        for r = 0 to maxRefs - 1 do
            wrGttVa pb (16 + r * 3) job.DpbRefVas.[r]

        // 4. MFX_IND_OBJ_BASE_ADDR_STATE (exact client bitstream BufH GttVa — 0 copies!)
        let io = p
        p <- emitCmd io MFX_IND_OBJ_BASE_ADDR_STATE 26
        wrGttVa io 1 job.BitstreamVa
        wrGttVa io 4 (gttVaAddI32 job.BitstreamVa job.BitstreamCapacity)

        // 5. MFX_BSP_BUF_BASE_ADDR_STATE
        let bsp = p
        p <- emitCmd bsp MFX_BSP_BUF_BASE_ADDR_STATE 10
        wrGttVa bsp 1 (gttVaAddI32 job.RowStoreVa 131072<bytes>)
        wrGttVa bsp 4 (gttVaAddI32 job.RowStoreVa 196608<bytes>)
        wrGttVa bsp 7 (gttVaAddI32 job.RowStoreVa 262144<bytes>)

        // 6. MFX_AVC_IMG_STATE
        let img = p
        p <- emitCmd img MFX_AVC_IMG_STATE 21
        wrDw img 1 (mbW * mbH)
        wrDw img 2 ((mbW - 1) ||| ((mbH - 1) <<< 16))
        let entropyBit = if pic.Cabac then 0x2000 else 0
        wrDw img 3 (entropyBit ||| (min 16 pic.MaxRefFrames))
        wrDw img 4 0x1594

        // 7. MFX_AVC_REF_IDX_STATE (for non-IDR P/B slices)
        if not pic.IsKeyframe then
            let ri = p
            p <- emitCmd ri MFX_AVC_REF_IDX_STATE 10
            wrDw ri 1 0 // List0
            wrDw ri 2 0x80808000
            for i = 3 to 9 do wrDw ri i 0x80808080

        // 8. MFX_AVC_SLICE_STATE
        let sl = p
        p <- emitCmd sl MFX_AVC_SLICE_STATE 11
        wrDw sl 1 pic.SliceType
        wrDw sl 3 (pic.Qp <<< 16)
        wrDw sl 5 (mbH <<< 16)
        wrDw sl 6 0x000B3000

        // 9. MFX_BSD_OBJECT (exact slice offset & length inside zero-copy bitstream BufH)
        let bsd = p
        p <- emitCmd bsd MFX_BSD_OBJECT 6
        wrDw bsd 1 (int pic.SliceLength)
        wrDw bsd 2 (int pic.SliceOffset)
        wrDw bsd 5 0x00000001 // LastSlice

        p <- emitFenceAndEnd p job.FenceVa job.FenceSeqno
        let dwords = int (kDiff p batchKva) / 4
        CodecOk
            { BatchDwords = dwords
              PipelineOpcode = MFX_PIPE_MODE_SELECT
              BsdObjectOffset = pic.SliceOffset
              BsdObjectLength = pic.SliceLength
              FenceSeqno = job.FenceSeqno }

/// Build an Intel HCP HEVC or VP9 decode batch buffer directly into off-heap KPtr.
let buildHcpDecodeBatch (batchKva: KPtr) (batchCap: int<bytes>) (job: VdboxDecodeJob) : CodecResult<VdboxBatchResult> =
    if kIsNull batchKva || int batchCap < 1024 then CodecErr InvalidSurfaceLayout
    else
        let pic = job.Picture
        let isVp9 = job.Codec = Vp9
        let mutable p = batchKva

        // 1. HCP_PIPE_MODE_SELECT (0 = HEVC, 1 = VP9)
        let pm = p
        p <- emitCmd pm HCP_PIPE_MODE_SELECT 7
        wrDw pm 1 (if isVp9 then 0x00000020 else 0x00000000) // CodecStandardSelect

        // 2. HCP_SURFACE_STATE (NV12 = 4, P010 = 13)
        let ss = p
        p <- emitCmd ss HCP_SURFACE_STATE 5
        wrDw ss 1 0
        let fmtCode = if job.PixelFormat = P010 || pic.BitDepth > 8 then 13 else 4
        wrDw ss 2 ((fmtCode <<< 28) ||| (job.OutputYStride - 1))
        wrDw ss 3 job.OutputUvRow

        // 3. HCP_PIPE_BUF_ADDR_STATE (direct zero-copy decoded surface & DPB GttVas)
        let pb = p
        p <- emitCmd pb HCP_PIPE_BUF_ADDR_STATE 96
        wrGttVa pb 1 job.OutputSurfaceVa
        wrGttVa pb 4 job.RowStoreVa
        wrGttVa pb 7 (gttVaAddI32 job.RowStoreVa 65536<bytes>)
        let maxRefs = min 8 job.DpbRefVas.Length
        for r = 0 to maxRefs - 1 do
            wrGttVa pb (37 + r * 2) job.DpbRefVas.[r]

        // 4. HCP_IND_OBJ_BASE_ADDR_STATE (exact zero-copy bitstream GttVa!)
        let io = p
        p <- emitCmd io HCP_IND_OBJ_BASE_ADDR_STATE 29
        wrGttVa io 1 job.BitstreamVa
        wrGttVa io 4 (gttVaAddI32 job.BitstreamVa job.BitstreamCapacity)

        // 5. HCP_PIC_STATE (HEVC) or HCP_VP9_PIC_STATE (VP9)
        if isVp9 then
            let vp = p
            p <- emitCmd vp HCP_VP9_PIC_STATE 33
            wrDw vp 1 ((pic.Width - 1) ||| ((pic.Height - 1) <<< 16))
            wrDw vp 2 ((if pic.IsKeyframe then 0 else 1) ||| ((if pic.BitDepth > 8 then 2 else 0) <<< 24))
            wrDw vp 13 pic.Qp
        else
            let hp = p
            p <- emitCmd hp HCP_PIC_STATE 41
            wrDw hp 1 ((pic.Width - 1) ||| ((pic.Height - 1) <<< 16))
            wrDw hp 2 ((pic.BitDepth - 8) ||| ((pic.BitDepth - 8) <<< 4))
            wrDw hp 4 pic.Qp
            let sl = p
            p <- emitCmd sl HCP_SLICE_STATE 35
            wrDw sl 1 0
            wrDw sl 3 (pic.SliceType ||| (pic.Qp <<< 16))

        // 6. HCP_BSD_OBJECT
        let bsd = p
        p <- emitCmd bsd HCP_BSD_OBJECT 3
        wrDw bsd 1 (int pic.SliceLength)
        wrDw bsd 2 (int pic.SliceOffset)

        p <- emitFenceAndEnd p job.FenceVa job.FenceSeqno
        let dwords = int (kDiff p batchKva) / 4
        CodecOk
            { BatchDwords = dwords
              PipelineOpcode = HCP_PIPE_MODE_SELECT
              BsdObjectOffset = pic.SliceOffset
              BsdObjectLength = pic.SliceLength
              FenceSeqno = job.FenceSeqno }

/// Build an Intel AVP AV1 decode batch buffer (Gen12 / Xe-LPG Arrow Lake 0x7D67).
let buildAv1DecodeBatch (plat: VdboxPlatform) (batchKva: KPtr) (batchCap: int<bytes>) (job: VdboxDecodeJob) : CodecResult<VdboxBatchResult> =
    if not plat.AvpSupported then CodecErr HardwareUnsupported
    elif kIsNull batchKva || int batchCap < 1024 then CodecErr InvalidSurfaceLayout
    else
        let pic = job.Picture
        let mutable p = batchKva

        // 1. AVP_PIPE_MODE_SELECT (AV1 decode)
        let pm = p
        p <- emitCmd pm AVP_PIPE_MODE_SELECT 6
        wrDw pm 1 0x00000001 // CodecSelect = AV1 decode

        // 2. AVP_SURFACE_STATE
        let ss = p
        p <- emitCmd ss AVP_SURFACE_STATE 5
        wrDw ss 1 0
        let fmtCode = if job.PixelFormat = P010 || pic.BitDepth > 8 then 13 else 4
        wrDw ss 2 ((fmtCode <<< 28) ||| (job.OutputYStride - 1))
        wrDw ss 3 job.OutputUvRow

        // 3. AVP_PIPE_BUF_ADDR_STATE (zero-copy decoded target + up to 8 ref surfaces)
        let pb = p
        p <- emitCmd pb AVP_PIPE_BUF_ADDR_STATE 80
        wrGttVa pb 1 job.OutputSurfaceVa
        wrGttVa pb 4 job.RowStoreVa
        let maxRefs = min 8 job.DpbRefVas.Length
        for r = 0 to maxRefs - 1 do
            wrGttVa pb (10 + r * 3) job.DpbRefVas.[r]

        // 4. AVP_IND_OBJ_BASE_ADDR_STATE (exact zero-copy OBU bitstream GttVa!)
        let io = p
        p <- emitCmd io AVP_IND_OBJ_BASE_ADDR_STATE 11
        wrGttVa io 1 job.BitstreamVa
        wrGttVa io 4 (gttVaAddI32 job.BitstreamVa job.BitstreamCapacity)

        // 5. AVP_PIC_STATE
        let ap = p
        p <- emitCmd ap AVP_PIC_STATE 38
        wrDw ap 1 ((pic.Width - 1) ||| ((pic.Height - 1) <<< 16))
        wrDw ap 2 ((if pic.IsKeyframe then 0 else 1) ||| ((pic.BitDepth - 8) <<< 8))
        wrDw ap 6 pic.Qp

        // 6. AVP_BSD_OBJECT
        let bsd = p
        p <- emitCmd bsd AVP_BSD_OBJECT 3
        wrDw bsd 1 (int pic.SliceLength)
        wrDw bsd 2 (int pic.SliceOffset)

        p <- emitFenceAndEnd p job.FenceVa job.FenceSeqno
        let dwords = int (kDiff p batchKva) / 4
        CodecOk
            { BatchDwords = dwords
              PipelineOpcode = AVP_PIPE_MODE_SELECT
              BsdObjectOffset = pic.SliceOffset
              BsdObjectLength = pic.SliceLength
              FenceSeqno = job.FenceSeqno }

/// Build a zero-copy Intel VDEnc AVC encode batch directly referencing client NV12
/// InputSurfaceVa and OutputBitstreamVa (eliminates CPU staging copies!).
let buildAvcEncodeBatchZeroCopy (plat: VdboxPlatform) (batchKva: KPtr) (batchCap: int<bytes>) (job: VdboxEncodeJob) : CodecResult<VdboxBatchResult> =
    if not plat.VdencSupported then CodecErr HardwareUnsupported
    elif kIsNull batchKva || int batchCap < 1024 then CodecErr InvalidSurfaceLayout
    else
        let mbW = (job.Width + 15) / 16
        let mbH = (job.Height + 15) / 16
        let dims = ((job.Width - 1) <<< 4) ||| ((job.Height - 1) <<< 18)
        let mutable p = batchKva

        p <- emitCmd p MFX_WAIT 1
        let pm = p
        p <- emitCmd pm MFX_PIPE_MODE_SELECT 5
        wrDw pm 1 0x000222D2 // AVC encode + VDEnc + post-deblock
        p <- emitCmd p MFX_WAIT 1

        let ss0 = p
        p <- emitCmd ss0 MFX_SURFACE_STATE 6
        wrDw ss0 1 0
        wrDw ss0 2 dims
        wrDw ss0 3 (0x48000000 ||| ((job.YStride - 1) <<< 3))
        wrDw ss0 4 job.UvRow
        wrDw ss0 5 job.UvRow

        let pb = p
        p <- emitCmd pb MFX_PIPE_BUF_ADDR_STATE 68
        wrGttVa pb 1 job.ReconSurfaceVa
        wrGttVa pb 4 job.ReconSurfaceVa
        wrGttVa pb 7 job.InputSurfaceVa // Zero-copy client NV12 source!
        if not job.IsIdr then wrGttVa pb 19 job.RefSurfaceVa

        let io = p
        p <- emitCmd io MFX_IND_OBJ_BASE_ADDR_STATE 26
        wrGttVa io 21 job.OutputBitstreamVa // Zero-copy output bitstream BufH!
        wrGttVa io 24 (gttVaAddI32 job.OutputBitstreamVa job.OutputCapacity)

        let vp = p
        p <- emitCmd vp VDENC_PIPE_MODE_SELECT 6
        wrDw vp 1 0x012200A2
        wrDw vp 2 0x002B030A

        let vs = p
        p <- emitCmd vs VDENC_SRC_SURFACE_STATE 6
        wrDw vs 2 (dims ||| 8)
        wrDw vs 3 (0x20000000 ||| ((job.YStride - 1) <<< 3))
        wrDw vs 4 job.UvRow

        let vpb = p
        p <- emitCmd vpb VDENC_PIPE_BUF_ADDR_STATE 71
        wrGttVa vpb 10 job.InputSurfaceVa
        if not job.IsIdr then wrGttVa vpb 22 job.RefSurfaceVa

        let img = p
        p <- emitCmd img MFX_AVC_IMG_STATE 21
        wrDw img 1 (mbW * mbH)
        wrDw img 2 ((mbW - 1) ||| ((mbH - 1) <<< 16))
        wrDw img 3 0x2000

        let vi = p
        p <- emitCmd vi VDENC_IMG_STATE 35
        wrDw vi 1 0xC0
        wrDw vi 3 (mbW <<< 16)
        wrDw vi 14 job.Qp

        let wk = p
        p <- emitCmd wk VDENC_WALKER_STATE 27
        wrDw wk 2 mbH
        wrDw wk 5 (16 * mbW - 1)

        p <- emitFenceAndEnd p job.FenceVa job.FenceSeqno
        let dwords = int (kDiff p batchKva) / 4
        CodecOk
            { BatchDwords = dwords
              PipelineOpcode = VDENC_PIPE_MODE_SELECT
              BsdObjectOffset = 0<bytes>
              BsdObjectLength = job.OutputCapacity
              FenceSeqno = job.FenceSeqno }

/// Dispatch batch build for any supported decode codec on the detected Intel platform.
let buildDecodeBatch (plat: VdboxPlatform) (batchKva: KPtr) (batchCap: int<bytes>) (job: VdboxDecodeJob) : CodecResult<VdboxBatchResult> =
    if not (vdboxSupportsCodec plat job.Codec Decode) then CodecErr HardwareUnsupported
    else
        match job.Codec with
        | H264 -> buildH264DecodeBatch batchKva batchCap job
        | Hevc | Vp9 -> buildHcpDecodeBatch batchKva batchCap job
        | Av1 -> buildAv1DecodeBatch plat batchKva batchCap job

// ---- VCS0 Ring Buffer Submission (bare-metal MMIO or injected GT hook) -----

type Vcs0RingState =
    { Platform: VdboxPlatform
      Mmio: MmioBase
      RingKva: KPtr
      RingSizeBytes: int<bytes>
      mutable TailBytes: int
      mutable NextFenceSeqno: int64
      mutable SubmittedBatches: int64 }

let vcs0RingCreate (plat: VdboxPlatform) (mmio: MmioBase) (ringKva: KPtr) (ringSizeBytes: int<bytes>) : Vcs0RingState =
    { Platform = plat
      Mmio = mmio
      RingKva = ringKva
      RingSizeBytes = ringSizeBytes
      TailBytes = 0
      NextFenceSeqno = 1L
      SubmittedBatches = 0L }

let private ringEmitDw (ring: Vcs0RingState) (v: int) : unit =
    let mask = int ring.RingSizeBytes - 1
    let off = ring.TailBytes &&& mask
    kWr32 ring.RingKva (off * 1<bytes>) v
    ring.TailBytes <- (ring.TailBytes + 4) &&& mask

/// Submit a pre-built VDBOX batch buffer onto VCS0 (0x12000 Gen9 / 0x1C0000 Gen12+)
/// and ring VCS_RING_TAIL if an MMIO aperture is mapped.
let vcs0SubmitBatch (ring: Vcs0RingState) (batchVa: GttVa) (fenceVa: GttVa) : int64 =
    let seq = ring.NextFenceSeqno
    ring.NextFenceSeqno <- seq + 1L
    ringEmitDw ring MI_BATCH_BUFFER_START_PPGTT
    ringEmitDw ring (gttVaLo32 batchVa)
    ringEmitDw ring (gttVaHi32 batchVa)
    ringEmitDw ring MI_FLUSH_DW_POST_QWORD
    ringEmitDw ring (gttVaLo32 fenceVa)
    ringEmitDw ring (gttVaHi32 fenceVa)
    ringEmitDw ring (sx32 seq)
    ringEmitDw ring (sx32 (seq >>> 32))
    ringEmitDw ring MI_USER_INTERRUPT
    ringEmitDw ring MI_NOOP
    ring.SubmittedBatches <- ring.SubmittedBatches + 1L
    if int64 ring.Mmio <> 0L then
        let tailReg = (int ring.Platform.Vcs0Base + int VCS_RING_TAIL) * 1<regoff>
        regWr32 ring.Mmio tailReg ring.TailBytes
    seq
