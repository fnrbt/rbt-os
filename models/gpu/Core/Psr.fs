/// Panel Self Refresh (PSR1 / PSR2) on eDP: the source engine of each
/// transcoder and the sink side of the eDP panel.
///
/// Source registers (intel_psr_regs.h, display 12/13, transcoder t,
/// base 0x60000 + 0x1000 t):
///   EDP_PSR_CTL 0x800      31 ENABLE, 29 RESTORE_PSR_ACTIVE_CTX (HW only),
///                          27 LINK_STANDBY, 9:8 TP2/TP3 time, 5:4 TP1 time,
///                          3:0 IDLE_FRAMES
///   TRANS_PSR_IMR/IIR 0x814/0x818   2 ERROR, 1 POST_EXIT, 0 PRE_ENTRY;
///                          IIR is W1C and reported to the CPU through
///                          GEN8_DE_MISC_IIR bit 19 (GEN8_DE_EDP_PSR)
///   EDP_PSR_STATUS 0x840   31:29 SRD state (0 IDLE, 1 SRDONACK, 2 SRDENT,
///                          6 SRDOFFACK), 27:26 link (0 full off, 1 full on,
///                          2 standby)
///   EDP_PSR_PERF_CNT 0x844 23:0 time in PSR (us here); reset on DC entry
///   PSR_EVENT 0x848        exit reasons, W1C
///   EDP_PSR_DEBUG 0x860    exit-event masks
///   PSR2_CTL 0x900         31 ENABLE, 9:8 TP2 time, 7:4 frames before SU,
///                          3:0 IDLE_FRAMES
///   PSR2_MAN_TRK_CTL 0x910 selective fetch (ADL-P layout)
///   PSR2_STATUS 0x940      31:28 live state (0 IDLE, 1 CAPTURE, 3 SLEEP,
///                          8 DEEP_SLEEP, 10 TG_ON)
///
/// Behaviour (hardware tracking, as i915 relies on it):
///  * entry: with the enable bit set, the pipe running and no exit
///    condition, the engine counts idle frames (vblanks); PRE_ENTRY fires two
///    frames before entry; PSR1 enters SRDENT after IDLE_FRAMES, PSR2 goes
///    CAPTURE -> SLEEP after "frames before SU" and DEEP_SLEEP after
///    IDLE_FRAMES.  In SRDENT / DEEP_SLEEP the main link is off, the timing
///    generator stops (PIPE_FRMCOUNT freezes) and the display may enter DC5/6.
///  * exit triggers: vblank interrupt unmasked (VBI_ENABLE; also blocks
///    entry while unmasked), plane/cursor register updates on the pipe
///    (PIPE_REGISTERS_UPDATE), the CURSURFLIVE write (FRONT_BUFFER_MODIFY,
///    i915's force-exit), disable (PSR_DISABLE / PSR2_DISABLED).  The exit
///    takes the programmed TP wake times; POST_EXIT fires when it completes.
///  * PSR2 selective updates (plane updates in SLEEP) do not exit PSR2; they
///    restart the idle count.
///
/// Sink (DPCD): PSR caps 0x070/0x071 (PSR2 + Y coordinate, setup time 55 us),
/// ALPM cap 0x02E, eDP SET_POWER_CAP 0x701 bit 7, PSR_EN_CFG 0x170 (written
/// by the source), DP_PSR_STATUS 0x2008 follows the source state.
module FakeGpu.Psr

open FakeGpu.Regs

let CTL (t: int) = 0x60800 + 0x1000 * t
let IMR (t: int) = 0x60814 + 0x1000 * t
let IIR (t: int) = 0x60818 + 0x1000 * t
let STATUS (t: int) = 0x60840 + 0x1000 * t
let PERF (t: int) = 0x60844 + 0x1000 * t
let EVENT (t: int) = 0x60848 + 0x1000 * t
let DEBUG (t: int) = 0x60860 + 0x1000 * t
let PSR2_CTL (t: int) = 0x60900 + 0x1000 * t
let MAN_TRK (t: int) = 0x60910 + 0x1000 * t
let PSR2_STATUS (t: int) = 0x60940 + 0x1000 * t

let ENABLE = 1u <<< 31
let RESTORE_CTX = 1u <<< 29
let LINK_STANDBY = 1u <<< 27
let IRQ_ERROR = 4u
let IRQ_POST_EXIT = 2u
let IRQ_PRE_ENTRY = 1u
let DE_MISC_IMR = 0x44464
let DE_MISC_IIR = 0x44468
let DE_EDP_PSR = 1u <<< 19

// PSR1 SRD states / PSR2 live states
let S_IDLE = 0u
let S1_SRDENT = 2u
let S1_SRDOFFACK = 6u
let S2_CAPTURE = 1u
let S2_SLEEP = 3u
let S2_DEEP_SLEEP = 8u
let S2_TG_ON = 10u

// PSR_EVENT bits
let EV_PSR2_DISABLED = 1u <<< 16
let EV_FRONT_BUFFER_MODIFY = 1u <<< 9
let EV_PIPE_REGISTERS_UPDATE = 1u <<< 6
let EV_VBI_ENABLE = 1u <<< 2
let EV_PSR_DISABLE = 1u

/// Which register of the PSR block `reg` is: (transcoder, offset), if any.
let regOf (reg: int) =
    if reg >= 0x60800 && reg < 0x64000 && (reg &&& 0xFFF) >= 0x800 && (reg &&& 0xFFF) < 0x960 then
        Some((reg - 0x60000) / 0x1000, reg &&& 0xFFF)
    else None

let private pm (g: Gpu) = g.Pm
let psr1On (g: Gpu) (t: int) = g.U32(CTL t) &&& ENABLE <> 0u
let psr2On (g: Gpu) (t: int) = g.U32(PSR2_CTL t) &&& ENABLE <> 0u
let enabled (g: Gpu) (t: int) = psr1On g t || psr2On g t

/// Link-off PSR state: the pipe's timing generator is stopped.
let deep (g: Gpu) (t: int) = t >= 0 && t < 4 && g.Pm.Psr.[t].Deep

/// The transcoder's timing generator is stopped (no frames, PIPE_FRMCOUNT
/// frozen): link-off PSR.  PSR1 in link standby (EDP_PSR_CTL bit 27) keeps
/// the timing generator running (i915 intel_psr.c: "In standby mode ... the
/// timing generator keeps running the whole time").
let tgStopped (g: Gpu) (t: int) =
    deep g t && not (g.U32(CTL t) &&& ENABLE <> 0u && g.U32(CTL t) &&& LINK_STANDBY <> 0u)

let private log (g: Gpu) (t: int) (s: string) =
    let p = g.Pm
    if p.LogCount < 200 then
        p.LogCount <- p.LogCount + 1
        g.Log("[vfio-fakegpu] i915 psr trans=" + pipeName t + " " + s)

// ------------------------------------------------------------ sink caps

/// The eDP panel's PSR capability (--psr-sink): 0 none, 1 PSR1, 2 PSR2.
let sinkCaps (g: Gpu) =
    match g.Opts.PsrSink with
    | "none" -> 0
    | "psr1" -> 1
    | _ -> 2

/// DPCD bytes of the PSR / ALPM capability and status registers (eDP
/// sink only); None = not a PSR register (Aux answers it).
let dpcd (g: Gpu) (k: DpSink) (a: int) : byte option =
    let caps = sinkCaps g
    if not k.IsEdp || caps = 0 then None
    else
        match a with
        | 0x02E -> Some(if caps >= 2 then 0x01uy else 0uy)            // DP_RECEIVER_ALPM_CAP: ALPM (AUX wake)
        | 0x070 -> Some(if caps >= 2 then 0x03uy else 0x01uy)         // PSR2 with Y coordinate / PSR1
        | 0x071 -> Some(0x0Auy ||| (if caps >= 2 then 0x10uy else 0uy))  // setup 55 us, Y coord required
        | 0x072 | 0x073 | 0x074 -> Some 0uy                            // no SU granularity requirement
        | 0x701 -> Some 0x80uy                                         // DP_EDP_SET_POWER_CAP
        | 0x2006 | 0x2007 | 0x2009 -> Some 0uy                         // error status, ESI, sync latency 0
        | 0x2008 ->
            // DP_PSR_STATUS: follows the source driving the panel.
            if k.Dpcd.[0x170] &&& 1uy = 0uy then Some 0uy
            else
                let src = [ 0 .. 3 ] |> List.tryFind (fun t -> enabled g t)
                match src with
                | Some t ->
                    let s = g.Pm.Psr.[t]
                    if s.Deep then Some 2uy                            // active, display from RFB
                    elif s.ExitDoneNs >= 0L then Some 4uy              // transition to inactive, re-sync
                    elif psr2On g t && s.State = S2_SLEEP then Some 2uy
                    else Some 0uy
                | None -> Some 0uy
        | _ -> None

// ------------------------------------------------------------ interrupts

let private irq (g: Gpu) (t: int) (bits: uint32) =
    // Before TGL, the eDP transcoder and A/B/C share a single bank
    // in that order, with eight bits reserved for each transcoder.
    let legacy = g.Desc.DisplayVer = 9
    let imr = if legacy then 0x64834 else IMR t
    let iir = if legacy then 0x64838 else IIR t
    let shift = if legacy && t < 3 then (t + 1) * 8 else 0
    let latched = ((bits &&& 7u) <<< shift) &&& ~~~(g.U32 imr)
    if latched <> 0u then
        g.Put(iir, g.U32 iir ||| latched)
        if g.U32 DE_MISC_IMR &&& DE_EDP_PSR = 0u then
            g.Put(DE_MISC_IIR, g.U32 DE_MISC_IIR ||| DE_EDP_PSR)
        Irq.updateLine g

// ------------------------------------------------------------ timing

let private tpUs (code: uint32) = match code with 0u -> 500L | 1u -> 100L | 2u -> 2500L | _ -> 0L
let private tp2Us (code: uint32) = match code with 0u -> 500L | 1u -> 100L | 2u -> 2500L | _ -> 50L

/// Exit (wake) latency: link re-training patterns plus the re-sync.
let private exitNs (g: Gpu) (t: int) =
    let us =
        if psr2On g t then tp2Us ((g.U32(PSR2_CTL t) >>> 8) &&& 3u)
        else
            let c = g.U32(CTL t)
            tpUs ((c >>> 4) &&& 3u) + tpUs ((c >>> 8) &&& 3u)
    (us + 100L) * 1000L

let private leaveDeep (g: Gpu) (s: PsrSource) =
    if s.Deep then
        s.PerfBase <- s.PerfBase + (g.CurNs - s.DeepSinceNs) / 1000L
        s.Deep <- false

/// PIPE_MISC (0x70030): PSR_MASK_PIPE_REG_WRITE (21), PSR_MASK_VBLANK_VSYNC_INT (20).
let private pipeMisc (g: Gpu) (t: int) = g.U32(0x70030 + 0x1000 * t)
/// CHICKEN_PIPESL_1 (0x420B0 + 4 pipe): SKL_PSR_MASK_PLANE_FLIP (11).
let private chickenPipesl (g: Gpu) (t: int) = g.U32(0x420B0 + 4 * t)

/// The vblank interrupt is unmasked in IMR and enabled in IER: this blocks
/// PSR (and its enabling exits PSR) unless PIPE_MISC masks it.
let vbiEnabled (g: Gpu) (t: int) =
    g.U32(I915_GEN8_DE_PIPE_IMR t) &&& I915_GEN8_PIPE_VBLANK = 0u
    && g.U32(I915_GEN8_DE_PIPE_IER t) &&& I915_GEN8_PIPE_VBLANK <> 0u
    && pipeMisc g t &&& (1u <<< 20) = 0u

/// Complete exits that are due.
let settle (g: Gpu) =
    for t in 0..3 do
        let s = g.Pm.Psr.[t]
        if s.ExitDoneNs >= 0L && g.CurNs >= s.ExitDoneNs then
            s.ExitDoneNs <- -1L
            s.State <- (if psr2On g t then S2_SLEEP elif psr1On g t then S_IDLE else S_IDLE)
            if not (enabled g t) then s.State <- S_IDLE
            irq g t IRQ_POST_EXIT

/// An exit trigger (`ev` = PSR_EVENT bit, 0 for none).
let trigger (g: Gpu) (t: int) (ev: uint32) (why: string) =
    let s = g.Pm.Psr.[t]
    s.IdleFrames <- 0
    if enabled g t then
        let psr2 = psr2On g t
        let wake = if psr2 then s.Deep else s.State <> S_IDLE && s.ExitDoneNs < 0L
        if wake then
            leaveDeep g s
            s.State <- (if psr2 then S2_TG_ON else S1_SRDOFFACK)
            s.ExitDoneNs <- g.CurNs + exitNs g t
            g.Deferred.Add((s.ExitDoneNs, fun () -> settle g))
            s.Exits <- s.Exits + 1
            if ev <> 0u then g.Put(EVENT t, g.U32(EVENT t) ||| ev)
            log g t ("exit (" + why + ")")

/// Vblank on pipe `t`: idle-frame counting and entry.
let onVblank (g: Gpu) (t: int) =
    settle g
    let s = g.Pm.Psr.[t]
    // PSR2_MAN_TRK_CTL SF_SINGLE_FULL_FRAME is cleared by the HW on the
    // next vblank (i915 _psr_flush_handle).
    let mt = g.U32(MAN_TRK t)
    if mt &&& (1u <<< 14) <> 0u then g.Put(MAN_TRK t, mt &&& ~~~(1u <<< 14))
    if enabled g t then
        if vbiEnabled g t then s.IdleFrames <- 0
        elif s.ExitDoneNs < 0L then s.IdleFrames <- s.IdleFrames + 1
        let psr2 = psr2On g t
        let ctl = if psr2 then g.U32(PSR2_CTL t) else g.U32(CTL t)
        let idle = max 1 (int (ctl &&& 0xFu))
        if not s.Deep && s.ExitDoneNs < 0L && s.IdleFrames > 0 then
            if s.IdleFrames = idle - 2 then irq g t IRQ_PRE_ENTRY
            if psr2 then
                let fbsu = max 1 (int ((ctl >>> 4) &&& 0xFu))
                if s.State = S_IDLE then s.State <- S2_CAPTURE
                if s.State = S2_CAPTURE && s.IdleFrames >= fbsu then s.State <- S2_SLEEP
                if s.State = S2_SLEEP && s.IdleFrames >= idle then
                    s.State <- S2_DEEP_SLEEP
                    s.Deep <- true
                    s.DeepSinceNs <- g.CurNs
                    s.Entries <- s.Entries + 1
                    log g t ("PSR2 deep sleep (entry #" + string s.Entries + ")")
            elif s.IdleFrames >= idle then
                s.State <- S1_SRDENT
                s.Deep <- true
                s.DeepSinceNs <- g.CurNs
                s.Entries <- s.Entries + 1
                log g t ("PSR1 active (entry #" + string s.Entries + ")")

/// DC5/6 entry resets the performance counter (i915: "SKL+ Perf counter is
/// reset to 0 everytime DC state is entered").
let onDcEntry (g: Gpu) =
    for s in g.Pm.Psr do
        s.PerfBase <- 0L
        if s.Deep then s.DeepSinceNs <- g.CurNs

/// Pipe `t` was switched off: the engine stops.
let onPipeOff (g: Gpu) (t: int) =
    let s = g.Pm.Psr.[t]
    leaveDeep g s
    s.State <- S_IDLE
    s.ExitDoneNs <- -1L
    s.IdleFrames <- 0

// ------------------------------------------------------------ registers

let private lintOnce (g: Gpu) (rule: string) (reg: int) (msg: string) =
    if g.Opts.HwLint then Lint.report g rule reg msg

/// PSR register write.  Returns false if `reg` is not a PSR register the
/// model owns (IMR/IIR go through the shared interrupt path).
let write (g: Gpu) (reg: int) (old: uint32) (v: uint32) : bool =
    match regOf reg with
    | None -> false
    | Some(t, off) ->
        let s = g.Pm.Psr.[t]
        match off with
        | 0x800 | 0x900 ->
            g.Put(reg, v)
            let was = old &&& ENABLE <> 0u
            let now = v &&& ENABLE <> 0u
            let psr2 = off = 0x900
            if now && not was then
                s.IdleFrames <- 0
                s.ExitDoneNs <- -1L
                s.State <- S_IDLE
                let cfg = g.Edp.Dpcd.[0x170]
                if cfg &&& 1uy = 0uy then
                    lintOnce g "psr_sink_not_enabled" reg
                        ("PSR" + (if psr2 then "2" else "1") + " enabled on the source while the sink's DP_PSR_EN_CFG is 0x" + cfg.ToString("x2"))
                elif psr2 && cfg &&& 0x40uy = 0uy then
                    lintOnce g "psr2_sink_not_psr2" reg ("PSR2 enabled on the source but DP_PSR_EN_CFG 0x" + cfg.ToString("x2") + " lacks PSR2")
                if (if psr2 then psr1On g t else psr2On g t) then
                    lintOnce g "psr1_psr2_both" reg "PSR1 and PSR2 enabled at once"
                log g t ((if psr2 then "PSR2" else "PSR1") + " enable ctl=0x" + v.ToString("x8"))
            elif was && not now then
                if s.Deep || s.State <> S_IDLE then
                    leaveDeep g s
                    s.State <- (if psr2 then S2_TG_ON else S1_SRDOFFACK)
                    s.ExitDoneNs <- g.CurNs + (if psr2 then tp2Us ((old >>> 8) &&& 3u) else tpUs ((old >>> 4) &&& 3u) + tpUs ((old >>> 8) &&& 3u)) * 1000L + 100000L
                    g.Deferred.Add((s.ExitDoneNs, fun () -> settle g))
                    s.Exits <- s.Exits + 1
                    g.Put(EVENT t, g.U32(EVENT t) ||| (if psr2 then EV_PSR2_DISABLED else EV_PSR_DISABLE))
                s.IdleFrames <- 0
                log g t ((if psr2 then "PSR2" else "PSR1") + " disable")
            true
        | 0x840 | 0x844 | 0x940 -> true                           // read-only status / counter
        | 0x848 -> g.Put(reg, old &&& ~~~v); true                 // PSR_EVENT: W1C
        | 0x910 ->
            g.Put(reg, v)
            // ADL-P selective fetch: a single/continuous full frame or a
            // partial update is an update of the PSR2 frame.
            if v &&& ((1u <<< 31) ||| (1u <<< 14) ||| (1u <<< 13)) <> 0u then s.IdleFrames <- 0
            true
        | _ -> false

/// Live PSR register reads.
let read (g: Gpu) (reg: int) : uint32 option =
    match regOf reg with
    | Some(t, 0x840) ->
        let s = g.Pm.Psr.[t]
        let st = if psr2On g t then S_IDLE else s.State
        let link =
            if st = S1_SRDENT then (if g.U32(CTL t) &&& LINK_STANDBY <> 0u then 2u else 0u)
            else 1u
        Some((st <<< 29) ||| (link <<< 26))
    | Some(t, 0x940) ->
        let s = g.Pm.Psr.[t]
        Some(if psr2On g t || s.ExitDoneNs >= 0L then s.State <<< 28 else 0u)
    | Some(t, 0x844) ->
        let s = g.Pm.Psr.[t]
        let us = s.PerfBase + (if s.Deep then (g.CurNs - s.DeepSinceNs) / 1000L else 0L)
        Some(uint32 us &&& 0xFFFFFFu)
    | _ -> None

/// Exit triggers from writes to other display registers (`reg` already
/// written).  On display 9+: pipe/plane register writes exit PSR unless
/// PIPE_MISC_PSR_MASK_PIPE_REG_WRITE; PLANE_SURF writes unless
/// CHICKEN_PIPESL_1 SKL_PSR_MASK_PLANE_FLIP; CURSURFLIVE (0x700AC) is the
/// pipe register write i915 uses to force an exit/update; vblank interrupt
/// enable exits unless PIPE_MISC_PSR_MASK_VBLANK_VSYNC_INT.  With PSR2
/// active but not in deep sleep, plane updates are sent as selective
/// updates without an exit.
let afterWrite (g: Gpu) (reg: int) (old: uint32) (v: uint32) =
    if reg >= 0x70000 && reg < 0x74000 then
        let t = (reg - 0x70000) / 0x1000
        let o = reg &&& 0xFFF
        if enabled g t && o <> 0x000 && o <> 0x040 && o <> 0x044 then
            let surf = o >= 0x180 && o < 0x580 && (o &&& 0xFF) = 0x9C
            let masked =
                if surf then chickenPipesl g t &&& (1u <<< 11) <> 0u
                else o <> 0x0AC && pipeMisc g t &&& (1u <<< 21) <> 0u
            if not masked then
                let s = g.Pm.Psr.[t]
                if psr2On g t && not s.Deep then s.IdleFrames <- 0          // selective update
                elif o = 0x0AC then trigger g t EV_FRONT_BUFFER_MODIFY "CURSURFLIVE write"
                else trigger g t EV_PIPE_REGISTERS_UPDATE ("pipe register write 0x" + reg.ToString("x"))
    elif reg >= 0x44404 && reg <= 0x44438 && ((reg &&& 0xF) = 4 || (reg &&& 0xF) = 0xC) then
        let t = (reg - 0x44400) / 0x10
        if enabled g t && vbiEnabled g t then
            trigger g t EV_VBI_ENABLE "vblank interrupt enabled"
