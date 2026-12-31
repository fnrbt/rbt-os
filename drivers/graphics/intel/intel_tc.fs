[<AutoOpen>]
module IntelTc

// ============================================================================
// Tiger Lake TC1..TC6 and ADL-P TC1..TC4 with Dekel PHYs (track J2).
//
// As i915's tgl_tc_phy_ops / adlp_tc_phy_ops, dkl_pll_* and
// tgl_dkl_phy_set_signal_levels (intel_ddi.c):
//
// - TCSS power: TC-cold is blocked by the port's AUX power well (AUX USBCn
//   idx 3+tc for DP-alt / legacy, AUX TBTn idx 9+tc for Thunderbolt); after
//   the USBC well comes up the PHY microcontroller reports health in
//   DKL_CMN_UC_DW_27 (bank 2, 0x36C bit 15).
// - DKL registers: 4 KiB window at 0x168000 + 0x1000*tc, bank (reg >> 12)
//   selected in HIP_INDEX_REG0 (one byte per TC port).
// - connect: PHY ownership (DDI_BUF_CTL bit 6), TCSS_DDI_STATUS ready, lane
//   assignment from the FIA (DFLEXDPSP), DP-alt mode complete (DFLEXDPPMS).
// - modeset: FIA main-link lanes (DFLEXDPMLE1), TC PLL (0x46038 + 8*tc)
//   with DKL PLL dividers, DDI_CLK_SEL = MG, DPCLKA TC clock ungate,
//   DKL_DP_MODE, DKL TX drive levels.  Thunderbolt: TBT PLL + TBT clock
//   select, AUX TBT_IO, no PHY ownership, no DKL programming.
// ============================================================================

let tcHipReg (tc: int) = if tc < 4 then 0x1010A0 else 0x1010A4
let tcDkl (tc: int) = 0x168000 + 0x1000 * tc
let tcIsTgl () = if (mdI ()).TcFlavor = tcfTgl then 1 else 0

// Each HIP index register holds four one-byte bank selectors.
let tcSel (tc: int) (reg: int) =
    if tc >= 0 && tc < 6 then
        intelWr ((tcHipReg tc) * 1<regoff>) ((reg >>> 12) <<< (8 * (tc % 4)))
let tcRd (tc: int) (reg: int) =
    if tc < 0 || tc >= 6 then -1
    else
        tcSel tc reg
        intelRd ((tcDkl tc + (reg &&& 0xFFF)) * 1<regoff>)
let tcWr (tc: int) (reg: int) (v: int) =
    if tc >= 0 && tc < 6 then
        tcSel tc reg
        intelWr ((tcDkl tc + (reg &&& 0xFFF)) * 1<regoff>) v
let tcRmw (tc: int) (reg: int) (clr: int) (set: int) =
    let v = tcRd tc reg
    if v <> -1 then
        tcWr tc reg ((v &&& ~~~clr) ||| set)

let mutable tcModular = 1
let tcFia (tc: int) =
    if tcModular = 0 || tc < 2 then 0x163000 elif tc < 4 then 0x16E000 else 0x16F000
let tcFiaIdx (tc: int) = if tcModular = 0 then tc else tc % 2
let tcDdiBuf (tc: int) = 0x64300 + 0x100 * tc
let tcStatus (tc: int) = 0x161500 + 4 * tc
let tcPllEn (tc: int) = if tcIsTgl () = 1 then 0x46030 + 4 * tc else 0x46038 + 8 * tc
let tcTbtPllEn = 0x46020
let tcClkSel (tc: int) = 0x46100 + 4 * (tc + 3)
let tcClkOffBit (tc: int) = if tc < 4 then 12 + tc else 21 + tc - 4

// Per-port state.  Mode: 0 disconnected, 1 DP-alt, 2 TBT-alt, 3 legacy.
let tcMode : int[] = Array.zeroCreate 6
let tcLanes : int[] = Array.zeroCreate 6
let tcPinAsg : int[] = Array.zeroCreate 6
let tcColdHeld : int[] = Array.zeroCreate 6
let mutable tcTbtUsers = 0
let mutable tcColdRefs = 0

let tcColdRequest (block: int) =
    let mutable ok = 0
    let mutable tries = 0
    while ok = 0 && tries < 3 do
        let struct (st, r) = mdPcodeResult 0x26 (if block = 1 then 0 else 1)
        if st && (block = 0 || (r &&& 1) = 0) then ok <- 1
        else delayUs 1000
        tries <- tries + 1
    if ok = 0 then
        putS "[MODESET] TC cold "
        if block = 0 then putS "un"
        putS "block failed\n"
    ok

let tcColdBlock () =
    if tcIsTgl () = 0 then 1
    else
    let ok = if tcColdRefs = 0 then tcColdRequest 1 else 1
    if ok = 1 then tcColdRefs <- tcColdRefs + 1
    ok

let tcColdUnblock () =
    if tcIsTgl () = 1 && tcColdRefs > 0 then
        tcColdRefs <- tcColdRefs - 1
        if tcColdRefs = 0 then
            let _ = tcColdRequest 0
            ()

let tcColdHold (tc: int) =
    if tc < 0 || tc >= tcColdHeld.Length then 0
    elif tcColdHeld.[tc] = 1 then 1
    else
    let ok = tcColdBlock ()
    if ok = 1 && tcIsTgl () = 1 then tcColdHeld.[tc] <- 1
    ok

let tcColdRelease (tc: int) =
    if tc >= 0 && tc < tcColdHeld.Length && tcColdHeld.[tc] = 1 then
        tcColdHeld.[tc] <- 0
        tcColdUnblock ()

let tcAllOnes (v: int) = if v = -1 then 1 else 0

let tcInitTgl () =
    if tcIsTgl () = 1 then
        let ok = tcColdBlock ()
        if ok = 1 then
            let sp = intelRd (0x1638A0 * 1<regoff>)
            tcColdUnblock ()
            tcModular <- if tcAllOnes sp = 0 && (sp &&& (1 <<< 4)) <> 0 then 1 else 0

let tcPutMode (m: int) =
    if m = 1 then putS "DP-alt"
    elif m = 2 then putS "TBT-alt"
    elif m = 3 then putS "legacy"
    else putS "disconnected"

// Live status (adlp_tc_phy_hpd_live_status): north DE HPD ISR for DP-alt
// (16+tc) / TBT (tc), SDEISR for legacy (24+tc).
let tcLiveAdlp (tc: int) =
    if tc < 0 || tc >= tcMode.Length then 0
    else
    let de = intelRd (0x44470 * 1<regoff>)
    if de <> -1 && (de >>> (16 + tc)) &&& 1 = 1 then 1
    elif de <> -1 && (de >>> tc) &&& 1 = 1 then 2
    else
    let sde = intelRd (0xC4000 * 1<regoff>)
    if sde <> -1 && (sde >>> (24 + tc)) &&& 1 = 1 then 3
    else 0

let tcLiveTgl (tc: int) =
    if tc < 0 || tc >= tcColdHeld.Length then 0
    else
    let held = tcColdHeld.[tc]
    let ok = if held = 1 then 1 else tcColdBlock ()
    let sp = if ok = 1 then intelRd ((tcFia tc + 0x8A0) * 1<regoff>) else -1
    let sde = intelRd (0xC4000 * 1<regoff>)
    if held = 0 && ok = 1 then tcColdUnblock ()
    let idx = tcFiaIdx tc
    if tcAllOnes sp = 0 && (sp >>> (8 * idx + 5)) &&& 1 = 1 then 1
    elif tcAllOnes sp = 0 && (sp >>> (8 * idx + 6)) &&& 1 = 1 then 2
    elif tcAllOnes sde = 0 && (sde >>> (24 + tc)) &&& 1 = 1 then 3
    else 0

let tcLiveMode (tc: int) = if tcIsTgl () = 1 then tcLiveTgl tc else tcLiveAdlp tc

let tcAuxWell (tc: int) (mode: int) = if mode = 2 then 9 + tc else 3 + tc

let tcPopcount (v: int) =
    let mutable n = 0
    let mutable i = 0
    while i < 4 do
        if (v >>> i) &&& 1 = 1 then n <- n + 1
        i <- i + 1
    n

// Block TC-cold and connect the PHY to display (adlp_tc_phy_connect).
// Returns 1 when the port is usable; tcLanes = lanes the IOM assigned.
let tcConnectAdlp (tc: int) (mode: int) =
    if tc < 0 || tc >= tcMode.Length then 0
    else
    tcMode.[tc] <- 0
    let port = tc + 3
    if mode = 2 then
        mdAuxIo.[port] <- 1 <<< 11                  // DP_AUX_CH_CTL_TBT_IO
        let w = mdWellOn regPwrAux (tcAuxWell tc 2)
        tcLanes.[tc] <- 4
        tcPinAsg.[tc] <- 0
        if w = 1 then tcMode.[tc] <- 2
        w
    else
    mdAuxIo.[port] <- 0
    let w = mdWellOn regPwrAux (tcAuxWell tc mode)
    // icl_tc_phy_aux_power_well_enable: PHY microcontroller health.
    tcSel tc 0x236C
    let mutable n = 0
    while (intelRd ((tcDkl tc + 0x36C) * 1<regoff>)) &&& (1 <<< 15) = 0 && n < 10000 do
        delayUs 1
        n <- n + 1
    let healthRaw = intelRd ((tcDkl tc + 0x36C) * 1<regoff>)
    let health = if tcAllOnes healthRaw = 1 then 0 else (healthRaw >>> 15) &&& 1
    mdRmw (tcDdiBuf tc) 0 (1 <<< 6)                 // take PHY ownership
    let readyRaw = intelRd ((tcStatus tc) * 1<regoff>)
    let ready = if tcAllOnes readyRaw = 1 then 0 else (readyRaw >>> 2) &&& 1
    let fia = tcFia tc
    let idx = tcFiaIdx tc
    let sp = intelRd ((fia + 0x8A0) * 1<regoff>)
    let asg = if tcAllOnes sp = 1 then 0 else (sp >>> (8 * idx)) &&& 0xF
    let pinRaw = intelRd ((fia + 0x880) * 1<regoff>)
    tcPinAsg.[tc] <- if tcAllOnes pinRaw = 1 then 0 else (pinRaw >>> (4 * idx)) &&& 0xF
    let pmsRaw = intelRd ((fia + 0x890) * 1<regoff>)
    let pms = if tcAllOnes pmsRaw = 1 then 0 else (pmsRaw >>> idx) &&& 1
    tcLanes.[tc] <- if mode = 3 then 4 else tcPopcount asg
    let ok = if w = 1 && health = 1 && ready = 1 && (mode = 3 || (pms = 1 && tcLanes.[tc] > 0)) then 1 else 0
    if ok = 1 then tcMode.[tc] <- mode
    else
        putS "[MODESET] TC"
        putd (tc + 1)
        putS " connect failed: well "
        putd w
        putS " uc "
        putd health
        putS " ready "
        putd ready
        putS " pms "
        putd pms
        mdHex " lanes 0x" asg
        nl ()
        mdRmw (tcDdiBuf tc) (1 <<< 6) 0
        let _ = mdWellOff regPwrAux (tcAuxWell tc mode)
        ()
    ok

let tcOwnFia (tc: int) (take: int) =
    let b = 1 <<< (tcFiaIdx tc)
    if take = 1 then mdRmw (tcFia tc + 0x894) 0 b else mdRmw (tcFia tc + 0x894) b 0

let tcUcHealth (tc: int) =
    tcSel tc 0x236C
    let mutable n = 0
    while (intelRd ((tcDkl tc + 0x36C) * 1<regoff>)) &&& (1 <<< 15) = 0 && n < 10000 do
        delayUs 1
        n <- n + 1
    let v = intelRd ((tcDkl tc + 0x36C) * 1<regoff>)
    if tcAllOnes v = 1 then 0 else (v >>> 15) &&& 1

let tcConnectTgl (tc: int) (mode: int) =
    if tc < 0 || tc >= tcMode.Length then 0
    else
    tcMode.[tc] <- 0
    let port = tc + 3
    let cold = tcColdHold tc
    let fia = tcFia tc
    let idx = tcFiaIdx tc
    let ready =
        if cold = 0 then 0
        elif mode = 2 then 1
        else
            let r = intelRd ((fia + 0x890) * 1<regoff>)
            if tcAllOnes r = 1 then 0 else (r >>> idx) &&& 1
    let own = cold = 1 && mode <> 2 && (ready = 1 || mode = 3)
    if own then tcOwnFia tc 1
    let sp = if cold = 1 then intelRd ((fia + 0x8A0) * 1<regoff>) else -1
    let asg = if tcAllOnes sp = 1 then 0 else (sp >>> (8 * idx)) &&& 0xF
    let pinRaw = if cold = 0 || mode = 2 then -1 else intelRd ((fia + 0x880) * 1<regoff>)
    tcPinAsg.[tc] <- if tcAllOnes pinRaw = 1 then 0 else (pinRaw >>> (4 * idx)) &&& 0xF
    tcLanes.[tc] <- if mode = 1 then tcPopcount asg else 4
    let live = if mode = 1 then tcLiveTgl tc else mode
    mdAuxIo.[port] <- if mode = 2 then 1 <<< 11 else 0
    let w = if cold = 1 then mdWellOn regPwrAux (tcAuxWell tc mode) else 0
    let health = if mode = 2 || w = 0 then w else tcUcHealth tc
    let ok = if cold = 1 && (ready = 1 || mode = 3) && live = mode && tcLanes.[tc] > 0 && w = 1 && health = 1 then 1 else 0
    if ok = 1 then tcMode.[tc] <- mode
    else
        putS "[MODESET] TC connect failed\n"
        if own then tcOwnFia tc 0
        if cold = 1 then
            let _ = mdWellOff regPwrAux (tcAuxWell tc mode)
            ()
        mdAuxIo.[port] <- 0
        tcColdRelease tc
    ok

let tcConnect (tc: int) (mode: int) = if tcIsTgl () = 1 then tcConnectTgl tc mode else tcConnectAdlp tc mode

let tcDisconnect (tc: int) =
    if tc >= 0 && tc < tcMode.Length then
        let m = tcMode.[tc]
        if m <> 0 then
            if m <> 2 then
                if tcIsTgl () = 1 then tcOwnFia tc 0 else mdRmw (tcDdiBuf tc) (1 <<< 6) 0
            let _ = mdWellOff regPwrAux (tcAuxWell tc m)
            mdAuxIo.[tc + 3] <- 0
            tcMode.[tc] <- 0
        tcColdRelease tc

// ----------------------------------------------------------------------------
// DKL PLL (icl_calc_mg_pll_state, is_dkl; no SSC) and enable sequence.
// ----------------------------------------------------------------------------
let mutable tcPRefclkin = 0
let mutable tcPCore = 0
let mutable tcPHs = 0
let mutable tcPDiv0 = 0
let mutable tcPDiv1 = 0
let mutable tcPSsc = 0
let mutable tcPBias = 0
let mutable tcPTdc = 0

let tcHsDiv (div1: int) = if div1 = 2 then 0 elif div1 = 3 then 1 elif div1 = 5 then 2 else 3

let tcCalcPll (clock: int) (isDp: int) =
    if clock <= 0 || mdRefKHz <= 0 then 0
    else
    let dmin = if isDp = 1 then 8100000L else 7992000L
    let dmax = if isDp = 1 then 8100000L else 10000000L
    let mutable dco = 0
    let mutable i = 0
    while dco = 0 && i < 4 do
        let div1 = if i = 0 then 7 elif i = 1 then 5 elif i = 2 then 3 else 2
        let mutable div2 = 10
        while dco = 0 && div2 > 0 do
            let d = int64 div1 * int64 div2 * int64 clock * 5L
            if d >= dmin && d <= dmax then
                dco <- int d
                let adiv = if div2 >= 2 then (if isDp = 1 then 10 else 5) else 5
                let tl = if div2 >= 2 then 1 else 0
                let insel = if isDp = 1 then 0 else 1
                tcPRefclkin <- 1 <<< 8
                tcPCore <- adiv <<< 8
                tcPHs <- (tl <<< 14) ||| (insel <<< 16) ||| ((tcHsDiv div1) <<< 12) ||| (div2 <<< 8)
            div2 <- div2 - 1
        i <- i + 1
    if dco = 0 then 0
    else
    let rf = int64 mdRefKHz
    let m1 = 2L
    let dco64 = int64 dco
    let m2int64 = dco64 / (rf * m1)
    let m2rem64 = dco64 % (rf * m1)
    if m2int64 <= 0L || m2int64 > 255L then 0
    else
    let m2int = int m2int64
    let frac = int (m2rem64 * (1L <<< 22) / (rf * m1))
    let ndiv = if mdRefKHz = 38400 then 2 else 1
    let trim = if mdRefKHz = 24000 then 25 else 28
    let tdcT = int ((2000000000L / (132L * rf) + 5L) / 10L)
    let ffg = if m2rem64 > 0L then int ((m1 * 100000000L) / (dco64 * 3L / 10L)) else 0
    let prop = if dco >= 9000000 then 5 else 4
    let integ = if dco >= 9000000 then 10 else 8
    tcPDiv0 <- (integ <<< 16) ||| (prop <<< 12) ||| (int m1 <<< 8) ||| m2int
    tcPDiv1 <- (trim <<< 16) ||| tdcT
    tcPSsc <- (ndiv <<< 29) ||| (4 <<< 11)
    tcPBias <- (if frac <> 0 then 1 <<< 30 else 0) ||| (frac <<< 8)
    tcPTdc <- ffg
    1

// mg_pll_enable on display 12+: power, dkl_pll_write (RMW), enable, lock.
let tcPllOn (tc: int) =
    if tc < 0 || tc >= tcMode.Length then 0
    else
    let en = tcPllEn tc
    mdRmw en 0 (1 <<< 27)
    let p = mdWait en (1 <<< 26) (1 <<< 26) 1000
    tcRmw tc 0x212C (7 <<< 8) tcPRefclkin
    tcRmw tc 0x20D8 (0xFF <<< 8) tcPCore
    tcRmw tc 0x20D4 ((3 <<< 14) ||| (1 <<< 16) ||| (3 <<< 12) ||| (0xF <<< 8)) tcPHs
    tcRmw tc 0x2200 ((0x1F <<< 16) ||| (0xF <<< 12) ||| (0xF <<< 8) ||| 0xFF) tcPDiv0
    tcRmw tc 0x2204 ((0x1F <<< 16) ||| 0xFF) tcPDiv1
    tcRmw tc 0x2210 ((7 <<< 29) ||| (0xFF <<< 16) ||| (7 <<< 11) ||| (1 <<< 9)) tcPSsc
    tcRmw tc 0x2214 ((1 <<< 30) ||| (0x3FFFFF <<< 8)) tcPBias
    tcRmw tc 0x2218 ((0xFF <<< 8) ||| 0xFF) tcPTdc
    let _ = tcRd tc 0x2218
    mdRmw en 0 (1 <<< 31)
    let l = mdWait en (1 <<< 30) (1 <<< 30) 1000
    putS "[MODESET] TC PLL "
    putd (tc + 1)
    mdHex " DIV0=" tcPDiv0
    mdHex " HSCLK=" tcPHs
    if p = 1 && l = 1 then putS " locked\n" else putS " LOCK TIMEOUT\n"
    p &&& l

let tcPllOff (tc: int) =
    if tc >= 0 && tc < tcMode.Length then
        let en = tcPllEn tc
        mdRmw en (1 <<< 31) 0
        let _ = mdWait en (1 <<< 30) 0 1000
        mdRmw en (1 <<< 27) 0
        let _ = mdWait en (1 <<< 26) 0 1000
        ()

// TBT PLL (shared by all TBT ports): fixed dividers (tgl_tbt_pll_*_values).
let tcTbtPllOn () =
    if tcTbtUsers = 0 then
        let en = tcTbtPllEn
        mdRmw en 0 (1 <<< 27)
        let _ = mdWait en (1 <<< 26) (1 <<< 26) 1000
        let cfg0 = if mdRefKHz = 24000 then (0x4000 <<< 10) ||| 0x43 else (0x3000 <<< 10) ||| 0x54
        intelWr (0x16429C * 1<regoff>) cfg0
        intelWr (0x1642A0 * 1<regoff>) 0
        let _ = intelRd (0x1642A0 * 1<regoff>)
        mdRmw en 0 (1 <<< 31)
        let _ = mdWait en (1 <<< 30) (1 <<< 30) 1000
        ()
    tcTbtUsers <- tcTbtUsers + 1
    1

let tcTbtPllOff () =
    if tcTbtUsers > 0 then
        tcTbtUsers <- tcTbtUsers - 1
        if tcTbtUsers = 0 then
            mdRmw tcTbtPllEn (1 <<< 31) 0
            let _ = mdWait tcTbtPllEn (1 <<< 30) 0 1000
            mdRmw tcTbtPllEn (1 <<< 27) 0
            let _ = mdWait tcTbtPllEn (1 <<< 26) 0 1000
            ()

let tcTbtClkSel (rate: int) =
    let k = if rate = 162000 then 4 elif rate = 270000 then 5 elif rate = 540000 then 6 else 7
    (1 <<< 31) ||| (k <<< 28)

// Clocks for a TC output (intel_ddi_pre_pll_enable FIA lanes, PLL,
// icl_ddi_tc_enable_clock).  dp = 1 for DP.  Returns 1 when locked.
let tcClocksOn (tc: int) (dp: int) (rate: int) (lanes: int) =
    if tc < 0 || tc >= tcMode.Length then 0
    else
    let m = tcMode.[tc]
    if m = 2 then
        let _ = tcTbtPllOn ()
        intelWr ((tcClkSel tc) * 1<regoff>) (tcTbtClkSel rate)
        mdRmw 0x164280 (1 <<< (tcClkOffBit tc)) 0
        1
    else
    let fia = tcFia tc
    let sh = 4 * tcFiaIdx tc
    let mle = if lanes = 1 then 1 elif lanes = 2 then 3 else 0xF
    mdRmw (fia + 0x8C0) (0xF <<< sh) (mle <<< sh)
    let ok = tcCalcPll rate dp
    let l = if ok = 1 then tcPllOn tc else 0
    if l = 1 then
        intelWr ((tcClkSel tc) * 1<regoff>) (1 <<< 31)                // DDI_CLK_SEL_MG
        mdRmw 0x164280 (1 <<< (tcClkOffBit tc)) 0
    l

let tcClocksOff (tc: int) =
    if tc >= 0 && tc < tcMode.Length then
        mdRmw 0x164280 0 (1 <<< (tcClkOffBit tc))
        intelWr ((tcClkSel tc) * 1<regoff>) 0
        if tcMode.[tc] = 2 then tcTbtPllOff () else tcPllOff tc

// icl_program_mg_dp_mode (display 12/13, incl. Wa_14018221282 re-check).
let tcDpMode (tc: int) (width: int) =
    if tc >= 0 && tc < tcMode.Length && tcMode.[tc] <> 2 then
        let r0 = tcRd tc 0x00A0
        let r1 = tcRd tc 0x10A0
        if r0 <> -1 && r1 <> -1 then
            let x1 = 1 <<< 6
            let x2 = 1 <<< 7
            let mutable l0 = r0 &&& ~~~(x1 ||| x2)
            let mutable l1 = r1 &&& ~~~(x1 ||| x2)
            let pin = tcPinAsg.[tc]
            if pin = 0 then
                if width = 1 then l1 <- l1 ||| x1
                else
                    l0 <- l0 ||| x2
                    l1 <- l1 ||| x2
            elif pin = 1 then
                if width = 4 then
                    l0 <- l0 ||| x2
                    l1 <- l1 ||| x2
            elif pin = 2 then
                if width = 2 then
                    l0 <- l0 ||| x2
                    l1 <- l1 ||| x2
            elif width = 1 then
                l0 <- l0 ||| x1
                l1 <- l1 ||| x1
            else
                l0 <- l0 ||| x2
                l1 <- l1 ||| x2
            tcWr tc 0x00A0 l0
            tcWr tc 0x10A0 l1
            let v0 = tcRd tc 0x00A0
            if v0 <> -1 && v0 <> l0 then tcWr tc 0x00A0 l0
            let v1 = tcRd tc 0x10A0
            if v1 <> -1 && v1 <> l1 then tcWr tc 0x10A0 l1

// adlp_tbt_to_dp_alt_switch_wa: clear DKL_PCS_DW5 core soft reset.
let tcSoftResetWa (tc: int) =
    if tc >= 0 && tc < tcMode.Length && tcMode.[tc] <> 2 && tcIsTgl () = 0 then
        tcRmw tc 0x0014 (1 <<< 11) 0
        tcRmw tc 0x1014 (1 <<< 11) 0

// ----------------------------------------------------------------------------
// DKL drive levels.  Entry = vswing, preshoot, de-emphasis.
// ----------------------------------------------------------------------------
let tcTransDpHbr : int[] =
    [| 7; 0; 0x01;  5; 0; 0x06;  2; 0; 0x0B;  0; 0; 0x17;  5; 0; 0x00
       2; 0; 0x08;  0; 0; 0x14;  2; 0; 0x00;  0; 0; 0x0B;  0; 0; 0x00 |]
let tcTransDpHbr2 : int[] =
    [| 7; 0; 0x00;  5; 0; 0x04;  2; 0; 0x0A;  0; 0; 0x18;  5; 0; 0x00
       2; 0; 0x06;  0; 0; 0x14;  2; 0; 0x00;  0; 0; 0x09;  0; 0; 0x00 |]
let tcTglTransDpHbr : int[] =
    [| 7; 0; 0x00;  5; 0; 0x05;  2; 0; 0x0B;  0; 0; 0x18;  5; 0; 0x00
       2; 0; 0x08;  0; 0; 0x14;  2; 0; 0x00;  0; 0; 0x0B;  0; 0; 0x00 |]
let tcTglTransDpHbr2 : int[] =
    [| 7; 0; 0x00;  5; 0; 0x05;  2; 0; 0x0B;  0; 0; 0x19;  5; 0; 0x00
       2; 0; 0x08;  0; 0; 0x14;  2; 0; 0x00;  0; 0; 0x0B;  0; 0; 0x00 |]
let tcTransHdmi : int[] =
    [| 7; 0; 0;  6; 0; 0;  4; 0; 0;  2; 0; 0;  0; 0; 0
       0; 0; 5;  0; 0; 6;  0; 0; 7;  0; 0; 8;  0; 0; 0xA |]
let tcHdmiDefaultLevel = 9

let tcLevelVal (t: int[]) (level: int) =
    if t.Length < 3 then 0
    else
    let lv = gpuMax 0 (gpuMin (t.Length / 3 - 1) level)
    let e = lv * 3
    (t.[e + 1] <<< 13) ||| (t.[e + 2] <<< 8) ||| t.[e]

// tgl_dkl_phy_set_signal_levels (ADL-P, display stepping past D0).
let tcSetLevels (tc: int) (hdmi: int) (rate: int) (level: int) =
    if tc >= 0 && tc < tcMode.Length && tcMode.[tc] <> 2 then
        let t =
            if hdmi = 1 then tcTransHdmi
            elif tcIsTgl () = 1 then (if rate > 270000 then tcTglTransDpHbr2 else tcTglTransDpHbr)
            elif rate > 270000 then tcTransDpHbr2 else tcTransDpHbr
        let lv = if hdmi = 1 then tcHdmiDefaultLevel else level
        let v = tcLevelVal t lv
        let msk = (0x1F <<< 13) ||| (0x1F <<< 8) ||| 7
        let mutable ln = 0
        while ln < 2 do
            let b = ln <<< 12
            tcWr tc (b + 0xD00) 0                          // DKL_TX_PMD_LANE_SUS
            tcRmw tc (b + 0x2C0) msk v                     // DKL_TX_DPCNTL0
            tcRmw tc (b + 0x2C4) msk v                     // DKL_TX_DPCNTL1
            tcRmw tc (b + 0x2C8) (1 <<< 2) 0               // DP20BITMODE off
            let lg = if hdmi = 1 then (if ln = 0 then 2 <<< 5 else (3 <<< 3) ||| (3 <<< 5)) else 0
            tcRmw tc (b + 0x2C8) ((3 <<< 3) ||| (3 <<< 5)) lg
            ln <- ln + 1

// DDI_BUF_CTL extras: lane stagger on both platforms; ADL-P also carries
// PHY link rate and ownership, which TGL controls through the FIA.
let tcBufBits (tc: int) (dp: int) (rate: int) =
    if tc < 0 || tc >= tcMode.Length then 0
    else
    let own = if tcMode.[tc] <> 2 && tcIsTgl () = 0 then 1 <<< 6 else 0
    if dp = 0 then own
    else
    let lr = if rate = 162000 then 0 elif rate = 216000 then 4 elif rate = 243000 then 5 elif rate = 270000 then 1
             elif rate = 324000 then 6 elif rate = 432000 then 7 elif rate = 540000 then 2 else 3
    let stagger = (rate + 9999) / 10000
    own ||| (if tcIsTgl () = 1 then 0 else lr <<< 20) ||| (stagger <<< 8)

// Adopt firmware ownership and hold TC-cold while the TGL port is in use.
let tcAdopt (tc: int) =
    if tc < 0 || tc >= tcMode.Length then 0
    else
    let m = tcLiveMode tc
    tcMode.[tc] <- m
    if m > 0 then
        let _ = tcColdHold tc
        ()
    if m > 0 then
        let _ = mdWellOn regPwrAux (tcAuxWell tc m)
        ()
    if m = 2 then
        mdAuxIo.[tc + 3] <- 1 <<< 11
        tcLanes.[tc] <- 4
        tcPinAsg.[tc] <- 0
    else
        mdAuxIo.[tc + 3] <- 0
        let fia = tcFia tc
        let idx = tcFiaIdx tc
        let sp = intelRd ((fia + 0x8A0) * 1<regoff>)
        let pinRaw = intelRd ((fia + 0x880) * 1<regoff>)
        tcLanes.[tc] <- if m = 3 then 4 elif tcAllOnes sp = 1 then 0 else tcPopcount ((sp >>> (8 * idx)) &&& 0xF)
        tcPinAsg.[tc] <- if tcAllOnes pinRaw = 1 then 0 else (pinRaw >>> (4 * idx)) &&& 0xF
    m
