/// Unit tests of the UAC2 dock audio model (Uac2.fs) without QEMU:
/// descriptors, chapter 9 for a full-speed device, clock / feature unit /
/// connector requests, jack interrupts, playback pattern check (16 and
/// 24 bit), capture pacing + pattern, HID report descriptor and buttons.
module FakeUsb.Uac2Tests

open System
open FakeUsb

type private Host() =
    member val Wakes = Collections.Generic.List<int>()
    interface IUsbHost with
        member this.Wakeup ep = this.Wakes.Add ep
        member _.SetAttached _ = ()
        member _.RemoteWakeup() = ()

let private setup (bm: int) (req: int) (v: int) (i: int) (l: int) =
    [| byte bm; byte req; byte v; byte (v >>> 8); byte i; byte (i >>> 8); byte l; byte (l >>> 8) |]

let run (check: string -> bool -> unit) =
    let clock = ManualClock()
    let logs = Collections.Generic.List<string>()
    let host = Host()
    let m = Uac2Model({ CamOptions.defaults with Profile = "dock-audio" }, clock, logs.Add, host)
    let ctrlIn bm req v i l =
        let buf = Array.zeroCreate<byte> l
        let rc = m.Control(setup bm req v i l, buf, l)
        rc, (if rc > 0 then buf.[0 .. rc - 1] else [||])
    let ctrlOut bm req v i (data: byte[]) = m.Control(setup bm req v i data.Length, Array.copy data, data.Length)
    let u32 (b: byte[]) o = BitConverter.ToInt32(b, o)
    m.PowerOnReset()
    // ---------------------------------------------------------------- chapter 9
    let rc, dev = ctrlIn 0x80 0x06 0x0100 0 18
    check "uac2: device descriptor 17ef:30d1" (rc = 18 && dev.[8] = 0xefuy && dev.[9] = 0x17uy && dev.[10] = 0xd1uy && dev.[11] = 0x30uy)
    let rc, cfg = ctrlIn 0x80 0x06 0x0200 0 0x151
    check "uac2: config 337 bytes, UAC2 AC header" (rc = 337 && cfg.Length = 337)
    check "uac2: full speed only (no qualifier)" (fst (ctrlIn 0x80 0x06 0x0600 0 10) = UsbRc.STALL && m.Speedmask = 2)
    check "uac2: class request before SET_CONFIGURATION stalls" (fst (ctrlIn 0xa1 1 0x0100 (40 <<< 8) 4) = UsbRc.STALL)
    ctrlOut 0x00 0x05 7 0 [||] |> ignore
    check "uac2: SET_CONFIGURATION 1" (ctrlOut 0x00 0x09 1 0 [||] = 0)
    // ---------------------------------------------------------------- clocks
    let rc, r40 = ctrlIn 0xa1 2 0x0100 (40 <<< 8) 2
    check "uac2: playback clock RANGE count 3" (rc = 2 && r40.[0] = 3uy)
    let rc, r40 = ctrlIn 0xa1 2 0x0100 (40 <<< 8) (2 + 3 * 12)
    check "uac2: playback rates 44.1/48/96 kHz" (rc = 38 && u32 r40 2 = 44100 && u32 r40 14 = 48000 && u32 r40 26 = 96000)
    let _, r39 = ctrlIn 0xa1 2 0x0100 (39 <<< 8) 26
    check "uac2: capture rates 44.1/48 kHz" (r39.[0] = 2uy && u32 r39 14 = 48000)
    check "uac2: clock valid" (snd (ctrlIn 0xa1 1 0x0200 (40 <<< 8) 1) = [| 1uy |])
    check "uac2: clock SET_CUR 96000" (ctrlOut 0x21 1 0x0100 (40 <<< 8) (BitConverter.GetBytes 96000) = 0)
    check "uac2: clock GET_CUR 96000" (u32 (snd (ctrlIn 0xa1 1 0x0100 (40 <<< 8) 4)) 0 = 96000)
    check "uac2: clock SET_CUR 32000 stalls" (ctrlOut 0x21 1 0x0100 (40 <<< 8) (BitConverter.GetBytes 32000) = UsbRc.STALL)
    ctrlOut 0x21 1 0x0100 (40 <<< 8) (BitConverter.GetBytes 48000) |> ignore
    // ---------------------------------------------------------------- feature units
    check "uac2: FU 37 mute set" (ctrlOut 0x21 1 0x0100 (37 <<< 8) [| 1uy |] = 0)
    check "uac2: FU 37 mute get" (snd (ctrlIn 0xa1 1 0x0100 (37 <<< 8) 1) = [| 1uy |])
    ctrlOut 0x21 1 0x0100 (37 <<< 8) [| 0uy |] |> ignore
    let _, vr = ctrlIn 0xa1 2 0x0201 (37 <<< 8) 8
    check "uac2: FU 37 volume RANGE" (vr.Length = 8 && vr.[0] = 1uy && int (BitConverter.ToInt16(vr, 2)) = -64 * 256)
    check "uac2: FU 37 volume ch 1 set" (ctrlOut 0x21 1 0x0201 (37 <<< 8) (BitConverter.GetBytes(int16 (-10 * 256))) = 0)
    check "uac2: volume out of range stalls" (ctrlOut 0x21 1 0x0201 (37 <<< 8) (BitConverter.GetBytes(int16 (5 * 256))) = UsbRc.STALL)
    check "uac2: master volume not present" (fst (ctrlIn 0xa1 1 0x0200 (37 <<< 8) 2) = UsbRc.STALL)
    check "uac2: FU 34 (mic) volume range" (int (BitConverter.ToInt16(snd (ctrlIn 0xa1 2 0x0201 (34 <<< 8) 8), 4)) = 30 * 256)
    check "uac2: FU 34 (mic) volume out of range stalls" (ctrlOut 0x21 1 0x0201 (34 <<< 8) (BitConverter.GetBytes(int16 (35 * 256))) = UsbRc.STALL)
    check "uac2: invalid SET_INTERFACE alt stalls" (ctrlOut 0x01 0x0b 9 2 [||] = UsbRc.STALL)
    // ---------------------------------------------------------------- connectors + jack
    let conn id = snd (ctrlIn 0xa1 1 0x0200 (id <<< 8) 6)
    check "uac2: headset: mic connector 1 ch" (conn 33 = [| 1uy; 1uy; 0uy; 0uy; 0uy; 0uy |])
    check "uac2: headset: headset connector 2 ch" (conn 38 = [| 2uy; 3uy; 0uy; 0uy; 0uy; 0uy |])
    check "uac2: status EP NAKs when idle" (m.DataIn(0x82, Array.zeroCreate 6, 6) = UsbRc.NAK)
    m.Command "jack headphone" |> ignore
    let msg = Array.zeroCreate<byte> 6
    let n1 = m.DataIn(0x82, msg, 6)
    check "uac2: jack headphone -> one message for IT 33" (n1 = 6 && msg = [| 0uy; 1uy; 0uy; 2uy; 0uy; 33uy |] && m.DataIn(0x82, msg, 6) = UsbRc.NAK)
    check "uac2: status wakeup" (host.Wakes.Contains 0x82)
    check "uac2: headphone: mic connector empty" ((conn 33).[0] = 0uy && (conn 38).[0] = 2uy)
    m.Command "jack none" |> ignore
    check "uac2: jack none -> message for OT 38" (m.DataIn(0x82, msg, 6) = 6 && msg.[5] = 38uy && (conn 38).[0] = 0uy)
    m.Command "jack headset" |> ignore
    let a = m.DataIn(0x82, msg, 6)
    let b = m.DataIn(0x82, Array.zeroCreate 6, 6)
    check "uac2: jack headset -> two messages" (a = 6 && b = 6)
    // ---------------------------------------------------------------- playback
    let play (alt: int) (subslot: int) (frames: int) =
        check $"uac2: playback alt {alt}" (ctrlOut 0x01 0x0b alt 2 [||] = 0)
        let mutable k = 0
        let pkt = Array.zeroCreate<byte> (48 * 2 * subslot)
        for ms in 0 .. frames / 48 + 9 do
            clock.Advance 1_000_000L
            for i in 0 .. 47 do
                let l, r =
                    if k < frames then (k * 3 + 0x1234) &&& 0xFFFF, ((k * 3 + 0x1234) &&& 0xFFFF) ^^^ 0x5A5A
                    else 0, 0
                let o = i * 2 * subslot
                for ch, v in [ 0, l; 1, r ] do
                    let p = o + ch * subslot
                    if subslot = 3 then pkt.[p] <- 0uy
                    pkt.[p + subslot - 2] <- byte v
                    pkt.[p + subslot - 1] <- byte (v >>> 8)
                k <- k + 1
            m.DataOut(0x01, pkt, pkt.Length) |> ignore
        ctrlOut 0x01 0x0b 0 2 [||] |> ignore
    play 1 2 4800
    let line = logs |> Seq.tryFindBack (fun l -> l.StartsWith "uac2: playback")
    check "uac2: 16-bit playback pattern exact" (line |> Option.exists (fun l -> l.Contains "pattern ok 4800 bad 0" && l.Contains "irregular 0"))
    play 2 3 4800
    let line = logs |> Seq.tryFindBack (fun l -> l.StartsWith "uac2: playback")
    check "uac2: 24-bit playback pattern exact" (line |> Option.exists (fun l -> l.Contains "bits 24" && l.Contains "pattern ok 4800 bad 0"))
    // ---------------------------------------------------------------- capture
    check "uac2: capture alt 1" (ctrlOut 0x01 0x0b 1 1 [||] = 0)
    let cap = Array.zeroCreate<byte> 96
    let mutable got = 0
    let mutable okc = true
    for _ in 0 .. 99 do
        clock.Advance 1_000_000L
        let n = m.DataIn(0x81, cap, 96)
        for i in 0 .. n / 2 - 1 do
            let v = int cap.[2 * i] ||| (int cap.[2 * i + 1] <<< 8)
            if v <> ((got * 3 + 0x1234) &&& 0xFFFF) then okc <- false
            got <- got + 1
    check "uac2: capture paced (4800 frames in 100 ms)" (got = 4800)
    check "uac2: capture pattern" okc
    m.Command "jack headphone" |> ignore
    clock.Advance 1_000_000L
    let n = m.DataIn(0x81, cap, 96)
    check "uac2: no mic -> silence" (n = 96 && cap |> Array.forall ((=) 0uy))
    ctrlOut 0x01 0x0b 0 1 [||] |> ignore
    check "uac2: iso IN at alt 0 is a lint" (m.DataIn(0x81, cap, 96) = UsbRc.STALL && m.Lint = 1)
    check "uac2: iso OUT at alt 0 is a lint" (m.DataOut(0x01, Array.zeroCreate 192, 192) = UsbRc.STALL && m.Lint = 2)
    // ---------------------------------------------------------------- mute + reset + unplug/replug
    m.Command "jack headset" |> ignore
    m.DataIn(0x82, msg, 6) |> ignore
    m.DataIn(0x82, msg, 6) |> ignore
    check "uac2: FU 34 (mic) mute set" (ctrlOut 0x21 1 0x0100 (34 <<< 8) [| 1uy |] = 0)
    check "uac2: capture alt 1 (muted)" (ctrlOut 0x01 0x0b 1 1 [||] = 0)
    clock.Advance 1_000_000L
    let nm = m.DataIn(0x81, cap, 96)
    check "uac2: muted mic -> silence" (nm = 96 && cap |> Array.forall ((=) 0uy))
    ctrlOut 0x21 1 0x0100 (34 <<< 8) [| 0uy |] |> ignore
    // PortReset clears configuration, active alts, and stalls class requests.
    check "uac2: playback alt 1 before reset" (ctrlOut 0x01 0x0b 1 2 [||] = 0)
    m.PortReset()
    check "uac2: class request after PortReset stalls" (fst (ctrlIn 0xa1 1 0x0100 (40 <<< 8) 4) = UsbRc.STALL)
    check "uac2: iso OUT after PortReset stalls" (m.DataOut(0x01, Array.zeroCreate 192, 192) = UsbRc.STALL)
    check "uac2: iso IN after PortReset stalls" (m.DataIn(0x81, cap, 96) = UsbRc.STALL)
    // Unplug/replug clears configuration and allows clean re-enumeration.
    check "uac2: re-configure after reset" (ctrlOut 0x00 0x09 1 0 [||] = 0)
    check "uac2: capture alt 1 before unplug" (ctrlOut 0x01 0x0b 1 1 [||] = 0)
    m.Command "jack headphone" |> ignore
    m.Attached -1
    check "uac2: class request while unplugged stalls" (fst (ctrlIn 0xa1 1 0x0100 (40 <<< 8) 4) = UsbRc.STALL)
    check "uac2: iso IN while unplugged stalls" (m.DataIn(0x81, cap, 96) = UsbRc.STALL)
    m.Attached 1
    check "uac2: re-configure after replug" (ctrlOut 0x00 0x09 1 0 [||] = 0)
    check "uac2: status EP NAKs after replug" (m.DataIn(0x82, msg, 6) = UsbRc.NAK)
    play 1 2 480
    let lineAfter = logs |> Seq.tryFindBack (fun l -> l.StartsWith "uac2: playback")
    check "uac2: playback after replug exact" (lineAfter |> Option.exists (fun l -> l.Contains "pattern ok 480 bad 0"))
    // Capture resumes cleanly after unplug/replug with headset restored.
    m.Command "jack headset" |> ignore
    m.DataIn(0x82, msg, 6) |> ignore
    check "uac2: capture alt 1 after replug" (ctrlOut 0x01 0x0b 1 1 [||] = 0)
    clock.Advance 1_000_000L
    check "uac2: capture after replug delivers 48 frames" (m.DataIn(0x81, cap, 96) = 96)
    ctrlOut 0x01 0x0b 0 1 [||] |> ignore
    // ---------------------------------------------------------------- HID
    let _, hd = ctrlIn 0x81 0x06 0x2100 3 9
    let rlen = int hd.[7] ||| (int hd.[8] <<< 8)
    let rc, rep = ctrlIn 0x81 0x06 0x2200 3 rlen
    check "uac2: HID report descriptor = wDescriptorLength (56)" (rlen = 56 && rc = 56 && rep.Length = 56)
    check "uac2: HID SET_IDLE" (ctrlOut 0x21 0x0a 0 3 [||] = 0)
    check "uac2: HID EP NAK idle" (m.DataIn(0x84, Array.zeroCreate 35, 35) = UsbRc.NAK)
    m.Command "button vol-up" |> ignore
    let hb = Array.zeroCreate<byte> 35
    let p1 = m.DataIn(0x84, hb, 35)
    let first = hb.[0 .. 1]
    let p2 = m.DataIn(0x84, hb, 35)
    check "uac2: button press + release reports" (p1 = 2 && first = [| 1uy; 1uy |] && p2 = 2 && hb.[1] = 0uy)
    // Additional edge cases: clock rate transitions, unknown entity/rate stalls,
    // double PortReset idempotence, and all supported HID button mappings.
    check "uac2: clock switch 44100->48000->96000"
        (ctrlOut 0x21 1 0x0100 (40 <<< 8) (BitConverter.GetBytes 44100) = 0 &&
         u32 (snd (ctrlIn 0xa1 1 0x0100 (40 <<< 8) 4)) 0 = 44100 &&
         ctrlOut 0x21 1 0x0100 (40 <<< 8) (BitConverter.GetBytes 48000) = 0 &&
         u32 (snd (ctrlIn 0xa1 1 0x0100 (40 <<< 8) 4)) 0 = 48000 &&
         ctrlOut 0x21 1 0x0100 (40 <<< 8) (BitConverter.GetBytes 96000) = 0 &&
         u32 (snd (ctrlIn 0xa1 1 0x0100 (40 <<< 8) 4)) 0 = 96000)
    check "uac2: truncated clock SET_CUR stalls"
        (ctrlOut 0x21 1 0x0100 (40 <<< 8) [| 0x80uy; 0xBBuy |] = UsbRc.STALL)
    check "uac2: unknown entity GET_CUR stalls"
        (fst (ctrlIn 0xa1 1 0x0100 (99 <<< 8) 4) = UsbRc.STALL)
    check "uac2: button vol-down/mute/play bit mappings"
        (let btnOk name bit =
            m.Command ($"button {name}") |> ignore
            let b = Array.zeroCreate<byte> 35
            let n1 = m.DataIn(0x84, b, 35)
            let pressed = b.[1]
            let n2 = m.DataIn(0x84, b, 35)
            n1 = 2 && pressed = bit && n2 = 2 && b.[1] = 0uy
         btnOk "vol-down" 2uy && btnOk "mute" 4uy && btnOk "play" 8uy)
    check "uac2: unknown button command rejected" (m.Command "button bogus" <> 0)
    // Jack transition none -> headset mid-capture recovers audio without stale silence.
    check "uac2: jack none mid-capture silences"
        (m.Command "jack headset" |> ignore
         while m.DataIn(0x82, msg, 6) > 0 do ()
         ctrlOut 0x01 0x0b 1 1 [||] = 0 &&
         (m.Command "jack none" |> ignore; clock.Advance 1_000_000L; m.DataIn(0x81, cap, 96) = 96 && Array.forall ((=) 0uy) cap))
    check "uac2: jack headset mid-capture restores nonzero samples"
        (m.Command "jack headset" |> ignore
         while m.DataIn(0x82, msg, 6) > 0 do ()
         clock.Advance 1_000_000L
         m.DataIn(0x81, cap, 96) = 96 && Array.exists ((<>) 0uy) cap)
    ctrlOut 0x01 0x0b 0 1 [||] |> ignore
    // Double PortReset is idempotent and clears configuration.
    m.PortReset()
    m.PortReset()
    check "uac2: double PortReset leaves class requests stalled"
        (fst (ctrlIn 0xa1 1 0x0100 (40 <<< 8) 4) = UsbRc.STALL)
    // W15: unplug clears queued HID/status packets, stalls class requests, and bounds checks.
    check "uac2: W15 re-configure; remote wakeup stalls (bmAttributes 0x80)"
        (ctrlOut 0x00 0x09 1 0 [||] = 0 &&
         ctrlOut 0x00 0x03 1 0 [||] = UsbRc.STALL &&
         (snd (ctrlIn 0x80 0x00 0 0 2)).[0] &&& 2uy = 0uy)
    m.Command "button vol-up" |> ignore
    m.Command "jack headphone" |> ignore
    check "uac2: W15 report-only HID stalls SET_PROTOCOL"
        (ctrlOut 0x21 0x0b 0 3 [||] = UsbRc.STALL)
    m.Attached -1
    check "uac2: W15 unplug clears config, HID/status, stalls SET_IDLE/SET_PROTOCOL and intr EPs"
        (m.Configuration = 0 &&
         ctrlOut 0x21 0x0a 0 3 [||] = UsbRc.STALL &&
         ctrlOut 0x21 0x0b 0 3 [||] = UsbRc.STALL &&
         (snd (ctrlIn 0x80 0x00 0 0 2)).[0] &&& 2uy = 0uy &&
         m.DataIn(0x82, msg, 6) = UsbRc.STALL &&
         m.DataIn(0x84, Array.zeroCreate 35, 35) = UsbRc.STALL)
    m.Attached 1
    ctrlOut 0x00 0x09 1 0 [||] |> ignore
    check "uac2: W15 no stale HID/status reports after replug"
        (m.DataIn(0x82, msg, 6) = UsbRc.NAK &&
         m.DataIn(0x84, Array.zeroCreate 35, 35) = UsbRc.NAK)
    check "uac2: W15 bounds guards reject short setup and invalid lengths"
        (m.Control([| 0x80uy; 0x06uy |], Array.zeroCreate 8, 8) = UsbRc.STALL &&
         m.Control(setup 0x80 0x06 0x0100 0 18, Array.zeroCreate 4, 18) = UsbRc.STALL &&
         m.Control(setup 0x80 0x06 0x0100 0 18, Array.zeroCreate 18, -1) = UsbRc.STALL &&
         m.DataIn(0x84, Array.zeroCreate 4, 16) = UsbRc.STALL &&
         m.DataIn(0x84, Array.zeroCreate 4, -1) = UsbRc.STALL &&
         m.DataOut(0x01, Array.zeroCreate 4, 16) = UsbRc.STALL &&
         m.DataOut(0x01, Array.zeroCreate 4, -1) = UsbRc.STALL)
    for l in logs |> Seq.filter (fun l -> l.StartsWith "uac2: playback") do printfn "  log: %s" l
