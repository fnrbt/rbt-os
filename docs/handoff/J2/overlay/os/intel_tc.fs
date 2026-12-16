[<AutoOpen>]
module IntelTc

// ============================================================================
// Type-C ports with Dekel PHYs (track J2): ADL-P TC1..TC4 (enum port D..G)
// and TGL TC1..TC6 (port D..I).
//
// As i915's adlp_tc_phy_ops / tgl_tc_phy_ops (intel_tc.c), dkl_pll_*
// (intel_dpll_mgr.c) and tgl_dkl_phy_set_signal_levels (intel_ddi.c).
//
// TGL (tgl_tc_phy_ops = the icl handlers + pcode TC-cold):
// - TC-cold is blocked by a pcode request (TGL_PCODE_TCCOLD 0x26, data 0 =
//   block, bit 0 = unblock; reply bit 0 = EXIT_FAILED), i915's TC_cold_off
//   power well (tgl_tc_cold_request), for every mode, held from connect to
//   disconnect; a live-status read blocks it around the read.
// - live status (icl_tc_phy_hpd_live_status): FIA DFLEXDPSP
//   TC_LIVE_STATE_TC (bit 8*idx+5) / _TBT (8*idx+6), SDEISR for legacy.
// - connect (icl_tc_phy_connect): ready = DFLEXDPPMS
//   DP_PHY_MODE_STATUS_COMPLETED, then ownership = DFLEXDPCSSS
//   DP_PHY_MODE_STATUS_NOT_SAFE; no TCSS_DDI_STATUS; FIA n serves TC 2n-1 /
//   2n when DFLEXDPSP(FIA1) has MODULAR_FIA (bit 4, tgl_tc_phy_init).
// - DKL bank select in HIP_INDEX_REG0 (TC1..4) / REG1 (TC5/6); TC PLL
//   MG_PLL_ENABLE 0x46030 + 4*tc; DPCLKA TC clock gate bits 12..14, 21, 22
//   (ICL_DPCLKA_CFGCR0_TC_CLK_OFF); DDI_BUF_CTL carries no PHY ownership or
//   link rate (only the lane stagger); tgl_dkl_phy_trans tables.
//
// ADL-P:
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

// Select the bank of DKL register `reg` (bank = reg >> 12) for port tc
// (HIP_INDEX_VAL: one byte per port in HIP_INDEX_REG(tc)).
let tcSel (tc: int) (reg: int) = intelWr (tcHipReg tc) ((reg >>> 12) <<< (8 * (tc % 4)))
let tcRd (tc: int) (reg: int) =
    tcSel tc reg
    intelRd (tcDkl tc + (reg &&& 0xFFF))
let tcWr (tc: int) (reg: int) (v: int) =
    tcSel tc reg
    intelWr (tcDkl tc + (reg &&& 0xFFF)) v
let tcRmw (tc: int) (reg: int) (clr: int) (set: int) =
    let v = tcRd tc reg
    tcWr tc reg ((v &&& ~~~clr) ||| set)

// FIA of a port (tc_phy_load_fia_params): modular FIA -> FIA1..3 at
// 0x163000 / 0x16E000 / 0x16F000, index tc % 2; else FIA1, index tc.
let mutable tcModular = 1
let tcFia (tc: int) =
    if tcModular = 0 || tc < 2 then 0x163000 elif tc < 4 then 0x16E000 else 0x16F000
let tcFiaIdx (tc: int) = if tcModular = 0 then tc else tc % 2
let tcDdiBuf (tc: int) = 0x64300 + 0x100 * tc
let tcStatus (tc: int) = 0x161500 + 4 * tc
// TC PLL enable: TGL MG_PLL_ENABLE(tc), ADL-P ADLP_PORTTC_PLL_ENABLE(tc).
let tcPllEn (tc: int) = if tcIsTgl () = 1 then 0x46030 + 4 * tc else 0x46038 + 8 * tc
let tcTbtPllEn = 0x46020
let tcClkSel (tc: int) = 0x46100 + 4 * (tc + 3)
// ICL_DPCLKA_CFGCR0_TC_CLK_OFF(tc): bits 12..14 for TC1..3, 21.. from TC4.
let tcClkOffBit (tc: int) = if tc < 4 then 12 + tc else 21 + tc - 4

// Per-port state.  Mode: 0 disconnected, 1 DP-alt, 2 TBT-alt, 3 legacy.
let tcMax = 6
let tcMode : int[] = Array.zeroCreate 6
let tcLanes : int[] = Array.zeroCreate 6
let tcPinAsg : int[] = Array.zeroCreate 6
let tcColdHeld : int[] = Array.zeroCreate 6     // TGL: port holds a TC-cold block
let mutable tcTbtUsers = 0
let mutable tcColdRefs = 0

// TGL_PCODE_TCCOLD request, 3 tries 1 ms apart (tgl_tc_cold_request).
let tcColdRequest (block: int) =
    let mutable ok = 0
    let mutable tries = 0
    while ok = 0 && tries < 3 do
        let r = mdPcode 0x26 (if block = 1 then 0 else 1)
        if r >= 0 && (block = 0 || (r &&& 1) = 0) then ok <- 1
        else delayUs 1000
        tries <- tries + 1
    if ok = 0 then
        putS "[MODESET] TC cold "
        if block = 0 then putS "un"
        putS "block failed\n"
    ok

// Counted TC-cold block (TGL; ADL-P blocks through the AUX wells instead).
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

// Port tc's own block, held from connect / adopt to disconnect.
let tcColdHold (tc: int) =
    if tcColdHeld.[tc] = 1 then 1
    else
    let ok = tcColdBlock ()
    if ok = 1 && tcIsTgl () = 1 then tcColdHeld.[tc] <- 1
    ok

let tcColdRelease (tc: int) =
    if tcColdHeld.[tc] = 1 then
        tcColdHeld.[tc] <- 0
        tcColdUnblock ()

// A register read all-ones: the TCSS is in TC-cold.
let tcAllOnes (v: int) = if (v &&& 0xFFFF) = 0xFFFF && ((v >>> 16) &&& 0xFFFF) = 0xFFFF then 1 else 0

// tgl_tc_phy_init: FIA1 DFLEXDPSP MODULAR_FIA (bit 4), read with TC-cold blocked.
let tcInitTgl () =
    if tcIsTgl () = 1 then
        let ok = tcColdBlock ()
        let sp = intelRd (0x163000 + 0x8A0)
        if ok = 1 then tcColdUnblock ()
        tcModular <- if tcAllOnes sp = 0 && (sp &&& (1 <<< 4)) <> 0 then 1 else 0
        putS "[MODESET] TC: "
        putS (if tcModular = 1 then "modular FIA\n" else "FIA1 only\n")

let tcPutMode (m: int) =
    if m = 1 then putS "DP-alt"
    elif m = 2 then putS "TBT-alt"
    elif m = 3 then putS "legacy"
    else putS "disconnected"

// Live status, ADL-P (adlp_tc_phy_hpd_live_status): north DE HPD ISR for
// DP-alt (16+tc) / TBT (tc), SDEISR for legacy (24+tc).
let tcLiveAdlp (tc: int) =
    let de = intelRd 0x44470
    if (de >>> (16 + tc)) &&& 1 = 1 then 1
    elif (de >>> tc) &&& 1 = 1 then 2
    elif ((intelRd 0xC4000) >>> (24 + tc)) &&& 1 = 1 then 3
    else 0

// TGL (icl_tc_phy_hpd_live_status): FIA DFLEXDPSP TC / TBT live state and
// SDEISR, read with TC-cold blocked; all-ones = TC-cold, nothing connected.
let tcLiveTgl (tc: int) =
    let held = tcColdHeld.[tc]
    let ok = if held = 1 then 1 else tcColdBlock ()
    let sp = intelRd (tcFia tc + 0x8A0)
    let sde = intelRd 0xC4000
    if held = 0 && ok = 1 then tcColdUnblock ()
    let idx = tcFiaIdx tc
    let cold = tcAllOnes sp
    if cold = 0 && (sp >>> (8 * idx + 5)) &&& 1 = 1 then 1
    elif cold = 0 && (sp >>> (8 * idx + 6)) &&& 1 = 1 then 2
    elif (sde >>> (24 + tc)) &&& 1 = 1 then 3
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
    while (intelRd (tcDkl tc + 0x36C)) &&& (1 <<< 15) = 0 && n < 10000 do
        delayUs 1
        n <- n + 1
    let health = ((intelRd (tcDkl tc + 0x36C)) >>> 15) &&& 1
    mdRmw (tcDdiBuf tc) 0 (1 <<< 6)                 // take PHY ownership
    let ready = ((intelRd (tcStatus tc)) >>> 2) &&& 1
    let fia = tcFia tc
    let idx = tcFiaIdx tc
    let sp = intelRd (fia + 0x8A0)
    let asg = (sp >>> (8 * idx)) &&& 0xF
    tcPinAsg.[tc] <- ((intelRd (fia + 0x880)) >>> (4 * idx)) &&& 0xF
    let pms = ((intelRd (fia + 0x890)) >>> idx) &&& 1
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

// PHY microcontroller health after the AUX USBC well came up
// (icl_tc_phy_aux_power_well_enable, display 12+): DKL_CMN_UC_DW_27 bit 15.
let tcUcHealth (tc: int) =
    tcSel tc 0x236C
    let mutable n = 0
    while (intelRd (tcDkl tc + 0x36C)) &&& (1 <<< 15) = 0 && n < 10000 do
        delayUs 1
        n <- n + 1
    ((intelRd (tcDkl tc + 0x36C)) >>> 15) &&& 1

// FIA DFLEXDPCSSS DP_PHY_MODE_STATUS_NOT_SAFE: display owns the PHY (TGL).
let tcOwnFia (tc: int) (take: int) =
    let b = 1 <<< (tcFiaIdx tc)
    if take = 1 then mdRmw (tcFia tc + 0x894) 0 b else mdRmw (tcFia tc + 0x894) b 0

let tcConnectFailLog (tc: int) (cold: int) (ready: int) (w: int) (health: int) (lanes: int) =
    putS "[MODESET] TC"
    putd (tc + 1)
    putS " connect failed: tc-cold block "
    putd cold
    putS " ready "
    putd ready
    putS " well "
    putd w
    putS " uc "
    putd health
    putS " lanes "
    putd lanes
    nl ()

// TGL connect (icl_tc_phy_connect): block TC-cold (pcode), DP-alt / legacy:
// PHY ready, take ownership in the FIA, pin / lane assignment, re-check the
// DP-alt live state; then the port's AUX well (USBC, TBT for a tunnel)
// and, for USBC, the PHY uC health.
let tcConnectTgl (tc: int) (mode: int) =
    tcMode.[tc] <- 0
    let port = tc + 3
    let cold = tcColdHold tc
    let fia = tcFia tc
    let idx = tcFiaIdx tc
    let ready = if mode = 2 then 1 else ((intelRd (fia + 0x890)) >>> idx) &&& 1
    if cold = 1 && mode <> 2 && (ready = 1 || mode = 3) then tcOwnFia tc 1
    let asg = ((intelRd (fia + 0x8A0)) >>> (8 * idx)) &&& 0xF
    tcPinAsg.[tc] <- if mode = 2 then 0 else ((intelRd (fia + 0x880)) >>> (4 * idx)) &&& 0xF
    tcLanes.[tc] <- if mode = 1 then tcPopcount asg else 4
    let live = if mode = 1 then tcLiveTgl tc else mode
    mdAuxIo.[port] <- if mode = 2 then 1 <<< 11 else 0
    let w = if cold = 1 then mdWellOn regPwrAux (tcAuxWell tc mode) else 0
    let health = if mode = 2 || w = 0 then w else tcUcHealth tc
    let ok = if cold = 1 && (ready = 1 || mode = 3) && live = mode && tcLanes.[tc] > 0 && w = 1 && health = 1 then 1 else 0
    if ok = 1 then tcMode.[tc] <- mode
    else
        tcConnectFailLog tc cold ready w health tcLanes.[tc]
        if mode <> 2 then tcOwnFia tc 0
        let _ = mdWellOff regPwrAux (tcAuxWell tc mode)
        mdAuxIo.[port] <- 0
        tcColdRelease tc
    ok

let tcConnect (tc: int) (mode: int) = if tcIsTgl () = 1 then tcConnectTgl tc mode else tcConnectAdlp tc mode

// Disconnect (icl / adlp_tc_phy_disconnect): release ownership (DP-alt,
// legacy), drop the AUX well, unblock TC-cold.
let tcDisconnect (tc: int) =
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
    let dmin = if isDp = 1 then 8100000 else 7992000
    let dmax = if isDp = 1 then 8100000 else 10000000
    let mutable dco = 0
    let mutable i = 0
    while dco = 0 && i < 4 do
        let div1 = if i = 0 then 7 elif i = 1 then 5 elif i = 2 then 3 else 2
        let mutable div2 = 10
        while dco = 0 && div2 > 0 do
            let d = div1 * div2 * clock * 5
            if d >= dmin && d <= dmax then
                dco <- d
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
    let rf = mdRefKHz
    let m1 = 2
    let m2int = dco / (rf * m1)
    let m2rem = dco % (rf * m1)
    let frac = (m2rem * (1 <<< 22)) / (rf * m1)
    let ndiv = if rf = 38400 then 2 else 1
    let trim = if rf = 24000 then 25 else 28
    let tdcT = (2000000000 / (132 * rf) + 5) / 10
    let ffg = if m2rem > 0 then (m1 * 100000000) / (dco * 3 / 10) else 0
    let prop = if dco >= 9000000 then 5 else 4
    let integ = if dco >= 9000000 then 10 else 8
    tcPDiv0 <- (integ <<< 16) ||| (prop <<< 12) ||| (m1 <<< 8) ||| m2int
    tcPDiv1 <- (trim <<< 16) ||| tdcT
    tcPSsc <- (ndiv <<< 29) ||| (4 <<< 11)
    tcPBias <- (if frac <> 0 then 1 <<< 30 else 0) ||| (frac <<< 8)
    tcPTdc <- ffg
    if m2int > 255 then 0 else 1

// mg_pll_enable on display 12+: power, dkl_pll_write (RMW), enable, lock.
let tcPllOn (tc: int) =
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
        intelWr 0x16429C cfg0                       // TGL_DPLL_CFGCR0(TBT PLL)
        intelWr 0x1642A0 0                          // TGL_DPLL_CFGCR1(TBT PLL)
        let _ = intelRd 0x1642A0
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
    let m = tcMode.[tc]
    if m = 2 then
        let _ = tcTbtPllOn ()
        intelWr (tcClkSel tc) (tcTbtClkSel rate)
        mdRmw 0x164280 (1 <<< (tcClkOffBit tc)) 0
        1
    else
    let fia = tcFia tc
    let sh = 4 * tcFiaIdx tc
    let mle = if lanes = 1 then 1 elif lanes = 2 then 3 else 0xF
    mdRmw (fia + 0x8C0) (0xF <<< sh) (mle <<< sh)
    let ok = tcCalcPll rate dp
    let l = if ok = 1 then tcPllOn tc else 0
    intelWr (tcClkSel tc) (1 <<< 31)                // DDI_CLK_SEL_MG
    mdRmw 0x164280 (1 <<< (tcClkOffBit tc)) 0
    l

let tcClocksOff (tc: int) =
    mdRmw 0x164280 0 (1 <<< (tcClkOffBit tc))
    intelWr (tcClkSel tc) 0
    if tcMode.[tc] = 2 then tcTbtPllOff () else tcPllOff tc

// icl_program_mg_dp_mode (display 12/13, incl. Wa_14018221282 re-check).
let tcDpMode (tc: int) (width: int) =
    if tcMode.[tc] <> 2 then
        let x1 = 1 <<< 6
        let x2 = 1 <<< 7
        let mutable l0 = (tcRd tc 0x00A0) &&& ~~~(x1 ||| x2)
        let mutable l1 = (tcRd tc 0x10A0) &&& ~~~(x1 ||| x2)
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
        if tcRd tc 0x00A0 <> l0 then tcWr tc 0x00A0 l0
        if tcRd tc 0x10A0 <> l1 then tcWr tc 0x10A0 l1

// adlp_tbt_to_dp_alt_switch_wa (ADL-P only): clear DKL_PCS_DW5 core soft reset.
let tcSoftResetWa (tc: int) =
    if tcMode.[tc] <> 2 && tcIsTgl () = 0 then
        tcRmw tc 0x0014 (1 <<< 11) 0
        tcRmw tc 0x1014 (1 <<< 11) 0

// ----------------------------------------------------------------------------
// DKL drive levels.  Entry = vswing, preshoot, de-emphasis.
// ----------------------------------------------------------------------------
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let tcTransDpHbr : int[] =
    [| 7; 0; 0x01;  5; 0; 0x06;  2; 0; 0x0B;  0; 0; 0x17;  5; 0; 0x00
       2; 0; 0x08;  0; 0; 0x14;  2; 0; 0x00;  0; 0; 0x0B;  0; 0; 0x00 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let tcTransDpHbr2 : int[] =
    [| 7; 0; 0x00;  5; 0; 0x04;  2; 0; 0x0A;  0; 0; 0x18;  5; 0; 0x00
       2; 0; 0x06;  0; 0; 0x14;  2; 0; 0x00;  0; 0; 0x09;  0; 0; 0x00 |]
// TGL: tgl_dkl_phy_trans_dp_hbr / _hbr2.
let tcTglTransDpHbr : int[] =
    [| 7; 0; 0x00;  5; 0; 0x05;  2; 0; 0x0B;  0; 0; 0x18;  5; 0; 0x00
       2; 0; 0x08;  0; 0; 0x14;  2; 0; 0x00;  0; 0; 0x0B;  0; 0; 0x00 |]
let tcTglTransDpHbr2 : int[] =
    [| 7; 0; 0x00;  5; 0; 0x05;  2; 0; 0x0B;  0; 0; 0x19;  5; 0; 0x00
       2; 0; 0x08;  0; 0; 0x14;  2; 0; 0x00;  0; 0; 0x0B;  0; 0; 0x00 |]
[<Immutable>]   // RC.md 9.3: filled by its initialiser, never written
let tcTransHdmi : int[] =
    [| 7; 0; 0;  6; 0; 0;  4; 0; 0;  2; 0; 0;  0; 0; 0
       0; 0; 5;  0; 0; 6;  0; 0; 7;  0; 0; 8;  0; 0; 0xA |]
let tcHdmiDefaultLevel = 9

let tcLevelVal (t: int[]) (level: int) =
    let e = level * 3
    (t.[e + 1] <<< 13) ||| (t.[e + 2] <<< 8) ||| t.[e]

// tgl_dkl_phy_set_signal_levels (TGL; ADL-P past display stepping D0):
// tgl_get_dkl_buf_trans / adlp_get_dkl_buf_trans.
let tcDpTable (rate: int) =
    if tcIsTgl () = 1 then (if rate > 270000 then tcTglTransDpHbr2 else tcTglTransDpHbr)
    elif rate > 270000 then tcTransDpHbr2
    else tcTransDpHbr

let tcSetLevels (tc: int) (hdmi: int) (rate: int) (level: int) =
    if tcMode.[tc] <> 2 then
        let t = if hdmi = 1 then tcTransHdmi else tcDpTable rate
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

// DDI_BUF_CTL extras on a TC port (intel_ddi_init_dp_buf_reg): lane
// stagger (symbols per 100 ns, display 11..13); ADL-P also the PHY link
// rate and PHY ownership (TGL keeps ownership in the FIA).
let tcBufBits (tc: int) (dp: int) (rate: int) =
    let own = if tcMode.[tc] <> 2 && tcIsTgl () = 0 then 1 <<< 6 else 0
    if dp = 0 then own
    else
    let lr = if rate = 162000 then 0 elif rate = 216000 then 4 elif rate = 243000 then 5 elif rate = 270000 then 1
             elif rate = 324000 then 6 elif rate = 432000 then 7 elif rate = 540000 then 2 else 3
    let stagger = (rate + 9999) / 10000
    let lr = if tcIsTgl () = 1 then 0 else lr <<< 20
    own ||| lr ||| (stagger <<< 8)

// A port firmware already brought up (GOP / seeded handoff): record its mode
// and lane assignment without touching ownership (icl_tc_phy_get_hw_state:
// TGL keeps TC-cold blocked for a connected port).
let tcAdopt (tc: int) =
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
        tcLanes.[tc] <- if m = 3 then 4 else tcPopcount (((intelRd (fia + 0x8A0)) >>> (8 * idx)) &&& 0xF)
        tcPinAsg.[tc] <- ((intelRd (fia + 0x880)) >>> (4 * idx)) &&& 0xF
    m
