module IntelScanout

// Linux include/drm/intel/pciids.h. Zero means no register access. In
// particular Broxton 0a84 is not a Haswell ULT and Cannon Lake is not BXT.
let generation (did: int) =
    let hi = did >>> 8
    let lo = did &&& 255
    let sku = lo &&& 15
    let common = sku = 2 || sku = 6 || sku = 10 || sku = 11 || sku = 14
    if (hi = 4 || hi = 10 || hi = 12 || hi = 13) && lo < 0x30 && common then 7
    elif hi = 0x16 && lo < 0x40 && (common || sku = 13) then 8
    elif hi = 0x3E && ((lo >= 0x90 && lo <= 0x9C && lo <> 0x95 && lo <> 0x97) || (lo >= 0xA0 && lo <= 0xA9)) then 9
    elif hi = 0x8A && ((lo >= 0x50 && lo <= 0x5D && lo <> 0x55) || lo = 0x70 || lo = 0x71) then 11
    elif did >= 0x46A0 && did <= 0x46D4 && (sku <= 3 || lo = 0xA6 || lo = 0xA8 || lo = 0xAA || lo = 0xD4) then 12
    elif hi = 0x56 && ((lo >= 0x90 && lo <= 0x97) || (lo >= 0xA0 && lo <= 0xA6) ||
                       (lo >= 0xB0 && lo <= 0xB3) || (lo >= 0xBA && lo <= 0xC2)) then 12
    else
        match did with
        | 0x0042 | 0x0046 -> 5
        | 0x0102 | 0x010A | 0x0112 | 0x0122 | 0x0106 | 0x0116 | 0x0126 -> 6
        | 0x0152 | 0x0156 | 0x015A | 0x0162 | 0x0166 | 0x016A -> 7
        | 0x1902 | 0x1906 | 0x190A | 0x190B | 0x190E | 0x1912 | 0x1913 | 0x1915 | 0x1916 | 0x1917
        | 0x191A | 0x191B | 0x191D | 0x191E | 0x1921 | 0x1923 | 0x1926 | 0x1927 | 0x192A | 0x192B
        | 0x192D | 0x1932 | 0x193A | 0x193B | 0x193D
        | 0x5902 | 0x5906 | 0x5908 | 0x590A | 0x590B | 0x590E | 0x5912 | 0x5913 | 0x5915 | 0x5916
        | 0x5917 | 0x591A | 0x591B | 0x591C | 0x591D | 0x591E | 0x5921 | 0x5923 | 0x5926 | 0x5927 | 0x593B
        | 0x87C0 | 0x87CA | 0x3184 | 0x3185 | 0x0A84 | 0x1A84 | 0x1A85 | 0x5A84 | 0x5A85
        | 0x9B21 | 0x9B41 | 0x9BA2 | 0x9BA4 | 0x9BA5 | 0x9BA8 | 0x9BAA | 0x9BAC | 0x9BC2 | 0x9BC4
        | 0x9BC5 | 0x9BC6 | 0x9BC8 | 0x9BCA | 0x9BCC | 0x9BE6 | 0x9BF6 -> 9
        | 0x4541 | 0x4551 | 0x4555 | 0x4557 | 0x4570 | 0x4571 | 0x4E51 | 0x4E55 | 0x4E57 | 0x4E61 | 0x4E71 -> 11
        | 0x9A40 | 0x9A49 | 0x9A59 | 0x9A60 | 0x9A68 | 0x9A70 | 0x9A78 | 0x9AC0 | 0x9AC9 | 0x9AD9 | 0x9AF8
        | 0x4C80 | 0x4C8A | 0x4C8B | 0x4C8C | 0x4C90 | 0x4C9A
        | 0x4680 | 0x4682 | 0x4688 | 0x468A | 0x468B | 0x4690 | 0x4692 | 0x4693 | 0x4626 | 0x4628 | 0x462A
        | 0xA780 | 0xA781 | 0xA782 | 0xA783 | 0xA788 | 0xA789 | 0xA78A | 0xA78B
        | 0xA720 | 0xA721 | 0xA7A0 | 0xA7A1 | 0xA7A8 | 0xA7A9 | 0xA7AA | 0xA7AB | 0xA7AC | 0xA7AD -> 12
        | _ -> 0

// 3EA0 is the one WHL-U GT2 already supported here, not all of
// INTEL_WHL_U_GT2_IDS. The rest is INTEL_CFL_S_GT2_IDS. i915_pci.c maps both
// to cfl_gt2_info, so gt_intel.fs drives them with one record and WA list.
let cflGt2Ids : int[] = [| 0x3EA0; 0x3E91; 0x3E92; 0x3E96; 0x3E98; 0x3E9A |]

// i915 i9xx_get_initial_plane_config / skl_get_initial_plane_config.
// Only adopt an already latched linear XRGB8888 surface. Do not change
// power wells, clocks, GGTT entries, panel timing, or firmware fences.
let readPlane did gen pipe apertureBytes (read: int -> int) =
    if pipe < 0 || pipe > 3 || gen <= 0 || apertureBytes <= 0L then None
    else
    let delta = pipe * 0x1000
    let ctl = read (0x70180 + delta)
    let legacy = gen < 9
    let compatible =
        if legacy then ctl &&& 0xBC008400 = 0x98000000
        else
            let mask = if gen >= 11 then 0x8F909D03 else 0x8F109C33
            ctl &&& mask = 0x84000000
    let separateAlpha = gen >= 11 || did = 0x3184 || did = 0x3185
    if not compatible || (separateAlpha && read (0x701CC + delta) &&& 0x30 <> 0) then None
    else
        let offsetReg = if gen <= 6 || (gen = 7 && did < 0x0200) then 0x70184 else 0x701A4
        let size = read ((if legacy then 0x6001C else 0x70190) + delta)
        let stride = read (0x70188 + delta)
        if size = -1 || stride = -1 then None
        else
            let w = (if legacy then (size >>> 16) &&& 0x1FFF else size &&& 0xFFFF) + 1
            let h = (if legacy then size &&& 0x1FFF else (size >>> 16) &&& 0xFFFF) + 1
            let pitch = if legacy then stride &&& ~~~63 else (stride &&& 0xFFF) * 64
            let surface = read (0x7019C + delta) &&& ~~~4095
            if w < 320 || h < 200 || w > 8192 || h > 8192 || pitch < w * 4 || pitch > 32768 ||
               surface < 0 || int64 surface + int64 pitch * int64 h > apertureBytes ||
               read (offsetReg + delta) <> 0 || read (0x701AC + delta) &&& ~~~4095 <> surface then None
            else Some (struct (surface, w, h, pitch))

// i915 soc/intel_pch.h + lpt_setup_backlight. Only these matched pairs
// have the DDI/PPS + packed period/duty layout. IVB has no DDI, BXT/GLK
// and CNP+ have separate registers at overlapping addresses.
let pchPwm did pch =
    let family = pch &&& 0xFF80
    let gen = generation did
    if ((gen = 7 && did >= 0x0400) || gen = 8) &&
       (family = 0x8C00 || family = 0x9C00 || family = 0x8C80 || family = 0x9C80) then 1
    elif gen = 9 && (did >>> 8 = 0x19 || did >>> 8 = 0x59 || did = 0x87C0) &&
         (family = 0xA100 || family = 0x9D00 || family = 0xA280) then 2
    else 0

// i915 lpt_digital_port_connected: SDEISR, not the W1C pulse bits.
// B/C/D HPD is advisory (especially HDMI), not confirmation of a sink.
let externalHpd (read: int -> int) =
    let live = read 0xC4000
    if live = -1 then -1 else (live >>> 21) &&& 7

// Per-port 2-tick debounce over SDEISR bits 23:21 (DDI B/C/D).
// Returns struct (newStable, newPending, changed). Debouncing each bit
// independently ensures a noisy port never resets or starves another port,
// and steady-state duplicate reads produce changed = 0.
let debounceHpd stable pending sample =
    if sample < 0 || sample > 7 then struct (stable, -1, 0)
    elif stable < 0 then struct (sample, sample, 0)
    elif pending < 0 then struct (stable, sample, 0)
    else
        let confirmed = (~~~(sample ^^^ pending)) &&& 7
        let newStable = ((stable &&& ~~~confirmed) ||| (sample &&& confirmed)) &&& 7
        let changed = (newStable ^^^ stable) &&& 7
        struct (newStable, sample, changed)

let private validWidth width = width = 0 || width = 2 || width = 6

let private normalDp port width (read: int -> int) =
    validWidth width &&
    read (0x64000 + port * 256) &&& 0x8000008E = (0x80000000 ||| width) &&
    read (0x64040 + port * 256) &&& 0x88000780 = 0x80000300

// Pre-TGL DDI port selector is NOT the transcoder clock selector.
let externalRoute pipe (read: int -> int) =
    if pipe < 0 || pipe > 2 then None
    else
    let delta = pipe * 0x1000
    let trans = read (0x70008 + delta)
    if trans = -1 || trans &&& 0xC0000000 <> 0xC0000000 then None
    else
        let ddi = read (0x60400 + delta)
        let port = (ddi >>> 28) &&& 7
        let mode = (ddi >>> 24) &&& 7
        if ddi >= 0 || port < 1 || port > 3 || mode > 2 ||
           read (0x46140 + pipe * 4) &&& 0xE0000000 <> ((port + 1) <<< 29) then None
        elif mode = 2 && normalDp port (ddi &&& 14) read then Some (struct (port, mode))
        elif mode < 2 && read (0x64000 + port * 256) &&& 0x80000080 = 0x80000000 &&
             read (0x64040 + port * 256) >= 0 then Some (struct (port, mode))
        else None

// Adopt only a *lit* panel. A dark panel at boot may belong to firmware,
// AUX or an external controller. Only reopen a gate that we closed ourselves.
type PchPanel = private {
    Layout: int
    Pipe: int
    Ddi: int
    Power: int
    PwmCtl: int
    Increment: int
    Period: int
    mutable Gated: bool
}

// i915 intel_ddi.c: eDP uses port A and one of two pipe A encodings,
// or pipe B/C. Check the actual transport too: SST in normal operation,
// scrambling on, matching 1/2/4 lane widths, not training or idle.
let private panelRegisters layout pipe (read: int -> int) =
    let trans = read 0x7F008
    if trans = -1 || trans &&& 0xC0000000 <> 0xC0000000 then None
    else
        let ddi = read 0x6F400
        let source = (ddi >>> 12) &&& 7
        let width = ddi &&& 14
        if pipe < 0 || pipe > 2 || ddi &&& 0xF7000000 <> 0x82000000 ||
           (source <> 4 + pipe && not (source = 0 && pipe = 0)) ||
           not (normalDp 0 width read) ||
           read 0xC7200 &&& 0xB800000F <> 0x80000008 then None
        else
            let power = read 0xC7204
            let ctl = read 0xC8250
            // LPT/WPT: never take ownership from CPU PWM. Only an already
            // enabled PCH override can be adopted without changing the mux.
            let chicken = read (if layout = 1 then 0xC2004 else 0xC2000)
            if (layout <> 1 && layout <> 2) || (layout = 1 && ctl &&& 0x40000000 = 0) ||
               power = -1 || power &&& 1 = 0 || ctl &&& 0x9FFFFFFF <> 0x80000000 ||
               chicken = -1 || read 0x48250 &&& 0x80000000 <> 0 then None
            else
                let pwm = read 0xC8254
                let period = (pwm >>> 16) &&& 0xFFFF
                let duty = pwm &&& 0xFFFF
                if pwm = -1 || duty = 0 || duty > period then None
                else Some (struct (ddi, power, ctl, chicken &&& (if layout = 1 then 32 else 1), period, duty))

let private panelPercent period duty = max 1 ((100 * duty + period / 2) / period)

let readPchPanelFields layout pipe read =
    match panelRegisters layout pipe read with
    | Some (struct (ddi, power, ctl, increment, period, duty)) when power &&& 4 <> 0 ->
        struct (true, ddi, power, ctl, increment, period, panelPercent period duty)
    | _ -> struct (false, 0, 0, 0, 0, 0, 0)

let readPchPanel layout pipe read =
    let struct (ok, ddi, power, ctl, increment, period, pct) = readPchPanelFields layout pipe read
    if ok then
        let panel =
            { Layout = layout; Pipe = pipe; Ddi = ddi; Power = power; PwmCtl = ctl
              Increment = increment; Period = period; Gated = false }
        Some (struct (panel, pct))
    else None

// Refuse a changed route, PPS state, PWM polarity, frequency or clock scale.
// Zero is not a live duty: we blank using EDP_BLC_ENABLE, not a zero PWM.
let private panelDutyFields layout pipe ddi expectedPower expectedCtl expectedIncrement expectedPeriod read =
    match panelRegisters layout pipe read with
    | Some (struct (curDdi, curPower, curCtl, curIncrement, curPeriod, duty))
        when curDdi = ddi && curPower = expectedPower && curCtl = expectedCtl &&
             curIncrement = expectedIncrement && curPeriod = expectedPeriod -> duty
    | _ -> 0

// Linux intel_pps.c: PP_ON/OFF_DELAYS.T8/T9 are in 100us units, rounded
// up to ms. Use the eDP spec fallback when firmware supplied no delay.
// The panel itself never powers down; wait the full T8 before ungating
// rather than assuming a firmware power-on timestamp.
let private panelDelayUs reg =
    let ticks = reg &&& 0x1FFF
    if ticks = 0 then 50000 else ((ticks + 9) / 10) * 1000

// intel_pps_backlight_power: post the bit-only PP_CONTROL update, wait T9
// after blanking. On wake set and verify the PWM while still dark, then
// recheck the live route after sleeping. No panel power, PLL or AUX changes.
// Returns struct (ok, newGated) so callers can keep scalar state with no heap object.
let setPchPanelState layout pipe ddi power pwmCtl increment period gated pct
                     read (write: int -> int -> unit) (delay: int -> unit) =
    let expectedPower = if gated then power &&& ~~~4 else power
    let duty = panelDutyFields layout pipe ddi expectedPower pwmCtl increment period read
    if duty = 0 || pct < 0 || pct > 100 then struct (false, gated)
    elif pct = 0 then
        if gated then struct (true, true)
        else
            let off = read 0xC720C
            // Never blank if the restore delay register is inaccessible.
            if off = -1 || read 0xC7208 = -1 || read 0xC7204 <> power then struct (false, false)
            else
                let blanked = power &&& ~~~4
                write 0xC7204 blanked
                if read 0xC7204 <> blanked then struct (false, false)
                else
                    delay (panelDelayUs off)
                    struct (true, true)
    else
        let on = if gated then read 0xC7208 else 0
        // Preserve the exact (possibly fractional percent) firmware duty
        // when restoring the same brightness.
        let target =
            if panelPercent period duty = pct then duty
            else max 1 ((period * pct + 50) / 100)
        let value = (period <<< 16) ||| target
        if on = -1 || value = -1 then struct (false, gated)
        else
            if target <> duty then write 0xC8254 value
            if target <> duty && read 0xC8254 <> value then struct (false, gated)
            elif not gated then struct (true, false)
            else
                delay (panelDelayUs on)
                if panelDutyFields layout pipe ddi (power &&& ~~~4) pwmCtl increment period read <> target ||
                   read 0xC7204 <> (power &&& ~~~4) then struct (false, true)
                else
                    write 0xC7204 power
                    if read 0xC7204 <> power then struct (false, true)
                    else struct (true, false)

let setPchPanel panel pct read (write: int -> int -> unit) (delay: int -> unit) =
    let struct (ok, gated) =
        setPchPanelState panel.Layout panel.Pipe panel.Ddi panel.Power panel.PwmCtl
                         panel.Increment panel.Period panel.Gated pct read write delay
    if ok then panel.Gated <- gated
    ok

// i915 intel_link_compute_m_n, RGB 6 or 8 bpc, SST, 8b/10b. For a link that
// fits, reducing the fixed data N from 2^27 to 24 bits always takes four
// shifts. Integer truncation commutes with these shifts.
let dpMnBpc (clock: int) (rate: int) (lanes: int) (bpc: int) =
    if clock <= 0 || rate <= 0 || lanes <= 0 || lanes > 4 || bpc <= 0 || bpc > 16 then struct (0, 0, 0, 0)
    else
        let bpp = int64 bpc * 3L
        let dataDenom = int64 rate * int64 lanes * 8L
        let dataM = int64 clock * bpp * 0x800000L / dataDenom
        let linkM = int64 clock * 0x80000L / int64 rate
        if dataM < 0L || dataM > 0xFFFFFFL || linkM < 0L || linkM > 0xFFFFFFL then struct (0, 0, 0, 0)
        else struct ((63 <<< 25) ||| int dataM, 0x800000, int linkM, 0x80000)

let dpMn24 (clock: int) (rate: int) (lanes: int) = dpMnBpc clock rate lanes 8

// EDID 1.3/1.4 digital panel color depth (byte 19 revision, byte 20 input def).
// Returns 6 for EDID 1.4 6 bpc panels, 8 for EDID 1.3 or 8+/undefined digital
// panels, and 0 for analog inputs.
let edidBpc rev inputDef =
    if inputDef &&& 0x80 = 0 then 0
    elif rev < 4 then 8
    elif inputDef &&& 0x70 = 0x10 then 6
    else 8

// SKL/KBL PIPE_MISC (0x70030): bits 7:5 BPC (0=8, 2=6), bit 4 dither enable,
// bits 3:2 dither type (0=spatial). Returns -1 for unsupported bpc.
let sklPipeMisc bpc dither =
    if bpc <> 6 && bpc <> 8 then -1
    else
        (if bpc = 6 then 2 <<< 5 else 0) ||| (if dither then 1 <<< 4 else 0)

// DP TRANS_MSA_MISC (t + 0x410): bit 0 sync clock, bits 7:5 BPC (0=6, 1=8).
// Returns -1 for unsupported bpc.
let sklMsaMisc bpc =
    if bpc = 8 then 0x21
    elif bpc = 6 then 0x01
    else -1

// SKL/KBL shared DPLL0..3 registers and encodings (Intel SKL PRM Vol 2c,
// Linux i915 intel_dpll_mgr.c). DPLL0 (LCPLL1) feeds CDCLK/eDP; DPLL1 is
// LCPLL2; DPLL2/3 are WRPLL1/2 (CFGCR1/2 exist for DPLL1..3 only).
let sklDpllCtlReg pll =
    match pll with
    | 0 -> 0x46010
    | 1 -> 0x46014
    | 2 -> 0x46040
    | 3 -> 0x46044
    | _ -> -1

let sklDpllCfgcr1Reg pll =
    if pll >= 1 && pll <= 3 then 0x6C040 + (pll - 1) * 8 else -1

let sklDpllCfgcr2Reg pll =
    if pll >= 1 && pll <= 3 then 0x6C044 + (pll - 1) * 8 else -1

let sklDpLinkRateCode rateKHz =
    match rateKHz with
    | 540000 -> 0
    | 270000 -> 1
    | 162000 -> 2
    | 324000 -> 3
    | 216000 -> 4
    | 432000 -> 5
    | _ -> -1

let sklDpllCtrl1Mask pll =
    if pll >= 0 && pll <= 3 then 0x3F <<< (pll * 6) else 0

let sklDpllCtrl1Dp pll rateKHz ssc =
    let code = sklDpLinkRateCode rateKHz
    if pll < 0 || pll > 3 || code < 0 then -1
    else (1 ||| (code <<< 1) ||| (if ssc then 16 else 0)) <<< (pll * 6)

// HDMI cannot use DPLL0 (it drives CDCLK as LCPLL1).
let sklDpllCtrl1Hdmi pll =
    if pll < 1 || pll > 3 then -1
    else (1 ||| 32) <<< (pll * 6)

let sklDpllCtrl2Mask port =
    if port >= 0 && port <= 4 then (7 <<< (port * 3)) ||| (1 <<< (15 + port)) else 0

let sklDpllCtrl2Port port pll =
    if port < 0 || port > 4 || pll < 0 || pll > 3 then -1
    else (1 ||| (pll <<< 1)) <<< (port * 3)

// SKL WRPLL calculation (i915 skl_ddi_calculate_wrpll, 24 MHz reference).
// Searches even dividers first, falling back to odd dividers if none fits
// within [-6%, +1%] of central frequency (8.4, 9.0, 9.6 GHz).
let private sklWrpllCentralFreqs : int64[] = [| 8400000000L; 9000000000L; 9600000000L |]
let private sklWrpllEvenDivs : int[] =
    [| 4; 6; 8; 10; 12; 14; 16; 18; 20; 24; 28; 30; 32; 36; 40; 42; 44; 48
       52; 54; 56; 60; 64; 66; 68; 70; 72; 76; 78; 80; 84; 88; 90; 92; 96; 98 |]
let private sklWrpllOddDivs : int[] = [| 3; 5; 7; 9; 15; 21; 35 |]

let private sklWrpllFactor p =
    if p % 2 = 0 then
        if p = 2 then struct (1, 1, 2)
        elif p % 4 = 0 then struct (2, p / 4, 2)
        elif p % 6 = 0 then struct (3, p / 6, 2)
        elif p % 5 = 0 then struct (2, p / 10, 5)
        else struct (7, p / 14, 2)
    elif p = 3 then struct (3, 1, 1)
    elif p = 5 then struct (1, 1, 5)
    elif p = 7 then struct (7, 1, 1)
    elif p % 5 = 0 then struct (p / 5, 1, 5)
    else struct (p / 3, 1, 3)

let private sklWrpllSearch (afe: int64) (divs: int[]) =
    let mutable bestP = 0
    let mutable bestCentral = 0L
    let mutable bestDev = 10000L
    for i = 0 to 2 do
        let central = sklWrpllCentralFreqs.[i]
        for j = 0 to divs.Length - 1 do
            let p = divs.[j]
            let dco = afe * int64 p
            if dco >= central then
                let dev = ((dco - central) * 10000L) / central
                if dev < 100L && dev < bestDev then
                    bestDev <- dev
                    bestP <- p
                    bestCentral <- central
            else
                let dev = ((central - dco) * 10000L) / central
                if dev < 600L && dev < bestDev then
                    bestDev <- dev
                    bestP <- p
                    bestCentral <- central
    struct (bestP, bestCentral)

let sklCalcWrpll (portClockKHz: int) =
    if portClockKHz < 25000 || portClockKHz > 594000 then struct (false, 0, 0)
    else
        let afe = int64 portClockKHz * 5000L
        let struct (evenP, evenCentral) = sklWrpllSearch afe sklWrpllEvenDivs
        let struct (bestP, bestCentral) =
            if evenP > 0 then struct (evenP, evenCentral)
            else sklWrpllSearch afe sklWrpllOddDivs
        if bestP = 0 then struct (false, 0, 0)
        else
            let struct (p0, p1, p2) = sklWrpllFactor bestP
            let dco = afe * int64 bestP
            let dcoInt = int (dco / 24000000L)
            let dcoFrac = int (((dco % 24000000L) * 32768L) / 24000000L)
            let centralCode = if bestCentral = 9600000000L then 0 elif bestCentral = 9000000000L then 1 else 3
            let pdivCode = if p0 = 1 then 0 elif p0 = 2 then 1 elif p0 = 3 then 2 else 4
            let kdivCode = if p2 = 5 then 0 elif p2 = 2 then 1 elif p2 = 3 then 2 else 3
            let qdivMode = if p1 = 1 then 0 else 1
            let cfgcr1 = (1 <<< 31) ||| (dcoFrac <<< 9) ||| dcoInt
            let cfgcr2 = (p1 <<< 8) ||| (qdivMode <<< 7) ||| (kdivCode <<< 5) ||| (pdivCode <<< 2) ||| centralCode
            struct (true, cfgcr1, cfgcr2)

let sklWrpllGetFreq cfgcr1 cfgcr2 =
    if cfgcr1 = -1 || cfgcr2 = -1 || cfgcr1 &&& (1 <<< 31) = 0 then 0
    else
        let p0 =
            match (cfgcr2 >>> 2) &&& 7 with
            | 0 -> 1
            | 1 -> 2
            | 2 -> 3
            | 4 -> 7
            | _ -> 0
        let p2 =
            match (cfgcr2 >>> 5) &&& 3 with
            | 0 -> 5
            | 1 -> 2
            | 2 -> 3
            | 3 -> 1
            | _ -> 0
        let p1 = if (cfgcr2 >>> 7) &&& 1 = 1 then (cfgcr2 >>> 8) &&& 0xFF else 1
        let div = 5 * p0 * p1 * p2
        if p0 = 0 || p1 = 0 || p2 = 0 || div = 0 then 0
        else
            let dcoInt = int64 (cfgcr1 &&& 0x1FF)
            let dcoFrac = int64 ((cfgcr1 >>> 9) &&& 0x7FFF)
            let dcoKHz = dcoInt * 24000L + (dcoFrac * 24000L) / 32768L
            int (dcoKHz / int64 div)

// SKL/KBL 892-block single-slice DDB partitioning and linear XRGB8888 watermarks
// (Intel SKL PRM Vol 12, Linux i915 skl_watermark.c).
let sklDdbSize = 892
let sklCursorBlocks = 8
let sklDdbAlign = 4

let sklDdbAlloc pipe activeMask w0 w1 w2 =
    let mask = activeMask &&& 7
    if pipe < 0 || pipe > 2 || (mask &&& (1 <<< pipe)) = 0 then struct (0, 0)
    else
        let wp q = if q = 0 then w0 elif q = 1 then w1 else w2
        let w = wp pipe
        if w <= 0 then struct (0, 0)
        else
            let mutable total = 0L
            let mutable prefix = 0L
            let mutable valid = true
            for q = 0 to 2 do
                if (mask &&& (1 <<< q)) <> 0 then
                    let wq = wp q
                    if wq <= 0 then valid <- false
                    else
                        total <- total + int64 wq
                        if q < pipe then prefix <- prefix + int64 wq
            if not valid || total <= 0L then struct (0, 0)
            else
                let startBlk = int (int64 sklDdbSize * prefix / total)
                let endBlk = int (int64 sklDdbSize * (prefix + int64 w) / total)
                struct (startBlk, endBlk)

// Multi-pipe 892-block DDB partitioner with 4-block alignment and reserved
// 8-block cursor range per active pipe (1/2/3 pipes, any subset mask 1..7).
// Reserves 12 blocks (4 plane + 8 cursor) per active pipe and splits the
// remaining 4-block units proportionally with largest-remainder fairness
// (ties broken toward higher pipe index, e.g. 2 equal pipes -> 444/448,
// 3 equal pipes -> 296/296/300). Returns struct (planeStart, planeEnd,
// curStart, curEnd) with exclusive end bounds, or all zeros on invalid input.
let sklDdbPartition pipe activeMask w0 w1 w2 =
    let mask = activeMask &&& 7
    if pipe < 0 || pipe > 2 || (mask &&& (1 <<< pipe)) = 0 then struct (0, 0, 0, 0)
    else
        let aOn0 = (mask &&& 1) <> 0
        let aOn1 = (mask &&& 2) <> 0
        let aOn2 = (mask &&& 4) <> 0
        if (aOn0 && w0 <= 0) || (aOn1 && w1 <= 0) || (aOn2 && w2 <= 0) then struct (0, 0, 0, 0)
        else
            let cnt = (if aOn0 then 1 else 0) + (if aOn1 then 1 else 0) + (if aOn2 then 1 else 0)
            let totalW =
                (if aOn0 then int64 w0 else 0L) +
                (if aOn1 then int64 w1 else 0L) +
                (if aOn2 then int64 w2 else 0L)
            let minUnits = (sklCursorBlocks + sklDdbAlign) / sklDdbAlign
            let totalUnits = sklDdbSize / sklDdbAlign
            let extra = totalUnits - cnt * minUnits
            if cnt = 0 || totalW <= 0L || extra < 0 then struct (0, 0, 0, 0)
            else
                let mutable u0 = 0
                let mutable u1 = 0
                let mutable u2 = 0
                let mutable r0 = -1L
                let mutable r1 = -1L
                let mutable r2 = -1L
                if aOn0 then
                    let num = int64 extra * int64 w0
                    u0 <- minUnits + int (num / totalW)
                    r0 <- num % totalW
                if aOn1 then
                    let num = int64 extra * int64 w1
                    u1 <- minUnits + int (num / totalW)
                    r1 <- num % totalW
                if aOn2 then
                    let num = int64 extra * int64 w2
                    u2 <- minUnits + int (num / totalW)
                    r2 <- num % totalW
                let mutable left = totalUnits - (u0 + u1 + u2)
                while left > 0 do
                    let mutable bestQ = -1
                    let mutable bestR = -1L
                    if aOn0 && r0 >= bestR then bestR <- r0; bestQ <- 0
                    if aOn1 && r1 >= bestR then bestR <- r1; bestQ <- 1
                    if aOn2 && r2 >= bestR then bestR <- r2; bestQ <- 2
                    if bestQ = 0 then u0 <- u0 + 1; r0 <- -1L
                    elif bestQ = 1 then u1 <- u1 + 1; r1 <- -1L
                    elif bestQ = 2 then u2 <- u2 + 1; r2 <- -1L
                    left <- left - 1
                let prefixUnits =
                    (if pipe > 0 then u0 else 0) + (if pipe > 1 then u1 else 0)
                let myUnits = if pipe = 0 then u0 elif pipe = 1 then u1 else u2
                let pipeStart = prefixUnits * sklDdbAlign
                let pipeEnd = (prefixUnits + myUnits) * sklDdbAlign
                let curStart = pipeEnd - sklCursorBlocks
                struct (pipeStart, curStart, curStart, pipeEnd)

let sklDdbPipeRange pipe activeMask w0 w1 w2 =
    let struct (ps, _, _, ce) = sklDdbPartition pipe activeMask w0 w1 w2
    struct (ps, ce)

let sklBufCfg startBlk endExcl =
    if startBlk < 0 || endExcl <= startBlk || endExcl > sklDdbSize then -1
    else startBlk ||| ((endExcl - 1) <<< 16)

// SKL/KBL CDCLK validation and SKL_PCODE_CDCLK_CONTROL (0x7) handshake
// (Linux v7.0 i915_reg.h, intel_display_regs.h, intel_cdclk.c).
// CDCLK_CTL bits 27:26: 0=450/432, 1=540, 2=337.5/308.571, 3=675/617.143.
let sklPcodeCdclkControl = 0x7
let sklCdclkPrepareForChange = 0x3
let sklCdclkReadyForChange = 0x1
let sklCdclkVco8100 = 8100000
let sklCdclkVco8640 = 8640000
let sklRegCdclkCtl = 0x46000
let sklRegLcpll1Ctl = 0x46010
let sklRegDpllCtrl1 = 0x6C058
let sklLcpllPllEnable = 1 <<< 31
let sklLcpllPllLock = 1 <<< 30
let sklCdclkFreqSelMask = 3 <<< 26
let sklCdclkFreqDecimalMask = 0x7FF
let sklCdclkCtlMask = sklCdclkFreqSelMask ||| sklCdclkFreqDecimalMask
let sklCdclkDivmuxCdOverride = 1 <<< 19

let sklValidCdclkVco vco cdclk =
    if vco = sklCdclkVco8100 then
        cdclk = 337500 || cdclk = 450000 || cdclk = 540000 || cdclk = 675000
    elif vco = sklCdclkVco8640 then
        cdclk = 308571 || cdclk = 432000 || cdclk = 540000 || cdclk = 617143
    else false

// SKL 8.1 GHz VCO (WA#1183 disallows 8.64 GHz VCO on SKL itself).
let sklValidCdclk cdclk = sklValidCdclkVco sklCdclkVco8100 cdclk

let sklCdclkFreqSel vco cdclk =
    if vco = sklCdclkVco8100 then
        match cdclk with
        | 450000 -> 0
        | 540000 -> 1
        | 337500 -> 2
        | 675000 -> 3
        | _ -> -1
    elif vco = sklCdclkVco8640 then
        match cdclk with
        | 432000 -> 0
        | 540000 -> 1
        | 308571 -> 2
        | 617143 -> 3
        | _ -> -1
    else -1

let sklCdclkFromSel vco sel =
    if vco = sklCdclkVco8100 then
        match sel with
        | 0 -> 450000
        | 1 -> 540000
        | 2 -> 337500
        | 3 -> 675000
        | _ -> 0
    elif vco = sklCdclkVco8640 then
        match sel with
        | 0 -> 432000
        | 1 -> 540000
        | 2 -> 308571
        | 3 -> 617143
        | _ -> 0
    else 0

let sklCdclkDecimal cdclk =
    if cdclk < 1000 then -1
    else (cdclk - 1000 + 250) / 500

let sklCdclkCtlVal vco cdclk =
    let sel = sklCdclkFreqSel vco cdclk
    let dec = sklCdclkDecimal cdclk
    if sel < 0 || dec < 0 || dec > 0x7FF then -1
    else (sel <<< 26) ||| dec

let sklCdclkVoltageLevelVco vco cdclk =
    if not (sklValidCdclkVco vco cdclk) then -1
    elif cdclk > 540000 then 3
    elif cdclk > 450000 then 2
    elif cdclk > 337500 then 1
    else 0

let sklCdclkVoltageLevel cdclk = sklCdclkVoltageLevelVco sklCdclkVco8100 cdclk

let sklCdclkPrepare (pcode: int -> int -> int) (delay: int -> unit) =
    let mutable ok = false
    let mutable tries = 0
    while not ok && tries < 30 do
        let r = pcode sklPcodeCdclkControl sklCdclkPrepareForChange
        if r >= 0 && (r &&& sklCdclkReadyForChange) = sklCdclkReadyForChange then
            ok <- true
        else
            delay 100
        tries <- tries + 1
    ok

let sklCdclkFinishVco vco targetCdclk (pcode: int -> int -> int) =
    let volt = sklCdclkVoltageLevelVco vco targetCdclk
    if volt < 0 then struct (false, -1)
    else
        let ack = pcode sklPcodeCdclkControl volt
        if ack < 0 then struct (false, -1)
        else struct (true, volt)

let sklCdclkFinish targetCdclk (pcode: int -> int -> int) =
    sklCdclkFinishVco sklCdclkVco8100 targetCdclk pcode

let sklCdclkControl targetCdclk (pcode: int -> int -> int) (delay: int -> unit) =
    if not (sklValidCdclk targetCdclk) then struct (false, -1)
    elif not (sklCdclkPrepare pcode delay) then struct (false, -1)
    else sklCdclkFinish targetCdclk pcode

// Linux v7.0 intel_cdclk.c: skl_dpll0_link_rate / skl_dpll0_update /
// skl_dpll0_enable / skl_dpll0_disable / skl_set_cdclk (Wa Display #1183).
let sklDpll0LinkRate vco =
    if vco = sklCdclkVco8640 then 216000
    elif vco = sklCdclkVco8100 then 162000
    else 0

// DPLL_CTRL1 DPLL0 link rate code (bits 3:1) -> VCO kHz (0 if invalid).
let sklDpll0VcoOfRate rateCode =
    match rateCode with
    | 0 | 1 | 2 | 3 -> sklCdclkVco8100
    | 4 | 5 -> sklCdclkVco8640
    | _ -> 0

let private sklWaitMask (read: int -> int) (delay: int -> unit) reg mask expected maxTries =
    let mutable left = maxTries
    let mutable v = read reg
    while left > 0 && v <> -1 && (v &&& mask) <> expected do
        delay 50
        left <- left - 1
        v <- read reg
    v <> -1 && (v &&& mask) = expected

let sklDpll0Disable (read: int -> int) (write: int -> int -> unit) (delay: int -> unit) =
    let cur = read sklRegLcpll1Ctl
    if cur = -1 then false
    else
        write sklRegLcpll1Ctl (cur &&& ~~~sklLcpllPllEnable)
        sklWaitMask read delay sklRegLcpll1Ctl sklLcpllPllLock 0 20

let sklDpll0Enable targetVco (read: int -> int) (write: int -> int -> unit) (delay: int -> unit) =
    let rate = sklDpll0LinkRate targetVco
    let ctrlBits = sklDpllCtrl1Dp 0 rate false
    if rate = 0 || ctrlBits < 0 then false
    else
        let origCtrl = read sklRegDpllCtrl1
        let origLcpll = read sklRegLcpll1Ctl
        if origCtrl = -1 || origLcpll = -1 then false
        else
            let nextCtrl = (origCtrl &&& ~~~(sklDpllCtrl1Mask 0)) ||| ctrlBits
            write sklRegDpllCtrl1 nextCtrl
            if read sklRegDpllCtrl1 = -1 then
                write sklRegDpllCtrl1 origCtrl
                false
            else
                write sklRegLcpll1Ctl (origLcpll ||| sklLcpllPllEnable)
                if sklWaitMask read delay sklRegLcpll1Ctl sklLcpllPllLock sklLcpllPllLock 100 then true
                else
                    write sklRegLcpll1Ctl (origLcpll &&& ~~~sklLcpllPllEnable)
                    write sklRegDpllCtrl1 origCtrl
                    let _ = read sklRegDpllCtrl1
                    false

// Full SKL/KBL CDCLK_CTL + LCPLL1 transition following Linux v7.0 skl_set_cdclk
// and Wa Display #1183 (CDCLK_DIVMUX_CD_OVERRIDE bracketing).
// On error after mutating hardware, clears CDCLK_DIVMUX_CD_OVERRIDE and restores
// CDCLK_CTL (plus LCPLL1_CTL/DPLL_CTRL1 if VCO enable was attempted).
let sklSetCdclkVco curVco targetVco targetCdclk
                   (read: int -> int) (write: int -> int -> unit)
                   (pcode: int -> int -> int) (delay: int -> unit) =
    let freqBits = sklCdclkCtlVal targetVco targetCdclk
    let validCur = curVco = 0 || curVco = sklCdclkVco8100 || curVco = sklCdclkVco8640
    if not validCur || freqBits < 0 || not (sklValidCdclkVco targetVco targetCdclk) then
        struct (false, -1)
    elif not (sklCdclkPrepare pcode delay) then
        struct (false, -1)
    else
        let vcoChanged = curVco <> targetVco
        let origCtrl1 = if vcoChanged then read sklRegDpllCtrl1 else 0
        let origLcpll1 = if vcoChanged then read sklRegLcpll1Ctl else 0
        if vcoChanged && (origCtrl1 = -1 || origLcpll1 = -1) then
            struct (false, -1)
        elif curVco <> 0 && vcoChanged && not (sklDpll0Disable read write delay) then
            struct (false, -1)
        else
            let origCtl = read sklRegCdclkCtl
            if origCtl = -1 then struct (false, -1)
            else
                let safeOrigCtl = origCtl &&& ~~~sklCdclkDivmuxCdOverride
                let mutable ctl = origCtl
                let rollback (revertPll: bool) =
                    write sklRegCdclkCtl safeOrigCtl
                    let _ = read sklRegCdclkCtl
                    if revertPll then
                        write sklRegLcpll1Ctl (origLcpll1 &&& ~~~sklLcpllPllEnable)
                        write sklRegDpllCtrl1 origCtrl1
                        let _ = read sklRegDpllCtrl1
                        ()
                    struct (false, -1)
                if vcoChanged then
                    ctl <- (ctl &&& ~~~sklCdclkCtlMask) ||| freqBits
                    write sklRegCdclkCtl ctl
                // Wa Display #1183: set CDCLK_DIVMUX_CD_OVERRIDE before PLL/freq switch.
                ctl <- ctl ||| sklCdclkDivmuxCdOverride
                write sklRegCdclkCtl ctl
                let post1 = read sklRegCdclkCtl
                if post1 = -1 || (post1 &&& sklCdclkDivmuxCdOverride) = 0 then
                    rollback false
                elif vcoChanged && not (sklDpll0Enable targetVco read write delay) then
                    rollback false
                else
                    // Wa Display #1183: clear freq/decimal, write target, clear override.
                    ctl <- ctl &&& ~~~sklCdclkCtlMask
                    write sklRegCdclkCtl ctl
                    ctl <- ctl ||| freqBits
                    write sklRegCdclkCtl ctl
                    ctl <- ctl &&& ~~~sklCdclkDivmuxCdOverride
                    write sklRegCdclkCtl ctl
                    let post2 = read sklRegCdclkCtl
                    if post2 = -1 || post2 <> ctl then
                        rollback vcoChanged
                    else
                        let struct (ok, volt) = sklCdclkFinishVco targetVco targetCdclk pcode
                        if ok then struct (true, volt)
                        else rollback vcoChanged

// SKL WA#1183 restricts SKL to the 8.1 GHz VCO (rejects 308.571 / 617.143 MHz).
let sklSetCdclk curVco targetCdclk
                (read: int -> int) (write: int -> int -> unit)
                (pcode: int -> int -> int) (delay: int -> unit) =
    sklSetCdclkVco curVco sklCdclkVco8100 targetCdclk read write pcode delay

// SKL pre-ICL DDI_BUF_TRANS tables and signal-level / iboost programming
// (Intel SKL PRM Vol 2c/12, Linux v7.0 intel_ddi_buf_trans.c & intel_ddi.c).
// SKU: 0 = H/S, 1 = U (ULT), 2 = Y (ULX).
// Kind: 0 = DP, 1 = eDP (1.4 low vswing), 2 = HDMI.
let sklDispIoCrTxBmuCr0 = 0x6C00C
let sklDdiBufBalanceLegEnable = 0x80000000
let sklDdiBufEmpMask = 0x0F000000
let sklHdmiDefaultEntry = 8

let sklSkuOf did =
    match did with
    | 0x1906 | 0x1913 | 0x1916 | 0x1921 | 0x1923 | 0x1926 | 0x1927
    | 0x5906 | 0x5913 | 0x5916 | 0x5921 | 0x5923 | 0x5926 | 0x5927
    | 0x3EA0 | 0x3EA1 | 0x3EA2 | 0x3EA3 | 0x3EA4
    | 0x3EA5 | 0x3EA6 | 0x3EA7 | 0x3EA8 | 0x3EA9
    | 0x9B21 | 0x9B41 | 0x9BAA | 0x9BAC | 0x9BCA | 0x9BCC -> 1
    | 0x190E | 0x1915 | 0x191E
    | 0x590E | 0x5915 | 0x591C | 0x591E | 0x87C0 | 0x87CA -> 2
    | _ -> 0

// Pre-ICL TRANSCODER_EDP (0x6F000 / 0x7F008) helpers (Intel SKL PRM Vol 2c,
// Linux v7.0 intel_display_regs.h / intel_ddi.c).
let sklEdpTransPipe (funcCtl: int) =
    if funcCtl &&& (1 <<< 31) = 0 then -1
    else
        match (funcCtl >>> 12) &&& 7 with
        | 0 | 4 -> 0
        | 5 -> 1
        | 6 -> 2
        | _ -> -1

let sklTransBase (isEdp: bool) (pipe: int) =
    if isEdp then 0x6F000
    elif pipe >= 0 && pipe <= 3 then 0x60000 + pipe * 0x1000
    else -1

let sklTransReg (isEdp: bool) (pipe: int) (off: int) =
    let b = sklTransBase isEdp pipe
    if b < 0 then -1 else b + (off - 0x60000)

let sklTransConfReg (isEdp: bool) (pipe: int) =
    if isEdp then 0x7F008
    elif pipe >= 0 && pipe <= 3 then 0x70008 + pipe * 0x1000
    else -1

// Gen9 Core pipes whose planes may be read. HSW_PWR_WELL_CTL2 bit 30 is the
// PW2 state (bit 31 is only the request). i915 SKL_PW_2_POWER_DOMAINS: PW2
// gates pipes B and C and all regular transcoders, A included. So a count of
// 1 leaves just pipe A and TRANSCODER_EDP. A failed read allows none.
let gen9PoweredPipes (read: int -> int) =
    let wells = read 0x45404
    if wells = -1 then 0
    elif wells &&& (1 <<< 30) = 0 then 1
    else 3

// Whether a Gen9 Core pipe feeds a transcoder: 1 = running, 0 = stopped,
// -1 = failed read, enable/state bits disagree, or undecodable eDP source.
// Without PW2 (powered < 3) only eDP can be checked, so anything else is -1.
let private sklPipeState powered pipe (read: int -> int) =
    let edp = read (sklTransConfReg true pipe)
    let edpStopped = edp <> -1 && edp &&& 0xC0000000 = 0
    let ddi = if edp = -1 || edpStopped then 0 else read 0x6F400
    // Enabled, port A, DP SST. An all-ones read fails this too.
    let source = if ddi &&& 0xF7000000 = 0x82000000 then sklEdpTransPipe ddi else -1
    if source = pipe && edp &&& 0xC0000000 = 0xC0000000 then 1
    elif powered < 3 then -1
    else
        let conf = read (sklTransConfReg false pipe)
        if conf <> -1 && conf &&& 0xC0000000 = 0xC0000000 then 1
        elif conf = -1 || conf &&& 0xC0000000 <> 0 then -1
        elif edpStopped || (source >= 0 && source <> pipe) then 0
        else -1

// The one running pipe that scans out this surface, or -1 to leave firmware
// in charge. Flipping just one pipe of a clone would strand the other panel,
// so any other pipe not known to be stopped must not show the surface.
// powered comes from gen9PoweredPipes.
let gen9AdoptPipe did powered surface width height pitch apertureBytes (read: int -> int) =
    let first = int64 surface
    let last = first + int64 pitch * int64 height
    // intelPickGgttBase works in int: 32-row padding, then 1 MiB alignment.
    let padded = first + int64 pitch * ((int64 height + 31L) / 32L * 32L)
    if surface < 0 || padded + 0xFFFFFL > 0x7FFFFFFFL then -1
    else
        let mutable found = -1
        let mutable safe = true
        for pipe = 0 to powered - 1 do
            let delta = pipe * 0x1000
            let ctl = read (0x70180 + delta)
            if ctl &&& (1 <<< 31) <> 0 then
                let armed = read (0x7019C + delta)
                let live = read (0x701AC + delta)
                let armedAt = int64 armed &&& 0xFFFFF000L
                let liveAt = int64 live &&& 0xFFFFF000L
                let plane = readPlane did 9 pipe apertureBytes read
                // A plane starting below the surface must be linear and
                // decodable to prove that it ends before it.
                let endsBefore =
                    match plane with
                    | Some (struct (s, _, h, p)) -> int64 s + int64 p * int64 h <= first
                    | None -> false
                let apart =
                    ctl <> -1 && armed <> -1 && live <> -1 &&
                    ((armedAt >= last && liveAt >= last) || endsBefore)
                let state = if apart then 0 else sklPipeState powered pipe read
                if state <> 0 then
                    // Flips replace only PLANE_SURF: no color key (22:21) or
                    // async flip (9) may stay armed.
                    let matches =
                        match plane with
                        | Some (struct (s, w, h, p)) ->
                            s = surface && w = width && h = height && p = pitch && ctl &&& 0x00600200 = 0
                        | None -> false
                    if state = 1 && matches && found < 0 then found <- pipe else safe <- false
        if safe then found else -1

let sklIsKblBufTrans did =
    let hi = (did >>> 8) &&& 0xFF
    hi = 0x59 || hi = 0x3E || hi = 0x9B || did = 0x87C0 || did = 0x87CA

// Pre-TGL (SKL/KBL) TRANS_DDI_FUNC_CTL port / input select fields:
// eDP uses EDP_INPUT_SELECT (bits 14:12: 0=pipe A, 5=pipe B, 6=pipe C);
// external ports B/C/D use bits 30:28 (port << 28), unlike TGL+ (port+1 << 27).
let sklFuncCtl pipe port mode lanes syncFlags =
    if pipe < 0 || pipe > 2 || port < 0 || port > 3 || mode < 0 || mode > 2 then -1
    elif mode = 2 && lanes <> 1 && lanes <> 2 && lanes <> 4 then -1
    else
        let sel =
            if port = 0 then (if pipe = 0 then 0 else (4 + pipe) <<< 12)
            else port <<< 28
        let width = if mode = 2 then (lanes - 1) <<< 1 else 0
        sel ||| (mode <<< 24) ||| ((syncFlags &&& 3) <<< 16) ||| width

let sklDdiBufTransLoReg port idx =
    if port >= 0 && port <= 4 && idx >= 0 && idx <= 9 then 0x64E00 + port * 0x60 + idx * 8 else -1

let sklDdiBufTransHiReg port idx =
    if port >= 0 && port <= 4 && idx >= 0 && idx <= 9 then 0x64E00 + port * 0x60 + idx * 8 + 4 else -1

let sklDdiBufCtlReg port =
    if port >= 0 && port <= 4 then 0x64000 + port * 0x100 else -1

// Pre-TGL (HSW..ICL, incl. SKL/KBL/CFL/WHL/CML) vs TGL+ (DisplayVer >= 12)
// DP_TP_CTL / DP_TP_STATUS and DDI_BUF_CTL dispatch (Intel SKL/TGL PRM,
// Linux v7.0 intel_dp_regs.h / intel_display_regs.h).
let sklDpTpCtlReg port =
    if port >= 0 && port <= 4 then 0x64040 + port * 0x100 else -1

let sklDpTpStatusReg port =
    if port >= 0 && port <= 4 then 0x64044 + port * 0x100 else -1

let dpTpCtlReg displayVer port trans =
    if displayVer >= 12 then
        if trans >= 0 && trans <= 3 then 0x60540 + trans * 0x1000 else -1
    elif port >= 0 && port <= (if displayVer = 11 then 5 else 4) then 0x64040 + port * 0x100
    else -1

let dpTpStatusReg displayVer port trans =
    if displayVer >= 12 then
        if trans >= 0 && trans <= 3 then 0x60544 + trans * 0x1000 else -1
    elif port >= 0 && port <= (if displayVer = 11 then 5 else 4) then 0x64044 + port * 0x100
    else -1

let ddiBufOff displayVer port =
    if displayVer >= 12 then
        if port >= 0 && port <= 8 then 0x64000 + port * 0x100 else -1
    elif displayVer = 11 then
        if port >= 0 && port <= 5 then 0x64000 + port * 0x100 else -1
    else sklDdiBufCtlReg port

// Wave 7/8 cold-start, Gen9 PCH/HDMI, DDI_A_4_LANES, and Gen9 audio guards.
// Gen9 PCH classification (Linux v7.0 soc/intel_pch.h):
//   CNP-H (0xA300), CNP-LP (0x9D80), CMP-LP (0x0280), CMP2/CMP-H (0x0680)
//   use PCH_CNP rawclk/GMBUS layout. CMP-V (0xA380) is PCH_SPT compatible.
let pchIsCnp pchDid =
    match pchDid &&& 0xFF80 with
    | 0xA300 | 0x9D80 | 0x0280 | 0x0680 -> true
    | _ -> false

// Gen9 GMBUS pin mapping for external DDI ports B/C/D (ports 1..3):
//   SPT/KBP/CMP-V: DPB=5, DPC=4, DPD=6
//   CNP/CMP:       DPB=1, DPC=2, DPD=4
let sklGmbusPin isCnpPch port =
    if isCnpPch then
        match port with
        | 1 -> 1
        | 2 -> 2
        | 3 -> 4
        | _ -> 0
    else
        match port with
        | 1 -> 5
        | 2 -> 4
        | 3 -> 6
        | _ -> 0

// Pre-ICP / Gen9 (SPT/KBP/CMP-V PCH) vs CNP/CMP (cnp_rawclk without ICP_RAWCLK_NUM)
// vs ICP+ (cnp_rawclk with ICP_RAWCLK_NUM) vs DG1/DG2 38.4 MHz PCH_RAWCLK_FREQ (0xC6204):
//   SPT/KBP/CMP-V: bits 9:0 carry rawclk in MHz (24 MHz fixed).
//   CNP/CMP:       DIV(MHz) << 16 | DEN(4) << 26 (no NUM bit 11 on PCH_CNP).
//   ICP+:          DIV(MHz) << 16 | NUM(1) << 11 | DEN(4) << 26.
//   DG1/DG2:       DEN(3) << 26 | DIV(37) << 16 | NUM(2) << 11.
let rawclkFreqValPch displayVer isCnpPch dg1 is24 =
    if dg1 then (3 <<< 26) ||| (37 <<< 16) ||| (2 <<< 11)
    elif displayVer >= 10 then
        if is24 then (24 <<< 16)
        else (19 <<< 16) ||| (1 <<< 11) ||| (4 <<< 26)
    elif isCnpPch then
        if is24 then (24 <<< 16)
        else (19 <<< 16) ||| (4 <<< 26)
    else 24

let rawclkFreqVal displayVer dg1 is24 =
    rawclkFreqValPch displayVer false dg1 is24

// Whether SFUSE_STRAP (0xC2014) bit 8 (RAW_FREQUENCY) selects 24 MHz rawclk.
// SPT/KBP/CMP-V are fixed 24 MHz; DG1/DG2 are fixed 38.4 MHz.
// Returns false on unreadable MMIO (-1).
let rawclkIs24FromStrap displayVer isCnpPch dg1 sfuseStrap =
    if dg1 || (displayVer < 10 && not isCnpPch) then true
    elif sfuseStrap = -1 then false
    else ((sfuseStrap >>> 8) &&& 1) = 1

// PCH raw clock frequency in Hz matching rawclkFreqValPch:
//   DG1/DG2:       38.4 MHz (38_400_000 Hz)
//   SPT/KBP/CMP-V: 24.0 MHz (24_000_000 Hz) fixed
//   CNP/CMP, ICP+: 24.0 MHz if SFUSE_STRAP RAW_FREQUENCY (bit 8), else 19.2 MHz
let rawclkHzPch displayVer isCnpPch dg1 is24 =
    if dg1 then 38400000
    elif displayVer >= 10 || isCnpPch then
        if is24 then 24000000 else 19200000
    else 24000000

// Backlight PWM period from detected PCH rawclk (Hz) and VBT target PWM
// frequency (Hz), matching Linux cnp_hz_to_pwm DIV_ROUND_CLOSEST semantics.
// Guards against hz <= 0 (defaults to 200 Hz) and rawclkHz <= 0 (19.2 MHz),
// and clamps the resulting period to at least 1.
let backlightPwmPeriod rawclkHz hz =
    let targetHz = if hz > 0 then hz else 200
    let clk = if rawclkHz > 0 then rawclkHz else 19200000
    let period = (int64 clk + int64 (targetHz / 2)) / int64 targetHz
    if period > 0L then int period else 1

// Backlight PWM register layout (Linux v7.0 intel_backlight.c):
//   blcLayoutSptPch (1): SPT/KBP/CMP-V PCH — SBLC_PWM_PCH_CTL1 (0xC8250) +
//                        packed SBLC_PWM_PCH_CTL2 (0xC8254, period[31:16] | duty[15:0]),
//                        single controller 0, no 0xC8258 duty register.
//   blcLayoutBxt    (2): CNP+/CMP, BXT/GLK, and DisplayVer >= 10 —
//                        BXT_BLC_PWM_CTL/FREQ/DUTY at 0xC8250/54/58 + c*0x100.
let blcLayoutSptPch = 1
let blcLayoutBxt = 2

let isGen9LpDid did =
    match did with
    | 0x0A84 | 0x1A84 | 0x1A85 | 0x5A84 | 0x5A85 | 0x3184 | 0x3185 -> true
    | _ -> false

let backlightLayout displayVer isCnpPch =
    if displayVer >= 10 || isCnpPch then blcLayoutBxt
    else blcLayoutSptPch

let backlightLayoutOf did displayVer isCnpPch =
    if displayVer >= 10 || isCnpPch || isGen9LpDid did then blcLayoutBxt
    else blcLayoutSptPch

// SOUTH_CHICKEN1 (0xC2000) bit 0 (SPT_PWM_GRANULARITY): 1 -> 16, 0 -> 128.
let sptBacklightIncrement southChicken1 =
    if (southChicken1 &&& 1) <> 0 then 16 else 128

// Packed SBLC_PWM_PCH_CTL2 period = DIV_ROUND_CLOSEST(rawclk_hz, hz * inc),
// clamped to the 16-bit hardware field [1, 0xFFFF].
let sptBacklightPwmPeriod rawclkHz hz inc =
    let targetHz = if hz > 0 then hz else 200
    let clk = if rawclkHz > 0 then rawclkHz else 24000000
    let step = if inc > 0 then inc else 128
    let denom = int64 targetHz * int64 step
    let period = (int64 clk + denom / 2L) / denom
    if period < 1L then 1
    elif period > 0xFFFFL then 0xFFFF
    else int period

let sptBacklightCtl2Freq ctl2 = (ctl2 >>> 16) &&& 0xFFFF
let sptBacklightCtl2Duty ctl2 = ctl2 &&& 0xFFFF

let sptBacklightCtl2Val period duty =
    let p = if period < 1 then 1 elif period > 0xFFFF then 0xFFFF else period
    let d = if duty < 0 then 0 elif duty > p then p else duty
    (p <<< 16) ||| d

// Valid backlight controller count (Linux v7.0 intel_backlight.c):
//   SPT/KBP/CMP-V (blcLayoutSptPch): 1 controller (0 only)
//   CNP/CMP (DisplayVer 9, isCnpPch) and CNL (DisplayVer 10): 1 controller (0 only)
//   BXT/GLK (isGen9LpDid) and DisplayVer >= 11 (ICP+): 2 controllers (0 or 1)
// Invalid VBT controller indices fall back to 0 (matching cnp_setup_backlight).
let backlightControllerCount did displayVer isCnpPch =
    if displayVer >= 11 || isGen9LpDid did then 2
    else 1

let normalizeBacklightController did displayVer isCnpPch rawCtl =
    let n = backlightControllerCount did displayVer isCnpPch
    if rawCtl >= 0 && rawCtl < n then rawCtl else 0

// Resolve active-low PWM polarity: use VBT active_low_pwm when Block 43 is
// present (vbtBlcType >= 0); otherwise preserve the current hardware
// polarity bit (bit 29) when readable.
let resolveBacklightActiveLow vbtBlcType vbtActiveLow curCtl =
    if vbtBlcType >= 0 then vbtActiveLow = 1
    elif curCtl <> -1 then (curCtl &&& (1 <<< 29)) <> 0
    else false

let backlightCtlVal activeLow enable =
    (if activeLow then 1 <<< 29 else 0) ||| (if enable then 1 <<< 31 else 0)

// VBT Block 43 (LFP backlight data) bounds & field decode helpers
// (Linux v7.0 intel_vbt_defs.h / intel_bios.c parse_lfp_backlight).
let vbtValidPanelType panelType = panelType >= 0 && panelType < 16

let vbtBlcEntryOffset blockSize entrySize panelType =
    if vbtValidPanelType panelType && entrySize >= 3 && blockSize >= 0 &&
       int64 blockSize >= 1L + 16L * int64 entrySize then
        let off = 1L + int64 panelType * int64 entrySize
        if off + 3L <= int64 blockSize then int off else -1
    else -1

let vbtBlcControlOffset bdbVersion blockSize entrySize panelType =
    if bdbVersion >= 191 && vbtValidPanelType panelType && entrySize >= 3 && blockSize >= 0 then
        let off = 1L + 16L * int64 entrySize + 16L + int64 panelType
        if off < int64 blockSize then int off else -1
    else -1

let vbtDecodeBlcEntry byte0 pwmFreqHz =
    struct (byte0 &&& 3, (byte0 >>> 2) &&& 1, pwmFreqHz &&& 0xFFFF)

let vbtDecodeBlcControl byteCtl =
    struct (byteCtl &&& 0xF, (byteCtl >>> 4) &&& 0xF)

let vbtDecodeBlcController byteCtl = (byteCtl >>> 4) &&& 0xF

// BDB >= 191 backlight_control[panel_type].type (Linux v7.0 intel_bios.h
// enum intel_backlight_type; assigned directly from method->type in
// intel_bios.c parse_lfp_backlight).
let vbtBlcMethodUnknown = -1
let vbtBlcMethodPmic = 0
let vbtBlcMethodLpss = 1
let vbtBlcMethodDisplayDdi = 2
let vbtBlcMethodDsiDcs = 3
let vbtBlcMethodPanelDriver = 4
let vbtBlcMethodVesaEdpAux = 5

// Whether VBT Block 43 selects native PCH/DDI PWM backlight control.
// Absent Block 43 (blcType < 0) keeps legacy PWM fallback; BDB < 191
// (blcMethod < 0 with blcType = 2) defaults to DISPLAY_DDI (2). Any
// non-PWM entry type or non-DISPLAY_DDI method->type (including DSI DCS 3
// and VESA eDP AUX 5) returns false so DPCD/AUX/external panels are never
// mis-driven by PCH PWM.
let vbtBlcUsesPchPwm blcType blcMethod =
    if blcType < 0 then true
    elif blcType <> 2 then false
    elif blcMethod < 0 then true
    else blcMethod = vbtBlcMethodDisplayDdi

let vbtBlcIsAux blcType blcMethod =
    blcType = 2 && blcMethod = vbtBlcMethodVesaEdpAux

// eDP DPCD backlight registers & bitfields (VESA eDP 1.4 / Linux v7.0
// include/drm/display/drm_dp.h and intel_dp_aux_backlight.c).
let edpDpcdGeneralCap1 = 0x701
let edpDpcdBacklightAdjCap = 0x702
let edpDpcdGeneralCap2 = 0x703
let edpDpcdGeneralCap3 = 0x704
let edpDpcdDisplayControl = 0x720
let edpDpcdBacklightModeSet = 0x721
let edpDpcdBacklightBrightnessMsb = 0x722
let edpDpcdBacklightBrightnessLsb = 0x723
let edpDpcdPwmgenBitCount = 0x724
let edpDpcdPwmgenBitCountCapMin = 0x725
let edpDpcdPwmgenBitCountCapMax = 0x726
let edpDpcdBacklightFreqSet = 0x728
let edpDpcdBacklightFreqCapMinMsb = 0x72A
let edpDpcdBacklightFreqCapMinMid = 0x72B
let edpDpcdBacklightFreqCapMinLsb = 0x72C
let edpDpcdBacklightFreqCapMaxMsb = 0x72D
let edpDpcdBacklightFreqCapMaxMid = 0x72E
let edpDpcdBacklightFreqCapMaxLsb = 0x72F
let edpBacklightFreqBaseKhz = 27000
let edpPwmgenBitCountMask = 0x1F

// 0x701: DP_EDP_GENERAL_CAP_1
let edpTconBlcAdjCap = 1 <<< 0
let edpBlcPinEnableCap = 1 <<< 1
let edpBlcAuxEnableCap = 1 <<< 2

// 0x702: DP_EDP_BACKLIGHT_ADJUSTMENT_CAP
let edpBlcPwmPinCap = 1 <<< 0
let edpBlcAuxSetCap = 1 <<< 1
let edpBlcByteCountBit = 1 <<< 2
let edpBlcAuxPwmProductCap = 1 <<< 3
let edpBlcFreqPwmPinPassthruCap = 1 <<< 4
let edpBlcFreqAuxSetCap = 1 <<< 5
let edpBlcDynamicCap = 1 <<< 6
let edpBlcVblankUpdateCap = 1 <<< 7

// 0x720: DP_EDP_DISPLAY_CONTROL_REGISTER
let edpBlcEnable = 1 <<< 0
let edpBlcVblankUpdateEn = 1 <<< 7

// 0x721: DP_EDP_BACKLIGHT_MODE_SET_REGISTER
let edpBlcModeMask = 0x3
let edpBlcModePwm = 0x0
let edpBlcModePreset = 0x1
let edpBlcModeDpcd = 0x2
let edpBlcModeProduct = 0x3
let edpBlcFreqPwmPinPassthruEn = 1 <<< 2
let edpBlcFreqAuxSetEn = 1 <<< 3
let edpBlcDynamicEn = 1 <<< 4

// Decode DPCD 0x701..0x704 capability bytes.
// Returns struct (auxSupported, auxEnable, lsbUsed, maxLevel).
// Any negative byte (AUX/MMIO read error) yields (false, false, false, 0).
let edpAuxBlcDecodeCaps cap701 cap702 cap703 cap704 =
    if cap701 < 0 || cap702 < 0 || cap703 < 0 || cap704 < 0 then
        struct (false, false, false, 0)
    else
        let c1 = cap701 &&& 0xFF
        let c2 = cap702 &&& 0xFF
        let auxSet = (c1 &&& edpTconBlcAdjCap) <> 0 && (c2 &&& edpBlcAuxSetCap) <> 0
        let auxEn = (c1 &&& edpBlcAuxEnableCap) <> 0
        let lsb = (c2 &&& edpBlcByteCountBit) <> 0
        let maxLvl = if not auxSet then 0 elif lsb then 0xFFFF else 0xFF
        struct (auxSet, auxEn, lsb, maxLvl)

// Decode extended DPCD 0x701..0x702 capability flags:
//  - freqAuxCap:   0x702[5] DP_EDP_BACKLIGHT_FREQ_AUX_SET_CAP (requires TCON+AUX set)
//  - dynamicCap:   0x702[6] DP_EDP_DYNAMIC_BACKLIGHT_CAP
//  - vblankCap:    0x702[7] DP_VBLANK_BACKLIGHT_UPDATE_CAP
//  - hybridPwmAux: TCON adj + PWM-pin brightness (0x702[0]) + AUX enable (0x701[2])
//  - pwmPinCap:    0x702[0] DP_EDP_BACKLIGHT_BRIGHTNESS_PWM_PIN_CAP
//  - auxEnableCap: 0x701[2] DP_EDP_BACKLIGHT_AUX_ENABLE_CAP
// Any negative byte yields all false.
let edpAuxBlcDecodeFlags cap701 cap702 =
    if cap701 < 0 || cap702 < 0 then
        struct (false, false, false, false, false, false)
    else
        let c1 = cap701 &&& 0xFF
        let c2 = cap702 &&& 0xFF
        let tconAdj = (c1 &&& edpTconBlcAdjCap) <> 0
        let pwmPinCap = (c2 &&& edpBlcPwmPinCap) <> 0
        let auxEnableCap = (c1 &&& edpBlcAuxEnableCap) <> 0
        let auxSetCap = tconAdj && (c2 &&& edpBlcAuxSetCap) <> 0
        let freqAuxCap = auxSetCap && (c2 &&& edpBlcFreqAuxSetCap) <> 0
        let dynamicCap = (c2 &&& edpBlcDynamicCap) <> 0
        let vblankCap = (c2 &&& edpBlcVblankUpdateCap) <> 0
        let hybridPwmAux = tconAdj && pwmPinCap && auxEnableCap
        struct (freqAuxCap, dynamicCap, vblankCap, hybridPwmAux, pwmPinCap, auxEnableCap)

// Convenience check for hybrid PWM-pin brightness + AUX enable panels.
let edpAuxBlcIsHybrid cap701 cap702 =
    let struct (_, _, _, hybridPwmAux, _, _) = edpAuxBlcDecodeFlags cap701 cap702
    hybridPwmAux

// Encode 0x721 (DP_EDP_BACKLIGHT_MODE_SET_REGISTER): select DPCD (2) or PWM (0)
// control mode while preserving other bits. Returns -1 on unreadable curMode.
let edpAuxBlcModeVal curMode useDpcd =
    if curMode < 0 then -1
    else
        let m = if useDpcd then edpBlcModeDpcd else edpBlcModePwm
        ((curMode &&& 0xFF) &&& ~~~edpBlcModeMask) ||| m

// Encode 0x721 toggling DP_EDP_BACKLIGHT_FREQ_AUX_SET_ENABLE (bit 3).
// Returns -1 on unreadable curMode.
let edpAuxBlcFreqEnVal curMode enable =
    if curMode < 0 then -1
    else
        let v = curMode &&& 0xFF
        if enable then v ||| edpBlcFreqAuxSetEn else v &&& ~~~edpBlcFreqAuxSetEn

// Encode 0x721 toggling DP_EDP_DYNAMIC_BACKLIGHT_ENABLE (bit 4), gated on
// DP_EDP_DYNAMIC_BACKLIGHT_CAP (0x702[6]) when enabling. Disabling always
// clears bit 4 safely so sticky BIOS state can be turned off. Returns -1 on
// unreadable curMode or when enabling without capability.
let edpAuxBlcDynamicVal curMode dynamicCap enable =
    if curMode < 0 then -1
    elif enable && not dynamicCap then -1
    else
        let v = curMode &&& 0xFF
        if enable then v ||| edpBlcDynamicEn else v &&& ~~~edpBlcDynamicEn

// Encode 0x721 with mode, FREQ_AUX_SET_ENABLE (bit 3), and DYNAMIC_ENABLE (bit 4).
// Returns -1 on unreadable curMode.
let edpAuxBlcModeValEx curMode useDpcd freqAuxEn dynamicEn =
    if curMode < 0 then -1
    else
        let m = if useDpcd then edpBlcModeDpcd else edpBlcModePwm
        let mutable v = ((curMode &&& 0xFF) &&& ~~~edpBlcModeMask) ||| m
        if freqAuxEn then v <- v ||| edpBlcFreqAuxSetEn else v <- v &&& ~~~edpBlcFreqAuxSetEn
        if dynamicEn then v <- v ||| edpBlcDynamicEn else v <- v &&& ~~~edpBlcDynamicEn
        v

// Encode 0x720 (DP_EDP_DISPLAY_CONTROL_REGISTER): toggle DP_EDP_BACKLIGHT_ENABLE
// (bit 0) while preserving other bits. Returns -1 on unreadable curCtl.
let edpAuxBlcDisplayCtlVal curCtl enable =
    if curCtl < 0 then -1
    else
        let v = curCtl &&& 0xFF
        if enable then v ||| edpBlcEnable else v &&& ~~~edpBlcEnable

// Encode 0x720 toggling DP_EDP_BACKLIGHT_ENABLE (bit 0) and
// DP_VBLANK_BACKLIGHT_UPDATE_ENABLE (bit 7). Returns -1 on unreadable curCtl.
let edpAuxBlcDisplayCtlValEx curCtl enable vblankSync =
    if curCtl < 0 then -1
    else
        let mutable v = curCtl &&& 0xFF
        if enable then v <- v ||| edpBlcEnable else v <- v &&& ~~~edpBlcEnable
        if vblankSync then v <- v ||| edpBlcVblankUpdateEn else v <- v &&& ~~~edpBlcVblankUpdateEn
        v

// Decode 24-bit big-endian DPCD frequency capability (0x72A..0x72C or 0x72D..0x72F).
// Returns -1 if any byte is negative (AUX read error).
let edpAuxBlcDecodeFreqCap msb mid lsb =
    if msb < 0 || mid < 0 || lsb < 0 then -1
    else ((msb &&& 0xFF) <<< 16) ||| ((mid &&& 0xFF) <<< 8) ||| (lsb &&& 0xFF)

// Decode DPCD 0x725 (MIN) and 0x726 (MAX) PWM generator bit-count capabilities.
// Returns struct (ok, pnMin, pnMax). Rejects negative bytes, inverted or >16 bounds.
let edpAuxBlcDecodePwmgenRange capMin capMax =
    if capMin < 0 || capMax < 0 then struct (false, 0, 0)
    else
        let pnMin = capMin &&& edpPwmgenBitCountMask
        let pnMax = capMax &&& edpPwmgenBitCountMask
        if pnMin > pnMax || pnMax > 16 then struct (false, 0, 0)
        else struct (true, pnMin, pnMax)

// Verify DP_EDP_PWMGEN_BIT_COUNT (0x724) readback matches the requested bit
// count (bits [4:0]). Rejects negative readback or out-of-range expectedPn.
let edpAuxBlcPwmgenMatches readback expectedPn =
    if readback < 0 || expectedPn < 0 || expectedPn > 16 then false
    else (readback &&& edpPwmgenBitCountMask) = (expectedPn &&& edpPwmgenBitCountMask)

// Program DP_EDP_PWMGEN_BIT_COUNT (0x724), DP_EDP_BACKLIGHT_FREQ_SET (0x728),
// and DP_EDP_BACKLIGHT_FREQ_AUX_SET_ENABLE (0x721[3]) with pre-read, readback
// verification, and rollback on failure.
// read1(port, addr) -> byte (0..255) or <0 on error.
// write1(port, addr, value) -> true on ACK.
// Returns 0 on success, or error code:
//   1 = pre-read failed (no writes)
//   2 = 0x724 write failed (no rollback writes)
//   3 = 0x724 readback mismatch/error (0x724 rolled back)
//   4 = 0x728 write failed (0x724 rolled back)
//   5 = 0x721 read/write failed (0x728 and 0x724 rolled back)
//   6 = invalid pn or freqSet (no reads/writes)
let edpAuxBlcProgramFreq port pn freqSet read1 write1 =
    if pn < 0 || pn > 16 then 6
    elif freqSet < 1 || freqSet > 255 then 6
    else
        let encF = freqSet &&& 0xFF
        let prevPn = read1 port edpDpcdPwmgenBitCount
        let prevFreq = read1 port edpDpcdBacklightFreqSet
        if prevPn < 0 || prevFreq < 0 then 1
        else
            let oldPn = prevPn &&& edpPwmgenBitCountMask
            let oldF = prevFreq &&& 0xFF
            let targetPn = pn &&& edpPwmgenBitCountMask
            if not (write1 port edpDpcdPwmgenBitCount targetPn) then 2
            else
                let rbPn = read1 port edpDpcdPwmgenBitCount
                if not (edpAuxBlcPwmgenMatches rbPn pn) then
                    let _ = write1 port edpDpcdPwmgenBitCount oldPn
                    3
                elif not (write1 port edpDpcdBacklightFreqSet encF) then
                    let _ = write1 port edpDpcdPwmgenBitCount oldPn
                    4
                else
                    let curMode = read1 port edpDpcdBacklightModeSet
                    let nextMode = edpAuxBlcFreqEnVal curMode true
                    if nextMode < 0 ||
                       (nextMode <> (curMode &&& 0xFF) &&
                        not (write1 port edpDpcdBacklightModeSet nextMode)) then
                        let _ = write1 port edpDpcdBacklightFreqSet oldF
                        let _ = write1 port edpDpcdPwmgenBitCount oldPn
                        5
                    else 0

// Validate and mask DP_EDP_BACKLIGHT_FREQ_SET (0x728) pre-divider (1..255).
// Returns -1 for out-of-range values.
let edpAuxBlcEncodeFreqSet freqSet =
    if freqSet < 1 || freqSet > 255 then -1
    else freqSet &&& 0xFF

// Decode DP_EDP_BACKLIGHT_FREQ_SET (0x728). Returns -1 on negative read error;
// 0 indicates no AUX pre-divider is programmed.
let edpAuxBlcDecodeFreqSet raw =
    if raw < 0 then -1
    else raw &&& 0xFF

// Whether firmware already programmed a valid AUX PWM frequency setting:
// DP_EDP_BACKLIGHT_FREQ_AUX_SET_ENABLE (0x721[3]) is set and
// DP_EDP_BACKLIGHT_FREQ_SET (0x728) holds a valid pre-divider (1..255).
// Returns false on unreadable (-1) bytes or when either bit/divider is unset.
let edpAuxBlcHasValidBiosFreq curMode rawFreqSet =
    if curMode < 0 || rawFreqSet < 0 then false
    else ((curMode &&& edpBlcFreqAuxSetEn) <> 0) && edpAuxBlcDecodeFreqSet rawFreqSet >= 1

// Outcome of inspecting BIOS-programmed 0x721[3] and 0x728:
//   0 = clear 0x721[3] (bit unset, unreadable 0x721, or stale 0x728 = 0)
//   1 = keep 0x721[3] (0x728 unreadable; avoid clobbering firmware state)
//   2 = keep 0x721[3] and record decoded 0x728 (and optional 0x724)
let edpAuxBlcBiosFreqAction curMode rawFreqSet =
    if curMode < 0 || (curMode &&& edpBlcFreqAuxSetEn) = 0 then 0
    elif rawFreqSet < 0 then 1
    elif edpAuxBlcHasValidBiosFreq curMode rawFreqSet then 2
    else 0

// Compute PWM frequency (Hz) from VESA eDP 1.4 27 MHz / (F * 2^Pn).
// Returns 0 on invalid pre-divider or bit count.
let edpAuxBlcFreqHzFromPreDivider f pn =
    if f < 1 || f > 255 || pn < 0 || pn > 16 then 0
    else
        let denom = int64 f * (1L <<< pn)
        int ((int64 edpBacklightFreqBaseKhz * 1000L + denom / 2L) / denom)

// Compute optimal (pn, freqSet) for DP_EDP_PWMGEN_BIT_COUNT (0x724) and
// DP_EDP_BACKLIGHT_FREQ_SET (0x728) matching Linux drm_edp_backlight_init /
// intel_dp_aux_backlight.c: 27 MHz / (F * 2^Pn) within +/-25% tolerance and
// optional capMinFxp/capMaxFxp bounds (0 = unbounded). Picks largest pn in
// [pnMin..pnMax] for highest brightness granularity.
let edpAuxBlcCalcFreqPreDivider targetHz pnMin pnMax capMinFxp capMaxFxp =
    if targetHz <= 0 || pnMin < 0 || pnMax < pnMin || pnMax > 16 || capMinFxp < 0 || capMaxFxp < 0 then
        struct (false, 0, 0)
    else
        let baseHz = int64 edpBacklightFreqBaseKhz * 1000L
        let t = int64 targetHz
        let fxp = (baseHz + t / 2L) / t
        let mutable fxpMin = (fxp * 3L + 2L) / 4L
        let mutable fxpMax = (fxp * 5L + 2L) / 4L
        if capMinFxp > 0 && int64 capMinFxp > fxpMin then fxpMin <- int64 capMinFxp
        if capMaxFxp > 0 && int64 capMaxFxp < fxpMax then fxpMax <- int64 capMaxFxp
        if fxp <= 0L || fxpMin > fxpMax then
            struct (false, 0, 0)
        else
            let mutable found = false
            let mutable bestPn = 0
            let mutable bestF = 0
            let mutable pn = pnMax
            while not found && pn >= pnMin do
                let p = 1L <<< pn
                let rawF = (fxp + p / 2L) / p
                let f = if rawF < 1L then 1L elif rawF > 255L then 255L else rawF
                let curFxp = f * p
                if curFxp >= fxpMin && curFxp <= fxpMax then
                    found <- true
                    bestPn <- pn
                    bestF <- int f
                pn <- pn - 1
            if found then struct (true, bestPn, bestF)
            else struct (false, 0, 0)

// Encode brightness level to DPCD 0x722 (MSB) / 0x723 (LSB).
// Returns struct (msb, lsb, nBytes); nBytes = 2 for 16-bit, 1 for 8-bit.
let edpAuxBlcEncodeBrightness level lsbUsed =
    let maxLvl = if lsbUsed then 0xFFFF else 0xFF
    let lv = if level < 0 then 0 elif level > maxLvl then maxLvl else level
    if lsbUsed then struct ((lv >>> 8) &&& 0xFF, lv &&& 0xFF, 2)
    else struct (lv &&& 0xFF, 0, 1)

// Decode DPCD 0x722 (MSB) / 0x723 (LSB) brightness bytes. Returns -1 on error.
let edpAuxBlcDecodeBrightness msb lsb lsbUsed =
    if msb < 0 || (lsbUsed && lsb < 0) then -1
    elif lsbUsed then ((msb &&& 0xFF) <<< 8) ||| (lsb &&& 0xFF)
    else msb &&& 0xFF

// Convert percentage 0..100 to 8-bit (0..0xFF) or 16-bit (0..0xFFFF) brightness.
let edpAuxBlcLevelFromPct pct lsbUsed =
    let p = if pct < 0 then 0 elif pct > 100 then 100 else pct
    let maxLvl = if lsbUsed then 0xFFFF else 0xFF
    (maxLvl * p + 50) / 100

// Convert 8-bit or 16-bit brightness to percentage 0..100 (-1 on negative level).
let edpAuxBlcPctFromLevel level lsbUsed =
    if level < 0 then -1
    else
        let maxLvl = if lsbUsed then 0xFFFF else 0xFF
        let lv = if level > maxLvl then maxLvl else level
        (lv * 100 + maxLvl / 2) / maxLvl

// DP 1.4 AUX reply command bytes (Linux include/drm/display/drm_dp.h).
let dpAuxNativeReplyAck = 0x00
let dpAuxNativeReplyNack = 0x10
let dpAuxNativeReplyDefer = 0x20
let dpAuxI2cReplyAck = 0x00
let dpAuxI2cReplyNack = 0x40
let dpAuxI2cReplyDefer = 0x80

// Classification results for dpAuxClassifyReply.
let dpAuxReplyAck = 0
let dpAuxReplyDefer = 1
let dpAuxReplyNackOrErr = 2
let dpAuxReplyShortAck = 3

// Classify a DP 1.4 AUX reply header byte and received length against minRx.
// Reply byte is inspected before minRx so a 1-byte NACK (native 0x10 / I2C 0x40)
// fails immediately and a 1-byte DEFER (native 0x20 / I2C 0x80) retries properly.
let dpAuxClassifyReply code rxLen minRx =
    if code = dpAuxNativeReplyDefer || code = dpAuxI2cReplyDefer then dpAuxReplyDefer
    elif code <> dpAuxNativeReplyAck then dpAuxReplyNackOrErr
    elif rxLen < minRx then dpAuxReplyShortAck
    else dpAuxReplyAck

// SKL+ AUX_CH_CTL status bits (Linux i915 intel_dp_aux_regs.h).
let dpAuxCtlSendBusy = 1 <<< 31
let dpAuxCtlDone = 1 <<< 30
let dpAuxCtlTimeout = 1 <<< 28
let dpAuxCtlRxError = 1 <<< 25

// Decode SKL+ AUX_CH_CTL status register into received byte count (1..20),
// or -1 if unreadable/still busy, timed out, receive error, not done, or
// MESSAGE_SIZE out of range.
let dpAuxDecodeCtlStatus st =
    if st = -1 || (st &&& dpAuxCtlSendBusy) <> 0 then -1
    elif (st &&& (dpAuxCtlDone ||| dpAuxCtlTimeout ||| dpAuxCtlRxError)) <> dpAuxCtlDone then -1
    else
        let rxLen = (st >>> 20) &&& 0x1F
        if rxLen < 1 || rxLen > 20 then -1 else rxLen

// Pure callback-based native DP AUX transaction helper (SKL+ AUX_CH_CTL layout,
// matching intel_dpaux.fs and Linux drm_dp_dpcd_access). Used by gpu_intel.fs
// (compiled before intel_dpaux.fs) and mock-MMIO tests with zero heap globals.
let private edpAuxXfer port tx0 tx1 nTx minRx read write delay =
    let ctl = 0x64010 + port * 0x100
    let data0 = 0x64014 + port * 0x100
    let ctlVal =
        dpAuxCtlSendBusy ||| dpAuxCtlDone ||| dpAuxCtlTimeout ||| (3 <<< 26) ||| dpAuxCtlRxError
        ||| (nTx <<< 20) ||| ((18 - 1) <<< 5) ||| (32 - 1)
    let mutable doneFlag = false
    let mutable ok = false
    let mutable r0 = 0
    let mutable r1 = 0
    let mutable tries = 0
    while not doneFlag && tries < 32 do
        let cur = read ctl
        if cur = -1 || (cur &&& dpAuxCtlSendBusy) <> 0 then
            delay 400
            if tries >= 4 then doneFlag <- true
        else
            write data0 tx0
            write (data0 + 4) tx1
            write (data0 + 8) 0
            write (data0 + 12) 0
            write (data0 + 16) 0
            write ctl ctlVal
            let mutable polls = 0
            let mutable st = read ctl
            while st <> -1 && (st &&& dpAuxCtlSendBusy) <> 0 && polls < 1000 do
                delay 10
                st <- read ctl
                polls <- polls + 1
            if st = -1 || (st &&& dpAuxCtlSendBusy) <> 0 then
                delay 400
                if tries >= 4 then doneFlag <- true
            else
                write ctl st
                let rxLen = dpAuxDecodeCtlStatus st
                if rxLen < 0 then
                    delay 400
                    if tries >= 4 then doneFlag <- true
                else
                    // Inspect DP 1.4 AUX reply byte before enforcing minRx via
                    // shared dpAuxClassifyReply (matching intel_dpaux.fs).
                    let d0 = read data0
                    let code = (d0 >>> 24) &&& 0xFF
                    let cls = dpAuxClassifyReply code rxLen minRx
                    if cls = dpAuxReplyDefer then
                        delay 500
                    elif cls = dpAuxReplyNackOrErr then
                        doneFlag <- true
                    elif cls = dpAuxReplyShortAck then
                        delay 400
                        if tries >= 4 then doneFlag <- true
                    else
                        r0 <- d0
                        if minRx > 4 then r1 <- read (data0 + 4)
                        ok <- true
                        doneFlag <- true
        tries <- tries + 1
    struct (ok, r0, r1)

// Native DPCD read of 1..4 bytes over AUX.
// Returns struct (ok, b0, b1, b2, b3). On error returns (false, -1, -1, -1, -1).
let edpAuxDpcdRead4 port addr len read write delay =
    if port < 0 || port > 8 || addr < 0 || addr > 0xFFFFF || len < 1 || len > 4 then
        struct (false, -1, -1, -1, -1)
    else
        let h0 = (9 <<< 4) ||| ((addr >>> 16) &&& 0xF)
        let h1 = (addr >>> 8) &&& 0xFF
        let h2 = addr &&& 0xFF
        let h3 = (len - 1) &&& 0xFF
        let tx0 = (h0 <<< 24) ||| (h1 <<< 16) ||| (h2 <<< 8) ||| h3
        let struct (ok, d0, d1) = edpAuxXfer port tx0 0 4 (len + 1) read write delay
        if not ok then
            struct (false, -1, -1, -1, -1)
        else
            let b0 = (d0 >>> 16) &&& 0xFF
            let b1 = if len >= 2 then (d0 >>> 8) &&& 0xFF else 0
            let b2 = if len >= 3 then d0 &&& 0xFF else 0
            let b3 = if len >= 4 then (d1 >>> 24) &&& 0xFF else 0
            struct (true, b0, b1, b2, b3)

// Native DPCD write of 1..2 bytes over AUX. Returns true on ACK.
let edpAuxDpcdWrite2 port addr b0 b1 len read write delay =
    if port < 0 || port > 8 || addr < 0 || addr > 0xFFFFF || len < 1 || len > 2 then false
    else
        let h0 = (8 <<< 4) ||| ((addr >>> 16) &&& 0xF)
        let h1 = (addr >>> 8) &&& 0xFF
        let h2 = addr &&& 0xFF
        let h3 = (len - 1) &&& 0xFF
        let tx0 = (h0 <<< 24) ||| (h1 <<< 16) ||| (h2 <<< 8) ||| h3
        let tx1 = ((b0 &&& 0xFF) <<< 24) ||| (if len = 2 then (b1 &&& 0xFF) <<< 16 else 0)
        let struct (ok, _, _) = edpAuxXfer port tx0 tx1 (4 + len) 1 read write delay
        ok

// MBUS_ABOX*, BW_BUDDY*, and GEN11_CHICKEN_DCPR_2 exist only on ICL+ (DisplayVer >= 11).
let hasMbusInit displayVer = displayVer >= 11

// PIPE_CHICKEN (0x70038 + p * 0x1000) is a per-pipe register (not TRANSCODER_EDP).
// On Gen9, firmware/silicon defaults must not be overwritten with 0; write only on Gen10+.
let shouldWritePipeChicken displayVer = displayVer >= 10

// Source max TMDS clock (intel_hdmi_source_max_tmds_clock):
// Gen9 (DisplayVer < 10): capped at 300 MHz (no HDMI 2.0 scrambling).
// DisplayVer >= 10 (combo PHY): capped at 594 MHz.
let hdmiMaxTmds displayVer sinkMax kind =
    let sink = if sinkMax > 0 then sinkMax elif kind = 2 then 340000 else 165000
    let cap = if displayVer < 10 then 300000 else 594000
    if sink < cap then sink else cap

// HDMI 2.0 scrambling + high TMDS char rate bits (bit 4 | bit 0) are Gen10+ only.
let hdmiScrambleBits displayVer isHdmi scramble =
    if displayVer >= 10 && isHdmi && scramble then (1 <<< 4) ||| 1 else 0

// DDI_BUF_CTL value with DDI_A_4_LANES (bit 4) preserved on pre-ICL port A (0x64000).
let ddiBufCtrlVal displayVer port isDp lanes curVal emp tcb =
    let nLanes = if lanes < 1 then 1 elif lanes > 4 then 4 else lanes
    let baseVal = if isDp then (1 <<< 31) ||| ((nLanes - 1) <<< 1) else (1 <<< 31)
    let a4 = if displayVer < 11 && port = 0 && curVal <> -1 then curVal &&& (1 <<< 4) else 0
    baseVal ||| a4 ||| emp ||| tcb

// Pre-ICL DDI_A_4_LANES (bit 4 of DDI_BUF_CTL_A, 0x64000):
// 1 -> port A exposes 4 lanes (and mirrors iboost to PORT_E);
// 0 / unreadable -> port A is capped to 2 lanes (lanes 2..3 belong to DDI E).
let sklDdiAPortMaxLanes displayVer port ddiBufCtlA =
    if displayVer < 11 && port = 0 then
        if ddiBufCtlA <> -1 && (ddiBufCtlA &&& (1 <<< 4)) <> 0 then 4 else 2
    else 4

// Power well index in HSW_PWR_WELL_CTL2 for POWER_DOMAIN_AUDIO_PLAYBACK:
//   pwTgl (1, DisplayVer 12): PW_3 (idx 2)
//   pwXelpd (2, DisplayVer 13) / pwSkl (3, DisplayVer 9): PW_2 (idx 1)
let audioPowerWellIdx powerWells =
    if powerWells = 1 then 2 else 1

// Whether mdAudioOn on `pipe` must explicitly power the audio power well
// before touching AUD_* registers. On pwSkl (3, Gen9), pipe A (0) lives in
// PW_1 while AUD_* registers live in PW_2 (idx 1) with pipes B/C.
let audioNeedsPowerWell powerWells pipe =
    powerWells = 3 && pipe = 0

// Whether the platform's audio power well state bit is set in HSW_PWR_WELL_CTL2.
// Returns false on unreadable MMIO (-1).
let audioWellIsOn pwrCtl2 powerWells =
    if pwrCtl2 = -1 then false
    else ((pwrCtl2 >>> (2 * audioPowerWellIdx powerWells)) &&& 1) <> 0

// Whether AUD_* register accesses (mdAudioOff / adSyncRate) are safe given
// HSW_PWR_WELL_CTL2: rejects unreadable MMIO (-1) on all platforms and
// requires PW_2 to be powered on pwSkl (3, Gen9).
let audioWellReady pwrCtl2 powerWells =
    if pwrCtl2 = -1 then false
    elif powerWells = 3 then audioWellIsOn pwrCtl2 powerWells
    else true

// Reference-counted HDA display audio power step:
//   delta > 0: adGetPower (+1), delta < 0: adPutPower (-1, clamped >= 0),
//   delta = 0: endpoint disconnect reset (0).
let audioPowerRefNext curRefs delta =
    if delta = 0 then 0
    elif delta > 0 then (if curRefs > 0 then curRefs + 1 else 1)
    elif curRefs > 0 then curRefs - 1
    else 0

// Whether PW_2 on pwSkl (3, Gen9) should be released by DisplayAudio.
// Release only when DisplayAudio turned PW_2 on (wellOwned), no HDA
// component ref remains (powerRefs <= 0), no active audio slot remains
// (activeSlots <= 0), and neither pipe B nor pipe C is active.
let audioShouldReleaseWell powerWells wellOwned powerRefs activeSlots pipesBCActive =
    powerWells = 3 && wellOwned && powerRefs <= 0 && activeSlots <= 0 && not pipesBCActive

// Compute next HSW_PWR_WELL_CTL2 value to release the audio power well's
// request bit, or -1 if MMIO is unreadable (-1) or the request bit is clear.
let audioWellDisableVal pwrCtl2 powerWells =
    if pwrCtl2 = -1 then -1
    else
        let reqBit = 1 <<< (2 * audioPowerWellIdx powerWells + 1)
        if (pwrCtl2 &&& reqBit) = 0 then -1
        else pwrCtl2 &&& ~~~reqBit

// On Gen9..11, AUD_FREQ_CNTRL lives in the audio power well (PW_2 on SKL/KBL/CFL/CML,
// PW_3 on TGL). Only capture BIOS AUD_FREQ_CNTRL while that well is powered and readable.
let audioFreqCntrlShouldCapture displayVer pwrCtl2 powerWells =
    if displayVer >= 12 then true
    elif displayVer < 9 then false
    else audioWellIsOn pwrCtl2 powerWells

// AUD_FREQ_CNTRL (0x65900): Gen12+ uses AUD_FREQ_GEN12 (8T, PULLCLKS 0, BCLK 96 MHz).
// Gen9..11 preserves and restores the firmware-initialized value (-1 = skip write).
let audFreqGen12Val = (2 <<< 14) ||| (1 <<< 4)
let audioFreqCntrlVal displayVer saved =
    if displayVer >= 12 then audFreqGen12Val
    elif displayVer >= 9 && saved <> -1 then saved
    else -1

// AUD_PIN_BUF_CTL (0x48414) AUD_PIN_BUF_ENABLE is Gen12+ only.
let audioHasPinBufCtl displayVer = displayVer >= 12

// Compute AUD_TS_CDCLK_N (24 MHz reference clock: cdclk_kHz * 60 / 24000 = cdclk_kHz / 400).
// Returns -1 when cdclk is non-positive or too small to yield a valid non-zero N ratio.
let audioTsCdclkN cdclkKhz =
    if cdclkKhz < 400 then -1
    else cdclkKhz / 400

// Whether adPowerGet should sync AUD_TS_CDCLK_M/N on display 13+ after
// acquiring the audio power well: requires prior init (first-time init syncs
// in adInitOnce), displayVer >= 13, a valid target CDCLK (audioTsCdclkN > 0),
// and either the well was previously off/unreadable or CDCLK changed since the
// last programmed AUD_TS_CDCLK_N.
let audioShouldSyncTsCdclk wasInit displayVer pwrWasOn lastTsCdclk curCdclk =
    wasInit && displayVer >= 13 && audioTsCdclkN curCdclk > 0 && (not pwrWasOn || lastTsCdclk <> curCdclk)

// HDMI audio pixel clock index (audio_config_hdmi_pixel_clock):
// maps exact kHz pixel clock to AUD_CONFIG_PIXEL_CLOCK_HDMI index 0..13,
// defaulting to 1 (25.2 MHz) for unrecognised clocks.
let hdmiAudioClockIdx clk =
    match clk with
    | 25175 -> 0
    | 25200 -> 1
    | 27000 -> 2
    | 27027 -> 3
    | 54000 -> 4
    | 54054 -> 5
    | 74176 -> 6
    | 74250 -> 7
    | 148352 -> 8
    | 148500 -> 9
    | 296703 -> 10
    | 297000 -> 11
    | 593407 -> 12
    | 594000 -> 13
    | _ -> 1

// HDMI audio fixed N value (audio_config_hdmi_get_n, 24 bpp table):
// 296.703 / 297 / 593.407 / 594 MHz TMDS use explicit N; others use auto N (0).
// High sample rates (88.2/176.4 kHz = 2x/4x 44.1 kHz; 96/192 kHz = 2x/4x 48 kHz)
// scale the base N by the exact sample-rate multiplier so CTS stays invariant
// (f_tmds * N = 128 * f_audio * CTS, HDMI 1.4/2.0).
let hdmiAudioN rate tmds =
    let baseRate =
        if rate = 88200 || rate = 176400 then 44100
        elif rate = 96000 || rate = 192000 then 48000
        else rate
    let mul =
        if rate = 88200 || rate = 96000 then 2
        elif rate = 176400 || rate = 192000 then 4
        else 1
    let baseN =
        if baseRate = 48000 then
            if tmds = 296703 then 5824 elif tmds = 297000 then 5120
            elif tmds = 593407 then 5824 elif tmds = 594000 then 6144 else 0
        elif baseRate = 44100 then
            if tmds = 296703 then 4459 elif tmds = 297000 then 4704
            elif tmds = 593407 then 8918 elif tmds = 594000 then 9408 else 0
        elif baseRate = 32000 then
            if tmds = 296703 then 5824 elif tmds = 297000 then 3072
            elif tmds = 593407 then 5824 elif tmds = 594000 then 3072 else 0
        else 0
    baseN * mul

// Encode AUD_CFG (0x65000 + t*0x100) for HDMI (mirrors hsw_audio_config_update).
let hdmiAudioCfgVal curCfg clk rate tmds =
    let nValIndex = 1 <<< 29
    let nProgEn = 1 <<< 28
    let nMask = (0xFF <<< 20) ||| (0xFFF <<< 4)
    let pixMask = 0xF <<< 16
    let v0 = (curCfg &&& ~~~(nValIndex ||| pixMask ||| nProgEn)) ||| ((hdmiAudioClockIdx clk) <<< 16)
    let n = hdmiAudioN rate tmds
    if n <> 0 then
        (v0 &&& ~~~nMask) ||| ((n >>> 12) <<< 20) ||| ((n &&& 0xFFF) <<< 4) ||| nProgEn
    else v0

// Encode AUD_M_CTS_ENABLE (0x65028 + t*0x100) for HDMI (auto CTS, index = 0).
let hdmiAudioMCtsVal curMCts =
    let mProgEn = 1 <<< 20
    let mValIndex = 1 <<< 21
    curMCts &&& ~~~(mProgEn ||| mValIndex)

// DisplayPort Audio Time Stamp (Maud/Naud) helpers (DP 1.2/1.4 section 2.2.5.3,
// Linux v7.0 intel_audio.c hsw_audio_config_update):
//   Maud / Naud = (512 * f_audio) / f_link_symbol_clock
//   linkRateKHz is the 8b/10b symbol clock in kHz (162000/270000/540000/810000).
let dpAudioNaudDefault = 32768

let dpAudioMaud rate linkRateKHz naud =
    if rate <= 0 || linkRateKHz <= 0 || naud <= 0 || naud > 0xFFFFF then 0
    elif int64 rate > 0x0030000000000000L / int64 naud then 0
    else
        let denom = int64 linkRateKHz * 1000L
        let m = (512L * int64 rate * int64 naud + denom / 2L) / denom
        if m > 0L && m <= 0xFFFFFL then int m else 0

// Encode AUD_CONFIG (0x65000 + t*0x100) for DP hardware Naud/Maud mode.
let dpAudioCfgVal curCfg =
    let nValIndex = 1 <<< 29
    let nProgEn = 1 <<< 28
    let nMask = (0xFF <<< 20) ||| (0xFFF <<< 4)
    let pixMask = 0xF <<< 16
    (curCfg &&& ~~~(nValIndex ||| pixMask ||| nMask ||| nProgEn)) ||| nValIndex

// Encode AUD_CONFIG for DP with an optional software 20-bit Naud value.
let dpAudioCfgValWithNaud curCfg naud =
    let v0 = dpAudioCfgVal curCfg
    if naud > 0 && naud <= 0xFFFFF then
        v0 ||| (1 <<< 28) ||| ((naud >>> 12) <<< 20) ||| ((naud &&& 0xFFF) <<< 4)
    else v0

// Encode AUD_M_CTS_ENABLE (0x65028 + t*0x100) for DP hardware Maud mode:
// set M_VALUE_INDEX (bit 21), clear M_PROG_ENABLE (bit 20) and stale CTS/Maud bits [19:0].
let dpAudioMCtsVal curMCts =
    let mMask = (1 <<< 21) ||| (1 <<< 20) ||| 0xFFFFF
    (curMCts &&& ~~~mMask) ||| (1 <<< 21)

// Encode AUD_M_CTS_ENABLE for DP with an optional software 20-bit Maud value.
let dpAudioMCtsValWithMaud curMCts maud =
    if maud > 0 && maud <= 0xFFFFF then
        (dpAudioMCtsVal curMCts) ||| (1 <<< 20) ||| maud
    else dpAudioMCtsVal curMCts

// Check whether a DP link symbol clock (kHz) matches a standard 8b/10b DP rate
// (RBR/HBR/HBR2/HBR3) or eDP intermediate rate (216/243/324/432 MHz).
let isValidDpAudioLinkRate linkRateKHz =
    match linkRateKHz with
    | 162000 | 216000 | 243000 | 270000 | 324000 | 432000 | 540000 | 810000 -> true
    | _ -> false

// Whether DisplayAudio should re-run hsw_audio_config_update after a DP link
// retrain changes moRate.[s] while the audio slot remains active.
let dpAudioNeedsLinkUpdate isDp slotActive cachedRate liveRate =
    isDp && slotActive && liveRate > 0 && cachedRate <> liveRate

// Read-only / opt-in DP audio Maud/Naud encoding helper.
// Returns (cfgVal, mCtsVal, maud, naud).
// When useSwMaud = false (default), preserves hardware Maud/Naud mode with
// (dpAudioCfgVal curCfg, dpAudioMCtsVal curMCts, 0, 0).
// When useSwMaud = true and audioRateHz + linkRateKHz yield a valid 20-bit Maud,
// encodes software Maud/Naud; otherwise falls back to hardware Maud/Naud mode.
let dpAudioRegVals curCfg curMCts audioRateHz linkRateKHz useSwMaud =
    if not useSwMaud then
        struct (dpAudioCfgVal curCfg, dpAudioMCtsVal curMCts, 0, 0)
    else
        let naud = dpAudioNaudDefault
        let maud = dpAudioMaud audioRateHz linkRateKHz naud
        if maud > 0 then
            struct (dpAudioCfgValWithNaud curCfg naud, dpAudioMCtsValWithMaud curMCts maud, maud, naud)
        else
            struct (dpAudioCfgVal curCfg, dpAudioMCtsVal curMCts, 0, 0)

// Encode AUD_CONFIG on codec disable: preserve HDMI (0) vs DP (1) index bit,
// program N/Naud = 0 with N_PROG_ENABLE = 1 to halt audio timestamp generation.
let audioOffCfgVal curCfg isDp =
    let nValIndex = 1 <<< 29
    let nProgEn = 1 <<< 28
    let nMask = (0xFF <<< 20) ||| (0xFFF <<< 4)
    (curCfg &&& ~~~(nValIndex ||| nMask)) ||| nProgEn ||| (if isDp then nValIndex else 0)

let sklDdiBufTransSelect level = (level &&& 0xF) <<< 24
let sklBalanceLegShift port = if port >= 0 && port <= 4 then 8 + 3 * port else 0
let sklBalanceLegMask port = if port >= 0 && port <= 4 then 7 <<< (8 + 3 * port) else 0
let sklBalanceLegDisable port = if port >= 0 && port <= 4 then 1 <<< (23 + port) else 0
let sklValidIboost iboost = iboost = 0 || iboost = 1 || iboost = 3 || iboost = 7

// Triples: (trans1, trans2, i_boost) verbatim from Linux v7.0 intel_ddi_buf_trans.c.
let private sklTransDp : int[] =
    [| 0x00002016; 0x000000A0; 0x0
       0x00005012; 0x0000009B; 0x0
       0x00007011; 0x00000088; 0x0
       0x80009010; 0x000000C0; 0x1
       0x00002016; 0x0000009B; 0x0
       0x00005012; 0x00000088; 0x0
       0x80007011; 0x000000C0; 0x1
       0x00002016; 0x000000DF; 0x0
       0x80005012; 0x000000C0; 0x1 |]

let private sklUTransDp : int[] =
    [| 0x0000201B; 0x000000A2; 0x0
       0x00005012; 0x00000088; 0x0
       0x80007011; 0x000000CD; 0x1
       0x80009010; 0x000000C0; 0x1
       0x0000201B; 0x0000009D; 0x0
       0x80005012; 0x000000C0; 0x1
       0x80007011; 0x000000C0; 0x1
       0x00002016; 0x00000088; 0x0
       0x80005012; 0x000000C0; 0x1 |]

let private sklYTransDp : int[] =
    [| 0x00000018; 0x000000A2; 0x0
       0x00005012; 0x00000088; 0x0
       0x80007011; 0x000000CD; 0x3
       0x80009010; 0x000000C0; 0x3
       0x00000018; 0x0000009D; 0x0
       0x80005012; 0x000000C0; 0x3
       0x80007011; 0x000000C0; 0x3
       0x00000018; 0x00000088; 0x0
       0x80005012; 0x000000C0; 0x3 |]

let private sklTransEdp : int[] =
    [| 0x00000018; 0x000000A8; 0x0
       0x00004013; 0x000000A9; 0x0
       0x00007011; 0x000000A2; 0x0
       0x00009010; 0x0000009C; 0x0
       0x00000018; 0x000000A9; 0x0
       0x00006013; 0x000000A2; 0x0
       0x00007011; 0x000000A6; 0x0
       0x00000018; 0x000000AB; 0x0
       0x00007013; 0x0000009F; 0x0
       0x00000018; 0x000000DF; 0x0 |]

let private sklUTransEdp : int[] =
    [| 0x00000018; 0x000000A8; 0x0
       0x00004013; 0x000000A9; 0x0
       0x00007011; 0x000000A2; 0x0
       0x00009010; 0x0000009C; 0x0
       0x00000018; 0x000000A9; 0x0
       0x00006013; 0x000000A2; 0x0
       0x00007011; 0x000000A6; 0x0
       0x00002016; 0x000000AB; 0x0
       0x00005013; 0x0000009F; 0x0
       0x00000018; 0x000000DF; 0x0 |]

let private sklYTransEdp : int[] =
    [| 0x00000018; 0x000000A8; 0x0
       0x00004013; 0x000000AB; 0x0
       0x00007011; 0x000000A4; 0x0
       0x00009010; 0x000000DF; 0x0
       0x00000018; 0x000000AA; 0x0
       0x00006013; 0x000000A4; 0x0
       0x00007011; 0x0000009D; 0x0
       0x00000018; 0x000000A0; 0x0
       0x00006012; 0x000000DF; 0x0
       0x00000018; 0x0000008A; 0x0 |]

let private sklTransHdmi : int[] =
    [| 0x00000018; 0x000000AC; 0x0
       0x00005012; 0x0000009D; 0x0
       0x00007011; 0x00000088; 0x0
       0x00000018; 0x000000A1; 0x0
       0x00000018; 0x00000098; 0x0
       0x00004013; 0x00000088; 0x0
       0x80006012; 0x000000CD; 0x1
       0x00000018; 0x000000DF; 0x0
       0x80003015; 0x000000CD; 0x1
       0x80003015; 0x000000C0; 0x1
       0x80000018; 0x000000C0; 0x1 |]

let private sklYTransHdmi : int[] =
    [| 0x00000018; 0x000000A1; 0x0
       0x00005012; 0x000000DF; 0x0
       0x80007011; 0x000000CB; 0x3
       0x00000018; 0x000000A4; 0x0
       0x00000018; 0x0000009D; 0x0
       0x00004013; 0x00000080; 0x0
       0x80006013; 0x000000C0; 0x3
       0x00000018; 0x0000008A; 0x0
       0x80003015; 0x000000C0; 0x3
       0x80003015; 0x000000C0; 0x3
       0x80000018; 0x000000C0; 0x3 |]

// KBL/AML/CFL/WHL/CML DP tables verbatim from Linux v7.0 intel_ddi_buf_trans.c.
let private kblTransDp : int[] =
    [| 0x00002016; 0x000000A0; 0x0
       0x00005012; 0x0000009B; 0x0
       0x00007011; 0x00000088; 0x0
       0x80009010; 0x000000C0; 0x1
       0x00002016; 0x0000009B; 0x0
       0x00005012; 0x00000088; 0x0
       0x80007011; 0x000000C0; 0x1
       0x00002016; 0x00000097; 0x0
       0x80005012; 0x000000C0; 0x1 |]

let private kblUTransDp : int[] =
    [| 0x0000201B; 0x000000A1; 0x0
       0x00005012; 0x00000088; 0x0
       0x80007011; 0x000000CD; 0x3
       0x80009010; 0x000000C0; 0x3
       0x0000201B; 0x0000009D; 0x0
       0x80005012; 0x000000C0; 0x3
       0x80007011; 0x000000C0; 0x3
       0x00002016; 0x0000004F; 0x0
       0x80005012; 0x000000C0; 0x3 |]

let private kblYTransDp : int[] =
    [| 0x00001017; 0x000000A1; 0x0
       0x00005012; 0x00000088; 0x0
       0x80007011; 0x000000CD; 0x3
       0x8000800F; 0x000000C0; 0x3
       0x00001017; 0x0000009D; 0x0
       0x80005012; 0x000000C0; 0x3
       0x80007011; 0x000000C0; 0x3
       0x00001017; 0x0000004C; 0x0
       0x80005012; 0x000000C0; 0x3 |]

let private sklDdiBufTransTableFor isKbl sku kind =
    if kind = 2 then
        if sku = 2 then sklYTransHdmi else sklTransHdmi
    elif kind = 1 then
        if sku = 2 then sklYTransEdp elif sku = 1 then sklUTransEdp else sklTransEdp
    elif isKbl then
        if sku = 2 then kblYTransDp elif sku = 1 then kblUTransDp else kblTransDp
    else
        if sku = 2 then sklYTransDp elif sku = 1 then sklUTransDp else sklTransDp

// skl_buf_trans_num_entries: only DDI A (0) and DDI E (4) can select slot 9 for DP/eDP.
let sklDdiBufTransCount sku kind port =
    if sku < 0 || sku > 2 || kind < 0 || kind > 2 || port < 0 || port > 4 then 0
    elif kind = 2 then 11
    else
        let raw = (sklDdiBufTransTableFor false sku kind).Length / 3
        let cap = if port = 0 || port = 4 then 10 else 9
        if raw < cap then raw else cap

let sklDdiBufTransEntryFor isKbl sku kind port level =
    let count = sklDdiBufTransCount sku kind port
    if count = 0 || level < 0 || level >= count then struct (false, 0, 0, 0)
    else
        let t = sklDdiBufTransTableFor isKbl sku kind
        let idx = level * 3
        struct (true, t.[idx], t.[idx + 1], t.[idx + 2])

let sklDdiBufTransEntry sku kind port level =
    sklDdiBufTransEntryFor false sku kind port level

// Maps DP (vswing, pre-emphasis) to table entry index, returning -1 if invalid
// or unsupported by the port's DDI_BUF_TRANS table size.
let sklDdiBufTransLevel sku kind port vs pe =
    let count = sklDdiBufTransCount sku kind port
    if count = 0 || kind = 2 || vs < 0 || vs > 3 || pe < 0 || pe > 3 || vs + pe > 3 then -1
    else
        let lv = if vs = 0 then pe elif vs = 1 then 4 + pe elif vs = 2 then 7 + pe else 9
        if lv < count then lv else -1

// Pre-loads DDI_BUF_TRANS_LO/HI slots for DP/eDP (0..n-1) or HDMI default slot 9.
let sklDdiBufTransPrepareFor isKbl port sku kind boostOverride (write: int -> int -> unit) =
    let count = sklDdiBufTransCount sku kind port
    if count = 0 || not (sklValidIboost boostOverride) then false
    else
        let iboostBit = if boostOverride <> 0 then sklDdiBufBalanceLegEnable else 0
        if kind = 2 then
            let struct (ok, t1, t2, _) = sklDdiBufTransEntryFor isKbl sku kind port sklHdmiDefaultEntry
            if not ok then false
            else
                write (sklDdiBufTransLoReg port 9) (t1 ||| iboostBit)
                write (sklDdiBufTransHiReg port 9) t2
                true
        else
            for i = 0 to count - 1 do
                let struct (_, t1, t2, _) = sklDdiBufTransEntryFor isKbl sku kind port i
                write (sklDdiBufTransLoReg port i) (t1 ||| iboostBit)
                write (sklDdiBufTransHiReg port i) t2
            true

let sklDdiBufTransPrepare port sku kind boostOverride (write: int -> int -> unit) =
    sklDdiBufTransPrepareFor false port sku kind boostOverride write

let private sklPatchIboost tmp port iboost =
    let cleared = tmp &&& ~~~(sklBalanceLegMask port ||| sklBalanceLegDisable port)
    if iboost <> 0 then cleared ||| (iboost <<< sklBalanceLegShift port)
    else cleared ||| sklBalanceLegDisable port

// _skl_ddi_set_iboost / skl_ddi_set_iboost (with PORT_E mirroring for 4-lane PORT_A).
let sklDdiBufTransSetIboost port iboost maxLanes (read: int -> int) (write: int -> int -> unit) =
    if port < 0 || port > 4 || not (sklValidIboost iboost) then false
    else
        let oldVal = read sklDispIoCrTxBmuCr0
        if oldVal = -1 then false
        else
            let v1 = sklPatchIboost oldVal port iboost
            let v2 = if port = 0 && maxLanes = 4 then sklPatchIboost v1 4 iboost else v1
            write sklDispIoCrTxBmuCr0 v2
            true

// hsw_set_signal_levels + hsw_prepare_hdmi_ddi_buffers for SKL/KBL.
let sklDdiBufTransSetSignalLevelsFor isKbl port sku kind lanes level boostOverride
                                     (read: int -> int) (write: int -> int -> unit) =
    if (lanes <> 1 && lanes <> 2 && lanes <> 4) || not (sklValidIboost boostOverride) then false
    else
        let struct (ok, t1, t2, entryIboost) = sklDdiBufTransEntryFor isKbl sku kind port level
        if not ok then false
        else
            let iboost = if boostOverride <> 0 then boostOverride else entryIboost
            let portACtl = if port = 0 then read (sklDdiBufCtlReg 0) else 0
            if port = 0 && portACtl = -1 then false
            else
                // Mirror iboost to PORT_E whenever DDI_A_4_LANES is set on PORT_A
                // (even if the active link uses 1 or 2 lanes).
                let iboostLanes = if port = 0 && (portACtl &&& (1 <<< 4)) <> 0 then 4 else lanes
                if not (sklDdiBufTransSetIboost port iboost iboostLanes read write) then false
                elif kind = 2 then
                    let iboostBit = if boostOverride <> 0 then sklDdiBufBalanceLegEnable else 0
                    write (sklDdiBufTransLoReg port 9) (t1 ||| iboostBit)
                    write (sklDdiBufTransHiReg port 9) t2
                    true
                else
                    let ctlReg = sklDdiBufCtlReg port
                    let cur = if port = 0 then portACtl else read ctlReg
                    if cur = -1 then false
                    else
                        let updated = (cur &&& ~~~sklDdiBufEmpMask) ||| sklDdiBufTransSelect level
                        write ctlReg updated
                        let _ = read ctlReg
                        true

let sklDdiBufTransSetSignalLevels port sku kind lanes level boostOverride
                                  (read: int -> int) (write: int -> int -> unit) =
    sklDdiBufTransSetSignalLevelsFor false port sku kind lanes level boostOverride read write

let sklWmBlocks width pixelClkKHz latencyUs =
    if width <= 0 then 0
    else
        let blocksPerLine = int ((int64 width * 4L + 511L) / 512L)
        let baseBlocks = blocksPerLine + 1
        if latencyUs <= 0 || pixelClkKHz <= 0 then baseBlocks
        else
            let p4 = int64 pixelClkKHz * 4L
            if int64 latencyUs > (0x7FFFFFFFFFFFFFFFL - 511999L) / p4 then
                max baseBlocks 0x7FFFFFFF
            else
                let m1 = (p4 * int64 latencyUs + 511999L) / 512000L
                if m1 >= 0x7FFFFFFFL then max baseBlocks 0x7FFFFFFF
                else max baseBlocks (int m1 + 1)

let sklWmEncode enable resLines resBlocks allocBlocks =
    if resBlocks <= 0 || resBlocks >= allocBlocks || resBlocks > 1023 || resLines < 0 || resLines > 31 then 0
    else (if enable then 1 <<< 31 else 0) ||| (resLines <<< 14) ||| resBlocks

// i915 skl_ddi_get_pll / skl_ddi_lcpll_get_freq. Never change a DPLL:
// DPLL0 also feeds CDCLK. Return the DP symbol clock, not the VCO rate.
let sklDpClock port (read: int -> int) =
    if port < 0 || port > 4 then 0
    else
    let mux = read 0x6C05C
    if mux = -1 || mux &&& (1 <<< (15 + port)) <> 0 || mux &&& (1 <<< (port * 3)) = 0 then 0
    else
        let pll = (mux >>> (port * 3 + 1)) &&& 3
        let locks = read 0x6C060
        let ctrlRaw = read 0x6C058
        let ctrl = (ctrlRaw >>> (pll * 6)) &&& 63
        if locks = -1 || ctrlRaw = -1 || locks &&& (1 <<< (pll * 8)) = 0 || ctrl &&& 33 <> 1 then 0
        else
            match (ctrl >>> 1) &&& 7 with
            | 0 -> 540000
            | 1 -> 270000
            | 2 -> 162000
            | 3 -> 324000
            | 4 -> 216000
            | 5 -> 432000
            | _ -> 0

type SklLink = { Port: int; Rate: int; Lanes: int; Enhanced: bool }

// Bounded cold *pipe* start on SKL/KBL, not a display core reset. Require
// powered wells, a locked CDCLK, a single firmware-trained SST link, and an
// idle display. No speculative reads of the other pipes with PW2 off.
let sklIdleLink (read: int -> int) =
    let wells = read 0x45404
    let dbuf = read 0x45008
    let pll = read 0x46010
    let ctrl0 = read 0x6C058
    if wells = -1 || wells &&& 0x50000001 <> 0x50000001 ||
       dbuf = -1 || dbuf &&& 0xC0000000 <> 0xC0000000 ||
       pll = -1 || pll &&& 0xC0000000 <> 0xC0000000 ||
       // skl_dpll0_update: DPLL0 must be a valid LCPLL without SSC.
       ctrl0 &&& 0x31 <> 1 || ctrl0 &&& 14 > 10 ||
       read 0x6F800 < 0 || read 0x6F900 < 0 then None
    else
        let mutable idle = read 0x7F008 &&& 0xC0000000 = 0 && read 0x6F400 >= 0
        // DDI E shares the A IO well and, on some machines, its lanes.
        if wells &&& 4 <> 0 && read 0x64400 < 0 then idle <- false
        for p = 0 to 2 do
            let d = p * 0x1000
            if read (0x70008 + d) &&& 0xC0000000 <> 0 || read (0x60400 + d) < 0 ||
               read (0x70080 + d) &&& 63 <> 0 then idle <- false
            for plane = 0 to 2 do
                if read (0x70180 + d + plane * 256) < 0 then idle <- false
        let mutable port = -1
        for i = 0 to 3 do
            if idle && wells &&& (4 <<< (i * 2)) <> 0 then
                let bufCtl = read (0x64000 + i * 256)
                if bufCtl = -1 then idle <- false
                elif bufCtl < 0 then
                    if port >= 0 then idle <- false
                    port <- i
        if not idle || port < 0 then None
        else
            let width = read (0x64000 + port * 256) &&& 14
            let rate = sklDpClock port read
            let connected =
                if port = 0 then
                    // Respect firmware blanking. Do not infer permission to
                    // power up a dark panel from the presence of a GOP buffer.
                    let power = read 0xC7204
                    power <> -1 && power &&& 5 = 5 && read 0xC7200 &&& 0xB800000F = 0x80000008
                else
                    let hpd = externalHpd read
                    hpd >= 0 && hpd &&& (1 <<< (port - 1)) <> 0
            if not connected || rate = 0 || not (normalDp port width read) then None
            else
                let tpCtl = read (0x64040 + port * 256)
                if tpCtl = -1 then None
                else
                    Some { Port = port; Rate = rate; Lanes = 1 + (width >>> 1)
                           Enhanced = tpCtl &&& (1 <<< 18) <> 0 }

// DP_LANE0_1_STATUS, DP_LANE2_3_STATUS, DP_LANE_ALIGN_STATUS_UPDATED.
// A connected sink or a source in NORMAL mode alone is insufficient.
let dpAligned lanes status01 status23 align =
    align &&& 1 = 1 &&
    (if lanes = 1 then status01 &&& 7 = 7
     elif lanes = 2 then status01 &&& 0x77 = 0x77
     else lanes = 4 && status01 &&& 0x77 = 0x77 && status23 &&& 0x77 = 0x77)

type SklTiming = {
    Clock: int
    Width: int; HStart: int; HEnd: int; HTotal: int
    Height: int; VStart: int; VEnd: int; VTotal: int
    Flags: int
}

let private sklModeFitsBpc (link: SklLink) (m: SklTiming) bpc =
    // All locked SKL CDCLK selections exceed this ceiling. No PCU changes.
    (bpc = 6 || bpc = 8) &&
    m.Clock >= 25000 && m.Clock <= 165000 &&
    int64 m.Clock * int64 (bpc * 3) <= int64 link.Rate * int64 link.Lanes * 8L &&
    m.Width >= 320 && m.Width <= 2560 && m.Height >= 200 && m.Height <= 1600 &&
    m.Width < m.HStart && m.HStart < m.HEnd && m.HEnd <= m.HTotal && m.HTotal <= 4096 &&
    m.Height < m.VStart && m.VStart < m.VEnd && m.VEnd <= m.VTotal && m.VTotal <= 2048 &&
    m.Clock * 1000 >= m.HTotal * m.VTotal * 24 && m.Clock * 1000 <= m.HTotal * m.VTotal * 120

let private sklWait (read: int -> int) (delay: int -> unit) reg mask expected =
    let mutable left = 2000
    let mutable value = read reg
    while left > 0 && value <> -1 && value &&& mask <> expected do
        delay 50
        left <- left - 1
        value <- read reg
    value <> -1 && value &&& mask = expected

let private sklFrame (read: int -> int) (delay: int -> unit) =
    let first = read 0x70040
    let mutable last = first
    let mutable left = 2000
    while left > 0 && first <> -1 && last = first do
        delay 50
        left <- left - 1
        last <- read 0x70040
    last <> -1 && last <> first

// hsw_crtc_enable, intel_set_transcoder_timings, intel_ddi_enable_transcoder_func.
// Keep the GOP allocation, DDB and watermarks; never allocate a second scanout
// behind the firmware's back. Only the unscaled, uncompressed primary on A.
// Save double-buffered registers before touching the pipe. On failed start,
// disarm the plane, stop the transcoder, then restore the disabled state.
let startSklPipeBpc (link: SklLink) (m: SklTiming) bpc dither surface pitch (aperture: int64)
                    (read: int -> int) (write: int -> int -> unit) delay =
    let pipeMisc = sklPipeMisc bpc dither
    let msaMisc = sklMsaMisc bpc
    let sameLink =
        match sklIdleLink read with
        | Some cur -> cur.Port = link.Port && cur.Rate = link.Rate && cur.Lanes = link.Lanes && cur.Enhanced = link.Enhanced
        | None -> false
    if pipeMisc < 0 || msaMisc < 0 || not sameLink || not (sklModeFitsBpc link m bpc) ||
       surface < 0 || surface &&& 4095 <> 0 ||
       pitch < m.Width * 4 || pitch > 32768 || pitch &&& 63 <> 0 ||
       int64 surface + int64 pitch * int64 m.Height > aperture then false
    else
    let ddb = read 0x7027C
    let wm = read 0x70240
    let ddbEnd = (ddb >>> 16) &&& 0xFFFF
    let blocks = ddbEnd - (ddb &&& 65535) + 1
    if ddb = -1 || wm = -1 || ddbEnd >= sklDdbSize || blocks < (m.Width + 127) / 128 + 1 ||
       wm >= 0 || wm &&& 0xFFF < (m.Width + 127) / 128 || wm &&& 0xFFF >= blocks ||
       read 0x68180 < 0 || read 0x68280 < 0 then false
    else
        let t = if link.Port = 0 then 0x6F000 else 0x60000
        let conf = t + 0x10008
        let func = t + 0x400
        let pair low high = ((high - 1) <<< 16) ||| (low - 1)
        let struct (dm, dn, lm, ln) = dpMnBpc m.Clock link.Rate link.Lanes bpc
        let ht = pair m.Width m.HTotal
        let vt = pair m.Height m.VTotal
        let ddi = 0x82000000 ||| (link.Port <<< 28) ||| ((m.Flags &&& 3) <<< 16) ||| ((link.Lanes - 1) <<< 1)
        let mutable n = 0
        let regs = Array.zeroCreate<int> 24
        let saved = Array.zeroCreate<int> 24
        let mutable ok = true
        let set reg value =
            if ok then
                let old = read reg
                if old = -1 then ok <- false
                elif value <> old then
                    regs.[n] <- reg
                    saved.[n] <- old
                    n <- n + 1
                    write reg value
                    ok <- read reg = value
        if link.Port <> 0 then set 0x46140 ((link.Port + 1) <<< 29)
        set 0x6001C (pair m.Height m.Width)
        set 0x70030 pipeMisc
        set (t + 0x30) dm
        set (t + 0x34) dn
        set (t + 0x40) lm
        set (t + 0x44) ln
        set (t + 0x28) 0
        set t ht
        set (t + 4) ht
        set (t + 8) (pair m.HStart m.HEnd)
        set (t + 12) vt
        set (t + 16) vt
        set (t + 20) (pair m.VStart m.VEnd)
        if link.Port <> 0 then set (t + 0x2C) 0
        set 0x45270 (min 511 ((m.HTotal * 8000 + m.Clock - 1) / m.Clock))
        set (t + 0x410) msaMisc
        set 0x70188 (pitch / 64)
        set 0x7018C 0
        set 0x70190 (pair m.Width m.Height)
        set 0x701A4 0
        set func ddi
        let oldConf = read conf
        let oldCtl = read 0x70180
        let oldSurf = read 0x7019C
        let start = ok && oldConf <> -1 && oldConf &&& 0xC0000000 = 0 && oldCtl >= 0 && oldSurf <> -1
        if start then write conf 0x80000000
        let running = start && sklWait read delay conf 0xC0000000 0xC0000000
        if running then
            write 0x70180 0x84000000
            write 0x7019C surface
        if running && sklFrame read delay && read 0x70180 = 0x84000000 &&
           read 0x7019C = surface && read 0x701AC &&& ~~~4095 = surface &&
           normalDp link.Port ((link.Lanes - 1) <<< 1) read then true
        else
            if running then
                write 0x70180 oldCtl
                write 0x7019C oldSurf
                sklFrame read delay |> ignore
            if start then write conf oldConf
            if not start || sklWait read delay conf 0xC0000000 0 then
                while n > 0 do
                    n <- n - 1
                    write regs.[n] saved.[n]
            false

let startSklPipe (link: SklLink) (m: SklTiming) surface pitch (aperture: int64)
                 (read: int -> int) (write: int -> int -> unit) delay =
    startSklPipeBpc link m 8 false surface pitch aperture read write delay
