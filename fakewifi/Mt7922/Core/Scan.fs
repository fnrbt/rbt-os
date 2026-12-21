/// Firmware hardware scan (CE START_HW_SCAN / CANCEL_HW_SCAN) and scheduled
/// scan (SCHED_SCAN_REQ / SCHED_SCAN_ENABLE): the WM firmware walks the
/// channels itself, transmits probe requests on channels where active
/// scanning is allowed, passes beacons / probe responses up as normal RX
/// frames and reports SCAN_DONE / SCHED_SCAN_DONE.
namespace FakeWifi.Mt7922

open System
open System.Collections.Generic
open FakeWifi.Air

type ScanReq =
    { SeqNum: int
      BssIdx: int
      Active: bool
      Ssids: byte[] list
      ProbeNum: int
      Func: int
      Channels: (Band * int) list
      Ies: byte[]
      Bssid: byte[]
      RandomMac: byte[] option
      DwellMs: int
      Sched: bool }

type Scanner(opts: MtOptions, clock: IDeviceClock, fw: Firmware, radio: Radio, mac: byte[],
             log: int -> string -> unit, lint: string -> unit) =
    let mutable cur : ScanReq option = None
    let mutable timer : IDisposable = null
    let mutable idx = 0
    let mutable chans : (Band * int) list = []
    let mutable completed = 0
    let mutable seenOnChan = 0
    let perChanSeen = List<int>()
    let mutable bcn2g = 0
    let mutable bcn5g = 0
    let mutable seqCtl = 0
    let mutable scans = 0
    let mutable probesSent = 0
    let mutable probes6g = 0          // probe requests sent on 6 GHz (PSC only)
    let mutable passive6g = 0         // non-PSC 6 GHz channel visits (passive)
    // scheduled scan
    let mutable schedReq : ScanReq option = None
    let mutable schedMatch : byte[] list = []
    let mutable schedIntervalS = 30
    let mutable schedTimer : IDisposable = null
    let mutable schedOn = false
    let mutable schedFound = false

    let ssidOf (frame: byte[]) =
        // beacon / probe response body: ts(8) bi(2) cap(2) then IEs
        let mutable o = 36
        let mutable r : byte[] = null
        while isNull r && o + 2 <= frame.Length do
            let id = int frame.[o]
            let l = int frame.[o + 1]
            if id = 0 && o + 2 + l <= frame.Length then r <- frame.[o + 2 .. o + 1 + l]
            o <- o + 2 + l
        r

    let allChannels (chType: int) =
        let doms = radio.DomainChannels
        let pick b = doms |> List.filter (fun r -> r.Band = b) |> List.map (fun r -> (r.Band, r.Number))
        let defaults b =
            match b with
            | Band.B2G4 -> [ for c in 1 .. 13 -> (b, c) ]
            | Band.B5G -> [ for c in [ 36; 40; 44; 48; 52; 56; 60; 64; 100; 104; 108; 112; 116; 120; 124; 128; 132; 136; 140; 144; 149; 153; 157; 161; 165 ] -> (b, c) ]
            | _ -> [ for c in 1 .. 4 .. 233 -> (b, c) ]
        let get b = if radio.DomainSet then pick b else defaults b
        match chType with
        | 1 -> get Band.B2G4
        | 2 -> get Band.B5G
        | 3 -> [ (Band.B2G4, 1); (Band.B2G4, 6); (Band.B2G4, 11) ]
        | _ -> get Band.B2G4 @ get Band.B5G @ get Band.B6G

    let rates (band: Band) =
        if band = Band.B2G4 then
            Ie.make Ie.SUPP_RATES [| 0x82uy; 0x84uy; 0x8buy; 0x96uy; 0x0cuy; 0x12uy; 0x18uy; 0x24uy |],
            Ie.make Ie.EXT_RATES [| 0x30uy; 0x48uy; 0x60uy; 0x6cuy |]
        else
            Ie.make Ie.SUPP_RATES [| 0x8cuy; 0x12uy; 0x98uy; 0x24uy; 0xb0uy; 0x48uy; 0x60uy; 0x6cuy |], [||]

    let htCap () =
        let d = Array.zeroCreate<byte> 26
        Le.w16 d 0 0x01efu       // LDPC, 40 MHz, SM-PS disabled, GF, SGI20/40
        d.[2] <- 0x17uy          // A-MPDU 64k, 8 us
        d.[3] <- 0xffuy; d.[4] <- 0xffuy   // MCS 0-15
        Ie.make Ie.HT_CAP d

    let probeReq (req: ScanReq) (band: Band) (ch: int) (ssid: byte[]) =
        let src = match req.RandomMac with Some m -> m | None -> (match fw.Owns |> Array.tryFind (fun o -> o.Active) with Some o -> o.Addr | None -> mac)
        let hdr = Array.zeroCreate<byte> 24
        hdr.[0] <- 0x40uy
        Buffer.BlockCopy(Mac.broadcast, 0, hdr, 4, 6)
        Buffer.BlockCopy(src, 0, hdr, 10, 6)
        Buffer.BlockCopy(req.Bssid, 0, hdr, 16, 6)
        seqCtl <- (seqCtl + 1) &&& 0xFFF
        Le.w16 hdr 22 (uint32 (seqCtl <<< 4))
        let r, x = rates band
        let ds = if band = Band.B2G4 then Ie.make Ie.DS_PARAMS [| byte ch |] else [||]
        Array.concat [ hdr; Ie.make Ie.SSID ssid; r; x; ds; req.Ies; (if band <> Band.B6G then htCap () else [||]) ]

    let scanDone (req: ScanReq) (aborted: bool) =
        let w = LeWriter()
        w.U8 req.SeqNum; w.U8 0; w.U8 0; w.U8 0
        w.U8 completed; w.U8 (if aborted then 0 else 2); w.U8 2; w.U8 0
        w.U32 (uint32 (bcn2g + bcn5g))
        w.U8 (if req.Sched then 1 else 0); w.Zero 3
        w.U8 0; w.Zero 3
        let n = min 64 chans.Length
        let chArr = Array.zeroCreate<byte> 64
        chans |> List.truncate n |> List.iteri (fun i (_, c) -> chArr.[i] <- byte c)
        w.Bytes chArr
        for i in 0 .. 63 do
            let dwell = if i < n then req.DwellMs else 0
            w.U16 (if i < n then (dwell &&& 0xFF) <<< 8 else 0)
        let bp = Array.zeroCreate<byte> 64
        for i in 0 .. (min 64 perChanSeen.Count) - 1 do bp.[i] <- byte (min 255 perChanSeen.[i])
        w.Bytes bp
        w.Zero 64
        w.U32 (uint32 bcn2g); w.U32 (uint32 bcn5g)
        w.ToArray()

    let finish (aborted: bool) =
        match cur with
        | None -> ()
        | Some req ->
            if not (isNull timer) then (timer.Dispose(); timer <- null)
            cur <- None
            radio.Scanning <- false
            radio.ScanAddr <- null
            radio.SetScanChannel None
            log 0 ($"""{(if req.Sched then "sched " else "")}scan {req.SeqNum} {(if aborted then "aborted" else "done")}: {completed}/{chans.Length} channels, {bcn2g + bcn5g} beacons/probe responses, {probesSent} probe requests""")
            if not aborted then
                if req.Sched then
                    if schedFound then fw.Emit(Mcu.event Mcu.EV_SCHED_SCAN_DONE 0 0 0 [| byte req.SeqNum; 0uy; 0uy; 0uy |])   // {seq_num, status 0 = ssid found}
                else fw.Emit(Mcu.event Mcu.EV_SCAN_DONE 0 0 0 (scanDone req false))

    let rec visit () =
        match cur with
        | None -> ()
        | Some req ->
            if idx > 0 then perChanSeen.Add seenOnChan
            if idx >= chans.Length then finish false
            else
                let (band, ch) = chans.[idx]
                idx <- idx + 1
                seenOnChan <- 0
                let chan = Channel.make band ch
                radio.SetScanChannel(Some chan)
                let flags = radio.ChanFlags(band, ch)
                // 6 GHz (802.11ax-2021 26.17.2.3): probe requests only on preferred scanning
                // channels, and only after the probe delay (20 TU) in which unsolicited probe
                // responses / FILS discovery may arrive; other 6 GHz channels are scanned passively
                // (mt7921 passes no RNR-derived BSSID list that would allow a directed probe).
                let is6g = band = Band.B6G
                let psc = is6g && ch % 16 = 5
                if is6g && not psc then passive6g <- passive6g + 1
                let passive = not req.Active || flags &&& 2u <> 0u || flags &&& 8u <> 0u || (is6g && not psc)
                let dwell = if req.DwellMs > 0 then req.DwellMs elif passive then 110 else (if is6g then 60 else 40)
                if not passive then
                    let ssids = if req.Ssids.IsEmpty then [ [||] ] else req.Ssids
                    let n = max 1 req.ProbeNum
                    let probeDelayNs = if is6g then 20_480_000L else 2_000_000L
                    clock.Schedule(clock.NowNs() + probeDelayNs, fun () ->
                        match cur with
                        | Some j when obj.ReferenceEquals(j, req) && radio.Tuned = Some chan ->
                            for s in ssids do
                                for _ in 1 .. n do
                                    let f = probeReq req band ch s
                                    let rate = if band = Band.B2G4 then Legacy 1000 else Legacy 6000
                                    match radio.Transmit(f, rate, true, 1) with
                                    | Some _ ->
                                        probesSent <- probesSent + 1
                                        if is6g then probes6g <- probes6g + 1
                                    | None -> ()
                        | _ -> ()) |> ignore
                completed <- completed + 1
                timer <- clock.Schedule(clock.NowNs() + int64 dwell * 1_000_000L, fun () -> timer <- null; visit ())

    let start (req: ScanReq) =
        if cur.IsSome then lint "scan started while another is running"
        let allowed, refused = req.Channels |> List.partition (fun (b, c) -> radio.Allowed(b, c))
        if not refused.IsEmpty then
            log 0 ($"scan: {refused.Length} requested channels are outside the channel domain '{radio.Alpha2}' and skipped")
        chans <- allowed
        idx <- 0; completed <- 0; bcn2g <- 0; bcn5g <- 0; probesSent <- 0
        perChanSeen.Clear()
        cur <- Some req
        scans <- scans + 1
        radio.Scanning <- true
        radio.ScanAddr <- (match req.RandomMac with Some m -> m | None -> null)
        log 0 ($"""{(if req.Sched then "sched " else "")}scan {req.SeqNum}: {(if req.Active then "active" else "passive")} {chans.Length} channels, ssids [{String.Join(",", req.Ssids |> List.map Text.Encoding.UTF8.GetString)}], ies {req.Ies.Length}B{(if req.RandomMac.IsSome then ", random MAC" else "")}""")
        let six = chans |> List.filter (fun (b, _) -> b = Band.B6G) |> List.map snd
        if not six.IsEmpty then
            let npsc = six |> List.filter (fun c -> c % 16 = 5) |> List.length
            log 0 ($"scan {req.SeqNum}: 6 GHz channels [{String.Join(',', six)}] ({npsc} PSC, {six.Length - npsc} non-PSC)")
        // the firmware starts after it has processed the command
        timer <- clock.Schedule(clock.NowNs() + 1_000_000L, fun () -> timer <- null; visit ())

    let readSsids (p: byte[]) (off: int) (n: int) =
        [ for i in 0 .. n - 1 do
            let o = off + 36 * i
            let l = int (Le.u32 p o)
            if l > 32 then lint ($"scan ssid length {l}")
            yield p.[o + 4 .. o + 3 + min 32 l] ]

    let readChans (p: byte[]) (off: int) (n: int) =
        [ for i in 0 .. n - 1 do
            let b = match int p.[off + 2 * i] with 1 -> Band.B2G4 | 3 -> Band.B6G | _ -> Band.B5G
            yield (b, int p.[off + 2 * i + 1]) ]

    let schedTick () =
        match schedReq with
        | Some r when schedOn && cur.IsNone && not (radio.Tuned.IsNone && radio.OpChannel.IsSome) ->
            schedFound <- false
            start r
        | _ -> ()

    member _.Scanning = cur.IsSome
    member _.Scans = scans

    /// Every frame the radio passed up: count beacons / probe responses.
    member _.OnRx (frame: byte[]) (info: RxInfo) =
        match cur with
        | Some req when frame.Length >= 24 && (frame.[0] = 0x80uy || frame.[0] = 0x50uy) ->
            seenOnChan <- seenOnChan + 1
            if info.Channel.Band = Band.B2G4 then bcn2g <- bcn2g + 1 else bcn5g <- bcn5g + 1
            if req.Sched && not schedFound then
                let s = ssidOf frame
                if not (isNull s) && (schedMatch.IsEmpty || schedMatch |> List.exists (fun m -> Mac.eq m s)) then
                    schedFound <- true
        | _ -> ()

    member this.OnCe(c: McuCmd) : bool =
        let p = c.Payload
        match c.Cid with
        | 0x03 ->   // START_HW_SCAN
            if p.Length < 1186 then
                fw.ProtoErr ($"START_HW_SCAN payload {p.Length} bytes (expected 1186)")
            else
                let chType = int p.[158]
                let n = int p.[159]
                let extN = int p.[826]
                let channels =
                    if chType = 4 then readChans p 160 (min 32 n) @ readChans p 830 (min 32 extN)
                    else allChannels chType
                let iesLen = int (Le.u16 p 224)
                let func = int p.[6]
                let req =
                    { SeqNum = int p.[0]; BssIdx = int p.[1]; Active = p.[2] = 1uy
                      Ssids = readSsids p 8 (min 4 (int p.[4])) @ readSsids p 894 (min 6 (int p.[827]))
                      ProbeNum = int p.[5]; Func = func; Channels = channels
                      Ies = p.[226 .. 225 + min 600 iesLen]
                      Bssid = p.[1110 .. 1115]
                      RandomMac = (if func &&& 1 <> 0 then Some p.[1116 .. 1121] else None)
                      DwellMs = int (Le.u16 p 154); Sched = false }
                if iesLen > 600 then fw.ProtoErr ($"START_HW_SCAN ies_len {iesLen}")
                start req
            fw.Reply(c, [||]); true
        | 0x1b ->   // CANCEL_HW_SCAN {seq_num, is_ext_channel, rsv[2]}
            (match cur with
             | Some r when not r.Sched -> finish true
             | _ -> ())
            fw.Reply(c, [||]); true
        | 0x62 ->   // SCHED_SCAN_REQ
            if p.Length < 8 then fw.ProtoErr "SCHED_SCAN_REQ too short"
            else
                // {version seq stop_on_match ssids_num match_num pad ie_len} ssids[10] match[16] channel_type channels_num intervals_num scan_func ...
                let nSsid = min 10 (int p.[3])
                let nMatch = min 16 (int p.[4])
                let ssids = readSsids p 8 nSsid
                let mOff = 8 + 36 * 10
                schedMatch <-
                    [ for i in 0 .. nMatch - 1 do
                        let o = mOff + 40 * i
                        if o + 40 <= p.Length then
                            let l = min 32 (int p.[o + 36])
                            yield p.[o + 4 .. o + 3 + l] ]
                let cOff = mOff + 40 * 16
                let chType = if cOff < p.Length then int p.[cOff] else 0
                let nCh = if cOff + 1 < p.Length then int p.[cOff + 1] else 0
                let nInt = if cOff + 2 < p.Length then int p.[cOff + 2] else 0
                let func = if cOff + 3 < p.Length then int p.[cOff + 3] else 0
                let chList = if chType = 4 then readChans p (cOff + 4) (min 64 nCh) else allChannels chType
                let intOff = cOff + 4 + 64 * 2
                schedIntervalS <- (if nInt > 0 && intOff + 2 <= p.Length then max 1 (int (Le.u16 p intOff)) else 30)
                schedReq <-
                    Some { SeqNum = int p.[1]; BssIdx = 0; Active = nSsid > 0; Ssids = ssids; ProbeNum = 2; Func = func
                           Channels = chList; Ies = [||]; Bssid = Mac.broadcast; RandomMac = None; DwellMs = 0; Sched = true }
                log 0 ($"sched scan req: {nSsid} ssids, {nMatch} match sets, {chList.Length} channels, interval {schedIntervalS} s")
            fw.Reply(c, [||]); true
        | 0x61 ->   // SCHED_SCAN_ENABLE {active, rsv[3]}
            let on = p.Length > 0 && p.[0] = 0uy   // the driver sends active = !enable
            schedOn <- on && schedReq.IsSome
            if not (isNull schedTimer) then (schedTimer.Dispose(); schedTimer <- null)
            if schedOn then
                let rec arm () =
                    schedTimer <- clock.Schedule(clock.NowNs() + int64 schedIntervalS * 1_000_000_000L, fun () ->
                        if schedOn then (schedTick (); arm ()))
                schedTick ()
                arm ()
            else
                (match cur with Some r when r.Sched -> finish true | _ -> ())
            log 0 ("sched scan " + (if schedOn then "enabled" else "disabled"))
            fw.Reply(c, [||]); true
        | _ -> false

    member _.Reset() =
        if not (isNull timer) then (timer.Dispose(); timer <- null)
        if not (isNull schedTimer) then (schedTimer.Dispose(); schedTimer <- null)
        cur <- None; schedOn <- false; schedReq <- None
        radio.Scanning <- false

    member _.Summary() = $"scans={scans} probes6g={probes6g} passive6g={passive6g}"
