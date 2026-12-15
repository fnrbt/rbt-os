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
    let mutable losses = 0
    let mutable nullSeq = 0
    let idleNs = 100_000_000L          // doze after 100 ms without traffic
    let lossBeacons = 10               // beacon loss after 10 missed beacons

    let bssOf (idx: int) = if idx >= 0 && idx < fw.Bss.Length then Some fw.Bss.[idx] else None
    let ownAddr (b: BssInfo) =
        if b.OmacIdx < fw.Owns.Length && fw.Owns.[b.OmacIdx].Active then fw.Owns.[b.OmacIdx].Addr else mac

    let psEnabled (s: PmBss) =
        s.Connected && (match bssOf s.Idx with Some b -> b.Active && b.Ps | None -> false)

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

    let tick () =
        let now = clock.NowNs()
        for s in st do
            if s.Connected then
                match bssOf s.Idx with
                | Some b when b.Active ->
                    let bcnNs = int64 (max 10 s.BcnTu) * 1024_000L
                    // beacon loss
                    if not s.LossReported && s.LastBeaconNs > 0L && now - s.LastBeaconNs > int64 lossBeacons * bcnNs && not radio.Scanning then
                        s.LossReported <- true
                        losses <- losses + 1
                        log 0 ($"beacon loss on bss {s.Idx} ({Le.mac b.Bssid 0}): no beacon for {(now - s.LastBeaconNs) / 1_000_000L} ms")
                        fw.Emit(Mcu.event Mcu.EV_BSS_BEACON_LOSS 0 0 0 [| byte s.Idx; 0uy; 0uy; 0uy |])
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
        while o + 2 <= frame.Length do
            let id = int frame.[o]
            let l = int frame.[o + 1]
            if id = 5 && l >= 4 && o + 2 + l <= frame.Length then
                let dtimCount = int frame.[o + 2]
                let ctl = int frame.[o + 4]
                let offset = (ctl &&& 0xFE)          // N1 = bitmap offset * 2 (in bytes)
                let bmp = frame.[o + 5 .. o + 1 + l]
                let byteIdx = aid / 8 - offset
                if (dtimCount = 0 && ctl &&& 1 <> 0) then r <- true
                if aid > 0 && byteIdx >= 0 && byteIdx < bmp.Length && (int bmp.[byteIdx] >>> (aid % 8)) &&& 1 = 1 then r <- true
            o <- o + 2 + l
        r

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
                        if s.Doze && timFor frame s.Aid then
                            timWakes <- timWakes + 1
                            wake s "TIM"
                    | _ -> ()

    /// Data traffic (host TX or RX for us): the station is busy.
    member _.Activity(isTx: bool) =
        for s in st do
            if s.Connected then
                if isTx then wake s "host TX"
                else s.LastActivityNs <- clock.NowNs()

    member _.Dozing = st |> Array.exists (fun s -> s.Doze)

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
        if not (isNull timer) then (timer.Dispose(); timer <- null)

    member _.Summary() = $"ps dozes={dozes} wakes={wakes} tim_wakes={timWakes} beacon_losses={losses}"
