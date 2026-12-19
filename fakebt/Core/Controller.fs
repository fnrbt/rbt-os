/// A Bluetooth 5.x dual-mode controller behind HCI (Core 5.3 Vol 4 Part E):
/// BR/EDR inquiry, paging, ACL links with LMP features/name/version,
/// Secure Simple Pairing (P-256, numeric comparison / just works),
/// Secure Connections authentication (h4/h5) and encryption; LE legacy and
/// extended advertising, scanning, connections, LL encryption, data
/// length, PHY and connection updates.  The same class runs inside the
/// emulated USB dongles (behind Linux) and inside every simulated remote
/// device (behind the peer host in Peer.fs).
namespace FakeBt

open System
open System.Collections.Generic

/// Vendor personality hooks (Intel / MediaTek): sees every command first.
type IVendorExt =
    /// Some returned bytes = complete the command with these return
    /// parameters (status first); None = not a vendor command, the generic
    /// controller handles it.  A vendor may also answer itself (events via
    /// the controller) and return Some [||] = "handled, no Command Complete".
    abstract Command : opcode: int * pars: byte[] -> byte[] option

[<AllowNullLiteral>]
type SspState() =
    member val Initiator = false with get, set
    member val LocalIo : (int * int * int) option = None with get, set
    member val RemoteIo : (int * int * int) option = None with get, set
    member val Key : P256Key = Unchecked.defaultof<_> with get, set
    member val RemoteX : byte[] = null with get, set
    member val RemoteY : byte[] = null with get, set
    member val DhKey : byte[] = null with get, set
    member val Nlocal : byte[] = null with get, set
    member val Nremote : byte[] = null with get, set
    member val RemoteCommit : byte[] = null with get, set
    member val Value = 0 with get, set
    member val LocalConfirmed = false with get, set
    member val RemoteCheck : byte[] = null with get, set
    member val Finished = false with get, set

type SyncState =
    | SyncIdle
    | SyncOutgoing of airMode: byte
    | SyncIncoming of airMode: byte
    | SyncOpen of handle: int

[<AllowNullLiteral>]
type Conn(handle: int, kind: LinkKind, peer: byte[], peerType: int, link: AirLink, role: int) =
    member _.Handle = handle
    member _.Kind = kind
    member _.Peer = peer
    member _.PeerType = peerType
    member _.Link = link
    member val Role = role with get, set
    member val Up = true with get, set
    member val RemoteFeatures : byte[][] = [| Array.zeroCreate 8; Array.zeroCreate 8; Array.zeroCreate 8 |] with get, set
    member val RemoteMaxPage = 0 with get, set
    member val RemoteVersion = (0, 0, 0) with get, set
    member val FeaturesKnown = false with get, set
    member val PendingFeatures : (unit -> unit) list = [] with get, set
    member val LinkKey : byte[] = null with get, set
    member val KeyType = 0 with get, set
    member val Ssp : SspState = null with get, set
    member val AuthPending = false with get, set
    member val AuRand : byte[] = null with get, set
    member val Authenticated = false with get, set
    member val EncPending = false with get, set
    member val Encrypted = 0uy with get, set
    member val Mode = 0 with get, set
    member val PacketType = 0xCC18 with get, set
    member val Sync = SyncIdle with get, set
    member val LinkPolicy = 0 with get, set
    member val SupervTimeout = 0x7D00 with get, set
    // LE
    member val Interval = 0 with get, set
    member val Latency = 0 with get, set
    member val Timeout = 0 with get, set
    member val TxPhy = 1 with get, set
    member val RxPhy = 1 with get, set
    member val Ltk : byte[] = null with get, set
    member val TxOctets = 27 with get, set
    member val RxOctets = 27 with get, set
    member val ParamReqPending = false with get, set
    member val Rssi = -60 with get, set
    member val PendingName : (byte[] -> unit) option = None with get, set
    member val LocalRand : byte[] = null with get, set
    member val LeFeatWaiting = false with get, set
    member val LeRemoteFeatures : byte[] = null with get, set
    member val PeerLtk : byte[] = null with get, set
    member val LtkWaiting = false with get, set
    member val VersionSent = false with get, set

type AdvSet(handle: int) =
    member _.Handle = handle
    member val Props = 0x13 with get, set          // legacy ADV_IND
    member val IntervalMin = 0x800 with get, set
    member val OwnAddrType = 0 with get, set
    member val RandomAddr : byte[] = null with get, set
    member val Data : byte[] = [||] with get, set
    member val ScanRsp : byte[] = [||] with get, set
    member val Enabled = false with get, set
    member val TxPower = 0 with get, set
    member val PrimaryPhy = 1 with get, set
    member val SecondaryPhy = 1 with get, set
    member val Sid = 0 with get, set
    member val Events = 0 with get, set
    member val Expiry : IDisposable = null with get, set

type PendingCreate =
    { Peer: byte[]; PeerType: int; Filter: int; OwnType: int
      Interval: int; Latency: int; Timeout: int; Ext: bool }

type Controller(name: string, ident: Identity, publicAddr: byte[], clock: IDeviceClock, medium: AirMedium, log: int -> string -> unit) =
    let rng = Prng(Addr.key publicAddr ^^^ 0xB7E151628AED2A6BUL)
    let commandBits = CmdBits.build ident.Commands
    let conns = Dictionary<int, Conn>()
    let syncConns = Dictionary<int, Conn>()
    let mutable syncFlow = false
    let mutable nextHandle = 1
    // HCI state (reset by HCI_Reset)
    let mutable eventMask = 0x00001FFFFFFFFFFFUL
    let mutable eventMask2 = 0UL
    let mutable leMask = 0x1FUL
    let mutable localName : byte[] = Array.zeroCreate 248
    let mutable cod = 0
    let mutable scanEnable = 0
    let mutable pageTimeout = 0x2000
    let mutable connAcceptTimeout = 0x1F40
    let mutable sspMode = 0uy
    let mutable scHost = 0uy
    let mutable leHost = 0uy
    let mutable authEnable = 0uy
    let mutable inquiryMode = 0uy
    let mutable eir : byte[] = Array.zeroCreate 240
    let mutable voice = 0x0060
    let mutable defLinkPolicy = 0
    let mutable pscanActivity = (0x0800, 0x0012)
    let mutable iscanActivity = (0x1000, 0x0012)
    let mutable pscanType = 0uy
    let mutable iscanType = 0uy
    let mutable iacLaps = [ 0x9E8B33 ]
    let mutable errDataReporting = 0uy
    let mutable autoAccept = false
    let mutable inquiry : IDisposable list = []
    let mutable inquiryActive = false
    let mutable pendingPages = Dictionary<string, AirLink option * IDisposable>()
    let incoming = Dictionary<string, AirLink * IBtRadio>()
    let mutable randomAddr : byte[] = Array.zeroCreate 6
    let advSets = SortedDictionary<int, AdvSet>()
    let mutable legacyAdvUsed = false
    let mutable extAdvUsed = false
    let mutable scanActive = false
    let mutable scanType = 0
    let mutable scanExt = false
    let mutable scanFilterDup = 0
    let mutable scanPhys = 1
    let mutable scanTimer : IDisposable = null
    let seenAdv = HashSet<string>()
    let lastAdvReport = Dictionary<string, int64>()
    let mutable creating : PendingCreate option = None
    let mutable createTimer : IDisposable = null
    let acceptList = HashSet<string>()
    let resolvList = Dictionary<string, byte[] * byte[]>()   // key -> (peer IRK, local IRK)
    let mutable addrResolution = 0uy
    let mutable defTxOctets = 27
    let mutable defTxTime = 328
    let mutable defPhy = (0, 1, 1)
    let mutable hostFeatures = Dictionary<int, int>()
    let mutable lastCmd = 0
    let mutable vendor : IVendorExt option = None

    let trace (msg: string) = log 0 ($"[{name}] {msg}")
    let addrKey (a: byte[]) (t: int) = $"{t}/{Addr.str a}"

    // ------------------------------------------------------------ output
    member val OnEvent : byte[] -> unit = ignore with get, set
    member val OnAcl : byte[] -> unit = ignore with get, set
    member val OnSco : byte[] -> unit = ignore with get, set
    member val OnScoClosed : unit -> unit = ignore with get, set
    member _.Name = name
    member _.Address = publicAddr
    member _.Ident = ident
    member _.Clock = clock
    member _.Medium = medium
    member _.Rng = rng
    member _.Connections = conns.Values :> seq<Conn>
    member _.SetVendor(v: IVendorExt) = vendor <- Some v
    member _.LastCommand = lastCmd
    /// bytes of the local name (NUL-terminated)
    member _.LocalName = Text.Encoding.UTF8.GetString(localName |> Array.takeWhile ((<>) 0uy))
    member _.ScanEnable = scanEnable

    member private _.EventEnabled(code: int) =
        match code with
        | 0x0E | 0x0F | 0x13 | 0xFF -> true
        | c when c >= 0x40 -> (eventMask2 >>> (c - 0x40)) &&& 1UL = 1UL
        | c -> (eventMask >>> (c - 1)) &&& 1UL = 1UL
    member this.Event(code: int, pars: byte[]) =
        if this.EventEnabled code then this.OnEvent(Pkt.event code pars)
    member this.LeEvent(sub: int, pars: byte[]) =
        if this.EventEnabled Ev.LeMeta && (leMask >>> (sub - 1)) &&& 1UL = 1UL then
            this.OnEvent(Pkt.leMeta sub pars)
    member this.LeMaskHas(sub: int) = this.EventEnabled Ev.LeMeta && (leMask >>> (sub - 1)) &&& 1UL = 1UL
    member this.Complete(op: int, ret: byte[]) = this.OnEvent(Pkt.cmdComplete 1 op ret)
    member this.Status(op: int, st: byte) = this.OnEvent(Pkt.cmdStatus st 1 op)
    member this.After(ns: int64, f: unit -> unit) = clock.Schedule(clock.NowNs() + ns, f) |> ignore

    // --------------------------------------------------------- radio side
    member _.HostFeaturesPage1 =
        let b = Array.zeroCreate<byte> 8
        if sspMode <> 0uy then b.[0] <- b.[0] ||| 0x01uy
        if leHost <> 0uy then b.[0] <- b.[0] ||| 0x02uy
        if scHost <> 0uy then b.[0] <- b.[0] ||| 0x08uy
        b
    member this.FeaturesPage(p: int) =
        match p with
        | 0 -> ident.Features
        | 1 -> this.HostFeaturesPage1
        | 2 -> ident.Features2
        | _ -> Array.zeroCreate 8
    member _.ScCapable = ident.Features2.[1] &&& 0x01uy <> 0uy && scHost <> 0uy
    member _.SspEnabled = sspMode <> 0uy

    member this.AdvInfos() : AdvInfo list =
        [ for s in advSets.Values do
            if s.Enabled then
                let legacy = s.Props &&& 0x10 <> 0
                let addr, at =
                    match s.OwnAddrType with
                    | 1 | 3 -> (if isNull s.RandomAddr then randomAddr else s.RandomAddr), 1
                    | _ -> publicAddr, 0
                yield { Handle = s.Handle; Addr = addr; AddrType = at
                        Connectable = s.Props &&& 0x01 <> 0; Scannable = s.Props &&& 0x02 <> 0
                        Directed = s.Props &&& 0x0C <> 0; Legacy = legacy
                        Data = s.Data; ScanRsp = s.ScanRsp
                        IntervalNs = int64 (max 0x20 s.IntervalMin) * 625_000L
                        TxPower = (if s.TxPower = 0x7F then 0 else s.TxPower)
                        PrimaryPhy = s.PrimaryPhy; SecondaryPhy = s.SecondaryPhy; Sid = s.Sid } ]

    interface IBtRadio with
        member _.Name = name
        member _.Addr = publicAddr
        member _.InquiryScanning = scanEnable &&& 1 <> 0
        member _.PageScanning = scanEnable &&& 2 <> 0
        member _.InquiryInfo() =
            { Addr = publicAddr; PscanRepMode = 1; ClassOfDevice = cod; ClockOffset = 0x1234
              Eir = eir }
        member this.IncomingPage(link, from, fromCod) = this.OnIncomingPage(link, from, fromCod)
        member this.Advertising() = this.AdvInfos()
        member this.IncomingLeConn(link, from, initAddr, initType, set, interval, latency, timeout) =
            this.OnIncomingLeConn(link, from, initAddr, initType, set, interval, latency, timeout)
        member this.ScanRequested(set, scanner, st) =
            if this.LeMaskHas LeEv.ScanReqReceived && not set.Legacy then
                this.LeEvent(LeEv.ScanReqReceived, Array.concat [ [| byte set.Handle; byte st |]; scanner ])
        member this.Receive(link, msg) = this.OnAir(link, msg)

    member private this.Radio = this :> IBtRadio
    member private _.ConnByLink(l: AirLink) = conns.Values |> Seq.tryFind (fun c -> obj.ReferenceEquals(c.Link, l))
    member private _.ConnByAddr(a: byte[], kind: LinkKind) =
        conns.Values |> Seq.tryFind (fun c -> c.Kind = kind && Addr.eq c.Peer a)
    member private this.NewHandle() =
        let h = nextHandle
        nextHandle <- (if nextHandle >= 0xEFF then 1 else nextHandle + 1)
        if conns.ContainsKey h || syncConns.ContainsKey h then this.NewHandle() else h
    member private this.Send(c: Conn, p: LinkPdu) = c.Link.Send(this.Radio, Pdu p)

    // ------------------------------------------------------------- reset
    member this.Reset() =
        for c in List.ofSeq conns.Values do
            c.Link.Send(this.Radio, Detach Status.ConnTimeout)
        conns.Clear()
        if syncConns.Count > 0 then this.OnScoClosed()
        syncConns.Clear()
        syncFlow <- false
        voice <- 0x0060
        for d in inquiry do d.Dispose()
        inquiry <- []
        inquiryActive <- false
        for KeyValue(_, (_, t)) in pendingPages do (if not (isNull t) then t.Dispose())
        pendingPages.Clear()
        incoming.Clear()
        for s in advSets.Values do (if not (isNull s.Expiry) then s.Expiry.Dispose())
        advSets.Clear()
        legacyAdvUsed <- false; extAdvUsed <- false
        this.StopScan()
        creating <- None
        if not (isNull createTimer) then createTimer.Dispose(); createTimer <- null
        acceptList.Clear(); resolvList.Clear()
        eventMask <- 0x00001FFFFFFFFFFFUL; eventMask2 <- 0UL; leMask <- 0x1FUL
        scanEnable <- 0; pageTimeout <- 0x2000; connAcceptTimeout <- 0x1F40
        sspMode <- 0uy; scHost <- 0uy; leHost <- 0uy; authEnable <- 0uy; inquiryMode <- 0uy
        eir <- Array.zeroCreate 240; cod <- 0; defLinkPolicy <- 0; autoAccept <- false
        randomAddr <- Array.zeroCreate 6; addrResolution <- 0uy
        defTxOctets <- 27; defTxTime <- 328; defPhy <- (0, 1, 1)
        hostFeatures.Clear()

    /// Power loss: like reset, plus the name and the rest go back to defaults.
    member this.PowerOff() =
        this.Reset()
        localName <- Array.zeroCreate 248

    // =================================================== HCI from host
    member this.Command(pkt: byte[]) =
        if pkt.Length >= 3 then
            let op = Le.u16 pkt 0
            let plen = int pkt.[2]
            let pars = Le.sub pkt 3 plen
            lastCmd <- op
            if pars.Length < plen then trace ($"short command {op:x4}")
            let handled =
                match vendor with
                | Some v ->
                    match v.Command(op, pars) with
                    | Some ret ->
                        if ret.Length > 0 then this.Complete(op, ret)
                        true
                    | None -> false
                | None -> false
            if not handled then
                try this.Dispatch(op, pars)
                with ex ->
                    trace ($"command {op:x4} failed: {ex.Message}")
                    this.Complete(op, [| Status.InvalidParams |])

    member private this.Ok(op: int, ret: byte[]) = this.Complete(op, Array.append [| 0uy |] ret)
    member private this.Ok(op: int) = this.Complete(op, [| 0uy |])

    member private this.Dispatch(op: int, p: byte[]) =
        let og = op >>> 10
        if og = 0x3F then
            this.Complete(op, [| Status.UnknownCommand |])
        elif not (CmdBits.supports commandBits op) && op <> Op.ReadLocalCommands then
            trace ($"unsupported command {op:x4}")
            this.Status(op, Status.UnknownCommand)
        else
        match op with
        // ---------------------------------------------- informational
        | o when o = Op.ReadLocalVersion ->
            this.Ok(op, Array.concat [ [| byte ident.HciVer |]; Le.b16 ident.HciRev; [| byte ident.LmpVer |]
                                       Le.b16 ident.Manufacturer; Le.b16 ident.LmpSubver ])
        | o when o = Op.ReadLocalCommands -> this.Ok(op, commandBits)
        | o when o = Op.ReadLocalFeatures -> this.Ok(op, ident.Features)
        | o when o = Op.ReadLocalExtFeatures ->
            let pg = int p.[0]
            if pg > 2 then this.Complete(op, [| Status.InvalidParams; p.[0]; 2uy |] |> fun a -> Array.append a (Array.zeroCreate 8))
            else this.Ok(op, Array.concat [ [| byte pg; 2uy |]; this.FeaturesPage pg ])
        | o when o = Op.ReadBufferSize ->
            this.Ok(op, Array.concat [ Le.b16 ident.AclMtu; [| byte ident.ScoMtu |]; Le.b16 ident.AclPkts; Le.b16 ident.ScoPkts ])
        | o when o = Op.ReadBdAddr -> this.Ok(op, publicAddr)
        | o when o = Op.ReadLocalCodecs ->
            this.Ok(op, Array.concat [ [| byte ident.Codecs.Length |]; ident.Codecs |> List.map byte |> Array.ofList; [| 0uy |] ])
        | o when o = Op.ReadLocalPairingOpts -> this.Ok(op, [| 0uy; byte ident.MaxEncKeySize |])
        // ---------------------------------------------- baseband
        | o when o = Op.Reset ->
            this.Reset()
            this.Ok(op)
        | o when o = Op.SetEventMask -> eventMask <- BitConverter.ToUInt64(p, 0); this.Ok(op)
        | o when o = Op.SetEventMaskPage2 -> eventMask2 <- BitConverter.ToUInt64(p, 0); this.Ok(op)
        | o when o = Op.SetEventFilter ->
            // 0x00 clear; 0x02 connection setup + all devices + auto-accept flag
            if p.Length > 0 && p.[0] = 0uy then autoAccept <- false
            if p.Length >= 3 && p.[0] = 2uy && p.[1] = 0uy then autoAccept <- p.[2] >= 2uy
            this.Ok(op)
        | o when o = Op.ReadStoredLinkKey -> this.Ok(op, Array.concat [ Le.b16 0; Le.b16 0 ])
        | o when o = Op.WriteStoredLinkKey -> this.Ok(op, [| 0uy |])
        | o when o = Op.DeleteStoredLinkKey -> this.Ok(op, Le.b16 0)
        | o when o = Op.WriteLocalName ->
            localName <- Array.init 248 (fun i -> if i < p.Length then p.[i] else 0uy)
            this.Ok(op)
        | o when o = Op.ReadLocalName -> this.Ok(op, localName)
        | o when o = Op.ReadConnAcceptTimeout -> this.Ok(op, Le.b16 connAcceptTimeout)
        | o when o = Op.WriteConnAcceptTimeout -> connAcceptTimeout <- Le.u16 p 0; this.Ok(op)
        | o when o = Op.ReadPageTimeout -> this.Ok(op, Le.b16 pageTimeout)
        | o when o = Op.WritePageTimeout -> pageTimeout <- Le.u16 p 0; this.Ok(op)
        | o when o = Op.ReadScanEnable -> this.Ok(op, [| byte scanEnable |])
        | o when o = Op.WriteScanEnable -> scanEnable <- int p.[0]; this.Ok(op)
        | o when o = Op.ReadPageScanActivity -> this.Ok(op, Array.append (Le.b16 (fst pscanActivity)) (Le.b16 (snd pscanActivity)))
        | o when o = Op.WritePageScanActivity -> pscanActivity <- (Le.u16 p 0, Le.u16 p 2); this.Ok(op)
        | o when o = Op.ReadInquiryScanActivity -> this.Ok(op, Array.append (Le.b16 (fst iscanActivity)) (Le.b16 (snd iscanActivity)))
        | o when o = Op.WriteInquiryScanActivity -> iscanActivity <- (Le.u16 p 0, Le.u16 p 2); this.Ok(op)
        | o when o = Op.ReadAuthEnable -> this.Ok(op, [| authEnable |])
        | o when o = Op.WriteAuthEnable -> authEnable <- p.[0]; this.Ok(op)
        | o when o = Op.ReadClassOfDev -> this.Ok(op, Le.b24 cod)
        | o when o = Op.WriteClassOfDev -> cod <- Le.u24 p 0; this.Ok(op)
        | o when o = Op.ReadVoiceSetting -> this.Ok(op, Le.b16 voice)
        | o when o = Op.WriteVoiceSetting -> voice <- Le.u16 p 0; this.Ok(op)
        | o when o = Op.ReadAutoFlushTimeout -> this.Ok(op, Array.append (Array.sub p 0 2) (Le.b16 0))
        | o when o = Op.ReadTxPower -> this.ConnOk(op, p, fun _ -> [| 4uy |])
        | o when o = Op.WriteSyncFlowctl -> syncFlow <- p.[0] = 1uy; this.Ok(op)
        | o when o = Op.ReadLinkSupervTimeout -> this.ConnOk(op, p, fun c -> Le.b16 c.SupervTimeout)
        | o when o = Op.WriteLinkSupervTimeout ->
            (match conns.TryGetValue(Le.u16 p 0 &&& 0xFFF) with
             | true, c -> c.SupervTimeout <- Le.u16 p 2; this.Ok(op, Le.b16 c.Handle)
             | _ -> this.Complete(op, Array.append [| Status.UnknownConnection |] (Array.sub p 0 2)))
        | o when o = Op.ReadNumSupportedIac -> this.Ok(op, [| byte ident.NumSupportedIac |])
        | o when o = Op.ReadCurrentIacLap ->
            this.Ok(op, Array.concat ([ [| byte iacLaps.Length |] ] @ (iacLaps |> List.map Le.b24)))
        | o when o = Op.WriteCurrentIacLap ->
            iacLaps <- [ for i in 0 .. int p.[0] - 1 -> Le.u24 p (1 + 3 * i) ]
            this.Ok(op)
        | o when o = Op.SetAfhChannels -> this.Ok(op)
        | o when o = Op.ReadInquiryScanType -> this.Ok(op, [| iscanType |])
        | o when o = Op.WriteInquiryScanType -> iscanType <- p.[0]; this.Ok(op)
        | o when o = Op.ReadInquiryMode -> this.Ok(op, [| inquiryMode |])
        | o when o = Op.WriteInquiryMode -> inquiryMode <- p.[0]; this.Ok(op)
        | o when o = Op.ReadPageScanType -> this.Ok(op, [| pscanType |])
        | o when o = Op.WritePageScanType -> pscanType <- p.[0]; this.Ok(op)
        | o when o = Op.ReadEir -> this.Ok(op, Array.append [| 0uy |] eir)
        | o when o = Op.WriteEir -> eir <- Array.init 240 (fun i -> if i + 1 < p.Length then p.[i + 1] else 0uy); this.Ok(op)
        | o when o = Op.ReadSspMode -> this.Ok(op, [| sspMode |])
        | o when o = Op.WriteSspMode -> sspMode <- p.[0]; this.Ok(op)
        | o when o = Op.ReadLocalOobData -> this.Ok(op, Array.append (rng.Bytes 16) (rng.Bytes 16))
        | o when o = Op.ReadLocalOobExtData -> this.Ok(op, Array.concat [ rng.Bytes 16; rng.Bytes 16; rng.Bytes 16; rng.Bytes 16 ])
        | o when o = Op.ReadInqRspTxPower -> this.Ok(op, [| byte (sbyte ident.InqRspTxPower) |])
        | o when o = Op.ReadDefErrDataReporting -> this.Ok(op, [| errDataReporting |])
        | o when o = Op.WriteDefErrDataReporting -> errDataReporting <- p.[0]; this.Ok(op)
        | o when o = Op.ReadLeHostSupported -> this.Ok(op, [| leHost; 0uy |])
        | o when o = Op.WriteLeHostSupported -> leHost <- p.[0]; this.Ok(op)
        | o when o = Op.ReadScSupport -> this.Ok(op, [| scHost |])
        | o when o = Op.WriteScSupport -> scHost <- p.[0]; this.Ok(op)
        | o when o = Op.ReadAuthPayloadTo -> this.ConnOk(op, p, fun _ -> Le.b16 3000)
        | o when o = Op.WriteAuthPayloadTo -> this.ConnOk(op, p, fun _ -> [||])
        | o when o = Op.WriteSspDebugMode -> this.Ok(op)
        // ---------------------------------------------- link policy
        | o when o = Op.ReadDefLinkPolicy -> this.Ok(op, Le.b16 defLinkPolicy)
        | o when o = Op.WriteDefLinkPolicy -> defLinkPolicy <- Le.u16 p 0; this.Ok(op)
        | o when o = Op.ReadLinkPolicy -> this.ConnOk(op, p, fun c -> Le.b16 c.LinkPolicy)
        | o when o = Op.WriteLinkPolicy ->
            (match conns.TryGetValue(Le.u16 p 0 &&& 0xFFF) with
             | true, c -> c.LinkPolicy <- Le.u16 p 2
             | _ -> ())
            this.ConnOk(op, p, fun _ -> [||])
        | o when o = Op.RoleDiscovery -> this.ConnOk(op, p, fun c -> [| byte c.Role |])
        | o when o = Op.SniffMode || o = Op.ExitSniffMode -> this.SniffCmd(op, p)
        | o when o = Op.SniffSubrate -> this.ConnOk(op, p, fun _ -> [||])
        | o when o = Op.SwitchRole -> this.SwitchRoleCmd(p)
        // ---------------------------------------------- status
        | o when o = Op.ReadRssi -> this.ConnOk(op, p, fun c -> [| byte (sbyte (medium.Rssi(this.Radio, c.Link.Other this.Radio) + 60)) |])
        | o when o = Op.ReadLinkQuality -> this.ConnOk(op, p, fun _ -> [| 0xFFuy |])
        | o when o = Op.ReadFailedContact -> this.ConnOk(op, p, fun _ -> Le.b16 0)
        | o when o = Op.ReadAfhMap -> this.ConnOk(op, p, fun _ -> Array.append [| 1uy |] (Array.init 10 (fun i -> if i = 9 then 0x7Fuy else 0xFFuy)))
        | o when o = Op.ReadClock ->
            let clk = uint32 ((clock.NowNs() / 312_500L) &&& 0x0FFFFFFFL)
            this.Ok(op, Array.concat [ Array.sub (Array.append p [| 0uy; 0uy |]) 0 2; Le.b32 clk; Le.b16 0 ])
        | o when o = Op.ReadEncKeySize -> this.ConnOk(op, p, fun _ -> [| 16uy |])
        // ---------------------------------------------- link control
        | o when o = Op.Inquiry -> this.InquiryCmd(p)
        | o when o = Op.InquiryCancel ->
            for d in inquiry do d.Dispose()
            inquiry <- []
            inquiryActive <- false
            this.Ok(op)
        | o when o = Op.PeriodicInquiry -> this.Ok(op)
        | o when o = Op.ExitPeriodicInquiry -> this.Ok(op)
        | o when o = Op.CreateConn -> this.CreateConnCmd(p)
        | o when o = Op.CreateConnCancel -> this.CreateConnCancelCmd(p)
        | o when o = Op.AcceptConnReq -> this.AcceptConnCmd(p)
        | o when o = Op.RejectConnReq -> this.RejectConnCmd(p)
        | o when o = Op.Disconnect -> this.DisconnectCmd(p)
        | o when o = Op.RemoteNameReq -> this.RemoteNameCmd(p)
        | o when o = Op.RemoteNameReqCancel ->
            this.Ok(op, Array.sub p 0 6)
        | o when o = Op.ReadRemoteFeatures -> this.ConnStatus(op, p, fun c -> this.WithFeatures(c, fun () ->
                                                    this.Event(Ev.RemoteFeatures, Array.concat [ [| 0uy |]; Le.b16 c.Handle; c.RemoteFeatures.[0] ])))
        | o when o = Op.ReadRemoteExtFeatures ->
            let pg = if p.Length > 2 then int p.[2] else 0
            this.ConnStatus(op, p, fun c -> this.WithFeatures(c, fun () ->
                let f = if pg <= 2 then c.RemoteFeatures.[pg] else Array.zeroCreate 8
                this.Event(Ev.RemoteExtFeatures, Array.concat [ [| 0uy |]; Le.b16 c.Handle; [| byte pg; byte c.RemoteMaxPage |]; f ])))
        | o when o = Op.ReadRemoteVersion -> this.ConnStatus(op, p, fun c -> this.WithFeatures(c, fun () ->
                                                let (v, m, s) = c.RemoteVersion
                                                this.Event(Ev.RemoteVersion, Array.concat [ [| 0uy |]; Le.b16 c.Handle; [| byte v |]; Le.b16 m; Le.b16 s ])))
        | o when o = Op.ReadClockOffset -> this.ConnStatus(op, p, fun c ->
                                              this.After(2_500_000L, fun () ->
                                                  this.Event(Ev.ClockOffset, Array.concat [ [| 0uy |]; Le.b16 c.Handle; Le.b16 0x1234 ])))
        | o when o = Op.ChangeConnPtype -> this.ConnStatus(op, p, fun c ->
                                              c.PacketType <- Le.u16 p 2
                                              this.After(2_500_000L, fun () ->
                                                  this.Event(Ev.PktTypeChange, Array.concat [ [| 0uy |]; Le.b16 c.Handle; Le.b16 c.PacketType ])))
        | o when o = Op.AuthRequested -> this.AuthRequestedCmd(p)
        | o when o = Op.SetConnEncrypt -> this.SetEncryptCmd(p)
        | o when o = Op.LinkKeyReply -> this.LinkKeyReplyCmd(op, p, Some (Array.sub p 6 16))
        | o when o = Op.LinkKeyNegReply -> this.LinkKeyReplyCmd(op, p, None)
        | o when o = Op.PinCodeReply || o = Op.PinCodeNegReply ->
            this.Ok(op, Array.sub p 0 6)
            match this.ConnByAddr(Array.sub p 0 6, BrEdr) with
            | Some c -> this.AuthDone(c, Status.PairingNotAllowed)
            | None -> ()
        | o when o = Op.IoCapReply -> this.IoCapReplyCmd(op, p, true)
        | o when o = Op.IoCapNegReply -> this.IoCapReplyCmd(op, p, false)
        | o when o = Op.UserConfirmReply -> this.UserConfirmCmd(op, p, true)
        | o when o = Op.UserConfirmNegReply -> this.UserConfirmCmd(op, p, false)
        | o when o = Op.UserPasskeyReply || o = Op.UserPasskeyNegReply -> this.UserConfirmCmd(op, p, false)
        | o when o = Op.RemoteOobDataReply || o = Op.RemoteOobDataNegReply || o = Op.RemoteOobExtDataReply ->
            this.Ok(op, Array.sub p 0 6)
        | o when o = Op.SetupSyncConn -> this.SetupSync(p)
        | o when o = Op.AcceptSyncConnReq || o = Op.RejectSyncConnReq -> this.AnswerSync(op, p)
        // ---------------------------------------------- LE
        | o when (o >>> 10) = 0x08 -> this.LeDispatch(op, p)
        | _ ->
            trace ($"unhandled command {op:x4}")
            this.Status(op, Status.UnknownCommand)

    /// Command Complete with status + handle + extra, or unknown handle.
    member private this.ConnOk(op: int, p: byte[], f: Conn -> byte[]) =
        let h = Le.u16 p 0 &&& 0xFFF
        match conns.TryGetValue h with
        | true, c -> this.Ok(op, Array.append (Le.b16 h) (f c))
        | _ -> this.Complete(op, Array.concat [ [| Status.UnknownConnection |]; Le.b16 h; Array.zeroCreate (f (Conn(0, BrEdr, Addr.zero, 0, null, 0)) |> Array.length) ])
    /// Command Status, then run f (events later).
    member private this.ConnStatus(op: int, p: byte[], f: Conn -> unit) =
        let h = Le.u16 p 0 &&& 0xFFF
        match conns.TryGetValue h with
        | true, c ->
            this.Status(op, 0uy)
            f c
        | _ -> this.Status(op, Status.UnknownConnection)

    member private this.WithFeatures(c: Conn, f: unit -> unit) =
        if c.FeaturesKnown then this.After(1_250_000L, f)
        else c.PendingFeatures <- c.PendingFeatures @ [ f ]

    // =========================================================== inquiry
    member private this.InquiryCmd(p: byte[]) =
        let len = int p.[3]
        let maxRsp = int p.[4]
        if inquiryActive then this.Status(Op.Inquiry, Status.CommandDisallowed)
        else
        this.Status(Op.Inquiry, 0uy)
        inquiryActive <- true
        let durNs = int64 (max 1 len) * 1_280_000_000L
        let responders = medium.InquiryScan(this.Radio)
        let mutable n = 0
        let timers = List<IDisposable>()
        for r in responders do
            if maxRsp = 0 || n < maxRsp then
                n <- n + 1
                let delay = int64 (rng.Range(20, 400)) * 1_000_000L
                if delay < durNs then
                    timers.Add(clock.Schedule(clock.NowNs() + delay, fun () ->
                        if inquiryActive && r.InquiryScanning then this.InquiryResult(r)))
        let finish () =
            if inquiryActive then
                inquiryActive <- false
                inquiry <- []
                this.Event(Ev.InquiryComplete, [| 0uy |])
        timers.Add(clock.Schedule(clock.NowNs() + durNs, finish))
        inquiry <- List.ofSeq timers

    member private this.InquiryResult(r: IBtRadio) =
        let i = r.InquiryInfo()
        let rssi = byte (sbyte (medium.Rssi(this.Radio, r)))
        let common = Array.concat [ i.Addr; [| byte i.PscanRepMode; 0uy |] ]
        let hasEir = i.Eir.Length > 0 && Array.exists ((<>) 0uy) i.Eir
        match inquiryMode with
        | 2uy when hasEir ->
            this.Event(Ev.ExtInquiryResult, Array.concat [ [| 1uy |]; common; Le.b24 i.ClassOfDevice; Le.b16 i.ClockOffset; [| rssi |]
                                                           Array.init 240 (fun k -> if k < i.Eir.Length then i.Eir.[k] else 0uy) ])
        | 1uy | 2uy ->
            this.Event(Ev.InquiryResultRssi, Array.concat [ [| 1uy |]; common; Le.b24 i.ClassOfDevice; Le.b16 i.ClockOffset; [| rssi |] ])
        | _ ->
            this.Event(Ev.InquiryResult, Array.concat [ [| 1uy |]; common; [| 0uy |]; Le.b24 i.ClassOfDevice; Le.b16 i.ClockOffset ])

    // ===================================================== BR/EDR connect
    member private this.CreateConnCmd(p: byte[]) =
        let addr = Array.sub p 0 6
        let key = Addr.str addr
        if (this.ConnByAddr(addr, BrEdr)).IsSome then this.Status(Op.CreateConn, Status.ConnAlreadyExists)
        elif pendingPages.ContainsKey key then this.Status(Op.CreateConn, Status.CommandDisallowed)
        else
        this.Status(Op.CreateConn, 0uy)
        let delay = int64 (rng.Range(5, 40)) * 1_000_000L
        let link = medium.Page(this.Radio, addr, cod, delay)
        let timeoutNs = int64 pageTimeout * 625_000L
        let fail (st: byte) =
            pendingPages.Remove key |> ignore
            this.Event(Ev.ConnComplete, Array.concat [ [| st |]; Le.b16 0; addr; [| 1uy; 0uy |] ])
        let t = clock.Schedule(clock.NowNs() + (match link with Some _ -> timeoutNs + int64 connAcceptTimeout * 625_000L | None -> timeoutNs), fun () ->
                    if pendingPages.ContainsKey key then
                        (match link with Some l -> l.Send(this.Radio, Detach Status.PageTimeout) | None -> ())
                        fail (if link.IsSome then Status.ConnTimeout else Status.PageTimeout))
        pendingPages.[key] <- (link, t)

    member private this.CreateConnCancelCmd(p: byte[]) =
        let addr = Array.sub p 0 6
        let key = Addr.str addr
        match pendingPages.TryGetValue key with
        | true, (link, t) ->
            t.Dispose()
            pendingPages.Remove key |> ignore
            (match link with Some l -> l.Send(this.Radio, Detach Status.ConnTimeout) | None -> ())
            this.Ok(Op.CreateConnCancel, addr)
            this.Event(Ev.ConnComplete, Array.concat [ [| Status.UnknownConnection |]; Le.b16 0; addr; [| 1uy; 0uy |] ])
        | _ -> this.Complete(Op.CreateConnCancel, Array.append [| Status.UnknownConnection |] addr)

    /// Page received (we are in page scan): ask the host (or auto-accept).
    member this.OnIncomingPage(link: AirLink, from: IBtRadio, fromCod: int) =
        let key = Addr.str from.Addr
        if (this.ConnByAddr(from.Addr, BrEdr)).IsSome || scanEnable &&& 2 = 0 then
            link.Send(this.Radio, Detach Status.ConnAlreadyExists)
        else
            incoming.[key] <- (link, from)
            if autoAccept then this.AcceptIncoming(from.Addr, 1)
            else
                this.Event(Ev.ConnRequest, Array.concat [ from.Addr; Le.b24 fromCod; [| 1uy |] ])
                this.After(int64 connAcceptTimeout * 625_000L, fun () ->
                    if incoming.ContainsKey key then
                        incoming.Remove key |> ignore
                        link.Send(this.Radio, Detach Status.AcceptTimeout)
                        this.Event(Ev.ConnComplete, Array.concat [ [| Status.AcceptTimeout |]; Le.b16 0; from.Addr; [| 1uy; 0uy |] ]))

    member private this.AcceptConnCmd(p: byte[]) =
        let addr = Array.sub p 0 6
        if incoming.ContainsKey(Addr.str addr) then
            this.Status(Op.AcceptConnReq, 0uy)
            this.AcceptIncoming(addr, int p.[6])
        else this.Status(Op.AcceptConnReq, Status.UnknownConnection)

    /// role: 0x00 = become master (role switch), 0x01 = remain slave.
    member private this.AcceptIncoming(addr: byte[], role: int) =
        let key = Addr.str addr
        match incoming.TryGetValue key with
        | true, (link, from) ->
            incoming.Remove key |> ignore
            let c = Conn(this.NewHandle(), BrEdr, Array.copy addr, 0, link, 1)
            conns.[c.Handle] <- c
            c.LinkPolicy <- defLinkPolicy
            link.Send(this.Radio, Pdu (LmpSwitchAccepted))   // "host connection accepted"
            if role = 0 then
                c.Role <- 0
                this.After(2_500_000L, fun () ->
                    this.Event(Ev.RoleChange, Array.concat [ [| 0uy |]; addr; [| 0uy |] ]))
            this.After(5_000_000L, fun () ->
                if c.Up then
                    this.Event(Ev.ConnComplete, Array.concat [ [| 0uy |]; Le.b16 c.Handle; addr; [| 1uy; 0uy |] ])
                    this.StartFeatureExchange c)
            if role = 0 then link.Send(this.Radio, Pdu LmpSwitchReq)
        | _ -> ()

    member private this.RejectConnCmd(p: byte[]) =
        let addr = Array.sub p 0 6
        let key = Addr.str addr
        match incoming.TryGetValue key with
        | true, (link, _) ->
            incoming.Remove key |> ignore
            this.Status(Op.RejectConnReq, 0uy)
            let reason = if p.Length > 6 then p.[6] else Status.RejectedSecurity
            link.Send(this.Radio, Detach reason)
            this.After(1_250_000L, fun () ->
                this.Event(Ev.ConnComplete, Array.concat [ [| reason |]; Le.b16 0; addr; [| 1uy; 0uy |] ]))
        | _ -> this.Status(Op.RejectConnReq, Status.UnknownConnection)

    member private this.StartFeatureExchange(c: Conn) =
        this.Send(c, LmpVersionReq)
        this.Send(c, LmpFeaturesReq 0)
        this.Send(c, LmpFeaturesReq 1)
        this.Send(c, LmpFeaturesReq 2)

    member private this.DisconnectCmd(p: byte[]) =
        let h = Le.u16 p 0 &&& 0xFFF
        match conns.TryGetValue h with
        | true, c ->
            this.Status(Op.Disconnect, 0uy)
            c.Link.Send(this.Radio, Detach p.[2])
            this.After(c.Link.LatencyNs * 2L, fun () -> this.Dropped(c, Status.LocalHostTerm))
        | _ ->
            match syncConns.TryGetValue h with
            | true, c ->
                this.Status(Op.Disconnect, 0uy)
                this.Send(c, LmpSyncDetach p.[2])
                this.DropSync(c, Status.LocalHostTerm)
            | _ -> this.Status(Op.Disconnect, Status.UnknownConnection)

    member private this.SyncComplete(c: Conn, status, mode) =
        let h =
            if status <> Status.Success then
                c.Sync <- SyncIdle
                0
            else
                let h = this.NewHandle()
                syncConns.Add(h, c)
                c.Sync <- SyncOpen h
                h
        let interval, window, len = if status = Status.Success then 6uy, 2uy, 48 else 0uy, 0uy, 0
        this.Event(Ev.SyncConnComplete,
            Array.concat [ [| status |]; Le.b16 h; c.Peer; [| 2uy; interval; window |]
                           Le.b16 len; Le.b16 len; [| mode |] ])

    member private this.SetupSync(p: byte[]) =
        let op = Op.SetupSyncConn
        if p.Length <> 17 then this.Status(op, Status.InvalidParams)
        else
            match conns.TryGetValue(Le.u16 p 0 &&& 0xFFF) with
            | true, c when c.Kind = BrEdr && c.Link.Up && c.Sync = SyncIdle ->
                let voiceSetting = Le.u16 p 12
                if voiceSetting &&& 3 <> 0 then this.Status(op, Status.Unsupported)
                else
                    let cvsd = 2uy
                    this.Status(op, Status.Success)
                    c.Sync <- SyncOutgoing cvsd
                    this.Send(c, LmpSyncReq cvsd)
            | true, _ -> this.Status(op, Status.CommandDisallowed)
            | _ -> this.Status(op, Status.UnknownConnection)

    member private this.AnswerSync(op, p: byte[]) =
        let accept = op = Op.AcceptSyncConnReq
        if p.Length <> (if accept then 21 else 7) then this.Status(op, Status.InvalidParams)
        else
            match this.ConnByAddr(Le.sub p 0 6, BrEdr) with
            | Some c ->
                match c.Sync with
                | SyncIncoming mode ->
                    this.Status(op, Status.Success)
                    let status = if accept then Status.Success else p.[6]
                    this.Send(c, LmpSyncRsp status)
                    this.SyncComplete(c, status, mode)
                | _ -> this.Status(op, Status.CommandDisallowed)
            | None -> this.Status(op, Status.UnknownConnection)

    member private this.DropSync(c: Conn, reason: byte) =
        match c.Sync with
        | SyncOpen h ->
            c.Sync <- SyncIdle
            syncConns.Remove h |> ignore
            this.OnScoClosed()
            this.Event(Ev.DisconnComplete, Array.concat [ [| 0uy |]; Le.b16 h; [| reason |] ])
        | SyncOutgoing mode -> this.SyncComplete(c, reason, mode)
        | _ -> c.Sync <- SyncIdle

    member this.ScoFromHost(p: byte[], n: int) =
        if n >= 3 && n = 3 + int p.[2] && int p.[2] <= ident.ScoMtu then
            let h = Le.u16 p 0 &&& 0xFFF
            match syncConns.TryGetValue h with
            | true, c when c.Link.Up ->
                c.Link.Send(this.Radio, Voice (Le.sub p 3 (int p.[2])))
                if syncFlow then
                    this.Event(Ev.NumCompletedPackets, Array.concat [ [| 1uy |]; Le.b16 h; Le.b16 1 ])
            | _ -> ()


    member private this.Dropped(c: Conn, reason: byte) =
        if conns.ContainsKey c.Handle && c.Up then
            this.DropSync(c, reason)
            c.Up <- false
            conns.Remove c.Handle |> ignore
            this.Event(Ev.DisconnComplete, Array.concat [ [| 0uy |]; Le.b16 c.Handle; [| reason |] ])
            if c.Kind = Le then this.ResumeAdvAfterConn()

    member private this.RemoteNameCmd(p: byte[]) =
        let addr = Array.sub p 0 6
        this.Status(Op.RemoteNameReq, 0uy)
        let finish (st: byte) (nm: byte[]) (feat: byte[] option) =
            (match feat with
             | Some f -> this.Event(Ev.RemoteHostFeatures, Array.append addr f)
             | None -> ())
            this.Event(Ev.RemoteNameComplete, Array.concat [ [| st |]; addr; Array.init 248 (fun i -> if i < nm.Length then nm.[i] else 0uy) ])
        match this.ConnByAddr(addr, BrEdr) with
        | Some c ->
            this.Send(c, LmpNameReq)
            c.PendingName <- Some (fun nm -> finish 0uy nm None)
        | None ->
            match medium.Pageable(this.Radio, addr) with
            | Some r ->
                let nm = match r with :? Controller as rc -> rc.NameBytes | _ -> [||]
                let hf = match r with :? Controller as rc -> rc.HostFeaturesPage1 | _ -> Array.zeroCreate 8
                this.After(int64 (rng.Range(20, 60)) * 1_000_000L, fun () -> finish 0uy nm (Some hf))
            | None ->
                this.After(int64 pageTimeout * 625_000L, fun () -> finish Status.PageTimeout [||] None)

    member _.NameBytes = localName |> Array.takeWhile ((<>) 0uy)

    member private this.SniffCmd(op: int, p: byte[]) =
        this.ConnStatus(op, p, fun c ->
            let sniff = op = Op.SniffMode
            c.Mode <- (if sniff then 2 else 0)
            let interval = if sniff then Le.u16 p 2 else 0
            this.Send(c, (if sniff then LmpSniff interval else LmpUnsniff))
            this.After(3_750_000L, fun () ->
                this.Event(Ev.ModeChange, Array.concat [ [| 0uy |]; Le.b16 c.Handle; [| byte c.Mode |]; Le.b16 interval ])))

    member private this.SwitchRoleCmd(p: byte[]) =
        let addr = Array.sub p 0 6
        match this.ConnByAddr(addr, BrEdr) with
        | Some c ->
            this.Status(Op.SwitchRole, 0uy)
            let want = int p.[6]
            if want <> c.Role then
                c.Role <- want
                this.Send(c, LmpSwitchReq)
            this.After(5_000_000L, fun () -> this.Event(Ev.RoleChange, Array.concat [ [| 0uy |]; addr; [| byte c.Role |] ]))
        | None -> this.Status(Op.SwitchRole, Status.UnknownConnection)

    // ===================================================== security (BR/EDR)
    member private this.Master(c: Conn) = if c.Role = 0 then publicAddr else c.Peer
    member private this.Slave(c: Conn) = if c.Role = 0 then c.Peer else publicAddr

    member private this.AuthRequestedCmd(p: byte[]) =
        this.ConnStatus(Op.AuthRequested, p, fun c ->
            if c.AuthPending then ()
            else
                c.AuthPending <- true
                this.After(1_000_000L, fun () -> this.Event(Ev.LinkKeyRequest, c.Peer)))

    member private this.AuthDone(c: Conn, st: byte) =
        if c.AuthPending then
            c.AuthPending <- false
            this.Event(Ev.AuthComplete, Array.concat [ [| st |]; Le.b16 c.Handle ])
            if st = 0uy then c.Authenticated <- true
            if c.EncPending && st <> 0uy then
                c.EncPending <- false
                this.Event(Ev.EncryptChange, Array.concat [ [| st |]; Le.b16 c.Handle; [| 0uy |] ])
            elif c.EncPending then this.StartEncryption c

    member private this.LinkKeyReplyCmd(op: int, p: byte[], key: byte[] option) =
        let addr = Array.sub p 0 6
        this.Ok(op, addr)
        match this.ConnByAddr(addr, BrEdr) with
        | Some c ->
            match key, c.AuRand with
            | Some k, null when c.AuthPending ->
                // initiator: authenticate with the stored key
                c.LinkKey <- k
                c.AuRand <- rng.Bytes 16
                this.Send(c, LmpAuRand c.AuRand)
            | Some k, r when not (isNull r) ->
                // responder: answer the challenge with the host's key
                c.LinkKey <- k
                this.AnswerAuRand(c, r)
            | None, r when not (isNull r) ->
                c.AuRand <- null
                this.Send(c, LmpAuFailed Status.KeyMissing)
            | None, _ when c.AuthPending ->
                // no key: Secure Simple Pairing if both hosts support it
                if sspMode <> 0uy && (c.RemoteFeatures.[1].[0] &&& 1uy <> 0uy || not c.FeaturesKnown) then
                    c.Ssp <- SspState(Initiator = true)
                    this.Event(Ev.IoCapaRequest, c.Peer)
                else
                    this.Event(Ev.PinCodeRequest, c.Peer)
            | _ -> ()
        | None -> ()

    member private this.AnswerAuRand(c: Conn, ra: byte[]) =
        let rb = rng.Bytes 16
        let (_, sresS, _) = Bt.h5 (Bt.h4 (Bt.rev c.LinkKey) (Bt.rev (this.Master c)) (Bt.rev (this.Slave c))) ra rb
        c.AuRand <- ra
        c.LocalRand <- rb
        this.Send(c, LmpSres(sresS, rb))

    member private this.IoCapReplyCmd(op: int, p: byte[], accept: bool) =
        let addr = Array.sub p 0 6
        this.Ok(op, addr)
        match this.ConnByAddr(addr, BrEdr) with
        | Some c when not (isNull c.Ssp) ->
            let s = c.Ssp
            if not accept then
                let reason = if p.Length > 6 then p.[6] else Status.PairingNotAllowed
                this.Send(c, LmpPairingRejected reason)
                this.SspFailed(c, reason)
            else
                let io = (int p.[6], int p.[7], int p.[8])
                s.LocalIo <- Some io
                let (a, b, d) = io
                if s.Initiator then this.Send(c, LmpIoCapReq(a, b, d))
                else this.Send(c, LmpIoCapRes(a, b, d))
        | _ -> ()

    member private this.SspFailed(c: Conn, st: byte) =
        if not (isNull c.Ssp) then
            c.Ssp <- null
            this.Event(Ev.SimplePairComplete, Array.append [| st |] c.Peer)
        this.AuthDone(c, st)

    member private this.UserConfirmCmd(op: int, p: byte[], yes: bool) =
        let addr = Array.sub p 0 6
        this.Ok(op, addr)
        match this.ConnByAddr(addr, BrEdr) with
        | Some c when not (isNull c.Ssp) ->
            let s = c.Ssp
            if not yes then
                this.Send(c, LmpNumericFailed)
                this.SspFailed(c, Status.AuthFailure)
            else
                s.LocalConfirmed <- true
                this.SspStage2 c
        | _ -> ()

    member private this.IoBytes(io: int * int * int) = let (i, o, a) = io in [| byte a; byte o; byte i |]

    /// Authentication stage 2 (DHKey checks), once the local host confirmed.
    member private this.SspStage2(c: Conn) =
        let s = c.Ssp
        if not (isNull s) && s.LocalConfirmed && not s.Finished then
            let a, b = (if s.Initiator then publicAddr, c.Peer else c.Peer, publicAddr)
            let na, nb = (if s.Initiator then s.Nlocal, s.Nremote else s.Nremote, s.Nlocal)
            let ioA = if s.Initiator then s.LocalIo.Value else s.RemoteIo.Value
            let ioB = if s.Initiator then s.RemoteIo.Value else s.LocalIo.Value
            let ea = Bt.f3 s.DhKey na nb (Array.zeroCreate 16) (this.IoBytes ioA) (Bt.rev a) (Bt.rev b)
            let eb = Bt.f3 s.DhKey nb na (Array.zeroCreate 16) (this.IoBytes ioB) (Bt.rev b) (Bt.rev a)
            if s.Initiator then
                if isNull s.RemoteCheck then this.Send(c, LmpDhkeyCheck ea)
                elif s.RemoteCheck = eb then this.SspSucceeded c
                else
                    this.Send(c, LmpDhkeyCheckFailed)
                    this.SspFailed(c, Status.AuthFailure)
            elif not (isNull s.RemoteCheck) then
                if s.RemoteCheck = ea then
                    this.Send(c, LmpDhkeyCheck eb)
                    this.SspSucceeded c
                else
                    this.Send(c, LmpDhkeyCheckFailed)
                    this.SspFailed(c, Status.AuthFailure)

    member private this.SspSucceeded(c: Conn) =
        let s = c.Ssp
        s.Finished <- true
        let na, nb = (if s.Initiator then s.Nlocal, s.Nremote else s.Nremote, s.Nlocal)
        let key = Bt.f2 s.DhKey na nb (Bt.rev (this.Master c)) (Bt.rev (this.Slave c))
        let (li, _, la) = s.LocalIo.Value
        let (ri, _, ra) = s.RemoteIo.Value
        let mitm = (la ||| ra) &&& 1 = 1
        let numeric = li = 1 && ri = 1
        // P-256 link keys are authenticated only when MITM protection was used.
        let ktype = if mitm && numeric then 0x08 else 0x07
        c.LinkKey <- Bt.rev key
        c.KeyType <- ktype
        c.Ssp <- null
        this.Event(Ev.SimplePairComplete, Array.append [| 0uy |] c.Peer)
        this.Event(Ev.LinkKeyNotify, Array.concat [ c.Peer; c.LinkKey; [| byte ktype |] ])
        if s.Initiator && c.AuthPending then
            c.AuRand <- rng.Bytes 16
            this.Send(c, LmpAuRand c.AuRand)

    member private this.SetEncryptCmd(p: byte[]) =
        this.ConnStatus(Op.SetConnEncrypt, p, fun c ->
            if p.[2] = 0uy then
                c.Encrypted <- 0uy
                this.Send(c, LmpEncStart false)
                this.After(2_500_000L, fun () -> this.Event(Ev.EncryptChange, Array.concat [ [| 0uy |]; Le.b16 c.Handle; [| 0uy |] ]))
            elif c.Authenticated || not (isNull c.LinkKey) then this.StartEncryption c
            else
                c.EncPending <- true
                c.AuthPending <- true
                this.Event(Ev.LinkKeyRequest, c.Peer))

    member private this.StartEncryption(c: Conn) =
        c.EncPending <- false
        this.Send(c, LmpEncStart true)

    member private this.EncMode(c: Conn) =
        if this.ScCapable && c.RemoteFeatures.[2].[1] &&& 1uy <> 0uy && c.RemoteFeatures.[1].[0] &&& 8uy <> 0uy then 2uy else 1uy

    member private this.EncChanged(c: Conn, st: byte, enabled: byte) =
        if st = 0uy then c.Encrypted <- enabled
        if this.EventEnabled Ev.EncryptChangeV2 then
            this.Event(Ev.EncryptChangeV2, Array.concat [ [| st |]; Le.b16 c.Handle; [| enabled; 16uy |] ])
        else this.Event(Ev.EncryptChange, Array.concat [ [| st |]; Le.b16 c.Handle; [| enabled |] ])

    // ========================================================= air input
    member this.OnAir(link: AirLink, msg: AirMsg) =
        // page answer (we are the pager)?
        let pageKey = Addr.str (link.Other(this.Radio)).Addr
        match pendingPages.TryGetValue pageKey with
        | true, (Some l, t) when obj.ReferenceEquals(l, link) ->
            match msg with
            | Pdu LmpSwitchAccepted ->
                t.Dispose()
                pendingPages.Remove pageKey |> ignore
                let c = Conn(this.NewHandle(), BrEdr, Array.copy (link.Other this.Radio).Addr, 0, link, 0)
                c.LinkPolicy <- defLinkPolicy
                conns.[c.Handle] <- c
                this.After(5_000_000L, fun () ->
                    if c.Up then
                        this.Event(Ev.ConnComplete, Array.concat [ [| 0uy |]; Le.b16 c.Handle; c.Peer; [| 1uy; 0uy |] ])
                        this.StartFeatureExchange c)
            | Detach reason ->
                t.Dispose()
                pendingPages.Remove pageKey |> ignore
                this.Event(Ev.ConnComplete, Array.concat [ [| reason |]; Le.b16 0; (link.Other this.Radio).Addr; [| 1uy; 0uy |] ])
            | _ -> ()
        | _ ->
        match this.ConnByLink link with
        | None ->
            match msg with
            | Detach _ ->
                // the pager gave up before we accepted
                let k = Addr.str (link.Other this.Radio).Addr
                if incoming.ContainsKey k then incoming.Remove k |> ignore
            | _ -> ()
        | Some c ->
            match msg with
            | Detach reason -> this.Dropped(c, reason)
            | Data (start, payload) ->
                let pb = if start then Pb.FirstFlush else Pb.Continuing
                this.OnAcl(Pkt.acl c.Handle pb payload)
            | Voice payload ->
                match c.Sync with
                | SyncOpen h when c.Link.Up -> this.OnSco(Pkt.sco h payload)
                | _ -> ()
            | Pdu pdu -> this.OnPdu(c, pdu)

    member private this.OnPdu(c: Conn, pdu: LinkPdu) =
        match pdu with
        | LmpSyncReq mode ->
            if c.Sync = SyncIdle then
                c.Sync <- SyncIncoming mode
                this.Event(Ev.ConnRequest, Array.concat [ c.Peer; Le.b24 0; [| 2uy |] ])
            else this.Send(c, LmpSyncRsp Status.CommandDisallowed)
        | LmpSyncRsp status ->
            match c.Sync with
            | SyncOutgoing mode -> this.SyncComplete(c, status, mode)
            | _ -> ()
        | LmpSyncDetach reason -> this.DropSync(c, reason)
        | LmpVersionReq -> this.Send(c, LmpVersionRes(ident.LmpVer, ident.Manufacturer, ident.LmpSubver))
        | LmpVersionRes (v, m, s) -> c.RemoteVersion <- (v, m, s)
        | LmpFeaturesReq pg -> this.Send(c, LmpFeaturesRes(pg, 2, this.FeaturesPage pg))
        | LmpFeaturesRes (pg, maxp, f) ->
            if pg <= 2 then c.RemoteFeatures.[pg] <- f
            c.RemoteMaxPage <- maxp
            if pg = 2 && not c.FeaturesKnown then
                c.FeaturesKnown <- true
                let pend = c.PendingFeatures
                c.PendingFeatures <- []
                for f in pend do this.After(0L, f)
        | LmpNameReq -> this.Send(c, LmpNameRes this.NameBytes)
        | LmpNameRes nm ->
            match c.PendingName with
            | Some f -> c.PendingName <- None; f nm
            | None -> ()
        | LmpClkOffsetReq -> this.Send(c, LmpClkOffsetRes 0x1234)
        | LmpSwitchReq ->
            c.Role <- 1 - c.Role
            if c.Role = 0 || true then
                this.Event(Ev.RoleChange, Array.concat [ [| 0uy |]; c.Peer; [| byte c.Role |] ])
        | LmpSniff interval ->
            c.Mode <- 2
            this.Event(Ev.ModeChange, Array.concat [ [| 0uy |]; Le.b16 c.Handle; [| 2uy |]; Le.b16 interval ])
        | LmpUnsniff ->
            c.Mode <- 0
            this.Event(Ev.ModeChange, Array.concat [ [| 0uy |]; Le.b16 c.Handle; [| 0uy |]; Le.b16 0 ])
        // ---------------------------------------------------------- SSP
        | LmpIoCapReq (io, oob, auth) ->
            if sspMode = 0uy then this.Send(c, LmpPairingRejected Status.SimplePairingNotSupported)
            else
                c.Ssp <- SspState(Initiator = false, RemoteIo = Some (io, oob, auth))
                this.Event(Ev.IoCapaReply, Array.concat [ c.Peer; [| byte io; byte oob; byte auth |] ])
                this.Event(Ev.IoCapaRequest, c.Peer)
        | LmpIoCapRes (io, oob, auth) when not (isNull c.Ssp) ->
            let s = c.Ssp
            s.RemoteIo <- Some (io, oob, auth)
            this.Event(Ev.IoCapaReply, Array.concat [ c.Peer; [| byte io; byte oob; byte auth |] ])
            s.Key <- P256Key.Generate rng
            this.Send(c, LmpPublicKey(s.Key.X, s.Key.Y))
        | LmpPairingRejected reason -> this.SspFailed(c, reason)
        | LmpPublicKey (x, y) when not (isNull c.Ssp) ->
            let s = c.Ssp
            s.RemoteX <- x; s.RemoteY <- y
            if not s.Initiator then
                s.Key <- P256Key.Generate rng
                this.Send(c, LmpPublicKey(s.Key.X, s.Key.Y))
            match s.Key.DhKey(x, y) with
            | None ->
                this.Send(c, LmpPairingRejected Status.AuthFailure)
                this.SspFailed(c, Status.AuthFailure)
            | Some dh ->
                s.DhKey <- dh
                if not s.Initiator then
                    s.Nlocal <- rng.Bytes 16
                    this.Send(c, LmpCommitment(Bt.f1 s.Key.X x s.Nlocal 0uy))
        | LmpCommitment cb when not (isNull c.Ssp) ->
            let s = c.Ssp
            s.RemoteCommit <- cb
            s.Nlocal <- rng.Bytes 16
            this.Send(c, LmpNonce s.Nlocal)
        | LmpNonce n when not (isNull c.Ssp) ->
            let s = c.Ssp
            s.Nremote <- n
            if not s.Initiator then this.Send(c, LmpNonce s.Nlocal)
            let ok = not s.Initiator || s.RemoteCommit = Bt.f1 s.RemoteX s.Key.X n 0uy
            if not ok then
                this.Send(c, LmpPairingRejected Status.AuthFailure)
                this.SspFailed(c, Status.AuthFailure)
            else
                let pkax, pkbx = (if s.Initiator then s.Key.X, s.RemoteX else s.RemoteX, s.Key.X)
                let na, nb = (if s.Initiator then s.Nlocal, s.Nremote else s.Nremote, s.Nlocal)
                let v = Bt.g pkax pkbx na nb % 1000000u
                s.Value <- int v
                this.Event(Ev.UserConfirmRequest, Array.append c.Peer (Le.b32 v))
        | LmpNumericFailed | LmpDhkeyCheckFailed -> this.SspFailed(c, Status.AuthFailure)
        | LmpDhkeyCheck e when not (isNull c.Ssp) ->
            c.Ssp.RemoteCheck <- e
            this.SspStage2 c
        // ----------------------------------------------------- authentication
        | LmpAuRand ra ->
            if not (isNull c.LinkKey) && not c.AuthPending then this.AnswerAuRand(c, ra)
            else
                c.AuRand <- ra
                this.Event(Ev.LinkKeyRequest, c.Peer)
        | LmpSres (sresS, rb) when not (isNull c.AuRand) ->
            let (sresM, expect, _) = Bt.h5 (Bt.h4 (Bt.rev c.LinkKey) (Bt.rev (this.Master c)) (Bt.rev (this.Slave c))) c.AuRand rb
            c.AuRand <- null
            if expect = sresS then
                this.Send(c, LmpSresFinal sresM)
                this.AuthDone(c, 0uy)
            else
                this.Send(c, LmpAuFailed Status.AuthFailure)
                this.AuthDone(c, Status.AuthFailure)
        | LmpSresFinal sresM ->
            if not (isNull c.LinkKey) && not (isNull c.AuRand) && not (isNull c.LocalRand) then
                let (expect, _, _) = Bt.h5 (Bt.h4 (Bt.rev c.LinkKey) (Bt.rev (this.Master c)) (Bt.rev (this.Slave c))) c.AuRand c.LocalRand
                c.Authenticated <- (expect = sresM)
            c.AuRand <- null
        | LmpAuFailed reason ->
            c.AuRand <- null
            this.AuthDone(c, reason)
        | LmpEncStart enable ->
            let mode = if enable then this.EncMode c else 0uy
            this.Send(c, LmpEncDone(enable, mode))
            this.EncChanged(c, 0uy, mode)
        | LmpEncDone (_, mode) -> this.EncChanged(c, 0uy, mode)
        // ------------------------------------------------------------- LE
        | p -> this.OnLlPdu(c, p)

    // ============================================================ ACL in
    member this.AclFromHost(pkt: byte[]) =
        if pkt.Length >= 4 then
            let hf = Le.u16 pkt 0
            let h = hf &&& 0xFFF
            let pb = (hf >>> 12) &&& 3
            let len = Le.u16 pkt 2
            match conns.TryGetValue h with
            | true, c when c.Up ->
                let payload = Le.sub pkt 4 len
                c.Link.Send(this.Radio, Data(pb <> Pb.Continuing, payload))
                this.After(c.Link.LatencyNs, fun () ->
                    if c.Up && conns.ContainsKey c.Handle then
                        this.OnEvent(Pkt.event Ev.NumCompletedPackets (Array.concat [ [| 1uy |]; Le.b16 c.Handle; Le.b16 1 ])))
            | _ -> trace ($"ACL for unknown handle {h:x3}")

    // ================================================================ LE
    member private this.OwnAddr(t: int) = if t = 1 || t = 3 then randomAddr else publicAddr
    member private this.LegacyProps(t: int) =
        match t with
        | 0 -> 0x13 | 1 -> 0x1D | 2 -> 0x12 | 3 -> 0x10 | 4 -> 0x15 | _ -> 0x13
    member private this.Set(h: int) =
        match advSets.TryGetValue h with
        | true, s -> s
        | _ ->
            let s = AdvSet(h)
            advSets.[h] <- s
            s
    /// Legacy and extended advertising commands may not be mixed (Vol 4 Part E 3.1.1).
    member private this.AdvKind(ext: bool) =
        if ext then (if legacyAdvUsed then false else (extAdvUsed <- true; true))
        else (if extAdvUsed then false else (legacyAdvUsed <- true; true))

    member this.StopScan() =
        scanActive <- false
        if not (isNull scanTimer) && creating.IsNone then
            scanTimer.Dispose()
            scanTimer <- null
        seenAdv.Clear()

    member private this.EnsureScanTimer() =
        if isNull scanTimer then
            let rec tick () =
                scanTimer <- null
                if scanActive || creating.IsSome then
                    this.ScanTick()
                    if (scanActive || creating.IsSome) && isNull scanTimer then
                        scanTimer <- clock.Schedule(clock.NowNs() + 50_000_000L, tick)
            scanTimer <- clock.Schedule(clock.NowNs() + 10_000_000L, tick)

    member private this.ResumeAdvAfterConn() = ()

    member private this.LeConnCompleteEvent(c: Conn, advHandle: int) =
        let common = Array.concat [ [| 0uy |]; Le.b16 c.Handle; [| byte c.Role; byte c.PeerType |]; c.Peer ]
        let tail = Array.concat [ Le.b16 c.Interval; Le.b16 c.Latency; Le.b16 c.Timeout; [| 0uy |] ]
        if this.LeMaskHas LeEv.EnhConnCompleteV2 then
            this.LeEvent(LeEv.EnhConnCompleteV2, Array.concat [ common; Array.zeroCreate 12; tail; [| byte advHandle |]; Le.b16 0xFFFF ])
        elif this.LeMaskHas LeEv.EnhConnComplete then
            this.LeEvent(LeEv.EnhConnComplete, Array.concat [ common; Array.zeroCreate 12; tail ])
        else this.LeEvent(LeEv.ConnComplete, Array.append common tail)
        if this.LeMaskHas LeEv.ChSelAlgo then
            this.LeEvent(LeEv.ChSelAlgo, Array.append (Le.b16 c.Handle) [| 1uy |])

    member private this.LeConnFailed(st: byte, peer: byte[], peerType: int) =
        let common = Array.concat [ [| st |]; Le.b16 0; [| 0uy; byte peerType |]; peer ]
        let tail = Array.zeroCreate<byte> 7
        if this.LeMaskHas LeEv.EnhConnCompleteV2 then
            this.LeEvent(LeEv.EnhConnCompleteV2, Array.concat [ common; Array.zeroCreate 12; tail; [| 0xFFuy |]; Le.b16 0xFFFF ])
        elif this.LeMaskHas LeEv.EnhConnComplete then
            this.LeEvent(LeEv.EnhConnComplete, Array.concat [ common; Array.zeroCreate 12; tail ])
        else this.LeEvent(LeEv.ConnComplete, Array.append common tail)

    /// After an LE connection: the central starts the LL procedures real
    /// controllers run autonomously (version, data length).
    member private this.LeConnected(c: Conn) =
        if c.Role = 0 then
            this.Send(c, LlVersionInd(ident.LmpVer, ident.Manufacturer, ident.LmpSubver))
            c.VersionSent <- true
            if defTxOctets > 27 then
                this.Send(c, LlLengthReq(ident.MaxRxOctets, ident.MaxRxTime, defTxOctets, defTxTime))

    member private this.ScanTick() =
        let now = clock.NowNs()
        for (r, a) in medium.Advertisers(this.Radio) do
            match creating with
            | Some pc when a.Connectable && (if pc.Filter = 1 then acceptList.Contains(addrKey a.Addr a.AddrType)
                                             else Addr.eq pc.Peer a.Addr && (pc.PeerType &&& 1) = a.AddrType) ->
                creating <- None
                if not (isNull createTimer) then createTimer.Dispose(); createTimer <- null
                let own = this.OwnAddr pc.OwnType
                let link = medium.LeConnect(this.Radio, own, (if pc.OwnType &&& 1 = 1 then 1 else 0), r, a, pc.Interval, pc.Latency, pc.Timeout)
                let c = Conn(this.NewHandle(), Le, Array.copy a.Addr, a.AddrType, link, 0)
                c.Interval <- pc.Interval; c.Latency <- pc.Latency; c.Timeout <- pc.Timeout
                conns.[c.Handle] <- c
                this.After(link.LatencyNs, fun () ->
                    if c.Up then
                        this.LeConnCompleteEvent(c, 0xFF)
                        this.LeConnected c)
            | _ -> ()
            if scanActive && (scanExt || a.Legacy) then
                let k = $"{r.Name}/{a.Handle}"
                let due = match lastAdvReport.TryGetValue k with | true, t -> t + a.IntervalNs | _ -> 0L
                let dupKey = addrKey a.Addr a.AddrType + "/" + Hex.str a.Data
                if now >= due && not (scanFilterDup <> 0 && seenAdv.Contains dupKey) then
                    lastAdvReport.[k] <- now
                    seenAdv.Add dupKey |> ignore
                    let rssi = medium.Rssi(this.Radio, r)
                    this.AdvReport(a, false, rssi)
                    if scanType = 1 && a.Scannable then
                        r.ScanRequested(a, this.OwnAddr 0, 0)
                        this.AdvReport(a, true, rssi)

    member private this.AdvReport(a: AdvInfo, scanRsp: bool, rssi: int) =
        let data = if scanRsp then a.ScanRsp else a.Data
        if not scanExt then
            let et =
                if scanRsp then 4
                elif a.Directed then 1
                elif a.Connectable then 0
                elif a.Scannable then 2
                else 3
            this.LeEvent(LeEv.AdvReport, Array.concat [ [| 1uy; byte et; byte a.AddrType |]; a.Addr; [| byte data.Length |]; data; [| byte (sbyte rssi) |] ])
        else
            let props =
                (if a.Connectable then 1 else 0) ||| (if a.Scannable then 2 else 0) ||| (if a.Directed then 4 else 0)
                ||| (if scanRsp then 8 else 0) ||| (if a.Legacy then 0x10 else 0)
            let chunks = if data.Length = 0 then [ [||] ] else [ for i in 0 .. 229 .. data.Length - 1 -> Le.sub data i 229 ]
            chunks |> List.iteri (fun i ch ->
                let more = if i < chunks.Length - 1 then 0x20 else 0
                this.LeEvent(LeEv.ExtAdvReport,
                             Array.concat [ [| 1uy |]; Le.b16 (props ||| more); [| byte a.AddrType |]; a.Addr
                                            [| byte a.PrimaryPhy; (if a.Legacy then 0uy else byte a.SecondaryPhy)
                                               (if a.Legacy then 0xFFuy else byte a.Sid); byte (sbyte a.TxPower); byte (sbyte rssi) |]
                                            Le.b16 0; [| 0uy |]; Array.zeroCreate 6; [| byte ch.Length |]; ch ]))

    member this.OnIncomingLeConn(link: AirLink, from: IBtRadio, initAddr: byte[], initType: int, set: AdvInfo,
                                 interval: int, latency: int, timeout: int) =
        match advSets.TryGetValue set.Handle with
        | true, s when s.Enabled && s.Props &&& 1 <> 0 ->
            s.Enabled <- false
            if not (isNull s.Expiry) then s.Expiry.Dispose(); s.Expiry <- null
            let c = Conn(this.NewHandle(), Le, Array.copy initAddr, initType, link, 1)
            c.Interval <- interval; c.Latency <- latency; c.Timeout <- timeout
            conns.[c.Handle] <- c
            this.After(link.LatencyNs, fun () ->
                if c.Up then
                    this.LeConnCompleteEvent(c, (if s.Props &&& 0x10 <> 0 && not extAdvUsed then 0xFF else s.Handle))
                    if extAdvUsed then
                        this.LeEvent(LeEv.AdvSetTerminated, Array.concat [ [| 0uy; byte s.Handle |]; Le.b16 c.Handle; [| byte s.Events |] ])
                    this.LeConnected c)
        | _ -> link.Send(this.Radio, Detach Status.FailedToEstablish)

    member private this.OnLlPdu(c: Conn, pdu: LinkPdu) =
        match pdu with
        | LlVersionInd _ ->
            if not c.VersionSent then
                c.VersionSent <- true
                this.Send(c, LlVersionInd(ident.LmpVer, ident.Manufacturer, ident.LmpSubver))
        | LlFeatureReq f ->
            c.LeRemoteFeatures <- f
            this.Send(c, LlFeatureRsp ident.LeFeatures)
        | LlFeatureRsp f ->
            c.LeRemoteFeatures <- f
            if c.LeFeatWaiting then
                c.LeFeatWaiting <- false
                this.LeEvent(LeEv.RemoteFeatures, Array.concat [ [| 0uy |]; Le.b16 c.Handle; f ])
        | LlEncReq (rand, ediv, ltk) ->
            c.PeerLtk <- ltk
            c.LtkWaiting <- true
            this.LeEvent(LeEv.LtkRequest, Array.concat [ Le.b16 c.Handle; rand; Le.b16 ediv ])
        | LlStartEnc -> this.LeEncDone(c)
        | LlEncFailed reason ->
            this.EncChanged(c, reason, c.Encrypted)
        | LlConnUpdate (i, l, t) ->
            c.Interval <- i; c.Latency <- l; c.Timeout <- t
            c.Link.LatencyNs <- max 1_250_000L (int64 i * 1_250_000L)
            this.LeEvent(LeEv.ConnUpdateComplete, Array.concat [ [| 0uy |]; Le.b16 c.Handle; Le.b16 i; Le.b16 l; Le.b16 t ])
        | LlConnParamReq (mn, mx, l, t) ->
            if this.LeMaskHas LeEv.RemoteConnParamReq then
                c.ParamReqPending <- true
                this.LeEvent(LeEv.RemoteConnParamReq, Array.concat [ Le.b16 c.Handle; Le.b16 mn; Le.b16 mx; Le.b16 l; Le.b16 t ])
            else this.ApplyConnUpdate(c, mx, l, t)
        | LlConnParamRej reason ->
            this.LeEvent(LeEv.ConnUpdateComplete, Array.concat [ [| reason |]; Le.b16 c.Handle; Le.b16 c.Interval; Le.b16 c.Latency; Le.b16 c.Timeout ])
        | LlPhyReq (tx, rx) ->
            let pick (m: int) = if m &&& 2 <> 0 then 2 else 1
            let t = pick (tx &&& rx) in let r = t
            this.Send(c, LlPhyUpdate(t, r))
            c.TxPhy <- t; c.RxPhy <- r
            this.LeEvent(LeEv.PhyUpdateComplete, Array.concat [ [| 0uy |]; Le.b16 c.Handle; [| byte t; byte r |] ])
        | LlPhyUpdate (t, r) ->
            c.TxPhy <- t; c.RxPhy <- r
            this.LeEvent(LeEv.PhyUpdateComplete, Array.concat [ [| 0uy |]; Le.b16 c.Handle; [| byte t; byte r |] ])
        | LlLengthReq (rxO, rxT, txO, txT) ->
            this.Send(c, LlLengthRsp(ident.MaxRxOctets, ident.MaxRxTime, defTxOctets, defTxTime))
            this.LenChanged(c, min defTxOctets rxO, min defTxTime rxT, min ident.MaxRxOctets txO, min ident.MaxRxTime txT)
        | LlLengthRsp (rxO, rxT, txO, txT) ->
            this.LenChanged(c, min defTxOctets rxO, min defTxTime rxT, min ident.MaxRxOctets txO, min ident.MaxRxTime txT)
        | other -> trace ("unexpected link PDU " + other.GetType().Name)

    member private this.LenChanged(c: Conn, txO: int, txT: int, rxO: int, rxT: int) =
        if txO <> c.TxOctets || rxO <> c.RxOctets then
            c.TxOctets <- txO; c.RxOctets <- rxO
            this.LeEvent(LeEv.DataLenChange, Array.concat [ Le.b16 c.Handle; Le.b16 txO; Le.b16 txT; Le.b16 rxO; Le.b16 rxT ])

    member private this.LeEncDone(c: Conn) =
        if c.Encrypted <> 0uy then this.Event(Ev.KeyRefreshComplete, Array.concat [ [| 0uy |]; Le.b16 c.Handle ])
        else this.EncChanged(c, 0uy, 1uy)

    member private this.ApplyConnUpdate(c: Conn, i: int, l: int, t: int) =
        this.Send(c, LlConnUpdate(i, l, t))
        let cc = c
        this.After(c.Link.LatencyNs, fun () ->
            cc.Interval <- i; cc.Latency <- l; cc.Timeout <- t
            cc.Link.LatencyNs <- max 1_250_000L (int64 i * 1_250_000L)
            this.LeEvent(LeEv.ConnUpdateComplete, Array.concat [ [| 0uy |]; Le.b16 cc.Handle; Le.b16 i; Le.b16 l; Le.b16 t ]))

    member private this.LeCreate(pc: PendingCreate, op: int) =
        if creating.IsSome then this.Status(op, Status.CommandDisallowed)
        elif pc.Filter = 0 && (this.ConnByAddr(pc.Peer, Le)).IsSome then this.Status(op, Status.ConnAlreadyExists)
        else
            this.Status(op, 0uy)
            creating <- Some pc
            this.EnsureScanTimer()

    member private this.LeDispatch(op: int, p: byte[]) =
        let le16 o = Le.u16 p o
        match op with
        | o when o = Op.LeSetEventMask -> leMask <- BitConverter.ToUInt64(p, 0); this.Ok(op)
        | o when o = Op.LeReadBufferSize -> this.Ok(op, Array.append (Le.b16 ident.LeAclMtu) [| byte ident.LeAclPkts |])
        | o when o = Op.LeReadLocalFeatures -> this.Ok(op, ident.LeFeatures)
        | o when o = Op.LeReadSupportedStates -> this.Ok(op, ident.LeStates)
        | o when o = Op.LeSetRandomAddr -> randomAddr <- Array.sub p 0 6; this.Ok(op)
        | o when o = Op.LeSetAdvParam ->
            if not (this.AdvKind false) then this.Complete(op, [| Status.CommandDisallowed |])
            else
                let s = this.Set 0
                s.IntervalMin <- le16 0
                s.Props <- this.LegacyProps(int p.[4])
                s.OwnAddrType <- int p.[5]
                this.Ok(op)
        | o when o = Op.LeReadAdvTxPower -> this.Ok(op, [| byte (sbyte ident.AdvTxPower) |])
        | o when o = Op.LeSetAdvData || o = Op.LeSetScanRspData ->
            if not (this.AdvKind false) then this.Complete(op, [| Status.CommandDisallowed |])
            else
                let d = Le.sub p 1 (int p.[0])
                let s = this.Set 0
                if o = Op.LeSetAdvData then s.Data <- d else s.ScanRsp <- d
                this.Ok(op)
        | o when o = Op.LeSetAdvEnable ->
            if not (this.AdvKind false) then this.Complete(op, [| Status.CommandDisallowed |])
            else
                (this.Set 0).Enabled <- p.[0] <> 0uy
                (this.Set 0).TxPower <- ident.AdvTxPower
                this.Ok(op)
        | o when o = Op.LeSetScanParam ->
            scanType <- int p.[0]
            this.Ok(op)
        | o when o = Op.LeSetScanEnable || o = Op.LeSetExtScanEnable ->
            let ext = o = Op.LeSetExtScanEnable
            if p.[0] <> 0uy then
                if not scanActive then seenAdv.Clear(); lastAdvReport.Clear()
                scanActive <- true
                scanExt <- ext
                scanFilterDup <- int p.[1]
                this.EnsureScanTimer()
            else this.StopScan()
            this.Ok(op)
        | o when o = Op.LeSetExtScanParams ->
            scanPhys <- int p.[2]
            scanType <- int p.[3]
            this.Ok(op)
        | o when o = Op.LeCreateConn ->
            this.LeCreate({ Peer = Array.sub p 6 6; PeerType = int p.[5]; Filter = int p.[4]; OwnType = int p.[12]
                            Interval = le16 15; Latency = le16 17; Timeout = le16 19; Ext = false }, op)
        | o when o = Op.LeExtCreateConn ->
            this.LeCreate({ Peer = Array.sub p 3 6; PeerType = int p.[2]; Filter = int p.[0]; OwnType = int p.[1]
                            Interval = le16 16; Latency = le16 18; Timeout = le16 20; Ext = true }, op)
        | o when o = Op.LeCreateConnCancel ->
            match creating with
            | Some pc ->
                creating <- None
                this.Ok(op)
                this.LeConnFailed(Status.UnknownConnection, pc.Peer, pc.PeerType)
                if not scanActive then this.StopScan()
            | None -> this.Complete(op, [| Status.CommandDisallowed |])
        | o when o = Op.LeReadAcceptListSize -> this.Ok(op, [| byte ident.AcceptListSize |])
        | o when o = Op.LeClearAcceptList -> acceptList.Clear(); this.Ok(op)
        | o when o = Op.LeAddToAcceptList ->
            if acceptList.Count >= ident.AcceptListSize then this.Complete(op, [| Status.MemoryExceeded |])
            else acceptList.Add(addrKey (Array.sub p 1 6) (int p.[0])) |> ignore; this.Ok(op)
        | o when o = Op.LeDelFromAcceptList -> acceptList.Remove(addrKey (Array.sub p 1 6) (int p.[0])) |> ignore; this.Ok(op)
        | o when o = Op.LeReadResolvListSize -> this.Ok(op, [| byte ident.ResolvListSize |])
        | o when o = Op.LeClearResolvList -> resolvList.Clear(); this.Ok(op)
        | o when o = Op.LeAddToResolvList ->
            if resolvList.Count >= ident.ResolvListSize then this.Complete(op, [| Status.MemoryExceeded |])
            else
                resolvList.[addrKey (Array.sub p 1 6) (int p.[0])] <- (Array.sub p 7 16, Array.sub p 23 16)
                this.Ok(op)
        | o when o = Op.LeDelFromResolvList -> resolvList.Remove(addrKey (Array.sub p 1 6) (int p.[0])) |> ignore; this.Ok(op)
        | o when o = Op.LeSetAddrResolvEnable -> addrResolution <- p.[0]; this.Ok(op)
        | o when o = Op.LeSetRpaTimeout -> this.Ok(op)
        | o when o = Op.LeSetPrivacyMode -> this.Ok(op)
        | o when o = Op.LeSetHostChannels -> this.Ok(op)
        | o when o = Op.LeReadChannelMap -> this.ConnOk(op, p, fun _ -> [| 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 0x1Fuy |])
        | o when o = Op.LeReadMaxDataLen ->
            this.Ok(op, Array.concat [ Le.b16 ident.MaxTxOctets; Le.b16 ident.MaxTxTime; Le.b16 ident.MaxRxOctets; Le.b16 ident.MaxRxTime ])
        | o when o = Op.LeReadDefDataLen -> this.Ok(op, Array.append (Le.b16 defTxOctets) (Le.b16 defTxTime))
        | o when o = Op.LeWriteDefDataLen -> defTxOctets <- le16 0; defTxTime <- le16 2; this.Ok(op)
        | o when o = Op.LeSetDataLen ->
            this.ConnOk(op, p, fun c ->
                let txO = le16 2
                this.After(0L, fun () -> this.Send(c, LlLengthReq(ident.MaxRxOctets, ident.MaxRxTime, txO, le16 4)))
                [||])
        | o when o = Op.LeReadPhy -> this.ConnOk(op, p, fun c -> [| byte c.TxPhy; byte c.RxPhy |])
        | o when o = Op.LeSetDefaultPhy -> defPhy <- (int p.[0], int p.[1], int p.[2]); this.Ok(op)
        | o when o = Op.LeSetPhy ->
            this.ConnStatus(op, p, fun c ->
                let all = int p.[2]
                let tx = if all &&& 1 <> 0 then 3 else int p.[3]
                let rx = if all &&& 2 <> 0 then 3 else int p.[4]
                this.Send(c, LlPhyReq(tx, rx)))
        | o when o = Op.LeReadRemoteFeatures ->
            this.ConnStatus(op, p, fun c ->
                c.LeFeatWaiting <- true
                this.Send(c, LlFeatureReq ident.LeFeatures))
        | o when o = Op.LeConnUpdate ->
            this.ConnStatus(op, p, fun c ->
                if c.Role = 0 then this.ApplyConnUpdate(c, le16 4, le16 6, le16 8)
                else this.Send(c, LlConnParamReq(le16 2, le16 4, le16 6, le16 8)))
        | o when o = Op.LeConnParamReqReply ->
            this.ConnOk(op, p, fun c ->
                c.ParamReqPending <- false
                this.ApplyConnUpdate(c, le16 4, le16 6, le16 8)
                [||])
        | o when o = Op.LeConnParamReqNegReply ->
            this.ConnOk(op, p, fun c ->
                c.ParamReqPending <- false
                this.Send(c, LlConnParamRej p.[2])
                [||])
        | o when o = Op.LeEncrypt ->
            this.Ok(op, Bt.rev (Bt.e (Bt.rev (Array.sub p 0 16)) (Bt.rev (Array.sub p 16 16))))
        | o when o = Op.LeRand -> this.Ok(op, rng.Bytes 8)
        | o when o = Op.LeStartEnc ->
            this.ConnStatus(op, p, fun c ->
                if c.Role <> 0 then ()
                else this.Send(c, LlEncReq(Array.sub p 2 8, le16 10, Array.sub p 12 16)))
        | o when o = Op.LeLtkReply ->
            this.ConnOk(op, p, fun c ->
                let ltk = Array.sub p 2 16
                c.LtkWaiting <- false
                if not (isNull c.PeerLtk) && ltk = c.PeerLtk then
                    this.Send(c, LlStartEnc)
                    this.After(c.Link.LatencyNs, fun () -> this.LeEncDone c)
                else
                    // different session keys: the first encrypted PDU fails its MIC
                    let cc = c
                    this.After(c.Link.LatencyNs, fun () ->
                        cc.Link.Send(this.Radio, Detach Status.MicFailure)
                        this.Dropped(cc, Status.MicFailure))
                [||])
        | o when o = Op.LeLtkNegReply ->
            this.ConnOk(op, p, fun c ->
                c.LtkWaiting <- false
                this.Send(c, LlEncFailed Status.KeyMissing)
                [||])
        | o when o = Op.LeSetAdvSetRandAddr ->
            (this.Set(int p.[0])).RandomAddr <- Array.sub p 1 6
            this.Ok(op)
        | o when o = Op.LeSetExtAdvParams ->
            if not (this.AdvKind true) then this.Complete(op, [| Status.CommandDisallowed |])
            elif int p.[0] >= ident.NumAdvSets && not (advSets.ContainsKey(int p.[0])) && advSets.Count >= ident.NumAdvSets then
                this.Complete(op, [| Status.LimitReached |])
            else
                let s = this.Set(int p.[0])
                s.Props <- le16 1
                s.IntervalMin <- Le.u24 p 3
                s.OwnAddrType <- int p.[10]
                let tx = int (sbyte p.[19])
                s.TxPower <- (if tx = 127 then ident.AdvTxPower else min tx ident.MaxTxPower)
                s.PrimaryPhy <- int p.[20]
                s.SecondaryPhy <- int p.[22]
                s.Sid <- int p.[23]
                this.Ok(op, [| byte (sbyte s.TxPower) |])
        | o when o = Op.LeSetExtAdvData || o = Op.LeSetExtScanRspData ->
            if not (this.AdvKind true) then this.Complete(op, [| Status.CommandDisallowed |])
            elif not (advSets.ContainsKey(int p.[0])) then this.Complete(op, [| Status.UnknownAdvId |])
            else
                let s = this.Set(int p.[0])
                let d = Le.sub p 4 (int p.[3])
                let cur = if o = Op.LeSetExtAdvData then s.Data else s.ScanRsp
                let nv =
                    match int p.[1] with
                    | 0 | 2 -> Array.append cur d       // intermediate / last fragment
                    | 4 -> cur                          // unchanged data (new DID)
                    | _ -> d                            // first fragment / complete
                if o = Op.LeSetExtAdvData then s.Data <- nv else s.ScanRsp <- nv
                this.Ok(op)
        | o when o = Op.LeSetExtAdvEnable ->
            if not (this.AdvKind true) then this.Complete(op, [| Status.CommandDisallowed |])
            else
                let en = p.[0] <> 0uy
                let n = int p.[1]
                if n = 0 && not en then
                    for s in advSets.Values do s.Enabled <- false
                    this.Ok(op)
                elif [ 0 .. n - 1 ] |> List.exists (fun i -> not (advSets.ContainsKey(int p.[2 + 4 * i]))) then
                    this.Complete(op, [| Status.UnknownAdvId |])
                else
                    for i in 0 .. n - 1 do
                        let s = advSets.[int p.[2 + 4 * i]]
                        let dur = Le.u16 p (3 + 4 * i)
                        s.Enabled <- en
                        if not (isNull s.Expiry) then s.Expiry.Dispose(); s.Expiry <- null
                        if en && dur > 0 then
                            let ss = s
                            s.Expiry <- clock.Schedule(clock.NowNs() + int64 dur * 10_000_000L, fun () ->
                                if ss.Enabled then
                                    ss.Enabled <- false
                                    this.LeEvent(LeEv.AdvSetTerminated, Array.concat [ [| Status.AdvTimeout; byte ss.Handle |]; Le.b16 0; [| 0uy |] ]))
                    this.Ok(op)
        | o when o = Op.LeReadMaxAdvDataLen -> this.Ok(op, Le.b16 ident.MaxAdvDataLen)
        | o when o = Op.LeReadNumSupportedAdvSets -> this.Ok(op, [| byte ident.NumAdvSets |])
        | o when o = Op.LeRemoveAdvSet ->
            if advSets.Remove(int p.[0]) then this.Ok(op) else this.Complete(op, [| Status.UnknownAdvId |])
        | o when o = Op.LeClearAdvSets -> advSets.Clear(); this.Ok(op)
        | o when o = Op.LeReadTransmitPower -> this.Ok(op, [| byte (sbyte ident.MinTxPower); byte (sbyte ident.MaxTxPower) |])
        | _ ->
            trace ($"unhandled LE command {op:x4}")
            this.Status(op, Status.UnknownCommand)
