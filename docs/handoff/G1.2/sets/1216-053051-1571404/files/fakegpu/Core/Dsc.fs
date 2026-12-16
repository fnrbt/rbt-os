/// DP Display Stream Compression + FEC between the source's per-pipe VDSC
/// engine and a DSC-capable external DP sink (sink knob dsc=1: a DP 1.4
/// monitor advertising DSC 1.2 and FEC in DPCD 0x060-0x06F / 0x090), or a
/// DSC eDP panel (--edp-knobs dsc=1: eDP 1.4, DSC 1.2, no FEC: eDP has none;
/// judged on the transcoder that selects DDI A).
///
///   source  DSS_CTL2(pipe) VDSC0_ENABLE (ICL_PIPE_DSS_CTL2: 0x78204 + 0x200 *
///           (pipe - 1)), PPS registers (plain), VIDEO_DIP_CTL VDIP_ENABLE_PPS
///           (the PPS secondary-data packet), DP_TP_CTL FEC_ENABLE ->
///           DP_TP_STATUS FEC_ENABLE_LIVE (Display.fs).
///   sink    DSC_ENABLE (DPCD 0x160), FEC_CONFIGURATION.FEC_READY (0x120),
///           FEC_STATUS (0x280): DECODE_EN/DIS_DETECTED when the FEC state of
///           the incoming stream changes (sticky, W1C).
///
/// Each frame the sink judges the stream: compressed iff DSC_ENABLE, with a
/// PPS SDP, and with FEC (DSC over DP 8b/10b needs FEC).  A mismatch held for
/// three frames is HWLINT dp_dsc_config (the monitor shows nothing).
module FakeGpu.Dsc

open System.Collections.Generic
open System.Runtime.CompilerServices
open FakeGpu.Regs

let FEC_STATUS = 0x280
let private DP_TP_CTL_FEC_ENABLE = 1u <<< 30
let private VDSC0_ENABLE = 1u <<< 31
let private VDIP_ENABLE_PPS = 1u <<< 24

let dssCtl2 (pipe: int) = 0x78204 + 0x200 * (pipe - 1)
let private videoDipCtl (t: int) = 0x60200 + 0x1000 * t

type private SinkFec() =
    member val Seen = false with get, set
    member val Status = 0uy with get, set

let private fecs = ConditionalWeakTable<DpSink, SinkFec>()
let private fecOf (k: DpSink) = fecs.GetValue(k, fun _ -> SinkFec())
let private bad = Dictionary<DpSink, int>(HashIdentity.Reference)
let private lastState = Dictionary<DpSink, string>(HashIdentity.Reference)

/// Receiver DSC / FEC capability bytes (DSC 1.2, 1/2/4 slices up to 3840 px
/// wide, 8/10 bpc RGB, block prediction, FEC capable).
let capByte (k: DpSink) (a: int) : byte option =
    if not k.Knobs.Dsc then None
    else
        match a with
        | 0x060 -> Some 0x01uy        // DSC decompression supported
        | 0x061 -> Some 0x21uy        // DSC 1.2
        | 0x062 -> Some 0x00uy        // RC buffer block 1 KB
        | 0x063 -> Some 0x05uy        // RC buffer 6 blocks
        | 0x064 -> Some 0x0Buy        // 1, 2, 4 slices
        | 0x065 -> Some 0x00uy        // line buffer 9 bits
        | 0x066 -> Some 0x01uy        // block prediction
        | 0x067 when k.IsEdp -> Some 0xC0uy   // eDP: max compressed 12 bpp (u6.4, 0x067/0x068)
        | 0x069 -> Some 0x01uy        // RGB
        | 0x06A -> Some 0x06uy        // 8, 10 bpc
        | 0x06B -> Some 0xEEuy        // peak throughput 1000 MP/s (modes 0, 1)
        | 0x06C -> Some 0x0Cuy        // max slice width 12 * 320 = 3840
        | 0x06F -> Some 0x00uy        // bpp increment 1/16
        | 0x090 -> Some(if k.IsEdp then 0uy else 0x01uy)        // FEC capable (DP only)
        | a when a >= 0x060 && a <= 0x06F -> Some 0uy
        | _ -> None

/// The pipe/transcoder driving the external sink (A..D), if any.
let private drivingTrans (g: Gpu) =
    seq { 0 .. 3 }
    |> Seq.tryFind (fun t ->
        let func = g.U32(I915_TRANS_DDI_FUNC_CTL t)
        func &&& (1u <<< 31) <> 0u && (func >>> 27) &&& 0xFu = g.ExtDdiSelect)

/// The transcoder driving the eDP panel on DDI A.  TGL+ has no
/// TRANSCODER_EDP: the panel gets an ordinary transcoder A..D whose
/// TRANS_DDI_FUNC_CTL port select is DDI A (TGL encoding port + 1 = 1).
let private edpTrans (g: Gpu) =
    seq { 0 .. 3 }
    |> Seq.tryFind (fun t ->
        let func = g.U32(I915_TRANS_DDI_FUNC_CTL t)
        func &&& (1u <<< 31) <> 0u && (func >>> 27) &&& 0xFu = 1u)

let private fecOnWire (g: Gpu) (k: DpSink) =
    match drivingTrans g with
    | Some t ->
        let tp = g.U32(0x60540 + 0x1000 * t)
        tp &&& (1u <<< 31) <> 0u && tp &&& DP_TP_CTL_FEC_ENABLE <> 0u
    | None -> false

let fecStatusRead (g: Gpu) (k: DpSink) =
    let f = fecOf k
    let now = fecOnWire g k && k.Dpcd.[0x120] &&& 1uy <> 0uy
    if now <> f.Seen then
        f.Seen <- now
        f.Status <- f.Status ||| (if now then 0x01uy else 0x02uy)
    f.Status

let fecStatusWrite (k: DpSink) (v: byte) =
    let f = fecOf k
    f.Status <- f.Status &&& ~~~v

/// Judge one DSC-capable sink on one pipe: the sink decodes iff its
/// DSC_ENABLE matches the pipe's VDSC engine, the PPS SDP comes with the
/// compressed stream and (DP) FEC carries it.
let private judge (g: Gpu) (k: DpSink) (pipe: int) (dipCtl: int) (fec: bool) =
    let src = g.U32(dssCtl2 pipe) &&& VDSC0_ENABLE <> 0u
    let sink = k.Dpcd.[0x160] &&& 1uy <> 0uy
    let pps = g.U32 dipCtl &&& VDIP_ENABLE_PPS <> 0u
    let fecReady = k.Dpcd.[0x120] &&& 1uy <> 0uy
    let problems =
        [ if src && not sink then yield "source compresses, sink DSC_ENABLE=0"
          if sink && not src then yield "sink expects DSC, stream is uncompressed"
          if src && not pps then yield "compressed stream without PPS SDP"
          if src && not fec && not k.IsEdp then yield "DSC without FEC"
          if fec && not fecReady then yield "FEC on the wire, sink not FEC_READY" ]
    let ok = problems.IsEmpty
    let state =
        if not ok then String.concat "; " problems
        elif k.IsEdp then $"picture dsc={src}"
        else $"picture dsc={src} fec={fec}"
    let n = if ok then 0 else (match bad.TryGetValue k with | true, n -> n + 1 | _ -> 1)
    bad.[k] <- n
    if n = 0 || n >= 3 then
        match lastState.TryGetValue k with
        | true, s when s = state -> ()
        | _ ->
            lastState.[k] <- state
            let who = if k.IsEdp then "edp panel" else "dp sink"
            g.Log($"[vfio-fakegpu] i915 {who}: " + (if ok then state else "no picture: " + state))
            if not ok then
                Lint.report g "dp_dsc_config" (dssCtl2 pipe) ($"DSC {who} shows no picture: " + state)

let onVblank (g: Gpu) (pipe: int) =
    match g.Ext with
    | Some k when k.Spec.Kind = "dp" && k.Connected && k.Knobs.Dsc ->
        match drivingTrans g with
        | Some t when t = pipe && g.U32(0x64000 + 0x100 * g.ExtPortIdx) &&& I915_DDI_BUF_CTL_ENABLE_BIT <> 0u ->
            judge g k pipe (videoDipCtl t) (fecOnWire g k)
        | _ -> ()
    | _ -> ()
    let e = g.Edp
    if e.Knobs.Dsc && edpTrans g = Some pipe && g.U32 0x64000 &&& I915_DDI_BUF_CTL_ENABLE_BIT <> 0u then
        judge g e pipe (videoDipCtl pipe) false
