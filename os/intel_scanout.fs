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

// i915 intel_pch.c and intel_backlight.c: SPT/KBP use lpt_set_backlight.
// CNP and the Gen9 SoCs use separate frequency/duty registers at overlapping
// addresses. Never infer the register layout from the graphics version alone.
let hasGen9Pwm did pch =
    let family = pch &&& 0xFF80
    generation did = 9 && (did >>> 8 = 0x19 || did >>> 8 = 0x59 || did = 0x87C0) &&
    (family = 0xA100 || family = 0x9D00 || family = 0xA280)

// Adopt only a *lit* panel. A dark panel at boot may belong to firmware,
// AUX or an external controller. Only reopen a gate that we closed ourselves.
type Gen9Panel = private {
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
let private gen9Registers pipe (read: int -> int) =
    let trans = read 0x7F008
    if trans = -1 || trans &&& 0xC0000000 <> 0xC0000000 then None
    else
        let ddi = read 0x6F400
        let source = (ddi >>> 12) &&& 7
        let width = ddi &&& 14
        if pipe < 0 || pipe > 2 || ddi &&& 0xF7000000 <> 0x82000000 ||
           (source <> 4 + pipe && not (source = 0 && pipe = 0)) ||
           (width <> 0 && width <> 2 && width <> 6) ||
           read 0x64000 &&& 0x8000008E <> (0x80000000 ||| width) ||
           read 0x64040 &&& 0x88000780 <> 0x80000300 ||
           read 0xC7200 &&& 0xB800000F <> 0x80000008 then None
        else
            let power = read 0xC7204
            let ctl = read 0xC8250
            let chicken = read 0xC2000
            if power = -1 || power &&& 1 = 0 || ctl &&& 0x9FFFFFFF <> 0x80000000 ||
               chicken = -1 || read 0x48250 &&& 0x80000000 <> 0 then None
            else
                let pwm = read 0xC8254
                let period = (pwm >>> 16) &&& 0xFFFF
                let duty = pwm &&& 0xFFFF
                if pwm = -1 || duty = 0 || duty > period then None
                else Some (struct (ddi, power, ctl, chicken &&& 1, period, duty))

let private gen9Percent period duty = max 1 ((100 * duty + period / 2) / period)

let readGen9Panel pipe read =
    match gen9Registers pipe read with
    | Some (struct (ddi, power, ctl, increment, period, duty)) when power &&& 4 <> 0 ->
        let panel =
            { Pipe = pipe; Ddi = ddi; Power = power; PwmCtl = ctl
              Increment = increment; Period = period; Gated = false }
        Some (struct (panel, gen9Percent period duty))
    | _ -> None

// Refuse a changed route, PPS state, PWM polarity, frequency or clock scale.
// Zero is not a live duty: we blank using EDP_BLC_ENABLE, not a zero PWM.
let private gen9Duty panel read =
    let expectedPower = if panel.Gated then panel.Power &&& ~~~4 else panel.Power
    match gen9Registers panel.Pipe read with
    | Some (struct (ddi, power, ctl, increment, period, duty))
        when ddi = panel.Ddi && power = expectedPower && ctl = panel.PwmCtl &&
             increment = panel.Increment && period = panel.Period -> duty
    | _ -> 0

// Linux intel_pps.c: PP_ON/OFF_DELAYS.T8/T9 are in 100us units, rounded
// up to ms. Use the eDP spec fallback when firmware supplied no delay.
// The panel itself never powers down; wait the full T8 before ungating
// rather than assuming a firmware power-on timestamp.
let private gen9DelayUs reg =
    let ticks = reg &&& 0x1FFF
    if ticks = 0 then 50000 else ((ticks + 9) / 10) * 1000

// intel_pps_backlight_power: post the bit-only PP_CONTROL update, wait T9
// after blanking. On wake set and verify the PWM while still dark, then
// recheck the live route after sleeping. No panel power, PLL or AUX changes.
let setGen9Panel panel pct read (write: int -> int -> unit) (delay: int -> unit) =
    let duty = gen9Duty panel read
    if duty = 0 || pct < 0 || pct > 100 then false
    elif pct = 0 then
        if panel.Gated then true
        else
            let off = read 0xC720C
            // Never blank if the restore delay register is inaccessible.
            if off = -1 || read 0xC7208 = -1 || read 0xC7204 <> panel.Power then false
            else
                let power = panel.Power &&& ~~~4
                write 0xC7204 power
                if read 0xC7204 <> power then false
                else
                    panel.Gated <- true
                    delay (gen9DelayUs off)
                    true
    else
        let on = if panel.Gated then read 0xC7208 else 0
        // Preserve the exact (possibly fractional percent) firmware duty
        // when restoring the same brightness.
        let target =
            if gen9Percent panel.Period duty = pct then duty
            else max 1 ((panel.Period * pct + 50) / 100)
        let value = (panel.Period <<< 16) ||| target
        if on = -1 || value = -1 then false
        else
            if target <> duty then write 0xC8254 value
            if target <> duty && read 0xC8254 <> value then false
            elif not panel.Gated then true
            else
                delay (gen9DelayUs on)
                if gen9Duty panel read <> target || read 0xC7204 <> (panel.Power &&& ~~~4) then false
                else
                    write 0xC7204 panel.Power
                    if read 0xC7204 <> panel.Power then false
                    else
                        panel.Gated <- false
                        true
