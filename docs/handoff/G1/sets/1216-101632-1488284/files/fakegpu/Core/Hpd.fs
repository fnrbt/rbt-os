/// Hot-plug detection, as the ADP PCH (ICP-style, i915 icp_irq_handler) and
/// the gen11+ north display (Type-C DP-alt / TBT, gen11_hpd_irq_handler)
/// implement it:
///
/// - live status: the pin's ISR bit (SDEISR 0xC4000 / GEN11_DE_HPD_ISR
///   0x44470) follows the HPD line, i.e. whether a sink is plugged;
/// - hot-plug control (SHOTPLUG_CTL_DDI 0xC4030, SHOTPLUG_CTL_TC 0xC4034,
///   GEN11_TBT_HOTPLUG_CTL 0x44030, GEN11_TC_HOTPLUG_CTL 0x44038): 4 bits
///   per pin, bit 3 = detection enable, bits 1:0 = sticky status (1 short,
///   2 long), write-1-to-clear;
/// - a pulse is detected only with the pin's detection enabled; it latches
///   the status bits and the pin's ISR bit into the IIR unless the IMR masks
///   it, and the interrupt propagates (IIR & IER -> DISPLAY_INT_CTL -> MSTR);
/// - timing: the line must stay low longer than the HPD filter
///   (SHPD_FILTER_CNT, 250 us as i915 programs it) to count; an unplug is a
///   long pulse once the filter expires, a plug is a long pulse after a 2 ms
///   debounce, a DP IRQ_HPD is a 1 ms low pulse (short).
module FakeGpu.Hpd

open FakeGpu.Regs

let SHOTPLUG_CTL_DDI = 0xC4030
let SHOTPLUG_CTL_TC = 0xC4034
let SHPD_FILTER_CNT = 0xC4038
let GEN11_TBT_HOTPLUG_CTL = 0x44030
let GEN11_TC_HOTPLUG_CTL = 0x44038
let private STATUS_MASK = 0x33333333u

/// A hot-plug pin: interrupt registers, ISR bit, control register and the
/// pin's nibble in it.
type Pin =
    { Isr: int; Imr: int; Iir: int; Bit: uint32; Ctl: int; Shift: int; Name: string }

let private south bit ctl shift name = { Isr = 0xC4000; Imr = 0xC4004; Iir = 0xC4008; Bit = bit; Ctl = ctl; Shift = shift; Name = name }
let private north bit ctl shift name = { Isr = 0x44470; Imr = 0x44474; Iir = 0x44478; Bit = bit; Ctl = ctl; Shift = shift; Name = name }

/// The external sink's pin (None if the platform/port has none we model).
let extPin (g: Gpu) =
    if g.ExtTc = 0 then
        let e = g.Desc.Ext                                  // ADL-S DDI TC3, ADL-P DDI B
        Some(south e.SdeBit e.HpdCtl e.HpdShift e.HpdName)
    else
        let n = g.ExtTc
        match g.Opts.TcMode with
        | "legacy" -> Some(south (1u <<< (24 + n - 1)) SHOTPLUG_CTL_TC (4 * (n - 1)) ("TC" + string n))
        | "tbt" -> Some(north (1u <<< (n - 1)) GEN11_TBT_HOTPLUG_CTL (4 * (n - 1)) ("TBT" + string n))
        | _ -> Some(north (1u <<< (16 + n - 1)) GEN11_TC_HOTPLUG_CTL (4 * (n - 1)) ("TC" + string n + "-alt"))

let isHotplugCtl (reg: int) =
    reg = SHOTPLUG_CTL_DDI || reg = SHOTPLUG_CTL_TC || reg = GEN11_TBT_HOTPLUG_CTL || reg = GEN11_TC_HOTPLUG_CTL

/// Hot-plug control write: status bits are W1C, the rest R/W.
let ctlWrite (g: Gpu) (reg: int) (v: uint32) =
    let old = g.U32 reg
    g.Put(reg, (v &&& ~~~STATUS_MASK) ||| (old &&& STATUS_MASK &&& ~~~v))

/// Drive the live-status bit from the sink's connection.
let setLive (g: Gpu) (pin: Pin) (live: bool) =
    let v = g.U32 pin.Isr
    g.Put(pin.Isr, if live then v ||| pin.Bit else v &&& ~~~pin.Bit)

let syncLive (g: Gpu) =
    match g.Ext, extPin g with
    | Some k, Some pin -> setLive g pin k.Connected
    | _ -> ()

/// A detected pulse: status bits + IIR latch + interrupt.
let latch (g: Gpu) (pin: Pin) (isLong: bool) =
    let ctl = g.U32 pin.Ctl
    let enabled = (ctl >>> pin.Shift) &&& 8u <> 0u
    let status = if isLong then 2u else 1u
    if enabled then
        g.Put(pin.Ctl, ctl ||| (status <<< pin.Shift))
        if g.U32 pin.Imr &&& pin.Bit = 0u then
            g.Put(pin.Iir, g.U32 pin.Iir ||| pin.Bit)
            Irq.updateLine g
    let kind = if isLong then "long" else "short"
    let note = if enabled then "" else " ignored: detection disabled"
    let ctl, iir, imr, ier = g.U32 pin.Ctl, g.U32 pin.Iir, g.U32 pin.Imr, g.U32(pin.Iir + 4)
    g.Log($"[vfio-fakegpu] i915 hpd {pin.Name} {kind} pulse{note} (ctl 0x{ctl:x8} iir 0x{iir:x8} imr 0x{imr:x8} ier 0x{ier:x8})")

/// HPD filter time (ns): SHPD_FILTER_CNT counts 19.2 MHz ticks? i915 programs
/// 0xF8 (250 us) / 0x1D9 (500 us); we use the documented meaning of those.
let filterNs (g: Gpu) =
    match g.U32 SHPD_FILTER_CNT with
    | 0x1D9u -> 500_000L
    | _ -> 250_000L

let private later (g: Gpu) (dt: int64) (f: unit -> unit) = g.Deferred.Add((g.CurNs + dt, f))

/// Called when a monitor is unplugged (its receiver state, e.g. HDCP, is lost).
let mutable onUnplug : DpSink -> unit = ignore

/// Cable out: the line drops now; a long pulse once the filter expires.
let unplug (g: Gpu) (k: DpSink) =
    onUnplug k
    match extPin g with
    | Some pin ->
        k.Connected <- false
        setLive g pin false
        later g (filterNs g) (fun () -> latch g pin true)
    | None -> k.Connected <- false

/// Cable in: the line rises now; a long pulse after a 2 ms debounce.
let plug (g: Gpu) (k: DpSink) =
    match extPin g with
    | Some pin ->
        k.Connected <- true
        setLive g pin true
        later g 2_000_000L (fun () -> latch g pin true)
    | None -> k.Connected <- true

/// DP IRQ_HPD.  On a real HPD wire (native DDI, legacy Type-C) it is a
/// 0.5-1 ms low pulse, so live status reads low meanwhile (i915 polls up to
/// 4 ms to ride it out).  A DP-alt / TBT Type-C port has no HPD wire: the
/// USB-PD DP Status/Attention VDM carries HPD_State and IRQ_HPD as separate
/// fields and the IOM raises the short-pulse interrupt with the live state
/// left high (i915 intel_tc_port_handles_hpd_glitches: single live read).
let irqHpd (g: Gpu) (k: DpSink) =
    match extPin g with
    | Some pin when k.Connected ->
        let viaIom = g.ExtTc > 0 && g.Opts.TcMode <> "legacy"
        if not viaIom then setLive g pin false
        later g 1_000_000L (fun () ->
            if k.Connected then
                setLive g pin true
                latch g pin false)
    | _ -> ()
