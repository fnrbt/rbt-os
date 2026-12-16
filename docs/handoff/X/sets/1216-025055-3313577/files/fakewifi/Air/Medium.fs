/// The shared radio environment ("Air") for the emulated Wi-Fi devices.
/// Device-independent: a device model (iwlwifi AX211, mt7921e MT7922, ...)
/// attaches a radio, tunes it to a channel, transmits 802.11 MPDUs (no FCS)
/// and receives every MPDU sent on the channel it listens to, with PHY
/// metadata.  Address filtering, ACK generation for frames the device
/// receives, decryption etc. stay the device's business, as on real HW; the
/// medium only asks the destination whether it would ACK a unicast frame.
/// The access points (Ap.fs) are radios on the same medium.
/// Time is the device clock (guest virtual time), so runs are deterministic.
namespace FakeWifi.Air

open System
open System.Collections.Generic

type Band =
    | B2G4 = 0
    | B5G = 1
    | B6G = 2

[<Struct>]
type Channel =
    { Band: Band
      /// primary 20 MHz channel number (IEEE numbering within the band)
      Number: int
      /// operating width: 20 / 40 / 80 / 160
      Width: int
      /// center frequency of the whole operating channel (MHz)
      CenterMHz: int }
    member c.FreqMHz =
        match c.Band with
        | Band.B2G4 -> if c.Number = 14 then 2484 else 2407 + 5 * c.Number
        | Band.B5G -> 5000 + 5 * c.Number
        | _ -> 5950 + 5 * c.Number
    override c.ToString() = $"{c.Band}/{c.Number}@{c.FreqMHz}MHz/{c.Width}"

module Channel =
    let make (band: Band) (num: int) =
        let f = match band with
                | Band.B2G4 -> (if num = 14 then 2484 else 2407 + 5 * num)
                | Band.B5G -> 5000 + 5 * num
                | _ -> 5950 + 5 * num
        { Band = band; Number = num; Width = 20; CenterMHz = f }
    let withWidth (w: int) (center: int) (c: Channel) = { c with Width = w; CenterMHz = center }
    /// Same primary channel (frames are decodable by a 20 MHz receiver there).
    let samePrimary (a: Channel) (b: Channel) = a.Band = b.Band && a.Number = b.Number
    let ofFreq (mhz: int) =
        if mhz = 2484 then make Band.B2G4 14
        elif mhz >= 2412 && mhz < 2484 then make Band.B2G4 ((mhz - 2407) / 5)
        elif mhz >= 5955 then make Band.B6G ((mhz - 5950) / 5)
        else make Band.B5G ((mhz - 5000) / 5)

/// PHY rate of a PPDU.
[<Struct>]
type PhyRate =
    | Legacy of kbps: int                    // CCK 1000..11000, OFDM 6000..54000
    | Ht of htMcs: int * bw: int * sgi: bool
    | Vht of vhtMcs: int * vhtNss: int * vbw: int * vsgi: bool
    | He of heMcs: int * heNss: int * hbw: int * gi: int

module PhyRate =
    let private legacyTbl = [| 1000; 2000; 5500; 11000; 6000; 9000; 12000; 18000; 24000; 36000; 48000; 54000 |]
    /// Approximate data rate in kbit/s (for airtime only).
    let kbps (r: PhyRate) =
        let heBase = [| 8603; 17206; 25809; 34412; 51618; 68824; 77427; 86029; 103235; 114706; 129059; 143382 |]
        let htBase = [| 6500; 13000; 19500; 26000; 39000; 52000; 58500; 65000 |]
        let bwMul bw = match bw with 40 -> 2.1 | 80 -> 4.5 | 160 -> 9.0 | _ -> 1.0
        match r with
        | Legacy k -> k
        | Ht (m, bw, _) -> int (float htBase.[m % 8] * float (m / 8 + 1) * bwMul bw)
        | Vht (m, n, bw, _) -> int (float htBase.[min m 7] * float n * bwMul bw * (if m > 7 then 1.3 else 1.0))
        | He (m, n, bw, _) -> int (float heBase.[min m 11] * float n * bwMul bw)
    /// PPDU duration in ns for `bytes` of MPDU at rate r (preamble included).
    let airtimeNs (r: PhyRate) (bytes: int) =
        let pre = match r with Legacy k when k <= 11000 -> 192_000L | Legacy _ -> 20_000L | _ -> 40_000L
        pre + int64 bytes * 8L * 1_000_000L / int64 (max 1000 (kbps r))
    let isLegacy r = match r with Legacy _ -> true | _ -> false

/// PHY metadata of a received PPDU, as the receiving radio measures it.
type RxInfo =
    { Channel: Channel
      Rate: PhyRate
      RssiDbm: int
      /// per receive chain (2 chains): combined RSSI +/- a small fixed chain imbalance
      ChainRssiDbm: int[]
      NoiseDbm: int
      /// guest-clock time (ns) of the start of the PPDU at the receiver
      StartNs: int64
      /// PPDU length on air (ns)
      AirtimeNs: int64 }

type TxRequest =
    { Rate: PhyRate
      /// transmit power (dBm) - path loss is the medium's
      PowerDbm: int
      /// max transmissions of a unicast MPDU (1 = no retry)
      MaxAttempts: int
      /// don't wait for an ACK (multicast, or ack policy "no ack")
      NoAck: bool }

type TxResult =
    { Acked: bool
      Attempts: int
      /// when the exchange ends (last PPDU + ACK), guest-clock ns
      DoneNs: int64
      /// RSSI of the ACK at the transmitter
      AckRssiDbm: int }

/// A radio attached to the air (device model STA, or an AP of the environment).
type IRadio =
    /// Short name for logs.
    abstract Name : string
    /// One MPDU (802.11 header + body, no FCS) on a channel this radio is tuned to.
    abstract Receive : frame: byte[] * info: RxInfo -> unit
    /// Would the radio ACK (or BlockAck) a frame with this RA right now
    /// (its own address(es), current listen state)?
    abstract WouldAck : ra: ReadOnlySpan<byte> -> bool

type IMediumLog =
    abstract Log : level: int * msg: string -> unit

[<AllowNullLiteral>]
type RadioPort(medium: Medium, radio: IRadio, id: int) =
    member val Channel : Channel option = None with get, set
    /// Receiver sensitivity: frames below this RSSI are not received.
    member val SensitivityDbm = -92 with get, set
    member _.Radio = radio
    member _.Id = id
    /// Tune (Some ch) or switch the receiver off (None).
    member this.Tune(ch: Channel option) = this.Channel <- ch
    /// Transmit one MPDU now on the tuned channel; returns the ACK outcome.
    member this.Transmit(frame: byte[], tx: TxRequest) : TxResult = medium.Transmit(this, frame, tx)
    member this.Detach() = medium.Detach this

/// Path loss between two radios (dB, positive); default per-port fixed loss.
and Medium(clock: IDeviceClock, log: IMediumLog) =
    let ports = List<RadioPort>()
    let mutable nextId = 0
    let lossTbl = Dictionary<struct (int * int), int>()
    let mutable txCount = 0L
    let busyUntil = Dictionary<struct (Band * int), int64>()
    member val DefaultLossDb = 60 with get, set
    member _.Clock = clock
    member _.Log = log
    member _.TxCount = txCount
    member this.Attach(r: IRadio) =
        nextId <- nextId + 1
        let p = RadioPort(this, r, nextId)
        ports.Add p
        p
    member _.Detach(p: RadioPort) = ports.Remove p |> ignore
    member _.Ports = ports :> seq<RadioPort>
    /// Symmetric path loss between two ports (dB).
    member _.SetLoss(a: RadioPort, b: RadioPort, db: int) =
        lossTbl.[struct (min a.Id b.Id, max a.Id b.Id)] <- db
    member this.Loss(a: RadioPort, b: RadioPort) =
        match lossTbl.TryGetValue(struct (min a.Id b.Id, max a.Id b.Id)) with
        | true, d -> d
        | _ -> this.DefaultLossDb

    member this.Transmit(src: RadioPort, frame: byte[], tx: TxRequest) : TxResult =
        txCount <- txCount + 1L
        let air = PhyRate.airtimeNs tx.Rate frame.Length
        match src.Channel with
        | None -> let now = clock.NowNs() in { Acked = false; Attempts = 1; DoneNs = now + air; AckRssiDbm = -127 }
        | Some ch ->
            // the medium is serial per channel: a frame starts when the previous
            // exchange (frame + SIFS/ACK) on that channel has ended, so frames from one
            // transmitter arrive in the order they were sent
            let key = struct (ch.Band, ch.Number)
            let now = match busyUntil.TryGetValue key with
                      | true, b when b > clock.NowNs() -> b
                      | _ -> clock.NowNs()
            let ra = if frame.Length >= 10 then frame.AsSpan(4, 6).ToArray() else Array.zeroCreate 6
            let group = ra.[0] &&& 1uy = 1uy
            // ACK-eligible frame types: not control frames (except BAR/PS-Poll), unicast
            let fc0 = if frame.Length > 0 then frame.[0] else 0uy
            let ftype = (int fc0 >>> 2) &&& 3
            let subtype = (int fc0 >>> 4) &&& 0xF
            let ctrlNeedsAck = ftype = 1 && (subtype = 8 || subtype = 10)   // BAR, PS-Poll
            let wantAck = not tx.NoAck && not group && (ftype <> 1 || ctrlNeedsAck)
            let mutable acker : RadioPort = null
            for p in List.ofSeq ports do
                if not (obj.ReferenceEquals(p, src)) then
                    match p.Channel with
                    | Some pc when Channel.samePrimary pc ch ->
                        let rssi = tx.PowerDbm - this.Loss(src, p)
                        if rssi >= p.SensitivityDbm then
                            let info = { Channel = ch; Rate = tx.Rate; RssiDbm = rssi; ChainRssiDbm = [| rssi - 1; rssi - 3 |]; NoiseDbm = -95; StartNs = now; AirtimeNs = air }
                            let copy = Array.copy frame
                            if wantAck && isNull acker && p.Radio.WouldAck(ReadOnlySpan ra) then acker <- p
                            clock.Schedule(now + air, fun () ->
                                try p.Radio.Receive(copy, info)
                                with ex -> log.Log(2, $"air: {p.Radio.Name} receive failed: {ex}")) |> ignore
                    | _ -> ()
            let res =
                if not wantAck then { Acked = not group && tx.NoAck; Attempts = 1; DoneNs = now + air; AckRssiDbm = -127 }
                elif isNull acker then
                    let n = max 1 tx.MaxAttempts
                    { Acked = false; Attempts = n; DoneNs = now + int64 n * (air + 44_000L); AckRssiDbm = -127 }
                else { Acked = true; Attempts = 1; DoneNs = now + air + 44_000L; AckRssiDbm = 20 - this.Loss(src, acker) }
            busyUntil.[key] <- res.DoneNs
            res
