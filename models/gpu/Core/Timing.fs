/// Pipe timing generator: refresh derived from the programmed transcoder
/// timings and the DP link clock (link M/N x DPCD LINK_BW_SET), scanline and
/// vblank times computed from the model clock.
module FakeGpu.Timing

open System
open FakeGpu.Regs

/// HDMI: pixel clock (kHz) of the sink mode a transcoder drives, recognised
/// by its totals; modes sharing totals (3840x2160 p30/p60) are told apart by
/// the TMDS bit-clock ratio the source selected (1/40 above 340 MHz).
let hdmiModeClockKHz (g: Gpu) (sink: DpSink) (trans: int) =
    let ht = int ((g.U32(I915_TRANS_HTOTAL trans) >>> 16) &&& 0xFFFFu) + 1
    let ha = int (g.U32(I915_TRANS_HTOTAL trans) &&& 0xFFFFu) + 1
    let vt = int ((g.U32(I915_TRANS_VTOTAL trans) >>> 16) &&& 0xFFFFu) + 1
    let hi = g.U32(I915_TRANS_DDI_FUNC_CTL trans) &&& (1u <<< 4) <> 0u
    match sink.Spec.Modes |> List.filter (fun m -> m.HTotal = ht && m.VTotal = vt && m.HActive = ha) with
    | [] -> None
    | [ m ] -> Some m.ClockKHz
    | ms ->
        match ms |> List.tryFind (fun m -> (m.ClockKHz > 340000) = hi) with
        | Some m -> Some m.ClockKHz
        | None -> Some ms.Head.ClockKHz

/// Pixel clock (kHz) from TRANS_LINKM1/LINKN1 and the link rate the source
/// programmed into the sink (DPCD 0x100 LINK_BW_SET, units of 0.27 Gbps).
let pixelClockKHz (g: Gpu) (trans: int) : float option =
    let m = float (g.U32(I915_TRANS_LINKM1 trans) &&& 0xFFFFFFu)
    let n = float (g.U32(I915_TRANS_LINKN1 trans) &&& 0xFFFFFFu)
    // The sink on the transcoder's DDI: TC3 = external DP, else the eDP panel.
    let sink =
        match g.Ext with
        | Some ext when (g.U32(I915_TRANS_DDI_FUNC_CTL trans) >>> 27) &&& 0xFu = g.ExtDdiSelect -> ext
        | _ -> g.Edp
    let linkKHz = float sink.Dpcd.[0x100] * 27000.0
    if sink.Spec.Kind = "hdmi" then
        // TMDS: no link M/N; the DPLL runs at the clock of the sink mode
        // being driven (recognised by its totals), else the preferred one.
        Some(float (hdmiModeClockKHz g sink trans |> Option.defaultValue sink.Spec.Timing.ClockKHz))
    elif m > 0.0 && n > 0.0 && linkKHz > 0.0 then Some(linkKHz * m / n) else None

/// SKL TRANS_DDI_FUNC_CTL_EDP[14:12]: A always on, or A/B/C on-off.
/// Counters and DE interrupts belong to the selected pipe, not bank F.
let edpInput (g: Gpu) =
    match (g.U32(I915_TRANS_DDI_FUNC_CTL I915_EDP_TRANS_BANK) >>> 12) &&& 7u with
    | 0u | 4u -> 0
    | 5u -> 1
    | 6u -> 2
    | _ -> -1

let transcoder (g: Gpu) pipe =
    if g.Desc.DisplayVer = 9 && g.U32 I915_EDP_TRANSCONF &&& I915_TRANSCONF_ENABLE_BIT <> 0u
       && edpInput g = pipe then I915_EDP_TRANS_BANK
    else pipe

/// (Re)compute the timing for `pipe` from its registers.
let configure (g: Gpu) (pipe: int) =
    let ps = g.Pipes.[pipe]
    let trans = transcoder g pipe
    let ht = g.U32(I915_TRANS_HTOTAL trans)
    let vt = g.U32(I915_TRANS_VTOTAL trans)
    let htotal = int ((ht >>> 16) &&& 0xFFFFu) + 1
    let vtotal = int ((vt >>> 16) &&& 0xFFFFu) + 1
    let vactive = int (vt &&& 0xFFFFu) + 1
    // Display 13+ ignores TRANS_VBLANK.VBLANK_START (i915 writes 1 there):
    // vblank starts TRANS_SET_CONTEXT_LATENCY lines after vactive
    // (intel_set_transcoder_timings / intel_get_transcoder_timings).
    let vbs =
        if g.Desc.DisplayVer >= 13 then vactive + int (g.U32(0x6007C + 0x1000 * pipe) &&& 0xFFFFu)
        else int (g.U32(I915_TRANS_VBLANK trans) &&& 0xFFFFu) + 1
    let vtotal, vbs, htotal =
        if vtotal < 2 || htotal < 2 then 806, 768, 1344          // nothing programmed: XGA
        else vtotal, (if vbs > 0 && vbs < vtotal then vbs elif vactive < vtotal then vactive else vtotal - 1), htotal
    let refresh =
        match pixelClockKHz g trans with
        | Some khz ->
            let hz = khz * 1000.0 / (float htotal * float vtotal)
            if hz >= 10.0 && hz <= 360.0 then hz else I915_FALLBACK_REFRESH_HZ
        | None -> I915_FALLBACK_REFRESH_HZ
    ps.Vtotal <- vtotal
    ps.VblankStart <- vbs
    ps.RefreshHz <- refresh
    ps.LineNs <- 1e9 / (refresh * float vtotal)

/// Logical scanline (0 = first active line) at time t.
let lineAt (ps: PipeState) (t: int64) =
    if not ps.Enabled then 0
    else
        let lines = int64 (Math.Floor(float (t - ps.T0) / ps.LineNs))
        int (((lines % int64 ps.Vtotal) + int64 ps.Vtotal) % int64 ps.Vtotal)

/// PIPEDSL value: the hardware counter lags the logical line by one on DP
/// (Linux scanline_offset = 1 on display 9+ for non-HDMI outputs).
let dslAt (ps: PipeState) (t: int64) =
    if not ps.Enabled then 0
    else (lineAt ps t - 1 + ps.Vtotal) % ps.Vtotal

let inVblank (ps: PipeState) (t: int64) = ps.Enabled && lineAt ps t >= ps.VblankStart

/// Earliest time >= t at which the hardware DSL value equals `hw`.
let timeOfDsl (ps: PipeState) (t: int64) (hw: int) : int64 =
    let logical = (hw + 1) % ps.Vtotal
    let lines = int64 (Math.Floor(float (t - ps.T0) / ps.LineNs))
    let frame = lines / int64 ps.Vtotal
    let candidate f = ps.T0 + int64 (Math.Ceiling((float (f * int64 ps.Vtotal + int64 logical)) * ps.LineNs))
    let c0 = candidate frame
    if c0 >= t then c0 else candidate (frame + 1L)

let enable (g: Gpu) (pipe: int) (now: int64) =
    let ps = g.Pipes.[pipe]
    configure g pipe
    ps.Enabled <- true
    ps.T0 <- now
    ps.VblanksDone <- 0L
    ps.PendingFlips.Clear()
    let hz = ps.RefreshHz.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)
    g.Log($"[vfio-fakegpu] i915 pipe {pipeName pipe} on: vtotal={ps.Vtotal} vblank_start={ps.VblankStart} refresh={hz}Hz")

let disable (g: Gpu) (pipe: int) =
    let ps = g.Pipes.[pipe]
    if ps.Enabled then g.Log("[vfio-fakegpu] i915 pipe " + pipeName pipe + " off")
    ps.Enabled <- false
    ps.PendingFlips.Clear()
