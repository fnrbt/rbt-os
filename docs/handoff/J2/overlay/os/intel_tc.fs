[<AutoOpen>]
module IntelTc

// ============================================================================
// ADL-P Type-C ports TC1..TC4 (enum port D..G) with Dekel PHYs (track J2).
//
// As i915's adlp_tc_phy_ops (intel_tc.c), dkl_pll_* (intel_dpll_mgr.c) and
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

let tcHipReg = 0x1010A0
let tcDkl (tc: int) = 0x168000 + 0x1000 * tc

// Select the bank of DKL register `reg` (bank = reg >> 12) for port tc.
let tcSel (tc: int) (reg: int) = intelWr tcHipReg ((reg >>> 12) <<< (8 * tc))
let tcRd (tc: int) (reg: int) =
    tcSel tc reg
    intelRd (tcDkl tc + (reg &&& 0xFFF))
let tcWr (tc: int) (reg: int) (v: int) =
    tcSel tc reg
    intelWr (tcDkl tc + (reg &&& 0xFFF)) v
let tcRmw (tc: int) (reg: int) (clr: int) (set: int) =
    let v = tcRd tc reg
    tcWr tc reg ((v &&& ~~~clr) ||| set)

let tcFia (tc: int) = if tc < 2 then 0x163000 else 0x16E000
let tcFiaIdx (tc: int) = tc % 2
let tcDdiBuf (tc: int) = 0x64300 + 0x100 * tc
let tcStatus (tc: int) = 0x161500 + 4 * tc
let tcPllEn (tc: int) = 0x46038 + 8 * tc
let tcTbtPllEn = 0x46020
let tcClkSel (tc: int) = 0x46100 + 4 * (tc + 3)
let tcClkOffBit (tc: int) = 12 + tc

// Per-port state.  Mode: 0 disconnected, 1 DP-alt, 2 TBT-alt, 3 legacy.
let tcMode : int[] = Array.zeroCreate 4
let tcLanes : int[] = Array.zeroCreate 4
let tcPinAsg : int[] = Array.zeroCreate 4
let mutable tcTbtUsers = 0

let tcPutMode (m: int) =
    if m = 1 then putS "DP-alt"
    elif m = 2 then putS "TBT-alt"
    elif m = 3 then putS "legacy"
    else putS "disconnected"

// Live status (adlp_tc_phy_hpd_live_status): north DE HPD ISR for DP-alt
// (16+tc) / TBT (tc), SDEISR for legacy (24+tc).
let tcLiveMode (tc: int) =
    let de = intelRd 0x44470
    if (de >>> (16 + tc)) &&& 1 = 1 then 1
    elif (de >>> tc) &&& 1 = 1 then 2
    elif ((intelRd 0xC4000) >>> (24 + tc)) &&& 1 = 1 then 3
    else 0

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
let tcConnect (tc: int) (mode: int) =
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

let tcDisconnect (tc: int) =
    let m = tcMode.[tc]
    if m <> 0 then
        if m <> 2 then mdRmw (tcDdiBuf tc) (1 <<< 6) 0
        let _ = mdWellOff regPwrAux (tcAuxWell tc m)
        mdAuxIo.[tc + 3] <- 0
        tcMode.[tc] <- 0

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
        intelWr 0x163284 cfg0
        intelWr 0x163288 0
        let _ = intelRd 0x163288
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

// adlp_tbt_to_dp_alt_switch_wa: clear DKL_PCS_DW5 core soft reset.
let tcSoftResetWa (tc: int) =
    if tcMode.[tc] <> 2 then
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
let tcTransHdmi : int[] =
    [| 7; 0; 0;  6; 0; 0;  4; 0; 0;  2; 0; 0;  0; 0; 0
       0; 0; 5;  0; 0; 6;  0; 0; 7;  0; 0; 8;  0; 0; 0xA |]
let tcHdmiDefaultLevel = 9

let tcLevelVal (t: int[]) (level: int) =
    let e = level * 3
    (t.[e + 1] <<< 13) ||| (t.[e + 2] <<< 8) ||| t.[e]

// tgl_dkl_phy_set_signal_levels (ADL-P, display stepping past D0).
let tcSetLevels (tc: int) (hdmi: int) (rate: int) (level: int) =
    if tcMode.[tc] <> 2 then
        let t = if hdmi = 1 then tcTransHdmi elif rate > 270000 then tcTransDpHbr2 else tcTransDpHbr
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

// DDI_BUF_CTL extras on an ADL-P TC port (intel_ddi_init_dp_buf_reg):
// PHY link rate, lane stagger (symbols per 100 ns), PHY ownership.
let tcBufBits (tc: int) (dp: int) (rate: int) =
    let own = if tcMode.[tc] <> 2 then 1 <<< 6 else 0
    if dp = 0 then own
    else
    let lr = if rate = 162000 then 0 elif rate = 216000 then 4 elif rate = 243000 then 5 elif rate = 270000 then 1
             elif rate = 324000 then 6 elif rate = 432000 then 7 elif rate = 540000 then 2 else 3
    let stagger = (rate + 9999) / 10000
    own ||| (lr <<< 20) ||| (stagger <<< 8)

// A port firmware already brought up (GOP / seeded handoff): record its mode
// and lane assignment without touching ownership or the AUX well.
let tcAdopt (tc: int) =
    let m = tcLiveMode tc
    tcMode.[tc] <- m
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
