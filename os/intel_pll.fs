[<AutoOpen>]
module IntelPll

// ============================================================================
// Clocks for the combo PHY ports (track J2): DPLL divider calculation as in
// i915 intel_dpll_mgr.c (icl_calc_dp_combo_pll table / icl_calc_wrpll for
// HDMI), DPLL enable/disable, DDI clock mux (DPCLKA), and the combo PHY
// signal levels from the DDI buffer translation tables
// (intel_ddi_buf_trans.c, icl_combo_phy_set_signal_levels).
// ============================================================================

// ADL-S: DPLL0..3 (DPLL2 uses the DPLL4 CFGCR registers).  ADL-P: DPLL0/1
// feed the combo PHYs (TC PLLs are separate).
let mdPllEnRegs : int[] = [| 0x46010; 0x46014; 0x46018; 0x46030 |]
let mdPllCfg0Regs : int[] = [| 0x164284; 0x16428C; 0x164294; 0x1642C0 |]
let mdPllCfg1Regs : int[] = [| 0x164288; 0x164290; 0x164298; 0x1642C4 |]
let mdPllCount () = (mdI ()).PllCount

let mdPllUsers : int[] = Array.zeroCreate 4     // bit mask of output slots
let mdPllCfg0 : int[] = Array.zeroCreate 4
let mdPllCfg1 : int[] = Array.zeroCreate 4

let pllEnable = 1 <<< 31
let pllLock = 1 <<< 30
let pllPowerEnable = 1 <<< 27
let pllPowerState = 1 <<< 26

// Ref for WRPLL math: 38.4 MHz counts as 19.2 (the DPLL divides it).
let mdWrpllRef () = if mdRefKHz = 38400 then 19200 else mdRefKHz

// cfgcr fields: CFGCR0 = fraction << 10 | integer; CFGCR1 = qdiv_ratio << 10 |
// qdiv_mode << 9 | kdiv << 6 | pdiv << 2 (TGL+: CFSELOVRD normal xtal = 0).
let mdCfg1 (qratio: int) (qmode: int) (kdiv: int) (pdiv: int) =
    (qratio <<< 10) ||| (qmode <<< 9) ||| (kdiv <<< 6) ||| (pdiv <<< 2)

// Wa_22010492432 (ADL-S/ADL-P with a 38.4 MHz ref): half the fraction.
let mdFrac (f: int) = if mdRefKHz = 38400 then (f + 1) / 2 else f

// DP: fixed table per link rate (icl_dp_combo_pll_{24MHz,19_2MHz}_values):
// rate kHz; integer; fraction; pdiv; kdiv; qmode; qratio.
let mdDpPll24 : int[] =
    [| 540000; 0x151; 0x4000; 2; 1; 0; 0
       270000; 0x151; 0x4000; 2; 2; 0; 0
       162000; 0x151; 0x4000; 4; 2; 0; 0
       324000; 0x151; 0x4000; 4; 1; 0; 0
       216000; 0x168; 0x0000; 1; 2; 1; 2
       432000; 0x168; 0x0000; 1; 2; 0; 0
       648000; 0x195; 0x0000; 2; 1; 0; 0
       810000; 0x151; 0x4000; 1; 1; 0; 0 |]
let mdDpPll19 : int[] =
    [| 540000; 0x1A5; 0x7000; 2; 1; 0; 0
       270000; 0x1A5; 0x7000; 2; 2; 0; 0
       162000; 0x1A5; 0x7000; 4; 2; 0; 0
       324000; 0x1A5; 0x7000; 4; 1; 0; 0
       216000; 0x1C2; 0x0000; 1; 2; 1; 2
       432000; 0x1C2; 0x0000; 1; 2; 0; 0
       648000; 0x1FA; 0x2000; 2; 1; 0; 0
       810000; 0x1A5; 0x7000; 1; 1; 0; 0 |]

let mutable mdCalcCfg0 = 0
let mutable mdCalcCfg1 = 0
let mutable mdCalcIsHdmi = 0
let mutable mdCalcDpRate = 0

let mdCalcDpPll (rate: int) =
    mdCalcIsHdmi <- 0
    mdCalcDpRate <- rate
    if mdHas featSklDpll = 1 then
        let code = IntelScanout.sklDpLinkRateCode rate
        if code < 0 then 0
        else
            mdCalcCfg0 <- code
            mdCalcCfg1 <- 0
            1
    else
    let t = if mdRefKHz = 24000 then mdDpPll24 else mdDpPll19
    let mutable ok = 0
    let mutable i = 0
    while i < t.Length do
        if t.[i] = rate then
            mdCalcCfg0 <- ((mdFrac t.[i + 2]) <<< 10) ||| t.[i + 1]
            mdCalcCfg1 <- mdCfg1 t.[i + 6] t.[i + 5] t.[i + 4] t.[i + 3]
            ok <- 1
        i <- i + 7
    ok

// HDMI: icl_calc_wrpll.  afe = 5 x port clock; the divider putting the DCO
// closest to the middle of [7998, 10000] MHz wins.
let mdWrpllDividers : int[] =
    [| 2; 4; 6; 8; 10; 12; 14; 16; 18; 20; 24; 28; 30; 32; 36; 40
       42; 44; 48; 50; 52; 54; 56; 60; 64; 66; 68; 70; 72; 76; 78; 80
       84; 88; 90; 92; 96; 98; 100; 102; 3; 5; 7; 9; 15; 21 |]

let mutable mdWpP = 0
let mutable mdWpQ = 0
let mutable mdWpK = 0

// icl_wrpll_get_multipliers
let mdWrpllMult (d: int) =
    mdWpP <- 0
    mdWpQ <- 1
    mdWpK <- 1
    if d % 2 = 0 then
        if d = 2 then
            mdWpP <- 2
        elif d % 4 = 0 then
            mdWpP <- 2
            mdWpQ <- d / 4
            mdWpK <- 2
        elif d % 6 = 0 then
            mdWpP <- 3
            mdWpQ <- d / 6
            mdWpK <- 2
        elif d % 5 = 0 then
            mdWpP <- 5
            mdWpQ <- d / 10
            mdWpK <- 2
        elif d % 14 = 0 then
            mdWpP <- 7
            mdWpQ <- d / 14
            mdWpK <- 2
    else
        if d = 3 || d = 5 || d = 7 then mdWpP <- d
        else
            mdWpP <- d / 3
            mdWpK <- 3

let mdPdivReg (p: int) = if p = 2 then 1 elif p = 3 then 2 elif p = 5 then 4 else 8
let mdKdivReg (k: int) = if k = 1 then 1 elif k = 2 then 2 else 4

let mdCalcWrpll (portClock: int) =
    mdCalcIsHdmi <- 1
    mdCalcDpRate <- 0
    if portClock <= 0 then 0
    elif mdHas featSklDpll = 1 then
        let struct (ok, c1, c2) = IntelScanout.sklCalcWrpll portClock
        if ok then
            mdCalcCfg0 <- c1
            mdCalcCfg1 <- c2
            1
        else 0
    else
    let refKHz = mdWrpllRef ()
    if refKHz <= 0 then 0
    else
    let afe = int64 portClock * 5L
    let dcoMin = 7998000L
    let dcoMax = 10000000L
    let mid = (dcoMin + dcoMax) / 2L
    let mutable bestDiv = 0
    let mutable bestDco = 0L
    let mutable bestCent = dcoMax - dcoMin
    let mutable i = 0
    while i < mdWrpllDividers.Length do
        let dco = afe * int64 mdWrpllDividers.[i]
        if dco <= dcoMax && dco >= dcoMin then
            let c = if dco > mid then dco - mid else mid - dco
            if c < bestCent then
                bestCent <- c
                bestDiv <- mdWrpllDividers.[i]
                bestDco <- dco
        i <- i + 1
    if bestDiv = 0 then 0
    else
    mdWrpllMult bestDiv
    let dco = int (bestDco * 32768L / int64 refKHz)
    let qmode = if mdWpQ = 1 then 0 else 1
    mdCalcCfg0 <- ((mdFrac (dco &&& 0x7FFF)) <<< 10) ||| (dco >>> 15)
    mdCalcCfg1 <- mdCfg1 mdWpQ qmode (mdKdivReg mdWpK) (mdPdivReg mdWpP)
    1

// Pick a DPLL for `slot` with the computed cfg: share one already running
// with the same dividers (as intel_find_shared_dpll), else the lowest free.
let mdPllAlloc (slot: int) =
    if slot < 0 || slot >= 31 then -1
    else
    let lo = if mdHas featSklDpll = 1 && mdCalcIsHdmi = 1 then 1 else 0
    let count = gpuMin mdPllUsers.Length (mdPllCount ())
    let mutable pick = -1
    let mutable i = lo
    while i < count do
        if pick < 0 && mdPllUsers.[i] <> 0 && mdPllCfg0.[i] = mdCalcCfg0 && mdPllCfg1.[i] = mdCalcCfg1 then pick <- i
        i <- i + 1
    i <- lo
    while i < count do
        if pick < 0 && mdPllUsers.[i] = 0 then pick <- i
        i <- i + 1
    if pick >= 0 then
        mdPllUsers.[pick] <- mdPllUsers.[pick] ||| (1 <<< slot)
        mdPllCfg0.[pick] <- mdCalcCfg0
        mdPllCfg1.[pick] <- mdCalcCfg1
    pick

// SKL DPLL0..3 enable (LCPLL1/2, WRPLL1/2). DPLL0 drives CDCLK and is never
// reprogrammed here; HDMI uses DPLL1..3 with CFGCR1/2 + DPLL_CTRL1.
let mdSklPllOn (pll: int) =
    if pll < 0 || pll >= mdPllCfg0.Length then 0
    else
    let ctl = IntelScanout.sklDpllCtlReg pll
    let lockBit = 1 <<< (pll * 8)
    let lcpll = intelRd (0x6C060 * 1<regoff>)
    if ctl < 0 || lcpll = -1 then 0
    elif lcpll &&& lockBit <> 0 then 1
    elif pll = 0 then 0
    else
    let ctrl1 =
        if mdCalcIsHdmi = 1 then IntelScanout.sklDpllCtrl1Hdmi pll
        else IntelScanout.sklDpllCtrl1Dp pll mdCalcDpRate false
    if ctrl1 < 0 then 0
    else
    if mdCalcIsHdmi = 1 then
        let c1Reg = IntelScanout.sklDpllCfgcr1Reg pll
        let c2Reg = IntelScanout.sklDpllCfgcr2Reg pll
        intelWr (c1Reg * 1<regoff>) mdPllCfg0.[pll]
        intelWr (c2Reg * 1<regoff>) mdPllCfg1.[pll]
        let _ = intelRd (c2Reg * 1<regoff>)
        ()
    mdRmw 0x6C058 (IntelScanout.sklDpllCtrl1Mask pll) ctrl1
    mdRmw ctl 0 pllEnable
    let l = mdWait 0x6C060 lockBit lockBit 500
    putS "[MODESET] SKL DPLL"
    putd pll
    mdHex " CFGCR1=" mdPllCfg0.[pll]
    mdHex " CFGCR2=" mdPllCfg1.[pll]
    if l = 1 then putS " locked\n" else putS " LOCK TIMEOUT\n"
    l

// combo_pll_enable: power, dividers, enable, lock.
let mdPllOn (pll: int) =
    if mdHas featSklDpll = 1 then mdSklPllOn pll
    elif pll < 0 || pll >= mdPllEnRegs.Length then 0
    else
    let en = mdPllEnRegs.[pll]
    let enVal = intelRd (en * 1<regoff>)
    if enVal = -1 then 0
    elif enVal &&& pllLock <> 0 then 1
    else
    mdRmw en 0 pllPowerEnable
    let p = mdWait en pllPowerState pllPowerState 100
    intelWr (mdPllCfg0Regs.[pll] * 1<regoff>) mdPllCfg0.[pll]
    intelWr (mdPllCfg1Regs.[pll] * 1<regoff>) mdPllCfg1.[pll]
    let _ = intelRd (mdPllCfg1Regs.[pll] * 1<regoff>)
    mdRmw en 0 pllEnable
    let l = mdWait en pllLock pllLock 500
    putS "[MODESET] DPLL"
    putd pll
    mdHex " CFGCR0=" mdPllCfg0.[pll]
    mdHex " CFGCR1=" mdPllCfg1.[pll]
    if p = 1 && l = 1 then putS " locked\n" else putS " LOCK TIMEOUT\n"
    p &&& l

// icl_pll_disable: clear enable, wait unlock, power off.
let mdPllOff (pll: int) =
    if mdHas featSklDpll = 1 then
        // Never turn off DPLL0 (LCPLL1 drives CDCLK on SKL/KBL).
        if pll >= 1 && pll <= 3 then
            let ctl = IntelScanout.sklDpllCtlReg pll
            mdRmw ctl pllEnable 0
            let _ = mdWait 0x6C060 (1 <<< (pll * 8)) 0 500
            ()
    elif pll >= 0 && pll < mdPllEnRegs.Length then
        let en = mdPllEnRegs.[pll]
        mdRmw en pllEnable 0
        let _ = mdWait en pllLock 0 500
        mdRmw en pllPowerEnable 0
        let _ = mdWait en pllPowerState 0 100
        ()

let mdPllRelease (slot: int) (pll: int) =
    if slot >= 0 && slot < 31 && pll >= 0 && pll < mdPllUsers.Length then
        mdPllUsers.[pll] <- mdPllUsers.[pll] &&& ~~~(1 <<< slot)
        if mdPllUsers.[pll] = 0 then mdPllOff pll

// ----------------------------------------------------------------------------
// DDI clock mux.  ADL-S: ADLS_DPCLKA_CFGCR(phy) (0x164280 for phy A..C,
// 0x1642BC for D, E), select at (phy % 3) * 2.  ADL-P: ICL_DPCLKA_CFGCR0,
// select at phy * 2.  Clock-off bits (both): A 10, B 11, C 24, D 4, E 5.
// ----------------------------------------------------------------------------
let mdClkOffBits : int[] = [| 10; 11; 24; 4; 5 |]
let mdDpclkaReg (phy: int) = if phy >= (mdI ()).DpclkaHiPhy then 0x1642BC else 0x164280
let mdDpclkaShift (phy: int) =
    let m = (mdI ()).DpclkaMod
    if m > 0 then (phy % m) * 2 else 0

let mdDdiClockOn (phy: int) (pll: int) =
    if mdHas featSklDpll = 1 then
        let v = IntelScanout.sklDpllCtrl2Port phy pll
        if v >= 0 then mdRmw 0x6C05C (IntelScanout.sklDpllCtrl2Mask phy) v
    elif phy >= 0 && phy < mdClkOffBits.Length && pll >= 0 && pll <= 3 && (mdI ()).DpclkaMod > 0 then
        let r = mdDpclkaReg phy
        let sh = mdDpclkaShift phy
        mdRmw r (3 <<< sh) (pll <<< sh)
        mdRmw r (1 <<< mdClkOffBits.[phy]) 0

let mdDdiClockOff (phy: int) =
    if mdHas featSklDpll = 1 then
        if phy >= 0 && phy <= 4 then mdRmw 0x6C05C 0 (1 <<< (15 + phy))
    elif phy >= 0 && phy < mdClkOffBits.Length then
        mdRmw (mdDpclkaReg phy) 0 (1 <<< mdClkOffBits.[phy])

// ----------------------------------------------------------------------------
// Signal levels.  Entry = NT swing select, DW7 n_scalar, DW4 cursor coeff,
// post cursor 2, post cursor 1 (intel_ddi_buf_trans icl entries).
// DP levels index (vswing, pre-emphasis): 0..3/0..3 -> 0,1,2,3,4,5,6,7,8,9
// ----------------------------------------------------------------------------
// (combo buf-trans tables: device info, intel_platforms.fs)
let mdHdmiDefaultLevel = 6

// Table for an output: hdmi = 1 for TMDS; rate = port clock (kHz).  eDP
// without a low-vswing VBT uses the DP tables (adls/adlp_get_combo_buf_trans).
let mdTransTable (hdmi: int) (rate: int) =
    let i = mdI ()
    if hdmi = 1 then i.TransHdmi
    elif rate > 270000 then i.TransDpHbr2
    else i.TransDpHbr

// (vswing, pre-emphasis) -> table index (intel_ddi_dp_level).
let mdDpLevel (vs: int) (pe: int) =
    let v = gpuMax 0 (gpuMin 3 vs)
    let p = gpuMax 0 (gpuMin 3 pe)
    if v = 0 then p elif v = 1 then 4 + gpuMin p 2 elif v = 2 then 7 + gpuMin p 1 else 9

let mdLoadgen (rate: int) (lanes: int) (ln: int) =
    if rate > 600000 then 0
    elif lanes = 4 then (if ln >= 1 then 1 <<< 31 else 0)
    elif ln = 1 || ln = 2 then 1 <<< 31
    else 0

let mdPhyLane (b: int) (dw: int) (ln: int) = b + phyTxDwLn dw ln

// Program one level on all four lanes (icl_combo_phy_set_signal_levels).
let mdSetLevelsCombo (phy: int) (hdmi: int) (edp: int) (rate: int) (lanes: int) (level: int) =
    let t = mdTransTable hdmi rate
    if phy >= 0 && phy < mdPhyBases.Length && t.Length >= 5 then
        let b = mdPhyBase phy
        let lv = gpuMax 0 (gpuMin (t.Length / 5 - 1) level)
        let e = lv * 5
        // 1. PCS_DW1 common keeper: on for DP/eDP, off for HDMI.
        let pcs = intelRd ((b + phyPcsDw1Ln0) * 1<regoff>)
        if pcs <> -1 then
            let pcs2 = if hdmi = 1 then pcs &&& ~~~(1 <<< 26) else pcs ||| (1 <<< 26)
            intelWr ((b + phyPcsDw1Grp) * 1<regoff>) pcs2
        // 2. loadgen select per lane.
        let mutable ln = 0
        while ln < 4 do
            mdRmw (mdPhyLane b 4 ln) (1 <<< 31) (mdLoadgen rate lanes ln)
            ln <- ln + 1
        // 3. CL_DW5 SUS clock config 11b.
        mdRmw (b + phyClDw5) 0 3
        // 4. clear TX training enable.
        let tx5Clr = intelRd ((mdPhyLane b 5 0) * 1<regoff>)
        if tx5Clr <> -1 then
            intelWr ((b + phyTxDwGrp 5) * 1<regoff>) (tx5Clr &&& ~~~(1 <<< 31))
        // 5. swing / de-emphasis (icl_ddi_combo_vswing_program).
        if edp = 1 then mdRmw (b + phyClDw10) ((1 <<< 14) ||| (1 <<< 15)) 0
        let tx5Raw = intelRd ((mdPhyLane b 5 0) * 1<regoff>)
        if tx5Raw <> -1 then
            let dw5 = tx5Raw &&& ~~~((7 <<< 18) ||| (7 <<< 3) ||| (1 <<< 27) ||| (1 <<< 26) ||| (1 <<< 30) ||| (1 <<< 29))
            intelWr ((b + phyTxDwGrp 5) * 1<regoff>) (dw5 ||| (2 <<< 18) ||| (6 <<< 3) ||| (1 <<< 29))
        let sw = t.[e]
        ln <- 0
        while ln < 4 do
            mdRmw (mdPhyLane b 2 ln) ((1 <<< 15) ||| (7 <<< 11) ||| 0xFF) (((sw >>> 3) <<< 15) ||| ((sw &&& 7) <<< 11) ||| 0x98)
            ln <- ln + 1
        ln <- 0
        while ln < 4 do
            mdRmw (mdPhyLane b 4 ln) ((0x3F <<< 12) ||| (0x3F <<< 6) ||| 0x3F) ((t.[e + 4] <<< 12) ||| (t.[e + 3] <<< 6) ||| t.[e + 2])
            ln <- ln + 1
        ln <- 0
        while ln < 4 do
            mdRmw (mdPhyLane b 7 ln) (0x7F <<< 24) (t.[e + 1] <<< 24)
            ln <- ln + 1
        // 6. set TX training enable to latch.
        let tx5Set = intelRd ((mdPhyLane b 5 0) * 1<regoff>)
        if tx5Set <> -1 then
            intelWr ((b + phyTxDwGrp 5) * 1<regoff>) (tx5Set ||| (1 <<< 31))

// PHY dispatch: slot s.
let mdSetLevels (s: int) (hdmi: int) (edp: int) (rate: int) (lanes: int) (level: int) =
    if mdHas featSklBufTrans = 1 then
        let port = (mdPt s).Port
        let kind = if hdmi = 1 then 2 elif edp = 1 then 1 else 0
        let count = IntelScanout.sklDdiBufTransCount mdSklSku kind port
        let lv =
            if hdmi = 1 then IntelScanout.sklHdmiDefaultEntry
            elif count > 0 && level >= count then count - 1
            else level
        let _ =
            IntelScanout.sklDdiBufTransSetSignalLevelsFor
                (mdSklIsKbl = 1) port mdSklSku kind lanes lv 0
                (fun r -> intelRd (r * 1<regoff>))
                (fun r v -> intelWr (r * 1<regoff>) v)
        ()
    elif mdPhyType s = phyDkl then tcSetLevels (mdPt s).Tc hdmi rate level
    elif mdPhyType s = phySnps then snpsSetLevels (mdPt s).Phy hdmi level
    else mdSetLevelsCombo (mdPt s).Phy hdmi edp rate lanes level

// intel_ddi_power_up_lanes: CL_DW10 power down none (4 lanes).
let mdPowerUpLanesCombo (phy: int) (lanes: int) =
    if phy >= 0 && phy < mdPhyBases.Length then
        let b = mdPhyBase phy
        let pd = if lanes = 4 then 0 elif lanes = 2 then 0xC else 0xE
        mdRmw (b + phyClDw10) (0xF <<< 4) (pd <<< 4)

let mdPowerUpLanes (s: int) (lanes: int) =
    if mdPhyType s = phyCombo && (mdI ()).ComboPhys > 0 then mdPowerUpLanesCombo (mdPt s).Phy lanes
