/// An ELAN touchpad on the native ELAN I2C protocol (not HID over I2C), the
/// device Linux drives with elan_i2c (drivers/input/mouse/elan_i2c_core.c +
/// elan_i2c_i2c.c).  A second, dissimilar touchpad next to the I2C-HID
/// Precision Touchpad: no HID descriptor parsing, register commands instead,
/// slot-indexed fingers with no contact IDs, Y axis reported bottom-up.
///
/// Wire protocol (all registers 16-bit little-endian):
///   read  register R:  write [R lo, R hi], repeated START, read N bytes
///   write register R:  write [R lo, R hi, V lo, V hi]
///   plain read:        the head of the report queue (reset ack 00 00, or a
///                      34-byte report: length 0x22 0x00, ID 0x5D, ...)
/// Registers the driver uses:
///   0x0001 device descriptor (30 bytes)      0x0002 report descriptor (158)
///   0x0005 STAND: 0x0100 reset, 0x0800 wake, 0x0801 sleep
///   0x0100 pattern (byte 1; FF FF = pattern 0)
///   0x0101 product (module) ID               0x0102 firmware version (byte 0)
///   0x0103 IC type (big-endian, pattern >= 1) 0x0104 sample/NSM version: byte 1
///          version, byte 0 bit 4 clickpad   0x0105 X/Y trace counts
///   0x0106 / 0x0107 max X / max Y            0x0108 resolution X/Y (bytes)
///   0x010A pressure format (bit 4 = absolute pressure)
///   0x0110 IAP version (byte 1, pattern >= 1)
///   0x0300 SET mode (bit 0 absolute, bit 1 calibrate)
///   0x0307 power (bit 0 = disabled)         0x030F firmware checksum
///   0x0310 IAP control (bit 9 = main mode)
/// Report (ID 0x5D, pattern <= 1): [0x22, 0x00, 0x5D, tp_info, 5 x 5 bytes
/// finger data packed for the valid fingers, hover byte at offset 30]; tp_info
/// bits 0..2 = left/right/middle button, bits 3..7 = finger 0..4 valid.
/// Finger data: [x hi4 << 4 | y hi4, x lo8, y lo8, mk (width y << 4 | width x),
/// pressure]; y on the wire is max_y - y (the driver flips it back).
///
/// The interrupt line (active low on the wire) is asserted while a report or
/// the reset ack is waiting; reading the report releases it, and a further
/// queued report asserts it again, so level and edge hosts both see one
/// interrupt per report.
///
/// Gesture scripts (Gesture.fs) start `StartDelayMs` after the host made the
/// pad active (absolute mode on, awake, powered).  `start ptp|power` arms on
/// the first activation; `start host` only once the pad has been through a
/// sleep or power-off and back (a suspend/resume cycle is the trigger, as
/// elan_i2c has no hidraw node to poke).  A sleep/power-off/reset before the
/// start cancels it and the next activation re-arms it.  Pressure alternates
/// between two values per report, as a real finger's does, so that every
/// report changes some evdev value (the input core drops empty frames).
namespace FakeHid

open System
open System.Collections.Generic

type ElanConfig =
    { Address: int
      Name: string
      ProductId: uint16
      IcType: int
      Pattern: int
      FwVersion: int
      SmVersion: int
      IapVersion: int
      FwChecksum: uint16
      MaxX: int
      MaxY: int
      XTraces: int
      YTraces: int
      /// resolution register bytes (pattern <= 1: dpi = v * 10 + 790)
      ResX: int
      ResY: int
      Clickpad: bool
      /// reset command -> reset ack (00 00) queued + interrupt
      ResetDelayNs: int64
      QueueDepth: int
      Script: Script option }

module ElanDefaults =
    /// An ELAN0634-class clickpad (Lenovo V14 / IdeaPad family): IC type
    /// 0x0D, pattern 1, 3200 x 2198 logical, 30 x 20 traces, 890 dpi
    /// (35 dots/mm), absolute pressure.
    let config =
        { Address = 0x15
          Name = "elan@15"
          ProductId = 0x0074us
          IcType = 0x0D
          Pattern = 1
          FwVersion = 0x03
          SmVersion = 0x05
          IapVersion = 0x01
          FwChecksum = 0x9A2Cus
          MaxX = 3200
          MaxY = 2198
          XTraces = 30
          YTraces = 20
          ResX = 0x0A
          ResY = 0x0A
          Clickpad = true
          ResetDelayNs = 30_000_000L
          QueueDepth = 8
          Script = None }

type ElanStats =
    { mutable Resets: int
      mutable ReportReads: int
      mutable ReportsQueued: int
      mutable ReportsDropped: int
      mutable Sleeps: int
      mutable Wakes: int
      mutable PowerOff: int
      mutable PowerOn: int
      mutable RegReads: int
      mutable RegWrites: int
      mutable Lint: int }

type ElanTouchpad(cfg: ElanConfig, clock: IClock, irq: IIrqLine, log: Logger) =
    let stats = { Resets = 0; ReportReads = 0; ReportsQueued = 0; ReportsDropped = 0; Sleeps = 0; Wakes = 0
                  PowerOff = 0; PowerOn = 0; RegReads = 0; RegWrites = 0; Lint = 0 }
    let lint (s: string) =
        stats.Lint <- stats.Lint + 1
        log ("HWLINT " + cfg.Name + ": " + s)
    let le16 (v: int) = [| byte v; byte (v >>> 8) |]
    let reportLen = 34
    let queue = Queue<byte[]>()
    let wbuf = ResizeArray<byte>()
    let mutable rsrc : byte[] = [||]
    let mutable rpos = 0
    let mutable reading = false
    let mutable plainRead = false
    let mutable sentReport : byte[] = null
    let mutable wroteThisTxn = false
    // device state
    let mutable powerReg = 0          // 0x0307: bit 0 = disabled
    let mutable awake = true
    let mutable mode = 0              // 0x0300
    let mutable inReset = false
    let mutable resetPending : IDisposable = null
    let mutable irqLevel = false
    // gesture playback
    let mutable armed : IDisposable = null
    let mutable started = false
    let mutable framesSent = 0
    let mutable framesSuppressed = 0
    let mutable pending : IDisposable list = []
    let mutable resumed = false       // been through sleep/power-off and back
    let mutable pressureTick = 0

    let updateIrq () =
        let l = queue.Count > 0
        if l <> irqLevel then
            irqLevel <- l
            irq.Set l

    let active () = awake && (powerReg &&& 1) = 0 && (mode &&& 1) <> 0 && not inReset

    let enqueue (r: byte[]) =
        if queue.Count >= cfg.QueueDepth then
            let old = queue.Dequeue()
            stats.ReportsDropped <- stats.ReportsDropped + 1
            log ($"""{cfg.Name}: queue full, dropped report bytes={(Convert.ToHexString old)}""")
        queue.Enqueue r
        stats.ReportsQueued <- stats.ReportsQueued + 1
        updateIrq ()

    /// 30-byte device descriptor: HID-over-I2C layout (ELAN parts share it
    /// with their HID firmware), report descriptor 158 bytes at 0x0002,
    /// input 0x0003 (34 bytes), command 0x0005, data 0x0006, 04F3:product.
    let deviceDescriptor =
        Array.concat
            [ le16 30; le16 0x0100; le16 158; le16 0x0002; le16 0x0003; le16 reportLen
              le16 0x0004; le16 0; le16 0x0005; le16 0x0006
              le16 0x04F3; le16 (int cfg.ProductId); le16 cfg.FwVersion; [| 0uy; 0uy; 0uy; 0uy |] ]

    /// 158-byte report descriptor (what the firmware hands out; elan_i2c only
    /// fetches it): a vendor-defined collection carrying the 0x5D report.
    let reportDescriptor =
        let head =
            [| 0x06uy; 0x00uy; 0xFFuy        // Usage Page (Vendor 0xFF00)
               0x09uy; 0x01uy                // Usage (1)
               0xA1uy; 0x01uy                // Collection (Application)
               0x85uy; 0x5Duy                // Report ID (0x5D)
               0x09uy; 0x02uy                // Usage (2)
               0x15uy; 0x00uy; 0x26uy; 0xFFuy; 0x00uy
               0x75uy; 0x08uy; 0x95uy; 0x1Fuy // 31 bytes
               0x81uy; 0x02uy                // Input (Data,Var,Abs)
               0x85uy; 0x5Euy; 0x09uy; 0x03uy; 0x95uy; 0x06uy; 0x81uy; 0x02uy
               0x85uy; 0x0Duy; 0x09uy; 0x04uy; 0x95uy; 0x03uy; 0xB1uy; 0x02uy
               0x85uy; 0x0Euy; 0x09uy; 0x05uy; 0x95uy; 0x01uy; 0xB1uy; 0x02uy |]
        let tail = [| 0xC0uy |]
        // pad with vendor usages (Usage (6..)) to the length the device reports
        let fill = Array.init (158 - head.Length - tail.Length) (fun i -> if i % 2 = 0 then 0x09uy else byte (6 + i / 2 % 64))
        Array.concat [ head; fill; tail ]

    let regValue (reg: int) : byte[] =
        match reg with
        | 0x0001 -> deviceDescriptor
        | 0x0002 -> reportDescriptor
        | 0x0100 -> [| 0x00uy; byte cfg.Pattern |]
        | 0x0101 -> le16 (int cfg.ProductId)
        | 0x0102 -> [| byte cfg.FwVersion; 0x00uy |]
        | 0x0103 -> [| byte (cfg.IcType >>> 8); byte cfg.IcType |]
        | 0x0104 -> [| (if cfg.Clickpad then 0x10uy else 0x00uy); byte cfg.SmVersion |]
        | 0x0105 -> [| byte cfg.XTraces; byte cfg.YTraces |]
        | 0x0106 -> le16 cfg.MaxX
        | 0x0107 -> le16 cfg.MaxY
        | 0x0108 -> [| byte cfg.ResX; byte cfg.ResY |]
        | 0x010A -> [| 0x10uy; 0x00uy |]
        | 0x0110 -> [| 0x00uy; byte cfg.IapVersion |]
        | 0x0300 -> le16 mode
        | 0x0307 -> le16 powerReg
        | 0x030F -> le16 (int cfg.FwChecksum)
        | 0x0310 -> le16 0x0200          // main mode
        | 0x0317 | 0x0318 -> le16 0x0000
        | _ -> [| 0xFFuy; 0xFFuy |]      // unimplemented commands answer FF FF

    let buildReport (contacts: Contact list) (button: bool) =
        let r = Array.zeroCreate<byte> reportLen
        r.[0] <- byte reportLen
        r.[1] <- 0uy
        r.[2] <- 0x5Duy
        let mutable info = if button then 1 else 0
        let mutable off = 4
        for c in contacts |> List.filter (fun c -> c.Tip) |> List.sortBy (fun c -> c.Id) do
            if c.Id >= 0 && c.Id < 5 then
                info <- info ||| (1 <<< (3 + c.Id))
                let x = max 0 (min cfg.MaxX c.X)
                let y = cfg.MaxY - max 0 (min cfg.MaxY c.Y)
                r.[off] <- byte (((x >>> 8) &&& 0xF) <<< 4 ||| ((y >>> 8) &&& 0xF))
                r.[off + 1] <- byte x
                r.[off + 2] <- byte y
                r.[off + 3] <- 0x33uy
                r.[off + 4] <- byte (0x40 + pressureTick)
                off <- off + 5
        r.[3] <- byte info
        pressureTick <- pressureTick ^^^ 1
        r

    // The forwarded PS/2 packet uses biased sign bytes (0 for negative,
    // 0x80 for positive) and PS/2's upward Y. Movement is valid for tag 6.
    let buildStick (p: StickPacket) =
        let r = Array.zeroCreate<byte> reportLen
        r.[0] <- byte reportLen
        r.[2] <- p.ReportId
        r.[3] <- byte p.Buttons
        r.[4] <- if p.Dx < 0 then 0uy else 0x80uy
        r.[5] <- if p.Dy > 0 then 0uy else 0x80uy
        r.[6] <- if p.Dx = 0 && p.Dy = 0 then 0uy else 6uy
        r.[7] <- byte p.Dx
        r.[8] <- byte (-p.Dy)
        r
    let playFrame (n: int) (fr: Frame) =
        if not (active ()) then
            framesSuppressed <- framesSuppressed + 1
            log ($"""frame n={n} gesture={fr.Gesture} suppressed={(if not awake then "sleep" elif (powerReg &&& 1) <> 0 then "power-off" else "not-absolute")}""")
        else
            let r = match fr.Stick with Some p -> buildStick p | None -> buildReport fr.Contacts fr.Button
            enqueue r
            framesSent <- framesSent + 1
            match fr.Stick with
            | Some _ -> log ($"stick n={n} t_ns={clock.NowNs()} bytes={Convert.ToHexString r}")
            | None ->
                let logged = fr.Contacts |> List.filter (fun c -> c.Id >= 0 && c.Id < 5) |> List.sortBy (fun c -> c.Id)
                log ($"""frame n={n} t_ns={(clock.NowNs())} gesture={fr.Gesture} mode=abs contacts={(Gesture.formatContacts logged)} btn={(if fr.Button then 1 else 0)} bytes={(Convert.ToHexString r)}""")

    let startScript () =
        match cfg.Script with
        | Some s when not started ->
            started <- true
            armed <- null
            let t0 = clock.NowNs()
            log ($"""script armed: {s.Frames.Length} frames, {s.Gestures.Length} gestures, start t_ns={t0}""")
            for (name, a, b) in s.Gestures do
                log ($"""script gesture {name} t0_ms={a:F1} t1_ms={b:F1}""")
            s.Frames |> List.iteri (fun n fr ->
                match fr.Stick with
                | Some p -> log ($"script stick n={n} dx={p.Dx} dy={p.Dy} buttons={p.Buttons}")
                | None ->
                    let logged = fr.Contacts |> List.filter (fun c -> c.Id >= 0 && c.Id < 5) |> List.sortBy (fun c -> c.Id)
                    log ($"""script frame n={n} t_ms={fr.T:F3} gesture={fr.Gesture} contacts={(Gesture.formatContacts logged)} btn={(if fr.Button then 1 else 0)}""")
                pending <- clock.Schedule(t0 + int64 (fr.T * 1e6), fun () -> playFrame n fr) :: pending)
            let tEnd = match List.tryLast s.Frames with Some f -> f.T | None -> 0.0
            pending <- clock.Schedule(t0 + int64 (tEnd * 1e6) + 1_000_000L, fun () ->
                log ($"""script done sent={framesSent} suppressed={framesSuppressed}""")) :: pending
        | _ -> ()

    let disarm () =
        if not (isNull armed) then
            armed.Dispose()
            armed <- null
            log "script start cancelled (sleep/reset before start)"

    /// (re)arm the script start: StartDelayMs after the host made the pad active
    let maybeArm () =
        match cfg.Script with
        | Some s when not started && active () && isNull armed && (s.Start <> AfterHostTrigger || resumed) ->
            let due = clock.NowNs() + int64 (s.StartDelayMs * 1e6)
            log ($"""script start in {s.StartDelayMs:F0} ms""")
            armed <- clock.Schedule(due, fun () -> if active () then startScript () else armed <- null)
        | _ -> ()

    let doReset () =
        if not (isNull resetPending) then resetPending.Dispose()
        queue.Clear()
        updateIrq ()
        disarm ()
        inReset <- true
        mode <- 0
        if not awake then resumed <- true   // a reset wakes a sleeping pad
        awake <- true
        stats.Resets <- stats.Resets + 1
        log ($"""{cfg.Name}: reset""")
        resetPending <-
            clock.Schedule(clock.NowNs() + cfg.ResetDelayNs, fun () ->
                resetPending <- null
                inReset <- false
                queue.Enqueue [| 0uy; 0uy |]
                updateIrq ())

    let executeWrite () =
        if wbuf.Count = 4 then
            let reg = int wbuf.[0] ||| (int wbuf.[1] <<< 8)
            let v = int wbuf.[2] ||| (int wbuf.[3] <<< 8)
            stats.RegWrites <- stats.RegWrites + 1
            match reg with
            | 0x0005 ->
                if v = 0x0100 then doReset ()
                elif v = 0x0800 then
                    if not awake then resumed <- true
                    awake <- true
                    stats.Wakes <- stats.Wakes + 1
                    log ($"""{cfg.Name}: wake""")
                    maybeArm ()
                elif v = 0x0801 then
                    awake <- false
                    queue.Clear()
                    updateIrq ()
                    disarm ()
                    stats.Sleeps <- stats.Sleeps + 1
                    log ($"""{cfg.Name}: sleep""")
                else lint ($"""STAND command 0x{v:x4} unknown""")
            | 0x0300 ->
                mode <- v
                log ($"""{cfg.Name}: mode 0x{v:x4} (absolute={(v &&& 1)})""")
                maybeArm ()
            | 0x0307 ->
                let off = (v &&& 1) <> 0
                if off then stats.PowerOff <- stats.PowerOff + 1 else stats.PowerOn <- stats.PowerOn + 1
                if not off && (powerReg &&& 1) <> 0 then resumed <- true
                powerReg <- v
                if off then
                    queue.Clear()
                    updateIrq ()
                    disarm ()
                log ($"""{cfg.Name}: power {(if off then "off" else "on")}""")
                maybeArm ()
            | 0x0316 -> log ($"""{cfg.Name}: calibrate""")
            | _ -> lint ($"""write 0x{v:x4} to unknown register 0x{reg:x4}""")
        elif wbuf.Count = 2 then ()   // register select of a write+read; the read never came
        else lint ($"""{wbuf.Count}-byte write {(Convert.ToHexString(wbuf.ToArray()))}""")

    member _.Stats = stats
    member _.FramesSent = framesSent
    member _.Started = started
    member _.IrqLevel = irqLevel
    member _.Queued = queue.Count
    member _.Summary =
        $"""elan: resets={stats.Resets} report_reads={stats.ReportReads} queued={stats.ReportsQueued} dropped={stats.ReportsDropped} sleeps={stats.Sleeps} wakes={stats.Wakes} power_off={stats.PowerOff} power_on={stats.PowerOn} reg_reads={stats.RegReads} reg_writes={stats.RegWrites} frames_sent={framesSent} suppressed={framesSuppressed} lint={stats.Lint}"""
    /// Rail up: idle, relative mode, nothing queued (no ack without a reset).
    member _.PowerOn() =
        queue.Clear()
        updateIrq ()
        disarm ()
        mode <- 0
        awake <- true
        powerReg <- 0
        inReset <- false

    interface II2cTarget with
        member _.Address = cfg.Address
        member _.Name = cfg.Name
        member _.Start(read) =
            if read then
                if wroteThisTxn && wbuf.Count = 2 then
                    let reg = int wbuf.[0] ||| (int wbuf.[1] <<< 8)
                    stats.RegReads <- stats.RegReads + 1
                    rsrc <- regValue reg
                    plainRead <- false
                else
                    if wroteThisTxn then lint ($"""read after a {wbuf.Count}-byte write""")
                    plainRead <- true
                    sentReport <- (if queue.Count > 0 then queue.Peek() else null)
                    rsrc <- (if isNull sentReport then [||] else sentReport)
                    stats.ReportReads <- stats.ReportReads + 1
                rpos <- 0
                reading <- true
                wroteThisTxn <- false
            else
                wbuf.Clear()
                wroteThisTxn <- true
                reading <- false
            true
        member _.Write(b) =
            wbuf.Add b
            true
        member _.Read() =
            let v = if rpos < rsrc.Length then rsrc.[rpos] else 0uy
            rpos <- rpos + 1
            v
        member _.Stop() =
            if reading then
                if plainRead && rpos > 0 && not (isNull sentReport) && queue.Count > 0
                   && obj.ReferenceEquals(queue.Peek(), sentReport) then
                    queue.Dequeue() |> ignore
                    // one interrupt per report: release the line, then assert
                    // it again for the next one (a fresh edge for edge hosts)
                    if queue.Count > 0 then
                        irqLevel <- false
                        irq.Set false
                    updateIrq ()
            elif wroteThisTxn then executeWrite ()
            reading <- false
            plainRead <- false
            sentReport <- null
            wroteThisTxn <- false
            wbuf.Clear()
        member _.BusReset() =
            reading <- false
            plainRead <- false
            sentReport <- null
            wroteThisTxn <- false
            wbuf.Clear()
