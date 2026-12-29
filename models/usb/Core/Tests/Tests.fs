/// Unit tests of the camera model without QEMU: descriptors, chapter 9,
/// controls, PROBE/COMMIT, iso and bulk streaming (frame reassembly, FID,
/// EOF, PTS/SCR, pattern counter), JPEG output (written for an external
/// decoder check), privacy shutter interrupts.
/// usage: FakeUsb.Core.Tests [OUTDIR]   (writes sample frames there)
module FakeUsb.Tests

open System
open System.IO
open FakeUsb

let mutable failures = 0
let check (name: string) (ok: bool) =
    if ok then printfn "ok   %s" name
    else
        failures <- failures + 1
        printfn "FAIL %s" name

type TestHost() =
    member val Wakes = Collections.Generic.List<int>()
    interface IUsbHost with
        member this.Wakeup ep = this.Wakes.Add ep
        member _.SetAttached _ = ()
        member _.RemoteWakeup() = ()

let setup (bm: int) (req: int) (v: int) (i: int) (l: int) =
    [| byte bm; byte req; byte v; byte (v >>> 8); byte i; byte (i >>> 8); byte l; byte (l >>> 8) |]

let ctrlIn (m: CameraModel) bm req v i l =
    let buf = Array.zeroCreate<byte> l
    let rc = m.Control(setup bm req v i l, buf, l)
    rc, (if rc > 0 then buf.[0 .. rc - 1] else [||])

let ctrlOut (m: CameraModel) bm req v i (data: byte[]) =
    m.Control(setup bm req v i data.Length, Array.copy data, data.Length)

let enumerate (m: CameraModel) =
    m.PortReset()
    ctrlOut m 0x00 0x05 5 0 [||] |> ignore
    ctrlOut m 0x00 0x09 1 0 [||] |> ignore

/// Pull iso packets until `n` complete frames; returns (frames, headers ok).
let collect (m: CameraModel) (clock: ManualClock) (ep: int) (psize: int) (n: int) (uframeNs: int64) =
    let frames = Collections.Generic.List<int * byte[] * uint32>()
    let cur = Collections.Generic.List<byte>()
    let mutable lastFid = -1
    let mutable fidOk = true
    let mutable guard = 0
    let buf = Array.zeroCreate<byte> psize
    let mutable pts = 0u
    while frames.Count < n && guard < 2_000_000 do
        guard <- guard + 1
        clock.Advance uframeNs
        let rc = m.DataIn(ep, buf, psize)
        if rc >= 12 then
            let info = int buf.[1]
            let fid = info &&& 1
            if cur.Count = 0 then
                if lastFid = fid then fidOk <- false
                lastFid <- fid
                pts <- BitConverter.ToUInt32(buf, 2)
            cur.AddRange(buf.[12 .. rc - 1])
            if info &&& 2 <> 0 then
                frames.Add((frames.Count, cur.ToArray(), pts))
                cur.Clear()
    frames, fidOk

let run (outDir: string option) =
    let clock = ManualClock()
    let host = TestHost()
    let logs = Collections.Generic.List<string>()
    let log (s: string) = logs.Add s
    // ---------------------------------------------------------------- C270
    let m = CameraModel(CamOptions.defaults, clock, log, host)
    let p = m.Profile
    check "c270 config wTotalLength" (int p.Config.[2] ||| (int p.Config.[3] <<< 8) = p.Config.Length)
    check "c270 one video function" (p.Info.Video.Length = 1)
    let vf = p.Info.Video.Head
    check "c270 UVC 1.00, 48 MHz" (vf.BcdUvc = 0x0100 && vf.ClockHz = 48_000_000L)
    let vs = vf.Streams.Head
    check "c270 2 formats x 19 frames" (vs.Formats.Length = 2 && vs.Formats |> List.forall (fun f -> f.Frames.Length = 19))
    check "c270 11 iso alts" (vs.Alts.Length = 11)
    m.PowerOnReset()
    enumerate m
    let rc, dev = ctrlIn m 0x80 0x06 0x0100 0 18
    check "GET_DESCRIPTOR device" (rc = 18 && dev.[8] = 0x6duy && dev.[9] = 0x04uy && dev.[10] = 0x25uy)
    let rc, cfg = ctrlIn m 0x80 0x06 0x0200 0 4096
    check "GET_DESCRIPTOR config full" (rc = p.Config.Length)
    let rc, q = ctrlIn m 0x80 0x06 0x0600 0 10
    check "device qualifier" (rc = 10 && q.[1] = 6uy)
    let rc, s2 = ctrlIn m 0x80 0x06 0x0302 0x0409 255
    check "serial string" (rc > 2 && Text.Encoding.Unicode.GetString(s2, 2, rc - 2) = "4EA35A20")
    let rc, _ = ctrlIn m 0x80 0x06 0x0f00 0 5
    check "no BOS on a USB 2.00 device" (rc < 0)
    // controls: brightness (PU 2, sel 2) on VC interface 0
    let pu = 2
    let rc, mx = ctrlIn m 0xa1 Uvc.GET_MAX 0x0200 (pu <<< 8) 2
    check "brightness max 255" (rc = 2 && mx.[0] = 255uy)
    let rc, d = ctrlIn m 0xa1 Uvc.GET_DEF 0x0200 (pu <<< 8) 2
    check "brightness def 128" (rc = 2 && d.[0] = 128uy)
    check "brightness SET_CUR 200" (ctrlOut m 0x21 Uvc.SET_CUR 0x0200 (pu <<< 8) [| 200uy; 0uy |] = 0)
    let rc, c = ctrlIn m 0xa1 Uvc.GET_CUR 0x0200 (pu <<< 8) 2
    check "brightness round-trip" (rc = 2 && c.[0] = 200uy)
    check "brightness out of range stalls" (ctrlOut m 0x21 Uvc.SET_CUR 0x0200 (pu <<< 8) [| 0uy; 1uy |] < 0)
    let rc, e = ctrlIn m 0xa1 Uvc.GET_CUR 0x0200 0 1
    check "error code = out of range" (rc = 1 && e.[0] = 4uy)
    check "WB temp step 10 enforced" (ctrlOut m 0x21 Uvc.SET_CUR 0x0a00 (pu <<< 8) [| 0xa5uy; 0x0fuy |] < 0)
    let rc, r = ctrlIn m 0xa1 Uvc.GET_RES 0x0200 (1 <<< 8) 1
    check "AE mode res bitmap 0x09" (rc = 1 && r.[0] = 9uy)
    let rc, _ = ctrlIn m 0xa1 Uvc.GET_MIN 0x0200 (1 <<< 8) 1
    check "AE mode GET_MIN stalls" (rc < 0)
    // probe / commit: YUYV 640x480 @30
    let probe = Array.zeroCreate<byte> 26
    probe.[2] <- 1uy; probe.[3] <- 1uy
    BitConverter.GetBytes(333333).CopyTo(probe, 4)
    check "probe SET_CUR" (ctrlOut m 0x21 Uvc.SET_CUR 0x0100 1 probe = 0)
    let rc, pr = ctrlIn m 0xa1 Uvc.GET_CUR 0x0100 1 26
    let maxFrame = BitConverter.ToInt32(pr, 18)
    let payload = BitConverter.ToInt32(pr, 22)
    check "probe frame size 614400" (rc = 26 && maxFrame = 614400)
    check "probe payload fits an alt" (payload > 2304 && payload <= 3060)
    check "commit SET_CUR" (ctrlOut m 0x21 Uvc.SET_CUR 0x0200 1 pr = 0)
    // alt with payload >= need (what uvcvideo picks)
    let alt, ep = vs.Alts |> List.find (fun (_, e) -> e.Payload >= payload)
    check "SET_INTERFACE alt" (ctrlOut m 0x01 0x0b alt 1 [||] = 0)
    let frames, fidOk = collect m clock ep.Address ep.Payload 5 125_000L
    check "5 YUYV frames" (frames.Count = 5)
    check "FID toggles" fidOk
    check "frame sizes exact" (frames |> Seq.forall (fun (_, b, _) -> b.Length = 614400))
    let counters =
        [ for (_, b, _) in frames ->
            Pattern.readCounter 640 480 (fun x y -> int b.[(y * 640 + x) * 2]) ]
    check "counters top=bottom" (counters |> List.forall (fun (a, b) -> a = b && a >= 0))
    let seqs = counters |> List.map fst
    check "consecutive frames" (seqs |> List.pairwise |> List.forall (fun (a, b) -> b = a + 1))
    let (_, f0, _) = frames.[0]
    let expect = Array.zeroCreate<byte> 614400
    Pattern.fillYuyv 640 480 (fst counters.Head) expect
    check "frame bit-exact vs pattern" (f0 = expect)
    let pts = [ for (_, _, t) in frames -> t ]
    check "PTS step = 1/30 s at 48 MHz" (pts |> List.pairwise |> List.forall (fun (a, b) -> abs (int64 (b - a) - 1_600_000L) <= 2L))
    check "alt 0 stops" (ctrlOut m 0x01 0x0b 0 1 [||] = 0)
    // MJPEG 1280x720
    let pj = Array.zeroCreate<byte> 26
    pj.[2] <- 2uy
    let fi = (vs.Formats.[1].Frames |> List.find (fun f -> f.Width = 1280 && f.Height = 720)).Index
    pj.[3] <- byte fi
    BitConverter.GetBytes(333333).CopyTo(pj, 4)
    ctrlOut m 0x21 Uvc.SET_CUR 0x0100 1 pj |> ignore
    let _, pr = ctrlIn m 0xa1 Uvc.GET_CUR 0x0100 1 26
    ctrlOut m 0x21 Uvc.SET_CUR 0x0200 1 pr |> ignore
    let payload = BitConverter.ToInt32(pr, 22)
    let alt, ep = vs.Alts |> List.find (fun (_, e) -> e.Payload >= payload)
    ctrlOut m 0x01 0x0b alt 1 [||] |> ignore
    let frames, fidOk = collect m clock ep.Address ep.Payload 3 125_000L
    check "3 MJPEG frames" (frames.Count = 3 && fidOk)
    check "JPEG SOI/EOI" (frames |> Seq.forall (fun (_, b, _) -> b.[0] = 0xFFuy && b.[1] = 0xD8uy && b.[b.Length - 2] = 0xFFuy && b.[b.Length - 1] = 0xD9uy))
    match outDir with
    | Some d ->
        Directory.CreateDirectory d |> ignore
        frames |> Seq.iteri (fun i (_, b, _) -> File.WriteAllBytes(Path.Combine(d, $"c270_{i}.jpg"), b))
        let enc = JpegEncoder(1280, 720, 85, true)
        let y = Array.zeroCreate<byte> (1280 * 720 * 2)
        Pattern.fillYuyv 1280 720 7 y
        File.WriteAllBytes(Path.Combine(d, "dht_7.jpg"), JpegRowCache(enc).Frame(y, 2560))
        File.WriteAllBytes(Path.Combine(d, "ref_7.yuyv"), y)
    | None -> ()
    ctrlOut m 0x01 0x0b 0 1 [||] |> ignore
    // status endpoint idle -> NAK
    check "status ep NAKs when idle" (m.DataIn(0x87, Array.zeroCreate 16, 16) = UsbRc.NAK)
    // mic
    check "mic alt 1" (ctrlOut m 0x01 0x0b 1 3 [||] = 0)
    clock.Advance 1_000_000L
    let ab = Array.zeroCreate<byte> 68
    check "mic 16 samples per ms" (m.DataIn(0x86, ab, 68) = 32)
    // ---------------------------------------------------------------- B751
    let host2 = TestHost()
    let m2 = CameraModel({ CamOptions.defaults with Profile = "b751" }, clock, log, host2)
    m2.PowerOnReset()
    enumerate m2
    check "b751 two video functions" (m2.Profile.Info.Video.Length = 2)
    let ir = m2.Profile.Info.Video.[1]
    check "b751 IR UVC 1.50" (ir.BcdUvc = 0x0150)
    let rc, bos = ctrlIn m2 0x80 0x06 0x0f00 0 64
    check "b751 BOS" (rc = 41)
    let ct = m2.Profile.Info.Video.Head.Entities |> List.pick (fun e -> match e.Kind with CameraTerminal _ -> Some e.Id | _ -> None)
    let rc, pv = ctrlIn m2 0xa1 Uvc.GET_CUR 0x1100 (ct <<< 8) 1
    check "privacy open" (rc = 1 && pv.[0] = 0uy)
    let checkClosed name (camera: CameraModel) =
        for vf in camera.Profile.Info.Video do
            let terminal = vf.Entities |> List.pick (fun e -> match e.Kind with CameraTerminal _ -> Some e.Id | _ -> None)
            let rc, value = ctrlIn camera 0xa1 Uvc.GET_CUR 0x1100 ((terminal <<< 8) ||| vf.VcInterface) 1
            check $"{name} VC {vf.VcInterface}" (rc = 1 && value.[0] = 1uy)
    let closed = CameraModel({ CamOptions.defaults with Profile = "b751"; ShutterClosed = true }, clock, log, TestHost())
    enumerate closed
    checkClosed "physical shutter closed at power-on" closed
    check "privacy is read-only" (ctrlOut m2 0x21 Uvc.SET_CUR 0x1100 (ct <<< 8) [| 1uy |] < 0)
    m2.Command "shutter close" |> ignore
    let st = Array.zeroCreate<byte> 32
    let n = m2.DataIn(0x83, st, 32)
    check "privacy change interrupt" (n = 6 && st.[0] = 1uy && int st.[1] = ct && st.[3] = 0x11uy && st.[5] = 1uy)
    check "IR function interrupt too" (m2.DataIn(0x85, st, 32) = 6)
    check "wakeups for both status eps" (host2.Wakes.Contains 0x83 && host2.Wakes.Contains 0x85)
    // IR stream (GREY 640x360) 48-byte probe
    let pir = Array.zeroCreate<byte> 48
    pir.[2] <- 1uy; pir.[3] <- 1uy
    let irVs = ir.Streams.Head
    check "IR probe" (ctrlOut m2 0x21 Uvc.SET_CUR 0x0100 irVs.Number pir = 0)
    let _, pr = ctrlIn m2 0xa1 Uvc.GET_CUR 0x0100 irVs.Number 48
    ctrlOut m2 0x21 Uvc.SET_CUR 0x0200 irVs.Number pr |> ignore
    let payload = BitConverter.ToInt32(pr, 22)
    let alt, ep = irVs.Alts |> List.find (fun (_, e) -> e.Payload >= payload)
    ctrlOut m2 0x01 0x0b alt irVs.Number [||] |> ignore
    m2.Command "shutter open" |> ignore
    let frames, _ = collect m2 clock ep.Address ep.Payload 3 125_000L
    let fr = irVs.Formats.Head.Frames.Head
    check "IR frames grey size" (frames |> Seq.forall (fun (_, b, _) -> b.Length = fr.Width * fr.Height))
    // ---------------------------------------------------------------- bulk
    let host3 = TestHost()
    let m3 = CameraModel({ CamOptions.defaults with Transport = Bulk }, clock, log, host3)
    m3.PowerOnReset()
    enumerate m3
    check "bulk: VS has one alt" (m3.Profile.Info.Interfaces |> List.filter (fun i -> i.Number = 1) |> List.length = 1)
    let pb = Array.zeroCreate<byte> 26
    pb.[2] <- 1uy; pb.[3] <- 2uy   // 160x120
    BitConverter.GetBytes(333333).CopyTo(pb, 4)
    ctrlOut m3 0x21 Uvc.SET_CUR 0x0100 1 pb |> ignore
    let _, pr = ctrlIn m3 0xa1 Uvc.GET_CUR 0x0100 1 26
    ctrlOut m3 0x21 Uvc.SET_CUR 0x0200 1 pr |> ignore
    let bsz = BitConverter.ToInt32(pr, 22)
    check "bulk NAK before first frame" (m3.DataIn(0x81, Array.zeroCreate bsz, bsz) = UsbRc.NAK)
    let frames, _ = collect m3 clock 0x81 bsz 2 1_000_000L
    check "bulk frames" (frames.Count = 2 && frames |> Seq.forall (fun (_, b, _) -> b.Length = 160 * 120 * 2))
    check "bulk wakeup used" (host3.Wakes.Count > 0)
    check "no lint" (m.Lint = 0 && m2.Lint = 0 && m3.Lint = 0)
    // ---------------------------------------------------------------- W15 disconnect + bounds + DescParse
    check "w15: c270 remoteWakeup cleared on unplug"
        (ctrlOut m 0x00 0x03 1 0 [||] = 0 &&
         (snd (ctrlIn m 0x80 0x00 0 0 2)).[0] &&& 2uy <> 0uy &&
         (m.Attached -1;
          m.Configuration = 0 && m.Address = 0 &&
          (snd (ctrlIn m 0x80 0x00 0 0 2)).[0] &&& 2uy = 0uy &&
          m.DataIn(0x87, Array.zeroCreate 16, 16) = UsbRc.STALL))
    check "w15: c270 bounds guards reject short setup and invalid lengths"
        (m.Control([| 0x80uy; 0x06uy |], Array.zeroCreate 8, 8) = UsbRc.STALL &&
         m.Control(setup 0x80 0x06 0x0100 0 18, Array.zeroCreate 4, 18) = UsbRc.STALL &&
         m.Control(setup 0x80 0x06 0x0100 0 18, Array.zeroCreate 18, -1) = UsbRc.STALL &&
         m.DataIn(0x87, Array.zeroCreate 4, 16) = UsbRc.STALL &&
         m.DataIn(0x87, Array.zeroCreate 4, -1) = UsbRc.STALL)
    check "w15: b751 unplug clears queued status interrupts"
        (m2.Command "shutter close" |> ignore
         m2.Attached -1
         m2.Attached 2
         enumerate m2
         m2.DataIn(0x83, Array.zeroCreate 32, 32) = UsbRc.NAK &&
         m2.DataIn(0x85, Array.zeroCreate 32, 32) = UsbRc.NAK)
    checkClosed "physical shutter remains closed after replug" m2
    let badDescCases : (string * byte[]) list =
        [ "empty", [||]
          "short-cfg", [| 5uy; 2uy; 5uy; 0uy; 1uy |]
          "zero-len-loop", [| 9uy; 2uy; 11uy; 0uy; 0uy; 1uy; 0uy; 0x80uy; 50uy; 0uy; 4uy |]
          "one-len-loop", [| 9uy; 2uy; 11uy; 0uy; 0uy; 1uy; 0uy; 0x80uy; 50uy; 1uy; 4uy |]
          "len-past-end", [| 9uy; 2uy; 20uy; 0uy; 0uy; 1uy; 0uy; 0x80uy; 50uy; 10uy; 4uy; 0uy |]
          "vc-missing-hdr", [| 9uy; 2uy; 18uy; 0uy; 1uy; 1uy; 0uy; 0x80uy; 50uy; 9uy; 4uy; 0uy; 0uy; 0uy; 14uy; 1uy; 0uy; 0uy |]
          "vc-trunc-hdr", [| 9uy; 2uy; 23uy; 0uy; 1uy; 1uy; 0uy; 0x80uy; 50uy; 9uy; 4uy; 0uy; 0uy; 0uy; 14uy; 1uy; 0uy; 0uy; 5uy; 0x24uy; 1uy; 0uy; 1uy |]
          "vc-bad-vs-count", [| 9uy; 2uy; 30uy; 0uy; 1uy; 1uy; 0uy; 0x80uy; 50uy; 9uy; 4uy; 0uy; 0uy; 0uy; 14uy; 1uy; 0uy; 0uy;
                                12uy; 0x24uy; 1uy; 0uy; 1uy; 12uy; 0uy; 0uy; 0uy; 0uy; 0uy; 9uy |]
          "vc-trunc-entities", [| 9uy; 2uy; 76uy; 0uy; 1uy; 1uy; 0uy; 0x80uy; 50uy; 9uy; 4uy; 0uy; 0uy; 0uy; 14uy; 1uy; 0uy; 0uy;
                                  12uy; 0x24uy; 1uy; 0uy; 1uy; 12uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy;
                                  5uy; 0x24uy; 2uy; 1uy; 1uy;          // IT < 6
                                  16uy; 0x24uy; 2uy; 2uy; 1uy; 2uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 20uy; 0uy; // CT bControlSize=20 past end
                                  5uy; 0x24uy; 3uy; 3uy; 1uy;          // OT < 8
                                  5uy; 0x24uy; 5uy; 4uy; 1uy;          // PU < 8
                                  23uy; 0x24uy; 6uy; 5uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 1uy; 99uy; 1uy; // XU bNrInPins=99
                                  5uy; 0x24uy; 7uy; 6uy; 1uy |]        // EU < 7
          "vs-trunc-all", [| 9uy; 2uy; 88uy; 0uy; 2uy; 1uy; 0uy; 0x80uy; 50uy;
                             9uy; 4uy; 0uy; 0uy; 0uy; 14uy; 1uy; 0uy; 0uy;
                             13uy; 0x24uy; 1uy; 0uy; 1uy; 13uy; 0uy; 0uy; 0uy; 0uy; 0uy; 1uy; 1uy;
                             9uy; 4uy; 1uy; 0uy; 0uy; 14uy; 2uy; 0uy; 0uy;
                             12uy; 0x24uy; 1uy; 1uy; 0uy; 0uy; 0x81uy; 0uy; 0uy; 0uy; 0uy; 0uy;
                             6uy; 0x24uy; 4uy; 1uy; 0uy; 0uy;          // FORMAT_UNCOMPRESSED < 23
                             5uy; 0x24uy; 6uy; 2uy; 0uy;               // FORMAT_MJPEG < 7
                             7uy; 0x24uy; 6uy; 3uy; 1uy; 0uy; 1uy;     // valid MJPEG fmt 3
                             26uy; 0x24uy; 7uy; 1uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; // continuous missing 12 bytes
                             6uy; 0x24uy; 3uy; 1uy; 5uy; 0uy |] ]      // STILL_IMAGE_FRAME count=5 past end
    let descSafe =
        badDescCases |> List.forall (fun (label, buf) ->
            try
                let _ = DescParse.parse buf
                let _ = Profile.toBulk buf
                true
            with ex ->
                printfn "  descParse %s threw: %s" label ex.Message
                false)
    check "w15: DescParse & toBulk survive malformed/truncated descriptors" descSafe
    let vsTruncParsed = DescParse.parse (snd (List.last badDescCases))
    check "w15: DescParse keeps valid MJPEG fmt 3 while dropping truncated frames/still sizes"
        (vsTruncParsed.Video.Length = 1 &&
         vsTruncParsed.Video.Head.Streams.Length = 1 &&
         vsTruncParsed.Video.Head.Streams.Head.Formats.Length = 1 &&
         vsTruncParsed.Video.Head.Streams.Head.Formats.Head.Frames.IsEmpty &&
         vsTruncParsed.Video.Head.Streams.Head.Formats.Head.StillSizes.IsEmpty)
    // UAC2 dock audio (track A)
    Uac2Tests.run check
    for l in logs |> Seq.truncate 20 do printfn "  log: %s" l
    printfn "%s" (if failures = 0 then "ALL PASS" else $"{failures} FAILURES")
    if failures = 0 then 0 else 1

[<EntryPoint>]
let main argv = run (Array.tryHead argv)
