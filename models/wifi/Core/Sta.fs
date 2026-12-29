/// The connected-station side of the firmware: PHY/link contexts, stations,
/// keys, session protection, TX queues and the TX path (LMAC encryption,
/// transmission, TX status), and RX of frames addressed to our MAC contexts
/// (hardware decryption, RX descriptors with station / security status).
namespace FakeWifi

open System
open System.Collections.Generic
open FakeWifi.Air

type FwSta =
    { Id: int
      mutable LinkId: int
      mutable Addr: byte[]
      mutable Type: int
      mutable Mfp: bool
      mutable Aid: int
      mutable TxDisabled: bool }

type FwKey =
    { StaMask: uint32
      KeyId: int
      Flags: uint32
      Key: byte[]
      /// TX packet number: with the new TX API (gen2) the driver leaves no IV space
      /// (iwl_mvm_mac_set_key) and the firmware builds the CCMP/GCMP header from
      /// this counter, seeded by SEC_KEY_CMD add.tx_seq
      mutable TxPn: uint64 }

/// TX checksum offload as the firmware performs it (RFC 1071 one's complement).
module Csum =
    let private sum (b: byte[]) (off: int) (len: int) (init: uint32) =
        let mutable acc = init
        let mutable i = 0
        while i + 1 < len do
            acc <- acc + ((uint32 b.[off + i] <<< 8) ||| uint32 b.[off + i + 1]); i <- i + 2
        if i < len then acc <- acc + (uint32 b.[off + i] <<< 8)
        acc
    let private fold (acc: uint32) =
        let mutable a = acc
        while a > 0xFFFFu do a <- (a &&& 0xFFFFu) + (a >>> 16)
        uint16 (~~~a &&& 0xFFFFu)
    let private put (b: byte[]) (o: int) (v: uint16) = b.[o] <- byte (v >>> 8); b.[o + 1] <- byte v
    /// payload starts at the LLC/SNAP header; ipOff = byte offset of the IP header
    let offload (p: byte[]) (ipOff: int) (l3: bool) (l4: bool) =
        if p.Length >= ipOff + 20 then
            let ver = int p.[ipOff] >>> 4
            if ver = 4 then
                let ihl = 4 * (int p.[ipOff] &&& 0xF)
                let total = (int p.[ipOff + 2] <<< 8) ||| int p.[ipOff + 3]
                if l3 then
                    put p (ipOff + 10) 0us
                    put p (ipOff + 10) (fold (sum p ipOff ihl 0u))
                if l4 then
                    let proto = int p.[ipOff + 9]
                    let l4off = ipOff + ihl
                    let l4len = min (total - ihl) (p.Length - l4off)
                    let csOff = if proto = 6 then 16 elif proto = 17 then 6 else -1
                    if csOff >= 0 && l4len >= csOff + 2 then
                        put p (l4off + csOff) 0us
                        let ph = sum p (ipOff + 12) 8 (uint32 proto + uint32 l4len)
                        let c = fold (sum p l4off l4len ph)
                        put p (l4off + csOff) (if proto = 17 && c = 0us then 0xFFFFus else c)
            elif ver = 6 && l4 && p.Length >= ipOff + 40 then
                let proto = int p.[ipOff + 6]
                let l4off = ipOff + 40
                let l4len = min ((int p.[ipOff + 4] <<< 8) ||| int p.[ipOff + 5]) (p.Length - l4off)
                let csOff = if proto = 6 then 16 elif proto = 17 then 6 else -1
                if csOff >= 0 && l4len >= csOff + 2 then
                    put p (l4off + csOff) 0us
                    let ph = sum p (ipOff + 8) 32 (uint32 proto + uint32 l4len)
                    let c = fold (sum p l4off l4len ph)
                    put p (l4off + csOff) (if proto = 17 && c = 0us then 0xFFFFus else c)

module Sta =
    let ok = Mvm.ok

    let register (fw: Firmware) (radio: Radio) =
        let trans = fw.Trans
        let fh = trans.Opts.FhBoot
        let clock = trans.Clock
        let expect (c: HostCmd) (n: int) =
            if c.Data.Length <> n then fw.Error($"{c.Name}: payload {c.Data.Length} bytes, firmware expects {n}")
        let phys = Dictionary<int, Channel>()
        let links = Dictionary<int, int * int * bool>()          // link -> mac, phy, active
        let stas = Dictionary<int, FwSta>()
        // ---------------------------------------------------- beacon-loss monitor
        // per AP station: last beacon / last frame of any kind, beacon interval
        let bcnSeen = Dictionary<int, int64 * int64 * int64>()   // sta -> lastBcn, lastRx, biNs
        let mutable monitor : IDisposable = null
        let mbNotif =
            // MAC_CONF 0xF6 (v5) or LEGACY 0xa2 (v4). CC's unversioned
            // legacy v3 has MAC ID in place of link ID (mac.h).
            let v5 = fw.Ucode.NotifVer(Grp.MAC_CONF, 0xF6, 0)
            let legacy = if fh then 3 else fw.Ucode.NotifVer(Grp.LEGACY, 0xa2, if trans.Opts.Cc then 3 else 0)
            if v5 >= 5 then Some(Grp.MAC_CONF, 0xF6, 5)
            elif legacy = 3 || legacy = 4 then Some(Grp.LEGACY, 0xa2, legacy)
            else None
        let rec tick () =
            monitor <- null
            let now = clock.NowNs()
            let aps = stas.Values |> Seq.filter (fun st -> st.Type = 0 && not (isNull st.Addr)) |> List.ofSeq
            for st in aps do
                match bcnSeen.TryGetValue st.Id with
                | true, (_, _, bi) when radio.Scanning ->
                    // Off-channel dwell cannot provide evidence of a lost AP.
                    bcnSeen.[st.Id] <- (now, now, bi)
                | true, (lastB, lastR, bi) ->
                    let missed = int ((now - lastB) / bi)
                    let sinceRx = int ((now - lastR) / bi)
                    // DERIVED: firmware reports from the 4th consecutive missed beacon
                    // on, once per beacon interval (driver acts at > 8 / >= 19)
                    if missed >= 4 then
                        match mbNotif with
                        | Some(g, c, 5) ->
                            fw.Notify(g, c, LeWriter().U32(uint32 st.LinkId).U32(uint32 sinceRx).U32(uint32 missed).U32(0xFFu).U32(0u).ToArray())
                        | Some(g, c, ver) ->
                            let id =
                                if ver = 3 && not fh then
                                    match links.TryGetValue st.LinkId with
                                    | true, (mac, _, _) -> mac
                                    | _ -> st.LinkId
                                else st.LinkId
                            fw.Notify(g, c, LeWriter().U32(uint32 id).U32(uint32 sinceRx).U32(uint32 missed).U32(uint32 missed).U32(0u).ToArray())
                        | None -> fw.Error("beacon loss: the image lists no missed-beacons notification")
                | _ -> bcnSeen.[st.Id] <- (now, now, 102_400_000L)
            if not aps.IsEmpty then
                let bi = aps |> List.map (fun st -> match bcnSeen.TryGetValue st.Id with | true, (_, _, b) -> b | _ -> 102_400_000L) |> List.min
                monitor <- clock.Schedule(now + bi, tick)
        let ensureMonitor () = if isNull monitor then tick ()
        // firmware RAM state (stations, links, keys, queues) does not survive a stop
        fw.StopHooks.Add(fun () ->
            if not (isNull monitor) then monitor.Dispose(); monitor <- null
            bcnSeen.Clear(); stas.Clear())
        let keys = List<FwKey>()
        let mutable nextQueue = 1
        let txQueueStaMask = Dictionary<int, uint32 * int>()      // queue -> sta mask, tid
        let tlcRate = Dictionary<int, PhyRate>()                   // sta id -> TLC data rate
        fw.StopHooks.Add(fun () -> phys.Clear(); links.Clear(); keys.Clear(); txQueueStaMask.Clear(); tlcRate.Clear())
        let mutable txFrames = 0L
        let mutable txAcked = 0L

        let updateHome () =
            // the receiver sits on the channel of an active link's PHY context
            let ch =
                links.Values |> Seq.tryPick (fun (_, phy, active) ->
                    if active then (match phys.TryGetValue phy with | true, c -> Some c | _ -> None) else None)
            let ch = match ch with Some c -> Some c | None -> (if phys.Count > 0 then Some (Seq.head phys.Values) else None)
            radio.Home <- ch

        // PHY_CONTEXT_CMD v4: id_and_color, action, channel info {channel u32, band, width, ctrl_pos, rsvd} (ULTRA_HB), lmac_id, ...
        fw.On(Grp.LONG, 0x08, fun c ->
            expect c (if fh then 36 else 32)
            let id = int (Le.u32 c.Data 0 &&& 0xFFu)
            match Le.u32 c.Data 4 with
            | 1u | 2u ->
                let chn = if fh then int c.Data.[17] else int (Le.u32 c.Data 8)
                let band = match Le.u8 c.Data (if fh then 16 else 12) with 1 -> Band.B2G4 | 0 -> Band.B5G | _ -> Band.B6G
                let width = match Le.u8 c.Data (if fh then 18 else 13) with 1 -> 40 | 2 -> 80 | 3 -> 160 | _ -> 20
                phys.[id] <- { Channel.make band chn with Width = width }
                updateHome ()
            | 3u -> phys.Remove id |> ignore; updateHome ()
            | a -> fw.Error($"PHY_CONTEXT: action {a}")
            ok)

        // LINK_CONFIG_CMD v2: action, link_id, mac_id, phy_id, local addr, modify_mask, active, ...
        fw.On(Grp.MAC_CONF, 0x09, fun c ->
            expect c 208
            let action = Le.u32 c.Data 0
            let link = int (Le.u32 c.Data 4)
            match action with
            | 1u | 2u ->
                let mac = int (Le.u32 c.Data 8)
                let phy = int (Le.u32 c.Data 12)
                let active = Le.u32 c.Data 28 <> 0u
                let prev = match links.TryGetValue link with | true, l -> Some l | _ -> None
                let modify = Le.u32 c.Data 24
                // modify_mask bit 0 = ACTIVE; on ADD everything is valid
                let act = if action = 1u || modify &&& 1u <> 0u then active else (match prev with Some (_, _, a) -> a | None -> false)
                let phy' = if phy = 0xFF || (action = 2u && phy > 3) then (match prev with Some (_, p, _) -> p | None -> phy) else phy
                links.[link] <- (mac, phy', act)
                updateHome ()
            | 3u -> links.Remove link |> ignore; updateHome ()
            | a -> fw.Error($"LINK_CONFIG: action {a}")
            ok)

        // STA_CONFIG_CMD (v1 layout: sta_id, link_id, peer_mld_address, peer_link_address,
        // station_type, assoc_id, beamform_flags, mfp, ...)
        fw.On(Grp.MAC_CONF, 0x0a, fun c ->
            if c.Data.Length < 40 then fw.Error($"{c.Name}: short payload {c.Data.Length}")
            else
                let id = int (Le.u32 c.Data 0)
                let s =
                    match stas.TryGetValue id with
                    | true, s -> s
                    | _ -> let s = { Id = id; LinkId = 0; Addr = null; Type = 0; Mfp = false; Aid = 0; TxDisabled = false } in stas.[id] <- s; s
                s.LinkId <- int (Le.u32 c.Data 4)
                s.Addr <- c.Data.[16..21]
                s.Type <- int (Le.u32 c.Data 24)
                s.Aid <- int (Le.u32 c.Data 28)
                s.Mfp <- Le.u32 c.Data 36 <> 0u
                // the peer (AP) is our BSS: frames from it are ours
                if s.Type = 0 then
                    bcnSeen.[s.Id] <- (clock.NowNs(), clock.NowNs(), 102_400_000L)
                    ensureMonitor ()
                    match links.TryGetValue s.LinkId with
                    | true, (mac, _, _) ->
                        match radio.Vifs.TryGetValue mac with
                        | true, v -> v.Bssid <- s.Addr
                        | _ -> ()
                    | _ -> ()
            ok)
        // AUX_STA_CMD: sta_id, lmac_id, mac_addr
        fw.On(Grp.MAC_CONF, 0x0b, fun c ->
            expect c 16
            let id = int (Le.u32 c.Data 0)
            stas.[id] <- { Id = id; LinkId = -1; Addr = c.Data.[8..13]; Type = 3; Mfp = false; Aid = 0; TxDisabled = false }
            ok)
        // STA_REMOVE_CMD / REMOVE_STA
        fw.On((if fh then Grp.LONG else Grp.MAC_CONF), (if fh then 0x19 else 0x0c), fun c ->
            expect c 4
            let id = int (Le.u32 c.Data 0)
            if not (stas.Remove id) then fw.Error($"STA_REMOVE: unknown station {id}")
            bcnSeen.Remove id |> ignore
            tlcRate.Remove id |> ignore
            keys.RemoveAll(fun k -> k.StaMask = (1u <<< id)) |> ignore
            ok)
        // STA_DISABLE_TX_CMD: sta_id, disable
        fw.On(Grp.MAC_CONF, 0x0d, fun c ->
            expect c 8
            match stas.TryGetValue(int (Le.u32 c.Data 0)) with
            | true, s -> s.TxDisabled <- Le.u32 c.Data 4 <> 0u
            | _ -> ()
            ok)

        // SESSION_PROTECTION_CMD v2: id_and_color (link), action, conf_id, duration_tu, repetition_count, interval
        // AP_TX_POWER_CONSTRAINTS_CMD v1 (6 GHz VLP/LPI/SP limits, from the AP's TPE):
        // { le16 link_id, le16 ap_type (LPI 0, SP 1, VLP 2), s8 eirp[5], s8 psd[16], pad[3] }.
        // The firmware keeps the limits for the link; the model records them.
        let tpe = Dictionary<int, int * sbyte[] * sbyte[]>()
        fw.StopHooks.Add(fun () -> tpe.Clear())
        fw.On(Grp.PHY_OPS, 0x0c, fun c ->
            expect c 28
            let link = int (Le.u16 c.Data 0)
            let apType = int (Le.u16 c.Data 2)
            if not (links.ContainsKey link) then fw.Error($"AP_TX_POWER_CONSTRAINTS: unknown link {link}")
            elif apType > 2 then fw.Error($"AP_TX_POWER_CONSTRAINTS: ap_type {apType}")
            else
                tpe.[link] <- (apType, Array.init 5 (fun i -> sbyte c.Data.[4 + i]), Array.init 16 (fun i -> sbyte c.Data.[9 + i]))
                if trans.Opts.Verbose then fw.Log 0 ($"link {link}: 6 GHz AP type {apType}, EIRP {sbyte c.Data.[4]}/2 dBm")
            ok)

        let sessions = Dictionary<uint32, IDisposable * IDisposable>()
        fw.StopHooks.Add(fun () -> (for KeyValue(_, (a, b)) in sessions do a.Dispose(); b.Dispose()); sessions.Clear())
        fw.On(Grp.MAC_CONF, 0x05, fun c ->
            expect c 24
            let id = Le.u32 c.Data 0
            let action = Le.u32 c.Data 4
            let conf = Le.u32 c.Data 8
            let dur = int64 (Le.u32 c.Data 12) * 1024_000L
            let notif (start: uint32) =
                let w = LeWriter()
                w.U32(id).U32(1u).U32(start).U32(conf) |> ignore
                fw.Notify(Grp.MAC_CONF, 0xfb, w.ToArray())
            // one session per MAC/link id; ADD (1) replaces it, REMOVE (3) cancels it
            // without an end notification (the driver already dropped its state)
            match sessions.TryGetValue id with
            | true, (t1: IDisposable, t2: IDisposable) -> t1.Dispose(); t2.Dispose(); sessions.Remove id |> ignore
            | _ -> ()
            if action = 1u then
                let t1 = clock.Schedule(clock.NowNs() + 1_000_000L, fun () -> notif 1u)
                let t2 = clock.Schedule(clock.NowNs() + 1_000_000L + dur, fun () -> sessions.Remove id |> ignore; notif 0u)
                sessions.[id] <- (t1, t2)
            elif action <> 3u then fw.Error($"SESSION_PROTECTION: action {action}")
            ok)

        if fh then
            // API 36 binds MAC contexts to a PHY, rather than adding MLO links.
            fw.On(Grp.LONG, 0x2b, fun c ->
                expect c 24
                let id = Le.u8 c.Data 0
                let mac, phy = Le.u8 c.Data 8, Le.u8 c.Data 20
                if Le.u32 c.Data 4 = 3u then links.Remove id |> ignore
                elif not (radio.Vifs.ContainsKey mac && phys.ContainsKey phy) then fw.Error "binding: missing MAC or PHY"
                else links.[id] <- (mac, phy, true)
                updateHome ()
                ok)
            fw.On(Grp.LONG, 0x2c, fun c -> expect c (if trans.Opts.Iwl7000 then 48 else 64); ok)
            fw.On(Grp.LONG, 0x18, fun c ->
                expect c (if trans.Opts.Iwl7000 then 44 else 48)
                let d = c.Data
                let id = Le.u8 d 16
                if d.[0] = 0uy then
                    let addr = d.[8..13]
                    let staType =
                        if trans.Opts.Iwl7000 then
                            if Le.u8 d 4 = 4 || Mac.isGroup addr || Array.forall ((=) 0uy) addr then 4 else 0
                        else Le.u8 d 35
                    let sta = { Id = id; LinkId = Le.u8 d 4; Addr = addr; Type = staType
                                Mfp = false; Aid = Le.u16 d 36; TxDisabled = false }
                    stas.[id] <- sta
                    if sta.Type = 0 && not (Mac.isGroup sta.Addr) then
                        bcnSeen.[id] <- (clock.NowNs(), clock.NowNs(), 102_400_000L)
                        ensureMonitor ()
                elif not (stas.ContainsKey id) then fw.Error $"ADD_STA: unknown station {id}"
                else
                    let s = stas.[id]
                    if Le.u16 d 36 <> 0 then s.Aid <- Le.u16 d 36
                    if Le.u32 d 24 &&& 16u <> 0u then s.TxDisabled <- Le.u32 d 20 &&& 16u <> 0u
                Mvm.status 1u)
            fw.On(Grp.LONG, 0x1d, fun c ->
                expect c 12
                let d = c.Data
                let sta, tid, id = Le.u8 d 1, Le.u8 d 2, Le.u8 d 3
                match Le.u8 d 4 with
                | 0 ->
                    if fw.TakeFailScdRemove() then
                        fw.Log 0 ($"fault-inject: dropping SCD_QUEUE_CFG remove response ({fw.FailScdRemoveCount} remaining)")
                        NoResp
                    else
                        trans.RemoveTxQueue id; txQueueStaMask.Remove id |> ignore
                        Resp(d.[0..3])
                | 1 | 2 ->
                    let q = if d.[4] = 2uy then trans.TxQueues.[id] else trans.FhQueue id
                    if id = 0 || q.TfdBase = 0UL then fw.Error $"SCD_QUEUE_CFG: no TFD base for {id}"
                    q.StaMask <- 1 <<< sta
                    q.Tid <- tid
                    if d.[4] = 1uy && q.Read <> Le.u8 d 8 then fw.Error $"SCD_QUEUE_CFG: SSN mismatch on {id}"
                    trans.AddTxQueue q
                    txQueueStaMask.[id] <- uint32 q.StaMask, tid
                    Resp(d.[0..3])
                | action ->
                    fw.Error $"SCD_QUEUE_CFG: action {action}"
                    Resp(d.[0..3]))
            fw.On(Grp.LONG, 0x17, fun c ->
                expect c 64
                let mask = 1u <<< Le.u8 c.Data 0
                let flags = Le.u16 c.Data 2
                let id = (flags >>> 8) &&& 3
                let group = if flags &&& 0x4000 <> 0 then 0x40u else 0u
                if flags &&& 0x800 = 0 && fw.TakeFailKeyCmd() then
                    fw.Log 0 ($"fault-inject: rejecting ADD_STA_KEY (status 0) ({fw.FailKeyCmdCount} remaining)")
                    Mvm.status 0u
                else
                    keys.RemoveAll(fun k -> k.KeyId = id && k.StaMask = mask && k.Flags &&& 0x40u = group) |> ignore
                    if flags &&& 0x800 = 0 then
                        if not (stas.ContainsKey (Le.u8 c.Data 0)) then fw.Error "ADD_STA_KEY: station is missing"
                        keys.Add { StaMask = mask; KeyId = id; Flags = group ||| uint32 (flags &&& 7); Key = c.Data.[4..19]; TxPn = 0UL }
                    Mvm.status 1u)
            fw.On(Grp.LONG, 0x1f, fun c ->
                expect c 68
                let mask, id = 1u <<< Le.i32 c.Data 56, Le.i32 c.Data 52
                keys.RemoveAll(fun k -> k.KeyId = id && k.StaMask = mask) |> ignore
                if Le.u32 c.Data 0 &&& 0x800u = 0u then
                    keys.Add { StaMask = mask; KeyId = id; Flags = 0x4au; Key = c.Data.[4..19]; TxPn = 0UL }
                ok)
            let mutable uid = 0u
            fw.On(Grp.LONG, 0x29, fun c ->
                expect c 36
                let mac, action, id = Le.u32 c.Data 0, Le.u32 c.Data 4, Le.u32 c.Data 8
                if action = 1u then uid <- uid + 1u
                let key = if action = 1u then uid else id
                let notify what =
                    let ts = uint32 (clock.NowNs() / 1000L)
                    let pkt = LeWriter().U32(ts).U32(0u).U32(key).U32(mac).U32(what).U32(1u)
                    fw.Notify(Grp.LEGACY, 0x2a, pkt.ToArray())
                if action = 1u then
                    let start = clock.NowNs() + 1_000_000L
                    let finish = start + int64 (Le.u32 c.Data 28) * 1024000L
                    let a = clock.Schedule(start, fun () -> notify 1u)
                    let b = clock.Schedule(finish, fun () -> sessions.Remove key |> ignore; notify 2u)
                    sessions.[key] <- a, b
                else
                    match sessions.TryGetValue key with
                    | true, (a,b) -> a.Dispose(); b.Dispose(); sessions.Remove key |> ignore
                    | _ -> ()
                Resp(LeWriter().U32(1u).U32(id).U32(key).U32(mac).ToArray()))
            fw.On(Grp.LONG, 0x4e, fun c -> expect c 88; ok)
        // SEC_KEY_CMD v1: action (ADD 1, REMOVE 3, MODIFY 2) + operation union
        fw.On(Grp.DATA_PATH, 0x18, fun c ->
            let action = Le.u32 c.Data 0
            match action with
            | 1u ->
                expect c 80
                if fw.TakeFailKeyCmd() then
                    fw.Log 0 ($"fault-inject: rejecting SEC_KEY_CMD add (status 1) ({fw.FailKeyCmdCount} remaining)")
                    Mvm.status 1u
                else
                    let flags = Le.u32 c.Data 12
                    let keyLen = if flags &&& 0x10u <> 0u then 32 else 16
                    keys.RemoveAll(fun k -> k.KeyId = int (Le.u32 c.Data 8) && k.StaMask = Le.u32 c.Data 4) |> ignore
                    keys.Add { StaMask = Le.u32 c.Data 4; KeyId = int (Le.u32 c.Data 8); Flags = flags; Key = c.Data.[16 .. 15 + keyLen]; TxPn = Le.u64 c.Data 72 }
                    if trans.Opts.Verbose then fw.Log 0 ($"key add sta_mask 0x{Le.u32 c.Data 4:x} id {Le.u32 c.Data 8} flags 0x{flags:x}")
                    ok
            | 3u ->
                let mask = Le.u32 c.Data 4
                let kid = int (Le.u32 c.Data 8)
                keys.RemoveAll(fun k -> k.KeyId = kid && k.StaMask &&& mask <> 0u) |> ignore
                ok
            | 2u ->
                let o, n, kid = Le.u32 c.Data 4, Le.u32 c.Data 8, int (Le.u32 c.Data 12)
                for i in 0 .. keys.Count - 1 do
                    if keys.[i].KeyId = kid && keys.[i].StaMask = o then keys.[i] <- { keys.[i] with StaMask = n }
                ok
            | a ->
                fw.Error($"SEC_KEY: action {a}")
                ok)

        // SCD_QUEUE_CONFIG_CMD v3: operation ADD/REMOVE/MODIFY
        fw.On(Grp.DATA_PATH, 0x17, fun c ->
            match Le.u32 c.Data 0 with
            | 0u ->
                expect c 36
                let mask = Le.u32 c.Data 4
                let tid = int c.Data.[8]
                let cb = int (Le.u32 c.Data 16)
                let bc = Le.u64 c.Data 20
                let tfd = Le.u64 c.Data 28
                let size = 1 <<< (cb + 3)
                // the firmware picks a free queue number
                let mutable q = 1
                while trans.TxQueues.ContainsKey q do q <- q + 1
                let tq = TxQueue(q, tfd, bc, size)
                tq.StaMask <- int mask; tq.Tid <- tid
                trans.AddTxQueue tq
                txQueueStaMask.[q] <- (mask, tid)
                if trans.Opts.Verbose then fw.Log 0 ($"txq {q} sta_mask 0x{mask:x} tid {tid} size {size}")
                Resp(LeWriter().U16(q).U16(0).U16(0).U16(0).ToArray())
            | 1u ->
                expect c 36          // the command is the full union for every operation
                if fw.TakeFailScdRemove() then
                    fw.Log 0 ($"fault-inject: dropping SCD_QUEUE_CONFIG remove response ({fw.FailScdRemoveCount} remaining)")
                    NoResp
                else
                    let mask, tid = Le.u32 c.Data 4, int (Le.u32 c.Data 8)
                    let q = txQueueStaMask |> Seq.tryFind (fun kv -> fst kv.Value = mask && snd kv.Value = tid)
                    match q with
                    | Some kv -> trans.RemoveTxQueue kv.Key; txQueueStaMask.Remove kv.Key |> ignore
                    | None -> fw.Error($"SCD_QUEUE_CONFIG remove: no queue for sta_mask 0x{mask:x} tid {tid}")
                    ok
            | 2u ->
                expect c 36
                let o, tid, n = Le.u32 c.Data 4, int (Le.u32 c.Data 8), Le.u32 c.Data 12
                for kv in List.ofSeq txQueueStaMask do
                    if fst kv.Value = o && snd kv.Value = tid then txQueueStaMask.[kv.Key] <- (n, tid)
                ok
            | op -> fw.Error($"SCD_QUEUE_CONFIG: operation {op}"); ok)

        // TLC_MNG_CONFIG_CMD v4 (firmware rate scaling): { u8 sta_id, pad[3], max_ch_width,
        // mode (non-HT 0, HT 1, VHT 2, HE 3), chains, sgi_ch_width_supp, le16 flags,
        // le16 non_ht_rates, le16 ht_rates[nss 2][bw 3] (MCS bitmaps), le16 max_mpdu_len,
        // le16 max_tx_op }. The firmware picks its data rate within that set and
        // reports it with TLC_MNG_UPDATE_NOTIF (rates v2 format). The model's link
        // is clean, so it settles on the top rate at once (no probing ramp).
        fw.On(Grp.DATA_PATH, 0x0f, fun c ->
            expect c 28
            let sta = int c.Data.[0]
            let width = int c.Data.[4]
            let mode = int c.Data.[5]
            let chains = int c.Data.[6]
            let nonHt = int (Le.u16 c.Data 10)
            let stride = if c.Ver = 3 then 4 else 6
            let htMap nss = int (Le.u16 c.Data (12 + nss * stride))  // <=80 MHz bitmap
            let top (m: int) = if m = 0 then -1 else 31 - System.Numerics.BitOperations.LeadingZeroCount(uint32 m)
            let nss = if chains &&& 3 = 3 && htMap 1 <> 0 then 2 else 1
            let mcs = top (htMap (nss - 1))
            let bw = match width with 1 -> 40 | 2 -> 80 | 3 -> 160 | _ -> 20
            let rate =
                match mode with
                | 3 when mcs >= 0 && mcs <= 11 && chains &&& 3 <> 0 && width <= 3 &&
                         (mcs < 10 || Le.u16 c.Data 8 &&& 2 <> 0) ->
                    Some (He(mcs, nss, bw, 0))
                | 2 when mcs >= 0 -> Some (Vht(mcs, nss, bw, false))
                | 1 when mcs >= 0 -> Some (Ht(mcs + 8 * (nss - 1), bw, false))
                | 0 ->
                    // non_ht_rates: bits 0-3 CCK 1/2/5.5/11, bits 4-11 OFDM 6..54
                    let kb = [| 1000; 2000; 5500; 11000; 6000; 9000; 12000; 18000; 24000; 36000; 48000; 54000 |]
                    let t = top (nonHt &&& 0xFFF)
                    if t >= 0 then Some (Legacy kb.[t]) else None
                | _ -> None
            match rate with
            | None ->
                fw.Error($"TLC_MNG_CONFIG: sta {sta} mode {mode} with no usable rate (ht 0x{htMap 0:x} non-ht 0x{nonHt:x})")
                Mvm.status 1u
            | Some r ->
                tlcRate.[sta] <- r
                if trans.Opts.Verbose then
                    let d =
                        match r with
                        | He (m, n, b, _) -> $"HE-MCS {m} {n}SS {b} MHz"
                        | Vht (m, n, b, _) -> $"VHT-MCS {m} {n}SS {b} MHz"
                        | Ht (m, b, _) -> $"HT-MCS {m} {b} MHz"
                        | Legacy k -> $"{k} kbps"
                    fw.Log 0 ($"tlc sta {sta}: mode {mode} width {width} chains {chains} -> {d}")
                let w = LeWriter()
                w.U8(sta).Zero(3).U32(1u)                         // IWL_TLC_NOTIF_FLAG_RATE
                 .U32(RxDesc.rateNFlags r).U32(0u).U32(0u) |> ignore
                fw.Notify(Grp.DATA_PATH, 0xf7, w.ToArray())
                ok)
        // REPLY_SF_CFG_CMD
        fw.On(Grp.LONG, 0xd1, fun _ -> ok)

        // TXPATH_FLUSH v2: sta_id, tid_mask -> iwl_tx_path_flush_cmd_rsp (frames are
        // transmitted at doorbell time, so the queues are already drained)
        fw.On(Grp.LONG, 0x1e, fun c ->
            expect c 8
            if fh then ok else
            let sta = int (Le.u32 c.Data 0)
            let tids = int (Le.u16 c.Data 4)
            let qs =
                [ for kv in txQueueStaMask do
                    let m, tid = kv.Value
                    if m &&& (1u <<< sta) <> 0u && tids &&& (1 <<< tid) <> 0 then
                        match trans.TxQueues.TryGetValue kv.Key with
                        | true, q -> yield tid, q
                        | _ -> () ] |> List.truncate 16
            let w = LeWriter()
            w.U16(sta).U16(qs.Length) |> ignore
            for (tid, q) in qs do w.U16(tid).U16(q.Id).U16(q.Read).U16(q.Read) |> ignore
            w.Zero(8 * (16 - qs.Length)) |> ignore
            Resp(w.ToArray()))

        // TRIGGER_RX_QUEUES_NOTIF_CMD: echo the payload as RX_QUEUES_NOTIFICATION on every queue of rxq_mask
        fw.On(Grp.DATA_PATH, 0x02, fun c ->
            if c.Data.Length < 12 then fw.Error($"{c.Name}: short payload {c.Data.Length}"); ok
            else
            let mask = Le.u32 c.Data 4
            let count = int (Le.u32 c.Data 8)
            if 12 + count <> c.Data.Length then fw.Error($"{c.Name}: count {count} but payload {c.Data.Length - 12}")
            let notif = Array.append c.Data.[8..11] c.Data.[12 .. 11 + count]
            for q in 0 .. 15 do
                if mask &&& (1u <<< q) <> 0u then
                    if q = 0 || (trans.RxQueue q).Enabled then fw.Notify(Grp.DATA_PATH, 0xff, notif, q)
                    else fw.Error($"{c.Name}: rxq_mask 0x{mask:x} names unconfigured queue {q}")
            ok)

        // RLC_CONFIG_CMD v2: per-PHY chain configuration
        fw.On(Grp.DATA_PATH, 0x08, fun c -> expect c 32; ok)

        // SYSTEM_STATISTICS_CMD v1: on-demand OPER + OPER_PART1 notifications, then END
        let mutable beacons = 0u
        let mutable beaconEnergy = 0u
        fw.StopHooks.Add(fun () -> beacons <- 0u; beaconEnergy <- 0u)
        let operational (oper: LeWriter) =
            for l in 0 .. 3 do
                let active = match links.TryGetValue l with | true, (_, _, a) -> a | _ -> false
                if active then oper.U32(beaconEnergy).U32(0u).U32(beacons).U32(beaconEnergy).U32(beaconEnergy).U32(beaconEnergy + 2u).U32(0u) |> ignore
                else oper.Zero(28) |> ignore
            oper.Zero(3 * 88) |> ignore
            for s in 0 .. 15 do
                oper.U32(match stas.TryGetValue s with | true, st when st.Type = 0 -> beaconEnergy | _ -> 0u) |> ignore
        if fh then
            // STATISTICS_NTFY_API_S_VER_10 (7265D: 684 B) / VER_13 (826x: 564 B)
            fw.On(Grp.LONG, 0x9c, fun c ->
                expect c 4
                let size = if trans.Opts.Iwl7000 then (if fw.Ucode.HasCapa 68 then 760 else 684) else 564
                let snapshot = Array.zeroCreate<byte> size
                Le.put32 snapshot 0 (Le.u32 c.Data 0 &&& 1u)
                Le.put32 snapshot 476 beacons
                snapshot.[492] <- byte beaconEnergy
                if snapshot.[0] <> 0uy then beacons <- 0u
                Resp snapshot)
        // CC reports the same counters as a single operational statistics
        // TLV (v15), separate from the empty command response.
        if trans.Opts.Cc then
            fw.On(Grp.LONG, 0x9c, fun c ->
                expect c 4
                let clear = Le.u32 c.Data 0 &&& 1u
                let len = 8 + 4 * 28 + 3 * 88 + 16 * 4 + 32
                let oper = LeWriter().U8(0).U8(15).U16(len).U32(clear)
                operational oper
                let snapshot = oper.Zero(32).ToArray()
                if clear <> 0u then beacons <- 0u
                clock.Schedule(clock.NowNs() + 200_000L, fun () ->
                    if fw.Alive then fw.Notify(Grp.LEGACY, 0x9d, snapshot)) |> ignore
                Resp Array.empty)
        fw.On(Grp.SYSTEM, 0x0f, fun c ->
            expect c 12
            let ts = uint32 (clock.NowNs() / 1000L)
            let mask = Le.u32 c.Data 8
            let oper = LeWriter().U32(ts)
            operational oper
            let part1 = LeWriter()
            part1.U32(ts).Zero(4 * 32 + 12) |> ignore
            clock.Schedule(clock.NowNs() + 200_000L, fun () ->
                if fw.Alive then
                    if mask &&& 1u <> 0u then fw.Notify(Grp.STATISTICS, 0x00, oper.ToArray())
                    if mask &&& 2u <> 0u then fw.Notify(Grp.STATISTICS, 0x01, part1.ToArray())
                    fw.Notify(Grp.SYSTEM, 0xfd, LeWriter().U32(ts).ToArray())) |> ignore
            ok)

        let keyFor (staId: int) (keyId: int) (group: bool) =
            keys |> Seq.tryFind (fun k ->
                k.KeyId = keyId && (k.StaMask &&& (1u <<< staId) <> 0u || (group && k.Flags &&& 0x40u <> 0u)))

        // ---------------------------------------------------------- TX path
        trans.OnTx <- fun q ptr data tbs ->
            let hdrStart = if fh then 60 elif trans.Opts.Cc then 24 else 32
            if data.Length < hdrStart + 10 then fw.Error($"TX q{q.Id}: TFD too short ({data.Length})")
            else
            let seq = int (Le.u16 data 2)
            let len = int (Le.u16 data 4)
            let hl = Hdr.length data.[hdrStart ..]
            let payStart = if tbs.Length >= 2 then tbs.[0] + tbs.[1] else hdrStart + hl
            let hdr = data.[hdrStart .. hdrStart + hl - 1]
            let payload = if payStart < data.Length then data.[payStart ..] else [||]
            // checksum offload (TX_CMD v10/11 offload_assist, le32 at +4 after the
            // command header, AX210+): L4_EN bit 6, L3_EN bit 7,
            // IP header offset in words in bits 0-5 (from the LLC/SNAP), AMSDU bit 14
            let offload = if fh || trans.Opts.Cc then Le.u16 data 6 else int (Le.u32 data 8)
            let iv = if fh && data.[21] &&& 7uy <> 0uy then 8 else 0
            if not fh && Hdr.isQosData hdr && hl % 4 = 2 &&
               (payStart <> hdrStart + hl + 2 || offload &&& 0x2000 = 0) then
                fw.Error($"TX q{q.Id}: missing QoS header padding or TX_CMD_OFFLD_PAD")
            if offload &&& 0xC0 <> 0 then
                if offload &&& (1 <<< 14) <> 0 then fw.Error($"TX q{q.Id}: checksum offload on an A-MSDU is not modelled")
                else Csum.offload payload (iv + 2 * (offload &&& 0x3F)) (offload &&& 0x80 <> 0) (offload &&& 0x40 <> 0)
            if hl + payload.Length <> len then
                fw.Warn($"TX q{q.Id}: tx_cmd len {len} but header {hl} + payload {payload.Length}")
            let staId =
                let m = match txQueueStaMask.TryGetValue q.Id with | true, (m, _) -> m | _ -> uint32 q.StaMask
                if fh then Le.u8 data 20 elif m = 0u then -1 else Numerics.BitOperations.TrailingZeroCount m
            let frame =
                if hdr.[1] &&& Fc.PROTECTED <> 0uy then
                    // AX firmware selects the station key itself; FH carries
                    // the key or table index and the CCMP header in the TFD.
                    let group = Mac.isGroup hdr.[4..9]
                    let cand =
                        keys |> Seq.filter (fun k -> (k.StaMask &&& (if staId >= 0 then 1u <<< staId else 0u)) <> 0u
                                                     && ((k.Flags &&& 0x40u <> 0u) = group)
                                                     && (k.Flags &&& 7u = 2u || k.Flags &&& 7u = 5u) && k.Flags &&& 0x08u = 0u)
                             |> Seq.tryLast
                    let kid = match cand with Some k -> k.KeyId | None -> 0
                    match cand with
                    | Some k ->
                        let pn = if fh then Pn.ofHeader payload 0 else k.TxPn + 1UL
                        let cipher = k.Flags &&& 7u
                        if fh then
                            if pn <= k.TxPn then fw.Error $"TX q{q.Id}: non-increasing PN"
                            if iv = 0 || uint32 data.[21] &&& 7u <> cipher || Pn.keyIdx payload 0 <> kid then
                                fw.Error $"TX q{q.Id}: bad security header"
                            if data.[21] &&& 0x10uy = 0uy && not (data.AsSpan(24, 16).SequenceEqual(k.Key)) then
                                fw.Error $"TX q{q.Id}: command key mismatch"
                        k.TxPn <- pn
                        let body = if fh then payload.[8..] else payload
                        let enc = if cipher = 5u then Gcmp.encrypt hdr body k.Key pn kid else Ccmp.encrypt hdr body k.Key pn kid
                        Some (Array.append hdr enc)
                    | None ->
                        fw.Error($"TX q{q.Id}: protected frame but no key (sta {staId} keyidx {kid})")
                        None
                else Some (Array.append hdr payload)
            txFrames <- txFrames + 1L
            let group = Mac.isGroup hdr.[4..9]
            let fc0 = hdr.[0]
            let isMgmt = (int fc0 >>> 2) &&& 3 = 0
            let band = match radio.Home with Some c -> c.Band | None -> Band.B2G4
            let rate =
                let fixedRate = not fh && Le.u16 data (if trans.Opts.Cc then 8 else 6) &&& 1 <> 0
                if isMgmt || group || fixedRate then (if band = Band.B2G4 then Legacy 1000 else Legacy 6000)
                else match tlcRate.TryGetValue staId with
                     | true, r -> r
                     | _ -> if band = Band.B2G4 then Legacy 1000 else Legacy 6000   // before TLC config: lowest rate
            let res =
                match frame with
                | Some f -> radio.Transmit(f, rate, group)
                | None -> { Acked = false; Attempts = 1; DoneNs = clock.NowNs(); AckRssiDbm = -127 }
            if res.Acked || group then txAcked <- txAcked + 1L
            let status = if frame.IsNone then 0x83 elif res.Acked || group then 0x01 else 0x83
            let tid = if Hdr.isQosData hdr then Hdr.tid hdr else (if q.Tid < 16 then q.Tid else 0)
            let w = LeWriter()
            w.U8(1).U8(0).U8(0).U8(max 0 (res.Attempts - 1))
             .U32(if fh then Le.u32 data 16 else RxDesc.rateNFlags rate).U16(int ((res.DoneNs - clock.NowNs()) / 1000L))
             .U8(0).Zero(9).U16(0).U8(0).U8(0)
             .U32(0u)
             .U16(int (Le.u16 hdr 22)).U16(len)
             .U8(0).U8(((max 0 staId) <<< 4) ||| (tid &&& 0xF))
             .U16(int (Le.u16 hdr 0)) |> ignore
            if not fh then w.U16(q.Id).U16(0) |> ignore
            w.U16(status).U16(if fh then seq else int (Le.u16 hdr 22))
             .U32(uint32 ((ptr + 1) &&& trans.Opts.TxPtrMask)) |> ignore
            let payloadResp = w.ToArray()
            clock.Schedule(max (clock.NowNs() + 20_000L) res.DoneNs, fun () ->
                // Queue IDs are reusable after removal and firmware restart.
                match trans.TxQueues.TryGetValue q.Id with
                | true, current when obj.ReferenceEquals(current, q) ->
                    trans.PostRx(0, Grp.LEGACY, 0x1c, seq, payloadResp)
                | _ -> ()) |> ignore

        // ---------------------------------------------------------- RX path
        radio.OnFrame <- fun (frame, info, macId) ->
            let f = Frame(frame)
            if f.IsMgmt && f.TypeSub = Fc.BEACON then
                beacons <- beacons + 1u
                beaconEnergy <- uint32 (max 0 (-info.RssiDbm))
            let sta = stas.Values |> Seq.tryFind (fun s -> s.Type = 0 && not (isNull s.Addr) && frame.Length >= 16 && Mac.eq s.Addr f.A2)
            let mutable status = RxDesc.CRC_OK ||| RxDesc.OVERRUN_OK
            match sta with
            | Some s ->
                status <- status ||| RxDesc.SRC_STA_FOUND ||| (uint32 s.Id <<< 24)
                let now = clock.NowNs()
                match bcnSeen.TryGetValue s.Id with
                | true, (lb, _, bi) ->
                    if f.IsMgmt && f.TypeSub = Fc.BEACON && frame.Length >= 34 then
                        let tu = int64 (Le.u16 frame 32)
                        bcnSeen.[s.Id] <- (now, now, (if tu > 0L then tu * 1_024_000L else bi))
                    else bcnSeen.[s.Id] <- (lb, now, bi)
                | _ -> ()
            | None -> ()
            let hl = f.HdrLen
            let out =
                if f.Protected && frame.Length >= hl + 16 then
                    let body = frame.[hl..]
                    let kid = Pn.keyIdx body 0
                    let group = Mac.isGroup f.A1
                    let staId = match sta with Some s -> s.Id | None -> -1
                    match keyFor staId kid group with
                    | Some k ->
                        let gcm = k.Flags &&& 7u = 5u
                        let ok, _, pt = if gcm then Gcmp.decrypt frame.[0 .. hl - 1] body k.Key else Ccmp.decrypt frame.[0 .. hl - 1] body k.Key
                        let sec = if gcm then RxDesc.SEC_GCM else RxDesc.SEC_CCM
                        if ok then
                            status <- status ||| sec ||| RxDesc.DECRYPTED ||| RxDesc.MIC_OK ||| RxDesc.ICV_OK ||| RxDesc.KEY_VALID
                            if f.IsMgmt then status <- status ||| RxDesc.ROBUST_MNG
                            // Legacy RX leaves the tag for mac80211 to trim;
                            // RFH indicates a stripped MIC instead.
                            if fh then Some (Array.concat [frame.[0 .. hl + 7]; pt; body.[body.Length - 8 ..]])
                            else Some (Array.concat [ frame.[0 .. hl - 1]; body.[0..7]; pt ])
                        else
                            status <- status ||| sec
                            Some frame
                    | None ->
                        // no key (yet): undecrypted, security unknown
                        status <- status ||| (7u <<< 8)
                        if group then None else Some frame
                else Some frame
            match out with
            | Some fr when fh -> radio.Deliver(fr, info, macId, status)
            | Some fr ->
                // data on the RSS queues (indirection table), the rest on the default queue
                let q =
                    if f.IsData && fr.Length > hl + 8 then
                        let h = (int fr.[fr.Length - 1] + int fr.[fr.Length / 2] * 31 + int f.Seq) &&& 127
                        let qq = int fw.Rss.[h]
                        if qq > 0 && qq < 16 && (trans.RxQueue qq).Enabled then qq else 0
                    else 0
                let gp2 = uint32 (clock.NowNs() / 1000L)
                let pkt = RxDesc.build trans.Opts.Cc fr info macId status RxDesc.INVALID_BAID gp2 (uint64 (clock.NowNs() / 1000L))
                fw.Notify(Grp.LEGACY, 0xc1, pkt, q)
            | None -> ()
