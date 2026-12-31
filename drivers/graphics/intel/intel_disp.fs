[<AutoOpen>]
module IntelDisp

// ============================================================================
// Intel display modeset (track J2): display core bring-up for a cold start.
//
// When firmware left the display off (no GOP / unseeded boot), the OS does
// what i915's intel_power_domains_init_hw + intel_display_driver_init_hw do on
// ADL-S (display 12) and ADL-P (display 13), in i915's order:
//   PCH rawclk, DC states off, PCH reset handshake, combo PHY init, PW1,
//   CDCLK PLL + CDCLK_CTL (with the PCU handshake), DBUF slices, MBUS/BW
//   buddy, the pipe power wells, and the display interrupt masks.
// References: i915 (kernel 7.0) intel_display_power.c, intel_combo_phy.c,
// intel_cdclk.c, skl_watermark.c; values cross-checked against an i915
// MMIO trace on the same platform.
//
// Names: md* (modeset).  Uses intelRd/intelWr from gpu_intel.fs.
// ============================================================================

let mutable mdRefKHz = 24000       // display reference clock (DSSM)
let mutable mdCdclk = 0            // current CDCLK (kHz), 0 = PLL off
let mutable mdCdclkVco = 0
let mutable mdVoltLevel = 0
let mutable mdCoreUp = 0           // display core initialised by us

let mdHex (label: string) (v: int) =
    putS label
    putx32 v

// Poll `reg` until (value & mask) = want, at most `us` microseconds.
// In a proc (not boot / PID 0) the wait yields every ms, so a long wait
// (link training, PPS, vblank) does not stall other procs.
let mdWait (reg: int) (mask: int) (want: int) (us: int) =
    let deadline = deadlineInUs (int64 us * 1L<us>)
    let mutable value = intelRd (reg * 1<regoff>)
    let mutable nextYield = deadlineInUs 1000L<us>
    while (value = -1 || (value &&& mask) <> want) && not (deadlinePassed deadline) do
        delayUs 1
        if getMyPid () <> 0 && deadlinePassed nextYield then
            yield_ ()
            nextYield <- deadlineInUs 1000L<us>
        value <- intelRd (reg * 1<regoff>)
    if value <> -1 && (value &&& mask) = want then 1 else 0

let mdRmw (reg: int) (clear: int) (set: int) =
    let cur = intelRd (reg * 1<regoff>)
    if cur <> -1 then
        intelWr (reg * 1<regoff>) ((cur &&& ~~~clear) ||| set)

let mdBit (n: int) = 1 <<< n

// ----------------------------------------------------------------------------
// PCU mailbox (GEN6_PCODE_MAILBOX): READY bit 31, command in 7:0, param in
// 15:8; DATA0/DATA1 carry the payload.  Returns DATA0 (or -1 on timeout).
// ----------------------------------------------------------------------------
let regPcuMbox = 0x138124
let regPcuData0 = 0x138128
let regPcuData1 = 0x13812C

// Pure PCODE_MAILBOX[7:0] status check (rejects 0xFFFFFFFF dead MMIO and non-zero PCU error codes).
let mdPcodeStatusOk (mbox: int) : bool =
    not (isOnes32 mbox) && (mbox &&& 0xFF) = 0

// Returns struct (ok, data0) so valid bit-31 DATA0 values never collide with -1 timeout/error.
let mdPcodeResult (cmd: int) (data: int) : struct (bool * int) =
    let ok0 = mdWait regPcuMbox (mdBit 31) 0 50000
    if ok0 = 0 then struct (false, 0)
    else
    intelWr (regPcuData0 * 1<regoff>) data
    intelWr (regPcuData1 * 1<regoff>) 0
    intelWr (regPcuMbox * 1<regoff>) ((mdBit 31) ||| cmd)
    let ok = mdWait regPcuMbox (mdBit 31) 0 50000
    if ok = 0 then struct (false, 0)
    else
    let mbox = intelRd (regPcuMbox * 1<regoff>)
    if not (mdPcodeStatusOk mbox) then struct (false, mbox &&& 0xFF)
    else struct (true, intelRd (regPcuData0 * 1<regoff>))

let mdPcode (cmd: int) (data: int) =
    let struct (ok, v) = mdPcodeResult cmd data
    if ok then v else -1

// SKL_PCODE_CDCLK_CONTROL (7): request SKL_CDCLK_PREPARE_FOR_CHANGE (3)
// until the reply has READY_FOR_CHANGE (bit 0), up to 3 ms (as
// intel_pcode_request).
let mdPcodeCdclkPrepare () =
    let mutable ok = 0
    let mutable tries = 0
    while ok = 0 && tries < 30 do
        let struct (st, r) = mdPcodeResult 7 3
        if st && (r &&& 1) = 1 then ok <- 1
        else delayUs 100
        tries <- tries + 1
    ok

// ----------------------------------------------------------------------------
// Power wells.  HSW_PWR_WELL_CTL2 (driver copy): request = bit 2i+1,
// state = bit 2i.  ADL-S (tgl_power_wells): PW_1 idx 0, PW_2..PW_5 idx 1..4.
// ADL-P (xelpd_power_wells): PW_1, PW_2, PW_A..PW_D at idx 5..8.
// AUX wells: PWR_WELL_CTL_AUX2 0x45444; DDI IO wells: PWR_WELL_CTL_DDI2
// 0x45454 (idx = port / aux channel on these parts).
// ----------------------------------------------------------------------------
let regPwrCtl = 0x45404
let regPwrAux = 0x45444
let regPwrDdi = 0x45454
let regFuse = 0x42000

let mdWellOn (reg: int) (idx: int) =
    if idx < 0 || idx > 15 then 0
    else
    let cur = intelRd (reg * 1<regoff>)
    if cur = -1 then 0
    elif cur &&& (mdBit (2 * idx)) <> 0 then 1
    else
    mdRmw reg 0 (mdBit (2 * idx + 1))
    mdWait reg (mdBit (2 * idx)) (mdBit (2 * idx)) 1000

let mdWellOff (reg: int) (idx: int) =
    if idx < 0 || idx > 15 then 0
    else
    let cur = intelRd (reg * 1<regoff>)
    if cur = -1 then 0
    elif cur &&& (mdBit (2 * idx + 1)) = 0 then 1
    else
    mdRmw reg (mdBit (2 * idx + 1)) 0
    mdWait reg (mdBit (2 * idx)) 0 1000

// SKL_FUSE_STATUS: PG0 distributed bit 27, PGn bit 27-n; PW_1 = PG1.
let mdWaitFusePg (pg: int) =
    if pg < 0 || pg > 27 then 0
    else mdWait regFuse (mdBit (27 - pg)) (mdBit (27 - pg)) 1000

// Well idx of a pipe's well (pipe A has none on display 12: it is in PW_1;
// SKL puts both pipes B and C in PW_2).
let mdPipeWell (pipe: int) =
    if (mdI ()).PowerWells = pwSkl then 1
    else mdPipeWellBase () + pipe

let mdPipeWellOn (pipe: int) =
    if pipe < 0 || pipe >= (mdI ()).Pipes then 0
    elif mdPipeAInPg1 () = 1 && pipe = 0 then 1
    else
    let idx = mdPipeWell pipe
    let ok = mdWellOn regPwrCtl idx
    let pg = idx + 1
    let f = mdWaitFusePg pg
    ok &&& f

// ----------------------------------------------------------------------------
// Combo PHYs (icl_combo_phys_init).  ADL-S: A..E, PHY_MISC only on A,
// masters A and D.  ADL-P: A, B, PHY_MISC on both, master A.
// ----------------------------------------------------------------------------
let mdPhyBases : int[] = [| 0x162000; 0x6C000; 0x160000; 0x161000; 0x16B000 |]
let mdPhyBase (phy: int) = if phy >= 0 && phy < mdPhyBases.Length then mdPhyBases.[phy] else 0
let mdPhyCount () = (mdI ()).ComboPhys
let mdPhyHasMisc (phy: int) = if phy < 0 || phy > 31 then 0 else ((mdI ()).PhyMiscMask >>> phy) &&& 1
let mdPhyMaster (phy: int) = if phy < 0 || phy > 31 then 0 else ((mdI ()).PhyMasterMask >>> phy) &&& 1
let regPhyMisc (phy: int) = 0x64C00 + phy * 4

// Register offsets inside a combo PHY block.
let phyClDw5 = 0x14
let phyClDw10 = 0x28
let phyCompDw0 = 0x100
let phyCompDw1 = 0x104
let phyCompDw3 = 0x10C
let phyCompDw8 = 0x120
let phyCompDw9 = 0x124
let phyCompDw10 = 0x128
let phyPcsDw1Grp = 0x604
let phyPcsDw1Ln0 = 0x804
let phyTxDwGrp (dw: int) = 0x680 + dw * 4
let phyTxDwLn (dw: int) (ln: int) = 0x880 + ln * 0x100 + dw * 4

let mdPhyEnabled (phy: int) =
    if phy < 0 || phy >= mdPhyBases.Length then 0
    else
    let b = mdPhyBase phy
    let compRaw = intelRd ((b + phyCompDw0) * 1<regoff>)
    let comp = compRaw &&& (mdBit 31)
    let miscRaw = if mdPhyHasMisc phy = 1 then intelRd ((regPhyMisc phy) * 1<regoff>) else 0
    let misc = if mdPhyHasMisc phy = 1 then miscRaw &&& (mdBit 23) else 0
    if compRaw <> -1 && miscRaw <> -1 && comp <> 0 && misc = 0 then 1 else 0

// Process monitor reference values (icl_get_procmon_ref_values): the
// PORT_COMP_DW3 voltage/process info selects one of four sets.
let mdProcmon (phy: int) =
    if phy >= 0 && phy < mdPhyBases.Length then
        let b = mdPhyBase phy
        let infoRaw = intelRd ((b + phyCompDw3) * 1<regoff>)
        if infoRaw <> -1 then
            let info = infoRaw &&& ((3 <<< 26) ||| (3 <<< 24))
            let volt = (info >>> 24) &&& 3
            let proc = (info >>> 26) &&& 3
            if volt = 0 && proc = 0 then
                intelWr ((b + phyCompDw1) * 1<regoff>) 0x00000000
                intelWr ((b + phyCompDw9) * 1<regoff>) 0x62AB67BB
                intelWr ((b + phyCompDw10) * 1<regoff>) 0x51914F96
            elif volt = 1 && proc = 0 then
                intelWr ((b + phyCompDw1) * 1<regoff>) 0x00000000
                intelWr ((b + phyCompDw9) * 1<regoff>) 0x86E172C7
                intelWr ((b + phyCompDw10) * 1<regoff>) 0x77CA5EAB
            elif volt = 0 && proc = 1 then
                intelWr ((b + phyCompDw1) * 1<regoff>) 0x00000000
                intelWr ((b + phyCompDw9) * 1<regoff>) 0x93F87FE1
                intelWr ((b + phyCompDw10) * 1<regoff>) 0x8AE871C5
            else
                intelWr ((b + phyCompDw1) * 1<regoff>) 0x00440000
                intelWr ((b + phyCompDw9) * 1<regoff>) 0x9A00AB25
                intelWr ((b + phyCompDw10) * 1<regoff>) 0x8AE38FF1

let mdPhyInit (phy: int) =
    if phy >= 0 && phy < mdPhyBases.Length && mdPhyEnabled phy = 0 then
        let b = mdPhyBase phy
        if mdPhyHasMisc phy = 1 then mdRmw (regPhyMisc phy) (mdBit 23) 0
        // TX_DW8: ODCC_CLK_SEL | ODCC_CLK_DIV_SEL_DIV2; PCS_DW1: RUN_DCC_ONCE.
        let dw8Raw = intelRd ((b + phyTxDwLn 8 0) * 1<regoff>)
        if dw8Raw <> -1 then
            let dw8 = (dw8Raw &&& ~~~(3 <<< 29)) ||| (mdBit 31) ||| (1 <<< 29)
            intelWr ((b + phyTxDwGrp 8) * 1<regoff>) dw8
        let dccRaw = intelRd ((b + phyPcsDw1Ln0) * 1<regoff>)
        if dccRaw <> -1 then
            let dcc = dccRaw &&& ~~~(3 <<< 20)
            intelWr ((b + phyPcsDw1Grp) * 1<regoff>) dcc
        mdProcmon phy
        if mdPhyMaster phy = 1 then mdRmw (b + phyCompDw8) 0 (mdBit 24)
        mdRmw (b + phyCompDw0) 0 (mdBit 31)
        mdRmw (b + phyClDw5) 0 (mdBit 4)

let mdPhysInit () =
    let count = gpuMin (mdPhyCount ()) mdPhyBases.Length
    let mutable phy = 0
    while phy < count do
        mdPhyInit phy
        phy <- phy + 1

// ----------------------------------------------------------------------------
// CDCLK (bxt_set_cdclk / icl_cdclk_pll_*).  Tables: ADL-S icl_cdclk_table,
// ADL-P adlp_cdclk_table (refclk 19.2/24/38.4 MHz rows: cdclk kHz, ratio).
// ----------------------------------------------------------------------------
let mdRegCdclkCtl = 0x46000
let regCdclkPll = 0x46070
let regDssm = 0x51004

// (cdclk tables: device info, intel_platforms.fs)

let mdCdclkTable () =
    let i = mdI ()
    if mdRefKHz = 19200 then i.Cdclk19 elif mdRefKHz = 38400 then i.Cdclk38 else i.Cdclk24

// Lowest table cdclk >= min (bxt_calc_cdclk); the max if none.
let mdCalcCdclk (minKHz: int) =
    let t = mdCdclkTable ()
    if t.Length < 2 then 0
    else
    let mutable best = 0
    let mutable i = 0
    while i + 1 < t.Length do
        if best = 0 && t.[i] >= minKHz then best <- t.[i]
        i <- i + 2
    if best = 0 then t.[(t.Length / 2) * 2 - 2] else best

let mdCdclkRatio (cdclk: int) =
    if cdclk <= 0 then 0
    else
    let t = mdCdclkTable ()
    let mutable r = 0
    let mutable i = 0
    while i + 1 < t.Length do
        if t.[i] = cdclk then r <- t.[i + 1]
        i <- i + 2
    r

// tgl_calc_voltage_level (display 12 and 13 share it here).
let mdVoltageOf (cdclk: int) =
    if mdHas featSklCdclk = 1 then
        let vco = if mdCdclkVco > 0 then mdCdclkVco else IntelScanout.sklCdclkVco8100
        let v = IntelScanout.sklCdclkVoltageLevelVco vco cdclk
        if v < 0 then 0 else v
    elif cdclk <= 312000 then 0
    elif cdclk <= 326400 then 1
    elif cdclk <= 556800 then 2
    else 3

// CDCLK_CTL: CD2X divider, CD2X pipe none (TGL+: 7 << 19), decimal freq.
// CD2X divider (bits 23:22): vco / cdclk = 2 -> /1, 3 -> /1.5, 4 -> /2, 8 -> /4.
let mdCd2x (vco: int) (cdclk: int) =
    if vco <= 0 || cdclk <= 0 then 0
    else
    let d = vco / cdclk
    if d >= 8 then 3 elif d >= 4 then 2 elif d >= 3 then 1 else 0

let mdCdclkCtl (vco: int) (cdclk: int) =
    if mdHas featSklCdclk = 1 then
        let useVco = if vco > 0 then vco else IntelScanout.sklCdclkVco8100
        IntelScanout.sklCdclkCtlVal useVco cdclk
    else
        let cd2x = if mdHas featCdclkSquash = 1 then 0 else mdCd2x vco cdclk
        let dec = if cdclk < 1000 then 0 else gpuMin 0x7FF ((cdclk - 1000) / 500)
        (7 <<< 19) ||| (cd2x <<< 22) ||| dec

// CDCLK squash (dg2_cdclk_squash_program): CDCLK_SQUASH_CTL = enable (31) |
// window size 0xF (27:24) | waveform, or 0 for none.
let regCdclkSquash = 0x46008

let mdSquashWaveform (cdclk: int) =
    let i = mdI ()
    let mutable w = 0
    let mutable k = 0
    while k < i.CdclkSquash.Length && 2 * k < i.Cdclk38.Length do
        if i.Cdclk38.[2 * k] = cdclk then w <- i.CdclkSquash.[k]
        k <- k + 1
    w

let mdSquashProgram (w: int) =
    intelWr (regCdclkSquash * 1<regoff>) (if w <> 0 then (mdBit 31) ||| (0xF <<< 24) ||| w else 0)

let mdCdclkPllOff () =
    mdRmw regCdclkPll (mdBit 31) 0
    let ok = mdWait regCdclkPll (mdBit 30) 0 1000
    if ok = 1 then mdCdclkVco <- 0
    ok

let mdCdclkPllOn (ratio: int) =
    if ratio <= 0 || mdRefKHz <= 0 then 0
    else
    intelWr (regCdclkPll * 1<regoff>) ratio
    intelWr (regCdclkPll * 1<regoff>) (ratio ||| (mdBit 31))
    let ok = mdWait regCdclkPll (mdBit 30) (mdBit 30) 1000
    mdCdclkVco <- if ok = 1 then ratio * mdRefKHz else 0
    ok

// ADL-P CDCLK PLL crawl (adlp_cdclk_pll_crawl): new ratio + enable + crawl
// enable (bit 28, CDCLK_PLL_ENABLE_CRAWL), wait lock + crawl done (bit 27),
// then clear the crawl enable.
let mdCdclkCrawl (ratio: int) =
    if ratio <= 0 || mdRefKHz <= 0 then 0
    else
    intelWr (regCdclkPll * 1<regoff>) (ratio ||| (mdBit 31))
    intelWr (regCdclkPll * 1<regoff>) (ratio ||| (mdBit 31) ||| (mdBit 28))
    let ok = mdWait regCdclkPll ((mdBit 30) ||| (mdBit 27)) ((mdBit 30) ||| (mdBit 27)) 1000
    intelWr (regCdclkPll * 1<regoff>) (ratio ||| (mdBit 31))
    if ok = 1 then mdCdclkVco <- ratio * mdRefKHz
    ok

let mdLogCdclk (what: string) =
    putS "[MODESET] cdclk "
    putd mdCdclk
    putS " kHz (vco "
    putd mdCdclkVco
    putS ", ref "
    putd mdRefKHz
    putS ", voltage level "
    putd mdVoltLevel
    putS ")"
    putS what
    nl ()

// Program `cdclk` (kHz): PCU prepare, PLL (crawl on ADL-P when already
// running, else off/on), CDCLK_CTL, PCU voltage level.
let mdSetCdclk (cdclk: int) (minVolt: int) =
    if mdHas featSklCdclk = 1 then
        let struct (ok, volt) =
            IntelScanout.sklSetCdclk
                mdCdclkVco cdclk
                (fun r -> intelRd (r * 1<regoff>))
                (fun r v -> intelWr (r * 1<regoff>) v)
                mdPcode delayUs
        if ok then
            mdCdclk <- cdclk
            mdCdclkVco <- IntelScanout.sklCdclkVco8100
            mdVoltLevel <- volt
            mdLogCdclk " set"
        else
            putS "[MODESET] SKL CDCLK transition FAILED\n"
    else
    let ratio = mdCdclkRatio cdclk
    if cdclk <= 0 || ratio <= 0 then
        putS "[MODESET] CDCLK ratio invalid\n"
    else
    let volt = gpuMax minVolt (mdVoltageOf cdclk)
    let ready = if mdHas featNoPcodeCdclk = 1 then 1 else mdPcodeCdclkPrepare ()
    if ready = 0 then
        putS "[MODESET] PCU did not acknowledge the CDCLK change; aborting\n"
    else
    let vco = ratio * mdRefKHz
    let mutable pllOk = 1
    if mdCdclkVco <> vco then
        if mdHas featCdclkCrawl = 1 && mdCdclkVco > 0 then
            pllOk <- mdCdclkCrawl ratio
            if pllOk = 0 then putS "[MODESET] CDCLK PLL crawl TIMEOUT\n"
        else
            // wa_15010685871 (dg2): no squash while the PLL is re-enabled.
            if mdHas featCdclkSquash = 1 && mdCdclkVco > 0 then mdSquashProgram 0
            let offOk = if mdCdclkVco > 0 then mdCdclkPllOff () else 1
            if offOk = 0 then
                pllOk <- 0
                putS "[MODESET] CDCLK PLL unlock TIMEOUT\n"
            else
                pllOk <- mdCdclkPllOn ratio
                if pllOk = 0 then putS "[MODESET] CDCLK PLL lock TIMEOUT\n"
    if pllOk = 1 then
        if mdHas featCdclkSquash = 1 then mdSquashProgram (mdSquashWaveform cdclk)
        intelWr (mdRegCdclkCtl * 1<regoff>) (mdCdclkCtl vco cdclk)
        if mdHas featNoPcodeCdclk = 0 then
            let struct (vok, _) = mdPcodeResult 7 volt
            if not vok then putS "[MODESET] PCU CDCLK voltage ack failed\n"
        mdCdclk <- cdclk
        mdVoltLevel <- volt
        mdLogCdclk " set"

// Current state, as left by firmware (or 0).
let mdReadCdclk () =
    if mdHas featSklCdclk = 1 then
        let lcpll = intelRd (0x6C060 * 1<regoff>)
        if lcpll <> -1 && (lcpll &&& 1) <> 0 then
            let ctrl1 = intelRd (IntelScanout.sklRegDpllCtrl1 * 1<regoff>)
            let vco =
                if mdSklIsKbl = 1 then
                    if ctrl1 = -1 then 0
                    else IntelScanout.sklDpll0VcoOfRate ((ctrl1 >>> 1) &&& 7)
                else IntelScanout.sklCdclkVco8100
            let ctl = intelRd (mdRegCdclkCtl * 1<regoff>)
            if vco > 0 && ctl <> -1 then
                let sel = (ctl >>> 26) &&& 3
                mdCdclkVco <- vco
                mdCdclk <- IntelScanout.sklCdclkFromSel vco sel
            else
                mdCdclkVco <- 0
                mdCdclk <- 0
        else
            mdCdclkVco <- 0
            mdCdclk <- 0
    else
    let pll = intelRd (regCdclkPll * 1<regoff>)
    if pll <> -1 && (pll &&& (mdBit 30)) <> 0 then
        let ctl = intelRd (mdRegCdclkCtl * 1<regoff>)
        if ctl <> -1 then
            mdCdclkVco <- (pll &&& 0xFF) * mdRefKHz
            mdCdclk <- (ctl &&& 0x7FF) * 500 + 1000
        else
            mdCdclkVco <- 0
            mdCdclk <- 0
    else
        mdCdclkVco <- 0
        mdCdclk <- 0

// DSSM reference clock (ICL_DSSM_CDCLK_PLL_REFCLK_MASK 31:29): 0 = 24 MHz,
// 1 = 19.2 MHz, 2 = 38.4 MHz.
let mdReadRefclk () =
    let dssm = intelRd (regDssm * 1<regoff>)
    let r = if dssm = -1 then 0 else (dssm >>> 29) &&& 7
    let fixedRef = (mdI ()).RefKHz
    mdRefKHz <- if fixedRef > 0 then fixedRef elif r = 1 then 19200 elif r = 2 then 38400 else 24000

// ----------------------------------------------------------------------------
// PCH raw clock: pre-ICP/Gen9 (SPT/KBP/CMP-V) uses fixed 24 MHz in bits 9:0;
// CNP/CMP (cnp_rawclk, no ICP_RAWCLK_NUM) and ICP+ use 24 MHz if SFUSE_STRAP
// RAW_FREQUENCY (bit 8), else 19.2 MHz:
// PCH_RAWCLK_FREQ = DIV(MHz) << 16 | NUM(1) << 11 (ICP+) | DEN(1000/200 - 1) << 26.
// ----------------------------------------------------------------------------
let mdRawclk () =
    let ver = (mdI ()).DisplayVer
    let isCnp = mdPchIsCnp = 1
    let dg1 = mdHas featRawclkDg1 = 1
    let sfuse = if dg1 || (ver < 10 && not isCnp) then 0 else intelRd (0xC2014 * 1<regoff>)
    let is24 = IntelScanout.rawclkIs24FromStrap ver isCnp dg1 sfuse
    intelWr (0xC6204 * 1<regoff>) (IntelScanout.rawclkFreqValPch ver isCnp dg1 is24)

// ----------------------------------------------------------------------------
// DBUF slices + MBUS + BW buddy (icl_dbuf_enable / tgl_bw_buddy_init).
// ----------------------------------------------------------------------------
let regDbufCtl (s: int) =
    if s = 0 then 0x45008
    elif s = 1 then 0x44FE8
    elif s = 2 then 0x44300
    elif s = 3 then 0x44304
    else -1
let mdDbufSlices () = (mdI ()).DbufSlices

// DBUF_CTL: request bit 31, state bit 30, tracker state service 8 (22:19).
let mdDbufSet (mask: int) =
    let slices = gpuMin (mdDbufSlices ()) 4
    let mutable s = 0
    while s < slices do
        let r = regDbufCtl s
        if r >= 0 then
            let tracker = (mdI ()).DbufTracker
            let curRaw = intelRd (r * 1<regoff>)
            if curRaw <> -1 then
                let cur = (curRaw &&& ~~~((mdBit 31) ||| (0xF <<< 19))) ||| tracker
                let v = if (mask >>> s) &&& 1 = 1 then cur ||| (mdBit 31) else cur
                intelWr (r * 1<regoff>) v
        s <- s + 1
    s <- 0
    while s < slices do
        let r = regDbufCtl s
        if r >= 0 then
            let want = if (mask >>> s) &&& 1 = 1 then mdBit 30 else 0
            let _ = mdWait r (mdBit 30) want 100
            ()
        s <- s + 1

let mdMbusInit () =
    if IntelScanout.hasMbusInit (mdI ()).DisplayVer then
        if mdHas featMbusXelpd = 0 then
            // MBUS_ABOX{0,1,2}_CTL: BT_CREDITS_POOL1 16, POOL2 16, B_CREDITS 1,
            // BW_CREDITS 1 (icl_mbus_init).
            intelWr (0x45038 * 1<regoff>) 0x00111010
            intelWr (0x45048 * 1<regoff>) 0x00111010
            intelWr (0x4504C * 1<regoff>) 0x00111010
            // BW_BUDDY1/2: page mask for the DRAM type, then TLB request timer.
            intelWr (0x45144 * 1<regoff>) 0x3
            intelWr (0x45140 * 1<regoff>) (8 <<< 16)
            intelWr (0x45154 * 1<regoff>) 0x3
            intelWr (0x45150 * 1<regoff>) (8 <<< 16)
        else
            intelWr (0x45134 * 1<regoff>) 0x1F
            intelWr (0x45144 * 1<regoff>) 0x1F
        // GEN11_CHICKEN_DCPR_2: DCPR_MASK_MAXLATENCY_MEMUP_CLR | DCPR_MASK_LPMODE |
        // DCPR_SEND_RESP_IMM | DCPR_CLEAR_MEMSTAT_DIS.
        intelWr (0x46434 * 1<regoff>) 0x0F000000
        if mdHas featErrFatalMask = 1 then intelWr (0x4421C * 1<regoff>) (-1)

// ----------------------------------------------------------------------------
// Display interrupts: everything masked and acked, then the pipe and hotplug
// units set up as gen11_de_irq_postinstall does.  Flip-done is handled by
// gpu_intel.fs (it programs DE_PIPE_IER itself); hotplug by intel_hpd.fs.
// ----------------------------------------------------------------------------
let regDispIntCtl = 0x44200

let mdIrqReset (imr: int) (ier: int) (iir: int) =
    intelWr (imr * 1<regoff>) (-1)
    intelWr (ier * 1<regoff>) 0
    intelWr (iir * 1<regoff>) (-1)
    intelWr (iir * 1<regoff>) (-1)

let mdIrqInit () =
    intelWr (regDispIntCtl * 1<regoff>) 0
    let pipes = gpuMin 4 (mdI ()).Pipes
    let mutable p = 0
    while p < pipes do
        mdIrqReset (0x44404 + p * 0x10) (0x4440C + p * 0x10) (0x44408 + p * 0x10)
        p <- p + 1
    mdIrqReset 0x44444 0x4444C 0x44448     // DE port
    mdIrqReset 0x44464 0x4446C 0x44468     // DE misc
    mdIrqReset 0x44474 0x4447C 0x44478     // DE HPD
    mdIrqReset 0xC4004 0xC400C 0xC4008     // SDE
    intelWr (regDispIntCtl * 1<regoff>) (mdBit 31)

// ----------------------------------------------------------------------------
// The whole cold-start bring-up.
// ----------------------------------------------------------------------------
let mdLogWells (what: string) =
    mdHex "[MODESET] " (intelRd (regPwrCtl * 1<regoff>))
    putS " = PWR_WELL_CTL2 "
    putS what
    nl ()

// ADL-S: PW_2..PW_5 (idx 1..4, fuse PG2..PG5).  ADL-P: PW_2 (idx 1), then
// PW_A..PW_D (idx 5..8, PG6..PG9).
let mdWellAndFuse (idx: int) =
    let ok = mdWellOn regPwrCtl idx
    let f = mdWaitFusePg (idx + 1)
    ok &&& f

let mdPipeWellsOn () =
    let mutable ok = mdWellAndFuse 1
    if (mdI ()).PowerWells <> pwSkl then
        let i = mdI ()
        let lo = mdPipeWellBase () + mdPipeAInPg1 ()
        let mutable idx = lo
        while idx < lo + (i.Pipes - mdPipeAInPg1 ()) do
            let r = mdWellAndFuse idx
            ok <- ok &&& r
            idx <- idx + 1
    ok

let mdCoreInit (minCdclk: int) =
    mdRawclk ()
    intelWr (0x45504 * 1<regoff>) 0                  // DC_STATE_EN: no DC states
    intelWr (0xC2020 * 1<regoff>) (mdBit 15)         // SOUTH_DSPCLK_GATE_D: PCH_DPMGUNIT_CLK_GATE_DISABLE
    mdRmw 0x46408 0 (mdBit 4)          // HSW_NDE_RSTWRN_OPT: PCH reset handshake
    mdPhysInit ()
    if mdHas featWa14011508470 = 1 then mdRmw 0x46430 0 (mdBit 15)   // GEN8_CHICKEN_DCPR_1 (Wa_14011508470)
    let pw1 = mdWellOn regPwrCtl 0
    let pg = mdWaitFusePg 1
    if pw1 = 0 || pg = 0 then putS "[MODESET] PW_1 enable TIMEOUT\n"
    mdReadRefclk ()
    mdReadCdclk ()
    let want = mdCalcCdclk minCdclk
    if mdCdclk <> want then mdSetCdclk want 0 else mdLogCdclk " kept"
    mdDbufSet 1
    mdMbusInit ()
    intelWr (0x45504 * 1<regoff>) 0
    let wells = mdPipeWellsOn ()
    if wells = 0 then putS "[MODESET] pipe power well TIMEOUT\n"
    mdIrqInit ()
    mdCoreUp <- 1
    mdLogWells "after core init"
