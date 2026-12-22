/// The shared Bluetooth radio environment ("Air"), analogous to fakewifi's
/// Air medium.  Controllers (the emulated USB dongles and the simulated
/// remote devices) attach a radio.  The medium carries:
///   - BR/EDR inquiry (to radios in inquiry scan) and paging (to radios in
///     page scan), then point-to-point ACL links;
///   - LE advertising (pulled by scanners), LE connection establishment
///     to connectable advertisers, then LE links;
///   - on a link, abstracted LMP / LL control PDUs and L2CAP fragments.
/// The baseband's bits are not modelled; the security procedures are
/// (SSP and LE encryption exchange the real values, so keys only match when
/// both ends computed them the same way).  Time is the device clock.
namespace FakeBt

open System
open System.Collections.Generic

type LinkKind =
    | BrEdr
    | Le

/// Abstracted LMP (BR/EDR) and LL control (LE) PDUs.
type LinkPdu =
    // ---- BR/EDR LMP
    | LmpFeaturesReq of page: int
    | LmpFeaturesRes of page: int * maxPage: int * features: byte[]
    | LmpVersionReq
    | LmpVersionRes of ver: int * comp: int * subver: int
    | LmpNameReq
    | LmpNameRes of name: byte[]
    | LmpClkOffsetReq
    | LmpClkOffsetRes of offset: int
    | LmpPacketType of ptype: int
    | LmpSwitchReq
    | LmpSwitchAccepted
    | LmpIoCapReq of io: int * oob: int * auth: int
    | LmpIoCapRes of io: int * oob: int * auth: int
    | LmpPairingRejected of reason: byte
    | LmpPublicKey of x: byte[] * y: byte[]
    | LmpCommitment of c: byte[]
    | LmpNonce of n: byte[]
    | LmpNumericOk
    | LmpNumericFailed
    | LmpDhkeyCheck of e: byte[]
    | LmpDhkeyCheckFailed
    | LmpAuRand of rand: byte[]
    | LmpSres of sres: byte[] * rand: byte[]
    | LmpSresFinal of sres: byte[]
    | LmpAuFailed of reason: byte
    | LmpEncStart of enable: bool
    | LmpEncDone of enable: bool * mode: byte
    | LmpSniff of interval: int
    | LmpUnsniff
    | LmpSyncReq of airMode: byte
    | LmpSyncRsp of status: byte
    | LmpSyncDetach of reason: byte
    // ---- LE LL control
    | LlFeatureReq of features: byte[]
    | LlFeatureRsp of features: byte[]
    | LlVersionInd of ver: int * comp: int * subver: int
    | LlEncReq of rand: byte[] * ediv: int * ltk: byte[]
    | LlEncRsp
    | LlStartEnc
    | LlEncFailed of reason: byte
    | LlConnUpdate of interval: int * latency: int * timeout: int
    | LlConnParamReq of minI: int * maxI: int * latency: int * timeout: int
    | LlConnParamRej of reason: byte
    | LlPhyReq of tx: int * rx: int
    | LlPhyUpdate of tx: int * rx: int
    | LlLengthReq of rxOct: int * rxTime: int * txOct: int * txTime: int
    | LlLengthRsp of rxOct: int * rxTime: int * txOct: int * txTime: int

type AirMsg =
    | Pdu of LinkPdu
    /// one ACL-U / LE-U fragment; pb = start (true) or continuation
    | Data of start: bool * payload: byte[]
    | Voice of payload: byte[]
    | Detach of reason: byte

/// What an inquiry scanner answers with (FHS + EIR).
type InquiryInfo =
    { Addr: byte[]
      PscanRepMode: int
      ClassOfDevice: int
      ClockOffset: int
      Eir: byte[] }

/// One advertising PDU train currently on air (legacy or extended set).
type AdvInfo =
    { Handle: int
      /// own address and type (0 public, 1 random)
      Addr: byte[]
      AddrType: int
      Connectable: bool
      Scannable: bool
      Directed: bool
      Legacy: bool
      Data: byte[]
      ScanRsp: byte[]
      IntervalNs: int64
      TxPower: int
      PrimaryPhy: int
      SecondaryPhy: int
      Sid: int }

type IAirLog =
    abstract Log : level: int * msg: string -> unit

[<AllowNullLiteral>]
type IBtRadio =
    abstract Name : string
    abstract Addr : byte[]
    /// BR/EDR
    abstract InquiryScanning : bool
    abstract PageScanning : bool
    abstract InquiryInfo : unit -> InquiryInfo
    /// A page from `from` arrived (page scan on).  The radio keeps the link
    /// and answers on it (accept/reject) when its host decides.
    abstract IncomingPage : link: AirLink * from: IBtRadio * cod: int -> unit
    /// LE: advertising trains currently on air
    abstract Advertising : unit -> AdvInfo list
    /// A connect indication for one of this radio's connectable sets.
    abstract IncomingLeConn : link: AirLink * from: IBtRadio * initAddr: byte[] * initType: int * set: AdvInfo * interval: int * latency: int * timeout: int -> unit
    /// A scan request for one of this radio's scannable sets.
    abstract ScanRequested : set: AdvInfo * scanner: byte[] * scannerType: int -> unit
    /// Link traffic.
    abstract Receive : link: AirLink * msg: AirMsg -> unit

/// A point-to-point link; A is the side that paged / initiated.
and [<AllowNullLiteral>] AirLink(medium: AirMedium, id: int, kind: LinkKind, a: IBtRadio, b: IBtRadio, latencyNs: int64) =
    let lastDue = [| 0L; 0L |]
    member val Up = true with get, set
    member _.Id = id
    member _.Kind = kind
    member _.A = a
    member _.B = b
    member val LatencyNs = latencyNs with get, set
    member _.Other(r: IBtRadio) = if obj.ReferenceEquals(r, a) then b else a
    /// Send to the other side; per-direction FIFO, delivered after the link latency.
    member this.Send(from: IBtRadio, msg: AirMsg) =
        if this.Up then
            let dir = if obj.ReferenceEquals(from, a) then 0 else 1
            let target = this.Other from
            let clock : IDeviceClock = medium.Clock
            let log : IAirLog = medium.Log
            let now = clock.NowNs()
            let due = max (now + this.LatencyNs) lastDue.[dir]
            lastDue.[dir] <- due
            (match msg with Detach _ -> this.Up <- false | _ -> ())
            clock.Schedule(due, fun () ->
                try target.Receive(this, msg)
                with ex -> log.Log(2, $"air: {target.Name} receive failed: {ex}")) |> ignore
    override _.ToString() =
        let k = match kind with BrEdr -> "BR/EDR" | Le -> "LE"
        $"link{id}({k} {a.Name}<->{b.Name})"

and AirMedium(clock: IDeviceClock, log: IAirLog) =
    let radios = List<IBtRadio>()
    let mutable nextLink = 0
    let lossTbl = Dictionary<struct (string * string), int>()
    member _.Clock = clock
    member _.Log = log
    member val DefaultLossDb = 55 with get, set
    member val TxPowerDbm = 8 with get, set
    member _.Radios = radios :> seq<IBtRadio>
    member _.Attach(r: IBtRadio) = if not (radios.Contains r) then radios.Add r
    member _.Detach(r: IBtRadio) = radios.Remove r |> ignore
    member _.SetLoss(a: IBtRadio, b: IBtRadio, db: int) =
        lossTbl.[struct (min a.Name b.Name, max a.Name b.Name)] <- db
    member this.Rssi(a: IBtRadio, b: IBtRadio) =
        let l = match lossTbl.TryGetValue(struct (min a.Name b.Name, max a.Name b.Name)) with
                | true, d -> d
                | _ -> this.DefaultLossDb
        this.TxPowerDbm - l
    /// In radio range (RSSI above sensitivity).
    member this.InRange(a: IBtRadio, b: IBtRadio) = this.Rssi(a, b) >= -95
    member _.Find(addr: byte[]) = radios |> Seq.tryFind (fun r -> Addr.eq r.Addr addr)

    /// Inquiry responders (radios in inquiry scan, in range), excluding `from`.
    member this.InquiryScan(from: IBtRadio) =
        radios
        |> Seq.filter (fun r -> not (obj.ReferenceEquals(r, from)) && r.InquiryScanning && this.InRange(from, r))
        |> List.ofSeq

    /// Page: a radio with that BD_ADDR in page scan and in range gets the
    /// page (after `delayNs`); returns the link, or None (the pager times out).
    member this.Page(from: IBtRadio, target: byte[], cod: int, delayNs: int64) : AirLink option =
        match this.Find target with
        | Some r when not (obj.ReferenceEquals(r, from)) && r.PageScanning && this.InRange(from, r) ->
            nextLink <- nextLink + 1
            let l = AirLink(this, nextLink, BrEdr, from, r, 1_250_000L)
            clock.Schedule(clock.NowNs() + delayNs, fun () -> r.IncomingPage(l, from, cod)) |> ignore
            Some l
        | _ -> None

    /// Radios whose name can be read by a temporary page (page scan on).
    member this.Pageable(from: IBtRadio, target: byte[]) =
        match this.Find target with
        | Some r when not (obj.ReferenceEquals(r, from)) && r.PageScanning && this.InRange(from, r) -> Some r
        | _ -> None

    /// Advertising trains on air that `scanner` can hear.
    member this.Advertisers(scanner: IBtRadio) =
        [ for r in radios do
            if not (obj.ReferenceEquals(r, scanner)) && this.InRange(scanner, r) then
                for s in r.Advertising() do yield r, s ]

    /// LE connection establishment: the initiator's CONNECT_IND reached a
    /// connectable advertiser.
    member this.LeConnect(from: IBtRadio, initAddr: byte[], initType: int, adv: IBtRadio, set: AdvInfo,
                          interval: int, latency: int, timeout: int) : AirLink =
        nextLink <- nextLink + 1
        // one connection event per interval (1.25 ms units)
        let l = AirLink(this, nextLink, Le, from, adv, max 1_250_000L (int64 interval * 1_250_000L))
        adv.IncomingLeConn(l, from, initAddr, initType, set, interval, latency, timeout)
        l
