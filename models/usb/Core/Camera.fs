/// The USB device: chapter 9 standard requests, the UVC functions (VC
/// controls, status interrupt endpoint, VS streams), the C270's UAC1
/// microphone and the B751's DFU interface.  Wire-level entry points:
/// Control (EP0), DataIn/DataOut (other endpoints), PortReset, Attached.
namespace FakeUsb

open System
open System.Collections.Generic

/// What the model needs from the USB host (QEMU's fsc-usb-model device).
type IUsbHost =
    /// IN data ready on an endpoint that NAKed
    abstract Wakeup : ep: int -> unit
    /// plug/unplug the cable
    abstract SetAttached : bool -> unit
    abstract RemoteWakeup : unit -> unit

module UsbRc =
    let STALL = -1
    let NAK = -2

/// One UVC function: its VC interface, controls, status endpoint, streams.
type UvcFunction(vf: VideoFunction, specs: CtrlSpec list, opts: CamOptions, bulk: bool, clock: IDeviceClock,
                   log: string -> unit, host: IUsbHost, shutter: unit -> bool) =
    let ctrls = Dictionary<struct (int * int), Control>()
    do for s in specs do ctrls.[struct (s.Entity, s.Selector)] <- Control(s)
    let streams =
        vf.Streams |> List.map (fun vs ->
            VsStream(vs, vf.BcdUvc, vf.ClockHz, opts, bulk, clock, log, shutter, host.Wakeup))
    let status = Queue<byte[]>()
    let mutable errorCode = 0
    let mutable powerMode = 0uy
    let entityIds = vf.Entities |> List.map (fun e -> e.Id) |> Set.ofList
    let mutable setCount = 0

    member _.VcInterface = vf.VcInterface
    member _.Desc = vf
    member _.Streams = streams
    member _.Controls = ctrls
    member _.StatusEp = vf.StatusEndpoint |> Option.map (fun e -> e.Address)
    member _.SetCount = setCount

    member _.Reset() =
        for c in ctrls.Values do c.Reset()
        for s in streams do s.Reset()
        status.Clear()
        errorCode <- 0

    /// Queue a status interrupt packet (UVC 1.5 section 2.4.2.2).
    member _.PostStatus(pkt: byte[]) =
        status.Enqueue pkt
        match vf.StatusEndpoint with
        | Some e -> host.Wakeup e.Address
        | None -> ()

    /// Control change (bAttribute 0 = value) from the device side.
    member this.ControlChanged(entity: int, sel: int) =
        match ctrls.TryGetValue(struct (entity, sel)) with
        | true, c ->
            this.PostStatus(Array.concat [ [| 1uy; byte entity; 0uy; byte sel; 0uy |]; c.Cur ])
        | _ -> ()

    /// VS button (bStatusType 2, bEvent 0 = button press, value 1/0).
    member this.Button(pressed: bool) =
        match streams with
        | s :: _ -> this.PostStatus [| 2uy; byte s.Number; 0uy; (if pressed then 1uy else 0uy) |]
        | [] -> ()

    member _.StatusIn(buf: byte[], len: int) =
        if status.Count = 0 then UsbRc.NAK
        else
            let p = status.Dequeue()
            let n = min len p.Length
            Buffer.BlockCopy(p, 0, buf, 0, n)
            n

    member _.SetPrivacy(v: bool) =
        let mutable hit = None
        for kv in ctrls do
            if kv.Value.Spec.Selector = Uvc.CT_PRIVACY && kv.Value.Spec.Name = "privacy" then
                kv.Value.Cur <- [| (if v then 1uy else 0uy) |]
                let struct (e, _) = kv.Key
                hit <- Some e
        hit

    /// Class request to the VC interface (wIndex high byte = entity).
    member this.VcRequest(req: int, entity: int, sel: int, data: byte[], len: int) : Result<byte[], int> =
        let r =
            if entity = 0 then
                match sel with
                | 0x02 ->       // VC_REQUEST_ERROR_CODE_CONTROL
                    if req = Uvc.GET_CUR then Ok [| byte errorCode |]
                    elif req = Uvc.GET_INFO then Ok [| 0x01uy |]
                    else Error Uvc.ERR_INVALID_REQUEST
                | 0x01 ->       // VC_VIDEO_POWER_MODE_CONTROL
                    if req = Uvc.GET_CUR then Ok [| powerMode |]
                    elif req = Uvc.GET_INFO then Ok [| 0x03uy |]
                    elif req = Uvc.SET_CUR && len = 1 then
                        powerMode <- data.[0]
                        Ok [||]
                    else Error Uvc.ERR_INVALID_REQUEST
                | _ -> Error Uvc.ERR_INVALID_CONTROL
            elif not (entityIds.Contains entity) then Error Uvc.ERR_INVALID_UNIT
            else
                match ctrls.TryGetValue(struct (entity, sel)) with
                | false, _ -> Error Uvc.ERR_INVALID_CONTROL
                | true, c ->
                    let s = c.Spec
                    let need = if req = Uvc.GET_LEN then 2 elif req = Uvc.GET_INFO then 1 else s.Len
                    if len <> need then Error Uvc.ERR_INVALID_REQUEST
                    else
                        let opt (v: byte[] option) = match v with Some b -> Ok(Array.copy b) | None -> Error Uvc.ERR_INVALID_REQUEST
                        match req with
                        | r when r = Uvc.GET_CUR -> if s.Info &&& Uvc.INFO_GET <> 0 then Ok(Array.copy c.Cur) else Error Uvc.ERR_INVALID_REQUEST
                        | r when r = Uvc.GET_INFO -> Ok [| byte s.Info |]
                        | r when r = Uvc.GET_LEN -> Ok(Uvc.le 2 (int64 s.Len))
                        | r when r = Uvc.GET_MIN -> opt s.Min
                        | r when r = Uvc.GET_MAX -> opt s.Max
                        | r when r = Uvc.GET_RES -> opt s.Res
                        | r when r = Uvc.GET_DEF -> opt s.Def
                        | r when r = Uvc.SET_CUR ->
                            match c.Check data with
                            | Some e -> Error e
                            | None ->
                                c.Cur <- data
                                setCount <- setCount + 1
                                if opts.TraceCtrl then log ($"SET_CUR {s.Name} (unit {entity}) = {Uvc.rd data s.Signed}")
                                Ok [||]
                        | _ -> Error Uvc.ERR_INVALID_REQUEST
        errorCode <- (match r with Ok _ -> Uvc.ERR_NONE | Error e -> e)
        r

    member _.VsRequest(s: VsStream, req: int, sel: int, data: byte[], len: int) =
        let r = s.Request(req, sel, data, len)
        errorCode <- (match r with Ok _ -> Uvc.ERR_NONE | Error e -> e)
        r

/// UAC1 microphone (C270: IT 1 mic -> FU 5 mute/volume -> OT 3 streaming).
type Microphone(cfg: ConfigInfo, clock: IDeviceClock, log: string -> unit) =
    let ac = cfg.Interfaces |> List.tryFind (fun i -> i.Class = 1 && i.SubClass = 1)
    let asAlts = cfg.Interfaces |> List.filter (fun i -> i.Class = 1 && i.SubClass = 2)
    let fuId =
        ac |> Option.bind (fun i -> i.Extra |> List.tryFind (fun d -> d.Length >= 4 && d.[1] = 0x24uy && d.[2] = 6uy))
           |> Option.map (fun d -> int d.[3]) |> Option.defaultValue -1
    /// rate of an AS alt from its FORMAT_TYPE descriptor (tSamFreq[0])
    let rateOf (i: InterfaceDesc) =
        i.Extra |> List.tryPick (fun d ->
            if d.Length >= 11 && d.[1] = 0x24uy && d.[2] = 2uy then Some(int d.[8] ||| (int d.[9] <<< 8) ||| (int d.[10] <<< 16))
            else None) |> Option.defaultValue 16000
    let mutable mute = 0uy
    // UAC1 volume in 1/256 dB; C270 reports 1536..7680 res 1 (snd-usb-audio
    // fixes res to 384 for this ID)
    let volMin, volMax, volRes = 0x0600, 0x1e00, 1
    let mutable vol = 0x1400
    let mutable alt = 0
    let mutable rate = 16000
    let mutable t0 = 0L
    let mutable sent = 0L
    let mutable packets = 0L
    member _.AsInterface = asAlts |> List.tryHead |> Option.map (fun i -> i.Number) |> Option.defaultValue -1
    member _.AcInterface = ac |> Option.map (fun i -> i.Number) |> Option.defaultValue -1
    member _.Endpoint =
        asAlts |> List.tryPick (fun i -> i.Endpoints |> List.tryHead) |> Option.map (fun e -> e.Address) |> Option.defaultValue -1
    member _.Reset() =
        alt <- 0
        mute <- 0uy
        vol <- 0x1400
    member _.SetAlt(a: int) =
        match asAlts |> List.tryFind (fun i -> i.Alt = a) with
        | None -> false
        | Some i ->
            alt <- a
            if a > 0 then
                rate <- rateOf i
                t0 <- clock.NowNs()
                sent <- 0L
                log ($"mic: stream on alt {a} ({rate} Hz)")
            elif packets > 0L then log ($"mic: stream off after {packets} packets")
            true
    /// Feature unit request: wValue = CS << 8 | CN.
    member _.FuRequest(bReq: int, unitId: int, cs: int, data: byte[], len: int) : Result<byte[], int> =
        if unitId <> fuId then Error 0
        else
            match cs, bReq with
            | 1, 0x01 when len = 1 -> mute <- data.[0]; Ok [||]
            | 1, 0x81 -> Ok [| mute |]
            | 2, 0x01 when len = 2 -> vol <- int (int16 (int data.[0] ||| (int data.[1] <<< 8))); Ok [||]
            | 2, 0x81 -> Ok(Uvc.le 2 (int64 vol))
            | 2, 0x82 -> Ok(Uvc.le 2 (int64 volMin))
            | 2, 0x83 -> Ok(Uvc.le 2 (int64 volMax))
            | 2, 0x84 -> Ok(Uvc.le 2 (int64 volRes))
            | _ -> Error 0
    /// Endpoint request (sampling frequency control).
    member _.EpRequest(bReq: int, cs: int, data: byte[], len: int) : Result<byte[], int> =
        match cs, bReq with
        | 1, 0x01 when len = 3 ->
            let r = int data.[0] ||| (int data.[1] <<< 8) ||| (int data.[2] <<< 16)
            if r = rate || alt = 0 then (rate <- r; Ok [||]) else Error 0
        | 1, 0x81 -> Ok(Uvc.le 3 (int64 rate))
        | _ -> Error 0
    member _.DataIn(buf: byte[], len: int) =
        if alt = 0 then 0
        else
            let now = clock.NowNs()
            let due = (now - t0) * int64 rate / 1_000_000_000L
            let n = int (min (due - sent) (int64 (len / 2))) |> max 0
            for i in 0 .. n - 1 do
                // 1 kHz tone at -12 dBFS, silent when muted
                let k = sent + int64 i
                let v = if mute <> 0uy then 0 else int (8192.0 * sin (2.0 * Math.PI * 1000.0 * float k / float rate))
                buf.[2 * i] <- byte v
                buf.[2 * i + 1] <- byte (v >>> 8)
            sent <- sent + int64 n
            packets <- packets + 1L
            2 * n

type CameraModel(opts: CamOptions, clock: IDeviceClock, log: string -> unit, host: IUsbHost) =
    let profile = Profile.load opts
    let bulk = opts.Transport = Bulk
    let mutable shutterClosed = opts.ShutterClosed
    let functions =
        profile.Info.Video |> List.map (fun vf ->
            UvcFunction(vf, defaultArg (Map.tryFind vf.VcInterface profile.Controls) [], opts, bulk, clock, log,
                          host, (fun () -> shutterClosed)))
    let mic = if profile.HasMic then Some(Microphone(profile.Info, clock, log)) else None
    let dfuIf = profile.Info.Interfaces |> List.tryFind (fun i -> i.Class = 0xfe && i.SubClass = 1) |> Option.map (fun i -> i.Number)
    let devQualifierOk = true
    // device state (chapter 9)
    let mutable address = 0
    let mutable config = 0
    let mutable remoteWakeup = false
    let alts = Dictionary<int, int>()
    let halted = HashSet<int>()
    let mutable speed = -1
    // statistics / lint
    let mutable ctrlCount = 0L
    let mutable stalls = 0L
    let mutable lint = 0
    let mutable resets = 0
    let lintMsg (m: string) =
        lint <- lint + 1
        log ("HWLINT " + m)

    let str (i: int) =
        if i = 0 then Some [| 4uy; 3uy; 0x09uy; 0x04uy |]
        else
            match Map.tryFind i profile.Strings with
            | Some s ->
                let u = Text.Encoding.Unicode.GetBytes s
                Some(Array.append [| byte (2 + u.Length); 3uy |] u)
            | None -> None

    let otherSpeedConfig () =
        // the same function at full speed: periodic endpoints within the
        // FS limits (1023-byte iso, no high-bandwidth multipliers)
        let c = Array.copy profile.Config
        c.[1] <- 7uy
        let mutable o = 0
        while o + 2 <= c.Length && c.[o] >= 2uy && o + int c.[o] <= c.Length do
            if c.[o + 1] = 5uy && c.[o] >= 7uy then
                let mps = int c.[o + 4] ||| (int c.[o + 5] <<< 8)
                let size = min 1023 (mps &&& 0x7ff)
                let size = if (int c.[o + 3] &&& 3) = 2 then 64 else size
                c.[o + 4] <- byte size
                c.[o + 5] <- byte (size >>> 8)
                if (int c.[o + 3] &&& 3) = 1 || (int c.[o + 3] &&& 3) = 3 then c.[o + 6] <- 1uy
            o <- o + int c.[o]
        c

    let ifaceExists n a = profile.Info.Interfaces |> List.exists (fun i -> i.Number = n && i.Alt = a)

    let streamOfIf n =
        functions |> List.tryPick (fun f -> f.Streams |> List.tryFind (fun s -> s.Number = n) |> Option.map (fun s -> f, s))

    let resetFunctions () =
        alts.Clear()
        halted.Clear()
        for f in functions do
            f.Reset()
            // A bus reset clears pending interrupts, not the physical shutter.
            if profile.Shutter then f.SetPrivacy shutterClosed |> ignore
        mic |> Option.iter (fun m -> m.Reset())

    let standard (bmReq: int) (bReq: int) (wValue: int) (wIndex: int) (data: byte[]) (len: int) : int =
        let recip = bmReq &&& 0x1f
        let dirIn = bmReq &&& 0x80 <> 0
        let reply (b: byte[]) =
            let n = min len b.Length
            Buffer.BlockCopy(b, 0, data, 0, n)
            n
        match bReq, recip with
        | 0x06, 0 when dirIn ->     // GET_DESCRIPTOR
            let typ, idx = wValue >>> 8, wValue &&& 0xff
            match typ with
            | 1 -> reply profile.Device
            | 2 when idx = 0 -> reply profile.Config
            | 3 -> (match str idx with Some b -> reply b | None -> UsbRc.STALL)
            | 6 when devQualifierOk ->
                let d = profile.Device
                reply [| 10uy; 6uy; d.[2]; d.[3]; d.[4]; d.[5]; d.[6]; d.[7]; d.[17]; 0uy |]
            | 7 when idx = 0 -> reply (otherSpeedConfig ())
            | 0x0f when profile.Bos.Length > 0 -> reply profile.Bos
            | _ -> UsbRc.STALL
        | 0x05, 0 when not dirIn ->     // SET_ADDRESS
            if wValue > 127 then UsbRc.STALL
            else
                address <- wValue
                0
        | 0x09, 0 when not dirIn ->     // SET_CONFIGURATION
            if wValue = 0 || wValue = profile.Info.Value then
                resetFunctions ()
                config <- wValue
                0
            else UsbRc.STALL
        | 0x08, 0 when dirIn -> reply [| byte config |]
        | 0x00, _ when dirIn ->         // GET_STATUS
            match recip with
            | 0 -> reply [| byte ((if profile.Info.Attributes &&& 0x40 <> 0 then 1 else 0) ||| (if remoteWakeup then 2 else 0)); 0uy |]
            | 1 -> reply [| 0uy; 0uy |]
            | 2 -> reply [| (if halted.Contains(wIndex &&& 0x8f) then 1uy else 0uy); 0uy |]
            | _ -> UsbRc.STALL
        | (0x01 | 0x03), _ when not dirIn ->     // CLEAR/SET_FEATURE
            let set = bReq = 0x03
            match recip, wValue with
            | 0, 1 -> remoteWakeup <- set; 0                   // DEVICE_REMOTE_WAKEUP
            | 0, 2 when set -> 0                               // TEST_MODE (accepted, HS)
            | 2, 0 ->                                          // ENDPOINT_HALT
                let ep = wIndex &&& 0x8f
                if set then halted.Add ep |> ignore
                else
                    halted.Remove ep |> ignore
                    for f in functions do
                        for s in f.Streams do if s.EndpointAddr = ep then s.ClearHalt()
                0
            | _ -> UsbRc.STALL
        | 0x0a, 1 when dirIn ->         // GET_INTERFACE
            if config = 0 then UsbRc.STALL
            else reply [| byte (match alts.TryGetValue wIndex with | true, a -> a | _ -> 0) |]
        | 0x0b, 1 when not dirIn ->     // SET_INTERFACE
            let n, a = wIndex &&& 0xff, wValue
            if config = 0 || not (ifaceExists n a) then UsbRc.STALL
            else
                alts.[n] <- a
                match streamOfIf n with
                | Some (_, s) -> if s.SetAlt a then 0 else UsbRc.STALL
                | None ->
                    match mic with
                    | Some m when m.AsInterface = n -> if m.SetAlt a then 0 else UsbRc.STALL
                    | _ -> 0
        | _ -> UsbRc.STALL

    let classIface (bmReq: int) (bReq: int) (wValue: int) (wIndex: int) (data: byte[]) (len: int) : int =
        let ifn = wIndex &&& 0xff
        let entity = wIndex >>> 8
        let sel = wValue >>> 8
        let dirIn = bmReq &&& 0x80 <> 0
        let finish (r: Result<byte[], int>) =
            match r with
            | Ok b when dirIn ->
                let n = min len b.Length
                Buffer.BlockCopy(b, 0, data, 0, n)
                n
            | Ok _ -> 0
            | Error _ -> UsbRc.STALL
        let payload = if dirIn then [||] else Array.sub data 0 len
        match functions |> List.tryFind (fun f -> f.VcInterface = ifn) with
        | Some f -> finish (f.VcRequest(bReq, entity, sel, payload, len))
        | None ->
            match streamOfIf ifn with
            | Some (f, s) -> finish (f.VsRequest(s, bReq, sel, payload, len))
            | None ->
                match mic with
                | Some m when m.AcInterface = ifn -> finish (m.FuRequest(bReq, entity, sel, payload, len))
                | _ ->
                    match dfuIf with
                    | Some d when d = ifn ->
                        match bReq with
                        | 0x03 when dirIn -> finish (Ok [| 0uy; 0xc8uy; 0uy; 0uy; 0uy; 0uy |])  // GETSTATUS: OK, appIDLE
                        | 0x05 when dirIn -> finish (Ok [| 0uy |])                         // GETSTATE: appIDLE
                        | 0x00 when not dirIn -> 0                                          // DETACH
                        | _ -> UsbRc.STALL
                    | _ -> UsbRc.STALL

    member _.Profile = profile
    member _.Functions = functions
    member _.Speedmask = 1 <<< 2     // high speed
    member _.ProductName =
        match Map.tryFind (int profile.Device.[15]) profile.Strings with
        | Some s when profile.Device.[15] <> 0uy -> s
        | _ -> $"USB Camera {int profile.Device.[9]:x2}{int profile.Device.[8]:x2}:{int profile.Device.[11]:x2}{int profile.Device.[10]:x2}"
    member _.Lint = lint
    member _.Address = address
    member _.Configuration = config

    /// Configuration descriptor for the host's endpoint table.
    member _.ConfigDescriptor(value: int) = if value = profile.Info.Value then profile.Config else [||]

    /// EP0 request.  setup = 8 raw bytes; data = wLength buffer.
    member this.Control(setup: byte[], data: byte[], len: int) : int =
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
            | 1 when (bmReq &&& 0x1f) = 1 ->
                if config = 0 then UsbRc.STALL else classIface bmReq bReq wValue wIndex data len
            | 1 when (bmReq &&& 0x1f) = 2 ->
                match mic with
                | Some m when (wIndex &&& 0xff) = m.Endpoint ->
                    match m.EpRequest(bReq, wValue >>> 8, (if bmReq &&& 0x80 = 0 then Array.sub data 0 len else [||]), len) with
                    | Ok b when bmReq &&& 0x80 <> 0 ->
                        let n = min len b.Length
                        Buffer.BlockCopy(b, 0, data, 0, n)
                        n
                    | Ok _ -> 0
                    | Error _ -> UsbRc.STALL
                | _ -> UsbRc.STALL
            | _ -> UsbRc.STALL
        if rc < 0 then
            stalls <- stalls + 1L
            if opts.Verbose then
                log ($"STALL {bmReq:x2} {bReq:x2} {wValue:x4} {wIndex:x4} {len}")
        rc

    /// Non-zero endpoint, IN direction.
    member _.DataIn(ep: int, buf: byte[], len: int) : int =
        if config = 0 || len < 0 || len > buf.Length then UsbRc.STALL
        elif halted.Contains ep then UsbRc.STALL
        else
            let st = functions |> List.tryFind (fun f -> f.StatusEp = Some ep)
            match st with
            | Some f -> f.StatusIn(buf, len)
            | None ->
                match functions |> List.tryPick (fun f -> f.Streams |> List.tryFind (fun s -> s.EndpointAddr = ep)) with
                | Some s ->
                    if not bulk && s.Alt = 0 then
                        lintMsg ($"iso IN on EP {ep:x2} while interface {s.Number} is at alt 0")
                        UsbRc.STALL
                    else s.DataIn(buf, len)
                | None ->
                    match mic with
                    | Some m when m.Endpoint = ep -> m.DataIn(buf, len)
                    | _ -> UsbRc.STALL

    member _.DataOut(ep: int, _buf: byte[], _len: int) : int = UsbRc.STALL

    /// USB bus reset: default state.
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

    /// Physical privacy shutter (b751): CT privacy follows it, change
    /// interrupt from every function's camera terminal; frames go dark.
    member _.SetShutter(closed: bool) =
        shutterClosed <- closed
        for f in functions do
            match f.SetPrivacy closed with
            | Some e -> f.ControlChanged(e, Uvc.CT_PRIVACY)
            | None -> ()
        log ($"""privacy shutter {(if closed then "closed" else "open")}""")

    member _.Button(pressed: bool) = for f in functions do f.Button pressed

    member _.Summary() =
        let fs = functions |> List.collect (fun f -> f.Streams |> List.map (fun s -> s.Summary())) |> String.concat " "
        $"ctrl={ctrlCount} stalls={stalls} resets={resets} lint={lint} {fs}"

    /// Runtime command (QEMU ctl).
    member this.Command(cmd: string) : int =
        let w = cmd.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries) |> List.ofArray
        match w with
        | [ "unplug" ] -> host.SetAttached false; 0
        | [ "plug" ] -> host.SetAttached true; 0
        | [ "shutter"; "close" ] when profile.Shutter -> this.SetShutter true; 0
        | [ "shutter"; "open" ] when profile.Shutter -> this.SetShutter false; 0
        | [ "button"; "press" ] -> this.Button true; 0
        | [ "button"; "release" ] -> this.Button false; 0
        | [ "wakeup" ] -> host.RemoteWakeup(); 0
        | [ "status" ] -> log ("status " + this.Summary()); 0
        | _ -> log ("unknown ctl command: " + cmd); 1
