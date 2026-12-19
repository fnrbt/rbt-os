namespace FakeFch

open System
open FakeHid

/// AMD FCH GPIO controller ("GPIO bank" at FCH ACPI MMIO + 0x1500, ACPI
/// AMDI0030 / AMD0030), as driven by Linux pinctrl-amd and described in the
/// Family 17h PPRs (Raven/Picasso, Renoir/Cezanne).
///
/// One 32-bit register per pin at pin * 4 (window 0x400 = 256 slots; Linux
/// uses 0..183 minus 63).  Pin register bits:
///    3:0  DebounceTmrOut          4  DebounceTmrOutUnit (0: 61 us, 1: 244 us)
///    6:5  DebounceCntrl (0 none, 1 preserve low glitch, 2 preserve high
///         glitch, 3 remove glitch)   7  DebounceTmrLarge (61 us -> 15.6 ms,
///         244 us -> 62.5 ms)
///      8  LevelTrig (0 edge, 1 level)     10:9  ActiveLevel (0 high/rising,
///         1 low/falling, 2 both edges)
///     11  InterruptEnable (detection)       12  InterruptMask (1 = deliver)
///  15:13  WakeCntrl S0i3 / S3 / S4          16  PinSts (pad level, RO)
///  18:17  DrvStrengthSel   20 PullUpEnable   21 PullDownEnable
///     22  OutputValue      23 OutputEnable
///     24  SwCntrlIn        25 SwCntrlEn      27 WakeCntrlZ
///     28  InterruptSts (W1C)                 29 WakeSts (W1C)
/// Slot 63 (0xfc) is WAKE_INT_MASTER: bit 29 EOI (write 1, reads 0),
/// bit 15 internal GPIO0 debounce, other bits plain storage.
/// 0x2f8/0x2fc WAKE_INT_STATUS 0/1 (RO): bit k = any of pins 4k..4k+3 has
/// InterruptSts & InterruptMask, or WakeSts.
///
/// The controller's interrupt output (IRQ 7 on real boards; here the
/// platform model's aux line) is a level: asserted while any WAKE_INT_STATUS
/// bit is set.  An EOI write drops it for one evaluation, so a source still
/// pending re-asserts it (a new edge on the IOAPIC).
///
/// Edge detection latches InterruptSts on the configured edge of the
/// debounced level.  Level detection sets InterruptSts while the level is
/// active; a W1C while still active re-latches at once.
module AmdGpioBits =
    let DB_TMR_OUT_MASK = 0xfu
    let DB_TMR_OUT_UNIT = 1u <<< 4
    let DB_CNTRL_SHIFT = 5
    let DB_TMR_LARGE = 1u <<< 7
    let LEVEL_TRIG = 1u <<< 8
    let ACTIVE_LEVEL_SHIFT = 9
    let INTERRUPT_ENABLE = 1u <<< 11
    let INTERRUPT_MASK = 1u <<< 12
    let WAKE_S0I3 = 1u <<< 13
    let WAKE_S3 = 1u <<< 14
    let WAKE_S4 = 1u <<< 15
    let PIN_STS = 1u <<< 16
    let OUTPUT_VALUE = 1u <<< 22
    let OUTPUT_ENABLE = 1u <<< 23
    let SW_CNTRL_IN = 1u <<< 24
    let SW_CNTRL_EN = 1u <<< 25
    let INTERRUPT_STS = 1u <<< 28
    let WAKE_STS = 1u <<< 29
    let W1C = INTERRUPT_STS ||| WAKE_STS
    /// Bits a write can change: everything except PinSts, the W1C status
    /// bits and the reserved 19, 26, 30, 31.
    let RW = 0x0bfbffffu &&& ~~~PIN_STS
    let MASTER = 0xfc
    let EOI = 1u <<< 29
    let STATUS0 = 0x2f8
    let STATUS1 = 0x2fc

type AmdGpioStats =
    { mutable Events: int
      mutable Interrupts: int
      mutable Eois: int
      mutable Lint: int }

/// `pins`: number of register slots (window size / 4).  `irq`: the
/// controller's shared interrupt output.
type AmdGpio(pins: int, clock: IClock, irq: IIrqLine, log: Logger) =
    let regs = Array.zeroCreate<uint32> pins
    let defaults = Array.zeroCreate<uint32> pins
    let external = Array.create pins true          // pad level driven from outside (pull-up idle high)
    let level = Array.create pins true             // debounced level seen by the detector (PinSts)
    let pendingDb : IDisposable[] = Array.zeroCreate pins
    let mutable master = 0u
    let mutable irqOut = false
    let stats = { Events = 0; Interrupts = 0; Eois = 0; Lint = 0 }
    let lint (msg: string) =
        stats.Lint <- stats.Lint + 1
        log ("HWLINT amd-gpio: " + msg)
    let isPinSlot i = i <> 63 && i <> AmdGpioBits.STATUS0 / 4 && i <> AmdGpioBits.STATUS1 / 4

    /// Pad level: the output driver wins when enabled, else the external source.
    let padLevel i =
        let r = regs.[i]
        if r &&& AmdGpioBits.OUTPUT_ENABLE <> 0u then r &&& AmdGpioBits.OUTPUT_VALUE <> 0u
        else external.[i]

    let pending i =
        let r = regs.[i]
        (r &&& AmdGpioBits.INTERRUPT_STS <> 0u && r &&& AmdGpioBits.INTERRUPT_MASK <> 0u)
        || r &&& AmdGpioBits.WAKE_STS <> 0u

    let statusWord (half: int) =
        let mutable v = 0u
        for b in 0 .. 31 do
            let k = half * 32 + b
            let mutable any = false
            for j in 0 .. 3 do
                let p = 4 * k + j
                if p < pins && isPinSlot p && pending p then any <- true
            if any then v <- v ||| (1u <<< b)
        v

    let update () =
        let want = statusWord 0 <> 0u || statusWord 1 <> 0u
        if want <> irqOut then
            irqOut <- want
            if want then stats.Interrupts <- stats.Interrupts + 1
            irq.Set want

    let activeLevel i = (regs.[i] >>> AmdGpioBits.ACTIVE_LEVEL_SHIFT) &&& 3u

    /// Level-triggered sources keep InterruptSts set while active.
    let relatchLevel i =
        let r = regs.[i]
        if r &&& AmdGpioBits.INTERRUPT_ENABLE <> 0u && r &&& AmdGpioBits.LEVEL_TRIG <> 0u then
            let active =
                match activeLevel i with
                | 0u -> level.[i]
                | 1u -> not level.[i]
                | _ -> false
            if active && r &&& AmdGpioBits.INTERRUPT_STS = 0u then
                regs.[i] <- r ||| AmdGpioBits.INTERRUPT_STS
                stats.Events <- stats.Events + 1

    /// The debounced level changed from `old` to `now`.
    let detect i (old: bool) (now: bool) =
        let r = regs.[i]
        if r &&& AmdGpioBits.INTERRUPT_ENABLE <> 0u then
            if r &&& AmdGpioBits.LEVEL_TRIG = 0u then
                let fire =
                    match activeLevel i with
                    | 0u -> now && not old
                    | 1u -> old && not now
                    | 2u -> true
                    | _ -> false
                if fire then
                    regs.[i] <- regs.[i] ||| AmdGpioBits.INTERRUPT_STS
                    stats.Events <- stats.Events + 1
            else relatchLevel i

    let debounceNs i (rising: bool) =
        let r = regs.[i]
        let n = int64 (r &&& AmdGpioBits.DB_TMR_OUT_MASK)
        let cntrl = (r >>> AmdGpioBits.DB_CNTRL_SHIFT) &&& 3u
        // which transitions are filtered: 1 preserve low glitch -> filter rising
        // (a short high pulse is removed), 2 preserve high glitch -> filter falling,
        // 3 remove glitch -> both.  (pinctrl-amd: 1 = "preserve low glitch".)
        let filtered =
            match cntrl with
            | 1u -> rising
            | 2u -> not rising
            | 3u -> true
            | _ -> false
        if not filtered || n = 0L then 0L
        else
            let unitNs =
                match r &&& AmdGpioBits.DB_TMR_LARGE <> 0u, r &&& AmdGpioBits.DB_TMR_OUT_UNIT <> 0u with
                | false, false -> 61_000L
                | false, true -> 244_000L
                | true, false -> 15_600_000L
                | true, true -> 62_500_000L
            n * unitNs

    let setPinSts i =
        regs.[i] <- if level.[i] then regs.[i] ||| AmdGpioBits.PIN_STS else regs.[i] &&& ~~~AmdGpioBits.PIN_STS

    /// Re-evaluate pin i's pad level through its debounce filter.
    let rec sample i =
        let now = padLevel i
        if now <> level.[i] then
            let d = debounceNs i now
            if d = 0L then
                if not (isNull pendingDb.[i]) then
                    pendingDb.[i].Dispose()
                    pendingDb.[i] <- null
                let old = level.[i]
                level.[i] <- now
                setPinSts i
                detect i old now
                update ()
            elif isNull pendingDb.[i] then
                pendingDb.[i] <-
                    clock.Schedule(clock.NowNs() + d, fun () ->
                        pendingDb.[i] <- null
                        // stable for the whole debounce time?
                        if padLevel i <> level.[i] then
                            let old = level.[i]
                            level.[i] <- not old
                            setPinSts i
                            detect i old level.[i]
                            update ())
        else
            // a glitch shorter than the debounce time is dropped
            if not (isNull pendingDb.[i]) then
                pendingDb.[i].Dispose()
                pendingDb.[i] <- null

    member _.Stats = stats
    member _.Level = irqOut
    member _.Pins = pins

    /// Firmware's pad setup (applied at reset), e.g. a touchpad interrupt pad.
    member _.SetDefault(pin: int, v: uint32) = defaults.[pin] <- v &&& (AmdGpioBits.RW)

    /// Drive pin `pin` from an external source: `high` = electrical level.
    member _.SetInput(pin: int, high: bool) =
        if pin >= 0 && pin < pins && external.[pin] <> high then
            external.[pin] <- high
            sample pin

    /// An interrupt wire from a device into `pin`: asserted = active.
    member this.PadLine(pin: int, activeLow: bool) =
        IrqLine.ofFn (fun asserted -> this.SetInput(pin, (asserted <> activeLow)))

    member _.PinReg(pin: int) = regs.[pin]

    member _.Reset() =
        for i in 0 .. pins - 1 do
            if not (isNull pendingDb.[i]) then
                pendingDb.[i].Dispose()
                pendingDb.[i] <- null
            regs.[i] <- if isPinSlot i then defaults.[i] else 0u
            level.[i] <- padLevel i
            setPinSts i
        master <- 0u
        irqOut <- false
        irq.Set false

    member _.Read(off: int) : uint32 =
        if off &&& 3 <> 0 || off < 0 || off >= pins * 4 then
            lint $"read at 0x{off:x}"
            0u
        elif off = AmdGpioBits.MASTER then master
        elif off = AmdGpioBits.STATUS0 then statusWord 0
        elif off = AmdGpioBits.STATUS1 then statusWord 1
        else regs.[off / 4]

    member _.Write(off: int, v: uint32) =
        if off &&& 3 <> 0 || off < 0 || off >= pins * 4 then lint $"write at 0x{off:x}"
        elif off = AmdGpioBits.MASTER then
            master <- v &&& ~~~AmdGpioBits.EOI
            if v &&& AmdGpioBits.EOI <> 0u then
                stats.Eois <- stats.Eois + 1
                // EOI: the output drops, and comes back if anything is still pending
                if irqOut then
                    irqOut <- false
                    irq.Set false
                update ()
        elif off = AmdGpioBits.STATUS0 || off = AmdGpioBits.STATUS1 then
            lint $"write 0x{v:x8} to read-only WAKE_INT_STATUS 0x{off:x}"
        else
            let i = off / 4
            let old = regs.[i]
            let cleared = old &&& ~~~(v &&& AmdGpioBits.W1C)
            regs.[i] <- (cleared &&& (AmdGpioBits.W1C ||| AmdGpioBits.PIN_STS)) ||| (v &&& AmdGpioBits.RW)
            // detection newly enabled with the level already active (level type)
            relatchLevel i
            // output enable / value changes move the pad
            if (old ^^^ regs.[i]) &&& (AmdGpioBits.OUTPUT_ENABLE ||| AmdGpioBits.OUTPUT_VALUE) <> 0u then sample i
            update ()
