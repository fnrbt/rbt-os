/// Composition: an LPSS I2C controller with a touchpad behind it (an I2C-HID
/// Precision Touchpad, or an ELAN touchpad on the native elan_i2c protocol),
/// configured from CLI-style flags (the in-QEMU device passes its `args=`
/// property through).
///
///   --lpss-device 0x51e8          PCI device ID (default ADL-P I2C0); selects the
///                                 IC input clock and the PCH GPIO flavour:
///                                   9d60..9d65             SPT-LP, 120 MHz, INT344B
///                                   9de8..9deb, 9dc5..9dc6 CNP-LP, 216 MHz, INT34BB
///                                   others                 133 MHz, INTC1055
///   --revision 0x01
///   --subsystem 8086:7270         subsystem vendor:device
///   --no-touchpad                 bare controller (empty bus)
///   --pad ptp|elan                ptp = I2C-HID Precision Touchpad (default);
///                                 elan = ELAN touchpad, native ELAN I2C
///                                 protocol (ElanI2c.fs), address --elan-addr
///   --elan-addr 0x15
///   --hid-addr 0x2c               7-bit I2C address of the touchpad
///   --hid-regs 20,21,24,25,22,23  HID desc, report desc, input, output,
///                                 command, data registers (hex)
///   --hid-ids 06cb:76af:0105      vendor:product:version in the HID descriptor
///   --rdesc FILE                  report descriptor as hex text (default:
///                                 the XPS 13 9360 Synaptics PTP descriptor)
///   --max-contacts 5
///   --reset-ms 15                 RESET -> reset-complete interrupt delay
///   --gesture FILE                gesture script (see Gesture.fs)
///   --irq apic|gpio               touchpad interrupt wiring: apic = straight to
///                                 the aux IOAPIC line (ACPI Interrupt());
///                                 gpio = pad GPP_E7 of an emulated PCH GPIO
///                                 controller (ACPI GpioInt() pin 327 on INTC1055,
///                                 103 on INT344B, 295 on INT34BB), whose
///                                 shared interrupt is the aux line
///   --gpio-base 0xfed50000        GPA of the GPIO community windows (64 KiB each;
///                                 4 on INTC1055, 3 on INT344B/INT34BB)
///   --gpio-lock                   firmware locks the touchpad pad's config
///   --nack-input                  NACK the first input-report read once (I2C-HID
///                                 pad only), to test host recovery
namespace FakeHid

open System
open System.IO

type ModelOptions =
    { LpssDevice: uint16
      Revision: byte
      SubsystemVendor: uint16
      SubsystemId: uint16
      Touchpad: bool
      HidAddr: int
      HidRegs: I2cHidRegisters
      HidVendor: uint16
      HidProduct: uint16
      HidVersion: uint16
      RdescFile: string option
      MaxContacts: int
      ResetMs: float
      GestureFile: string option
      IrqMode: string
      GpioBase: uint64
      GpioLock: bool
      Pad: string
      ElanAddr: int
      NackInput: bool }

module ModelOptions =
    let defaults =
        { LpssDevice = 0x51e8us
          Revision = 0x01uy
          SubsystemVendor = 0x8086us
          SubsystemId = 0x7270us
          Touchpad = true
          HidAddr = 0x2c
          HidRegs = { HidDesc = 0x20us; ReportDesc = 0x21us; Input = 0x24us; Output = 0x25us; Command = 0x22us; Data = 0x23us }
          HidVendor = 0x06cbus
          HidProduct = 0x76afus
          HidVersion = 0x0105us
          RdescFile = None
          MaxContacts = 5
          ResetMs = 15.0
          GestureFile = None
          IrqMode = "apic"
          GpioBase = 0xfed50000UL
          GpioLock = false
          Pad = "ptp"
          ElanAddr = 0x15
          NackInput = false }

    let private num (s: string) =
        if s.StartsWith "0x" then Convert.ToInt64(s.Substring 2, 16) else int64 s

    let parse (argv: string[]) =
        let mutable o = defaults
        let mutable i = 0
        let next () =
            i <- i + 1
            if i >= argv.Length then failwith $"""missing value for {argv.[i - 1]}"""
            argv.[i]
        while i < argv.Length do
            match argv.[i] with
            | "--lpss-device" -> o <- { o with LpssDevice = uint16 (num (next ())) }
            | "--revision" -> o <- { o with Revision = byte (num (next ())) }
            | "--subsystem" ->
                let p = (next ()).Split(':')
                o <- { o with SubsystemVendor = Convert.ToUInt16(p.[0], 16); SubsystemId = Convert.ToUInt16(p.[1], 16) }
            | "--no-touchpad" -> o <- { o with Touchpad = false }
            | "--hid-addr" -> o <- { o with HidAddr = int (num (next ())) }
            | "--hid-regs" ->
                let r = (next ()).Split(',') |> Array.map (fun s -> Convert.ToUInt16(s, 16))
                if r.Length <> 6 then failwith "--hid-regs needs 6 hex registers"
                o <- { o with HidRegs = { HidDesc = r.[0]; ReportDesc = r.[1]; Input = r.[2]; Output = r.[3]; Command = r.[4]; Data = r.[5] } }
            | "--hid-ids" ->
                let p = (next ()).Split(':') |> Array.map (fun s -> Convert.ToUInt16(s, 16))
                o <- { o with HidVendor = p.[0]; HidProduct = p.[1]; HidVersion = (if p.Length > 2 then p.[2] else o.HidVersion) }
            | "--rdesc" -> o <- { o with RdescFile = Some(next ()) }
            | "--max-contacts" -> o <- { o with MaxContacts = int (num (next ())) }
            | "--reset-ms" -> o <- { o with ResetMs = float (next ()) }
            | "--gesture" -> o <- { o with GestureFile = Some(next ()) }
            | "--irq" ->
                let m = next ()
                if m <> "apic" && m <> "gpio" then failwith "--irq takes apic or gpio"
                o <- { o with IrqMode = m }
            | "--gpio-base" -> o <- { o with GpioBase = uint64 (num (next ())) }
            | "--gpio-lock" -> o <- { o with GpioLock = true }
            | "--pad" ->
                let m = next ()
                if m <> "ptp" && m <> "elan" then failwith "--pad takes ptp or elan"
                o <- { o with Pad = m }
            | "--elan-addr" -> o <- { o with ElanAddr = int (num (next ())) }
            | "--nack-input" -> o <- { o with NackInput = true }
            | a -> failwith $"""unknown model flag {a}"""
            i <- i + 1
        o

/// LPSS ADL-P I2C controller defaults: 64-deep FIFOs; COMP_PARAM_1 =
/// TX/RX depth 64, ADD_ENCODED_PARAMS, HAS_DMA, INTR_IO, high-speed capable,
/// 32-bit APB.
module LpssDefaults =
    let dw =
        { FifoDepth = 64
          ClockHz = 133_000_000L
          CompVersion = 0x3132302Au     // "120*"
          CompParam1 = 0x003f3feeu }

    /// IC input clock by PCI device ID (Linux intel-lpss-pci.c: spt_i2c_info
    /// 120 MHz, cnl_i2c_info 216 MHz, bxt_i2c_info 133 MHz).
    let clockHz (deviceId: uint16) =
        match deviceId with
        | d when d >= 0x9d60us && d <= 0x9d65us -> 120_000_000L
        | d when (d >= 0x9de8us && d <= 0x9debus) || d = 0x9dc5us || d = 0x9dc6us -> 216_000_000L
        | _ -> dw.ClockHz

    let dwFor (deviceId: uint16) = { dw with ClockHz = clockHz deviceId }

type FakeHidModel(opts: ModelOptions, clock: IClock, intx: IIrqLine, auxIrq: IIrqLine, log: Logger) =
    let pch = PchGpioLayouts.forLpssDevice opts.LpssDevice
    let gpio =
        if opts.IrqMode <> "gpio" then None
        else
            let g = PchGpio(pch.CommunityLayouts, pch.RevisionId, auxIrq, (fun s -> log s))
            // Firmware's pad setup for the touchpad interrupt: GPIO mode, RX
            // only, level, inverted (active-low line), PLTRST domain, GPIO
            // driver ownership (HOSTSW_OWN=1).  Other pads: native function 1.
            g.Communities.[pch.TouchCommunity].SetDefault(
                pch.TouchPad,
                { Dw0 = 0x80800100u; Dw1 = 0u; HostOwned = true; Locked = opts.GpioLock; LockedTx = opts.GpioLock })
            g.Reset()
            Some g
    let touchIrq =
        match gpio with
        | Some g -> g.PadLine(pch.TouchCommunity, pch.TouchPad, true)
        | None -> auxIrq
    let lpss =
        LpssI2c(
            { VendorId = 0x8086us; DeviceId = opts.LpssDevice; Revision = opts.Revision; ClassCode = 0x0c8000u
              SubsystemVendor = opts.SubsystemVendor; SubsystemId = opts.SubsystemId; Dw = LpssDefaults.dwFor opts.LpssDevice },
            clock, intx, log)
    let script = opts.GestureFile |> Option.map Gesture.load
    let elan =
        if not opts.Touchpad || opts.Pad <> "elan" then None
        else
            let e =
                ElanTouchpad(
                    { ElanDefaults.config with Address = opts.ElanAddr; Name = $"""elan@{opts.ElanAddr:x2}"""; Script = script },
                    clock, touchIrq, (fun s -> log ("elan: " + s)))
            lpss.Bus.Attach e
            Some e
    let ptp, hid =
        if not opts.Touchpad || opts.Pad = "elan" then None, None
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
                    { Address = opts.HidAddr; Name = $"""i2c-hid@{opts.HidAddr:x2}"""; Regs = opts.HidRegs
                      ResetDelayNs = int64 (opts.ResetMs * 1e6); QueueDepth = 16 },
                    ptp, clock, touchIrq, log)
            if opts.NackInput then hid.NackNextInput()
            lpss.Bus.Attach hid
            Some ptp, Some hid
    do
        if opts.Pad = "elan" then
            log ($"""fakehid: LPSS I2C 8086:{opts.LpssDevice:x4} rev {opts.Revision:x2}, touchpad={opts.Touchpad} pad=elan addr=0x{opts.ElanAddr:x2} product=0x{ElanDefaults.config.ProductId:x4} script={(match opts.GestureFile with Some f -> f | None -> "none")}""")
        else
            log ($"""fakehid: LPSS I2C 8086:{opts.LpssDevice:x4} rev {opts.Revision:x2}, touchpad={opts.Touchpad} addr=0x{opts.HidAddr:x2} hid={opts.HidVendor:x4}:{opts.HidProduct:x4} script={(match opts.GestureFile with Some f -> f | None -> "none")}""")
        match hid with
        | Some h ->
            log ($"""fakehid: HID descriptor {(Convert.ToHexString h.HidDescriptorBytes)} (wMaxInputLength={h.MaxInputLength})""")
        | None -> ()

    member _.Lpss = lpss
    member _.Hid = hid
    member _.Ptp = ptp
    member _.Elan = elan
    member _.VendorId = 0x8086us
    member _.DeviceId = opts.LpssDevice
    member _.ClassCode = 0x0c8000u
    member _.Revision = opts.Revision
    member _.Subsystem = (opts.SubsystemVendor, opts.SubsystemId)
    member _.Bar0Size = 0x1000UL

    member _.ConfigRead(off, len) = lpss.ConfigRead(off, len)
    member _.ConfigWrite(off, len, v) = lpss.ConfigWrite(off, len, v)

    /// Byte-buffer BAR access (1/2/4/8 bytes); registers are 32-bit.
    member _.BarRead(off: uint64, buf: byte[]) =
        let mutable i = 0
        while i < buf.Length do
            let a = int off + i
            let aligned = a &&& ~~~3
            let v = lpss.BarRead aligned
            let mutable k = a - aligned
            while k < 4 && i < buf.Length do
                buf.[i] <- byte (v >>> (8 * k))
                k <- k + 1
                i <- i + 1

    member _.BarWrite(off: uint64, buf: byte[]) =
        let mutable i = 0
        while i < buf.Length do
            let a = int off + i
            let aligned = a &&& ~~~3
            let k0 = a - aligned
            let n = min (4 - k0) (buf.Length - i)
            let mutable v = 0u
            if k0 <> 0 || n <> 4 then
                // sub-dword write: merge with the current value (no read side effects
                // are wanted here, so only plain registers are merged)
                log ($"""HWLINT lpss: {n}-byte write at BAR0+0x{a:x3} (registers are 32-bit)""")
            for k in 0 .. n - 1 do v <- v ||| (uint32 buf.[i + k] <<< (8 * (k0 + k)))
            lpss.BarWrite(aligned, v)
            i <- i + n

    /// Fixed-address MMIO windows outside the PCI BARs (GPIO communities).
    member _.AuxMmio =
        match gpio with
        | Some g -> g.Communities |> Array.mapi (fun i c -> opts.GpioBase + uint64 i * 0x10000UL, uint64 c.Layout.Size)
        | None -> [||]
    member _.Gpio = gpio

    member _.AuxRead(i: int, off: uint64, buf: byte[]) =
        match gpio with
        | None -> Array.fill buf 0 buf.Length 0xffuy
        | Some g ->
            let a = int off &&& ~~~3
            let v = g.Read(i, a)
            for k in 0 .. buf.Length - 1 do buf.[k] <- byte (v >>> (8 * ((int off - a + k) &&& 3)))
            if (int off &&& 3) + buf.Length > 4 then log ($"""HWLINT gpio: {buf.Length}-byte read crossing a register at community {i}+0x{off:x}""")

    member _.AuxWrite(i: int, off: uint64, buf: byte[]) =
        match gpio with
        | None -> ()
        | Some g ->
            let a = int off &&& ~~~3
            let k0 = int off - a
            if k0 <> 0 || buf.Length <> 4 then
                log ($"""HWLINT gpio: {buf.Length}-byte write at community {i}+0x{off:x} (registers are 32-bit)""")
            let mutable v = if k0 <> 0 || buf.Length <> 4 then g.Read(i, a) else 0u
            for k in 0 .. min (buf.Length - 1) (3 - k0) do
                let sh = 8 * (k0 + k)
                v <- (v &&& ~~~(0xffu <<< sh)) ||| (uint32 buf.[k] <<< sh)
            g.Write(i, a, v)

    member _.Reset() =
        lpss.Reset()
        match gpio with
        | Some g -> g.Reset()
        | None -> ()
        match hid with
        | Some h -> h.PowerOn()
        | None -> ()
        match elan with
        | Some e -> e.PowerOn()
        | None -> ()

    member _.Lint = lpss.Lint
    member _.Summary() =
        let dw = lpss.Dw.Stats
        let hs =
            match hid with
            | Some h ->
                let s = h.Stats
                $""" hid: resets={s.Resets} input_reads={s.InputReads} queued={s.ReportsQueued} dropped={s.ReportsDropped} get_report={s.GetReports} set_report={s.SetReports} power_on={s.SetPowerOn} power_sleep={s.SetPowerSleep} errors={s.Errors}"""
            | None -> ""
        let ps =
            match ptp with
            | Some p -> $""" ptp: input_mode={p.InputMode} frames_sent={p.FramesSent}"""
            | None -> ""
        let gs =
            match gpio with
            | Some g -> $""" gpio: events={g.Events} locked_writes={g.LockedWrites} irq={g.Level}"""
            | None -> ""
        let es =
            match elan with
            | Some e -> " " + e.Summary
            | None -> ""
        $"""dw: transactions={dw.Transactions} bytes={dw.Bytes} aborts={dw.Aborts} lint={lpss.Lint}{hs}{ps}{es}{gs}"""
    member this.Passed =
        let scriptOk =
            match script, ptp, elan with
            | Some s, Some p, _ -> p.FramesSent = s.Frames.Length
            | Some s, _, Some e -> e.FramesSent = s.Frames.Length
            | _ -> true
        lpss.Lint = 0 && scriptOk && (match hid with Some h -> h.Stats.Errors = 0 | None -> true)
        && (match elan with Some e -> e.Stats.Lint = 0 | None -> true)
