/// USB Audio Class 2.0 device: the audio function of the Lenovo ThinkPad
/// USB-C Dock Gen2 (17ef:30d1, "ThinkPad USB-C Dock Gen2 USB Audio"), a
/// full-speed UAC2 device behind the dock's hub with one combo headset jack:
///
///   clock 40 -> IT 36 (USB streaming, 2 ch) -> FU 37 -> OT 38 (Headset)
///   clock 39 -> IT 33 (Microphone, 1 ch)    -> FU 34 -> OT 35 (USB streaming)
///   AS 1: capture, alt 1 = 16-bit mono, EP 0x81 iso IN adaptive (96 B/ms)
///   AS 2: playback, alt 1 = 16-bit / alt 2 = 24-bit stereo, EP 0x01 iso OUT
///         adaptive (384 / 576 B/ms)
///   AC interrupt EP 0x82 (6-byte UAC2 interrupt data messages)
///   HID interface 3 (buttons), interrupt EP 0x84 (35 B)
///
/// Everything above is read from the reference descriptors
/// (Profiles/DockAudio.gen.fs, from refs/thinkpad_dock_gen2_audio_lsusb.txt).
/// What a descriptor dump cannot show is [DERIVED] (see models/usb/README.md):
/// the clock RANGE (44.1/48/96 kHz playback, 44.1/48 kHz capture: the
/// largest rates the iso packet sizes carry at 1 ms), the volume RANGEs, the
/// 56-byte HID report descriptor (consumer keys + a 34-byte vendor report:
/// 1 + 34 = the 35-byte EP 0x84 packet) and the serial string.
///
/// Wire behaviour per UAC2 (5.2 requests, 5.2.5 clock source, 5.2.5.2 /
/// 5.2.5.7 terminal connector control, 6.1 interrupt data messages):
///   CUR/RANGE on clock frequency (r/w) + clock validity (r/o); mute (r/w,
///   master) and per-channel volume (r/w) on both feature units; connector
///   CUR on IT 33 and OT 38 (bNrChannels = 0 when nothing is plugged);
///   a jack change posts one interrupt message per terminal whose connector
///   changed (bInfo 0, bAttribute CUR, wValue CONNECTOR << 8, wIndex
///   terminal << 8 | AC interface).
/// Playback: every OUT packet is parsed with the alternate setting's subslot
/// size / channel count; a 16-bit (or 24-bit with the 16-bit sample in the
/// top bytes) pcmpat pattern (L = 3n + 0x1234, R = L ^ 0x5a5a) is checked
/// frame by frame; one "uac2: playback ..." line per stream.
/// Capture: paced on the device clock at the clock's rate; the mic produces
/// the pcmpat L channel (3n + 0x1234) while a mic is plugged and unmuted,
/// silence otherwise.
namespace FakeUsb

open System
open System.Collections.Generic
open FakeUsb.Profiles

/// The device-facing surface Native/Host.fs drives (CameraModel is adapted
/// to it there).
type IUsbModel =
    abstract Name : string
    abstract ProductName : string
    abstract Speedmask : int
    abstract Lint : int
    abstract ConfigDescriptor : int -> byte[]
    abstract Control : byte[] * byte[] * int -> int
    abstract DataIn : int * byte[] * int -> int
    abstract DataOut : int * byte[] * int -> int
    abstract PortReset : unit -> unit
    abstract Attached : int -> unit
    abstract PowerOnReset : unit -> unit
    abstract Command : string -> int
    abstract Summary : unit -> string

module Uac2 =
    let CS_INTERFACE = 0x24uy
    let HEADER, INPUT_TERMINAL, OUTPUT_TERMINAL, FEATURE_UNIT, CLOCK_SOURCE = 1uy, 2uy, 3uy, 6uy, 10uy
    let CUR, RANGE = 1, 2
    // control selectors
    let CS_SAM_FREQ, CS_CLOCK_VALID = 1, 2
    let TE_CONNECTOR = 2
    let FU_MUTE, FU_VOLUME = 1, 2
    let le (n: int) (v: int64) = Array.init n (fun i -> byte (v >>> (8 * i)))
    let u16 (b: byte[]) o = int b.[o] ||| (int b.[o + 1] <<< 8)
    let u32 (b: byte[]) o = int b.[o] ||| (int b.[o + 1] <<< 8) ||| (int b.[o + 2] <<< 16) ||| (int b.[o + 3] <<< 24)

    /// [DERIVED] HID report descriptor, 56 bytes (wDescriptorLength):
    /// report 1 = Consumer volume up / down / mute / play-pause (4 bits +
    /// 4 pad); report 2 = vendor page, 34 bytes in and out.
    let hidReport : byte[] =
        [| 0x05uy; 0x0cuy; 0x09uy; 0x01uy; 0xa1uy; 0x01uy; 0x85uy; 0x01uy
           0x15uy; 0x00uy; 0x25uy; 0x01uy; 0x09uy; 0xe9uy; 0x09uy; 0xeauy
           0x09uy; 0xe2uy; 0x09uy; 0xcduy; 0x75uy; 0x01uy; 0x95uy; 0x04uy
           0x81uy; 0x02uy; 0x95uy; 0x04uy; 0x81uy; 0x01uy; 0xc0uy
           0x06uy; 0x00uy; 0xffuy; 0x09uy; 0x01uy; 0xa1uy; 0x01uy; 0x85uy; 0x02uy
           0x26uy; 0xffuy; 0x00uy; 0x75uy; 0x08uy; 0x95uy; 0x22uy; 0x09uy; 0x01uy
           0x81uy; 0x02uy; 0x09uy; 0x01uy; 0x91uy; 0x02uy; 0xc0uy |]

    /// Standard rates a clock may offer, filtered by what the linked
    /// endpoints carry ([DERIVED], see header).
    let candidateRates = [ 44100; 48000; 96000 ]

type Uac2Clock = { Id: int; Attributes: int; Controls: int; Rates: int list; mutable Rate: int }
type Uac2Terminal = { Id: int; Type: int; IsInput: bool; Clock: int; Channels: int; ChannelConfig: int; Controls: int }
type Uac2Fu =
    { Id: int; Source: int; Channels: int; Ctl: int[]
      mutable Mute: bool; Vol: int[]; VolMin: int; VolMax: int; VolRes: int }
type Uac2Alt = { Alt: int; Subslot: int; Bits: int; Channels: int; Ep: EndpointDesc }
type Uac2As = { Number: int; Terminal: int; Alts: Uac2Alt list }

/// One playback / capture stream state and its statistics.
type Uac2Stream(asIf: Uac2As, isOut: bool, clockOf: unit -> Uac2Clock, dev: IDeviceClock, log: string -> unit) =
    let mutable alt = 0
    let mutable cur : Uac2Alt option = None
    let mutable seq = 0
    // playback check
    let mutable frames = 0L
    let mutable ok = 0L
    let mutable bad = 0L
    let mutable tail = 0L
    let mutable lead = 0L
    let mutable phase = -1L
    let mutable first = -1L
    let mutable ended = false
    let mutable packets = 0L
    let mutable irregular = 0L
    let mutable firstNs = -1L
    let mutable lastNs = 0L
    // capture
    let mutable t0 = 0L
    let mutable sent = 0L
    let mutable rateAtStart = 0
    member _.Number = asIf.Number
    member _.Terminal = asIf.Terminal
    member _.Alt = alt
    member _.Endpoint = asIf.Alts |> List.tryHead |> Option.map (fun a -> a.Ep.Address) |> Option.defaultValue -1
    member _.Ok = ok
    member _.Bad = bad
    member _.Frames = frames
    member _.Streams = seq
    member this.Report() =
        match cur with
        | Some a when isOut && packets > 0L ->
            let ms = if firstNs >= 0L && lastNs > firstNs then float (lastNs - firstNs) / 1e6 else 0.0
            let measured = if ms > 0.0 then int (float frames * 1000.0 / ms) else 0
            log ($"uac2: playback seq {seq} if {asIf.Number} alt {a.Alt} rate {rateAtStart} bits {a.Bits} ch {a.Channels} " +
                 $"frames {frames} pattern ok {ok} bad {bad} tail {tail} lead-zero {lead} packets {packets} " +
                 $"irregular {irregular} measured-rate {measured} first-frame {first}")
        | Some a when not isOut && sent > 0L ->
            log ($"uac2: capture seq {seq} if {asIf.Number} alt {a.Alt} rate {rateAtStart} bits {a.Bits} ch {a.Channels} frames {sent}")
        | _ -> ()
    member this.SetAlt(a: int) : bool =
        if a = 0 then
            this.Report()
            alt <- 0
            cur <- None
            true
        else
            match asIf.Alts |> List.tryFind (fun x -> x.Alt = a) with
            | None -> false
            | Some x ->
                if alt <> 0 then this.Report()
                alt <- a
                cur <- Some x
                seq <- seq + 1
                frames <- 0L; ok <- 0L; bad <- 0L; tail <- 0L; lead <- 0L; phase <- -1L; first <- -1L; ended <- false
                packets <- 0L; irregular <- 0L; firstNs <- -1L; lastNs <- 0L
                t0 <- dev.NowNs()
                sent <- 0L
                rateAtStart <- (clockOf ()).Rate
                true
    member this.Reset() = this.SetAlt 0 |> ignore
    /// Iso OUT packet: parse and check.  Returns the bytes consumed.
    member _.Out(buf: byte[], len: int) : int =
        match cur with
        | None -> -1
        | Some a ->
            let fb = a.Subslot * a.Channels
            let n = len / fb
            let now = dev.NowNs()
            if firstNs < 0L then firstNs <- now
            lastNs <- now
            packets <- packets + 1L
            let rate = (clockOf ()).Rate
            // adaptive sink, 1 ms frames: rate/1000 frames, +-1
            let lo, hi = rate / 1000 - 1, (rate + 999) / 1000 + 1
            if n > 0 && (n < lo || n > hi) then irregular <- irregular + 1L
            for i in 0 .. n - 1 do
                let o = i * fb
                // the top 16 bits of each subslot (S16 as is; S24 = S16 << 8)
                let s16 ch =
                    let p = o + ch * a.Subslot + a.Subslot - 2
                    int buf.[p] ||| (int buf.[p + 1] <<< 8)
                let low0 ch = a.Subslot = 2 || buf.[o + ch * a.Subslot] = 0uy
                let l = s16 0
                let r = if a.Channels > 1 then s16 1 else -1
                if a.Subslot = 2 || a.Subslot = 3 then
                    if phase < 0L then
                        if l = 0 && (r = 0 || r = -1) then lead <- lead + 1L
                        else
                            // first sound: L = 3n + 0x1234 -> n
                            phase <- int64 ((((l - 0x1234) &&& 0xFFFF) * 0xAAAB) &&& 0xFFFF)
                            first <- phase
                    if phase >= 0L then
                        let el = int ((phase * 3L + 0x1234L) &&& 0xFFFFL)
                        let er = el ^^^ 0x5A5A
                        if l = el && (a.Channels < 2 || r = er) && low0 0 && (a.Channels < 2 || low0 1) && not ended then
                            ok <- ok + 1L
                        elif l = 0 && (r = 0 || r = -1) then
                            ended <- true
                            tail <- tail + 1L
                        else bad <- bad + 1L
                        phase <- phase + 1L
                frames <- frames + 1L
            len
    /// Iso IN packet (capture).
    member _.In(buf: byte[], len: int, produce: bool) : int =
        match cur with
        | None -> -1
        | Some a ->
            let fb = a.Subslot * a.Channels
            let rate = (clockOf ()).Rate
            let now = dev.NowNs()
            let due = (now - t0) * int64 rate / 1_000_000_000L
            let cap = min (len / fb) ((rate + 999) / 1000 + 1)
            let n = int (min (due - sent) (int64 cap)) |> max 0
            for i in 0 .. n - 1 do
                let k = sent + int64 i
                let v = if produce then int ((k * 3L + 0x1234L) &&& 0xFFFFL) else 0
                for ch in 0 .. a.Channels - 1 do
                    let o = i * fb + ch * a.Subslot
                    for b in 0 .. a.Subslot - 3 do buf.[o + b] <- 0uy
                    buf.[o + a.Subslot - 2] <- byte v
                    buf.[o + a.Subslot - 1] <- byte (v >>> 8)
            sent <- sent + int64 n
            n * fb

type Uac2Model(opts: CamOptions, clock: IDeviceClock, log: string -> unit, host: IUsbHost) =
    let name, device, configDesc, strings =
        match opts.Profile with
        | "dock-audio" | "thinkpad-dock-gen2-audio" | "17ef:30d1" | "headset" ->
            "dock-audio", DockAudio.device, DockAudio.config, Map.ofList DockAudio.strings
        | x -> failwith ("unknown UAC2 profile " + x)
    let ifs = DescParse.interfaces configDesc
    let cfgValue = int configDesc.[5]
    let cfgAttributes = int configDesc.[7]
    let ac = ifs |> List.find (fun i -> i.Class = 1 && i.SubClass = 1)
    let acDescs = ac.Extra |> List.filter (fun d -> d.Length >= 3 && d.[1] = Uac2.CS_INTERFACE)
    let statusEp = ac.Endpoints |> List.tryHead |> Option.map (fun e -> e.Address) |> Option.defaultValue -1
    let terminals =
        acDescs |> List.choose (fun d ->
            if d.[2] = Uac2.INPUT_TERMINAL && d.Length >= 17 then
                Some { Id = int d.[3]; Type = Uac2.u16 d 4; IsInput = true; Clock = int d.[7]
                       Channels = int d.[8]; ChannelConfig = Uac2.u32 d 9; Controls = Uac2.u16 d 14 }
            elif d.[2] = Uac2.OUTPUT_TERMINAL && d.Length >= 12 then
                Some { Id = int d.[3]; Type = Uac2.u16 d 4; IsInput = false; Clock = int d.[8]
                       Channels = 0; ChannelConfig = 0; Controls = Uac2.u16 d 9 }
            else None)
    let asIfs =
        ifs |> List.filter (fun i -> i.Class = 1 && i.SubClass = 2) |> List.groupBy (fun i -> i.Number)
        |> List.map (fun (n, alts) ->
            let parsed =
                alts |> List.choose (fun i ->
                    let gen = i.Extra |> List.tryFind (fun d -> d.Length >= 16 && d.[1] = Uac2.CS_INTERFACE && d.[2] = 1uy)
                    let fmt = i.Extra |> List.tryFind (fun d -> d.Length >= 6 && d.[1] = Uac2.CS_INTERFACE && d.[2] = 2uy)
                    match gen, fmt, List.tryHead i.Endpoints with
                    | Some g, Some f, Some e when i.Alt > 0 ->
                        Some(int g.[3], { Alt = i.Alt; Subslot = int f.[4]; Bits = int f.[5]; Channels = int g.[10]; Ep = e })
                    | _ -> None)
            let term = parsed |> List.tryHead |> Option.map fst |> Option.defaultValue -1
            { Number = n; Terminal = term; Alts = parsed |> List.map snd })
    /// streaming terminal of an AS interface -> the clock it runs on
    let termById id = terminals |> List.tryFind (fun t -> t.Id = id)
    /// bytes/ms the endpoints behind a clock can carry -> its rate list
    let clocks =
        acDescs |> List.choose (fun d ->
            if d.[2] = Uac2.CLOCK_SOURCE && d.Length >= 8 then
                let id = int d.[3]
                let maxRate =
                    asIfs |> List.filter (fun a -> match termById a.Terminal with Some t -> t.Clock = id | None -> false)
                    |> List.collect (fun a -> a.Alts |> List.map (fun x -> x.Ep.Payload / (x.Subslot * x.Channels) * 1000))
                    |> List.fold max 0
                let rates = Uac2.candidateRates |> List.filter (fun r -> (r + 999) / 1000 * 1000 <= maxRate)
                let rates = if rates.IsEmpty then [ 48000 ] else rates
                Some { Id = id; Attributes = int d.[4]; Controls = int d.[5]; Rates = rates
                       Rate = (if List.contains 48000 rates then 48000 else List.head rates) }
            else None)
    let clockById id = clocks |> List.find (fun c -> c.Id = id)
    let fus =
        acDescs |> List.choose (fun d ->
            if d.[2] = Uac2.FEATURE_UNIT && d.Length >= 10 then
                let n = (d.Length - 6) / 4
                let ctl = Array.init n (fun i -> Uac2.u32 d (5 + 4 * i))
                let id = int d.[3]
                // [DERIVED] ranges, 1/256 dB: playback -64..0 dB / 0.5 dB,
                // microphone -12..+30 dB / 0.75 dB; both start at 0 dB
                let isMic =
                    match termById (int d.[4]) with
                    | Some t -> t.IsInput && t.Type <> 0x0101
                    | None -> false
                let vmin, vmax, vres = if isMic then -12 * 256, 30 * 256, 192 else -64 * 256, 0, 128
                Some { Id = id; Source = int d.[4]; Channels = n - 1; Ctl = ctl; Mute = false
                       Vol = Array.zeroCreate n; VolMin = vmin; VolMax = vmax; VolRes = vres }
            else None)
    let fuById id = fus |> List.tryFind (fun f -> f.Id = id)
    let micTerm = terminals |> List.tryFind (fun t -> t.IsInput && t.Type = 0x0201)
    let jackTerm = terminals |> List.tryFind (fun t -> not t.IsInput && t.Type <> 0x0101)
    let playIf = asIfs |> List.tryFind (fun a -> match termById a.Terminal with Some t -> t.IsInput | None -> false)
    let capIf = asIfs |> List.tryFind (fun a -> match termById a.Terminal with Some t -> not t.IsInput | None -> false)
    let clockOfAs (a: Uac2As) () = clockById (termById a.Terminal).Value.Clock
    let streams =
        asIfs |> List.map (fun a ->
            let isOut = (match termById a.Terminal with Some t -> t.IsInput | None -> false)
            Uac2Stream(a, isOut, clockOfAs a, clock, log))
    let streamOfIf n = streams |> List.tryFind (fun s -> s.Number = n)
    let streamOfEp ep = streams |> List.tryFind (fun s -> s.Endpoint = ep)
    let hidIf = ifs |> List.tryFind (fun i -> i.Class = 3)
    let hidEp = hidIf |> Option.bind (fun i -> List.tryHead i.Endpoints) |> Option.map (fun e -> e.Address) |> Option.defaultValue -1
    let hidDesc = hidIf |> Option.bind (fun i -> i.Extra |> List.tryFind (fun d -> d.Length >= 9 && d.[1] = 0x21uy))

    // jack: what is in the combo socket
    let mutable jack = (match opts.Jack with "headphone" | "none" | "headset" as j -> j | _ -> "headset")
    let micPlugged () = jack = "headset"
    let hpPlugged () = jack <> "none"
    let status = Queue<byte[]>()
    let hid = Queue<byte[]>()

    // chapter 9 state
    let mutable address = 0
    let mutable config = 0
    let mutable remoteWakeup = false
    let alts = Dictionary<int, int>()
    let halted = HashSet<int>()
    let mutable speed = -1
    let mutable ctrlCount = 0L
    let mutable stalls = 0L
    let mutable lint = 0
    let mutable resets = 0
    let mutable jackEvents = 0
    let lintMsg (m: string) =
        lint <- lint + 1
        log ("HWLINT " + m)

    let str (i: int) =
        if i = 0 then Some [| 4uy; 3uy; 0x09uy; 0x04uy |]
        else
            match Map.tryFind i strings with
            | Some s ->
                let u = Text.Encoding.Unicode.GetBytes s
                Some(Array.append [| byte (2 + u.Length); 3uy |] u)
            | None -> None

    let resetFunctions () =
        for s in streams do s.Reset()
        alts.Clear()
        halted.Clear()
        status.Clear()
        hid.Clear()
        for c in clocks do c.Rate <- (if List.contains 48000 c.Rates then 48000 else List.head c.Rates)
        for f in fus do
            f.Mute <- false
            Array.fill f.Vol 0 f.Vol.Length 0

    let reply (data: byte[]) (len: int) (b: byte[]) =
        let n = min len b.Length
        Buffer.BlockCopy(b, 0, data, 0, n)
        n

    let connectorBlk (t: Uac2Terminal) =
        // wConnectorsDescr cluster: bNrChannels, bmChannelConfig, iChannelNames
        let plugged = if t.IsInput then micPlugged () else hpPlugged ()
        let nch, cfg =
            if not plugged then 0, 0
            elif t.IsInput then t.Channels, t.ChannelConfig
            else 2, 3
        Array.concat [ [| byte nch |]; Uac2.le 4 (int64 cfg); [| 0uy |] ]

    let standard (bmReq: int) (bReq: int) (wValue: int) (wIndex: int) (data: byte[]) (len: int) : int =
        let recip = bmReq &&& 0x1f
        let dirIn = bmReq &&& 0x80 <> 0
        match bReq, recip with
        | 0x06, 0 when dirIn ->
            let typ, idx = wValue >>> 8, wValue &&& 0xff
            match typ with
            | 1 -> reply data len device
            | 2 when idx = 0 -> reply data len configDesc
            | 3 -> (match str idx with Some b -> reply data len b | None -> UsbRc.STALL)
            // full-speed only: no device qualifier / other-speed config (USB 2.0 9.6.2); bcdUSB 2.00: no BOS
            | _ -> UsbRc.STALL
        | 0x06, 1 when dirIn ->        // HID class descriptors (HID 1.11 7.1.1)
            let typ = wValue >>> 8
            match hidIf, typ with
            | Some h, 0x22 when (wIndex &&& 0xff) = h.Number -> reply data len Uac2.hidReport
            | Some h, 0x21 when (wIndex &&& 0xff) = h.Number && hidDesc.IsSome -> reply data len hidDesc.Value
            | _ -> UsbRc.STALL
        | 0x05, 0 when not dirIn ->
            if wValue > 127 then UsbRc.STALL else (address <- wValue; 0)
        | 0x09, 0 when not dirIn ->
            if wValue = 0 || wValue = cfgValue then
                resetFunctions ()
                config <- wValue
                0
            else UsbRc.STALL
        | 0x08, 0 when dirIn -> reply data len [| byte config |]
        | 0x00, _ when dirIn ->
            match recip with
            | 0 -> reply data len [| byte ((if cfgAttributes &&& 0x40 <> 0 then 1 else 0) ||| (if remoteWakeup then 2 else 0)); 0uy |]
            | 1 -> reply data len [| 0uy; 0uy |]
            | 2 -> reply data len [| (if halted.Contains(wIndex &&& 0x8f) then 1uy else 0uy); 0uy |]
            | _ -> UsbRc.STALL
        | (0x01 | 0x03), _ when not dirIn ->
            let set = bReq = 0x03
            match recip, wValue with
            | 0, 1 when cfgAttributes &&& 0x20 <> 0 -> remoteWakeup <- set; 0
            | 2, 0 ->
                let ep = wIndex &&& 0x8f
                if set then halted.Add ep |> ignore else halted.Remove ep |> ignore
                0
            | _ -> UsbRc.STALL
        | 0x0a, 1 when dirIn ->
            if config = 0 then UsbRc.STALL
            else reply data len [| byte (match alts.TryGetValue(wIndex &&& 0xff) with | true, a -> a | _ -> 0) |]
        | 0x0b, 1 when not dirIn ->
            let n, a = wIndex &&& 0xff, wValue
            if config = 0 || not (ifs |> List.exists (fun i -> i.Number = n && i.Alt = a)) then UsbRc.STALL
            else
                alts.[n] <- a
                match streamOfIf n with
                | Some s ->
                    if a > 0 then
                        let c = (clockOfAs (asIfs |> List.find (fun x -> x.Number = n))) ()
                        log ($"uac2: if {n} alt {a} on, clock {c.Id} at {c.Rate} Hz")
                    if s.SetAlt a then 0 else UsbRc.STALL
                | None -> 0
        | _ -> UsbRc.STALL

    /// AC interface class request (UAC2 5.2.2): wValue = CS << 8 | CN,
    /// wIndex = entity << 8 | interface.
    let acRequest (bmReq: int) (bReq: int) (wValue: int) (wIndex: int) (data: byte[]) (len: int) : int =
        let dirIn = bmReq &&& 0x80 <> 0
        let entity = wIndex >>> 8
        let cs, cn = wValue >>> 8, wValue &&& 0xff
        let inp (b: byte[]) = if dirIn then reply data len b else UsbRc.STALL
        match clocks |> List.tryFind (fun c -> c.Id = entity) with
        | Some c ->
            match cs, bReq with
            | 1, 1 when dirIn -> inp (Uac2.le 4 (int64 c.Rate))
            | 1, 1 when (c.Controls &&& 3) = 3 && len = 4 ->
                let r = Uac2.u32 data 0
                if List.contains r c.Rates then
                    if r <> c.Rate then log ($"uac2: clock {c.Id} -> {r} Hz")
                    c.Rate <- r
                    0
                else UsbRc.STALL
            | 1, 2 when dirIn ->
                let n = c.Rates.Length
                inp (Array.concat (Uac2.le 2 (int64 n) :: [ for r in c.Rates -> Array.concat [ Uac2.le 4 (int64 r); Uac2.le 4 (int64 r); Uac2.le 4 0L ] ]))
            | 2, 1 when dirIn && (c.Controls &&& 0xc) <> 0 -> inp [| 1uy |]
            | _ -> UsbRc.STALL
        | None ->
            match terminals |> List.tryFind (fun t -> t.Id = entity) with
            | Some t ->
                // connector control: bits 3:2 of the terminal's bmControls
                if cs = Uac2.TE_CONNECTOR && bReq = 1 && dirIn && (t.Controls &&& 0xc) <> 0 then inp (connectorBlk t)
                else UsbRc.STALL
            | None ->
                match fuById entity with
                | Some f when cn <= f.Channels ->
                    let has sel = (f.Ctl.[cn] >>> (2 * (sel - 1))) &&& 3
                    match cs, bReq with
                    | 1, 1 when has 1 <> 0 && dirIn -> inp [| (if f.Mute then 1uy else 0uy) |]
                    | 1, 1 when has 1 = 3 && len = 1 -> f.Mute <- data.[0] <> 0uy; 0
                    | 1, 2 when has 1 <> 0 && dirIn -> inp (Array.concat [ Uac2.le 2 1L; [| 0uy; 1uy; 1uy |] ])
                    | 2, 1 when has 2 <> 0 && dirIn -> inp (Uac2.le 2 (int64 f.Vol.[cn]))
                    | 2, 1 when has 2 = 3 && len = 2 ->
                        let v = int (int16 (Uac2.u16 data 0))
                        if v < f.VolMin || v > f.VolMax then UsbRc.STALL
                        else (f.Vol.[cn] <- v; 0)
                    | 2, 2 when has 2 <> 0 && dirIn ->
                        inp (Array.concat [ Uac2.le 2 1L; Uac2.le 2 (int64 f.VolMin); Uac2.le 2 (int64 f.VolMax); Uac2.le 2 (int64 f.VolRes) ])
                    | _ -> UsbRc.STALL
                | _ -> UsbRc.STALL

    let hidRequest (bmReq: int) (bReq: int) (_wValue: int) (_wIndex: int) (data: byte[]) (len: int) : int =
        let dirIn = bmReq &&& 0x80 <> 0
        match bReq with
        | 0x0a when not dirIn -> 0                       // SET_IDLE
        | 0x02 when dirIn -> reply data len [| 0uy |]     // GET_IDLE
        | 0x01 when dirIn -> reply data len [| 1uy; 0uy |] // GET_REPORT (input 1)
        | _ -> UsbRc.STALL

    let postJack (t: Uac2Terminal) =
        status.Enqueue(Array.concat [ [| 0uy; 1uy |]; Uac2.le 2 (int64 (Uac2.TE_CONNECTOR <<< 8)); Uac2.le 2 (int64 ((t.Id <<< 8) ||| ac.Number)) ])
        if statusEp >= 0 then host.Wakeup statusEp

    member _.Name = name
    member _.ProductName = defaultArg (Map.tryFind (int device.[15]) strings) "USB Audio"
    member _.Speedmask = 1 <<< 1     // full speed
    member _.Lint = lint
    member _.Configuration = config
    member _.Clocks = clocks
    member _.FeatureUnits = fus
    member _.Terminals = terminals
    member _.Streams = streams
    member _.Jack = jack
    member _.ConfigDescriptor(value: int) = if value = cfgValue then configDesc else [||]

    member _.Control(setup: byte[], data: byte[], len: int) : int =
        ctrlCount <- ctrlCount + 1L
        if setup.Length < 8 || len < 0 || len > data.Length then
            stalls <- stalls + 1L
            UsbRc.STALL
        else
        let bmReq = int setup.[0]
        let bReq = int setup.[1]
        let wValue = int setup.[2] ||| (int setup.[3] <<< 8)
        let wIndex = int setup.[4] ||| (int setup.[5] <<< 8)
        let typ = (bmReq >>> 5) &&& 3
        let rc =
            match typ with
            | 0 -> standard bmReq bReq wValue wIndex data len
            | 1 when (bmReq &&& 0x1f) = 1 && config <> 0 ->
                let ifn = wIndex &&& 0xff
                if ifn = ac.Number then acRequest bmReq bReq wValue wIndex data len
                elif hidIf.IsSome && ifn = hidIf.Value.Number then hidRequest bmReq bReq wValue wIndex data len
                else UsbRc.STALL      // AS interfaces: bmControls 0, no requests
            | _ -> UsbRc.STALL        // endpoints: EP_GENERAL bmControls 0
        if rc < 0 then
            stalls <- stalls + 1L
            if opts.TraceCtrl || opts.Verbose then log ($"STALL {bmReq:x2} {bReq:x2} {wValue:x4} {wIndex:x4} {len}")
        elif opts.TraceCtrl then log ($"ctrl {bmReq:x2} {bReq:x2} {wValue:x4} {wIndex:x4} {len} -> {rc}")
        rc

    member _.DataIn(ep: int, buf: byte[], len: int) : int =
        if config = 0 || len < 0 || len > buf.Length || halted.Contains ep then UsbRc.STALL
        elif ep = statusEp then
            if status.Count = 0 then UsbRc.NAK
            else
                let m = status.Dequeue()
                let n = min len m.Length
                Buffer.BlockCopy(m, 0, buf, 0, n)
                n
        elif ep = hidEp then
            if hid.Count = 0 then UsbRc.NAK
            else
                let m = hid.Dequeue()
                let n = min len m.Length
                Buffer.BlockCopy(m, 0, buf, 0, n)
                n
        else
            match streamOfEp ep with
            | Some s when s.Alt = 0 ->
                lintMsg ($"iso IN on EP {ep:x2} while interface {s.Number} is at alt 0")
                UsbRc.STALL
            | Some s ->
                let muted = fus |> List.exists (fun f -> f.Source = (match micTerm with Some t -> t.Id | None -> -1) && f.Mute)
                s.In(buf, len, micPlugged () && not muted)
            | None -> UsbRc.STALL

    member _.DataOut(ep: int, buf: byte[], len: int) : int =
        if config = 0 || len < 0 || len > buf.Length || halted.Contains ep then UsbRc.STALL
        else
            match streamOfEp ep with
            | Some s when s.Alt = 0 ->
                lintMsg ($"iso OUT on EP {ep:x2} while interface {s.Number} is at alt 0")
                UsbRc.STALL
            | Some s -> s.Out(buf, len)
            | None -> UsbRc.STALL

    member _.PortReset() =
        resets <- resets + 1
        address <- 0
        config <- 0
        remoteWakeup <- false
        resetFunctions ()

    member _.Attached(sp: int) =
        speed <- sp
        if sp < 0 then
            address <- 0
            config <- 0
            remoteWakeup <- false
            resetFunctions ()
        log (if sp < 0 then "cable unplugged" else "cable plugged, speed " + string sp)

    member _.PowerOnReset() =
        address <- 0
        config <- 0
        remoteWakeup <- false
        resetFunctions ()

    /// Plug something into the combo jack: headset (TRRS: headphones + mic),
    /// headphone (TRS), none.  One interrupt message per terminal whose
    /// connector changed.
    member _.SetJack(j: string) =
        let oldMic, oldHp = micPlugged (), hpPlugged ()
        jack <- j
        jackEvents <- jackEvents + 1
        log ($"uac2: jack {j}")
        if config <> 0 then
            match jackTerm with
            | Some t when hpPlugged () <> oldHp -> postJack t
            | _ -> ()
            match micTerm with
            | Some t when micPlugged () <> oldMic -> postJack t
            | _ -> ()

    /// Headset button: HID report 1 press then release.
    member _.Button(key: string) =
        let bit =
            match key with
            | "vol-up" -> 1 | "vol-down" -> 2 | "mute" -> 4 | "play" -> 8 | _ -> 0
        if bit = 0 then 1
        else
            hid.Enqueue [| 1uy; byte bit |]
            hid.Enqueue [| 1uy; 0uy |]
            if hidEp >= 0 && config <> 0 then host.Wakeup hidEp
            0

    member _.Summary() =
        let ss = streams |> List.map (fun s -> $"if{s.Number}:streams={s.Streams},ok={s.Ok},bad={s.Bad}") |> String.concat " "
        $"ctrl={ctrlCount} stalls={stalls} resets={resets} lint={lint} jack={jack} jack-events={jackEvents} {ss}"

    member this.Command(cmd: string) : int =
        let w = cmd.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries) |> List.ofArray
        match w with
        | [ "unplug" ] -> host.SetAttached false; 0
        | [ "plug" ] -> host.SetAttached true; 0
        | [ "jack"; ("headset" | "headphone" | "none" as j) ] -> this.SetJack j; 0
        | [ "button"; k ] -> this.Button k
        | [ "wakeup" ] -> host.RemoteWakeup(); 0
        | [ "status" ] -> log ("status " + this.Summary()); 0
        | _ -> log ("unknown ctl command: " + cmd); 1

    member this.Finish() = for s in streams do s.Report()

    interface IUsbModel with
        member this.Name = this.Name
        member this.ProductName = this.ProductName
        member this.Speedmask = this.Speedmask
        member this.Lint = this.Lint
        member this.ConfigDescriptor v = this.ConfigDescriptor v
        member this.Control(s, d, l) = this.Control(s, d, l)
        member this.DataIn(e, b, l) = this.DataIn(e, b, l)
        member this.DataOut(e, b, l) = this.DataOut(e, b, l)
        member this.PortReset() = this.PortReset()
        member this.Attached sp = this.Attached sp
        member this.PowerOnReset() = this.PowerOnReset()
        member this.Command c = this.Command c
        member this.Summary() = this.Summary()

module UsbModels =
    let isUac2 (profile: string) =
        match profile with
        | "dock-audio" | "thinkpad-dock-gen2-audio" | "17ef:30d1" | "headset" -> true
        | _ -> false
