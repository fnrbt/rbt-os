/// HDMI sink behaviour beyond EDID: the HDMI 2.0 SCDC (status and control
/// data channel, I2C slave 0x54 on DDC) and a TMDS receiver that only shows
/// a picture when the source's link configuration matches what the sink was
/// told:
///
/// - TMDS character rate (pixel clock x bpc/8) must not exceed the sink's
///   limit (HF-VSDB Max_TMDS_Character_Rate, 340 MHz for HDMI 1.4 sinks);
/// - above 340 MHz the source must scramble and use the 1/40 TMDS bit-clock
///   ratio (TRANS_DDI_FUNC_CTL HDMI_SCRAMBLING + HIGH_TMDS_CHAR_RATE) and
///   must have told the sink so through SCDC TMDS_Config (0x20: bit 0
///   Scrambling_Enable, bit 1 TMDS_Bit_Clock_Ratio);
/// - at or below 340 MHz the ratio stays 1/10 and scrambling on the wire must
///   match the sink's Scrambling_Enable (LTE_340Mcsc_scramble sinks).
/// The sink reports what it sees in Scrambler_Status (0x21 bit 0) and
/// Status_Flags_0 (0x40: Clock_Detected, Ch0..2_Locked).  A mismatch that
/// persists for 3 frames is "no picture": logged, and HWLINT
/// hdmi_tmds_config when --hw-lint is on.
module FakeGpu.Hdmi

open System.Collections.Generic
open FakeGpu.Regs

let SCDC_SINK_VERSION = 0x01
let SCDC_TMDS_CONFIG = 0x20
let SCDC_SCRAMBLER_STATUS = 0x21
let SCDC_STATUS_FLAGS_0 = 0x40

let private bad = Dictionary<DpSink, int>(HashIdentity.Reference)
let private lastState = Dictionary<DpSink, string>(HashIdentity.Reference)

let scdcRead (g: Gpu) (k: DpSink) (off: int) : byte =
    match off with
    | 0x01 -> 0x01uy                                       // Sink_Version
    | off when off >= 0x50 && off <= 0x56 -> 0uy           // character error counters: clean link
    | off -> k.Scdc.[off]

let scdcWrite (g: Gpu) (k: DpSink) (off: int) (v: byte) =
    match off with
    | 0x02 | 0x20 | 0x30 -> k.Scdc.[off] <- v              // Source_Version, TMDS_Config, Config_0
    | 0x10 | 0x11 -> k.Scdc.[off] <- k.Scdc.[off] &&& ~~~v  // Update flags: W1C
    | _ -> ()                                                // read-only
    if off = 0x20 then
        let scr = v &&& 1uy <> 0uy
        let ratio = if v &&& 2uy <> 0uy then 40 else 10
        g.Log($"[vfio-fakegpu] i915 hdmi scdc TMDS_Config=0x{v:x2} (scrambling={scr} ratio=1/{ratio})")

let private maxTmds (k: DpSink) =
    if k.Knobs.MaxTmdsKHz > 0 then k.Knobs.MaxTmdsKHz
    elif k.Spec.MaxTmdsKHz > 0 then k.Spec.MaxTmdsKHz
    else 340000

/// Judge the TMDS link of the HDMI sink once per frame of the pipe driving it.
let onVblank (g: Gpu) (pipe: int) =
    match g.Ext with
    | Some k when k.Spec.Kind = "hdmi" && k.Connected ->
        let func = g.U32(I915_TRANS_DDI_FUNC_CTL pipe)
        let port = g.ExtPortIdx
        let buf = g.U32(0x64000 + 0x100 * port)
        if func &&& (1u <<< 31) <> 0u && (func >>> 27) &&& 0xFu = uint32 (port + 1)
           && (func >>> 24) &&& 7u <= 1u && buf &&& I915_DDI_BUF_CTL_ENABLE_BIT <> 0u then
            let bpcNum = match (func >>> 20) &&& 7u with 1u -> 10 | 2u -> 6 | 3u -> 12 | _ -> 8
            match Timing.hdmiModeClockKHz g k pipe with
            | Some clk ->
                let tmds = clk * (max 8 bpcNum) / 8
                let srcScr = func &&& 1u <> 0u
                let srcRatio = func &&& (1u <<< 4) <> 0u
                let cfg = k.Scdc.[SCDC_TMDS_CONFIG]
                let sinkScr = cfg &&& 1uy <> 0uy
                let sinkRatio = cfg &&& 2uy <> 0uy
                let problems =
                    [ if tmds > maxTmds k then yield $"TMDS {tmds} kHz above the sink's {maxTmds k} kHz"
                      if tmds > 340000 then
                          if not (srcScr && srcRatio) then yield "TMDS > 340 MHz without source scrambling + 1/40 ratio"
                          if not k.Spec.Scdc then yield "TMDS > 340 MHz to a sink without SCDC"
                          elif not (sinkScr && sinkRatio) then yield $"TMDS > 340 MHz but SCDC TMDS_Config=0x{cfg:x2}"
                      else
                          if srcRatio then yield "1/40 ratio at <= 340 MHz"
                          if k.Spec.Scdc && sinkRatio then yield "sink told 1/40 ratio at <= 340 MHz"
                          if srcScr && not (k.Spec.Scdc && sinkScr) then yield "source scrambles, sink not told"
                          if k.Spec.Scdc && sinkScr && not srcScr then yield "sink expects scrambling, source sends plain" ]
                let ok = problems.IsEmpty
                k.Scdc.[SCDC_SCRAMBLER_STATUS] <- (if ok && srcScr then 1uy else 0uy)
                k.Scdc.[SCDC_STATUS_FLAGS_0] <- (if ok then 0x0Fuy else 0x01uy)
                let state = if ok then $"picture {tmds} kHz scrambled={srcScr}" else String.concat "; " problems
                let n = if ok then 0 else (match bad.TryGetValue k with | true, n -> n + 1 | _ -> 1)
                bad.[k] <- n
                if n = 0 || n >= 3 then
                    match lastState.TryGetValue k with
                    | true, s when s = state -> ()
                    | _ ->
                        lastState.[k] <- state
                        g.Log("[vfio-fakegpu] i915 hdmi sink: " + (if ok then state else "no picture: " + state))
                        if not ok then
                            Lint.report g "hdmi_tmds_config" (I915_TRANS_DDI_FUNC_CTL pipe)
                                $"HDMI sink shows no picture: {state} (TRANS_DDI_FUNC_CTL 0x{func:x8}, SCDC TMDS_Config 0x{cfg:x2})"
            | None -> ()
    | _ -> ()
