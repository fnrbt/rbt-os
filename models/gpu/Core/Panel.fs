/// Laptop panel hardware: the PCH panel power sequencer (PPS) with real
/// T1..T12 timing (ADL-P), and the PCH backlight PWM (SPT packed CTL2 or
/// BXT_BLC_PWM_* on PCH_CNP and later).
///
/// PPS (intel_pps_regs.h, PCH_PPS_BASE 0xC7200, two instances 0x100 apart):
///   PP_STATUS    31 PP_ON, 29:28 sequence (1 up, 2 down), 27 cycle delay
///                active, 3:0 state (0 off idle, 8 on idle, 9 powering up,
///                1 powering down).
///   PP_CONTROL   0 POWER_ON, 1 RESET, 2 EDP_BLC_ENABLE, 3 EDP_FORCE_VDD,
///                8:4 power-cycle delay T11+T12 in 100 ms (BXT+).
///   PP_ON_DELAYS 28:16 T1+T3 (power up), 12:0 T8 (backlight on), 100 us.
///   PP_OFF_DELAYS 28:16 T10 (power down), 12:0 T9 (backlight off), 100 us.
/// Power-on waits out an active power-cycle delay, then takes T1+T3; power-off
/// takes T10 and then starts the T11+T12 power-cycle delay.
module FakeGpu.Panel

open FakeGpu.Regs

let PP_ON = 1u <<< 31
let PP_SEQ_UP = 1u <<< 28
let PP_SEQ_DOWN = 2u <<< 28
let PP_CYCLE_DELAY_ACTIVE = 1u <<< 27
let STATE_ON_IDLE = 0x8u
let STATE_ON_S1_1 = 0x9u
let STATE_OFF_S0_1 = 0x1u
let PANEL_POWER_ON = 1u
let EDP_BLC_ENABLE = 1u <<< 2
let EDP_FORCE_VDD = 1u <<< 3

/// PPS instance (0/1) of a PP_CONTROL / PP_STATUS register, if any.
let ppsOfControl (reg: int) = if reg = 0xC7204 then Some 0 elif reg = 0xC7304 then Some 1 else None
let ppStatus (i: int) = 0xC7200 + 0x100 * i
let ppControl (i: int) = 0xC7204 + 0x100 * i
let ppOnDelays (i: int) = 0xC7208 + 0x100 * i
let ppOffDelays (i: int) = 0xC720C + 0x100 * i

let private ms (units100us: uint32) = float units100us / 10.0

let private log (g: Gpu) (i: int) (what: string) =
    g.Log("[vfio-fakegpu] i915 pps" + string i + " " + what)

let reset (g: Gpu) =
    for i in 0..1 do
        g.PpsGen.[i] <- g.PpsGen.[i] + 1
        g.PpsCycleEnd.[i] <- 0L
    g.BlcLogged.[0] <- (0u, 0u, 0u)
    g.BlcLogged.[1] <- (0u, 0u, 0u)

/// Panel powered (PP_ON) or VDD forced on: the eDP sink can answer AUX.
let panelVddOn (g: Gpu) (i: int) =
    g.U32(ppStatus i) &&& PP_ON <> 0u || g.U32(ppControl i) &&& EDP_FORCE_VDD <> 0u

let private later (g: Gpu) (i: int) (delayNs: int64) (f: unit -> unit) =
    let my = g.PpsGen.[i]
    g.Deferred.Add((g.CurNs + max 1L delayNs, fun () -> if g.PpsGen.[i] = my then f ()))

/// PP_CONTROL write on ADL-P: run the timed power sequence.
let controlWrite (g: Gpu) (i: int) (old: uint32) (v: uint32) =
    g.Put(ppControl i, v)
    let wasOn = old &&& PANEL_POWER_ON <> 0u
    let on = v &&& PANEL_POWER_ON <> 0u
    if on <> wasOn then
        g.PpsGen.[i] <- g.PpsGen.[i] + 1
        let status = ppStatus i
        if on then
            let t1t3 = (g.U32(ppOnDelays i) >>> 16) &&& 0x1FFFu
            let wait = max 0L (g.PpsCycleEnd.[i] - g.CurNs)
            g.Put(status, (g.U32 status &&& PP_CYCLE_DELAY_ACTIVE) ||| PP_SEQ_UP ||| STATE_ON_S1_1)
            log g i ("power-up T1+T3=" + string (ms t1t3) + "ms"
                     + (if wait > 0L then " after power-cycle delay " + string (wait / 1000000L) + "ms" else ""))
            later g i (wait + int64 t1t3 * 100000L) (fun () ->
                g.Put(status, PP_ON ||| STATE_ON_IDLE)
                log g i "panel on")
        else
            let t10 = (g.U32(ppOffDelays i) >>> 16) &&& 0x1FFFu
            let cycle = (v >>> 4) &&& 0x1Fu
            g.Put(status, PP_ON ||| PP_SEQ_DOWN ||| STATE_OFF_S0_1)
            log g i ("power-down T10=" + string (ms t10) + "ms")
            later g i (int64 t10 * 100000L) (fun () ->
                let cycleNs = int64 cycle * 100000000L
                g.PpsCycleEnd.[i] <- g.CurNs + cycleNs
                g.Put(status, if cycleNs > 0L then PP_CYCLE_DELAY_ACTIVE else 0u)
                log g i ("panel off, T11+T12=" + string (cycle * 100u) + "ms")
                if cycleNs > 0L then
                    later g i cycleNs (fun () -> g.Put(status, 0u)))

// ---------------------------------------------------------------- backlight

/// BXT_BLC_PWM_CTL/FREQ/DUTY for controllers 1 and 2.
let BLC_CTL (c: int) = 0xC8250 + 0x100 * c
let BLC_FREQ (c: int) = 0xC8254 + 0x100 * c
let BLC_DUTY (c: int) = 0xC8258 + 0x100 * c
let BLC_PWM_ENABLE = 1u <<< 31
let BLC_PWM_POLARITY = 1u <<< 29

let blcController (reg: int) =
    if reg >= 0xC8250 && reg <= 0xC8258 then Some 0
    elif reg >= 0xC8350 && reg <= 0xC8358 then Some 1
    else None

/// Effective state of a backlight PWM (also logged on every change):
///   [vfio-fakegpu] i915 backlight controller=C pwm=on|off duty=D/F (P%)
let blcWrite (g: Gpu) (c: int) (reg: int) (v: uint32) =
    g.Put(reg, v)
    let ctl = g.U32(BLC_CTL c)
    // Sunrise Point packs period and duty into BLC_PWM_PCH_CTL2.
    let period = g.U32(BLC_FREQ c)
    let freq, duty =
        if g.Desc.DisplayVer = 9 then period >>> 16, period &&& 0xFFFFu
        else period, g.U32(BLC_DUTY c)
    let enabled = ctl &&& BLC_PWM_ENABLE <> 0u
    if g.Opts.HwLint && enabled then
        if freq = 0u then
            Lint.report g "backlight_pwm_no_period" reg ("BLC_PWM controller " + string c + " enabled with FREQ=0")
        elif duty > freq then
            Lint.report g "backlight_duty_over_period" reg
                ("BLC_PWM controller " + string c + " duty " + string duty + " > period " + string freq)
        if not (g.U32(ppStatus c) &&& PP_ON <> 0u) && g.Desc.Laptop then
            Lint.report g "backlight_pwm_panel_off" reg
                ("BLC_PWM controller " + string c + " enabled while the panel is powered down (PP_STATUS 0x"
                 + (g.U32(ppStatus c)).ToString("x8") + ")")
    let key = (ctl &&& (BLC_PWM_ENABLE ||| BLC_PWM_POLARITY), freq, duty)
    if key <> g.BlcLogged.[c] then
        g.BlcLogged.[c] <- key
        let pct = if freq = 0u then 0.0 else 100.0 * float duty / float freq
        g.Log("[vfio-fakegpu] i915 backlight controller=" + string c
              + " pwm=" + (if enabled then "on" else "off")
              + (if ctl &&& BLC_PWM_POLARITY <> 0u then " active-low" else "")
              + " duty=" + string duty + "/" + string freq
              + " (" + pct.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%)")
