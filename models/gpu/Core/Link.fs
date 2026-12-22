/// DisplayPort main link, sink side (8b/10b, DP 1.4 SST), as a monitor's
/// receiver sees it: the DPCD receiver capabilities, and the link-training
/// state machine driven by what the *source actually transmits*:
///
/// - DDI_BUF_CTL of the sink's port: buffer enabled, port width (lanes);
/// - DP_TP_CTL of the transcoder whose TRANS_DDI_FUNC_CTL selects the port:
///   the training pattern on the wire (TPS1/2/3/4, idle, normal);
/// - the analog drive actually programmed into the PHY lanes: combo PHY
///   PORT_TX_DW2/DW4/DW7 (swing select, cursor coefficients, N scalar) or
///   Dekel DKL_TX_DPCNTL0/1 (vswing, de-emphasis, preshoot) or Synopsys
///   SNPS_PHY_TX_EQ (main, pre, post), decoded back to (voltage swing,
///   pre-emphasis) levels via the buffer translation tables
///   of the platform (intel_ddi_buf_trans.c).  Anything else is noise to the
///   receiver: no clock recovery.
///
/// The sink grants CR per lane when the source sends TPS1 at a link rate /
/// lane count it supports with enough swing (SinkKnobs.MinSwing); otherwise it
/// asks for one more swing level per try (ADJUST_REQUEST).  EQ (TPS2/3/4)
/// needs the pattern the DPCD announced, a pattern the sink supports, and
/// enough pre-emphasis at high rates.  A "bad cable" (FailRate/FailEqRate/
/// FailLanesAbove) never locks at those parameters, so the source runs out
/// of swing levels / EQ tries and falls back to a lower rate or lane count.
/// After training the lock holds while the DDI buffer keeps transmitting at
/// the trained rate and lane count; link loss (control "link-loss"), a
/// disabled DDI or an unplugged cable drop it.
module FakeGpu.Link

open FakeGpu.Regs

// ------------------------------------------------------------ helpers ----

let private h32 (v: uint32) = "0x" + v.ToString("x8")

/// enum port of a sink (A = 0 for the eDP panel, the external port otherwise).
let portOf (g: Gpu) (k: DpSink) = if k.IsEdp then 0 else g.ExtPortIdx

let ddiBufCtl (port: int) = 0x64000 + 0x100 * port

/// DDI_PORT_WIDTH_DECODE: 0 -> x1, 1 -> x2, 3 -> x4, 4 -> x3.
let ddiLanes (v: uint32) =
    match (v >>> 1) &&& 7u with
    | 0u -> 1 | 1u -> 2 | 3u -> 4 | 4u -> 3 | _ -> 0

/// The transcoder driving `port` (TRANS_DDI_FUNC_CTL port select, TGL: port+1).
/// MST: several transcoders select the port; the primary one (whose DP_TP_CTL
/// is enabled) runs the link.
let transcoderOf (g: Gpu) (port: int) =
    let on = [ 0..3 ] |> List.filter (fun t -> (g.U32(I915_TRANS_DDI_FUNC_CTL t) >>> 27) &&& 0xFu = uint32 (port + 1))
    match on |> List.tryFind (fun t -> g.U32(0x60540 + 0x1000 * t) &&& (1u <<< 31) <> 0u) with
    | Some t -> Some t
    | None -> List.tryHead on

/// DP_TP_CTL (TGL+: per transcoder).
let dpTpCtl (t: int) = 0x60540 + 0x1000 * t

/// Training pattern on the wire: Some 1/2/3/4, Some 0 = normal/idle, None = DP_TP disabled.
let sourcePattern (g: Gpu) (port: int) =
    match transcoderOf g port with
    | Some t ->
        let v = g.U32(dpTpCtl t)
        if v &&& (1u <<< 31) = 0u then None
        else
            match (v >>> 8) &&& 7u with
            | 0u -> Some 1 | 1u -> Some 2 | 4u -> Some 3 | 5u -> Some 4
            | 2u | 3u -> Some 0
            | _ -> None
    | None -> None

// ------------------------------------------------ PHY drive decoding ----

/// Buffer translation rows per PHY type, in intel_ddi_level order:
/// (vs,pe) = (0,0) (0,1) (0,2) (0,3) (1,0) (1,1) (1,2) (2,0) (2,1) (3,0).
let private levelOf = [| 0, 0; 0, 1; 0, 2; 0, 3; 1, 0; 1, 1; 1, 2; 2, 0; 2, 1; 3, 0 |]

/// Combo PHY rows: dw2_swing_sel, dw7_n_scalar, dw4_cursor_coeff, dw4_post_cursor_2, dw4_post_cursor_1.
let private comboTables : (string * int[][]) list =
    let t name (rows: int[] list) = name, Array.ofList rows
    [ t "adls_dp_hbr2_hbr3" [ [|0xA; 0x35; 0x3F; 0x00; 0x00|]; [|0xA; 0x4F; 0x37; 0x00; 0x08|]; [|0xC; 0x63; 0x31; 0x00; 0x0E|]; [|0x6; 0x7F; 0x2C; 0x00; 0x13|]; [|0xA; 0x47; 0x3F; 0x00; 0x00|]; [|0xC; 0x63; 0x37; 0x00; 0x08|]; [|0x6; 0x73; 0x32; 0x00; 0x0D|]; [|0xC; 0x58; 0x3F; 0x00; 0x00|]; [|0x6; 0x7F; 0x35; 0x00; 0x0A|]; [|0x6; 0x7F; 0x3F; 0x00; 0x00|] ]
      t "tgl_dp_hbr" [ [|0xA; 0x32; 0x3F; 0x00; 0x00|]; [|0xA; 0x4F; 0x37; 0x00; 0x08|]; [|0xC; 0x71; 0x2F; 0x00; 0x10|]; [|0x6; 0x7D; 0x2B; 0x00; 0x14|]; [|0xA; 0x4C; 0x3F; 0x00; 0x00|]; [|0xC; 0x73; 0x34; 0x00; 0x0B|]; [|0x6; 0x7F; 0x2F; 0x00; 0x10|]; [|0xC; 0x6C; 0x3C; 0x00; 0x03|]; [|0x6; 0x7F; 0x35; 0x00; 0x0A|]; [|0x6; 0x7F; 0x3F; 0x00; 0x00|] ]
      t "tgl_dp_hbr2" [ [|0xA; 0x35; 0x3F; 0x00; 0x00|]; [|0xA; 0x4F; 0x37; 0x00; 0x08|]; [|0xC; 0x63; 0x2F; 0x00; 0x10|]; [|0x6; 0x7F; 0x2B; 0x00; 0x14|]; [|0xA; 0x47; 0x3F; 0x00; 0x00|]; [|0xC; 0x63; 0x34; 0x00; 0x0B|]; [|0x6; 0x7F; 0x2F; 0x00; 0x10|]; [|0xC; 0x61; 0x3C; 0x00; 0x03|]; [|0x6; 0x7B; 0x35; 0x00; 0x0A|]; [|0x6; 0x7F; 0x3F; 0x00; 0x00|] ]
      t "adls_edp_hbr2" [ [|0x9; 0x73; 0x3D; 0x00; 0x02|]; [|0x9; 0x7A; 0x3C; 0x00; 0x03|]; [|0x9; 0x7F; 0x3B; 0x00; 0x04|]; [|0x4; 0x6C; 0x33; 0x00; 0x0C|]; [|0x2; 0x73; 0x3A; 0x00; 0x05|]; [|0x2; 0x7C; 0x38; 0x00; 0x07|]; [|0x4; 0x5A; 0x36; 0x00; 0x09|]; [|0x4; 0x57; 0x3D; 0x00; 0x02|]; [|0x4; 0x65; 0x38; 0x00; 0x07|]; [|0x4; 0x6C; 0x3A; 0x00; 0x05|] ]
      t "adlp_dp_hbr" [ [|0xA; 0x35; 0x3F; 0x00; 0x00|]; [|0xA; 0x4F; 0x37; 0x00; 0x08|]; [|0xC; 0x71; 0x31; 0x00; 0x0E|]; [|0x6; 0x7F; 0x2C; 0x00; 0x13|]; [|0xA; 0x4C; 0x3F; 0x00; 0x00|]; [|0xC; 0x73; 0x34; 0x00; 0x0B|]; [|0x6; 0x7F; 0x2F; 0x00; 0x10|]; [|0xC; 0x7C; 0x3C; 0x00; 0x03|]; [|0x6; 0x7F; 0x35; 0x00; 0x0A|]; [|0x6; 0x7F; 0x3F; 0x00; 0x00|] ]
      t "adlp_dp_hbr2_hbr3" [ [|0xA; 0x35; 0x3F; 0x00; 0x00|]; [|0xA; 0x4F; 0x37; 0x00; 0x08|]; [|0xC; 0x71; 0x30; 0x00; 0x0F|]; [|0x6; 0x7F; 0x2B; 0x00; 0x14|]; [|0xA; 0x4C; 0x3F; 0x00; 0x00|]; [|0xC; 0x73; 0x34; 0x00; 0x0B|]; [|0x6; 0x7F; 0x30; 0x00; 0x0F|]; [|0xC; 0x63; 0x3F; 0x00; 0x00|]; [|0x6; 0x7F; 0x38; 0x00; 0x07|]; [|0x6; 0x7F; 0x3F; 0x00; 0x00|] ]
      t "adlp_edp_hbr2" [ [|0x4; 0x50; 0x38; 0x00; 0x07|]; [|0x4; 0x58; 0x35; 0x00; 0x0A|]; [|0x4; 0x60; 0x34; 0x00; 0x0B|]; [|0x4; 0x6A; 0x32; 0x00; 0x0D|]; [|0x4; 0x5E; 0x38; 0x00; 0x07|]; [|0x4; 0x61; 0x36; 0x00; 0x09|]; [|0x4; 0x6B; 0x34; 0x00; 0x0B|]; [|0x4; 0x69; 0x39; 0x00; 0x06|]; [|0x4; 0x73; 0x37; 0x00; 0x08|]; [|0x4; 0x7A; 0x38; 0x00; 0x07|] ]
      t "icl_dp_hbr2_edp_hbr3" [ [|0xA; 0x35; 0x3F; 0x00; 0x00|]; [|0xA; 0x4F; 0x37; 0x00; 0x08|]; [|0xC; 0x71; 0x2F; 0x00; 0x10|]; [|0x6; 0x7F; 0x2B; 0x00; 0x14|]; [|0xA; 0x4C; 0x3F; 0x00; 0x00|]; [|0xC; 0x73; 0x34; 0x00; 0x0B|]; [|0x6; 0x7F; 0x2F; 0x00; 0x10|]; [|0xC; 0x6C; 0x3C; 0x00; 0x03|]; [|0x6; 0x7F; 0x35; 0x00; 0x0A|]; [|0x6; 0x7F; 0x3F; 0x00; 0x00|] ]
      t "icl_edp_hbr2" [ [|0x0; 0x7F; 0x3F; 0x00; 0x00|]; [|0x8; 0x7F; 0x38; 0x00; 0x07|]; [|0x1; 0x7F; 0x33; 0x00; 0x0C|]; [|0x9; 0x7F; 0x31; 0x00; 0x0E|]; [|0x8; 0x7F; 0x3F; 0x00; 0x00|]; [|0x1; 0x7F; 0x38; 0x00; 0x07|]; [|0x9; 0x7F; 0x35; 0x00; 0x0A|]; [|0x1; 0x7F; 0x3F; 0x00; 0x00|]; [|0x9; 0x7F; 0x38; 0x00; 0x07|]; [|0x9; 0x7F; 0x3F; 0x00; 0x00|] ]
      // TGL-UP3/UP4 (tigerlake_uy) DP above 2.7 GHz
      t "tgl_uy_dp_hbr2" [ [|0xA; 0x35; 0x3F; 0x00; 0x00|]; [|0xA; 0x4F; 0x36; 0x00; 0x09|]; [|0xC; 0x60; 0x32; 0x00; 0x0D|]; [|0xC; 0x7F; 0x2D; 0x00; 0x12|]; [|0xC; 0x47; 0x3F; 0x00; 0x00|]; [|0xC; 0x6F; 0x36; 0x00; 0x09|]; [|0x6; 0x7D; 0x32; 0x00; 0x0D|]; [|0x6; 0x60; 0x3C; 0x00; 0x03|]; [|0x6; 0x7F; 0x34; 0x00; 0x0B|]; [|0x6; 0x7F; 0x3F; 0x00; 0x00|] ]
      // HOBL (eDP high-efficiency mode): one fixed drive for every level.
      t "tgl_edp_hbr2_hobl" [ for _ in 0..9 -> [|0x6; 0x7F; 0x3F; 0x00; 0x00|] ] ]

/// Dekel rows: vswing, preshoot, de_emphasis.
let private dklTables : (string * int[][]) list =
    let t name (rows: int[] list) = name, Array.ofList rows
    [ t "adlp_dkl_dp_hbr" [ [|0x7; 0x0; 0x01|]; [|0x5; 0x0; 0x06|]; [|0x2; 0x0; 0x0B|]; [|0x0; 0x0; 0x17|]; [|0x5; 0x0; 0x00|]; [|0x2; 0x0; 0x08|]; [|0x0; 0x0; 0x14|]; [|0x2; 0x0; 0x00|]; [|0x0; 0x0; 0x0B|]; [|0x0; 0x0; 0x00|] ]
      t "adlp_dkl_dp_hbr2_hbr3" [ [|0x7; 0x0; 0x00|]; [|0x5; 0x0; 0x04|]; [|0x2; 0x0; 0x0A|]; [|0x0; 0x0; 0x18|]; [|0x5; 0x0; 0x00|]; [|0x2; 0x0; 0x06|]; [|0x0; 0x0; 0x14|]; [|0x2; 0x0; 0x00|]; [|0x0; 0x0; 0x09|]; [|0x0; 0x0; 0x00|] ]
      t "tgl_dkl_dp_hbr" [ [|0x7; 0x0; 0x00|]; [|0x5; 0x0; 0x05|]; [|0x2; 0x0; 0x0B|]; [|0x0; 0x0; 0x18|]; [|0x5; 0x0; 0x00|]; [|0x2; 0x0; 0x08|]; [|0x0; 0x0; 0x14|]; [|0x2; 0x0; 0x00|]; [|0x0; 0x0; 0x0B|]; [|0x0; 0x0; 0x00|] ]
      t "tgl_dkl_dp_hbr2" [ [|0x7; 0x0; 0x00|]; [|0x5; 0x0; 0x05|]; [|0x2; 0x0; 0x0B|]; [|0x0; 0x0; 0x19|]; [|0x5; 0x0; 0x00|]; [|0x2; 0x0; 0x08|]; [|0x0; 0x0; 0x14|]; [|0x2; 0x0; 0x00|]; [|0x0; 0x0; 0x0B|]; [|0x0; 0x0; 0x00|] ] ]

/// Combo PHY MMIO base per enum phy (A, B, C, D, E).
let private comboPhyBase = [| 0x162000; 0x6C000; 0x160000; 0x161000; 0x16B000 |]

/// dg2_snps_trans (i915): TX_EQ main and post fields in DP level order.
let private snpsCoefficients =
    [| 25, 0; 32, 6; 35, 10; 43, 17; 35, 0; 45, 8; 48, 14; 47, 0; 55, 7; 62, 0 |]

let private find (tables: (string * int[][]) list) (row: int[]) =
    tables |> List.tryPick (fun (_, rows) -> rows |> Array.tryFindIndex (fun r -> r = row))

/// ADL-P Type-C port in Thunderbolt-alt mode: the DP stream goes to the
/// Thunderbolt controller's DP IN adapter, not out through the Dekel PHY
/// (i915 skips the DKL signal levels then: intel_tc_port_in_tbt_alt_mode),
/// and that on-board receiver locks on whatever the source drives.
let tbtTunnel (g: Gpu) (port: int) =
    g.Desc.HasTypeC && g.ExtTc > 0 && port = g.ExtPortIdx && g.Opts.TcMode = "tbt"

/// (vswing, pre-emphasis) levels the receiver sees on `lane`, None = not a
/// valid drive setting (unprogrammed / garbage PHY registers).
let driveLevel (g: Gpu) (port: int) (lane: int) : (int * int) option =
    match Platform.phyOfPort g.Desc port with
    | Platform.TypeC _ when tbtTunnel g port -> Some(0, 0)
    | Platform.Combo phy ->
        let ln = comboPhyBase.[phy] + 0x880 + lane * 0x100
        let dw2 = g.U32(ln + 8)
        let dw4 = g.U32(ln + 16)
        let dw7 = g.U32(ln + 28)
        let swing = int (((dw2 >>> 15) &&& 1u) <<< 3 ||| ((dw2 >>> 11) &&& 7u))
        let row = [| swing; int ((dw7 >>> 24) &&& 0x7Fu); int (dw4 &&& 0x3Fu); int ((dw4 >>> 6) &&& 0x3Fu); int ((dw4 >>> 12) &&& 0x3Fu) |]
        find comboTables row |> Option.map (fun i -> levelOf.[i])
    | Platform.TypeC tc ->
        // Two TX per lane pair: DKL_TX_DPCNTL0 (TX1 = lane 2ln) / DPCNTL1 (TX2 = lane 2ln+1), bank = ln.
        let bank = lane / 2
        let off = if lane % 2 = 0 then 0x2C0 else 0x2C4
        match g.Dkl.TryGetValue((tc <<< 16) ||| (bank <<< 12) ||| off) with
        | true, v ->
            let row = [| int (v &&& 7u); int ((v >>> 13) &&& 0x1Fu); int ((v >>> 8) &&& 0x1Fu) |]
            find dklTables row |> Option.map (fun i -> levelOf.[i])
        | _ -> None
    | Platform.Snps phy ->
        let eq = g.U32(0x168300 + 0x1000 * phy + 0x10 * lane)
        if eq &&& (0x3Fu <<< 2) <> 0u then None       // DP 8b/10b table has zero pre-cursor
        else
            let main = int ((eq >>> 18) &&& 0x3Fu)
            let post = int ((eq >>> 10) &&& 0x3Fu)
            snpsCoefficients
            |> Array.tryFindIndex (fun (m, p) -> m = main && p = post)
            |> Option.map (fun i -> levelOf.[i])
    | _ -> None

// ----------------------------------------------------- receiver caps ----

let maxRate (k: DpSink) = if k.Knobs.MaxRate > 0uy then k.Knobs.MaxRate else k.Spec.MaxLinkRate
let maxLanes (k: DpSink) = if k.Knobs.MaxLanes > 0 then k.Knobs.MaxLanes else k.Spec.MaxLanes
/// HBR3 sinks are DP 1.4 (TPS4 mandatory); HBR2 needs TPS3 (DP 1.2).
let dpcdRev (k: DpSink) = if maxRate k >= 0x1Euy || k.Knobs.Dsc then 0x14uy else 0x12uy
let tps3 (k: DpSink) = defaultArg k.Knobs.Tps3 (maxRate k >= 0x14uy)
let tps4 (k: DpSink) = defaultArg k.Knobs.Tps4 (maxRate k >= 0x1Euy)

let private validRate (b: byte) = b = 0x06uy || b = 0x0Auy || b = 0x14uy || b = 0x1Euy

/// Receiver capability / status bytes (None = not a capability register).
let capByte (k: DpSink) (a: int) : byte option =
    match a with
    | 0x000 -> Some(dpcdRev k)
    | 0x001 -> Some(maxRate k)
    | 0x002 -> Some(0x80uy ||| byte (maxLanes k) ||| (if tps3 k then 0x40uy else 0uy))   // enhanced framing, TPS3
    | 0x003 -> Some((if tps4 k then 0x80uy else 0uy) ||| 0x01uy)                         // TPS4, 0.5% downspread
    | 0x006 -> Some 0x01uy                                                                // ANSI 8B/10B
    | 0x200 -> Some 0x01uy                                                                // SINK_COUNT
    | _ -> None

// -------------------------------------------------- training engine ----

/// What the receiver sees from the source right now.
type SourceView =
    { Driving: bool; Lanes: int; Pattern: int option; Port: int }

let sourceView (g: Gpu) (k: DpSink) =
    let port = portOf g k
    let buf = g.U32(ddiBufCtl port)
    { Driving = buf &&& I915_DDI_BUF_CTL_ENABLE_BIT <> 0u
      Lanes = ddiLanes buf
      Pattern = sourcePattern g port
      Port = port }

let private log (g: Gpu) (k: DpSink) (msg: string) =
    let line = "[vfio-fakegpu] i915 link " + (if k.IsEdp then "edp" else "ext") + ": " + msg
    if line <> k.Link.LastLog then
        k.Link.LastLog <- line
        g.Log line

/// A restarted transmitter or new link configuration needs fresh CR/EQ.
let invalidate (k: DpSink) =
    k.Trained <- false
    k.Link.Clear()
    k.Link.LastPattern <- 0

/// Re-evaluate the receiver's lock state (on every status read and on
/// training-pattern / lane-set writes).
let evaluate (g: Gpu) (k: DpSink) =
    let l = k.Link
    let s = sourceView g k
    let bw = k.Dpcd.[0x100]
    let lanes = int (k.Dpcd.[0x101] &&& 0x1Fuy)
    let tps = int (k.Dpcd.[0x102] &&& 0x0Fuy)
    let configOk =
        validRate bw && bw <= maxRate k && (lanes = 1 || lanes = 2 || lanes = 4) && lanes <= maxLanes k
    let phy = Platform.phyOfPort g.Desc s.Port
    let phyOk =
        match phy with
        | Platform.Snps p -> configOk && s.Lanes = lanes && Dg2Display.dpClockKHz g p = int bw * 27000
        | _ -> s.Lanes >= lanes
    let crCable = not ((k.Knobs.FailRate > 0uy && bw >= k.Knobs.FailRate)
                       || (k.Knobs.FailLanesAbove > 0 && lanes > k.Knobs.FailLanesAbove))
    if not k.Connected || not s.Driving || not configOk || not phyOk || l.Lost || s.Pattern.IsNone then
        invalidate k
    elif tps = 0 then
        // Normal operation: the lock from training holds while the source
        // keeps the link up (trained rate / lanes, DDI buffer on).
        let ok = k.Trained && s.Pattern = Some 0
        for i in 0..3 do
            l.Cr.[i] <- ok && i < lanes
            l.Eq.[i] <- ok && i < lanes
        l.Aligned <- ok
        l.LastPattern <- 0
    else
        let level i = driveLevel g s.Port i
        let swingOk i =
            match level i with
            | Some(vs, _) -> (vs >= k.Knobs.MinSwing || tbtTunnel g s.Port) && crCable
            | None -> false
        let crPhase = tps = 1
        let srcPattern = defaultArg s.Pattern -1
        if crPhase then
            if l.LastPattern <> 1 then
                l.Trainings <- l.Trainings + 1
                k.Trained <- false
            for i in 0..3 do
                let cr = i < lanes && srcPattern = 1 && swingOk i
                l.Cr.[i] <- cr
                l.Eq.[i] <- false
                // Ask for one more swing level than we see (never above 3,
                // and vs + pe <= 3).
                match level i with
                | Some(vs, pe) when not cr && i < lanes ->
                    let want = min 3 (vs + 1)
                    l.ReqVs.[i] <- want
                    l.ReqPe.[i] <- min pe (3 - want)
                | Some(vs, pe) -> l.ReqVs.[i] <- vs; l.ReqPe.[i] <- pe
                | None -> ()
            l.Aligned <- false
            if not (Array.forall id l.Cr.[0 .. lanes - 1]) then
                let lv = [ for i in 0 .. lanes - 1 -> match level i with Some(v, p) -> $"{v}/{p}" | None -> "?" ]
                let lvs = String.concat "," lv
                let note = if crCable then "" else " (cable fails at this rate/width)"
                log g k $"CR not locked: rate=0x{bw:x2} lanes={lanes} src_pattern={srcPattern} levels={lvs} min_swing={k.Knobs.MinSwing}{note}"
        else
            // Channel equalisation: TPS2 / TPS3 / TPS4 (DPCD value 7).
            let want = match tps with 2 -> 2 | 3 -> 3 | 7 -> 4 | _ -> -1
            let snps = match phy with Platform.Snps _ -> true | _ -> false
            let patOk =
                want > 0 && srcPattern = want
                && (want <> 3 || tps3 k) && (want <> 4 || tps4 k)
                && (not snps || bw < 0x1Euy || want = 4)
            let eqCable = not (k.Knobs.FailEqRate > 0uy && bw >= k.Knobs.FailEqRate)
            let needPe = if bw >= k.Knobs.PreEmphFromRate then k.Knobs.MinPreEmph else 0
            for i in 0..3 do
                let cr = i < lanes && (not snps || l.Cr.[i]) && swingOk i
                l.Cr.[i] <- cr
                let eq =
                    cr && patOk && eqCable
                    && (match level i with Some(vs, pe) -> pe >= needPe || vs + pe >= 3 | None -> false)
                l.Eq.[i] <- eq
                match level i with
                | Some(vs, pe) when cr && not eq ->
                    l.ReqVs.[i] <- vs
                    l.ReqPe.[i] <- min (3 - vs) (pe + 1)
                | Some(vs, pe) -> l.ReqVs.[i] <- vs; l.ReqPe.[i] <- pe
                | None -> ()
            let all = lanes > 0 && Array.forall id l.Eq.[0 .. lanes - 1]
            l.Aligned <- all
            if all && not k.Trained then
                k.Trained <- true
                l.Successes <- l.Successes + 1
                let lv = [ for i in 0 .. lanes - 1 -> match level i with Some(v, p) -> $"{v}/{p}" | None -> "?" ]
                let lvs = String.concat "," lv
                let khz = int bw * 27000
                log g k $"trained rate=0x{bw:x2} ({khz} kHz) lanes={lanes} tps{want} levels={lvs}"
            elif not all then
                k.Trained <- false
                let note = if eqCable then "" else " (cable fails EQ at this rate)"
                let t3, t4 = tps3 k, tps4 k
                log g k $"EQ not done: rate=0x{bw:x2} lanes={lanes} dpcd_tps={tps} src_pattern={srcPattern} tps3={t3} tps4={t4} min_preemph={needPe}{note}"
        l.LastPattern <- tps

/// DPCD link status block 0x202..0x207 (after evaluate).
let statusByte (k: DpSink) (a: int) =
    let l = k.Link
    let lane i = (if l.Cr.[i] then 1uy else 0uy) ||| (if l.Eq.[i] then 6uy else 0uy)   // CR_DONE | EQ_DONE | SYMBOL_LOCKED
    let adj i = byte (l.ReqVs.[i] &&& 3) ||| (byte (l.ReqPe.[i] &&& 3) <<< 2)
    match a with
    | 0x202 -> lane 0 ||| (lane 1 <<< 4)
    | 0x203 -> lane 2 ||| (lane 3 <<< 4)
    | 0x204 -> (if l.Aligned then 0x01uy else 0uy) ||| (if l.StatusUpdated then 0x80uy else 0uy)
    | 0x205 -> if l.Aligned then 0x01uy else 0uy                                  // SINK_STATUS: port 0 in sync
    | 0x206 -> adj 0 ||| (adj 1 <<< 4)
    | 0x207 -> adj 2 ||| (adj 3 <<< 4)
    | _ -> 0uy

/// Source-side DPCD writes the link engine reacts to.
let onDpcdWrite (g: Gpu) (k: DpSink) (a: int) (v: byte) =
    match a with
    | 0x100 | 0x101 ->
        // LINK_BW_SET / LANE_COUNT_SET: a new link configuration.
        invalidate k
    | 0x102 ->
        if v &&& 0x0Fuy = 1uy then k.Link.Lost <- false     // a new training clears a forced loss
        evaluate g k
    | 0x204 -> ()
    | _ -> ()

/// Control channel: the sink loses lock (cable glitch / sink re-sync).
let loseLink (g: Gpu) (k: DpSink) =
    k.Link.Lost <- true
    k.Link.StatusUpdated <- true
    invalidate k
    log g k "link lost (forced)"

let describe (g: Gpu) (k: DpSink) =
    let s = sourceView g k
    let rate, lanes, tps = k.Dpcd.[0x100], int (k.Dpcd.[0x101] &&& 0x1Fuy), int (k.Dpcd.[0x102] &&& 0xFuy)
    let pat = match s.Pattern with Some p -> string p | None -> "off"
    let knobs = k.Knobs.Describe()
    $"connected={k.Connected} trained={k.Trained} rate=0x{rate:x2} lanes={lanes} tps={tps} src_driving={s.Driving} src_lanes={s.Lanes} src_pattern={pat} trainings={k.Link.Trainings} ok={k.Link.Successes} lost={k.Link.Lost} knobs={{{knobs}}}"

/// Parse "k=v,k=v" knobs into a sink.
let applyKnobs (k: DpSink) (text: string) =
    let num (v: string) = int (ModelOptions.parseInt v)
    for item in text.Split([| ','; ' ' |], System.StringSplitOptions.RemoveEmptyEntries) do
        match item.Split('=', 2) with
        | [| "min-swing"; v |] -> k.Knobs.MinSwing <- num v
        | [| "min-preemph"; v |] -> k.Knobs.MinPreEmph <- num v
        | [| "preemph-from"; v |] -> k.Knobs.PreEmphFromRate <- byte (num v)
        | [| "fail-rate"; v |] -> k.Knobs.FailRate <- byte (num v)
        | [| "fail-eq-rate"; v |] -> k.Knobs.FailEqRate <- byte (num v)
        | [| "fail-lanes-above"; v |] -> k.Knobs.FailLanesAbove <- num v
        | [| "max-rate"; v |] -> k.Knobs.MaxRate <- byte (num v)
        | [| "max-lanes"; v |] -> k.Knobs.MaxLanes <- num v
        | [| "tps3"; v |] -> k.Knobs.Tps3 <- Some(num v <> 0)
        | [| "tps4"; v |] -> k.Knobs.Tps4 <- Some(num v <> 0)
        | [| "max-tmds"; v |] -> k.Knobs.MaxTmdsKHz <- num v
        | [| "dsc"; v |] -> k.Knobs.Dsc <- num v <> 0
        | [| "reset" |] ->
            k.Knobs.MinSwing <- 0; k.Knobs.MinPreEmph <- 0; k.Knobs.FailRate <- 0uy; k.Knobs.FailEqRate <- 0uy
            k.Knobs.FailLanesAbove <- 0; k.Knobs.MaxRate <- 0uy; k.Knobs.MaxLanes <- 0
            k.Knobs.Tps3 <- None; k.Knobs.Tps4 <- None; k.Knobs.MaxTmdsKHz <- 0; k.Knobs.Dsc <- false
        | _ -> failwith ("unknown sink knob '" + item + "'")
