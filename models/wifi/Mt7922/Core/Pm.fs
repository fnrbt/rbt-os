/// Station-side firmware offloads for a connected BSS: beacon tracking and
/// beacon-loss reporting (BSS_BEACON_LOSS), the RSSI monitor (RSSI_NOTIFY),
/// SET_BSS_CONNECTED / SET_BSS_ABORT, and 802.11 power save: the firmware
/// dozes after an idle period (null frame PM=1, the AP buffers), wakes for
/// beacons and on a TIM bit for its AID (null frame PM=0, the AP delivers),
/// and wakes before host TX.
namespace FakeWifi.Mt7922

open System
open System.Collections.Generic
open FakeWifi.Air

type PmBss =
    { Idx: int
      mutable Connected: bool
      mutable Aid: int
      mutable Dtim: int
      mutable BcnTu: int
      mutable LastBeaconNs: int64
      mutable LossReported: bool
      mutable Doze: bool
      mutable LastActivityNs: int64
      mutable LastRssi: int
      mutable RssiOn: bool
      mutable RssiHigh: int
      mutable RssiLow: int
      mutable RssiSide: int }

type StaPm(opts: MtOptions, clock: IDeviceClock, fw: Firmware, radio: Radio, mac: byte[],
           log: int -> string -> unit, lint: string -> unit) =
    let st = Array.init 4 (fun i ->
        { Idx = i; Connected = false; Aid = 0; Dtim = 1; BcnTu = 100; LastBeaconNs = 0L; LossReported = false
          Doze = false; LastActivityNs = 0L; LastRssi = 0; RssiOn = false; RssiHigh = 0; RssiLow = 0; RssiSide = 0 })
    let mutable timer : IDisposable = null
    let mutable dozes = 0
    let mutable wakes = 0
    let mutable timWakes = 0
    let mutable dtimListens = 0
    let mutable losses = 0
    let mutable arpReplies = 0
    // ARP/NS offload tables per BSS (UNI OFFLOAD): IPv4 / IPv6 addresses of the host
    let arpIps = Array.init 4 (fun _ -> ResizeArray<byte[]>())
    let nsIps = Array.init 4 (fun _ -> ResizeArray<byte[]>())
    // offload modes (arpns tlv): 2 = address list update (option 1: answer at runtime while
    // dozing), 1 = enabled for suspend (WoWLAN), 0 = suspend offload off
    let arpRuntime = Array.zeroCreate<bool> 4
    let arpSuspend = Array.zeroCreate<bool> 4
    let nsSuspend = Array.zeroCreate<bool> 4
    // GTK rekey offload (tlv tag 2): KEK/KCK/replay counter from the supplicant, armed at suspend
    let gtkData = Array.zeroCreate<bool> 4
    let gtkArmed = Array.zeroCreate<bool> 4
    let mutable hostAsleep = false     // WoWLAN: the host is suspended, the firmware keeps the link
    let mutable arpWow = 0
    let mutable onLoss : int -> unit = ignore
    let mutable nullSeq = 0
    let idleNs = 100_000_000L          // doze after 100 ms without traffic
    let lossBeacons = 10               // beacon loss after 10 missed beacons

    let bssOf (idx: int) = if idx >= 0 && idx < fw.Bss.Length then Some fw.Bss.[idx] else None
    let ownAddr (b: BssInfo) =
        if b.OmacIdx < fw.Owns.Length && fw.Owns.[b.OmacIdx].Active then fw.Owns.[b.OmacIdx].Addr else mac

    let psEnabled (s: PmBss) =
        s.Connected && (match bssOf s.Idx with Some b -> b.Active && (b.Ps || hostAsleep) | None -> false)

    /// Null data frame to the AP with the PM bit (the firmware's own frame).
    let sendNull (s: PmBss) (pm: bool) =
        match bssOf s.Idx with
        | Some b ->
            let f = Array.zeroCreate<byte> 24
            f.[0] <- 0x48uy
            f.[1] <- 0x01uy ||| (if pm then 0x10uy else 0uy)
            Buffer.BlockCopy(b.Bssid, 0, f, 4, 6)
            Buffer.BlockCopy(ownAddr b, 0, f, 10, 6)
            Buffer.BlockCopy(b.Bssid, 0, f, 16, 6)
            nullSeq <- (nullSeq + 1) &&& 0xFFF
            Le.w16 f 22 (uint32 (nullSeq <<< 4))
            let rate = match radio.Tuned with Some c when c.Band = Band.B2G4 -> Legacy 1000 | _ -> Legacy 6000
            match radio.Transmit(f, rate, false, 7) with
            | Some r -> r.Acked
            | None -> false
        | None -> false

    let wake (s: PmBss) (why: string) =
        if s.Doze then
            s.Doze <- false
            wakes <- wakes + 1
            sendNull s false |> ignore
            if opts.Verbose then log 0 ($"ps: bss {s.Idx} awake ({why})")
        s.LastActivityNs <- clock.NowNs()

    let rssiEvent (s: PmBss) (rssi: int) =
        let r = Array.zeroCreate<byte> 16
        Le.w32 r (4 * s.Idx) (uint32 rssi)
        fw.Emit(Mcu.event Mcu.EV_RSSI_NOTIFY 0 0 0 r)

    /// A station BSS counts as connected for the offloads once the host has joined it
    /// (BSS_INFO media state connected, BSSID set) and armed beacon filtering (BCNFT);
    /// mt7921 never sends SET_BSS_CONNECTED for a station, only SET_BSS_ABORT.
    let sync () =
        let now = clock.NowNs()
        for s in st do
            match bssOf s.Idx with
            | Some b ->
                let joined = b.Active && b.ConnState = 0 && b.BcnFilter && b.Bssid |> Array.exists (fun x -> x <> 0uy)
                if joined && not s.Connected then
                    s.Connected <- true
                    s.Aid <- (match fw.Wtbl |> Array.tryFind (fun w -> w.Valid && w.BssIdx = s.Idx && Mac.eq w.Peer b.Bssid) with
                              | Some w -> w.Aid &&& 0x7FF | None -> 0)
                    s.Dtim <- max 1 b.Dtim
                    s.BcnTu <- max 1 b.BcnInterval
                    s.LastBeaconNs <- now; s.LastActivityNs <- now
                    s.LossReported <- false; s.Doze <- false
                    log 0 ($"BSS {s.Idx} joined {Le.mac b.Bssid 0}: aid {s.Aid} dtim {s.Dtim} beacon {s.BcnTu} TU")
                elif not joined && s.Connected then
                    s.Connected <- false; s.Doze <- false; s.RssiOn <- false
                    log 0 ($"BSS {s.Idx} left")
                elif joined && s.Aid = 0 then
                    s.Aid <- (match fw.Wtbl |> Array.tryFind (fun w -> w.Valid && w.BssIdx = s.Idx && Mac.eq w.Peer b.Bssid) with
                              | Some w -> w.Aid &&& 0x7FF | None -> 0)
            | None -> ()

    let tick () =
        sync ()
        let now = clock.NowNs()
        for s in st do
            if s.Connected then
                match bssOf s.Idx with
                | Some b when b.Active ->
                    let bcnNs = int64 (max 10 s.BcnTu) * 1024_000L
                    // beacon loss
                    // Off-channel dwell does not count as missed home beacons.
                    if radio.Scanning then s.LastBeaconNs <- now
                    elif not s.LossReported && now - s.LastBeaconNs > int64 lossBeacons * bcnNs then
                        s.LossReported <- true
                        losses <- losses + 1
                        log 0 ($"beacon loss on bss {s.Idx} ({Le.mac b.Bssid 0}): no beacon for {(now - s.LastBeaconNs) / 1_000_000L} ms")
                        fw.Emit(Mcu.event Mcu.EV_BSS_BEACON_LOSS 0 0 0 [| byte s.Idx; 0uy; 0uy; 0uy |])
                        onLoss s.Idx
                    // power save: doze when idle
                    if psEnabled s && not s.Doze && not radio.Scanning && now - s.LastActivityNs > idleNs then
                        if sendNull s true then
                            s.Doze <- true
                            dozes <- dozes + 1
                            if opts.Verbose then log 0 ($"ps: bss {s.Idx} dozing")
                    elif not (psEnabled s) && s.Doze then wake s "ps off"
                | _ -> ()

    let ensureTimer () =
        if isNull timer then
            let rec arm () =
                timer <- clock.Schedule(clock.NowNs() + 20_000_000L, fun () ->
                    timer <- null
                    tick ()
                    if st |> Array.exists (fun s -> s.Connected) then arm ())
            arm ()

    /// TIM element: is our AID's bit set (or the group bit at a DTIM)?
    let timFor (frame: byte[]) (aid: int) =
        let mutable o = 36
        let mutable r = false
        let mutable g = false
        while o + 2 <= frame.Length do
            let id = int frame.[o]
            let l = int frame.[o + 1]
            if id = 5 && l >= 4 && o + 2 + l <= frame.Length then
                let dtimCount = int frame.[o + 2]
                let ctl = int frame.[o + 4]
                let offset = (ctl &&& 0xFE)          // N1 = bitmap offset * 2 (in bytes)
                let bmp = frame.[o + 5 .. o + 1 + l]
                let byteIdx = aid / 8 - offset
                if (dtimCount = 0 && ctl &&& 1 <> 0) then g <- true
                if aid > 0 && byteIdx >= 0 && byteIdx < bmp.Length && (int bmp.[byteIdx] >>> (aid % 8)) &&& 1 = 1 then r <- true
            o <- o + 2 + l
        struct (r, g)

    /// Firmware arms loss detection when the host joins and enables beacon
    /// filtering, even if no beacon ever arrives on the new association.
    member _.OnBssChange() =
        sync ()
        if st |> Array.exists (fun s -> s.Connected) then ensureTimer ()

    /// Every beacon the radio hears (before the beacon filter).
    member _.OnBeacon (frame: byte[]) (info: RxInfo) =
        if frame.Length >= 36 then
            let bssid = frame.[16..21]
            for s in st do
                if s.Connected then
                    match bssOf s.Idx with
                    | Some b when b.Active && Mac.eq b.Bssid bssid ->
                        s.LastBeaconNs <- clock.NowNs()
                        if s.LossReported then
                            s.LossReported <- false
                            log 0 ($"beacons from {Le.mac bssid 0} again")
                        s.LastRssi <- info.RssiDbm
                        if s.RssiOn then
                            let side = if info.RssiDbm > s.RssiHigh then 1 elif info.RssiDbm < s.RssiLow then -1 else 0
                            if side <> 0 && side <> s.RssiSide then
                                s.RssiSide <- side
                                rssiEvent s info.RssiDbm
                        if s.Doze then
                            let struct (uni, grp) = timFor frame s.Aid
                            if uni then
                                timWakes <- timWakes + 1
                                wake s "TIM"
                            elif grp then
                                // 802.11-2020 11.2.3.6: buffered group traffic follows the DTIM
                                // beacon; the station listens for it but stays in PS (no PM=0 frame)
                                dtimListens <- dtimListens + 1
                    | _ -> ()

    /// Data traffic (host TX or RX for us): the station is busy.
    member _.Activity(isTx: bool) =
        for s in st do
            if s.Connected then
                if isTx then wake s "host TX"
                else s.LastActivityNs <- clock.NowNs()

    member _.Dozing = st |> Array.exists (fun s -> s.Doze)
    member _.HostAsleep with get () = hostAsleep and set v = hostAsleep <- v
    member _.OnLoss with get () = onLoss and set v = onLoss <- v
    member _.ArpSuspend(i: int) = i >= 0 && i < 4 && arpSuspend.[i]
    member _.GtkArmed(i: int) = i >= 0 && i < 4 && gtkArmed.[i]
    member _.Connected = st |> Array.exists (fun s -> s.Connected)

    /// Firmware ARP responder: while the station dozes, an unprotected broadcast ARP request
    /// for an offloaded IPv4 address is answered by the firmware and not handed to the host.
    member _.RxIntercept (frame: byte[], protect: byte[] -> byte[]) : bool =
        if frame.Length < 24 + 8 + 28 || (int frame.[0] &&& 0x0c) <> 0x08 || (int frame.[1] &&& 0x40) <> 0 then false
        else
            let hl = (if (int frame.[0] &&& 0x80) <> 0 then 26 else 24)
            let o = hl + 8
            let isArp = frame.Length >= o + 28 && frame.[hl + 6] = 0x08uy && frame.[hl + 7] = 0x06uy
                        && frame.[o + 6] = 0uy && frame.[o + 7] = 1uy
            if not isArp then false
            else
                let target = frame.[o + 24 .. o + 27]
                let answering (s: PmBss) =
                    s.Idx < arpIps.Length && ((s.Doze && arpRuntime.[s.Idx]) || (hostAsleep && arpSuspend.[s.Idx]))
                match st |> Array.tryFind (fun s -> answering s && arpIps.[s.Idx] |> Seq.exists (fun ip -> ip = target)) with
                | None ->
                    if opts.Verbose && hostAsleep then
                        let tip = $"{target.[0]}.{target.[1]}.{target.[2]}.{target.[3]}"
                        let tbl = st |> Array.map (fun s -> $"bss{s.Idx} doze={s.Doze} rt={arpRuntime.[s.Idx]} sus={arpSuspend.[s.Idx]} n={arpIps.[s.Idx].Count}") |> String.concat ", "
                        log 0 ($"ps: ARP for {tip} not offloaded ({tbl})")
                    false
                | Some s ->
                    match bssOf s.Idx with
                    | Some b when Mac.eq frame.[10..15] b.Bssid ->
                        let me = ownAddr b
                        let senderMac = frame.[o + 8 .. o + 13]
                        let senderIp = frame.[o + 14 .. o + 17]
                        let arp = Array.concat [ [| 0uy; 1uy; 8uy; 0uy; 6uy; 4uy; 0uy; 2uy |]; me; target; senderMac; senderIp ]
                        // data, ToDS, PM=1: the firmware answers on the host's behalf and stays in PS
                        let f = Array.concat [ [| 0x08uy; 0x11uy; 0uy; 0uy |]; b.Bssid; me; senderMac; [| 0uy; 0uy |]
                                               [| 0xAAuy; 0xAAuy; 0x03uy; 0uy; 0uy; 0uy; 0x08uy; 0x06uy |]; arp ]
                        nullSeq <- (nullSeq + 1) &&& 0xFFF
                        Le.w16 f 22 (uint32 (nullSeq <<< 4))
                        let rate = match radio.Tuned with Some c when c.Band = Band.B2G4 -> Legacy 1000 | _ -> Legacy 6000
                        radio.Transmit(protect f, rate, false, 7) |> ignore
                        arpReplies <- arpReplies + 1
                        if hostAsleep then arpWow <- arpWow + 1
                        if opts.Verbose then log 0 ($"ps: firmware answered ARP for {target.[0]}.{target.[1]}.{target.[2]}.{target.[3]}")
                        true
                    | _ -> false

    member _.OnUni(c: McuCmd) : bool =
        match c.Cid with
        | 0x06 ->   // OFFLOAD {bss_idx, pad[3]} + tlv {tag, len, mode, ips_num, option, pad} + addresses
            let p = c.Payload
            if p.Length < 12 then fw.ProtoErr "UNI OFFLOAD too short"
            else
                let bi = int p.[0]
                let tag = int (Le.u16 p 4)
                let n = int p.[9]
                match tag with
                | 0 | 1 when bi < arpIps.Length ->
                    let w = if tag = 0 then 4 else 16
                    let mode = int p.[8]
                    let option = int p.[10]
                    let kind = if tag = 0 then "ARP" else "NS"
                    if 12 + n * w > p.Length then fw.ProtoErr ($"OFFLOAD tag {tag}: {n} addresses in {p.Length} bytes")
                    else
                        match mode with
                        | 2 ->
                            let tbl = if tag = 0 then arpIps.[bi] else nsIps.[bi]
                            tbl.Clear()
                            for i in 0 .. n - 1 do tbl.Add(p.[12 + i * w .. 12 + i * w + w - 1])
                            if tag = 0 then arpRuntime.[bi] <- option <> 0
                            log 0 ($"OFFLOAD bss {bi}: {kind} {n} address(es)")
                        | 0 | 1 ->
                            if tag = 0 then arpSuspend.[bi] <- (mode = 1) else nsSuspend.[bi] <- (mode = 1)
                            let what = if mode = 1 then "on (suspend)" else "off (resume)"
                            log 0 ($"OFFLOAD bss {bi}: {kind} offload {what}")
                        | m -> fw.ProtoErr ($"OFFLOAD {kind}: unknown mode {m}")
                | 2 when bi < gtkData.Length ->
                    // gtk_rekey_tlv: kek[16] kck[16] replay_ctr[8] at 8, rekey_mode at 48
                    // (0 offload on, 1 off, 2 update data), keyid 49, option 50
                    if p.Length < 4 + 72 then fw.ProtoErr ($"OFFLOAD GTK_REKEY: {p.Length} bytes")
                    else
                        match int p.[48] with
                        | 2 ->
                            gtkData.[bi] <- p.[8 .. 39] |> Array.exists (fun x -> x <> 0uy)
                            let what = if gtkData.[bi] then "stored" else "empty"
                            log 0 ($"OFFLOAD bss {bi}: GTK rekey data (KEK/KCK/replay counter) {what}")
                        | 0 ->
                            gtkArmed.[bi] <- true
                            let what = if gtkData.[bi] then "" else " (no rekey data)"
                            log 0 ($"OFFLOAD bss {bi}: GTK rekey offload on{what}")
                        | 1 ->
                            gtkArmed.[bi] <- false
                            log 0 ($"OFFLOAD bss {bi}: GTK rekey offload off")
                        | m -> fw.ProtoErr ($"OFFLOAD GTK_REKEY: unknown rekey_mode {m}")
                | 3 -> log 0 ($"OFFLOAD bss {bi}: BMC replay detection noted")
                | _ -> log 1 ($"OFFLOAD: unknown tag {tag}")
            fw.Reply(c, [||]); true
        | _ -> false

    member _.OnCe(c: McuCmd) : bool =
        let p = c.Payload
        match c.Cid with
        | 0x16 ->   // SET_BSS_CONNECTED {bss_idx, dtim, aid le16, bcn_interval le16, atim, uapsd, bmc_delivered_ac, bmc_triggered_ac, pad}
            if p.Length < 12 then fw.ProtoErr "SET_BSS_CONNECTED too short"
            else
                let i = int p.[0]
                if i < st.Length then
                    let s = st.[i]
                    s.Connected <- true
                    s.Dtim <- max 1 (int p.[1])
                    s.Aid <- int (Le.u16 p 2) &&& 0x7FF
                    s.BcnTu <- max 1 (int (Le.u16 p 4))
                    s.LastBeaconNs <- clock.NowNs()
                    s.LastActivityNs <- clock.NowNs()
                    s.LossReported <- false
                    s.Doze <- false
                    log 0 ($"BSS {i} connected: aid {s.Aid} dtim {s.Dtim} beacon {s.BcnTu} TU")
                    ensureTimer ()
            fw.Reply(c, [||]); true
        | 0x17 ->   // SET_BSS_ABORT {bss_idx}
            if p.Length >= 1 && int p.[0] < st.Length then
                let s = st.[int p.[0]]
                if s.Connected then log 0 ($"BSS {s.Idx} connection aborted")
                s.Connected <- false; s.Doze <- false; s.RssiOn <- false
                match bssOf s.Idx with Some b -> b.BcnFilter <- false | None -> ()
            fw.Reply(c, [||]); true
        | 0xa1 ->   // RSSI_MONITOR {enable, cqm_rssi_high, cqm_rssi_low, bss_idx, duration le16}
            if p.Length < 4 then fw.ProtoErr "RSSI_MONITOR too short"
            else
                let i = int p.[3]
                if i < st.Length then
                    let s = st.[i]
                    s.RssiOn <- p.[0] <> 0uy
                    s.RssiHigh <- int (sbyte p.[1])
                    s.RssiLow <- int (sbyte p.[2])
                    s.RssiSide <- 0
                    if opts.Verbose then log 0 ($"RSSI monitor bss {i}: {s.RssiOn} [{s.RssiLow}, {s.RssiHigh}] dBm")
            fw.Reply(c, [||]); true
        | _ -> false

    member _.Reset() =
        for s in st do
            s.Connected <- false; s.Doze <- false; s.RssiOn <- false; s.LossReported <- false
        for i in 0 .. arpIps.Length - 1 do
            arpIps.[i].Clear(); nsIps.[i].Clear()
            arpRuntime.[i] <- false; arpSuspend.[i] <- false; nsSuspend.[i] <- false
            gtkData.[i] <- false; gtkArmed.[i] <- false
        hostAsleep <- false
        if not (isNull timer) then (timer.Dispose(); timer <- null)

    member _.Summary() = $"ps dozes={dozes} wakes={wakes} tim_wakes={timWakes} dtim_listens={dtimListens} beacon_losses={losses} fw_arp={arpReplies} fw_arp_wow={arpWow}"
