/// AVC parameter-set and slice-header parsing for the VDBox PAK: the
/// slice-header insert (MFX_PAK_INSERT_OBJECT with SliceHeaderIndicator) is
/// rewritten with the first_mb_in_slice and slice_qp_delta the PAK actually
/// codes, which in VDEnc mode the driver cannot know (iHD packs 0 for
/// first_mb_in_slice; with HuC BRC the frame QP is chosen by the firmware
/// after the header was packed).  ITU-T H.264 7.3.2.1, 7.3.2.2, 7.3.3.
module FakeGpu.Media.AvcHdr

open FakeGpu.Media.AvcBits

/// MSB-first bit reader over bytes [startBit, endBit).
type BitReader(d: byte[], startBit: int, endBit: int) =
    let mutable pos = startBit
    member _.Pos = pos
    member _.Left = endBit - pos
    member _.Bit() =
        let b = if pos < endBit then int (d.[pos >>> 3] >>> (7 - (pos &&& 7))) &&& 1 else 0
        pos <- pos + 1
        b
    member this.U(n: int) =
        let mutable v = 0
        for _ in 1 .. n do v <- (v <<< 1) ||| this.Bit()
        v
    member this.Ue() =
        let mutable z = 0
        while this.Bit() = 0 && z < 32 do z <- z + 1
        let mutable v = 0
        for _ in 1 .. z do v <- (v <<< 1) ||| this.Bit()
        (1 <<< z) - 1 + v
    member this.Se() =
        let k = this.Ue()
        if k &&& 1 = 1 then (k + 1) / 2 else -(k / 2)

/// RBSP of a NAL unit payload: emulation_prevention_three_byte removed.
let unescape (d: byte[]) =
    let o = ResizeArray<byte>(d.Length)
    let mutable zeros = 0
    for b in d do
        if zeros >= 2 && b = 3uy then zeros <- 0
        else
            o.Add b
            zeros <- if b = 0uy then zeros + 1 else 0
    o.ToArray()

type Sps =
    { Id: int
      ChromaFormat: int
      SeparateColourPlane: bool
      Log2MaxFrameNum: int
      PocType: int
      Log2MaxPocLsb: int
      DeltaPicOrderAlwaysZero: bool
      FrameMbsOnly: bool }

type Pps =
    { Id: int
      SpsId: int
      Cabac: bool
      BottomFieldPicOrder: bool
      NumRefIdxL0Default: int
      NumRefIdxL1Default: int
      WeightedPred: bool
      WeightedBipred: int
      PicInitQp: int
      DeblockCtl: bool
      RedundantPicCnt: bool }

let private skipScalingList (r: BitReader) (size: int) =
    let mutable last = 8
    let mutable next = 8
    for _ in 1 .. size do
        if next <> 0 then
            let delta = r.Se()
            next <- (last + delta + 256) % 256
        if next <> 0 then last <- next

/// seq_parameter_set_rbsp (the RBSP after the NAL header byte).
let parseSps (rbsp: byte[]) : Sps option =
    try
        let r = BitReader(rbsp, 0, 8 * rbsp.Length)
        let profile = r.U 8
        r.U 8 |> ignore                                   // constraint flags + reserved
        r.U 8 |> ignore                                   // level_idc
        let id = r.Ue()
        let mutable chroma = 1
        let mutable sep = false
        if List.contains profile [100; 110; 122; 244; 44; 83; 86; 118; 128; 138; 139; 134; 135] then
            chroma <- r.Ue()
            if chroma = 3 then sep <- r.Bit() = 1
            r.Ue() |> ignore                              // bit_depth_luma_minus8
            r.Ue() |> ignore                              // bit_depth_chroma_minus8
            r.Bit() |> ignore                             // qpprime_y_zero_transform_bypass
            if r.Bit() = 1 then                           // seq_scaling_matrix_present
                for i in 0 .. (if chroma <> 3 then 7 else 11) do
                    if r.Bit() = 1 then skipScalingList r (if i < 6 then 16 else 64)
        let log2Fn = r.Ue() + 4
        let pocType = r.Ue()
        let mutable log2Poc = 0
        let mutable dpoaz = false
        if pocType = 0 then log2Poc <- r.Ue() + 4
        elif pocType = 1 then
            dpoaz <- r.Bit() = 1
            r.Se() |> ignore
            r.Se() |> ignore
            let n = r.Ue()
            for _ in 1 .. n do r.Se() |> ignore
        r.Ue() |> ignore                                  // max_num_ref_frames
        r.Bit() |> ignore                                 // gaps_in_frame_num_allowed
        r.Ue() |> ignore
        r.Ue() |> ignore
        let fmo = r.Bit() = 1
        Some { Id = id; ChromaFormat = chroma; SeparateColourPlane = sep; Log2MaxFrameNum = log2Fn
               PocType = pocType; Log2MaxPocLsb = log2Poc; DeltaPicOrderAlwaysZero = dpoaz; FrameMbsOnly = fmo }
    with _ -> None

/// pic_parameter_set_rbsp, up to pic_init_qp (slice groups unsupported).
let parsePps (rbsp: byte[]) : Pps option =
    try
        let r = BitReader(rbsp, 0, 8 * rbsp.Length)
        let id = r.Ue()
        let spsId = r.Ue()
        let cabac = r.Bit() = 1
        let bfpo = r.Bit() = 1
        if r.Ue() <> 0 then None                          // num_slice_groups_minus1 (FMO)
        else
        let l0 = r.Ue() + 1
        let l1 = r.Ue() + 1
        let wp = r.Bit() = 1
        let wbp = r.U 2
        let qp = 26 + r.Se()
        r.Se() |> ignore                                  // pic_init_qs
        r.Se() |> ignore                                  // chroma_qp_index_offset
        let dfc = r.Bit() = 1                             // deblocking_filter_control_present
        r.Bit() |> ignore                                 // constrained_intra_pred
        let rpc = r.Bit() = 1
        Some { Id = id; SpsId = spsId; Cabac = cabac; BottomFieldPicOrder = bfpo; NumRefIdxL0Default = l0
               NumRefIdxL1Default = l1; WeightedPred = wp; WeightedBipred = wbp; PicInitQp = qp; DeblockCtl = dfc; RedundantPicCnt = rpc }
    with _ -> None

/// Bit positions (relative to the slice header start, i.e. after the NAL
/// header byte) of first_mb_in_slice's end, slice_qp_delta's extent and the
/// header's end (anything after it in a packed header is alignment).
type SliceHdrPos = { FirstMbEnd: int; QpStart: int; QpEnd: int; HdrEnd: int; PpsId: int }

/// Walk slice_header() of a NAL with nal_unit_type `nalType` and nal_ref_idc
/// `refIdc` up to slice_qp_delta (7.3.3).  Frame pictures only.
let locateQp (d: byte[]) (startBit: int) (endBit: int) (nalType: int) (refIdc: int)
             (spsOf: int -> Sps option) (ppsOf: int -> Pps option) : SliceHdrPos option =
    try
        let r = BitReader(d, startBit, endBit)
        r.Ue() |> ignore                                  // first_mb_in_slice
        let firstMbEnd = r.Pos - startBit
        let st = r.Ue() % 5
        let ppsId = r.Ue()
        match ppsOf ppsId with
        | None -> None
        | Some pps ->
        match spsOf pps.SpsId with
        | None -> None
        | Some sps ->
        if not sps.FrameMbsOnly then None else
        if sps.SeparateColourPlane then r.U 2 |> ignore
        r.U sps.Log2MaxFrameNum |> ignore                 // frame_num
        if nalType = 5 then r.Ue() |> ignore              // idr_pic_id
        if sps.PocType = 0 then
            r.U sps.Log2MaxPocLsb |> ignore
            if pps.BottomFieldPicOrder then r.Se() |> ignore
        elif sps.PocType = 1 && not sps.DeltaPicOrderAlwaysZero then
            r.Se() |> ignore
            if pps.BottomFieldPicOrder then r.Se() |> ignore
        if pps.RedundantPicCnt then r.Ue() |> ignore
        let isB = st = 1
        let isP = st = 0 || st = 3
        if isB then r.Bit() |> ignore                     // direct_spatial_mv_pred
        let mutable nL0 = pps.NumRefIdxL0Default
        let mutable nL1 = pps.NumRefIdxL1Default
        if isP || isB then
            if r.Bit() = 1 then
                nL0 <- r.Ue() + 1
                if isB then nL1 <- r.Ue() + 1
        // ref_pic_list_modification (nal_unit_type 20/21 not handled)
        let rplm () =
            if r.Bit() = 1 then
                let mutable idc = r.Ue()
                while idc <> 3 do
                    r.Ue() |> ignore
                    idc <- r.Ue()
        if st <> 2 && st <> 4 then rplm ()
        if isB then rplm ()
        // pred_weight_table
        if (pps.WeightedPred && isP) || (pps.WeightedBipred = 1 && isB) then
            r.Ue() |> ignore
            let chroma = sps.ChromaFormat <> 0 && not sps.SeparateColourPlane
            if chroma then r.Ue() |> ignore
            let lists = if isB then [ nL0; nL1 ] else [ nL0 ]
            for n in lists do
                for _ in 1 .. n do
                    if r.Bit() = 1 then (r.Se() |> ignore; r.Se() |> ignore)
                    if chroma && r.Bit() = 1 then
                        for _ in 1 .. 2 do (r.Se() |> ignore; r.Se() |> ignore)
        // dec_ref_pic_marking
        if refIdc <> 0 then
            if nalType = 5 then (r.Bit() |> ignore; r.Bit() |> ignore)
            elif r.Bit() = 1 then
                let mutable op = r.Ue()
                while op <> 0 do
                    if op = 1 || op = 3 then r.Ue() |> ignore
                    if op = 2 then r.Ue() |> ignore
                    if op = 3 || op = 6 then r.Ue() |> ignore
                    if op = 4 then r.Ue() |> ignore
                    op <- r.Ue()
        if pps.Cabac && st <> 2 && st <> 4 then r.Ue() |> ignore   // cabac_init_idc
        let qs = r.Pos - startBit
        r.Se() |> ignore
        let qe = r.Pos - startBit
        if st = 3 || st = 4 then
            if st = 3 then r.Bit() |> ignore              // sp_for_switch_flag
            r.Se() |> ignore                              // slice_qs_delta
        if pps.DeblockCtl then
            if r.Ue() <> 1 then (r.Se() |> ignore; r.Se() |> ignore)
        if r.Left < 0 then None
        else Some { FirstMbEnd = firstMbEnd; QpStart = qs; QpEnd = qe; HdrEnd = r.Pos - startBit; PpsId = ppsId }
    with _ -> None
