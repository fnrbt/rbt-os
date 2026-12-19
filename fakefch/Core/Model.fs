/// AMD FCH platform composition for a Ryzen laptop (Raven/Picasso and
/// Renoir/Cezanne FCH): the GPIO controller (AMDI0030), DesignWare I2C
/// controllers (AMDI0010) and an I2C-HID precision touchpad whose interrupt
/// is an AMD GPIO pad, the way laptop firmware wires it.  Hosted by QEMU's
/// `fsc-platform-model` (no PCI function); every register block is a fixed
/// MMIO window at its FCH address.
///
///   --gpio-base 0xfed81500   GPIO bank (window 0x400 = 256 pin slots)
///   --i2c-base 0xfedc2000    I2C controller 0; controller k at base + k * 0x1000
///   --i2c-count 2            number of AMDI0010 controllers (1..4)
///   --tp-bus 1               controller the touchpad sits on (-1 = none)
///   --tp-pin 9               GPIO pin of the touchpad interrupt (level, active low)
///   --hid-addr 0x2c --hid-ids 06cb:7e7e:0100 --max-contacts 5 --reset-ms 15
///   --gesture FILE           gesture script (fakehid Gesture.fs format)
///   --irq-lines separate|shared   separate (default, as real boards): GPIO
///                            line 0, I2C k line k+1 (aux-gsiN, at most 3 I2C);
///                            shared: debug stopgap, every block wire-ORed on line 0
///   --dw-fifo 32 --dw-clock 150000000 --dw-version 0x3132302a
///   --pmc none|picasso|cezanne   SMU mailbox + SMN behind the root complex
///                            (AmdPmc.fs); needs QEMU's mch.x-alt-id (draft 10)
///   --pmc-base 0xfed00000 --smu-metrics 0xfed70000 --smu-version 0x00402d00
///   --harness-port 0xef0     harness I/O port (2 bytes): +0 write 1 switches
///                            00:00.0 to the AMD root complex (from the PEP
///                            device's _INI), +1 = LPS0 _DSM function the
///                            guest ran (logged; ordering checked)
///
/// Facts and choices: the 150 MHz I2C input clock is what Linux's acpi_apd
/// registers for AMDI0010 (drivers/acpi/acpi_apd.c wt_i2c_desc).  The FIFO
/// depth (32) and IC_COMP_VERSION are not documented publicly for the FCH
/// [unverified]; Linux reads both from the registers and has no AMDI0010
/// override.  No DMA handshake on the FCH I2C (HAS_DMA = 0) [unverified].
namespace FakeFch

open System
open System.IO
open FakeHid

type FchOptions =
    { GpioBase: uint64
      I2cBase: uint64
      I2cCount: int
      TpBus: int
      TpPin: int
      HidAddr: int
      HidVendor: uint16
      HidProduct: uint16
      HidVersion: uint16
      MaxContacts: int
      ResetMs: float
      GestureFile: string option
      RdescFile: string option
      SeparateIrqs: bool
      DwFifo: int
      DwClock: int64
      DwVersion: uint32
      Pmc: PmcOptions option
      HarnessPort: uint16 }

module FchOptions =
    let defaults =
        { GpioBase = 0xfed81500UL
          I2cBase = 0xfedc2000UL
          I2cCount = 2
          TpBus = 1
          TpPin = 9
          HidAddr = 0x2c
          HidVendor = 0x06cbus
          HidProduct = 0x7e7eus
          HidVersion = 0x0100us
          MaxContacts = 5
          ResetMs = 15.0
          GestureFile = None
          RdescFile = None
          SeparateIrqs = true
          DwFifo = 32
          DwClock = 150_000_000L
          DwVersion = 0x3132302Au
          Pmc = None
          HarnessPort = 0x0ef0us }

    let private num (s: string) =
        if s.StartsWith "0x" then Convert.ToInt64(s.Substring 2, 16) else int64 s

    let parse (argv: string[]) =
        let mutable o = defaults
        let mutable i = 0
        let next () =
            i <- i + 1
            if i >= argv.Length then failwith ("missing value for " + argv.[i - 1])
            argv.[i]
        while i < argv.Length do
            match argv.[i] with
            | "--gpio-base" -> o <- { o with GpioBase = uint64 (num (next ())) }
            | "--i2c-base" -> o <- { o with I2cBase = uint64 (num (next ())) }
            | "--i2c-count" ->
                let n = int (num (next ()))
                if n < 1 || n > 4 then failwith "--i2c-count takes 1..4"
                o <- { o with I2cCount = n }
            | "--tp-bus" -> o <- { o with TpBus = int (num (next ())) }
            | "--tp-pin" -> o <- { o with TpPin = int (num (next ())) }
            | "--hid-addr" -> o <- { o with HidAddr = int (num (next ())) }
            | "--hid-ids" ->
                let p = (next ()).Split(':') |> Array.map (fun s -> Convert.ToUInt16(s, 16))
                o <- { o with HidVendor = p.[0]; HidProduct = p.[1]; HidVersion = (if p.Length > 2 then p.[2] else o.HidVersion) }
            | "--max-contacts" -> o <- { o with MaxContacts = int (num (next ())) }
            | "--reset-ms" -> o <- { o with ResetMs = float (next ()) }
            | "--gesture" -> o <- { o with GestureFile = Some(next ()) }
            | "--rdesc" -> o <- { o with RdescFile = Some(next ()) }
            | "--irq-lines" ->
                match next () with
                | "shared" -> o <- { o with SeparateIrqs = false }
                | "separate" -> o <- { o with SeparateIrqs = true }
                | _ -> failwith "--irq-lines takes shared or separate"
            | "--dw-fifo" -> o <- { o with DwFifo = int (num (next ())) }
            | "--dw-clock" -> o <- { o with DwClock = num (next ()) }
            | "--dw-version" -> o <- { o with DwVersion = uint32 (num (next ())) }
            | "--pmc" ->
                match next () with
                | "none" -> o <- { o with Pmc = None }
                | "picasso" -> o <- { o with Pmc = Some(PmcOptions.defaults Picasso) }
                | "cezanne" -> o <- { o with Pmc = Some(PmcOptions.defaults Cezanne) }
                | _ -> failwith "--pmc takes none, picasso or cezanne"
            | "--pmc-base" | "--smu-metrics" | "--smu-version" as f ->
                let v = num (next ())
                match o.Pmc with
                | None -> failwith (f + " needs --pmc first")
                | Some p ->
                    let p =
                        match f with
                        | "--pmc-base" ->
                            if v &&& 0xfffffL <> 0L then failwith "--pmc-base must be 1 MiB aligned"
                            { p with Base = uint64 v }
                        | "--smu-metrics" -> { p with MetricsAddr = uint64 v }
                        | _ -> { p with SmuVersion = uint32 v }
                    o <- { o with Pmc = Some p }
            | "--harness-port" -> o <- { o with HarnessPort = uint16 (num (next ())) }
            | a -> failwith ("unknown model flag " + a)
            i <- i + 1
        if o.TpBus >= o.I2cCount then failwith "--tp-bus must be below --i2c-count (or -1)"
        if o.SeparateIrqs && o.I2cCount > 3 then failwith "--irq-lines separate has 4 aux lines: at most 3 I2C controllers"
        o

/// IC_COMP_PARAM_1 for a 32-bit APB DW_apb_i2c with encoded parameters,
/// interrupt per source, fast-mode-plus max speed, no DMA.
module AmdDw =
    let compParam1 (fifo: int) =
        let d = uint32 (fifo - 1) &&& 0xffu
        (d <<< 16) ||| (d <<< 8) ||| 0x80u (* ADD_ENCODED_PARAMS *) ||| 0x20u (* INTR_IO *)
        ||| (2u <<< 2) (* MAX_SPEED_MODE fast *) ||| 2u (* APB 32-bit *)

/// `line k` = aux interrupt line k of the platform device.
type FchModel(opts: FchOptions, clock: IClock, line: int -> IIrqLine, log: Logger) =
    let pins = 0x400 / 4
    // Wire-OR of every block that shares a line: a line is asserted while any
    // of its sources is.
    let lineState = Collections.Generic.Dictionary<int, bool[]>()
    let source (ln: int) (slot: int) (nslots: int) =
        let out = line ln
        if not (lineState.ContainsKey ln) then lineState.[ln] <- Array.zeroCreate nslots
        IrqLine.ofFn (fun l ->
            let s = lineState.[ln]
            let before = Array.exists id s
            s.[slot] <- l
            let after = Array.exists id s
            if before <> after then out.Set after)
    let nsrc = 1 + opts.I2cCount
    let gpioIrq = if opts.SeparateIrqs then source 0 0 1 else source 0 0 nsrc
    let gpio = AmdGpio(pins, clock, gpioIrq, (fun s -> log s))
    do
        // Firmware's touchpad pad: GPIO input, pull-up, detection left to the
        // OS (pinctrl-amd programs trigger type and enable from GpioInt).
        if opts.TpBus >= 0 then gpio.SetDefault(opts.TpPin, 1u <<< 20)
    let dwCfg =
        { FifoDepth = opts.DwFifo; ClockHz = opts.DwClock; CompVersion = opts.DwVersion
          CompParam1 = AmdDw.compParam1 opts.DwFifo }
    let buses = Array.init opts.I2cCount (fun _ -> I2cBus())
    let i2c =
        Array.init opts.I2cCount (fun k ->
            let irq = if opts.SeparateIrqs then source (k + 1) 0 1 else source 0 (k + 1) nsrc
            DwI2c(dwCfg, buses.[k], clock, irq, (fun s -> log ($"i2c{k}: " + s))))
    let script = opts.GestureFile |> Option.map Gesture.load
    let ptp, hid =
        if opts.TpBus < 0 then None, None
        else
            let rdesc =
                match opts.RdescFile with
                | Some f -> HidDesc.ofHex (File.ReadAllText f)
                | None -> HidDesc.ofHex PtpData.xps9360Rdesc
            let ptp =
                PtpTouchpad(
                    { Rdesc = rdesc; VendorId = opts.HidVendor; ProductId = opts.HidProduct; VersionId = opts.HidVersion
                      MaxContacts = opts.MaxContacts; PadType = 0; Blob = HidDesc.ofHex PtpData.thqaBlob; Script = script },
                    clock, (fun s -> log ("ptp: " + s)))
            let hid =
                I2cHidDevice(
                    { Address = opts.HidAddr; Name = $"i2c-hid@{opts.HidAddr:x2}"
                      Regs = { HidDesc = 0x20us; ReportDesc = 0x21us; Input = 0x24us; Output = 0x25us; Command = 0x22us; Data = 0x23us }
                      ResetDelayNs = int64 (opts.ResetMs * 1e6); QueueDepth = 16 },
                    ptp, clock, gpio.PadLine(opts.TpPin, true), log)
            buses.[opts.TpBus].Attach hid
            Some ptp, Some hid
    do
        let irqMode = if opts.SeparateIrqs then "separate" else "shared"
        let tp = if opts.TpBus >= 0 then $"i2c{opts.TpBus}@0x{opts.HidAddr:x2} gpio{opts.TpPin}" else "none"
        log ($"fakefch: AMD GPIO @0x{opts.GpioBase:x} ({pins} slots), {opts.I2cCount} x AMDI0010 @0x{opts.I2cBase:x} "
             + $"fifo={opts.DwFifo} clk={opts.DwClock} irq-lines={irqMode} touchpad={tp}")

    let pmc = opts.Pmc |> Option.map (fun p -> AmdPmc(p, clock, log))
    let nI2c = opts.I2cCount
    let auxIo = if pmc.IsSome then [| opts.HarnessPort, 2us |] else [||]
    let auxMmio =
        let windows = Array.zeroCreate (1 + nI2c + (if pmc.IsSome then 3 else 0))
        windows.[0] <- opts.GpioBase, 0x400UL
        for k in 0 .. nI2c - 1 do
            windows.[k + 1] <- opts.I2cBase + uint64 k * 0x1000UL, 0x1000UL
        match opts.Pmc with
        | Some o ->
            windows.[nI2c + 1] <- o.Base + 0x10000UL, 0x1000UL
            windows.[nI2c + 2] <- o.MetricsAddr, 0x1000UL
            windows.[nI2c + 3] <- o.SscBase, 0x100UL
        | None -> ()
        windows
    let mutable hostBridge = false
    let mutable lps0Entries = 0
    let mutable lps0Exits = 0
    let mutable harnessLint = 0
    let hlint (s: string) =
        harnessLint <- harnessLint + 1
        log ("HWLINT fch: " + s)
    do
        match pmc with
        | Some p ->
            let o = p.Options
            log ($"fakefch: PMC {PmcOptions.name o.Profile} root 1022:{PmcOptions.rootDeviceId o.Profile:x4} {PmcOptions.acpiHid o.Profile} "
                 + $"mailbox @0x{o.Base + 0x10000UL:x} smu-log @0x{o.MetricsAddr:x} ssc @0x{o.SscBase:x} harness port 0x{opts.HarnessPort:x}")
        | None -> ()

    /// Set by the native host: switch PCI 00:00.0 to the alternate (AMD root
    /// complex) identity (fsc_host_ext.host_bridge_switch); returns 0 on success.
    member val HostBridgeSwitch : (bool -> int) = (fun _ -> -1) with get, set

    member _.Pmc = pmc
    member _.AuxIo = auxIo

    member _.IoRead(i: int, off: int) : byte =
        if i = 0 && off = 0 then (if hostBridge then 1uy else 0uy) else 0uy

    member this.IoWrite(i: int, off: int, v: byte) =
        if i <> 0 then ()
        elif off = 0 then
            let on = v <> 0uy
            let r = this.HostBridgeSwitch on
            if r = 0 then hostBridge <- on
            log ($"fakefch: host bridge switch {on} -> {r}")
            if r <> 0 then hlint "host bridge switch refused (is mch.x-alt-model this device?)"
        elif off = 1 then
            let armed = match pmc with Some p -> p.Armed | None -> false
            match int v with
            | 4 -> log "lps0: screen off"
            | 5 -> log "lps0: screen on"
            | 2 ->
                lps0Entries <- lps0Entries + 1
                if armed then hlint "LPS0 entry _DSM after the SMU OS hint (Linux runs it before)"
                log ($"lps0: entry {lps0Entries}")
            | 3 ->
                lps0Exits <- lps0Exits + 1
                if armed then hlint "LPS0 exit _DSM while the SMU is still armed (Linux restores amd_pmc first)"
                log ($"lps0: exit {lps0Exits}")
            | f -> log ($"lps0: function {f}")

    member _.HostCfgRead(off: int, len: int) =
        match pmc with Some p -> p.HostCfgRead(off, len) | None -> 0u
    member _.HostCfgWrite(off: int, len: int, v: uint32) =
        match pmc with Some p -> p.HostCfgWrite(off, len, v) | None -> ()

    member _.Gpio = gpio
    member _.I2c = i2c
    member _.Hid = hid
    member _.Ptp = ptp

    /// Window 0 = GPIO bank, windows 1.. = I2C controllers.
    /// Window 1 + I2cCount.. = PMC mailbox, SMU log, FCH S0i3 timestamps.
    member _.AuxMmio = auxMmio

    member private _.Reg32Read(i: int, a: int) =
        if i = 0 then gpio.Read a
        elif i = nI2c + 1 then pmc.Value.MboxRead a
        elif i = nI2c + 3 then pmc.Value.SscRead a
        elif a < 0x100 then i2c.[i - 1].Read a
        else 0u   // rest of the 4 KiB controller window: reserved

    member private _.Reg32Write(i: int, a: int, v: uint32) =
        if i = 0 then gpio.Write(a, v)
        elif i = nI2c + 1 then pmc.Value.MboxWrite(a, v)
        elif i = nI2c + 3 then log ($"HWLINT fch: write 0x{v:x8} to read-only S0i3 timestamp +0x{a:x}")
        elif a < 0x100 then i2c.[i - 1].Write(a, v)
        else log ($"HWLINT fch: write 0x{v:x8} to reserved i2c{i - 1}+0x{a:x}")

    member this.AuxRead(i: int, off: uint64, buf: byte[]) =
      if pmc.IsSome && i = nI2c + 2 then pmc.Value.MetricsRead(int off, buf)
      else
        let a = int off &&& ~~~3
        if (int off &&& 3) + buf.Length > 4 then
            log ($"HWLINT fch: {buf.Length}-byte read crossing a register at window {i}+0x{off:x}")
        let v = this.Reg32Read(i, a)
        for k in 0 .. buf.Length - 1 do buf.[k] <- byte (v >>> (8 * ((int off - a + k) &&& 3)))

    member this.AuxWrite(i: int, off: uint64, buf: byte[]) =
      if pmc.IsSome && i = nI2c + 2 then pmc.Value.MetricsWrite(int off, buf)
      else
        let a = int off &&& ~~~3
        let k0 = int off - a
        let mutable v = 0u
        if k0 <> 0 || buf.Length <> 4 then
            log ($"HWLINT fch: {buf.Length}-byte write at window {i}+0x{off:x} (registers are 32-bit)")
            v <- this.Reg32Read(i, a)
        for k in 0 .. min (buf.Length - 1) (3 - k0) do
            let sh = 8 * (k0 + k)
            v <- (v &&& ~~~(0xffu <<< sh)) ||| (uint32 buf.[k] <<< sh)
        this.Reg32Write(i, a, v)

    member _.Reset() =
        gpio.Reset()
        for d in i2c do d.Reset()
        match pmc with Some p -> p.Reset() | None -> ()
        hostBridge <- false
        match hid with
        | Some h -> h.PowerOn()
        | None -> ()

    member _.Lint =
        gpio.Stats.Lint + (i2c |> Array.sumBy (fun d -> d.Stats.Lint)) + harnessLint
        + (match pmc with Some p -> p.Stats.Lint | None -> 0)

    member this.Summary() =
        let g = gpio.Stats
        let dws =
            i2c |> Array.mapi (fun k d -> $" i2c{k}: transactions={d.Stats.Transactions} bytes={d.Stats.Bytes} aborts={d.Stats.Aborts}")
            |> String.concat ""
        let hs =
            match hid with
            | Some h ->
                let s = h.Stats
                $" hid: resets={s.Resets} input_reads={s.InputReads} queued={s.ReportsQueued} dropped={s.ReportsDropped} power_on={s.SetPowerOn} power_sleep={s.SetPowerSleep} errors={s.Errors}"
            | None -> ""
        let ps =
            match ptp with
            | Some p -> $" ptp: input_mode={p.InputMode} frames_sent={p.FramesSent}"
            | None -> ""
        let pm =
            match pmc with
            | Some p ->
                let s = p.Stats
                $" pmc: hostbridge={hostBridge} messages={s.Messages} unknown={s.Unknown} hints={s.Hints} cycles={s.Cycles} last_us={s.LastResidencyUs} dumps={s.Dumps} stb={s.StbWrites} lps0={lps0Entries}/{lps0Exits}"
            | None -> ""
        $"gpio: events={g.Events} interrupts={g.Interrupts} eois={g.Eois} irq={gpio.Level}{dws}{hs}{ps}{pm} lint={this.Lint}"

    member this.Passed =
        let scriptOk =
            match script, ptp with
            | Some s, Some p -> p.FramesSent = s.Frames.Length
            | _ -> true
        this.Lint = 0 && scriptOk && (match hid with Some h -> h.Stats.Errors = 0 | None -> true)
