/// A simulated remote Bluetooth device: a full Controller on the shared Air
/// medium driven by a small host stack (the part a phone's or headset's host
/// plays).
///   BR/EDR: discoverable + connectable, SSP (Just Works / numeric
///   comparison, auto-confirmed), L2CAP signalling (echo for l2ping, info,
///   connect/config/disconnect), SDP server with one Serial Port record.
///   LE: legacy connectable advertising (flags + name), LE signalling, a GATT
///   server (GAP + GATT services, device name), SMP LE Secure Connections as
///   responder (Just Works).
/// Keys live for the medium's lifetime (bonded).
namespace FakeBt

open System
open System.Collections.Generic

type PeerConfig =
    { Name: string
      Addr: byte[]
      ClassOfDevice: int
      /// SSP / SMP IO capability: 3 NoInputNoOutput (Just Works), 1 DisplayYesNo
      IoCap: int
      BrEdr: bool
      Le: bool
      AdvIntervalMs: int }

module PeerConfig =
    let defaults =
        { Name = "fakebt-peer"; Addr = Addr.parse "00:1B:DC:0F:00:01"; ClassOfDevice = 0x5A020C
          IoCap = 3; BrEdr = true; Le = true; AdvIntervalMs = 100 }

type L2Chan = { Psm: int; Local: int; Remote: int; mutable Configured: int }

type PeerConn(handle: int, le: bool, addr: byte[], addrType: int, central: bool) =
    member _.Handle = handle
    member _.Le = le
    member _.Addr = addr
    member _.AddrType = addrType
    member _.Central = central
    member val Rx = List<byte>() with get
    member val Chans = Dictionary<int, L2Chan>() with get
    member val NextCid = 0x40 with get, set
    member val Ident = 1 with get, set
    member val Encrypted = false with get, set
    member val KeyboardStarted = false with get, set
    member val Preq : byte[] = null with get, set
    member val Pres : byte[] = null with get, set
    member val Key : P256Key option = None with get, set
    member val PeerPk : (byte[] * byte[]) option = None with get, set
    member val Nb : byte[] = null with get, set
    member val Na : byte[] = null with get, set
    member val Ltk : byte[] = null with get, set

type Peer(cfg: PeerConfig, clock: IDeviceClock, medium: AirMedium, log: int -> string -> unit,
          ?audioLoopback: bool) as this =
    let ctl = Controller(cfg.Name, Chips.ax211Ident, cfg.Addr, clock, medium, log)
    let rng = Prng(Addr.key cfg.Addr ^^^ 0x5EEDUL)
    let conns = Dictionary<int, PeerConn>()
    let linkKeys = Dictionary<string, byte[]>()
    let leLtks = Dictionary<string, byte[]>()
    let pending = Queue<bool * byte[]>()
    let mutable draining = false
    let audio = defaultArg audioLoopback false
    let mutable keyboard = false
    let mutable holdFirstReport = false
    let trace (m: string) = log 0 ($"[{cfg.Name} host] {m}")
    let cmd (op: int) (pars: byte[]) = ctl.Command(Array.concat [ Le.b16 op; [| byte pars.Length |]; pars ])
    let nameBytes = Text.Encoding.UTF8.GetBytes cfg.Name

    do
        ctl.OnEvent <- fun e -> this.Enqueue(false, e)
        ctl.OnAcl <- fun a -> this.Enqueue(true, a)
        ctl.OnSco <- fun p ->
            if audio then
                this.VoiceFrames <- this.VoiceFrames + 1
                ctl.ScoFromHost(p, p.Length)
        medium.Attach ctl

    member _.Controller = ctl
    member _.Name = cfg.Name
    member _.Addr = cfg.Addr
    member _.Bonded = linkKeys.Count + leLtks.Count
    member val EchoCount = 0 with get, set
    member val Paired = 0 with get, set
    member val Reused = 0 with get, set
    member val HidReports = 0 with get, set
    member val VoiceFrames = 0 with get, set
    member _.EnableKeyboard(hold: bool) =
        keyboard <- true
        holdFirstReport <- hold

    member _.DropBrEdr() =
        match conns.Values |> Seq.tryFind (fun c -> not c.Le) with
        | Some c ->
            cmd Op.Disconnect (Array.append (Le.b16 c.Handle) [| 0x13uy |])
            true
        | None -> false

    /// Controller output is handled from the clock, never re-entrantly
    /// inside a controller call.
    member private this.Enqueue(isAcl: bool, p: byte[]) =
        pending.Enqueue((isAcl, p))
        if not draining then
            draining <- true
            clock.Schedule(clock.NowNs(), fun () -> this.Drain()) |> ignore
    member private this.Drain() =
        while pending.Count > 0 do
            let (isAcl, p) = pending.Dequeue()
            try
                if isAcl then this.OnAcl p else this.OnEvent p
            with ex -> log 2 ($"[{cfg.Name} host] {ex.Message}")
        draining <- false

    member this.PowerOn() =
        cmd Op.Reset [||]
        cmd Op.SetEventMask [| 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0xBFuy; 0x3Duy |]
        cmd Op.LeSetEventMask [| 0xFFuy; 0x0Fuy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
        let nm = Array.zeroCreate<byte> 248
        Array.blit nameBytes 0 nm 0 (min 247 nameBytes.Length)
        cmd Op.WriteLocalName nm
        cmd 0x0C24 (Le.b24 cfg.ClassOfDevice)          // Write Class of Device
        if cfg.BrEdr then
            cmd Op.WriteSspMode [| 1uy |]
            cmd Op.WriteScSupport [| 1uy |]
            let eir = Array.zeroCreate<byte> 241
            let e = Array.concat [ [| byte (nameBytes.Length + 1); 0x09uy |]; nameBytes
                                   [| 3uy; 0x03uy; 0x01uy; 0x11uy |] ]          // 16-bit UUIDs: Serial Port
            Array.blit e 0 eir 1 e.Length
            cmd Op.WriteEir eir
            cmd Op.WriteScanEnable [| 3uy |]
        if cfg.Le then
            cmd Op.WriteLeHostSupported [| 1uy; 0uy |]
            this.StartAdvertising()

    member private this.StartAdvertising() =
        let iv = cfg.AdvIntervalMs * 1000 / 625
        cmd Op.LeSetAdvParam (Array.concat [ Le.b16 iv; Le.b16 iv; [| 0uy; 0uy; 0uy |]; Array.zeroCreate 6; [| 7uy; 0uy |] ])
        // LE General Discoverable; BR/EDR supported when the peer is dual mode
        let flags = if cfg.BrEdr then 0x02uy else 0x06uy
        let ad = Array.concat [ [| 2uy; 1uy; flags |]; [| byte (nameBytes.Length + 1); 9uy |]; nameBytes ]
        let ad = if ad.Length > 31 then ad.[0..30] else ad
        cmd Op.LeSetAdvData (Array.concat [ [| byte ad.Length |]; ad; Array.zeroCreate (31 - ad.Length) ])
        let sr = [| 3uy; 0x19uy; 0x00uy; 0x00uy |]     // appearance: unknown
        cmd Op.LeSetScanRspData (Array.concat [ [| byte sr.Length |]; sr; Array.zeroCreate (31 - sr.Length) ])
        cmd Op.LeSetAdvEnable [| 1uy |]

    // ------------------------------------------------------------ events
    member private this.OnEvent(e: byte[]) =
        let code = int e.[0]
        let p = e.[2..]
        match code with
        | 0x04 when p.[9] = 2uy ->
            let addr = Le.sub p 0 6
            if audio then
                cmd Op.AcceptSyncConnReq
                    (Array.concat [ addr; Le.b32 8000u; Le.b32 8000u; Le.b16 13; Le.b16 0x0060; [| 2uy |]; Le.b16 0x0388 ])
            else cmd Op.RejectSyncConnReq (Array.append addr [| Status.Unsupported |])
        | 0x04 -> cmd Op.AcceptConnReq (Array.append (Le.sub p 0 6) [| 1uy |])
        | 0x03 ->
            if p.[0] = 0uy then
                let h = Le.u16 p 1
                conns.[h] <- PeerConn(h, false, Le.sub p 3 6, 0, false)
                trace ($"BR/EDR connected {Addr.str (Le.sub p 3 6)} handle {h:x3}")
        | 0x05 ->
            let h = Le.u16 p 1
            match conns.TryGetValue h with
            | true, c ->
                conns.Remove h |> ignore
                trace ($"disconnected handle {h:x3} reason {p.[3]:x2}")
                if c.Le && cfg.Le then this.StartAdvertising()
            | _ -> ()
        | 0x08 | 0x59 ->
            match conns.TryGetValue(Le.u16 p 1) with
            | true, c -> c.Encrypted <- p.[0] = 0uy && p.[3] <> 0uy
            | _ -> ()
        | 0x17 ->
            let a = Le.sub p 0 6
            match linkKeys.TryGetValue(Addr.str a) with
            | true, k ->
                this.Reused <- this.Reused + 1
                cmd Op.LinkKeyReply (Array.append a k)
            | _ -> cmd Op.LinkKeyNegReply a
        | 0x18 ->
            linkKeys.[Addr.str (Le.sub p 0 6)] <- Le.sub p 6 16
            this.Paired <- this.Paired + 1
            trace ($"bonded with {Addr.str (Le.sub p 0 6)} (BR/EDR, key type {p.[22]})")
        | 0x31 -> cmd 0x042B (Array.concat [ Le.sub p 0 6; [| byte cfg.IoCap; 0uy; 0x04uy |] ])
        | 0x33 -> cmd Op.UserConfirmReply (Le.sub p 0 6)
        | 0x3E ->
            match int p.[0] with
            | 0x01 | 0x0A | 0x29 when p.[1] = 0uy ->
                let h = Le.u16 p 2
                conns.[h] <- PeerConn(h, true, Le.sub p 6 6, int p.[5], (p.[4] = 0uy))
                trace ($"LE connected {Addr.str (Le.sub p 6 6)} handle {h:x3}")
            | 0x05 ->
                let h = Le.u16 p 1
                let key =
                    match conns.TryGetValue h with
                    | true, c when not (isNull c.Ltk) -> Some c.Ltk
                    | true, c ->
                        match leLtks.TryGetValue(Addr.str c.Addr) with
                        | true, k -> Some k
                        | _ -> None
                    | _ -> None
                match key with
                | Some k -> cmd Op.LeLtkReply (Array.append (Le.b16 h) (Bt.rev k))
                | None -> cmd Op.LeLtkNegReply (Le.b16 h)
            | _ -> ()
        | _ -> ()

    // -------------------------------------------------------------- ACL
    member private this.SendL2(c: PeerConn, cid: int, payload: byte[]) =
        let frame = Array.concat [ Le.b16 payload.Length; Le.b16 cid; payload ]
        let mtu = if c.Le then 251 else 1021
        let mutable o = 0
        while o < frame.Length do
            let n = min mtu (frame.Length - o)
            ctl.AclFromHost(Pkt.acl c.Handle (if o = 0 then 0 else 1) (Le.sub frame o n))
            o <- o + n

    member private this.OnAcl(pkt: byte[]) =
        let h = Le.u16 pkt 0 &&& 0xFFF
        let pb = (Le.u16 pkt 0 >>> 12) &&& 3
        match conns.TryGetValue h with
        | true, c ->
            if pb <> 1 then c.Rx.Clear()
            c.Rx.AddRange(pkt.[4..])
            if c.Rx.Count >= 4 then
                let len = int c.Rx.[0] ||| (int c.Rx.[1] <<< 8)
                if c.Rx.Count >= 4 + len then
                    let f = c.Rx.ToArray()
                    c.Rx.Clear()
                    this.OnL2(c, Le.u16 f 2, Le.sub f 4 len)
        | _ -> ()

    member private this.OnL2(c: PeerConn, cid: int, p: byte[]) =
        match cid with
        | 0x0001 when not c.Le -> this.Signal(c, p)
        | 0x0005 when c.Le -> this.LeSignal(c, p)
        | 0x0004 when c.Le -> this.Att(c, p)
        | 0x0006 when c.Le -> this.Smp(c, p)
        | _ ->
            match c.Chans.TryGetValue cid with
            | true, ch when ch.Psm = 1 -> this.Sdp(c, ch, p)
            | true, ch when ch.Psm = 0x11 -> this.HidControl(c, ch, p)
            | true, ch when ch.Psm = 0x13 -> ()
            | true, ch -> this.SendL2(c, ch.Remote, p)       // test PSM: echo back
            | _ -> ()

    member private this.Sig(c: PeerConn, code: int, ident: int, data: byte[]) =
        this.SendL2(c, (if c.Le then 5 else 1), Array.concat [ [| byte code; byte ident |]; Le.b16 data.Length; data ])

    member private this.Signal(c: PeerConn, p: byte[]) =
        let mutable o = 0
        while o + 4 <= p.Length do
            let code = int p.[o]
            let id = int p.[o + 1]
            let len = Le.u16 p (o + 2)
            let d = Le.sub p (o + 4) len
            o <- o + 4 + len
            match code with
            | 0x08 ->
                this.EchoCount <- this.EchoCount + 1
                this.Sig(c, 0x09, id, d)
            | 0x0A ->
                match Le.u16 d 0 with
                | 2 -> this.Sig(c, 0x0B, id, Array.concat [ Le.b16 2; Le.b16 0; Le.b32 0x80u ])
                | 3 -> this.Sig(c, 0x0B, id, Array.concat [ Le.b16 3; Le.b16 0; Le.b64 0x02UL ])
                | t -> this.Sig(c, 0x0B, id, Array.concat [ Le.b16 t; Le.b16 1 ])
            | 0x02 ->
                let psm = Le.u16 d 0
                let scid = Le.u16 d 2
                let hid = keyboard && c.Encrypted && (psm = 0x11 || psm = 0x13)
                if psm = 1 || psm = 0x1001 || hid then
                    let local = c.NextCid
                    c.NextCid <- local + 1
                    c.Chans.[local] <- { Psm = psm; Local = local; Remote = scid; Configured = 0 }
                    this.Sig(c, 0x03, id, Array.concat [ Le.b16 local; Le.b16 scid; Le.b16 0; Le.b16 0 ])
                    c.Ident <- (c.Ident % 200) + 1
                    this.Sig(c, 0x04, c.Ident, Array.concat [ Le.b16 scid; Le.b16 0; [| 1uy; 2uy |]; Le.b16 672 ])
                else
                    this.Sig(c, 0x03, id, Array.concat [ Le.b16 0; Le.b16 scid; Le.b16 2; Le.b16 0 ])
            | 0x04 ->
                let dcid = Le.u16 d 0
                match c.Chans.TryGetValue dcid with
                | true, ch ->
                    ch.Configured <- ch.Configured ||| 1
                    this.Sig(c, 0x05, id, Array.concat [ Le.b16 ch.Remote; Le.b16 0; Le.b16 0 ])
                | _ -> this.Sig(c, 0x01, id, Array.concat [ Le.b16 2; Le.b16 dcid; Le.b16 0 ])
            | 0x05 ->
                match c.Chans.TryGetValue(Le.u16 d 0) with
                | true, ch -> ch.Configured <- ch.Configured ||| 2
                | _ -> ()
            | 0x06 ->
                let dcid = Le.u16 d 0
                let scid = Le.u16 d 2
                c.Chans.Remove dcid |> ignore
                this.Sig(c, 0x07, id, Array.concat [ Le.b16 dcid; Le.b16 scid ])
            | 0x01 | 0x03 | 0x07 | 0x09 | 0x0B -> ()
            | _ -> this.Sig(c, 0x01, id, Le.b16 0)

    // The opt-in peer is a report-protocol keyboard. Reports are sent on
    // the interrupt CID, not echoed from a host payload.
    member private this.HidControl(c: PeerConn, ch: L2Chan, p: byte[]) =
        if not c.Encrypted || ch.Configured <> 3 then ()
        elif p = [| 0x71uy |] then
            match c.Chans.Values |> Seq.tryFind (fun intr -> intr.Psm = 0x13 && intr.Configured = 3) with
            | Some intr ->
                this.SendL2(c, ch.Remote, [| 0uy |]) // HANDSHAKE: successful
                if not c.KeyboardStarted then
                    c.KeyboardStarted <- true
                    let usage = if c.Addr.[0] = 0x5Cuy then 5uy else 4uy
                    let key = [| 0xA1uy; 1uy; 2uy; 0uy; usage; usage; 0uy; 0uy; 0uy; 0uy |]
                    let up = [| 0xA1uy; 1uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
                    let current () =
                        match conns.TryGetValue c.Handle, c.Chans.TryGetValue intr.Local with
                        | (true, live), (true, ch) ->
                            obj.ReferenceEquals(live, c) && obj.ReferenceEquals(ch, intr) && c.Encrypted
                        | _ -> false
                    let report delay data =
                        clock.Schedule(clock.NowNs() + delay, fun () ->
                            if current () then
                                this.HidReports <- this.HidReports + 1
                                this.SendL2(c, intr.Remote, data)) |> ignore
                    report 20_000_000L key
                    report 25_000_000L [| 0xA1uy; 2uy; 1uy; 6uy; 0xFCuy; 1uy |] // mouse: button, X, Y, wheel
                    report 30_000_000L key // duplicate keyboard report
                    report 40_000_000L [| 0xA1uy; 3uy; 2uy |] // consumer: volume up
                    // Hold the first report for an externally controlled
                    // radio loss. Normal connections send explicit releases.
                    if holdFirstReport then holdFirstReport <- false
                    else
                        report 125_000_000L up
                        report 130_000_000L [| 0xA1uy; 2uy; 0uy; 0uy; 0uy; 0uy |]
                        report 135_000_000L [| 0xA1uy; 3uy; 0uy |]
            | None -> this.SendL2(c, ch.Remote, [| 0x0Euy |]) // not ready
        else this.SendL2(c, ch.Remote, [| 3uy |]) // unsupported request

    member private this.LeSignal(c: PeerConn, p: byte[]) =
        if p.Length >= 4 then
            match int p.[0] with
            | 0x12 -> this.Sig(c, 0x13, int p.[1], Le.b16 0)
            | 0x13 | 0x01 | 0x15 | 0x06 -> ()
            | _ -> this.Sig(c, 0x01, int p.[1], Le.b16 0)

    // -------------------------------------------------------------- SDP
    member private this.Sdp(c: PeerConn, ch: L2Chan, p: byte[]) =
        if p.Length >= 5 then
            let pdu = int p.[0]
            let tid = Le.sub p 1 2
            let reply (id: int) (body: byte[]) =
                this.SendL2(c, ch.Remote, Array.concat [ [| byte id |]; tid; [| byte (body.Length >>> 8); byte body.Length |]; body ])
            let seq (b: byte[]) = Array.concat [ [| 0x35uy; byte b.Length |]; b ]
            let uuid16 (v: int) = [| 0x19uy; byte (v >>> 8); byte v |]
            let attr (id: int) (v: byte[]) = Array.concat [ [| 0x09uy; byte (id >>> 8); byte id |]; v ]
            // one record, handle 0x00010000: Serial Port on RFCOMM channel 1
            let record =
                seq (Array.concat [ attr 0x0000 [| 0x0Auy; 0uy; 1uy; 0uy; 0uy |]
                                    attr 0x0001 (seq (uuid16 0x1101))
                                    attr 0x0004 (seq (Array.append (seq (uuid16 0x0100)) (seq (Array.append (uuid16 0x0003) [| 0x08uy; 1uy |]))))
                                    attr 0x0005 (seq (uuid16 0x1002))
                                    attr 0x0100 (Array.concat [ [| 0x25uy; byte nameBytes.Length |]; nameBytes ]) ])
            match pdu with
            | 0x02 -> reply 0x03 [| 0uy; 1uy; 0uy; 1uy; 0uy; 1uy; 0uy; 0uy; 0uy |]
            | 0x04 -> reply 0x05 (Array.concat [ [| byte (record.Length >>> 8); byte record.Length |]; record; [| 0uy |] ])
            | 0x06 ->
                let lst = seq record
                reply 0x07 (Array.concat [ [| byte (lst.Length >>> 8); byte lst.Length |]; lst; [| 0uy |] ])
            | _ -> reply 0x01 [| 0uy; 3uy |]

    // -------------------------------------------------------------- ATT
    member private this.Att(c: PeerConn, p: byte[]) =
        let op = int p.[0]
        let err (h: int) (code: byte) = this.SendL2(c, 4, Array.concat [ [| 0x01uy; byte op |]; Le.b16 h; [| code |] ])
        let send (b: byte[]) = this.SendL2(c, 4, b)
        // 1 GAP svc, 2 name decl, 3 name, 4 appearance decl, 5 appearance, 6 GATT svc
        let db =
            [ 1, 0x2800, [| 0x00uy; 0x18uy |]
              2, 0x2803, Array.concat [ [| 0x02uy |]; Le.b16 3; Le.b16 0x2A00 ]
              3, 0x2A00, nameBytes
              4, 0x2803, Array.concat [ [| 0x02uy |]; Le.b16 5; Le.b16 0x2A01 ]
              5, 0x2A01, Le.b16 0
              6, 0x2800, [| 0x01uy; 0x18uy |] ]
        let groupEnd h = if h = 1 then 5 else 6
        let range () = Le.u16 p 1, Le.u16 p 3, (if p.Length = 7 then Le.u16 p 5 else -1)
        match op with
        | 0x02 -> send (Array.append [| 0x03uy |] (Le.b16 247))
        | 0x10 ->
            let s, e, t = range ()
            let hits = db |> List.filter (fun (h, ty, _) -> h >= s && h <= e && ty = 0x2800 && t = 0x2800)
            if hits.IsEmpty then err s 0x0Auy
            else send (Array.concat ([ [| 0x11uy; 6uy |] ] @ [ for (h, _, v) in hits -> Array.concat [ Le.b16 h; Le.b16 (groupEnd h); v ] ]))
        | 0x08 ->
            let s, e, t = range ()
            match db |> List.filter (fun (h, ty, _) -> h >= s && h <= e && ty = t) with
            | [] -> err s 0x0Auy
            | ((_, _, v0) :: _) as hits ->
                let same = hits |> List.filter (fun (_, _, v) -> v.Length = v0.Length)
                send (Array.concat ([ [| 0x09uy; byte (2 + v0.Length) |] ] @ [ for (h, _, v) in same -> Array.append (Le.b16 h) v ]))
        | 0x04 ->
            let s, e, _ = range ()
            let hits = db |> List.filter (fun (h, _, _) -> h >= s && h <= e)
            if hits.IsEmpty then err s 0x0Auy
            else send (Array.concat ([ [| 0x05uy; 1uy |] ] @ [ for (h, ty, _) in hits -> Array.append (Le.b16 h) (Le.b16 ty) ]))
        | 0x0A | 0x0C ->
            let h = Le.u16 p 1
            match db |> List.tryFind (fun (x, _, _) -> x = h) with
            | Some (_, _, v) ->
                let off = if op = 0x0C then Le.u16 p 3 else 0
                if off > v.Length then err h 0x07uy
                else send (Array.append [| byte (op + 1) |] (Le.sub v off (min 246 (v.Length - off))))
            | None -> err h 0x01uy
        | 0x06 -> err (Le.u16 p 1) 0x0Auy
        | 0x12 -> err (Le.u16 p 1) 0x03uy
        | 0x52 | 0x1E | 0x1B | 0x1D -> ()
        | _ -> err 0 0x06uy

    // -------------------------------------------------------------- SMP
    member private this.SmpSend(c: PeerConn, b: byte[]) = this.SendL2(c, 6, b)
    member private this.SmpFail(c: PeerConn, reason: byte) =
        trace ($"SMP pairing failed {reason:x2}")
        this.SmpSend(c, [| 0x05uy; reason |])

    member private this.Smp(c: PeerConn, p: byte[]) =
        let addrBe (a: byte[]) (t: int) = Array.append [| byte t |] (Bt.rev a)
        match int p.[0] with
        | 0x01 when p.Length = 7 ->
            if p.[3] &&& 0x08uy = 0uy then this.SmpFail(c, 0x05uy)       // legacy pairing not offered
            else
                c.Preq <- p
                c.Pres <- [| 0x02uy; byte cfg.IoCap; 0uy; 0x09uy; 16uy; 0uy; 0uy |]
                this.SmpSend(c, c.Pres)
        | 0x0C when p.Length = 65 && not (isNull c.Preq) ->
            let px, py = Bt.rev (Le.sub p 1 32), Bt.rev (Le.sub p 33 32)
            c.PeerPk <- Some (px, py)
            let k = P256Key.Generate rng
            c.Key <- Some k
            this.SmpSend(c, Array.concat [ [| 0x0Cuy |]; Bt.rev k.X; Bt.rev k.Y ])
            c.Nb <- rng.Bytes 16
            this.SmpSend(c, Array.append [| 0x03uy |] (Bt.rev (Bt.f4 k.X px c.Nb 0uy)))
        | 0x04 when p.Length = 17 && not (isNull c.Nb) ->
            c.Na <- Bt.rev (Le.sub p 1 16)
            this.SmpSend(c, Array.append [| 0x04uy |] (Bt.rev c.Nb))
        | 0x0D when p.Length = 17 && not (isNull c.Na) ->
            match c.Key, c.PeerPk with
            | Some k, Some (px, py) ->
                match k.DhKey(px, py) with
                | None -> this.SmpFail(c, 0x0Buy)
                | Some dh ->
                    let a1 = addrBe c.Addr c.AddrType
                    let a2 = addrBe cfg.Addr 0
                    let (mac, ltk) = Bt.f5 dh c.Na c.Nb a1 a2
                    let ioA = [| c.Preq.[3]; c.Preq.[2]; c.Preq.[1] |]
                    let ioB = [| c.Pres.[3]; c.Pres.[2]; c.Pres.[1] |]
                    let ea = Bt.f6 mac c.Na c.Nb (Array.zeroCreate 16) ioA a1 a2
                    if Bt.rev (Le.sub p 1 16) <> ea then this.SmpFail(c, 0x0Buy)
                    else
                        let eb = Bt.f6 mac c.Nb c.Na (Array.zeroCreate 16) ioB a2 a1
                        c.Ltk <- ltk
                        leLtks.[Addr.str c.Addr] <- ltk
                        this.Paired <- this.Paired + 1
                        this.SmpSend(c, Array.append [| 0x0Duy |] (Bt.rev eb))
                        trace ($"LE SC pairing with {Addr.str c.Addr} complete")
            | _ -> this.SmpFail(c, 0x08uy)
        | 0x05 -> trace ($"remote reported SMP failure {p.[1]:x2}")
        | 0x06 | 0x07 | 0x08 | 0x09 | 0x0A | 0x0B -> ()
        | _ -> this.SmpFail(c, 0x07uy)
