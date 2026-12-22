/// LMAC data path: STA_REC_UPDATE -> WTBL, the TX path from WFDMA TX ring 0
/// (TXD + hw TXP with host buffer pointers, 802.3 -> 802.11 header
/// translation, sequence numbers, firmware rate adaptation, transmission on
/// the air, TXS + TX-free reporting on RX ring 2) and the RX side (802.11 ->
/// 802.3 header translation into the RXD with group 4).
namespace FakeWifi.Mt7922

open System
open System.Collections.Generic
open FakeWifi.Air

type PeerStats =
    { mutable RssiDbm: int
      mutable LastRxNs: int64
      mutable TxRate: PhyRate
      mutable TxOk: int64
      mutable TxFail: int64
      mutable Retries: int64 }

type DataPath(opts: MtOptions, clock: IDeviceClock, wfdma: Wfdma, dma: IDmaPort, fw: Firmware, radio: Radio,
              log: int -> string -> unit, lint: string -> unit) =
    let peers = Dictionary<int, PeerStats>()
    let peerNss = Dictionary<int, int>()
    let connType = Dictionary<int, uint32>()
    // hardware keys: (wlan idx, key id) -> (MCU cipher, key); TX key id and PN per entry
    let keys = Dictionary<struct (int * int), int * byte[]>()
    let txKeyId = Dictionary<int, int>()
    let txPn = Dictionary<struct (int * int), uint64>()
    let mutable rxDecrypted = 0L
    let mutable rxMicErr = 0L
    let mutable rxDecMgmt = 0L
    let mutable txEncrypted = 0L
    let mutable onActivity : bool -> unit = ignore
    let mutable traceLeft = 60
    let trace (msg: unit -> string) =
        if opts.Verbose && traceLeft > 0 then
            traceLeft <- traceLeft - 1
            log 0 (msg ())
    let describe (f: byte[]) =
        if f.Length < 24 then $"{f.Length}B"
        else
            let hl = Rxd.hdrLenOf f
            let et = if f.Length >= hl + 8 && (int f.[1] &&& 0x40) = 0 then $" et 0x{(int f.[hl + 6] <<< 8) ||| int f.[hl + 7]:x4}" else ""
            $"fc 0x{Le.u16 f 0:x4} a1 {Le.mac f 4} a2 {Le.mac f 10} a3 {Le.mac f 16}{et} {f.Length}B"

    /// MCU cipher id -> RXD sec mode (MT_CIPHER_*)
    let secModeOf (c: int) = match c with 5 -> 4u | 6 -> 10u | 7 -> 11u | 8 -> 12u | 4 -> 2u | 1 -> 1u | 2 -> 5u | _ -> 0u
    let cipherName (c: int) = match c with 5 -> "CCMP" | 6 -> "CCMP-256" | 7 -> "GCMP" | 8 -> "GCMP-256" | 4 -> "TKIP" | 10 -> "BIP-CMAC-128" | _ -> $"cipher{c}"
    let seal (cipher: int) (hdr: byte[]) (plain: byte[]) (key: byte[]) (pn: uint64) (kid: int) =
        match cipher with
        | 5 | 6 -> Some (Ccmp.encrypt hdr plain key pn kid)
        | 7 | 8 -> Some (Gcmp.encrypt hdr plain key pn kid)
        | _ -> None
    let openBody (cipher: int) (hdr: byte[]) (body: byte[]) (key: byte[]) =
        match cipher with
        | 5 | 6 -> Some (Ccmp.decrypt hdr body key)
        | 7 | 8 -> Some (Gcmp.decrypt hdr body key)
        | _ -> None
    let txSeq = Array.zeroCreate<int> 17
    let mutable txPkts = 0L
    let mutable txBad = 0L
    let mutable rxTrans = 0L
    let mutable txs = 0L
    let mutable frees = 0L

    let peer (idx: int) =
        match peers.TryGetValue idx with
        | true, p -> p
        | _ ->
            let p = { RssiDbm = -70; LastRxNs = 0L; TxRate = Legacy 6000; TxOk = 0L; TxFail = 0L; Retries = 0L }
            peers.[idx] <- p
            p

    let wtblByIdx (i: int) = if i >= 0 && i < fw.Wtbl.Length then Some fw.Wtbl.[i] else None

    // ------------------------------------------------------------------ rates
    /// TXD6 / TXS rate value: idx 5:0, mode 9:6, nss 12:10
    let rateStr (r: PhyRate) =
        match r with
        | Legacy k -> $"{k / 1000}M"
        | Ht (m, bw, sgi) -> $"HT-MCS{m}/{bw}" + (if sgi then "/sgi" else "")
        | Vht (m, n, bw, sgi) -> $"VHT-MCS{m}x{n}/{bw}" + (if sgi then "/sgi" else "")
        | He (m, n, bw, gi) -> $"HE-MCS{m}x{n}/{bw}/gi{gi}"
    let rateVal (r: PhyRate) =
        let mode, idx, nsts, _, _ = Rxd.rateFields r
        (idx &&& 0x3fu) ||| (mode <<< 6) ||| (nsts <<< 10)

    let ofRateVal (v: uint32) (band: Band) (bw: int) =
        let idx = int (v &&& 0x3fu)
        let mode = int ((v >>> 6) &&& 0xfu)
        let nss = int ((v >>> 10) &&& 7u) + 1
        match mode with
        | 0 -> Legacy (match idx &&& 3 with 0 -> 1000 | 1 -> 2000 | 2 -> 5500 | _ -> 11000)
        | 1 ->
            Legacy (match idx with
                    | 0xb -> 6000 | 0xf -> 9000 | 0xa -> 12000 | 0xe -> 18000
                    | 0x9 -> 24000 | 0xd -> 36000 | 0x8 -> 48000 | _ -> 54000)
        | 2 | 3 -> Ht (idx, bw, false)
        | 4 -> Vht (idx, nss, bw, false)
        | _ -> He (idx, nss, bw, 1)

    /// Firmware rate adaptation: the best MCS the link SNR sustains (about 3 dB
    /// per HE MCS step, 2 streams from 20 dB), within the peer's capabilities.
    let adapt (w: Wtbl) (p: PeerStats) (ch: Channel) (bw: int) =
        let snr = p.RssiDbm + 95
        let heTbl = [| 3; 6; 9; 12; 16; 19; 22; 25; 28; 31; 34; 37 |]
        let mcsFor (tbl: int[]) = (tbl |> Array.filter (fun t -> snr >= t) |> Array.length) - 1
        let maxNss = match peerNss.TryGetValue w.WlanIdx with | true, n -> n | _ -> 2
        let nss = min maxNss (if snr >= 20 then 2 else 1)
        if w.He then
            let m = mcsFor heTbl
            if m < 0 then (if ch.Band = Band.B2G4 then Legacy 1000 else Legacy 6000) else He (m, nss, bw, 1)
        elif w.Vht && ch.Band <> Band.B2G4 then
            let m = min 9 (mcsFor heTbl)
            if m < 0 then Legacy 6000 else Vht (m, nss, bw, false)
        elif w.Ht then
            let m = min 7 (mcsFor heTbl)
            if m < 0 then (if ch.Band = Band.B2G4 then Legacy 1000 else Legacy 6000) else Ht (m + 8 * (nss - 1), min bw 40, false)
        else
            let lg = [| 6000; 9000; 12000; 18000; 24000; 36000; 48000; 54000 |]
            Legacy lg.[max 0 (min 7 (mcsFor [| 2; 4; 6; 9; 12; 16; 20; 22 |]))]

    let bwOfBss (bssIdx: int) =
        if bssIdx < fw.Bss.Length then
            match fw.Bss.[bssIdx].Bw with 1 -> 40 | 2 -> 80 | 3 | 4 -> 160 | _ -> 20
        else 20

    // ------------------------------------------------------------------ reports
    let pushTxs (wcid: int) (pid: int) (acked: bool) (rate: PhyRate) (tid: int) (seq: int) (attempts: int) (fixedRate: bool) (powerDbm: int) (bw: int) =
        let b = Array.zeroCreate<byte> (8 + 32)
        Le.w32 b 0 (uint32 b.Length ||| (0u <<< 27))          // PKT_TYPE_TXS
        let bwc = Rxd.bwCode bw
        let t0 =
            rateVal rate ||| (1u <<< 15)
            ||| (if acked then 0u else 1u <<< 16)
            ||| (uint32 (tid &&& 7) <<< 26) ||| (bwc <<< 29) ||| (if fixedRate then 1u <<< 31 else 0u)
        Le.w32 b 8 t0
        Le.w32 b 12 ((uint32 (seq &&& 0xFFF) <<< 20) ||| uint32 (powerDbm * 2 &&& 0xFF))
        Le.w32 b 16 ((uint32 (wcid &&& 0x3ff) <<< 16) ||| (uint32 (min 7 (attempts - 1)) <<< 27))
        Le.w32 b 20 (uint32 (pid &&& 0xFF) <<< 24)
        Le.w32 b 24 (uint32 (clock.NowNs() / 1000L))
        txs <- txs + 1L
        wfdma.PushRx(Regs.rxRingData, b)

    let pushFree (wcid: int) (token: int) (ok: bool) (attempts: int) =
        // tx_free: {rx_byte_cnt, ctrl (MSDU_CNT 9:0) | pkt type} {txd} then {PAIR | wlan} {msdu id | status | count}
        let b = Array.zeroCreate<byte> 16
        Le.w32 b 0 (uint32 b.Length ||| (1u <<< 16) ||| (6u <<< 27))
        Le.w32 b 4 0u
        Le.w32 b 8 ((1u <<< 31) ||| (uint32 (wcid &&& 0x3ff) <<< 14))
        Le.w32 b 12 ((uint32 (token &&& 0x7fff) <<< 16) ||| (if ok then 0u else 1u <<< 13) ||| uint32 (max 1 attempts &&& 0x1fff))
        frees <- frees + 1L
        wfdma.PushRx(Regs.rxRingData, b)

    // ------------------------------------------------------------------ STA_REC
    let staRec (c: McuCmd) =
        let p = c.Payload
        if p.Length < 8 then
            fw.ProtoErr "STA_REC_UPDATE too short"
            fw.Reply(c, [||])
        else
            let bssIdx = int p.[0]
            let idx = int p.[1] ||| (int p.[6] <<< 8)
            match wtblByIdx idx with
            | None ->
                fw.ProtoErr ($"STA_REC_UPDATE wlan_idx {idx} beyond the WTBL")
                fw.Reply(c, [||])
            | Some w ->
                w.BssIdx <- bssIdx
                let mutable keyFailed = false
                for (tag, o, len) in Mcu.tlvs p 8 do
                    match tag with
                    | 0 when len >= 20 ->      // BASIC
                        let ct = Le.u32 p (o + 4)
                        connType.[idx] <- ct
                        w.ConnState <- int p.[o + 8]
                        w.QoS <- p.[o + 9] <> 0uy
                        w.Aid <- int (Le.u16 p (o + 10))
                        w.Peer <- Le.sub p (o + 12) 6
                        w.Valid <- w.ConnState <> 0
                        if not w.Valid then
                            w.Ht <- false; w.Vht <- false; w.He <- false
                            w.HdrTrans <- false; w.HdrTransToDs <- false; w.HdrTransFromDs <- false
                            w.Authorized <- false
                            peers.Remove idx |> ignore
                            peerNss.Remove idx |> ignore
                        log 0 ($"STA_REC wcid {idx} bss {bssIdx} conn_type 0x{ct:x} state {w.ConnState} qos {w.QoS} aid {w.Aid} peer {Le.mac w.Peer 0}")
                    | 1 when len >= 16 ->      // RA {legacy, rx_mcs_bitmask[10]}: the peer's RX MCS set
                        peerNss.[idx] <- (if p.[o + 7] <> 0uy then 2 else 1)
                    | 9 -> w.Ht <- true        // HT
                    | 10 -> w.Vht <- true      // VHT
                    | 14 -> w.He <- true       // HE
                    | 7 when len >= 9 ->       // STATE {flags le32, state, vht_opmode, action}
                        w.Authorized <- p.[o + 8] >= 2uy
                        if opts.Verbose then log 0 ($"STA_REC wcid {idx} state {p.[o + 8]}")
                    | 13 when len >= 12 ->     // WTBL: wtbl_req_hdr + nested WTBL tlvs
                        for (wt, wo, wl) in Mcu.tlvs (p.[.. o + len - 1]) (o + 12) do
                            match wt with
                            | 0 when wl >= 16 ->   // GENERIC
                                w.Peer <- Le.sub p (wo + 4) 6
                                w.QoS <- p.[wo + 13] <> 0uy
                            | 6 when wl >= 7 ->    // HDR_TRANS {to_ds, from_ds, no_rx_trans}
                                w.HdrTransToDs <- p.[wo + 4] <> 0uy
                                w.HdrTransFromDs <- p.[wo + 5] <> 0uy
                                w.HdrTrans <- p.[wo + 6] = 0uy
                            | 2 when wl >= 5 -> w.Ht <- w.Ht || p.[wo + 4] <> 0uy
                            | 1 | 3 | 5 | 7 | 8 | 13 | 15 | 16 -> ()
                            | _ -> log 1 ($"STA_REC WTBL: unknown tag {wt} len {wl}")
                    | 2 | 3 | 4 | 5 | 6 | 8 | 11 | 15 | 16 | 18 | 19 | 20 | 0x15 | 0x17 | 0x19 -> ()
                    | 17 when len >= 8 ->      // KEY_V2 {add (0 SET_KEY, 1 DISABLE_KEY), n_cipher, rsv[2], sec_key[2]}
                        let cmd = int p.[o + 4]
                        let n = int p.[o + 5]
                        if cmd = 1 then
                            for k in List.ofSeq keys.Keys do
                                let struct (wi, _) = k
                                if wi = idx then (keys.Remove k |> ignore; txPn.Remove k |> ignore)
                            txKeyId.Remove idx |> ignore
                            log 0 ($"STA_REC wcid {idx}: keys removed")
                        elif not keyFailed && fw.TakeFailKeyCmd() then
                            keyFailed <- true
                            log 0 ($"fault-inject: rejecting STA_REC_UPDATE KEY_V2 wcid {idx} (status 1) ({fw.FailKeyCmdCount} remaining)")
                        elif not keyFailed then
                            for i in 0 .. n - 1 do
                                let ko = o + 8 + 36 * i
                                if ko + 36 <= o + len then
                                    let cipher, kid, klen = int p.[ko], int p.[ko + 2], int p.[ko + 3]
                                    if klen > 32 then fw.ProtoErr ($"key length {klen}")
                                    elif cipher = 10 then
                                        // BIP: mac80211 generates/validates the MMIE (GENERATE_MMIE); nothing in hardware
                                        log 0 ($"STA_REC wcid {idx}: IGTK (BIP-CMAC-128) noted")
                                    else
                                        keys.[struct (idx, kid)] <- (cipher, Le.sub p (ko + 4) klen)
                                        txPn.[struct (idx, kid)] <- 0UL
                                        txKeyId.[idx] <- kid
                                        if secModeOf cipher = 0u || cipher = 4 then
                                            lint ($"key {cipherName cipher} installed: not supported by the model's crypto engine")
                                        log 0 ($"STA_REC wcid {idx}: {cipherName cipher} key id {kid} ({klen * 8} bit)")
                    | 12 | 0x27 -> log 1 ($"STA_REC wcid {idx}: key tlv {tag} not used by mt7921")
                    | _ -> log 1 ($"STA_REC_UPDATE: unknown tag {tag} len {len}")
                if keyFailed then fw.ReplyStatus(c, 1)
                else fw.Reply(c, [||])

    // ------------------------------------------------------------------ TX
    let gather (txp: byte[]) (o: int) : byte[] option =
        // hw TXP: msdu_id[4] le16, then ptr[2] {buf0 le32, len0 le16, len1 le16, buf1 le32}
        let parts = List<byte[]>()
        let mutable ok = true
        let mutable last = false
        let mutable i = 0
        while ok && not last && i < 4 do
            let po = o + 8 + 12 * (i / 2)
            let addr, lenField =
                if i % 2 = 0 then Le.u32 txp po, int (Le.u16 txp (po + 4))
                else Le.u32 txp (po + 8), int (Le.u16 txp (po + 6))
            let len = lenField &&& 0xFFF
            last <- lenField &&& 0x8000 <> 0
            if len > 0 then
                let b = Array.zeroCreate<byte> len
                if dma.Read(uint64 addr, b, 0, len) then parts.Add b
                else ok <- false
            elif not last then
                ok <- false
            i <- i + 1
        if ok && last then Some (Array.concat parts) else None

    let transmit (txd: byte[]) =
        let d0 = Le.u32 txd 0
        let d1 = Le.u32 txd 4
        let d2 = Le.u32 txd 8
        let d3 = Le.u32 txd 12
        let d5 = Le.u32 txd 20
        let d6 = Le.u32 txd 24
        let txBytes = int (d0 &&& 0xFFFFu)
        let pktFmt = int ((d0 >>> 23) &&& 3u)
        let wcid = int (d1 &&& 0x3ffu)
        let hdrFmt = int ((d1 >>> 16) &&& 3u)
        let tid = int ((d1 >>> 20) &&& 7u)
        let omac = int ((d1 >>> 24) &&& 0x3fu)
        let fixRate = d2 &&& (1u <<< 31) <> 0u
        let noAck = d3 &&& 1u <> 0u
        let protect = d3 &&& 2u <> 0u
        let remTx = int ((d3 >>> 11) &&& 0x1fu)
        let pid = int (d5 &&& 0xFFu)
        let wantTxs = d5 &&& (1u <<< 10) <> 0u
        let token = int (Le.u16 txd 32) &&& 0x7FFF
        let tokenValid = Le.u16 txd 32 &&& 0x8000u <> 0u
        if pktFmt <> 0 then (txBad <- txBad + 1L; fw.ProtoErr ($"data TXD PKT_FMT {pktFmt} (expected CT)"))
        elif not tokenValid then (txBad <- txBad + 1L; fw.ProtoErr "hw TXP msdu_id[0] without MT_MSDU_ID_VALID")
        else
            match gather txd 32 with
            | None ->
                txBad <- txBad + 1L
                fw.ProtoErr ($"TXP buffers of token {token} unreadable or without LAST")
                pushFree wcid token false 1
            | Some payload ->
                if payload.Length + 32 <> txBytes then
                    lint ($"TXD0.TX_BYTES {txBytes} but TXP buffers hold {payload.Length} + 32")
                let w = wtblByIdx wcid
                let ownAddr =
                    if omac < fw.Owns.Length && fw.Owns.[omac].Active then fw.Owns.[omac].Addr
                    else match fw.Owns |> Array.tryFind (fun o -> o.Active) with Some o -> o.Addr | None -> Array.zeroCreate 6
                // 802.3 frames: the hardware builds the 802.11 header from the WTBL
                let frame =
                    if hdrFmt = 0 then
                        match w with
                        | Some wt when wt.Valid && payload.Length >= 14 ->
                            let q = if wt.QoS then Some tid else None
                            let t = if wt.QoS then tid else 16
                            txSeq.[t] <- (txSeq.[t] + 1) &&& 0xFFF
                            let eth = Array.copy payload
                            Buffer.BlockCopy(ownAddr, 0, eth, 6, 6)    // SA is the own MAC (no bridging in STA mode)
                            Some (Data.to80211 eth wt.Peer true q txSeq.[t])
                        | _ ->
                            fw.ProtoErr ($"802.3 TX for wcid {wcid} without a valid WTBL entry")
                            None
                    elif hdrFmt = 2 then
                        let f = payload
                        if f.Length >= 24 && (int f.[0] &&& 0x0c) = 0x08 && (int f.[0] &&& 0x80) <> 0 then
                            // QoS data: the hardware assigns the per-TID sequence number
                            txSeq.[tid] <- (txSeq.[tid] + 1) &&& 0xFFF
                            Le.w16 f 22 (uint32 (txSeq.[tid] <<< 4) ||| (Le.u16 f 22 &&& 0xFu))
                        Some f
                    else
                        fw.ProtoErr ($"TXD1.HDR_FORMAT {hdrFmt}")
                        None
                match frame with
                | None -> pushFree wcid token false 1
                | Some f ->
                    if not (f.Length >= 1 && (int f.[0] &&& 0x0c) = 0) then onActivity true
                    let f =
                        if not protect then f
                        else
                            match txKeyId.TryGetValue wcid with
                            | true, kid when keys.ContainsKey(struct (wcid, kid)) ->
                                let cipher, key = keys.[struct (wcid, kid)]
                                let hl = Rxd.hdrLenOf f
                                let hdr = f.[.. hl - 1]
                                hdr.[1] <- hdr.[1] ||| 0x40uy
                                let pn = txPn.[struct (wcid, kid)] + 1UL
                                txPn.[struct (wcid, kid)] <- pn
                                match seal cipher hdr f.[hl ..] key pn kid with
                                | Some body -> txEncrypted <- txEncrypted + 1L; Array.append hdr body
                                | None -> lint ($"TX with {cipherName cipher}: not modelled, sent in the clear"); f
                            | _ ->
                                lint ($"PROTECT_FRAME TX for wcid {wcid} without a key: sent in the clear")
                                f
                    let ch = match radio.Tuned with Some c -> c | None -> Channel.make Band.B2G4 1
                    let bssIdx = match w with Some wt -> wt.BssIdx | None -> 0
                    let bw = bwOfBss bssIdx
                    let p = peer wcid
                    let rate =
                        if fixRate then ofRateVal ((d6 >>> 16) &&& 0x3fffu) ch.Band 20
                        else match w with
                             | Some wt when wt.Valid -> adapt wt p ch bw
                             | _ -> if ch.Band = Band.B2G4 then Legacy 1000 else Legacy 6000
                    let group = f.Length >= 10 && f.[4] &&& 1uy = 1uy
                    let attempts = if remTx = 0 then 15 else remTx
                    txPkts <- txPkts + 1L
                    let seq = if f.Length >= 24 then int (Le.u16 f 22 >>> 4) else 0
                    match radio.Transmit(f, rate, noAck || group, attempts) with
                    | Some r ->
                        trace (fun () -> $"tx wcid {wcid} fmt {hdrFmt} {describe f} rate {rateStr rate} acked {r.Acked} x{r.Attempts}")
                        let ok = r.Acked || noAck || group
                        if ok then p.TxOk <- p.TxOk + 1L else p.TxFail <- p.TxFail + 1L
                        p.Retries <- p.Retries + int64 (r.Attempts - 1)
                        p.TxRate <- rate
                        let power = radio.TxPowerDbm ch
                        clock.Schedule(max (clock.NowNs() + 20_000L) r.DoneNs, fun () ->
                            if wantTxs && pid > 0 then pushTxs wcid pid r.Acked rate tid seq r.Attempts fixRate power (if fixRate then 20 else bw)
                            pushFree wcid token ok r.Attempts) |> ignore
                    | None ->
                        trace (fun () -> $"tx wcid {wcid} {describe f}: radio not on a channel")
                        // radio off / not on a channel: the frame times out in the queue
                        clock.Schedule(clock.NowNs() + 2_000_000L, fun () ->
                            if wantTxs && pid > 0 then pushTxs wcid pid false rate tid seq 1 fixRate 0 20
                            pushFree wcid token false 1) |> ignore

    /// Group-addressed RX key: the GTK lives in the WTBL entry of the transmitting BSS's
    /// broadcast/multicast wcid (BSS_INFO BASIC bmc_wcid; mt7921 STA installs it on
    /// mvif->sta.wcid = that entry), else on a wcid set up as CONNECTION_INFRA_BC.
    let groupKey (frame: byte[]) (kid: int) : (int * byte[]) option =
        let ta = frame.[10..15]
        let viaBss =
            fw.Bss |> Array.tryPick (fun b ->
                if b.Active && b.BmcWlanIdx > 0 && Mac.eq b.Bssid ta then
                    match keys.TryGetValue(struct (b.BmcWlanIdx, kid)) with
                    | true, v -> Some v
                    | _ -> None
                else None)
        match viaBss with
        | Some v -> Some v
        | None ->
            keys |> Seq.tryFind (fun kv ->
                let struct (wi, k) = kv.Key
                k = kid && (match connType.TryGetValue wi with | true, ct -> ct &&& 0x20u <> 0u | _ -> false))
            |> Option.map (fun kv -> kv.Value)

    /// Plaintext of a received frame as the hardware decryptor sees it (WoWLAN pattern / magic
    /// matching in the firmware): Some frame (unprotected as is, protected decrypted with the
    /// protected bit cleared), None when it cannot be decrypted (no key, MIC failure).
    let plainOf (frame: byte[]) (wcid: uint32) (addrType: uint32) : byte[] option =
        let ftype = if frame.Length >= 24 then (int frame.[0] >>> 2) &&& 3 else 1
        let prot = ftype <> 1 && frame.Length >= 24 && (int frame.[1] &&& 0x40) <> 0
        if not prot then Some frame
        else
            let hl = Rxd.hdrLenOf frame
            if frame.Length < hl + 8 then None
            else
                let kid = int (frame.[hl + 3] >>> 6) &&& 3
                let entry =
                    if addrType >= 2u then
                        groupKey frame kid
                    else
                        match keys.TryGetValue(struct (int wcid, kid)) with
                        | true, v -> Some v
                        | _ -> None
                match entry with
                | None -> None
                | Some (cipher, key) ->
                    match openBody cipher frame.[.. hl - 1] frame.[hl ..] key with
                    | Some (true, _, pt) ->
                        let h = frame.[.. hl - 1]
                        h.[1] <- h.[1] &&& 0xBFuy
                        Some (Array.append h pt)
                    | _ -> None

    // ------------------------------------------------------------------ RX
    // Header translation (WTBL HDR_TRANS) applies to individually addressed data only: the host
    // reports group-addressed frames against the vif's BC wcid, which has no station, and mac80211
    // drops 802.3 RX without one -- group frames come up as 802.11.
    let rxData (frame: byte[]) (info: RxInfo) (wcid: uint32) (addrType: uint32) (rxvSeq: int) : byte[] option =
        if wcid <> Rxd.unknownWcid then
            let p = peer (int wcid)
            p.RssiDbm <- info.RssiDbm
            p.LastRxNs <- info.StartNs
        let ftype = if frame.Length >= 24 then (int frame.[0] >>> 2) &&& 3 else 1
        if ftype = 2 then trace (fun () -> $"rx wcid {wcid} at {addrType} {describe frame}")
        if ftype = 2 && addrType = 1u then onActivity false
        let isData = ftype = 2
        let isNull = isData && (int frame.[0] &&& 0x40) <> 0
        let prot = ftype <> 1 && frame.Length >= 24 && (int frame.[1] &&& 0x40) <> 0
        let hl = if ftype <> 1 then Rxd.hdrLenOf frame else 0
        let tid = if isData && (int frame.[0] &&& 0x80) <> 0 && frame.Length >= 26 then int frame.[24] &&& 0xF else 0
        // hardware decryption
        let dec =
            if not prot || frame.Length < hl + 8 then None
            else
                let kid = int (frame.[hl + 3] >>> 6) &&& 3
                let group = addrType >= 2u
                let entry =
                    if group then
                        groupKey frame kid
                    else
                        match keys.TryGetValue(struct (int wcid, kid)) with
                        | true, v -> Some v
                        | _ -> None
                match entry with
                | None -> None                                   // no key: up undecrypted (cipher mismatch)
                | Some (cipher, key) ->
                    let hdr = frame.[.. hl - 1]
                    match openBody cipher hdr frame.[hl ..] key with
                    | Some (true, pn, pt) -> Some (cipher, kid, pn, pt)
                    | Some (false, _, _) ->
                        rxMicErr <- rxMicErr + 1L
                        if opts.Verbose then log 1 ($"RX MIC failure from wcid {wcid} key id {kid}")
                        Some (-1, kid, 0UL, [||])
                    | None -> None
        match dec with
        | Some (-1, _, _, _) -> Some [||]                    // ICV/MIC error: dropped by the hardware
        | Some (cipher, kid, pn, pt) ->
            rxDecrypted <- rxDecrypted + 1L
            if ftype = 0 then rxDecMgmt <- rxDecMgmt + 1L
            let plainFrame = Array.append frame.[.. hl - 1] pt
            let sec = secModeOf cipher
            match wtblByIdx (int wcid) with
            | Some w when isData && not isNull && addrType = 1u && w.Valid && w.HdrTrans && (int frame.[1] &&& 3) = 2 ->
                match Data.to8023 frame hl pt with
                | Some eth ->
                    rxTrans <- rxTrans + 1L
                    Some (Rxd.buildFull frame eth true info wcid addrType rxvSeq sec (uint32 kid) (Some pn) tid false)
                | None -> None
            | _ -> Some (Rxd.buildFull plainFrame plainFrame false info wcid addrType rxvSeq sec (uint32 kid) (Some pn) tid false)
        | None when prot -> None
        | None ->
            match wtblByIdx (int wcid) with
            | Some w when isData && not isNull && addrType = 1u && w.Valid && w.HdrTrans && (int frame.[1] &&& 3) = 2 ->
                match Data.to8023 frame hl frame.[hl ..] with
                | Some eth ->
                    rxTrans <- rxTrans + 1L
                    Some (Rxd.buildFull frame eth true info wcid addrType rxvSeq 0u 0u None tid false)
                | None -> None
            | _ -> None

    member _.OnTx(pkt: byte[]) =
        if pkt.Length < 64 then fw.ProtoErr ($"data TX descriptor of {pkt.Length} bytes (expected TXD+TXP 64)")
        else transmit pkt

    member _.RxData = rxData
    member _.Plain(frame: byte[], wcid: uint32, addrType: uint32) = plainOf frame wcid addrType
    /// Firmware-originated frame (offload responder) to the peer of `wcid`: protected with that
    /// peer's pairwise TX key when one is installed, else returned as is.
    member _.Protect(f: byte[], wcid: uint32) : byte[] =
        let wi = int wcid
        match txKeyId.TryGetValue wi with
        | true, kid when keys.ContainsKey(struct (wi, kid)) ->
            let cipher, key = keys.[struct (wi, kid)]
            let hl = Rxd.hdrLenOf f
            let hdr = f.[.. hl - 1]
            hdr.[1] <- hdr.[1] ||| 0x40uy
            let pn = txPn.[struct (wi, kid)] + 1UL
            txPn.[struct (wi, kid)] <- pn
            match seal cipher hdr f.[hl ..] key pn kid with
            | Some body -> txEncrypted <- txEncrypted + 1L; Array.append hdr body
            | None -> lint ($"firmware TX with {cipherName cipher}: not modelled, sent in the clear"); f
        | _ -> f
    member _.OnActivity with get () = onActivity and set v = onActivity <- v

    member _.OnUni(c: McuCmd) : bool =
        match c.Cid with
        | 0x03 -> staRec c; true
        | _ -> false

    member _.Peer(idx: int) = peer idx
    member _.Reset() =
        peers.Clear(); Array.Clear(txSeq, 0, txSeq.Length)
        keys.Clear(); txKeyId.Clear(); txPn.Clear(); connType.Clear(); peerNss.Clear()
    member _.Summary() =
        $"data tx={txPkts} tx_bad={txBad} tx_enc={txEncrypted} txs={txs} tx_free={frees} rx_8023={rxTrans} rx_dec={rxDecrypted} rx_micerr={rxMicErr} rx_dec_mgmt={rxDecMgmt}"
