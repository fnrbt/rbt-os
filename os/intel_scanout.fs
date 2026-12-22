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

// i915 i9xx_get_initial_plane_config / skl_get_initial_plane_config.
// Only adopt an already latched linear XRGB8888 surface. Do not change
// power wells, clocks, GGTT entries, panel timing, or firmware fences.
let readPlane did gen pipe apertureBytes (read: int -> int) =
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
        let w = (if legacy then (size >>> 16) &&& 0x1FFF else size &&& 0xFFFF) + 1
        let h = (if legacy then size &&& 0x1FFF else (size >>> 16) &&& 0xFFFF) + 1
        let stride = read (0x70188 + delta)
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
    let bpp = bpc * 3
    let dataM = int (int64 clock * int64 bpp * 0x800000L / int64 (rate * lanes * 8))
    let linkM = int (int64 clock * 0x80000L / int64 rate)
    struct ((63 <<< 25) ||| dataM, 0x800000, linkM, 0x80000)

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
    if cfgcr1 &&& (1 <<< 31) = 0 then 0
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

let sklDdbAlloc pipe activeMask w0 w1 w2 =
    let mask = activeMask &&& 7
    if pipe < 0 || pipe > 2 || (mask &&& (1 <<< pipe)) = 0 then struct (0, 0)
    else
        let wp q = if q = 0 then w0 elif q = 1 then w1 else w2
        let w = wp pipe
        if w <= 0 then struct (0, 0)
        else
            let mutable total = 0
            let mutable prefix = 0
            let mutable valid = true
            for q = 0 to 2 do
                if (mask &&& (1 <<< q)) <> 0 then
                    let wq = wp q
                    if wq <= 0 then valid <- false
                    else
                        total <- total + wq
                        if q < pipe then prefix <- prefix + wq
            if not valid || total <= 0 then struct (0, 0)
            else
                let startBlk = int (int64 sklDdbSize * int64 prefix / int64 total)
                let endBlk = int (int64 sklDdbSize * int64 (prefix + w) / int64 total)
                struct (startBlk, endBlk)

let sklBufCfg startBlk endExcl =
    if startBlk < 0 || endExcl <= startBlk || endExcl > sklDdbSize then -1
    else startBlk ||| ((endExcl - 1) <<< 16)

let sklWmBlocks width pixelClkKHz latencyUs =
    if width <= 0 then 0
    else
        let blocksPerLine = (width * 4 + 511) / 512
        let baseBlocks = blocksPerLine + 1
        if latencyUs <= 0 || pixelClkKHz <= 0 then baseBlocks
        else
            let method1 = int ((int64 pixelClkKHz * 4L * int64 latencyUs + 511999L) / 512000L)
            max baseBlocks (method1 + 1)

let sklWmEncode enable resLines resBlocks allocBlocks =
    if resBlocks <= 0 || resBlocks >= allocBlocks || resBlocks > 1023 || resLines < 0 || resLines > 31 then 0
    else (if enable then 1 <<< 31 else 0) ||| (resLines <<< 14) ||| resBlocks

// i915 skl_ddi_get_pll / skl_ddi_lcpll_get_freq. Never change a DPLL:
// DPLL0 also feeds CDCLK. Return the DP symbol clock, not the VCO rate.
let sklDpClock port (read: int -> int) =
    let mux = read 0x6C05C
    let pll = (mux >>> (port * 3 + 1)) &&& 3
    let locks = read 0x6C060
    let ctrl = (read 0x6C058 >>> (pll * 6)) &&& 63
    if mux &&& (1 <<< (15 + port)) <> 0 || mux &&& (1 <<< (port * 3)) = 0 ||
       locks = -1 || locks &&& (1 <<< (pll * 8)) = 0 || ctrl &&& 33 <> 1 then 0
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
            if idle && wells &&& (4 <<< (i * 2)) <> 0 && read (0x64000 + i * 256) < 0 then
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
                Some { Port = port; Rate = rate; Lanes = 1 + (width >>> 1)
                       Enhanced = read (0x64040 + port * 256) &&& (1 <<< 18) <> 0 }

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
    let blocks = (ddb >>> 16) - (ddb &&& 65535) + 1
    if (ddb >>> 16) >= sklDdbSize || blocks < (m.Width + 127) / 128 + 1 ||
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
        let start = ok && oldConf &&& 0xC0000000 = 0 && oldCtl >= 0 && oldSurf <> -1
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
