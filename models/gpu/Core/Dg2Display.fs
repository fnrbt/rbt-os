/// DG2 (XE_HPD) display clocking as the hardware enforces it.  Only reached
/// when g.Desc.IsDgfx (hooks in Engine.fs); the ADL paths never see it.
///
///  * Pixel clock.  A transcoder runs off the PLL of the PHY its
///    TRANS_CLK_SEL names (display 12+: TGL_TRANS_CLK_SEL_PORT(phy) =
///    (phy + 1) << 28, 0 = disabled; on DG2 that PHY's MPLLB, enabled
///    through DG2_PLL_ENABLE / MG_PLL_ENABLE(0), Dg2.fs).  With no clock
///    selected, or the selected PHY's PLL not enabled and locked, the timing
///    generator does not run: no vblanks, no frame counter (i915 then sees
///    vblank waits time out).  TRANS_CLK_SEL naming a PHY other than the
///    one behind the transcoder's DDI (TRANS_DDI_FUNC_CTL port select) is
///    flagged by HWLINT trans_clk_sel_mismatch.
///  * CDCLK.  The effective CDCLK is derived like bxt_get_cdclk: the DE PLL
///    VCO (BXT_DE_PLL_ENABLE ratio x 38.4 MHz reference on DG2; bypass =
///    ref/2 when the PLL is not locked), the CD2X divider (CDCLK_CTL
///    23:22), and the CDCLK_SQUASH_CTL waveform when squashing is enabled
///    (hweight(waveform) / window size).  The display engine fetches two
///    pixels per CDCLK, so a pipe whose pixel rate exceeds 2 x CDCLK
///    underruns: GEN8_PIPE_FIFO_UNDERRUN in its DE pipe IIR, plus HWLINT
///    cdclk_too_low.
module FakeGpu.Dg2Display

open System.Collections.Generic
open System.Runtime.CompilerServices
open FakeGpu.Regs

let PLL_ENABLE = 1u <<< 31
let PLL_LOCK = 1u <<< 30

/// (enum phy, PLL enable register): DG2_PLL_ENABLE(phy) for PHY A..D,
/// MG_PLL_ENABLE(0) for any later PHY (TC1 = PHY F) (intel_mpllb_enable).
let pllEnable = [| 0, 0x46010; 1, 0x46014; 2, 0x46018; 3, 0x4601C; 5, 0x46030 |]

let pllLocked (g: Gpu) (phy: int) =
    match pllEnable |> Array.tryFind (fun (p, _) -> p = phy) with
    | Some(_, r) -> g.U32 r &&& (PLL_ENABLE ||| PLL_LOCK) = (PLL_ENABLE ||| PLL_LOCK)
    | None -> false

/// DP symbol clock from the Synopsys MPLLB fields, as in i915's
/// intel_mpllb_calc_port_clock (100 MHz reference).
let dpClockKHz (g: Gpu) (phy: int) =
    if not (pllLocked g phy) then 0
    else
        let bas = 0x168000 + 0x1000 * phy
        let div2 = g.U32(bas + 0x1C)
        let refDiv = int ((div2 >>> 12) &&& 7u)
        let frac1 = g.U32(bas + 8)
        let fracEn = frac1 &&& (1u <<< 31) <> 0u
        let den = if fracEn then int64 (frac1 &&& 0xFFFFu) else 1L
        if refDiv = 0 || den = 0L then 0
        else
            let refKHz = 100000L >>> (refDiv - 1)
            let mult = int64 (div2 &&& 0xFFFu) / 2L + 16L
            let frac2 = if fracEn then g.U32(bas + 0xC) else 0u
            let quot = int64 (frac2 &&& 0xFFFFu)
            let rem = int64 (frac2 >>> 16)
            let txDiv = int ((g.U32(bas + 4) >>> 5) &&& 7u)
            let divisor = 10L <<< (txDiv + 16)
            let num = refKHz * ((mult <<< 16) + quot) + (refKHz * rem + den / 2L) / den
            int ((num + divisor / 2L) / divisor)

let TRANS_CLK_SEL (trans: int) = 0x46140 + 4 * trans

/// Enum phy whose PLL clocks transcoder `trans`; None = clock disabled.
let clkSelPhy (g: Gpu) (trans: int) =
    let v = (g.U32(TRANS_CLK_SEL trans) >>> 28) &&& 0xFu
    if v = 0u then None else Some(int v - 1)

/// Enum phy behind the DDI transcoder `trans` drives (TGL_TRANS_DDI_SELECT_PORT
/// = (port + 1) << 27), if it is a SNPS PHY of this platform.
let private ddiPhy (g: Gpu) (trans: int) =
    let sel = int ((g.U32(I915_TRANS_DDI_FUNC_CTL trans) >>> 27) &&& 0xFu)
    if sel = 0 then None
    else
        match Platform.phyOfPort g.Desc (sel - 1) with
        | Platform.Snps phy -> Some phy
        | _ -> None

let private hasClock (g: Gpu) (pipe: int) =
    match clkSelPhy g pipe with
    | Some phy -> Array.contains (Platform.Snps phy) g.Desc.Ports && pllLocked g phy
    | None -> false

// Clock state last seen per pipe, to catch the clock-on edge.
let private lastClocked = ConditionalWeakTable<Gpu, bool[]>()
let private seen (g: Gpu) = lastClocked.GetValue(g, fun _ -> Array.zeroCreate 4)

/// The transcoder of `pipe` (DG2: transcoders A..D = pipes A..D) has a
/// running pixel clock.  Always true on an iGPU (not modelled there).
/// When the clock of an enabled pipe comes on (TRANS_CLK_SEL / PLL
/// programmed after TRANSCONF), the timing generator starts there: the
/// next vblank is one frame boundary after that instant.  Frames that
/// elapsed without a clock never happened, so none are replayed.
let pipeClocked (g: Gpu) (pipe: int) =
    if not g.Desc.IsDgfx then true
    else
        let c = hasClock g pipe
        let last = seen g
        if c && not last.[pipe] then
            let ps = g.Pipes.[pipe]
            if ps.Enabled then
                ps.T0 <- g.CurNs - int64 (System.Math.Ceiling(ps.FrameNs * float ps.VblanksDone))
        last.[pipe] <- c
        c

/// Effective CDCLK in kHz (bxt_get_cdclk with the DG2 38.4 MHz reference).
let cdclkKHz (g: Gpu) =
    let refKHz = 38400
    let pll = g.U32 I915_CDCLK_PLL_ENABLE
    if pll &&& PLL_LOCK = 0u then refKHz / 2
    else
        let vco = int (pll &&& 0xFFu) * refKHz
        let div = match (g.U32 0x46000 >>> 22) &&& 3u with 0u -> 2 | 1u -> 3 | 2u -> 4 | _ -> 8
        let sq = g.U32 0x46008
        if sq &&& (1u <<< 31) <> 0u then
            let size = int ((sq >>> 24) &&& 0xFu) + 1
            let wave = (sq &&& 0xFFFFu) >>> (16 - size)
            (System.Numerics.BitOperations.PopCount wave * vco + size * div / 2) / (size * div)
        else (vco + div / 2) / div

// Lint once per pipe enable.
let private flagged = ConditionalWeakTable<Gpu, HashSet<string>>()
let private once (g: Gpu) (key: string) = flagged.GetOrCreateValue(g).Add key

/// TRANSCONF enable on a DG2: report a transcoder without a pixel clock.
let onPipeEnable (g: Gpu) (pipe: int) =
    if g.Desc.IsDgfx then
        let set = flagged.GetOrCreateValue g
        set.RemoveWhere(fun k -> k.EndsWith(":" + string pipe)) |> ignore
        (seen g).[pipe] <- hasClock g pipe     // Timing.enable just started it now
        if g.Opts.HwLint then
            let name = string (char (int 'A' + pipe))
            match clkSelPhy g pipe with
            | None ->
                Lint.report g "pipe_no_pixel_clock" (TRANS_CLK_SEL pipe) $"transcoder {name} enabled with TRANS_CLK_SEL disabled: the pipe gets no pixel clock"
            | Some phy when not (Array.contains (Platform.Snps phy) g.Desc.Ports) ->
                Lint.report g "pipe_no_pixel_clock" (TRANS_CLK_SEL pipe) $"transcoder {name} TRANS_CLK_SEL names PHY {char (int 'A' + phy)}, which this platform does not have"
            | Some phy ->
                if not (pllLocked g phy) then
                    Lint.report g "pipe_no_pixel_clock" (TRANS_CLK_SEL pipe) $"transcoder {name} enabled while the PHY {char (int 'A' + phy)} PLL is not enabled and locked"
                match ddiPhy g pipe with
                | Some d when d <> phy ->
                    Lint.report g "trans_clk_sel_mismatch" (TRANS_CLK_SEL pipe)
                        $"transcoder {name} clocked from PHY {char (int 'A' + phy)} but drives the DDI on PHY {char (int 'A' + d)}"
                | _ -> ()

/// A vblank on a DG2 pipe: a pixel rate above what CDCLK can fetch underruns.
let onVblank (g: Gpu) (pipe: int) =
    if g.Desc.IsDgfx then
        match Timing.pixelClockKHz g pipe with
        | Some khz ->
            let cd = cdclkKHz g
            if khz > 2.0 * float cd then
                Irq.pipeEvent g pipe (1u <<< 31) |> ignore           // GEN8_PIPE_FIFO_UNDERRUN
                if g.Opts.HwLint && once g ("cdclk:" + string pipe) then
                    Lint.report g "cdclk_too_low" 0x46008
                        $"pipe {char (int 'A' + pipe)} pixel rate {khz:F0} kHz needs CDCLK >= {khz / 2.0:F0} kHz, effective CDCLK {cd} kHz (PLL 0x{g.U32 I915_CDCLK_PLL_ENABLE:x8}, CDCLK_CTL 0x{g.U32 0x46000:x8}, SQUASH 0x{g.U32 0x46008:x8}): FIFO underrun"
        | None -> ()
