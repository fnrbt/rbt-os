/// The AX211's radio on the shared air: what the LMAC does with frames
/// (receive filtering, RX descriptors to the host, ACK decisions) and the
/// UMAC scan engine.
namespace FakeWifi

open System
open System.Collections.Generic
open FakeWifi.Air

/// A MAC context (MAC_CONFIG_CMD) as the firmware keeps it.
type Vif =
    { Id: int
      mutable Type: int
      mutable Addr: byte[]
      mutable FilterFlags: uint32
      mutable Assoc: bool
      mutable Aid: int
      mutable Bssid: byte[] }

// Legacy dynamic PS: idle data traffic sets PM in a null frame. An uplink
// data frame clears it; for buffered downlink we must first hear our TIM bit
// and send an awake null. The AP, not the firmware, owns the packet queue.
type private MacPower(v: Vif, port: RadioPort, clock: IDeviceClock, log: int -> string -> unit) as this =
    let mutable asleep = false
    let mutable seq = 0
    let mutable deadline = 0L
    let mutable rxNs = 0L
    let mutable txNs = 0L
    let timer = DeviceTimer(clock, fun () -> this.Idle())

    let notify sleep =
        if v.Assoc && not (isNull v.Bssid) && port.Channel.IsSome then
            seq <- (seq + 1) &&& 4095
            let f = Mgmt.header Fc.NULLFUNC v.Bssid v.Addr v.Bssid seq
            f.[1] <- Fc.TO_DS ||| (if sleep then Fc.PWR_MGT else 0uy)
            let rate = if port.Channel.Value.Band = Band.B2G4 then Legacy 1000 else Legacy 6000
            let res = port.Transmit(f, { Rate = rate; PowerDbm = 20; MaxAttempts = 8; NoAck = false })
            if res.Acked then asleep <- sleep

    let active delay =
        deadline <- max deadline (clock.NowNs() + delay)
        if not timer.Armed then timer.ArmAt deadline

    member private _.Idle() =
        if clock.NowNs() < deadline then timer.ArmAt deadline
        elif v.Assoc then
            notify true
            if not asleep then active txNs

    member _.Start(rx, tx) =
        rxNs <- rx
        txNs <- tx
        if not asleep then active (max rx tx)

    member _.Stop(wake) =
        timer.Cancel()
        deadline <- 0L
        if wake && asleep then notify false
        asleep <- false

    member _.Tx() =
        asleep <- false
        active txNs

    member _.Rx(f: Frame) =
        if f.IsData then active rxNs
        elif asleep && f.TypeSub = Fc.BEACON && v.Aid > 0 then
            let b = f.Bytes
            let mutable i = 36
            while i + 2 <= b.Length && int b.[i] <> Ie.TIM do
                i <- i + 2 + int b.[i + 1]
            if i + 6 <= b.Length && int b.[i + 1] >= 4 then
                let stop = i + 2 + int b.[i + 1]
                let index = i + 5 + v.Aid / 8 - (int b.[i + 4] &&& 0xfe)
                if stop <= b.Length && index >= i + 5 && index < stop &&
                   b.[index] &&& (1uy <<< (v.Aid % 8)) <> 0uy then
                    notify false
                    if not asleep then
                        log 0 $"TIM wake: mac {v.Id} aid {v.Aid}"
                        active rxNs

module RxDesc =
    let PHY_BAND_5 = 0
    let PHY_BAND_24 = 1
    let PHY_BAND_6 = 2
    let phyBand (b: Band) = match b with Band.B2G4 -> PHY_BAND_24 | Band.B5G -> PHY_BAND_5 | _ -> PHY_BAND_6
    let private cckKbps = [| 1000; 2000; 5500; 11000 |]
    let private ofdmKbps = [| 6000; 9000; 12000; 18000; 24000; 36000; 48000; 54000 |]
    /// rate_n_flags, rates API v2 (this image: TX_CMD v10, RX_MPDU notif 5).
    let rateNFlags (r: PhyRate) =
        let ant = 1u <<< 14                                  // received on chain A
        match r with
        | Legacy k when Array.contains k cckKbps -> uint32 (Array.IndexOf(cckKbps, k)) ||| ant
        | Legacy k -> (1u <<< 8) ||| uint32 (max 0 (Array.IndexOf(ofdmKbps, k))) ||| ant
        | Ht (m, bw, sgi) ->
            let w = match bw with 40 -> 1u | _ -> 0u
            (2u <<< 8) ||| uint32 (m &&& 7) ||| (if m >= 8 then 0x10u else 0u) ||| (w <<< 11) ||| (if sgi then 1u <<< 15 else 0u) ||| ant
        | Vht (m, n, bw, _) ->
            let w = match bw with 40 -> 1u | 80 -> 2u | 160 -> 3u | _ -> 0u
            (3u <<< 8) ||| uint32 (m &&& 15) ||| (if n > 1 then 0x10u else 0u) ||| (w <<< 11) ||| ant
        | He (m, n, bw, _) ->
            let w = match bw with 40 -> 1u | 80 -> 2u | 160 -> 3u | _ -> 0u
            (4u <<< 8) ||| uint32 (m &&& 15) ||| (if n > 1 then 0x10u else 0u) ||| (w <<< 11) ||| ant
    /// iwl_rx_mpdu_desc (CC: v1, 48 bytes; TY/SO: v3, 64 bytes).
    let build (cc: bool) (frame: byte[]) (info: RxInfo) (macId: int) (status: uint32) (reorder: uint32) (gp2: uint32) (tsf: uint64) =
        let w = LeWriter()
        let hl = if frame.Length >= 24 then Hdr.length frame else frame.Length
        w.U16(frame.Length).U8(0).U8((hl / 2) &&& 0x1F)                 // mpdu_len, mac_flags1, mac_flags2 (hdr len words)
         .U8(0).U16(0)                                                   // amsdu_info, phy_info (TSF valid, no A-MPDU)
         .U8((phyBand info.Channel.Band <<< 6) ||| (macId &&& 0xF))       // mac_phy_band
         .U32(0u)                                                        // csum / phy_data4
         .U32(status)
         .U32(reorder)
         .U32(0u).U32(0u) |> ignore
        if not cc then w.Zero(8) |> ignore
        w.U32(rateNFlags info.Rate)
         .U8(max 1 (-info.ChainRssiDbm.[0])).U8(max 1 (-info.ChainRssiDbm.[1]))
         .U8(info.Channel.Number).U8(macId)
         .U32(gp2)
         .U64(tsf) |> ignore
        if not cc then w.Zero(8) |> ignore
        w.Bytes(frame).ToArray()
    let CRC_OK = 1u
    let OVERRUN_OK = 2u
    let SRC_STA_FOUND = 4u
    let KEY_VALID = 8u
    let ICV_OK = 0x20u
    let MIC_OK = 0x40u
    let SEC_CCM = 0x200u
    let SEC_GCM = 0x500u
    let DECRYPTED = 0x800u
    let ROBUST_MNG = 0x8000u
    let INVALID_BAID = 0x7Fu <<< 24

/// One SCAN_REQ_UMAC v17 in progress.
type ScanJob =
    { Uid: uint32
      Channels: (Channel * uint32) list      // channel, flags (SSID bitmap, passive)
      Ssids: byte[] list
      Template: byte[] * (int * int) * (int * int)[] * (int * int)
      ActiveDwellMs: int
      PassiveDwellMs: int
      ForcePassive: bool
      MacId: int }

type Radio(fw: Firmware, env: Environment, mac: byte[]) as this =
    let clock = fw.Trans.Clock
    let vifs = Dictionary<int, Vif>()
    let power = Dictionary<int, MacPower>()
    let mutable devicePs = false
    let mutable port : RadioPort = null
    let mutable scan : ScanJob option = None
    let mutable scanTimer : IDisposable = null
    let mutable homeChannel : Channel option = None
    let mutable regActive : Channel -> bool = fun _ -> false
    let mutable rxCount = 0L
    let gp2 () = uint32 (clock.NowNs() / 1000L)

    let deliver (frame: byte[]) (info: RxInfo) (macId: int) (status: uint32) =
        rxCount <- rxCount + 1L
        let tsf = uint64 (clock.NowNs() / 1000L)
        if fw.Trans.Opts.FhBoot then
            // iwl_rx_phy_info followed by iwl_rx_mpdu_res_start, MPDU and
            // trailing status. API 36 reports legacy rates as PLCP codes.
            let low = info.Channel.Band = Band.B2G4
            let phy = LeWriter().U8(8).Zero(3).U32(gp2 ()).U64(tsf).U32(0u)
            phy.U16(if low then 0x33 else 0x30).U16(info.Channel.Number).Zero(4)
               .U8(max 1 (-info.ChainRssiDbm.[0])).U8(max 1 (-info.ChainRssiDbm.[1])).Zero(26)
               .U32(if low then 0x420au else 0x400du).U32(uint32 frame.Length).U8(1 <<< macId).U8(macId).U16(0) |> ignore
            fw.Notify(Grp.LEGACY, 0xc0, phy.ToArray())
            let pkt = LeWriter().U16(frame.Length).U16(0).Bytes(frame).U32(status).ToArray()
            fw.Notify(Grp.LEGACY, 0xc1, pkt)
        else
            let pkt = RxDesc.build fw.Trans.Opts.Cc frame info macId status RxDesc.INVALID_BAID (gp2 ()) tsf
            fw.Notify(Grp.LEGACY, 0xc1, pkt, 0)

    let ours (a: byte[]) = vifs.Values |> Seq.exists (fun v -> not (isNull v.Addr) && Mac.eq v.Addr a)

    let onReceive (frame: byte[]) (info: RxInfo) =
        if frame.Length >= 10 && fw.Alive && not fw.Trans.RfKill then
            let f = Frame(frame)
            match scan with
            | Some job when f.IsMgmt && (f.TypeSub = Fc.BEACON || f.TypeSub = Fc.PROBE_RESP) ->
                deliver frame info job.MacId (RxDesc.CRC_OK ||| RxDesc.OVERRUN_OK)
            | _ ->
                // associated / connecting: frames addressed to us, our BSS's group frames
                let a1 = f.A1
                let group = Mac.isGroup a1 && f.Type <> 1 && frame.Length >= 16
                for v in vifs.Values do
                    if (not (isNull v.Addr) && Mac.eq v.Addr a1) ||
                       (group && not (isNull v.Bssid) && Mac.eq v.Bssid f.A2) then
                        match power.TryGetValue v.Id with
                        | true, pm -> pm.Rx f
                        | _ -> ()
                        this.OnFrame(frame, info, v.Id)

    let radioIf =
        { new IRadio with
            member _.Name = fw.Trans.Opts.Model.ToLowerInvariant()
            member _.WouldAck(ra) =
                let a = ra.ToArray()
                fw.Alive && not fw.Trans.RfKill && ours a
            member _.Receive(frame, info) = onReceive frame info }

    let stopPower wake =
        for pm in power.Values do pm.Stop wake
        power.Clear()

    do
        port <- env.AttachDevice(radioIf, mac)
        fw.Trans.OnRfkill <- fun blocked ->
            fw.Log 0 $"RF_KILL blocked={blocked}"
            if blocked then stopPower false

    member _.DropPower(id) =
        match power.TryGetValue id with
        | true, pm -> pm.Stop false; power.Remove id |> ignore
        | _ -> ()

    member _.DevicePower(enabled) =
        devicePs <- enabled
        if not enabled then stopPower true
        fw.Log 0 $"device PS allowed={enabled}"

    member _.MacPower(id, flags, keepAlive, rxUs, txUs) =
        let enabled = flags &&& 2 <> 0
        fw.Log 0 $"MAC PM mac={id} enabled={enabled} flags=0x{flags:x} keep={keepAlive} rx={rxUs} tx={txUs}"
        match vifs.TryGetValue id with
        | false, _ -> fw.Error($"MAC PM: unknown MAC {id}")
        | true, _ when keepAlive = 0 -> fw.Error("MAC PM: zero keep-alive")
        | true, _ when not enabled ->
            match power.TryGetValue id with
            | true, pm -> pm.Stop true; power.Remove id |> ignore
            | _ -> ()
        | true, _ when not devicePs || flags &&& 1 = 0 || rxUs = 0u || txUs = 0u ->
            fw.Error("MAC PM: missing device/MAC permission or idle timeouts")
        | true, v when not fw.Trans.RfKill ->
            let pm =
                match power.TryGetValue id with
                | true, p -> p
                | _ ->
                    let p = MacPower(v, port, clock, fw.Log)
                    power.Add(id, p)
                    p
            pm.Start(int64 rxUs * 1000L, int64 txUs * 1000L)
        | _ -> ()

    member _.Port = port
    member _.Vifs = vifs
    member _.RxCount = rxCount
    member _.Deliver(frame, info, macId, status) = deliver frame info macId status
    /// Data/mgmt frame for one of our vifs outside of scan (set by the station engine).
    member val OnFrame : byte[] * RxInfo * int -> unit = (fun _ -> ()) with get, set
    member _.SetRegulatory(f: Channel -> bool) = regActive <- f
    member _.Home with get () = homeChannel and set v = homeChannel <- v; (if scan.IsNone then port.Tune v)
    member _.Scanning = scan.IsSome

    member _.Transmit(frame: byte[], rate: PhyRate, noAck: bool) =
        if fw.Trans.RfKill then
            { Acked = false; Attempts = 0; DoneNs = clock.NowNs(); AckRssiDbm = -127 }
        else
            let res = port.Transmit(frame, { Rate = rate; PowerDbm = 20; MaxAttempts = 8; NoAck = noAck })
            if power.Count > 0 && res.Acked && frame.Length >= 24 && frame.[0] &&& 12uy = Fc.DATA &&
               frame.[1] &&& Fc.PWR_MGT = 0uy then
                for v in vifs.Values do
                    if frame.AsSpan(10, 6).SequenceEqual(v.Addr) then
                        match power.TryGetValue v.Id with
                        | true, pm -> pm.Tx()
                        | _ -> ()
            res

    // ------------------------------------------------------------------ scan
    member this.StartScan(job: ScanJob) =
        if scan.IsSome then fw.Error("scan started while another scan is running")
        scan <- Some job
        let chans = Array.ofList job.Channels
        let rec step (i: int) =
            if i >= chans.Length then this.FinishScan(1)
            else
                let ch, flags = chans.[i]
                port.Tune(Some ch)
                // FORCE_PASSIVE is bit 26 on every band; on 6 GHz bits 0-15/16-23 are
                // BSSID / short-SSID bitmaps, and an active PSC channel is listened on
                // for 20 TU (unless PSC_CHAN_NO_LISTEN, bit 25) before the probe.
                let is6 = ch.Band = Band.B6G
                let passive = job.ForcePassive || flags &&& (1u <<< 26) <> 0u || not (regActive ch)
                if not passive then
                    let at = if is6 && flags &&& (1u <<< 25) = 0u then 20_480_000L else 100_000L
                    clock.Schedule(clock.NowNs() + at, fun () -> this.SendProbes(job, ch, (if is6 then 0u else flags))) |> ignore
                if fw.Trans.Opts.Verbose then
                    let mode = if passive then "passive" else "active"
                    fw.Log 0 ($"scan ch {ch.Number} band {ch.Band} flags 0x{flags:x} {mode}")
                let dwell = if passive then job.PassiveDwellMs elif is6 then max job.ActiveDwellMs 40 else job.ActiveDwellMs
                scanTimer <- clock.Schedule(clock.NowNs() + int64 dwell * 1_000_000L, fun () -> step (i + 1))
        step 0

    member _.SendProbes(job: ScanJob, ch: Channel, flags: uint32) =
        match scan with
        | Some j when obj.ReferenceEquals(j, job) && not fw.Trans.RfKill ->
            let buf, hdr, bands, common = job.Template
            let seg (o, l) = if l > 0 && o + l <= buf.Length then buf.[o .. o + l - 1] else [||]
            let bandIdx = match ch.Band with Band.B2G4 -> 0 | Band.B5G -> 1 | _ -> 2
            let hdrBytes = seg hdr       // 24-byte header + empty SSID element
            let bandBytes =
                let b = seg bands.[bandIdx]
                // DS Parameter Set: the firmware writes the current channel
                if bandIdx = 0 then
                    let c = Array.copy b
                    let mutable o = 0
                    while o + 2 <= c.Length do
                        if c.[o] = 3uy && c.[o + 1] = 1uy && o + 2 < c.Length then c.[o + 2] <- byte ch.Number
                        o <- o + 2 + int c.[o + 1]
                    c
                else b
            let rest = Array.append bandBytes (seg common)
            let rate = if ch.Band = Band.B2G4 then Legacy 1000 else Legacy 6000
            let send (ssid: byte[]) =
                if hdrBytes.Length >= 26 then
                    let h = Array.copy hdrBytes.[0..23]
                    let f = Array.concat [ h; [| 0uy; byte ssid.Length |]; ssid; rest ]
                    port.Transmit(f, { Rate = rate; PowerDbm = 20; MaxAttempts = 1; NoAck = true }) |> ignore
            // directed SSIDs selected by the channel's bitmap, else a wildcard probe
            let directed = job.Ssids |> List.indexed |> List.filter (fun (i, _) -> flags &&& (1u <<< i) <> 0u)
            if directed.IsEmpty then send [||]
            else for (_, s) in directed do send s
        | _ -> ()

    member _.FinishScan(status: int) =
        match scan with
        | None -> ()
        | Some job ->
            if not (isNull scanTimer) then scanTimer.Dispose(); scanTimer <- null
            scan <- None
            port.Tune homeChannel
            if fw.Trans.Opts.Iwl7000 then
                // SCAN_OFFLOAD_COMPLETE (0x6d): last_schedule_line, last_schedule_iter, status, ebs_status, time_after_last_iter, reserved (12 B)
                let w = LeWriter()
                w.U8(0).U8(0).U8(status).U8(3).U32(0u).U32(0u) |> ignore
                fw.Notify(Grp.LEGACY, 0x6d, w.ToArray())
            else
                // SCAN_COMPLETE_UMAC: uid, last_schedule, last_iter, status, ebs_status, time_from_last_iter, reserved
                let w = LeWriter()
                w.U32(job.Uid).U8(0).U8(0).U8(status).U8(3).U32(0u).U32(0u) |> ignore
                fw.Notify(Grp.LEGACY, 0x0f, w.ToArray())

    /// Firmware stopped / restarted: contexts are gone, receiver off.
    member _.Reset() =
        if not (isNull scanTimer) then scanTimer.Dispose(); scanTimer <- null
        scan <- None
        stopPower false
        devicePs <- false
        vifs.Clear()
        homeChannel <- None
        port.Tune None

    member this.AbortScan() =
        match scan with
        | Some _ -> this.FinishScan(2); true
        | None -> false
