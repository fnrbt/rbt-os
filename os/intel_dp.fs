[<AutoOpen>]
module IntelDp

// ============================================================================
// Outputs and DisplayPort (track J2).
//
// Output slots: ADL-S = port A (eDP) + TC1..TC4 (DDI D..G on combo PHYs
// B..E); ADL-P = ports A (eDP) and B (combo PHYs A, B).  Type-C PHY ports
// of ADL-P are not driven yet.
//
// DP: DPCD caps, link configuration choice (lowest rate, then fewest lanes,
// that carries the mode, as intel_dp_compute_link_config; eDP uses its max),
// and link training (intel_dp_link_training.c: clock recovery with adjust
// requests, channel equalisation with TPS2/3/4, fallback on failure).
// ============================================================================

let moSlots () = if mdAdlp = 1 then 6 else 5
let moPortS : int[] = [| 0; 3; 4; 5; 6 |]
let moPortP : int[] = [| 0; 1; 3; 4; 5; 6 |]
let moPort (s: int) = if mdAdlp = 1 then moPortP.[s] else moPortS.[s]
let moPhy (s: int) = s
// ADL-P Type-C slot (TC1..TC4 = slots 2..5): 1 if so.
let moIsTc (s: int) = if mdAdlp = 1 && s >= 2 then 1 else 0
let moTc (s: int) = s - 2
// SDE (PCH) hotplug bit: ADL-S DDI A 16, TC n 23+n; ADL-P DDI A 16, B 17,
// TC n (legacy) 23+n.  (ADL-P DP-alt / TBT: north DE HPD, see intel_hpd.)
let moHpdBit (s: int) = if s = 0 then 16 elif mdAdlp = 1 && s = 1 then 17 elif mdAdlp = 1 then 22 + s else 23 + s
// GMBUS pin: ADL-S A 1, TC n n+8; ADL-P A 1, B 2, TC n n+8.
let moPin (s: int) = if s = 0 then 1 elif mdAdlp = 1 && s = 1 then 2 elif mdAdlp = 1 then 7 + s else 8 + s

// Per-slot state.
let moKind : int[] = Array.zeroCreate 6        // 0 none, 1 DP, 2 HDMI, 3 DVI, 4 eDP
let moPipe : int[] = [| -1; -1; -1; -1; -1; -1 |]
let moPll : int[] = [| -1; -1; -1; -1; -1; -1 |]
let moMode : int[] = [| -1; -1; -1; -1; -1; -1 |]
let moRate : int[] = Array.zeroCreate 6         // DP link rate / HDMI TMDS clock, kHz
let moLanes : int[] = Array.zeroCreate 6
let moLimited : int[] = Array.zeroCreate 6      // RGB limited range (CEA mode)
let moVic : int[] = Array.zeroCreate 6
let moScramble : int[] = Array.zeroCreate 6
// DPCD caps.
let moDpcdRev : int[] = Array.zeroCreate 6
let moMaxRate : int[] = Array.zeroCreate 6
let moMaxLanes : int[] = Array.zeroCreate 6
let moTps3 : int[] = Array.zeroCreate 6
let moTps4 : int[] = Array.zeroCreate 6
let moAuxRdInt : int[] = Array.zeroCreate 6
let moRateSel : int[] = [| -1; -1; -1; -1; -1; -1 |]   // eDP 1.4 rate table index
let moEdpRates : int[] = Array.zeroCreate (6 * 8)
let moTrainFails : int[] = Array.zeroCreate 6

let moIsDp (s: int) = if moKind.[s] = 1 || moKind.[s] = 4 then 1 else 0

let mdPutSlot (s: int) =
    putS "port "
    putc (65 + moPort s)
    if s > 0 && mdAdlp = 0 then
        putS " (TC"
        putd s
        putc 41
    if moIsTc s = 1 then
        putS " (TC"
        putd (s - 1)
        putc 41

// ----------------------------------------------------------------------------
// DPCD caps (DP_DPCD_REV .. DP_TRAINING_AUX_RD_INTERVAL) and eDP rate table.
// ----------------------------------------------------------------------------
let mdRates : int[] = [| 162000; 216000; 243000; 270000; 324000; 432000; 540000; 810000 |]
let mdRateOk (r: int) = if r = 162000 || r = 270000 || r = 540000 || r = 810000 then 1 else 0

let mdReadEdpRates (s: int) (port: int) =
    moRateSel.[s] <- -1
    let n = mdDpcdRead port 0x010 16
    if n = 16 then
        let mutable i = 0
        while i < 8 do
            let v = (mdRx.[1 + 2 * i]) ||| ((mdRx.[2 + 2 * i]) <<< 8)
            moEdpRates.[s * 8 + i] <- v * 20     // 200 kHz units -> kHz/10 symbols
            if v <> 0 then moRateSel.[s] <- i
            i <- i + 1

let mdReadDpcd (s: int) =
    let port = moPort s
    let _ = mdDpcdWrite1 port 0x600 1           // SET_POWER: D0
    let n = mdDpcdRead port 0 15
    if n < 15 then 0
    else
    moDpcdRev.[s] <- mdRx.[1]
    let bw = mdRx.[2]
    moMaxRate.[s] <- if bw >= 0x1E then 810000 elif bw >= 0x14 then 540000 elif bw >= 0x0A then 270000 else 162000
    moMaxLanes.[s] <- gpuMax 1 (mdRx.[3] &&& 0x1F)
    if moIsTc s = 1 then moMaxLanes.[s] <- gpuMin moMaxLanes.[s] tcLanes.[moTc s]
    moTps3.[s] <- (mdRx.[3] >>> 6) &&& 1
    moTps4.[s] <- (mdRx.[4] >>> 7) &&& 1
    moAuxRdInt.[s] <- mdRx.[15] &&& 0x7F
    if s = 0 && moDpcdRev.[s] >= 0x13 then mdReadEdpRates s port
    1

let mdLogDpcd (s: int) =
    putS "[MODESET] "
    mdPutSlot s
    putS " DPCD rev "
    putx8 moDpcdRev.[s]
    putS " max "
    putd moMaxRate.[s]
    putS "kHz x"
    putd moMaxLanes.[s]
    if moTps3.[s] = 1 then putS " TPS3" else putS ""
    if moTps4.[s] = 1 then putS " TPS4" else putS ""
    if moRateSel.[s] >= 0 then
        putS " eDP rates up to "
        putd moEdpRates.[s * 8 + moRateSel.[s]]
    nl ()

// Platform cap on combo PHY DP: HBR3 (ADL-S/ADL-P combo ports).
let mdSinkMaxRate (s: int) =
    let r = moMaxRate.[s]
    if moRateSel.[s] >= 0 then gpuMax r (moEdpRates.[s * 8 + moRateSel.[s]]) else r

// Link config for pixel clock `clk` at 24 bpp.  Returns 1 if one fits.
let mdFits (clk: int) (rate: int) (lanes: int) = if clk * 3 <= rate * lanes then 1 else 0

let mdPickLink (s: int) (clk: int) (maxRate: int) (maxLanes: int) =
    moRate.[s] <- 0
    moLanes.[s] <- 0
    if moKind.[s] = 4 then
        if mdFits clk maxRate maxLanes = 1 then
            moRate.[s] <- maxRate
            moLanes.[s] <- maxLanes
    else
        let mutable i = 0
        while i < mdRates.Length do
            let r = mdRates.[i]
            if moRate.[s] = 0 && r <= maxRate && mdRateOk r = 1 then
                let mutable l = 1
                while l <= maxLanes do
                    if moRate.[s] = 0 && mdFits clk r l = 1 then
                        moRate.[s] <- r
                        moLanes.[s] <- l
                    l <- l * 2
            i <- i + 1
    if moRate.[s] > 0 then 1 else 0

// ----------------------------------------------------------------------------
// Transcoder-side DP registers (transcoder = pipe here).
// ----------------------------------------------------------------------------
let mdRegTpCtl (t: int) = 0x60540 + t * 0x1000
let mdRegTpStatus (t: int) = 0x60544 + t * 0x1000
let mdRegDdiBuf (port: int) = 0x64000 + port * 0x100
let tpEnable = 1 <<< 31
let tpEnhanced = 1 <<< 18

let mdTpCtl (t: int) (pat: int) = intelWr (mdRegTpCtl t) (tpEnable ||| tpEnhanced ||| (pat <<< 8))

// Current drive settings (same on all lanes).
let mutable mdVs = 0
let mutable mdPe = 0

let mdLaneSet () =
    let v = mdVs ||| (mdPe <<< 3)
    let v2 = if mdVs = 3 then v ||| 4 else v
    if mdPe = 3 then v2 ||| 0x20 else v2

let mdApplyLevels (s: int) =
    mdSetLevels (moPhy s) 0 (if moKind.[s] = 4 then 1 else 0) moRate.[s] moLanes.[s] (mdDpLevel mdVs mdPe)

// TRAINING_PATTERN_SET plus TRAINING_LANEx_SET in one write.
let mdWritePattern (s: int) (pat: int) =
    mdTx.[4] <- pat
    let mutable l = 0
    while l < 4 do
        mdTx.[5 + l] <- if l < moLanes.[s] then mdLaneSet () else 0
        l <- l + 1
    mdDpcdWrite (moPort s) 0x102 (1 + moLanes.[s])

let mdWriteLaneSet (s: int) =
    let mutable l = 0
    while l < moLanes.[s] do
        mdTx.[4 + l] <- mdLaneSet ()
        l <- l + 1
    mdDpcdWrite (moPort s) 0x103 moLanes.[s]

// LANE0_1_STATUS .. ADJUST_REQUEST_LANE2_3 (0x202..0x207) into mdSt.
let mdSt : int[] = Array.zeroCreate 6
let mdReadStatus (s: int) =
    let n = mdDpcdRead (moPort s) 0x202 6
    let mutable i = 0
    while i < 6 do
        mdSt.[i] <- if n = 6 then mdRx.[1 + i] else 0
        i <- i + 1
    n

let mdLaneStatus (l: int) = (mdSt.[l / 2] >>> (4 * (l % 2))) &&& 0xF

let mdAllLanes (s: int) (mask: int) =
    let mutable ok = 1
    let mutable l = 0
    while l < moLanes.[s] do
        if (mdLaneStatus l) &&& mask <> mask then ok <- 0
        l <- l + 1
    ok

let mdCrDone (s: int) = mdAllLanes s 1
let mdEqDone (s: int) = if mdAllLanes s 7 = 1 && (mdSt.[2] &&& 1) = 1 then 1 else 0

// Highest requested swing / pre-emphasis over the active lanes (the PHY has
// one setting for all lanes, as intel_dp_get_adjust_train).
let mdAdjust (s: int) =
    let mutable vs = 0
    let mutable pe = 0
    let mutable l = 0
    while l < moLanes.[s] do
        let a = (mdSt.[4 + l / 2] >>> (4 * (l % 2))) &&& 0xF
        vs <- gpuMax vs (a &&& 3)
        pe <- gpuMax pe ((a >>> 2) &&& 3)
        l <- l + 1
    // pre-emphasis limit by swing level (vswing + preemph <= 3)
    mdVs <- vs
    mdPe <- gpuMin pe (3 - vs)

let mdCrDelay (s: int) = delayUs 100
let mdEqDelay (s: int) =
    let i = moAuxRdInt.[s]
    delayUs (if i = 0 then 400 else gpuMin 16000 (i * 4000))

// Clock recovery: TPS1, up to 10 rounds, give up after 5 at the same swing
// or when max swing is requested and not met.
let mdTrainCr (s: int) =
    let t = moPipe.[s]
    mdVs <- 0
    mdPe <- 0
    mdApplyLevels s
    mdTpCtl t 0
    let _ = mdWritePattern s 0x21
    let mutable ok = 0
    let mutable tries = 0
    let mutable same = 0
    while ok = 0 && tries < 10 && same < 5 do
        mdCrDelay s
        let _ = mdReadStatus s
        if mdCrDone s = 1 then ok <- 1
        else
            let oldVs = mdVs
            mdAdjust s
            if mdVs = oldVs then same <- same + 1 else same <- 0
            mdApplyLevels s
            let _ = mdWriteLaneSet s
            ()
        tries <- tries + 1
    ok

// EQ pattern: TPS4 for HBR3 if supported, else TPS3 if supported, else TPS2
// (intel_dp_training_pattern).  DPCD value, DP_TP_CTL pattern code.
let mdEqPatDpcd (s: int) =
    if moTps4.[s] = 1 && moRate.[s] >= 810000 then 0x07
    elif moTps3.[s] = 1 then 0x23
    else 0x22
let mdEqPatTp (s: int) =
    if moTps4.[s] = 1 && moRate.[s] >= 810000 then 5
    elif moTps3.[s] = 1 then 4
    else 1

let mdTrainEq (s: int) =
    let t = moPipe.[s]
    mdTpCtl t (mdEqPatTp s)
    let _ = mdWritePattern s (mdEqPatDpcd s)
    let mutable ok = 0
    let mutable lost = 0
    let mutable tries = 0
    while ok = 0 && lost = 0 && tries < 5 do
        mdEqDelay s
        let _ = mdReadStatus s
        if mdCrDone s = 0 then lost <- 1
        elif mdEqDone s = 1 then ok <- 1
        else
            mdAdjust s
            mdApplyLevels s
            let _ = mdWriteLaneSet s
            ()
        tries <- tries + 1
    ok

// End of training: pattern off in the sink, idle then normal in the source.
let mdTrainEnd (s: int) =
    let t = moPipe.[s]
    let _ = mdDpcdWrite1 (moPort s) 0x102 0
    mdTpCtl t 2
    let _ = mdWait (mdRegTpStatus t) (1 <<< 25) (1 <<< 25) 1000
    mdTpCtl t 3

// LINK_BW_SET / LANE_COUNT_SET (or eDP LINK_RATE_SET), downspread off,
// 8b/10b channel coding.
let mdLinkConfig (s: int) =
    let port = moPort s
    mdTx.[4] <- 0
    mdTx.[5] <- 1
    let _ = mdDpcdWrite port 0x107 2
    if moRateSel.[s] >= 0 && moKind.[s] = 4 then
        let _ = mdDpcdWrite1 port 0x101 (moLanes.[s] ||| 0x80)
        let mutable sel = 0
        let mutable i = 0
        while i < 8 do
            if moEdpRates.[s * 8 + i] = moRate.[s] then sel <- i
            i <- i + 1
        let _ = mdDpcdWrite1 port 0x115 sel
        ()
    else
        mdTx.[4] <- moRate.[s] / 27000
        mdTx.[5] <- moLanes.[s] ||| 0x80
        let _ = mdDpcdWrite port 0x100 2
        ()

let mdLogTrain (s: int) (ok: int) =
    putS "[MODESET] "
    mdPutSlot s
    putS " link training "
    putd moRate.[s]
    putS "kHz x"
    putd moLanes.[s]
    if ok = 1 then putS " OK" else putS " FAILED"
    putS " vswing "
    putd mdVs
    putS " pre-emph "
    putd mdPe
    nl ()

// One attempt with the current moRate/moLanes; the DDI buffer is enabled by
// the caller (mdDdiBufOn) before this.
let mdTrainOnce (s: int) =
    mdLinkConfig s
    let cr = mdTrainCr s
    let eq = if cr = 1 then mdTrainEq s else 0
    mdLogTrain s eq
    eq
