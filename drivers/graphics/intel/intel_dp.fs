[<AutoOpen>]
module IntelDp

module D = IntelDisplayWire

// ============================================================================
// Outputs and DisplayPort (track J2).
//
// Output slots: per platform in the device info (port, PHY type, HPD,
// GMBUS pin); see intel_platforms.fs.
//
// DP: DPCD caps, link configuration choice (lowest rate, then fewest lanes,
// that carries the mode, as intel_dp_compute_link_config; eDP uses its max),
// and link training (intel_dp_link_training.c: clock recovery with adjust
// requests, channel equalisation with TPS2/3/4, fallback on failure).
// ============================================================================

// Output slots come from the device info (intel_info.fs / intel_platforms.fs).
let moSlots () = (mdI ()).Ports.Length
let moPort (s: int) = (mdPt s).Port
let moPhy (s: int) = (mdPt s).Phy
// Type-C port (TC subsystem: FIA, PHY ownership, TC-cold): 1 if so.
let moIsTc (s: int) = if (mdPt s).Tc >= 0 then 1 else 0
let moTc (s: int) = (mdPt s).Tc
// SDE (PCH) hotplug bit.  (Type-C DP-alt / TBT: north DE HPD, intel_hpd.)
let moHpdBit (s: int) = (mdPt s).SdeBit
let moPin (s: int) =
    if mdPchIsCnp = 1 && (mdI ()).DisplayVer < 10 then
        IntelScanout.sklGmbusPin true (moPort s)
    else (mdPt s).GmbusPin

// Per-slot state.
let moKind : int[] = Array.zeroCreate 8        // 0 none, 1 DP, 2 HDMI, 3 DVI, 4 eDP
let moPipe : int[] = [| -1; -1; -1; -1; -1; -1; -1; -1 |]
let moPll : int[] = [| -1; -1; -1; -1; -1; -1; -1; -1 |]
let moMode : int[] = [| -1; -1; -1; -1; -1; -1; -1; -1 |]
let moRate : int[] = Array.zeroCreate 8
let moLanes : int[] = Array.zeroCreate 8
let moLimited : int[] = Array.zeroCreate 8
let moVic : int[] = Array.zeroCreate 8
let moScramble : int[] = Array.zeroCreate 8
// DPCD caps.
let moDpcdRev : int[] = Array.zeroCreate 8
let moMaxRate : int[] = Array.zeroCreate 8
let moMaxLanes : int[] = Array.zeroCreate 8
let moTps3 : int[] = Array.zeroCreate 8
let moTps4 : int[] = Array.zeroCreate 8
let moAuxRdInt : int[] = Array.zeroCreate 8
let moRateSel : int[] = [| -1; -1; -1; -1; -1; -1; -1; -1 |]
let moEdpRates : int[] = Array.zeroCreate (8 * 8)
let moTrainFails : int[] = Array.zeroCreate 8

let moIsDp (s: int) = if s >= 0 && s < moKind.Length && (moKind.[s] = 1 || moKind.[s] = 4) then 1 else 0

let mdPutSlot (s: int) =
    putS "port "
    putc (65 + moPort s)
    let l = (mdPt s).Label
    if l > 0 then
        putS " (TC"
        putd l
        putc 41

// ----------------------------------------------------------------------------
// DPCD caps (DP_DPCD_REV .. DP_TRAINING_AUX_RD_INTERVAL) and eDP rate table.
// ----------------------------------------------------------------------------
let mdRateOk (r: int) = if r = 162000 || r = 270000 || r = 540000 || r = 810000 then 1 else 0

let private mdClearDpcd (s: int) =
    moDpcdRev.[s] <- 0
    moMaxRate.[s] <- 0
    moMaxLanes.[s] <- 0
    moTps3.[s] <- 0
    moTps4.[s] <- 0
    moAuxRdInt.[s] <- 0
    moRateSel.[s] <- -1

let mdReadEdpRates (s: int) (port: int) =
    if s >= 0 && s < moRateSel.Length then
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
    if s < 0 || s >= moRateSel.Length then 0
    else
    let port = moPort s
    let _ = mdDpcdWrite1 port 0x600 1           // SET_POWER: D0
    let n = mdDpcdRead port 0 15
    if n < 15 then
        mdClearDpcd s
        0
    else
    let maxLanes =
        let l0 = gpuMax 1 (gpuMin 4 (mdRx.[3] &&& 0x1F))
        let l1 =
            if (mdI ()).DisplayVer < 11 && port = 0 then
                let aCtl = intelRd (0x64000 * 1<regoff>)
                gpuMin l0 (IntelScanout.sklDdiAPortMaxLanes (mdI ()).DisplayVer port aCtl)
            else l0
        let tc = moTc s
        if moIsTc s = 1 && tc >= 0 && tc < tcLanes.Length then gpuMin l1 tcLanes.[tc] else l1
    if maxLanes < 1 then
        mdClearDpcd s
        0
    else
    moDpcdRev.[s] <- mdRx.[1]
    let bw = mdRx.[2]
    moMaxLanes.[s] <- maxLanes
    moTps3.[s] <- (mdRx.[3] >>> 6) &&& 1
    moTps4.[s] <- (mdRx.[4] >>> 7) &&& 1
    // HBR3 requires TPS4 (i915 max_dprx_rate); don't train it with TPS3
    // if a sink advertises the HBR3 rate but omits TPS4.
    moMaxRate.[s] <- if bw >= 0x1E && moTps4.[s] = 1 then 810000 elif bw >= 0x14 then 540000 elif bw >= 0x0A then 270000 else 162000
    moAuxRdInt.[s] <- mdRx.[15] &&& 0x7F
    moRateSel.[s] <- -1
    if s = 0 && (mdI ()).HasEdp = 1 && moDpcdRev.[s] >= 0x13 then mdReadEdpRates s port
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

// Platform cap on combo PHY DP: HBR3 (ADL-S/ADL-P combo ports), HBR2 (Gen9 SKL/KBL/CFL/WHL/CML).
let mdSinkMaxRate (s: int) =
    if s < 0 || s >= moMaxRate.Length then 0
    else
    let r = moMaxRate.[s]
    let sel = moRateSel.[s]
    let r = if sel >= 0 && sel < 8 then gpuMax r (moEdpRates.[s * 8 + sel]) else r
    if mdHas featSklDpll = 1 then gpuMin r 540000 else r

// Only publish a complete link tuple within the receiver's capabilities.
let mdAcceptLink s maxRate maxLanes tuple =
    let rate = D.rateOf tuple
    let lanes = D.lanesOf tuple
    if rate <= 0 || rate > maxRate || lanes > maxLanes || (lanes <> 1 && lanes <> 2 && lanes <> 4) ||
       (moKind.[s] <> 4 && mdRateOk rate = 0) then 0
    else
        moRate.[s] <- rate
        moLanes.[s] <- lanes
        1

let private mdSelectLink s clk limit width op previousCode previousLanes =
    if clk <= 0 || clk > 0xfffff || limit <= 0 || limit > 0x1fffff || width < 1 || width > 4 ||
       previousCode < 0 || previousCode > 63 || previousLanes < 0 || previousLanes > 4 then 0
    else
        let request = D.linkRequest clk limit width previousCode previousLanes
        mdAcceptLink s limit width (int (IntelDisplayHost.call op s request))

let mdPickSstLinkAfter (s: int) (clk: int) (maxRate: int) (maxLanes: int) (rate: int) (lanes: int) =
    if s < 0 || s >= moRate.Length then 0
    else mdSelectLink s clk maxRate maxLanes D.sst (rate / 27000) lanes

let mdPickLink (s: int) (clk: int) (maxRate: int) (maxLanes: int) =
    if s < 0 || s >= moKind.Length then 0
    else mdSelectLink s clk maxRate maxLanes (if moKind.[s] = 4 then D.edp else D.sst) 0 0

let mdPickEdpFallback s clk =
    mdSelectLink s clk moRate.[s] moLanes.[s] D.edpFallback 0 0

// ----------------------------------------------------------------------------
// DisplayPort transport & DDI buffer registers:
//   DisplayVer < 12 (SKL/KBL/CFL/WHL/CML/ICL): DP_TP_* per-port (0x64040/4 + port * 0x100).
//   DisplayVer >= 12 (TGL/ADL/DG2): DP_TP_* per-transcoder (0x60540/4 + t * 0x1000).
// ----------------------------------------------------------------------------
let mdRegTpCtl (port: int) (t: int) = IntelScanout.dpTpCtlReg (mdI ()).DisplayVer port t
let mdRegTpStatus (port: int) (t: int) = IntelScanout.dpTpStatusReg (mdI ()).DisplayVer port t
let mdRegDdiBuf (port: int) = IntelScanout.ddiBufOff (mdI ()).DisplayVer port
let tpEnable = 1 <<< 31
let tpEnhanced = 1 <<< 18

let mdTpCtl (port: int) (t: int) (pat: int) =
    let r = mdRegTpCtl port t
    if r >= 0 then intelWr (r * 1<regoff>) (tpEnable ||| tpEnhanced ||| (pat <<< 8))

// Current drive settings (same on all lanes).
let mutable mdVs = 0
let mutable mdPe = 0

let mdLaneSet () =
    let v = mdVs ||| (mdPe <<< 3)
    let v2 = if mdVs = 3 then v ||| 4 else v
    if mdPe = 3 then v2 ||| 0x20 else v2

let mdApplyLevels (s: int) =
    mdSetLevels s 0 (if moKind.[s] = 4 then 1 else 0) moRate.[s] moLanes.[s] (mdDpLevel mdVs mdPe)

// TRAINING_PATTERN_SET plus TRAINING_LANEx_SET in one write.
let mdWritePattern (s: int) (pat: int) =
    if s < 0 || s >= moLanes.Length || moLanes.[s] < 1 || moLanes.[s] > 4 then -1
    else
    mdTx.[4] <- pat
    let mutable l = 0
    while l < 4 do
        mdTx.[5 + l] <- if l < moLanes.[s] then mdLaneSet () else 0
        l <- l + 1
    mdDpcdWrite (moPort s) 0x102 (1 + moLanes.[s])

let mdWriteLaneSet (s: int) =
    if s < 0 || s >= moLanes.Length || moLanes.[s] < 1 || moLanes.[s] > 4 then -1
    else
    let mutable l = 0
    while l < moLanes.[s] do
        mdTx.[4 + l] <- mdLaneSet ()
        l <- l + 1
    mdDpcdWrite (moPort s) 0x103 moLanes.[s]

// LANE0_1_STATUS .. ADJUST_REQUEST_LANE2_3 in one AUX transaction.
let private mdObservation s =
    if s < 0 || s >= moSlots () || mdDpcdRead (moPort s) 0x202 6 <> 6 then -1L
    else D.observation mdRx.[1] mdRx.[2] mdRx.[3] mdRx.[5] mdRx.[6]

let private mdHealth = Array.zeroCreate<int> 8
let mdReadStatus (s: int) =
    let obs = mdObservation s
    if obs < 0L then
        if s >= 0 && s < mdHealth.Length then mdHealth.[s] <- 0
        -1
    else
        mdHealth.[s] <- int (IntelDisplayHost.call D.status s (obs ||| (int64 moLanes.[s] <<< 40)))
        6

let mdCrDone (s: int) = if s < 0 || s >= mdHealth.Length then 0 else mdHealth.[s] &&& 1
let mdEqDone (s: int) = if s < 0 || s >= mdHealth.Length then 0 else (mdHealth.[s] >>> 1) &&& 1

let mdCrDelay (s: int) = delayUs 100
let mdEqDelay (s: int) =
    let i = moAuxRdInt.[s]
    delayUs (if i = 0 then 400 else gpuMin 16000 (i * 4000))

// The provider advances CR/EQ once per complete AUX sample. The host owns
// delays, PHY writes and transport failures. Bound even a faulty provider.
let private mdTrain (s: int) =
    let t = moPipe.[s]
    let lanes = moLanes.[s]
    let request = D.training moRate.[s] lanes moDpcdRev.[s] moTps3.[s] moTps4.[s]
    let mutable pending = IntelDisplayHost.call D.train s request = int64 D.adjust
    let mutable eq = false
    let mutable ok = 0
    let mutable samples = 0
    if pending then
        mdVs <- 0
        mdPe <- 0
        mdApplyLevels s
        mdTpCtl (moPort s) t 0
        pending <- mdWritePattern s 0x21 = 1 + lanes
    while pending && samples < 85 do
        if eq then mdEqDelay s else mdCrDelay s
        let obs = mdObservation s
        let step = if obs < 0L then 0 else int (IntelDisplayHost.call D.sample s obs)
        let action = D.actionOf step
        if action = D.adjust && D.swingOf step + D.emphasisOf step <= 3 then
            mdVs <- D.swingOf step
            mdPe <- D.emphasisOf step
            mdApplyLevels s
            pending <- mdWriteLaneSet s = lanes
        elif action = D.equalize && not eq then
            let source = D.sourceOf step
            let pattern = D.patternOf step
            pending <- (source = 1 && pattern = 0x22) || (source = 4 && pattern = 0x23) || (source = 5 && pattern = 7)
            if pending then
                eq <- true
                mdTpCtl (moPort s) t source
                pending <- mdWritePattern s pattern = 1 + lanes
        else
            if action = D.trained && eq then ok <- 1
            pending <- false
        samples <- samples + 1
    ok

// End of training: pattern off in the sink, idle then normal in the source.
let private mdTrainEnd (s: int) (trained: int) =
    let t = moPipe.[s]
    let port = moPort s
    let stopped = mdDpcdWrite1 port 0x102 0
    if trained = 0 || stopped <> 1 then 0
    else
        mdTpCtl port t 2
        let tpSt = mdRegTpStatus port t
        let idle = if tpSt >= 0 then mdWait tpSt (1 <<< 25) (1 <<< 25) 2000 else 0
        if idle = 0 then 0
        else
            mdTpCtl port t 3
            if mdReadStatus s = 6 && mdCrDone s = 1 && mdEqDone s = 1 then 1 else 0

// LINK_BW_SET / LANE_COUNT_SET (or eDP LINK_RATE_SET), downspread off,
// 8b/10b channel coding.
let mdLinkConfig (s: int) =
    if s < 0 || s >= moRateSel.Length || moRate.[s] <= 0 || moLanes.[s] < 1 || moLanes.[s] > 4 then 0
    else
    let port = moPort s
    let mutable sel = -1
    if moRateSel.[s] >= 0 && moKind.[s] = 4 then
        let mutable i = 0
        while i < 8 do
            if moEdpRates.[s * 8 + i] = moRate.[s] then sel <- i
            i <- i + 1
    if sel < 0 && mdRateOk moRate.[s] = 0 then 0
    else
    mdTx.[4] <- 0
    mdTx.[5] <- 1
    if mdDpcdWrite port 0x107 2 <> 2 then 0
    elif sel >= 0 then
        if mdDpcdWrite1 port 0x101 (moLanes.[s] ||| 0x80) = 1 && mdDpcdWrite1 port 0x115 sel = 1 then 1 else 0
    else
        mdTx.[4] <- moRate.[s] / 27000
        mdTx.[5] <- moLanes.[s] ||| 0x80
        if mdDpcdWrite port 0x100 2 = 2 then 1 else 0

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
    if s < 0 || s >= moLanes.Length || moPipe.[s] < 0 || moLanes.[s] < 1 || moLanes.[s] > 4 then 0
    else
    let ok =
        if mdLinkConfig s = 0 then 0
        else mdTrainEnd s (mdTrain s)
    mdLogTrain s ok
    ok

// ----------------------------------------------------------------------------
// eDP AUX/DPCD backlight control (0x701..0x704 caps, 0x720..0x723 control).
// Guarded by VBT Block 43 vbtBlcIsAux and negative/short AUX reply checks so
// existing PCH PWM paths remain untouched.
// ----------------------------------------------------------------------------
let mdEdpAuxBlcProbe (s: int) =
    intelAuxBlcReady <- 0
    intelAuxBlcLsb <- 0
    intelAuxBlcEn <- 0
    intelAuxBlcMax <- 0
    intelAuxBlcFreqAuxCap <- 0
    intelAuxBlcDynCap <- 0
    intelAuxBlcVblankCap <- 0
    intelAuxBlcHybrid <- 0
    intelAuxBlcFreqSet <- 0
    intelAuxBlcPwmPn <- 0
    if s < 0 || s >= moSlots () || moKind.[s] <> 4 || not (IntelScanout.vbtBlcIsAux vbtBlcType vbtBlcMethod) then 0
    else
        let port = moPort s
        let n = mdDpcdRead port IntelScanout.edpDpcdGeneralCap1 4
        if n < 4 then 0
        else
            let struct (auxSet, auxEn, lsb, maxLvl) =
                IntelScanout.edpAuxBlcDecodeCaps mdRx.[1] mdRx.[2] mdRx.[3] mdRx.[4]
            let struct (freqAuxCap, dynCap, vblankCap, hybridPwmAux, _, _) =
                IntelScanout.edpAuxBlcDecodeFlags mdRx.[1] mdRx.[2]
            intelAuxBlcFreqAuxCap <- if freqAuxCap then 1 else 0
            intelAuxBlcDynCap <- if dynCap then 1 else 0
            intelAuxBlcVblankCap <- if vblankCap then 1 else 0
            intelAuxBlcHybrid <- if hybridPwmAux then 1 else 0
            if not auxSet then
                if hybridPwmAux then
                    intelAuxBlcPort <- port
                    intelAuxBlcEn <- if auxEn then 1 else 0
                0
            else
                intelAuxBlcPort <- port
                intelAuxBlcLsb <- if lsb then 1 else 0
                intelAuxBlcEn <- if auxEn then 1 else 0
                intelAuxBlcMax <- maxLvl
                intelAuxBlcReady <- 1
                1

let mdEdpAuxBlcProbeFreq (port: int) (targetHz: int) =
    if intelAuxBlcReady = 0 || intelAuxBlcFreqAuxCap = 0 || targetHz <= 0 then
        struct (0, 0, 0)
    else
        let nPn = mdDpcdRead port IntelScanout.edpDpcdPwmgenBitCountCapMin 2
        let struct (pnOk, pnMin, pnMax) =
            if nPn >= 2 then IntelScanout.edpAuxBlcDecodePwmgenRange mdRx.[1] mdRx.[2]
            else struct (false, 0, 0)
        if not pnOk then struct (0, 0, 0)
        else
            let nLo = mdDpcdRead port IntelScanout.edpDpcdBacklightFreqCapMinMsb 3
            let capMin = if nLo >= 3 then IntelScanout.edpAuxBlcDecodeFreqCap mdRx.[1] mdRx.[2] mdRx.[3] else -1
            let nHi = mdDpcdRead port IntelScanout.edpDpcdBacklightFreqCapMaxMsb 3
            let capMax = if nHi >= 3 then IntelScanout.edpAuxBlcDecodeFreqCap mdRx.[1] mdRx.[2] mdRx.[3] else -1
            if capMin < 0 || capMax < 0 then struct (0, 0, 0)
            else
                let struct (fitOk, pn, f) =
                    IntelScanout.edpAuxBlcCalcFreqPreDivider targetHz pnMin pnMax capMin capMax
                if fitOk then struct (1, pn, f) else struct (0, 0, 0)

let private mdEdpAuxBlcClearFreqState () =
    intelAuxBlcFreqSet <- 0
    intelAuxBlcPwmPn <- 0
    0

let private mdEdpAuxBlcWrite1Ok (port: int) (addr: int) (value: int) =
    mdDpcdWrite1 port addr value = 1

let mdEdpAuxBlcSetFreq (port: int) (pn: int) (freqSet: int) =
    if intelAuxBlcReady = 0 || intelAuxBlcFreqAuxCap = 0 || pn < 0 || pn > 16 then 0
    else
        let encF = IntelScanout.edpAuxBlcEncodeFreqSet freqSet
        if encF < 0 then 0
        else
            let err =
                IntelScanout.edpAuxBlcProgramFreq
                    port pn freqSet mdDpcdRead1 mdEdpAuxBlcWrite1Ok
            if err <> 0 then
                mdEdpAuxBlcClearFreqState ()
            else
                intelAuxBlcFreqSet <- encF
                intelAuxBlcPwmPn <- pn
                1

// Probe and program DP_EDP_PWMGEN_BIT_COUNT (0x724), DP_EDP_BACKLIGHT_FREQ_SET
// (0x728), and DP_EDP_BACKLIGHT_FREQ_AUX_SET_ENABLE (0x721[3]) for targetHz.
// Mirrors gpu_intel.fs intelAuxBlcSetFreq; returns 1 on success, 0 on failure.
let mdEdpAuxBlcApplyFreq (port: int) (targetHz: int) =
    let struct (fitOk, pn, f) = mdEdpAuxBlcProbeFreq port targetHz
    if fitOk = 1 then mdEdpAuxBlcSetFreq port pn f
    else 0

let mdEdpAuxBlcReadPct (port: int) (lsbUsed: bool) =
    let nBytes = if lsbUsed then 2 else 1
    let n = mdDpcdRead port IntelScanout.edpDpcdBacklightBrightnessMsb nBytes
    if n < nBytes then -1
    else
        let lo = if lsbUsed then mdRx.[2] else 0
        let level = IntelScanout.edpAuxBlcDecodeBrightness mdRx.[1] lo lsbUsed
        IntelScanout.edpAuxBlcPctFromLevel level lsbUsed

let mdEdpAuxBlcWriteLevel (port: int) (level: int) (lsbUsed: bool) =
    let struct (msb, lo, nBytes) = IntelScanout.edpAuxBlcEncodeBrightness level lsbUsed
    mdTx.[4] <- msb
    if nBytes = 2 then mdTx.[5] <- lo
    if mdDpcdWrite port IntelScanout.edpDpcdBacklightBrightnessMsb nBytes = nBytes then 1 else 0

let mdEdpAuxBlcSetPct (port: int) (pct: int) =
    if intelAuxBlcReady = 0 then 0
    else
        let p = gpuClamp pct 0 100
        let lsb = intelAuxBlcLsb = 1
        let level = IntelScanout.edpAuxBlcLevelFromPct p lsb
        if mdEdpAuxBlcWriteLevel port level lsb = 1 then
            intelBlcPct <- p
            gpuBrightnessPct <- p
            1
        else 0

let mdEdpAuxBlcEnable (port: int) (enable: bool) =
    if intelAuxBlcReady = 0 then 0
    else
        let modeOk =
            if not enable then 1
            else
                let curMode = mdDpcdRead1 port IntelScanout.edpDpcdBacklightModeSet
                let nextMode = IntelScanout.edpAuxBlcModeVal curMode true
                if nextMode < 0 then 0
                elif nextMode = (curMode &&& 0xFF) then 1
                elif mdDpcdWrite1 port IntelScanout.edpDpcdBacklightModeSet nextMode = 1 then 1
                else 0
        if modeOk = 0 then 0
        elif intelAuxBlcEn = 0 then 1
        else
            let curCtl = mdDpcdRead1 port IntelScanout.edpDpcdDisplayControl
            let nextCtl = IntelScanout.edpAuxBlcDisplayCtlVal curCtl enable
            if nextCtl < 0 then 0
            elif nextCtl = (curCtl &&& 0xFF) then 1
            elif mdDpcdWrite1 port IntelScanout.edpDpcdDisplayControl nextCtl = 1 then 1
            else 0

let mdEdpAuxBlcEnableEx (port: int) (enable: bool) (freqAuxEn: bool) (vblankSync: bool) =
    if intelAuxBlcReady = 0 then 0
    else
        let wantFreq = freqAuxEn && intelAuxBlcFreqAuxCap = 1
        let wantVblank = vblankSync && intelAuxBlcVblankCap = 1
        let modeOk =
            if not enable then 1
            else
                let curMode = mdDpcdRead1 port IntelScanout.edpDpcdBacklightModeSet
                let nextMode = IntelScanout.edpAuxBlcModeValEx curMode true wantFreq false
                if nextMode < 0 then 0
                elif nextMode = (curMode &&& 0xFF) then 1
                elif mdDpcdWrite1 port IntelScanout.edpDpcdBacklightModeSet nextMode = 1 then 1
                else 0
        if modeOk = 0 then 0
        elif intelAuxBlcEn = 0 then 1
        else
            let curCtl = mdDpcdRead1 port IntelScanout.edpDpcdDisplayControl
            let nextCtl = IntelScanout.edpAuxBlcDisplayCtlValEx curCtl enable wantVblank
            if nextCtl < 0 then 0
            elif nextCtl = (curCtl &&& 0xFF) then 1
            elif mdDpcdWrite1 port IntelScanout.edpDpcdDisplayControl nextCtl = 1 then 1
            else 0

let mdEdpAuxBlcSetDynamic (port: int) (enable: bool) =
    if intelAuxBlcReady = 0 then 0
    elif enable && intelAuxBlcDynCap = 0 then 0
    else
        let curMode = mdDpcdRead1 port IntelScanout.edpDpcdBacklightModeSet
        let nextMode = IntelScanout.edpAuxBlcDynamicVal curMode (intelAuxBlcDynCap = 1) enable
        if nextMode < 0 then 0
        elif nextMode = (curMode &&& 0xFF) then 1
        elif mdDpcdWrite1 port IntelScanout.edpDpcdBacklightModeSet nextMode = 1 then 1
        else 0

// Preserve BIOS-programmed DP_EDP_BACKLIGHT_FREQ_SET (0x728) when
// DP_EDP_BACKLIGHT_FREQ_AUX_SET_ENABLE (0x721[3]) is already set.
// Mirrors gpu_intel.fs intelAuxBlcPreserveBiosFreq via edpAuxBlcBiosFreqAction.
let mdEdpAuxBlcPreserveBiosFreq (port: int) (curMode: int) =
    if curMode < 0 || (curMode &&& IntelScanout.edpBlcFreqAuxSetEn) = 0 then false
    else
        let rawF = mdDpcdRead1 port IntelScanout.edpDpcdBacklightFreqSet
        let act = IntelScanout.edpAuxBlcBiosFreqAction curMode rawF
        if act = 2 then
            intelAuxBlcFreqSet <- IntelScanout.edpAuxBlcDecodeFreqSet rawF
            let rawPn = mdDpcdRead1 port IntelScanout.edpDpcdPwmgenBitCount
            if rawPn >= 0 then
                let pn = rawPn &&& IntelScanout.edpPwmgenBitCountMask
                if pn <= 16 then intelAuxBlcPwmPn <- pn
            true
        elif act = 1 then true
        else false

// Resolve eDP AUX backlight PWM frequency setting for bring-up: apply
// vbtBlcHz when requested, otherwise preserve BIOS 0x721[3]/0x728 when
// curMode is readable.  Mirrors gpu_intel.fs intelAuxBlcResolveFreq.
let mdEdpAuxBlcResolveFreq (port: int) (curMode: int) =
    if intelAuxBlcFreqAuxCap = 1 && vbtBlcHz > 0 then
        mdEdpAuxBlcApplyFreq port vbtBlcHz = 1
    elif intelAuxBlcFreqAuxCap = 1 && curMode >= 0 then
        mdEdpAuxBlcPreserveBiosFreq port curMode
    else false

// Enable eDP AUX backlight.  Opt-in vblankSync (gated by 0x702[7]) is applied
// on bring-up and on alreadyDpcd && alreadyOn when brightness readback fails
// (pct < 0); a readable already-on backlight keeps firmware state with zero
// DPCD writes.  When pct < 0, vbtBlcHz > 0 is re-applied or BIOS 0x721[3]/0x728
// is preserved via mdEdpAuxBlcResolveFreq, matching gpu_intel.fs intelAuxBlcInitEx.
let mdEdpAuxBlcOnEx (s: int) (vblankSync: bool) =
    if mdEdpAuxBlcProbe s = 1 then
        let port = moPort s
        let curMode = mdDpcdRead1 port IntelScanout.edpDpcdBacklightModeSet
        let curCtl =
            if intelAuxBlcEn = 1 then mdDpcdRead1 port IntelScanout.edpDpcdDisplayControl
            else IntelScanout.edpBlcEnable
        let alreadyDpcd = curMode >= 0 && (curMode &&& IntelScanout.edpBlcModeMask) = IntelScanout.edpBlcModeDpcd
        let alreadyOn = curCtl >= 0 && (intelAuxBlcEn = 0 || (curCtl &&& IntelScanout.edpBlcEnable) <> 0)
        let wantVblank = vblankSync && intelAuxBlcVblankCap = 1
        let pct =
            if alreadyDpcd && alreadyOn then mdEdpAuxBlcReadPct port (intelAuxBlcLsb = 1)
            else -1
        if alreadyDpcd && alreadyOn && pct >= 0 then
            if intelAuxBlcFreqAuxCap = 1 && vbtBlcHz = 0 then
                let _ = mdEdpAuxBlcPreserveBiosFreq port curMode
                ()
            intelBlcPct <- pct
            gpuBrightnessPct <- pct
            1
        else
            let freqOk = mdEdpAuxBlcResolveFreq port curMode
            if mdEdpAuxBlcSetPct port 100 = 1 then
                mdEdpAuxBlcEnableEx port true freqOk wantVblank
            else 0
    else 0

let mdEdpAuxBlcOn (s: int) =
    mdEdpAuxBlcOnEx s false
