/// The chip's radio + LMAC on the shared air: channel selection (operating
/// channel from SET_RX_PATH / CHANNEL_SWITCH, remain-on-channel, scan),
/// the regulatory channel domain and per-channel TX power limits the host
/// programs, EDCA, the RX filter, and the RX path (filtering + RXD/RXV build
/// into WFDMA RX ring 2).
namespace FakeWifi.Mt7922

open System
open System.Collections.Generic
open FakeWifi.Air

/// RXD (connac2 "normal" RX descriptor) construction.
module Rxd =
    let pktTypeNormal = 2u
    let group2 = 1u <<< 12
    let group3 = 1u <<< 13
    let group1 = 1u <<< 11
    let nonAmpdu = 1u <<< 30
    let unknownWcid = 0x3ffu

    /// The chip's channel field: the channel number, 6 GHz as (ch-1)/4 + 181.
    let chFreq (ch: Channel) =
        match ch.Band with
        | Band.B6G -> (ch.Number - 1) / 4 + 181
        | _ -> ch.Number

    let bwCode (w: int) = match w with 40 -> 1u | 80 -> 2u | 160 -> 3u | _ -> 0u

    /// (phy mode, rate index, nsts-1, bw, gi) for the P-RXV
    let rateFields (r: PhyRate) =
        match r with
        | Legacy k when k <= 11000 ->
            let idx = match k with 1000 -> 0u | 2000 -> 1u | 5500 -> 2u | _ -> 3u
            0u, idx, 0u, 0u, 0u
        | Legacy k ->
            let idx =
                match k with
                | 6000 -> 0xbu | 9000 -> 0xfu | 12000 -> 0xau | 18000 -> 0xeu
                | 24000 -> 0x9u | 36000 -> 0xdu | 48000 -> 0x8u | _ -> 0xcu
            1u, idx, 0u, 0u, 0u
        | Ht (m, bw, sgi) -> 2u, uint32 m, uint32 (m / 8), bwCode bw, (if sgi then 1u else 0u)
        | Vht (m, n, bw, sgi) -> 4u, uint32 m, uint32 (max 0 (n - 1)), bwCode bw, (if sgi then 1u else 0u)
        | He (m, n, bw, gi) -> 8u, uint32 m, uint32 (max 0 (n - 1)), bwCode bw, uint32 (min 2 gi)

    /// RCPI = 2 * (RSSI + 110)  (the driver's to_rssi inverts this)
    let rcpi (rssi: int) = uint32 (max 0 (min 255 (2 * rssi + 220)))

    let hdrLenOf (frame: byte[]) =
        let fc0 = int frame.[0]
        let ftype = (fc0 >>> 2) &&& 3
        if ftype = 2 then
            let toFrom = int frame.[1] &&& 3
            let qos = (fc0 &&& 0x80) <> 0
            24 + (if toFrom = 3 then 6 else 0) + (if qos then 2 else 0)
        elif ftype = 1 then 10
        else 24

    /// Build RXD (base + [group 4] + [group 1] + group 2 + group 3) + payload.
    /// frame = the received 802.11 MPDU; payload = what follows the RXD (the MPDU
    /// itself, or the 802.3 frame when the header was translated: hdrTrans).
    let buildFull (frame: byte[]) (payload: byte[]) (hdrTrans: bool) (info: RxInfo) (wlanIdx: uint32) (addrType: uint32)
                  (rxvSeq: int) (secMode: uint32) (keyId: uint32) (pn: uint64 option) (tid: int) (beacon: bool) =
        let g1 = pn.IsSome
        let g4 = hdrTrans
        let hdrLen = hdrLenOf frame
        let rxdLen = 24 + (if g4 then 16 else 0) + (if g1 then 16 else 0) + 8 + 8
        let total = rxdLen + payload.Length
        let b = Array.zeroCreate<byte> total
        Le.w32 b 0 ((uint32 total &&& 0xFFFFu) ||| (pktTypeNormal <<< 27))
        let mutable d1 = (wlanIdx &&& 0x3ffu) ||| group2 ||| group3 ||| ((secMode &&& 0x1fu) <<< 16) ||| ((keyId &&& 3u) <<< 21)
        if g1 then d1 <- d1 ||| group1
        if g4 then d1 <- d1 ||| (1u <<< 14)
        if secMode <> 0u then d1 <- d1 ||| (1u <<< 31)          // SEC_DONE
        Le.w32 b 4 d1
        Le.w32 b 8 ((uint32 (hdrLen / 2) <<< 8) ||| (if hdrTrans then 1u <<< 13 else 0u) ||| (uint32 (tid &&& 0xF) <<< 16) ||| nonAmpdu)
        let d3 =
            uint32 (rxvSeq &&& 0xFF) ||| (uint32 (chFreq info.Channel) <<< 8) ||| ((addrType &&& 3u) <<< 16)
            ||| (if beacon && addrType <> 1u then 1u <<< 20 elif beacon then 1u <<< 21 else 0u)
        Le.w32 b 12 d3
        let mutable o = 24
        if g4 then
            // group 4: frame control + TA, sequence control + QoS control
            Le.w16 b o (uint32 frame.[0] ||| (uint32 frame.[1] <<< 8))
            Buffer.BlockCopy(frame, 10, b, o + 2, 6)
            Le.w16 b (o + 8) (Le.u16 frame 22)
            if hdrLen >= 26 && (int frame.[0] &&& 0x80) <> 0 then Le.w16 b (o + 10) (Le.u16 frame (hdrLen - 2))
            o <- o + 16
        match pn with
        | Some v ->
            // group 1: PN (48 bit, little endian in the first 6 bytes)
            for i in 0 .. 5 do b.[o + i] <- byte (v >>> (8 * i))
            o <- o + 16
        | None -> ()
        // group 2: RX timestamp (TSF us, low 32 bits)
        Le.w32 b o (uint32 (info.StartNs / 1000L))
        o <- o + 8
        // group 3: P-RXV
        let mode, idx, nsts, bw, gi = rateFields info.Rate
        let v0 = (idx &&& 0x7fu) ||| ((nsts &&& 7u) <<< 7) ||| ((bw &&& 7u) <<< 12) ||| ((gi &&& 3u) <<< 15) ||| ((mode &&& 0xfu) <<< 24)
        let ch = info.ChainRssiDbm
        let c0 = if ch.Length > 0 then ch.[0] else info.RssiDbm
        let c1 = if ch.Length > 1 then ch.[1] else info.RssiDbm
        let v1 = rcpi c0 ||| (rcpi c1 <<< 8)
        Le.w32 b o v0
        Le.w32 b (o + 4) v1
        o <- o + 8
        Buffer.BlockCopy(payload, 0, b, o, payload.Length)
        b

    let build (frame: byte[]) (info: RxInfo) (wlanIdx: uint32) (addrType: uint32) (rxvSeq: int)
              (secMode: uint32) (keyId: uint32) (pn: uint64 option) (tid: int) (beacon: bool) =
        buildFull frame frame false info wlanIdx addrType rxvSeq secMode keyId pn tid beacon

type RegChan = { Band: Band; Number: int; Flags: uint32 }

type Radio(opts: MtOptions, clock: IDeviceClock, wfdma: Wfdma, fw: Firmware, mac: byte[],
           log: int -> string -> unit, lint: string -> unit) as this =
    let mutable port : RadioPort = null
    let mutable opChan : Channel option = None
    let mutable rocChan : Channel option = None
    let mutable rocToken = 0
    let mutable rocTimer : IDisposable = null
    let mutable scanChan : Channel option = None
    let mutable tuned : Channel option = None
    let domain = Dictionary<struct (Band * int), RegChan>()
    let mutable alpha2 = ""
    let mutable domainBw = [| 0; 3; 3 |]
    let powerLimit = Dictionary<struct (Band * int), int>()     // half-dBm, OFDM
    let mutable rxFilter = 0u
    let edca = Array.init 4 (fun _ -> (15, 1023, 0, 2))           // cw_min cw_max txop aifs per ACI
    // HE MU EDCA (802.11ax 26.2.7): ECWmin ECWmax AIFSN MU-EDCA-timer per ACI; replaces the EDCA set
    // for the timer after the STA answers a Trigger frame (HE TB PPDU). Nothing in this model's
    // environment sends Triggers, so the set is kept for that case only.
    let muEdca = Array.init 4 (fun _ -> (0, 0, 0, 0))
    let mutable muEdcaSets = 0
    let mutable rxvSeq = 0
    let mutable rxFrames = 0L
    let mutable rxDropFilter = 0L
    let mutable rxWow = 0L
    let mutable rxDropOff = 0L
    let mutable txFrames = 0L
    let mutable lastTxNs = 0L
    let beaconCrc = Dictionary<string, uint32>()
    let mutable rfcrDrop = 0u                  // RMAC RFCR drop bits set via SET_RX_FILTER bitmap mode

    let bandOf (code: int) = match code with 1 -> Band.B2G4 | 3 -> Band.B6G | _ -> Band.B5G
    /// SET_RX_PATH / CHANNEL_SWITCH: channel_band = nl80211 band (0 2.4, 1 5, 2 6)
    let bandOfNl (code: int) = match code with 0 -> Band.B2G4 | 2 -> Band.B6G | _ -> Band.B5G
    let widthOf (bw: int) = match bw with 1 -> 40 | 2 -> 80 | 3 -> 160 | 4 -> 160 | _ -> 20

    let mkChan (band: Band) (ctl: int) (center: int) (width: int) =
        let c = Channel.make band ctl
        if width > 20 && center > 0 then
            let centerMHz = (Channel.make band center).FreqMHz
            Channel.withWidth width centerMHz c
        else c

    let retune () =
        let want =
            if not fw.RadioOn || not fw.RfSwitchOn || fw.State <> FwState.Running then None
            else match scanChan with
                 | Some c -> Some c
                 | None ->
                    match rocChan with
                    | Some c -> Some c
                    | None ->
                        // a joined BSS: the firmware stays on the channel of its RLM
                        match fw.Bss |> Array.tryFind (fun b -> b.Active && b.Channel > 0 && not (Mac.eq b.Bssid (Array.zeroCreate 6))) with
                        | Some b ->
                            let band = match b.Band with 0 -> Band.B2G4 | 3 | 2 -> Band.B6G | _ -> Band.B5G
                            Some (mkChan band b.Channel b.CenterCh (widthOf b.Bw))
                        | None -> opChan
        if want <> tuned then
            tuned <- want
            if not (isNull port) then port.Tune want
            if opts.Verbose then log 0 ("radio tuned to " + (match want with Some c -> string c | None -> "off"))

    // BSS_INFO BASIC conn_state is the firmware media state: 0 = connected, 1 = disconnected
    let bssConnected (b: BssInfo) = b.Active && b.ConnState = 0 && b.Bssid |> Array.exists (fun x -> x <> 0uy)
    let anyConnected () = fw.Bss |> Array.exists bssConnected
    let connectedBss () = fw.Bss |> Array.filter bssConnected

    let isOwnAddr (a: byte[]) =
        fw.Owns |> Array.exists (fun o -> o.Active && Mac.eq o.Addr a)

    let wcidOf (ta: byte[]) =
        match fw.Wtbl |> Array.tryFind (fun w -> w.Valid && Mac.eq w.Peer ta) with
        | Some w -> uint32 w.WlanIdx
        | None -> Rxd.unknownWcid

    member val Scanning = false with get, set
    member val ScanAddr : byte[] = null with get, set
    /// Frames seen by the radio after the RX filter (scan bookkeeping, STA logic).
    member val OnRxFrame : byte[] -> RxInfo -> unit = (fun _ _ -> ()) with get, set
    /// Every beacon heard on the tuned channel, before RX filtering.
    member val OnBeacon : byte[] -> RxInfo -> unit = (fun _ _ -> ()) with get, set
    /// Firmware offloads that consume a frame before it reaches the host.
    member val RxIntercept : byte[] -> uint32 -> uint32 -> bool = (fun _ _ _ -> false) with get, set
    /// Data-path RX (header translation / hardware decryption): frame, info,
    /// wlan idx, addr type, rxv seq -> Some RX packet, or None for the plain 802.11 RXD.
    member val RxData : byte[] -> RxInfo -> uint32 -> uint32 -> int -> byte[] option = (fun _ _ _ _ _ -> None) with get, set
    /// Frames received while the host interface is suspended (WoWLAN filter).
    member val WowRx : byte[] -> uint32 -> uint32 -> unit = (fun _ _ _ -> ()) with get, set

    /// Beacon content hash without timestamp (body 0..7) and TIM element.
    member _.BeaconCrc(frame: byte[]) =
        let mutable h = 2166136261u
        let mix (b: byte) = h <- (h ^^^ uint32 b) * 16777619u
        for i in 32 .. 35 do if i < frame.Length then mix frame.[i]
        let mutable o = 36
        while o + 2 <= frame.Length do
            let id = int frame.[o]
            let l = int frame.[o + 1]
            if id <> 5 then
                for i in o .. min (frame.Length - 1) (o + 1 + l) do mix frame.[i]
            o <- o + 2 + l
        h
    member _.Port = port
    member _.Tuned = tuned
    member _.OpChannel = opChan
    member _.Alpha2 = alpha2
    member _.DomainSet = domain.Count > 0
    member _.EdcaParams = edca

    /// Channel admitted by the host's channel domain (all, before the first SET_CHAN_DOMAIN).
    member _.Allowed(band: Band, ch: int) =
        domain.Count = 0 || domain.ContainsKey(struct (band, ch))
    /// The regulatory flags of a channel (IEEE80211_CHAN_*: NO_IR bit1, RADAR bit3).
    member _.ChanFlags(band: Band, ch: int) =
        match domain.TryGetValue(struct (band, ch)) with
        | true, r -> r.Flags
        | _ -> 0u
    member _.DomainChannels =
        domain.Values |> Seq.sortBy (fun r -> (int r.Band, r.Number)) |> List.ofSeq

    /// TX power for a channel: the chip maximum capped by the host's SKU limit.
    member _.TxPowerDbm(ch: Channel) =
        let chipMax = if ch.Band = Band.B2G4 then 20 else 19
        match powerLimit.TryGetValue(struct (ch.Band, ch.Number)) with
        | true, half when half < 127 -> min chipMax (half / 2)
        | _ -> chipMax

    member _.Attach(env: Environment) =
        port <- env.AttachDevice(this, mac)
        port.SensitivityDbm <- -94
        retune ()

    member _.Retune() = retune ()

    member _.SetScanChannel(c: Channel option) =
        scanChan <- c
        retune ()

    /// Transmit an MPDU on the currently tuned channel (firmware- or host-originated).
    member _.Transmit(frame: byte[], rate: PhyRate, noAck: bool, attempts: int) : TxResult option =
        match tuned with
        | Some ch when not (isNull port) ->
            txFrames <- txFrames + 1L
            // EDCA channel access: AIFS + mean backoff of the AC (best effort = ACI 0)
            let (cwMin, _, _, aifs) = edca.[0]
            let slot = if ch.Band = Band.B2G4 then 20_000L else 9_000L
            let access = 16_000L + int64 aifs * slot + int64 (cwMin / 2) * slot
            lastTxNs <- clock.NowNs() + access
            Some (port.Transmit(frame, { Rate = rate; PowerDbm = this.TxPowerDbm ch; MaxAttempts = attempts; NoAck = noAck }))
        | _ -> None

    // ------------------------------------------------------------------ RX
    member private _.Admit(frame: byte[]) : bool * uint32 =
        // returns (pass, addrType)
        if frame.Length < 10 then false, 0u
        else
            let fc0 = int frame.[0]
            let ftype = (fc0 >>> 2) &&& 3
            let sub = (fc0 >>> 4) &&& 0xF
            let a1 = frame.[4..9]
            let addrType = if Mac.eq a1 Mac.broadcast then 3u elif Mac.isGroup a1 then 2u else (if isOwnAddr a1 || (not (isNull this.ScanAddr) && Mac.eq a1 this.ScanAddr) then 1u else 0u)
            let otherBss = rxFilter &&& (1u <<< 6) <> 0u
            let control = rxFilter &&& (1u <<< 5) <> 0u
            if ftype = 1 then (control || addrType = 1u), addrType
            elif frame.Length < 24 then false, addrType
            else
                let a2 = frame.[10..15]
                let a3 = frame.[16..21]
                let ourBss (b: BssInfo) = Mac.eq b.Bssid a2 || Mac.eq b.Bssid a3
                let conn = connectedBss ()
                let fromOurBss = conn |> Array.exists ourBss
                if ftype = 0 then
                    match sub with
                    | 8 | 5 ->   // beacon / probe response
                        // a beacon that bypasses the filter resets its tracking: after a (re)join the
                        // firmware always passes the first beacon of the BSS up
                        let dropOther = rfcrDrop &&& (1u <<< 11) <> 0u      // DROP_OTHER_BEACON
                        if not this.Scanning && conn.Length > 0 && not fromOurBss && dropOther then false, addrType
                        elif this.Scanning || conn.Length = 0 || otherBss then (beaconCrc.Remove(Mac.str a2) |> ignore; true, addrType)
                        elif fromOurBss then
                            // beacon filter offload: the firmware tracks the AP's beacons itself
                            // (passes a beacon up when its contents changed - TSF and TIM aside)
                            let filtered = conn |> Array.exists (fun b -> ourBss b && b.BcnFilter)
                            if sub = 5 || not filtered then ((if not filtered then beaconCrc.Remove(Mac.str a2) |> ignore); true, addrType)
                            else
                                let crc = this.BeaconCrc frame
                                let key = Mac.str a2
                                let changed = (match beaconCrc.TryGetValue key with | true, c -> c <> crc | _ -> true)
                                beaconCrc.[key] <- crc
                                changed, addrType
                        else false, addrType
                    | 4 -> otherBss, addrType      // probe request (STA: dropped)
                    | _ -> (addrType = 1u || (addrType > 1u && (fromOurBss || conn.Length = 0 || otherBss))), addrType
                elif ftype = 2 then
                    if addrType = 1u then true, addrType
                    elif addrType > 1u then (fromOurBss || otherBss), addrType
                    else otherBss, addrType
                else false, addrType

    interface IRadio with
        member _.Name = "mt7922"
        member _.WouldAck(ra) =
            tuned.IsSome &&
            (let a = ra.ToArray()
             isOwnAddr a || (not (isNull this.ScanAddr) && Mac.eq a this.ScanAddr))
        member _.Receive(frame, info) =
            if tuned.IsNone || fw.State <> FwState.Running then rxDropOff <- rxDropOff + 1L
            else
                if frame.Length >= 24 && frame.[0] = 0x80uy then this.OnBeacon frame info
                let pass, addrType = this.Admit frame
                if not pass then rxDropFilter <- rxDropFilter + 1L
                else
                    rxFrames <- rxFrames + 1L
                    this.OnRxFrame frame info
                    let ta = if frame.Length >= 16 then frame.[10..15] else Array.zeroCreate 6
                    let wcid = wcidOf ta
                    if not (this.RxIntercept frame wcid addrType) then
                        let isBeacon = frame.[0] = 0x80uy
                        rxvSeq <- (rxvSeq + 1) &&& 0xFF
                        let tid =
                            if (int frame.[0] &&& 0x8c) = 0x88 && frame.Length >= 26 then int frame.[24] &&& 0xF else 0
                        if fw.HifSuspended then
                            // WoWLAN: the host interface sleeps; the firmware matches wake
                            // triggers and nothing is DMA'd to the host
                            rxWow <- rxWow + 1L
                            this.WowRx frame wcid addrType
                        else
                            match this.RxData frame info wcid addrType rxvSeq with
                            | Some pkt when pkt.Length = 0 -> rxDropFilter <- rxDropFilter + 1L   // dropped by the data path (MIC failure)
                            | Some pkt -> wfdma.PushRx(Regs.rxRingData, pkt)
                            | None ->
                                let pkt = Rxd.build frame info wcid addrType rxvSeq 0u 0u None tid isBeacon
                                wfdma.PushRx(Regs.rxRingData, pkt)

    // ------------------------------------------------------------------ commands
    member _.OnCe(c: McuCmd) : bool =
        let p = c.Payload
        match c.Cid with
        | 0x0f ->   // SET_CHAN_DOMAIN {alpha2[4] bw_2g bw_5g bw_6g pad n_2ch n_5ch n_6ch pad2} + {hw_value le16, pad, flags le32}*
            if p.Length < 12 then (fw.ProtoErr "SET_CHAN_DOMAIN too short"; fw.Reply(c, [||]); true)
            else
                alpha2 <- Text.Encoding.ASCII.GetString(p, 0, 2).TrimEnd('\000')
                domainBw <- [| int p.[4]; int p.[5]; int p.[6] |]
                let n2, n5, n6 = int p.[8], int p.[9], int p.[10]
                if 12 + 8 * (n2 + n5 + n6) > p.Length then fw.ProtoErr ($"SET_CHAN_DOMAIN: {n2}+{n5}+{n6} channels in {p.Length} bytes")
                else
                    domain.Clear()
                    for i in 0 .. n2 + n5 + n6 - 1 do
                        let o = 12 + 8 * i
                        let band = if i < n2 then Band.B2G4 elif i < n2 + n5 then Band.B5G else Band.B6G
                        let ch = int (Le.u16 p o)
                        domain.[struct (band, ch)] <- { Band = band; Number = ch; Flags = Le.u32 p (o + 4) }
                    let noIr = domain.Values |> Seq.filter (fun r -> r.Flags &&& 2u <> 0u) |> Seq.length
                    log 0 ($"channel domain '{alpha2}': {n2} x 2.4G, {n5} x 5G, {n6} x 6G ({noIr} no-IR)")
                    retune ()
                fw.Reply(c, [||]); true
        | 0x5d ->   // SET_RATE_TX_POWER: tlv hdr (44) + {channel, pwr_limit[161]} * n_chan
            if p.Length < 44 then (fw.ProtoErr "SET_RATE_TX_POWER too short"; fw.Reply(c, [||]); true)
            else
                let n = int p.[4]
                let band = bandOf (int p.[5])
                let sku = if n > 0 then (p.Length - 44) / n else 0
                if n = 0 || sku < 13 || 44 + n * sku <> p.Length then
                    fw.ProtoErr ($"SET_RATE_TX_POWER: {n} channels in {p.Length} bytes")
                else
                    for i in 0 .. n - 1 do
                        let o = 44 + i * sku
                        let ch = int p.[o]
                        // pwr_limit: cck[4] then ofdm[8]: use OFDM 6M (index 4)
                        let ofdm = int (sbyte p.[o + 1 + 4])
                        powerLimit.[struct (band, ch)] <- ofdm
                    if opts.Verbose then log 0 ($"tx power limits: {n} channels of {band} (alpha2 {Text.Encoding.ASCII.GetString(p, 8, 2)})")
                fw.Reply(c, [||]); true
        | 0x0a ->   // SET_RX_FILTER {rsv[4], mode, rsv2[3], fif le32, bit_map le32, bit_op}
            if p.Length < 17 then fw.ProtoErr "SET_RX_FILTER too short"
            else
                let mode = int p.[4]
                if mode = 1 then rxFilter <- Le.u32 p 8
                elif mode = 2 then
                    // bitmap update of the RMAC RFCR drop bits: bit_op BIT(0) set, BIT(1) clear
                    let bitMap = Le.u32 p 12
                    match int p.[16] with
                    | 1 -> rfcrDrop <- rfcrDrop ||| bitMap
                    | 2 -> rfcrDrop <- rfcrDrop &&& ~~~bitMap
                    | 0 -> ()                                  // fif 0 with no bitmap op: nothing to change
                    | op -> fw.ProtoErr ($"SET_RX_FILTER bit_op {op}")
                else fw.ProtoErr ($"SET_RX_FILTER mode {mode}")
                log 0 ($"rx filter fif 0x{rxFilter:x} (fcsfail={rxFilter &&& 4u <> 0u} control={rxFilter &&& 32u <> 0u} other_bss={rxFilter &&& 64u <> 0u}) rfcr_drop 0x{rfcrDrop:x}")
            fw.Reply(c, [||]); true
        | 0x1d ->   // SET_EDCA_PARMS {cw_min, cw_max, txop, aifs le16, guardtime, acm} * 4 + bss_idx qos wmm_idx pad
            if p.Length < 44 then fw.ProtoErr "SET_EDCA_PARMS too short"
            else
                for aci in 0 .. 3 do
                    let o = aci * 10
                    edca.[aci] <- (int (Le.u16 p o), int (Le.u16 p (o + 2)), int (Le.u16 p (o + 4)), int (Le.u16 p (o + 6)))
                if opts.Verbose then log 0 ("EDCA bss " + string p.[40] + " qos " + string p.[41] + ": " + String.Join(" ", edca |> Array.mapi (fun i (cmin, cmax, txop, aifs) -> $"ac{i} cw {cmin}-{cmax} aifs {aifs} txop {txop}")))
            fw.Reply(c, [||]); true
        | 0xb0 ->   // SET_MU_EDCA_PARMS {ver, pad, len le16, bss_idx, qos, wmm_idx, pad, {cw_min, cw_max, aifsn, acm, timer, pad[3]} * 4, pad[32]}
            if p.Length < 40 then fw.ProtoErr "SET_MU_EDCA_PARMS too short"
            else
                for aci in 0 .. 3 do
                    let o = 8 + aci * 8
                    if p.[o] > 15uy || p.[o + 1] > 15uy then lint ($"MU EDCA ac{aci}: ECW {p.[o]}/{p.[o + 1]} out of range (4-bit exponents)")
                    muEdca.[aci] <- (int p.[o], int p.[o + 1], int p.[o + 2], int p.[o + 4])
                muEdcaSets <- muEdcaSets + 1
                if opts.Verbose then
                    let acs = String.Join(" ", muEdca |> Array.mapi (fun i (emin, emax, aifsn, tmr) -> $"ac{i} ecw {emin}-{emax} aifsn {aifsn} timer {tmr * 8} TU"))
                    log 0 ($"MU EDCA bss {p.[4]} qos {p.[5]} wmm {p.[6]}: {acs} (applies after a Trigger frame; none in this environment)")
            fw.Reply(c, [||]); true
        | _ -> false

    member _.OnExt(c: McuCmd) : bool =
        let p = c.Payload
        match c.ExtCid with
        | 0x4e | 0x08 ->   // SET_RX_PATH / CHANNEL_SWITCH {control_ch center_ch bw tx_streams rx_streams switch_reason band_idx center_ch2 cac_case(2) channel_band ...}
            if p.Length < 12 then fw.ProtoErr "channel set too short"
            else
                let band = bandOfNl (int p.[10])
                let ctl, center, bw = int p.[0], int p.[1], int p.[2]
                if not (this.Allowed(band, ctl)) then
                    // mac80211's idle default chandef can be a disabled channel; the radio just parks there
                    log 0 ($"channel {band}/{ctl} is outside the channel domain (radio parked, no TX)")
                let w = widthOf bw
                let ok = match band with Band.B2G4 -> w <= 40 | _ -> true
                if not ok then fw.ProtoErr ($"{w} MHz on 2.4 GHz channel {ctl}")
                opChan <- Some (mkChan band ctl center w)
                log 0 ($"""{(if c.ExtCid = 0x4e then "SET_RX_PATH" else "CHANNEL_SWITCH")} -> {band}/{ctl} center {center} {w} MHz reason {p.[5]}""")
                retune ()
            fw.Reply(c, [||]); true
        | _ -> false

    member _.OnUni(c: McuCmd) : bool =
        let p = c.Payload
        match c.Cid with
        | 0x27 ->   // ROC
            for (tag, o, len) in Mcu.tlvs p 4 do
                match tag with
                | 0 when len >= 24 ->   // ACQUIRE
                    let bssIdx, token, ctl = int p.[o + 4], int p.[o + 5], int p.[o + 6]
                    let band = bandOf (int p.[o + 8])
                    let reqType = int p.[o + 15]
                    let interval = int (Le.u32 p (o + 16))
                    if not (this.Allowed(band, ctl)) then lint ($"ROC on {band}/{ctl} outside the channel domain")
                    rocChan <- Some (mkChan band ctl 0 20)
                    rocToken <- token
                    retune ()
                    log 0 ($"ROC acquire bss {bssIdx} token {token} {band}/{ctl} type {reqType} {interval} ms")
                    // grant once the radio is on the channel
                    let g = LeWriter()
                    g.Zero 4
                    g.U16 0; g.U16 20
                    g.U8 bssIdx; g.U8 token; g.U8 0; g.U8 ctl; g.U8 0; g.U8 (int p.[o + 8]); g.U8 0
                    g.U8 ctl; g.U8 0; g.U8 reqType; g.U8 0; g.U8 0
                    g.U32 (uint32 interval)
                    let ev = Mcu.event Mcu.UNI_EV_ROC 0 0 Mcu.UNI_OPT_UNSOLICITED (g.ToArray())
                    fw.EmitAt(200_000L, ev)
                    if not (isNull rocTimer) then rocTimer.Dispose()
                    // the firmware gives the channel back when the interval is over
                    rocTimer <- clock.Schedule(clock.NowNs() + int64 (interval + 20) * 1_000_000L, fun () ->
                        rocTimer <- null
                        if rocToken = token then (rocChan <- None; retune ()))
                | 1 when len >= 8 ->    // ABORT
                    let token = int p.[o + 5]
                    if token <> rocToken then log 1 ($"ROC abort token {token} (current {rocToken})")
                    rocChan <- None
                    if not (isNull rocTimer) then (rocTimer.Dispose(); rocTimer <- null)
                    retune ()
                    if opts.Verbose then log 0 ($"ROC abort token {token}")
                | _ -> log 1 ($"UNI ROC: unknown tag {tag} len {len}")
            fw.Reply(c, [||]); true
        | _ -> false

    member _.Reset() =
        if not (isNull rocTimer) then (rocTimer.Dispose(); rocTimer <- null)
        rocToken <- 0
        opChan <- None; rocChan <- None; scanChan <- None
        domain.Clear(); powerLimit.Clear(); rxFilter <- 0u; rfcrDrop <- 0u; beaconCrc.Clear()
        for i in 0 .. 3 do (edca.[i] <- (15, 1023, 0, 2); muEdca.[i] <- (0, 0, 0, 0))
        this.Scanning <- false
        retune ()

    member _.Summary() =
        "radio tuned=" + (match tuned with Some c -> string c | None -> "off") + $" domain='{alpha2}'/{domain.Count}ch rx={rxFrames} rx_filtered={rxDropFilter} rx_wow={rxWow} mu_edca_sets={muEdcaSets} rx_off={rxDropOff} tx={txFrames}"
