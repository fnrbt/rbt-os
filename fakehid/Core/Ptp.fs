/// A Windows Precision Touchpad (PTP) HID function.
///
/// The default identity is a real part: the Synaptics clickpad of the Dell
/// XPS 13 9360 (ACPI DLL075B, HID 06CB:76AF, I2C 0x2C, HID descriptor at
/// register 0x20), with its report descriptor exactly as captured in the
/// Linux HID selftests (tools/testing/selftests/hid/tests/test_multitouch.py,
/// TestTouchpadXPS9360).  The certification blob is the 256-byte "THQA"
/// blob used by PTP firmware (also in Microsoft's PTP samples); Linux only
/// fetches it, Windows checks it.
///
/// Behaviour that the descriptor implies and a real PTP implements:
///   * Input Mode feature (0 = mouse, 3 = PTP).  Out of reset the pad is a
///     plain mouse (report 2); hid-multitouch switches it to PTP mode.
///   * Surface / Button switch feature: suppress contacts / buttons.
///   * Contact Max + Pad Type feature: 5 contacts, clickpad.
///   * Scan time in 100 us units, contact count in the first report.
///   * A lifted contact is reported once with Tip = 0, then dropped.
namespace FakeHid

open System

module PtpData =
    /// TestTouchpadXPS9360 rdesc (Linux selftests), 06CB:76AF.
    let xps9360Rdesc =
        "05 01 09 02 a1 01 85 02 09 01 a1 00 05 09 19 01 29 02 15 00 25 01 75 01 95 02 81 02 95 06 81 01 05 01 09 30 09 31 15 81 25 7f 75 08 95 02 81 06 c0 c0 05 0d 09 05 a1 01 85 03 05 0d 09 22 a1 02 15 00 25 01 09 47 09 42 95 02 75 01 81 02 95 01 75 03 25 05 09 51 81 02 75 01 95 03 81 03 05 01 15 00 26 c0 04 75 10 55 0e 65 11 09 30 35 00 46 f5 03 95 01 81 02 46 36 02 26 a8 02 09 31 81 02 c0 05 0d 09 22 a1 02 15 00 25 01 09 47 09 42 95 02 75 01 81 02 95 01 75 03 25 05 09 51 81 02 75 01 95 03 81 03 05 01 15 00 26 c0 04 75 10 55 0e 65 11 09 30 35 00 46 f5 03 95 01 81 02 46 36 02 26 a8 02 09 31 81 02 c0 05 0d 09 22 a1 02 15 00 25 01 09 47 09 42 95 02 75 01 81 02 95 01 75 03 25 05 09 51 81 02 75 01 95 03 81 03 05 01 15 00 26 c0 04 75 10 55 0e 65 11 09 30 35 00 46 f5 03 95 01 81 02 46 36 02 26 a8 02 09 31 81 02 c0 05 0d 09 22 a1 02 15 00 25 01 09 47 09 42 95 02 75 01 81 02 95 01 75 03 25 05 09 51 81 02 75 01 95 03 81 03 05 01 15 00 26 c0 04 75 10 55 0e 65 11 09 30 35 00 46 f5 03 95 01 81 02 46 36 02 26 a8 02 09 31 81 02 c0 05 0d 09 22 a1 02 15 00 25 01 09 47 09 42 95 02 75 01 81 02 95 01 75 03 25 05 09 51 81 02 75 01 95 03 81 03 05 01 15 00 26 c0 04 75 10 55 0e 65 11 09 30 35 00 46 f5 03 95 01 81 02 46 36 02 26 a8 02 09 31 81 02 c0 05 0d 55 0c 66 01 10 47 ff ff 00 00 27 ff ff 00 00 75 10 95 01 09 56 81 02 09 54 25 7f 95 01 75 08 81 02 05 09 09 01 25 01 75 01 95 01 81 02 95 07 81 03 05 0d 85 08 09 55 09 59 75 04 95 02 25 0f b1 02 85 0d 09 60 75 01 95 01 15 00 25 01 b1 02 95 07 b1 03 85 07 06 00 ff 09 c5 15 00 26 ff 00 75 08 96 00 01 b1 02 c0 05 0d 09 0e a1 01 85 04 09 22 a1 02 09 52 15 00 25 0a 75 08 95 01 b1 02 c0 09 22 a1 00 85 06 09 57 09 58 75 01 95 02 25 01 b1 02 95 06 b1 03 c0 c0 06 00 ff 09 01 a1 01 85 09 09 02 15 00 26 ff 00 75 08 95 14 91 02 85 0a 09 03 15 00 26 ff 00 75 08 95 14 91 02 85 0b 09 04 15 00 26 ff 00 75 08 95 3d 81 02 85 0c 09 05 15 00 26 ff 00 75 08 95 3d 81 02 85 0f 09 06 15 00 26 ff 00 75 08 95 03 b1 02 85 0e 09 07 15 00 26 ff 00 75 08 95 01 b1 02 c0"

    /// PTP certification ("THQA") blob, 256 bytes.
    let thqaBlob =
        "fc 28 fe 84 40 cb 9a 87 0d be 57 3c b6 70 09 88 07 97 2d 2b e3 38 34 b6 6c ed b0 f7 e5 9c f6 c2 \
         2e 84 1b e8 b4 51 78 43 1f 28 4b 7c 2d 53 af fc 47 70 1b 59 6f 74 43 c4 f3 47 18 53 1a a2 a1 71 \
         c7 95 0e 31 55 21 d3 b5 1e e9 0c ba ec b8 89 19 3e b3 af 75 81 9d 53 b9 41 57 f4 6d 39 25 29 7c \
         87 d9 b4 98 45 7d a7 26 9c 65 3b 85 68 89 d7 3b bd ff 14 67 f2 2b f0 2a 41 54 f0 fd 2c 66 7c f8 \
         c0 8f 33 13 03 f1 d3 c1 0b 89 d9 1b 62 cd 51 b7 80 b8 af 3a 10 c1 8a 5b e8 8a 56 f0 8c aa fa 35 \
         e9 42 c4 d8 55 c3 38 cc 2b 53 5c 69 52 d5 c8 73 02 38 7c 73 b6 41 e7 ff 05 d8 2b 79 9a e2 34 60 \
         8f a3 32 1f 09 78 62 bc 80 e3 0f bd 65 20 08 13 c1 e2 ee 53 2d 86 7e a7 5a c5 d3 7d 98 be 31 48 \
         1f fb da af a2 a8 6a 89 d6 bf f2 d3 32 2a 9a e4 cf 17 b7 b8 f4 e1 33 08 24 8b c4 43 a5 e5 24 c2"

type PtpConfig =
    { Rdesc: byte[]
      VendorId: uint16
      ProductId: uint16
      VersionId: uint16
      MaxContacts: int
      /// 0 = clickpad (depressible), 1 = pressure pad
      PadType: int
      Blob: byte[]
      Script: Script option }

type PtpTouchpad(cfg: PtpConfig, clock: IClock, log: Logger) =
    do
        if cfg.Script |> Option.exists (fun s -> s.Frames |> List.exists (fun f -> f.Stick.IsSome)) then
            invalidArg "Script" "TrackPoint packets require --pad elan"
    let desc = HidDesc.parse cfg.Rdesc
    let reportWith kind usage =
        desc.Fields |> List.tryPick (fun f ->
            if f.Kind = kind && not f.IsConstant && Array.contains usage f.Usages then Some f.ReportId else None)
    let touchId =
        match reportWith ReportKind.Input Usage.ContactCount with
        | Some id -> id
        | None -> failwith "descriptor has no touchpad input report (Contact Count)"
    let mouseId =
        desc.Fields |> List.tryPick (fun f ->
            if f.Kind = ReportKind.Input && f.Application = Usage.make 0x01 0x02 && not f.IsConstant then Some f.ReportId else None)
    let fingerCollections =
        desc.FieldsOf(ReportKind.Input, touchId)
        |> List.filter (fun f -> Array.contains Usage.ContactId f.Usages)
        |> List.map (fun f -> f.LogicalCollection)
        |> List.distinct
    let fingersPerReport = fingerCollections.Length
    let mutable send : byte[] -> unit = ignore
    // feature state
    let mutable inputMode = 0
    let mutable surface = true
    let mutable buttons = true
    let mutable latency = 0
    let mutable powered = true
    // gesture playback
    let mutable started = false
    let mutable scriptT0 = 0L
    let mutable pending : IDisposable list = []
    let mutable lastMouse : (int * int) option = None
    let mutable framesSent = 0
    let mutable framesSuppressed = 0
    let scanTime () = (clock.NowNs() / 100_000L) % 65536L

    do if fingersPerReport = 0 then failwith "touch report has no finger collection"

    let buildTouch scan count button (contacts: Contact list) =
        let rb = ReportBuilder(desc, ReportKind.Input, touchId)
        contacts |> List.iteri (fun i c ->
            let coll = fingerCollections.[i]
            rb.SetUsage(Usage.Confidence, 1L, coll) |> ignore
            rb.SetUsage(Usage.TipSwitch, (if c.Tip then 1L else 0L), coll) |> ignore
            rb.SetUsage(Usage.ContactId, int64 c.Id, coll) |> ignore
            rb.SetUsage(Usage.X, int64 c.X, coll) |> ignore
            rb.SetUsage(Usage.Y, int64 c.Y, coll) |> ignore)
        rb.SetUsage(Usage.ScanTime, scan) |> ignore
        rb.SetUsage(Usage.ContactCount, int64 count) |> ignore
        rb.SetUsage(Usage.Button 1, (if button && buttons then 1L else 0L)) |> ignore
        rb.Bytes

    let buildMouse (fr: Frame) =
        match mouseId with
        | None -> None
        | Some id ->
            let rb = ReportBuilder(desc, ReportKind.Input, id)
            let first = fr.Contacts |> List.tryHead
            let dx, dy =
                match first, lastMouse with
                | Some c, Some (lx, ly) when c.Tip -> (c.X - lx) / 4, (c.Y - ly) / 4
                | _ -> 0, 0
            lastMouse <- (match first with Some c when c.Tip -> Some(c.X, c.Y) | _ -> None)
            rb.SetUsage(Usage.Button 1, (if fr.Button then 1L else 0L)) |> ignore
            rb.SetUsage(Usage.X, int64 dx) |> ignore
            rb.SetUsage(Usage.Y, int64 dy) |> ignore
            Some rb.Bytes

    let playFrame (n: int) (fr: Frame) =
        if not powered then
            framesSuppressed <- framesSuppressed + 1
            log ($"""frame n={n} gesture={fr.Gesture} suppressed=sleep""")
        elif inputMode = 3 then
            let contacts = if surface then fr.Contacts else []
            if contacts.IsEmpty && not (fr.Button && buttons) then
                framesSuppressed <- framesSuppressed + 1
                log ($"""frame n={n} gesture={fr.Gesture} suppressed=surface-switch""")
            else
                // Hybrid PTP: the descriptor may carry fewer logical
                // collections than Contact Max. All parts share Scan Time;
                // only the first part declares the total (including lifts).
                let scan = scanTime ()
                let count = contacts.Length
                let first, rest =
                    if count <= fingersPerReport then contacts, []
                    else List.splitAt fingersPerReport contacts
                let r = buildTouch scan count fr.Button first
                send r
                if not rest.IsEmpty then
                    for part in List.chunkBySize fingersPerReport rest do
                        send (buildTouch scan 0 fr.Button part)
                framesSent <- framesSent + 1
                log ($"""frame n={n} t_ns={(clock.NowNs())} gesture={fr.Gesture} mode=ptp contacts={(Gesture.formatContacts contacts)} btn={(if fr.Button && buttons then 1 else 0)} bytes={(Convert.ToHexString r)}""")
        else
            match buildMouse fr with
            | Some r ->
                send r
                framesSent <- framesSent + 1
                log ($"""frame n={n} t_ns={(clock.NowNs())} gesture={fr.Gesture} mode=mouse bytes={(Convert.ToHexString r)}""")
            | None -> ()

    let startScript () =
        match cfg.Script with
        | Some s when not started ->
            started <- true
            scriptT0 <- clock.NowNs() + int64 (s.StartDelayMs * 1e6)
            log ($"""script armed: {s.Frames.Length} frames, {s.Gestures.Length} gestures, start t_ns={scriptT0}""")
            for (name, t0, t1) in s.Gestures do
                log ($"""script gesture {name} t0_ms={t0:F1} t1_ms={t1:F1}""")
            s.Frames |> List.iteri (fun n fr ->
                log ($"""script frame n={n} t_ms={fr.T:F3} gesture={fr.Gesture} contacts={(Gesture.formatContacts fr.Contacts)} btn={(if fr.Button then 1 else 0)}""")
                let due = scriptT0 + int64 (fr.T * 1e6)
                pending <- clock.Schedule(due, fun () -> playFrame n fr) :: pending)
            let tEnd = match List.tryLast s.Frames with Some f -> f.T | None -> 0.0
            pending <- clock.Schedule(scriptT0 + int64 (tEnd * 1e6) + 1_000_000L, fun () ->
                log ($"""script done sent={framesSent} suppressed={framesSuppressed}""")) :: pending
        | _ -> ()

    member _.Descriptor = desc
    member _.TouchReportId = touchId
    member _.InputMode = inputMode
    member _.FramesSent = framesSent
    member _.ScriptDone = started

    interface IHidFunction with
        member _.Descriptor = desc
        member _.VendorId = cfg.VendorId
        member _.ProductId = cfg.ProductId
        member _.VersionId = cfg.VersionId
        member _.Attach(f) = send <- f
        member _.Reset() =
            inputMode <- 0
            surface <- true
            buttons <- true
            latency <- 0
            lastMouse <- None
            match cfg.Script with
            | Some s when s.Start = AfterPower && not started -> startScript ()
            | _ -> ()
        member _.Power(on) = powered <- on
        member _.GetReport(kind, id) =
            match desc.Report(kind, id) with
            | None -> None
            | Some _ ->
                let rb = ReportBuilder(desc, kind, id)
                let fields = desc.FieldsOf(kind, id)
                let has u = fields |> List.exists (fun f -> Array.contains u f.Usages)
                if has Usage.PtpBlob then
                    let f = fields |> List.find (fun f -> Array.contains Usage.PtpBlob f.Usages)
                    for i in 0 .. min (f.Count - 1) (cfg.Blob.Length - 1) do rb.Set(f, i, int64 cfg.Blob.[i])
                rb.SetUsage(Usage.ContactMax, int64 cfg.MaxContacts) |> ignore
                rb.SetUsage(Usage.PadType, int64 cfg.PadType) |> ignore
                rb.SetUsage(Usage.InputMode, int64 inputMode) |> ignore
                rb.SetUsage(Usage.SurfaceSwitch, (if surface then 1L else 0L)) |> ignore
                rb.SetUsage(Usage.ButtonSwitch, (if buttons then 1L else 0L)) |> ignore
                rb.SetUsage(Usage.LatencyMode, int64 latency) |> ignore
                Some rb.Bytes
        member _.SetReport(kind, id, data) =
            let payload = if id <> 0 && data.Length > 0 then data.[1..] else data
            let isVendor = desc.FieldsOf(kind, id) |> List.forall (fun f -> f.Usages |> Array.forall (fun u -> u >>> 16 >= 0xff00u))
            if kind = ReportKind.Feature && isVendor && payload.Length >= 2 && payload.[0] = byte 'G' && payload.[1] = byte 'S' then
                log ($"""feature: vendor report {id} script trigger""")
                match cfg.Script with
                | Some s when s.Start = AfterHostTrigger -> startScript ()
                | _ -> ()
            elif kind = ReportKind.Feature then
                let numbered = id <> 0
                for f in desc.FieldsOf(kind, id) do
                    if not f.IsConstant then
                        for i in 0 .. f.Count - 1 do
                            let u = f.UsageAt i
                            let v = int (ReportReader.get data numbered f i)
                            if u = Usage.InputMode then
                                inputMode <- v
                                log ($"""feature: input mode = {v} ({(if v = 3 then "ptp" elif v = 0 then "mouse" else "?")})""")
                                if v = 3 then
                                    match cfg.Script with
                                    | Some s when s.Start = AfterPtpMode -> startScript ()
                                    | _ -> ()
                            elif u = Usage.SurfaceSwitch then surface <- v <> 0
                            elif u = Usage.ButtonSwitch then buttons <- v <> 0
                            elif u = Usage.LatencyMode then latency <- v
                log ($"""feature: set report {id} = {(Convert.ToHexString data)} (surface={surface} buttons={buttons} latency={latency})""")
