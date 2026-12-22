/// An access point of the emulated environment: beacons, probe responses,
/// open / SAE authentication, (re)association, the 4-way and group key
/// handshakes (WPA2-PSK, WPA3-SAE, PMF/BIP), CCMP data, and an 802.11 <->
/// Ethernet bridge onto the uplink (QEMU user-net behind the device model).
namespace FakeWifi.Air

open System
open System.Collections.Generic
open System.Security.Cryptography

type Security =
    | Open
    | Wpa2 of passphrase: string
    | Wpa3 of sae: string
    | Wpa23 of mixed: string

type ApSpec =
    { Ssid: string
      Bssid: byte[]
      Channel: Channel
      Security: Security
      BeaconTu: int
      DtimPeriod: int
      Hidden: bool
      TxPowerDbm: int
      /// 0 = PMF off, 1 = capable, 2 = required (WPA3 forces 2)
      Pmf: int
      /// SAE password element method: 0 hunting-and-pecking only, 1 H2E only, 2 both
      SaePwe: int
      /// Require SAE anti-clogging token challenge (status 76) before accepting commit
      SaeAntiClog: bool }

type IUplink =
    /// Hand an Ethernet frame to the wired side; false = dropped.
    abstract Send : eth: byte[] -> bool

/// Per-station state at the AP.
type ApSta(mac: byte[]) =
    member _.Mac = mac
    member val Aid = 0 with get, set
    /// 0 none, 1 authenticated, 2 associated, 3 authorized (4-way done or open)
    member val State = 0 with get, set
    member val Akm = 0 with get, set
    member val Mfp = false with get, set
    member val Qos = false with get, set
    /// highest HE-MCS (1 SS) both sides support, from the STA's HE capabilities at
    /// association; -1 = the STA is not HE (data then goes out as HT)
    member val HeMcs = -1 with get, set
    member val Pmk : byte[] = null with get, set
    member val Pmkid : byte[] = null with get, set
    /// true when the current authentication was SAE (PMK fresh), false for open
    member val SaeAuthed = false with get, set
    member val Anonce : byte[] = null with get, set
    member val Kck : byte[] = null with get, set
    member val Kek : byte[] = null with get, set
    member val Tk : byte[] = null with get, set
    member val Replay = 0UL with get, set
    member val TxPn = 0UL with get, set
    member val RxPn = Array.zeroCreate<uint64> 17 with get
    member val RxMgmtPn = 0UL with get, set
    member val HsStep = 0 with get, set
    member val HsTries = 0 with get, set
    member val HsTimer : IDisposable = null with get, set
    member val PendingIgtkRekey = false with get, set
    member val PowerSave = false with get, set
    member val PsBuffer = Queue<byte[]>() with get
    member val SeqCtl = -1 with get, set
    member val Sae : obj = null with get, set
    member val LastRxNs = 0L with get, set
    member val RxBytes = 0L with get, set
    member val TxBytes = 0L with get, set

type AccessPoint(medium: Medium, uplink: IUplink, spec0: ApSpec) as this =
    let clock = medium.Clock
    let log (lvl: int) (msg: string) = medium.Log.Log(lvl, $"ap[{spec0.Ssid}]: {msg}")
    let mutable spec = spec0
    let stas = Dictionary<string, ApSta>()
    /// PMKSA cache (hostapd keeps it apart from STA entries): STA MAC -> (PMK, PMKID)
    let pmksa = Dictionary<string, byte[] * byte[]>()
    let mutable mgmtSeq = 0
    let dataSeq = Array.zeroCreate<int> 17
    let mutable nextAid = 1
    let mutable beaconTimer : IDisposable = null
    let mutable enabled = true
    let tsfOffset = int64 (BitConverter.ToUInt16(spec0.Bssid, 4)) * 1_000_003L
    let rng = RandomNumberGenerator.Create()
    let random (n: int) = (let b = Array.zeroCreate<byte> n in rng.GetBytes b; b)
    let mutable gtk = random 16
    let mutable igtk = random 16
    let mutable gtkId = 1
    let mutable igtkId = 4
    let mutable groupPn = 0UL
    let mutable ipn = 0UL
    let mutable dtimCount = 0
    /// group-addressed frames held while any associated STA dozes (sent after the DTIM beacon)
    let groupBuf = Queue<byte[]>()
    let mutable beacons = 0L
    let mutable port : RadioPort = null
    let ssidBytes () = Text.Encoding.UTF8.GetBytes spec.Ssid
    let passphrase () =
        match spec.Security with
        | Open -> ""
        | Wpa2 p | Wpa3 p | Wpa23 p -> p
    let akms () =
        match spec.Security with
        | Open -> []
        | Wpa2 _ -> (if spec.Pmf = 2 then [ Suite.AKM_PSK256 ] else [ Suite.AKM_PSK ])
        | Wpa3 _ -> [ Suite.AKM_SAE ]
        | Wpa23 _ -> [ Suite.AKM_PSK; Suite.AKM_SAE ]
    let pmfMode () = match spec.Security with Wpa3 _ -> 2 | Wpa23 _ -> max 1 spec.Pmf | _ -> spec.Pmf
    let rsnCaps () = match pmfMode () with 2 -> 0xC0 | 1 -> 0x80 | _ -> 0
    let rsne () =
        if spec.Security = Open then [||]
        else Ie.make Ie.RSN (Suite.rsne Suite.CCMP [ Suite.CCMP ] (akms ()) (rsnCaps ()) None)
    let is2g () = spec.Channel.Band = Band.B2G4
    let mgmtRate () = if is2g () then Legacy 1000 else Legacy 6000
    let dataRate () = Ht(7, 20, false)
    let tsfUs () = clock.NowNs() / 1000L + tsfOffset

    let capInfo () =
        let mutable c = 0x0001                       // ESS
        if spec.Security <> Open then c <- c ||| 0x0010
        if is2g () then c <- c ||| 0x0020 ||| 0x0400 // short preamble, short slot
        c
    let ratesIes () =
        if is2g () then
            [ Ie.make Ie.SUPP_RATES [| 0x82uy; 0x84uy; 0x8Buy; 0x96uy; 0x0Cuy; 0x12uy; 0x18uy; 0x24uy |]
              Ie.make Ie.EXT_RATES [| 0x30uy; 0x48uy; 0x60uy; 0x6Cuy |] ]
        else [ Ie.make Ie.SUPP_RATES [| 0x8Cuy; 0x12uy; 0x98uy; 0x24uy; 0xB0uy; 0x48uy; 0x60uy; 0x6Cuy |] ]
    let htCap () =
        let d = Array.zeroCreate<byte> 26
        d.[0] <- 0x6Cuy; d.[1] <- 0x01uy             // SGI20/40, SMPS disabled, RX STBC 1
        d.[2] <- 0x17uy                              // A-MPDU 64K, density 8us
        d.[3] <- 0xFFuy; d.[4] <- 0xFFuy             // MCS 0-15
        Ie.make Ie.HT_CAP d
    /// VHT capabilities / operation on 5 GHz: an 802.11ax AP on 5 GHz is also VHT
    /// (mac80211 keeps HE off on 5 GHz when the AP shows no VHT). Max MPDU 3895,
    /// no SGI/LDPC/beamforming; Rx/Tx VHT-MCS map 2 SS MCS 0-9 (0xFFFA); operation
    /// width 0 = 20/40 MHz per the HT operation, basic set 1 SS MCS 0-7.
    let vhtIes () =
        if spec.Channel.Band = Band.B5G then
            Array.append
                (Ie.make Ie.VHT_CAP [| 0uy; 0uy; 0uy; 0uy; 0xFAuy; 0xFFuy; 0uy; 0uy; 0xFAuy; 0xFFuy; 0uy; 0uy |])
                (Ie.make Ie.VHT_OPER [| 0uy; 0uy; 0uy; 0xFCuy; 0xFFuy |])
        else [||]
    let htOper () =
        let d = Array.zeroCreate<byte> 22
        d.[0] <- byte spec.Channel.Number
        Ie.make Ie.HT_OPER d
    let countryIe () =
        let trip =
            match spec.Channel.Band with
            | Band.B2G4 -> [| 1uy; 13uy; 20uy |]
            | Band.B5G -> [| 36uy; 4uy; 23uy; 52uy; 4uy; 23uy; 100uy; 12uy; 30uy; 149uy; 5uy; 30uy |]
            | _ -> [| 201uy; 1uy; 133uy |]
        Ie.make Ie.COUNTRY (Array.append "DE "B trip)
    /// HE capabilities / operation (+ 6 GHz operation info and HE 6 GHz band
    /// capabilities on 6 GHz, where HE is mandatory): 20 MHz, 2 SS, MCS 0-11.
    let heIes () =
        let is6 = spec.Channel.Band = Band.B6G
        let heCap =
            Ie.makeExt 35 (Array.concat [
                [| 0x01uy; 0x00uy; 0x08uy; 0x12uy; 0x00uy; 0x10uy |]                  // HE MAC capabilities
                // HE PHY capabilities. Byte 6 bit 7 (PPE Thresholds Present) stays clear:
                // this element carries no PPE field, and with the bit set mac80211's
                // ieee80211_he_capa_size_ok drops the whole HE capability (6 GHz then refused)
                [| 0x00uy; 0x20uy; 0x02uy; 0xC0uy; 0x0Fuy; 0x03uy; 0x15uy; 0x18uy; 0x00uy; 0xCCuy; 0x00uy |]
                [| 0xFAuy; 0xFFuy; 0xFAuy; 0xFFuy |] ])                                   // <=80 MHz rx/tx MCS map
        let ch = spec.Channel.Number
        let oper =
            let p = 0x3FF0 ||| (if is6 then 0x20000 else 0)
            Array.concat [
                [| byte p; byte (p >>> 8); byte (p >>> 16); 0x01uy; 0xFCuy; 0xFFuy |]
                (if is6 then [| byte ch; 0x00uy; byte ch; 0x00uy; 6uy |] else [||]) ]
        Array.concat [
            yield heCap
            yield Ie.makeExt 36 oper
            if is6 then yield Ie.makeExt 59 [| 0xB8uy; 0x06uy |] ]
    let extCap () = Ie.make Ie.EXT_CAP [| 0x04uy; 0x00uy; 0x00uy; 0x02uy; 0x00uy; 0x00uy; 0x00uy; 0x40uy |]
    let rsnxe () =
        match spec.Security with
        | Wpa3 _ | Wpa23 _ when spec.SaePwe >= 1 -> Ie.make Ie.RSNX [| 0x20uy |]    // SAE H2E
        | _ -> [||]
    let wmmParam () =
        // WMM parameter element (vendor 00-50-F2 type 2 subtype 1)
        Ie.make Ie.VENDOR [| 0x00uy; 0x50uy; 0xF2uy; 0x02uy; 0x01uy; 0x01uy; 0x00uy; 0x00uy
                             0x03uy; 0xA4uy; 0x00uy; 0x00uy; 0x27uy; 0xA4uy; 0x00uy; 0x00uy
                             0x42uy; 0x43uy; 0x5Euy; 0x00uy; 0x62uy; 0x32uy; 0x2Fuy; 0x00uy |]
    /// TIM (IEEE 802.11-2020 9.4.2.5): bitmap control bit 0 = group traffic buffered
    /// (DTIM beacons only), bits 1-7 = N1/2; partial virtual bitmap = octets N1..N2
    /// of the AID bitmap of dozing STAs with buffered unicast.
    let timIe () =
        let aids =
            [ for st in stas.Values do
                if st.State >= 3 && st.PowerSave && st.PsBuffer.Count > 0 && st.Aid > 0 && st.Aid < 2008 then yield st.Aid ]
        let bmp = Array.zeroCreate<byte> 251
        for a in aids do bmp.[a / 8] <- bmp.[a / 8] ||| (1uy <<< (a % 8))
        let group = dtimCount = 0 && groupBuf.Count > 0
        let ctl0 = if group then 1uy else 0uy
        if aids.IsEmpty then Ie.make Ie.TIM [| byte dtimCount; byte spec.DtimPeriod; ctl0; 0uy |]
        else
            let first = aids |> List.map (fun a -> a / 8) |> List.min
            let last = aids |> List.map (fun a -> a / 8) |> List.max
            let n1 = first &&& ~~~1                          // N1 is even
            Ie.make Ie.TIM (Array.append [| byte dtimCount; byte spec.DtimPeriod; ctl0 ||| byte n1 |] bmp.[n1 .. last])
    let commonIes (forBeacon: bool) =
        let ssidIe = if forBeacon && spec.Hidden then Ie.make Ie.SSID [||] else Ie.make Ie.SSID (ssidBytes ())
        let r = ratesIes ()
        Array.concat [
            yield ssidIe
            yield r.Head
            if spec.Channel.Band = Band.B2G4 then yield Ie.make Ie.DS_PARAMS [| byte spec.Channel.Number |]
            if forBeacon then yield timIe ()
            yield countryIe ()
            if is2g () then yield Ie.make Ie.ERP [| 0uy |]
            yield! r.Tail
            yield rsne ()
            if spec.Channel.Band <> Band.B6G then
                yield htCap ()
                yield htOper ()
            yield vhtIes ()
            yield extCap ()
            yield heIes ()
            yield rsnxe ()
            yield wmmParam () ]
    let fixedFields () =
        let b = Array.zeroCreate<byte> 12
        BitConverter.TryWriteBytes(Span(b, 0, 8), tsfUs ()) |> ignore
        b.[8] <- byte spec.BeaconTu; b.[9] <- byte (spec.BeaconTu >>> 8)
        let c = capInfo ()
        b.[10] <- byte c; b.[11] <- byte (c >>> 8)
        b

    let nextSeq () = (mgmtSeq <- (mgmtSeq + 1) &&& 0xFFF; mgmtSeq)
    let send (frame: byte[]) (rate: PhyRate) =
        if enabled && not (isNull port) then
            port.Transmit(frame, { Rate = rate; PowerDbm = spec.TxPowerDbm; MaxAttempts = 4; NoAck = Mac.isGroup frame.[4..9] })
            |> ignore
    /// transmit after SIFS-ish delay (not re-entrantly from Receive)
    let sendSoon (frame: byte[]) (rate: PhyRate) =
        clock.Schedule(clock.NowNs() + 30_000L, fun () -> send frame rate) |> ignore

    let staKey (m: byte[]) = Mac.str m

    // --------------------------------------------------- protected frames
    /// Encrypt a frame (header + plaintext body) for STA with its TK.
    let protectUnicast (sta: ApSta) (hdr: byte[]) (body: byte[]) =
        hdr.[1] <- hdr.[1] ||| Fc.PROTECTED
        sta.TxPn <- sta.TxPn + 1UL
        Array.append hdr (Ccmp.encrypt hdr body sta.Tk sta.TxPn 0)

    let sendMgmtTo (sta: ApSta) (fc0: byte) (body: byte[]) =
        let hdr = Mgmt.header fc0 sta.Mac spec.Bssid spec.Bssid (nextSeq ())
        let robust = fc0 = Fc.DEAUTH || fc0 = Fc.DISASSOC || fc0 = Fc.ACTION
        if robust && sta.Mfp && not (isNull sta.Tk) && sta.State >= 3 then sendSoon (protectUnicast sta hdr body) (mgmtRate ())
        else sendSoon (Array.append hdr body) (mgmtRate ())

    let sendData (sta: ApSta) (eth: byte[]) (tid: int) =
        let q = if sta.Qos then Some tid else None
        let t = if sta.Qos then tid else 16
        dataSeq.[t] <- (dataSeq.[t] + 1) &&& 0xFFF
        let f = Data.to80211 eth spec.Bssid false q dataSeq.[t]
        let hl = if sta.Qos then 26 else 24
        let frame =
            if not (isNull sta.Tk) then protectUnicast sta f.[0 .. hl - 1] f.[hl..]
            else f
        sta.TxBytes <- sta.TxBytes + int64 eth.Length
        send frame (if sta.HeMcs >= 0 then He(sta.HeMcs, 1, 20, 0) else dataRate ())

    let sendGroupData (eth: byte[]) =
        dataSeq.[16] <- (dataSeq.[16] + 1) &&& 0xFFF
        let f = Data.to80211 eth spec.Bssid false None dataSeq.[16]
        let frame =
            if spec.Security <> Open then
                let hdr = f.[0..23]
                hdr.[1] <- hdr.[1] ||| Fc.PROTECTED
                groupPn <- groupPn + 1UL
                Array.append hdr (Ccmp.encrypt hdr f.[24..] gtk groupPn gtkId)
            else f
        send frame (mgmtRate ())

    // ---------------------------------------------------------- 4-way handshake
    let micLen = 16
    let keyVer (sta: ApSta) = match sta.Akm with 2 -> 2 | 6 -> 3 | _ -> 0
    let sendEapol (sta: ApSta) (k: EapolKey) =
        let frame = Eapol.build k
        let frame =
            if k.Info &&& KeyInfo.MIC <> 0 then
                Eapol.setMic micLen frame (Kdf.eapolMic sta.Kck (keyVer sta) frame)
            else frame
        let eth = Array.concat [ sta.Mac; spec.Bssid; [| 0x88uy; 0x8Euy |]; frame ]
        // EAPOL goes out unprotected until the PTK is installed (Tk set after msg 4)
        sendData sta eth 7

    let sendGroup1 (includeIgtk: bool) (sta: ApSta) =
        sta.Replay <- sta.Replay + 1UL
        let useIgtk = includeIgtk && sta.Mfp
        sta.PendingIgtkRekey <- useIgtk
        let kd =
            if useIgtk then
                Array.concat [ Eapol.gtkKde gtkId gtk; Eapol.igtkKde igtkId ipn igtk ]
            else
                Eapol.gtkKde gtkId gtk
        let wrapped = KeyWrap.wrap sta.Kek (Eapol.pad kd)
        let rsc = Array.init 8 (fun i -> if i < 6 then byte (groupPn >>> (8 * i)) else 0uy)
        // IEEE 802.11-2020 12.7.7.2: Group Key M1 has pairwise=0, install=0, keyLen=0, nonce=0.
        sendEapol sta { Info = keyVer sta ||| KeyInfo.ACK ||| KeyInfo.MIC ||| KeyInfo.SECURE ||| KeyInfo.ENC_DATA
                        KeyLen = 0; Replay = sta.Replay; Nonce = Array.zeroCreate 32; Iv = Array.zeroCreate 16; Rsc = rsc
                        Mic = Array.zeroCreate micLen; Data = wrapped }
    let rec startHandshake (sta: ApSta) =
        sta.Anonce <- random 32
        sta.HsStep <- 1
        sta.HsTries <- 0
        sendMsg1 sta
    and sendMsg1 (sta: ApSta) =
        sta.Replay <- sta.Replay + 1UL
        let data =
            if isNull sta.Pmkid then [||]
            else Array.concat [ [| 0xDDuy; 20uy; 0x00uy; 0x0Fuy; 0xACuy; 4uy |]; sta.Pmkid ]
        sendEapol sta { Info = keyVer sta ||| KeyInfo.PAIRWISE ||| KeyInfo.ACK; KeyLen = 16; Replay = sta.Replay
                        Nonce = sta.Anonce; Iv = Array.zeroCreate 16; Rsc = Array.zeroCreate 8; Mic = Array.zeroCreate micLen; Data = data }
        armRetry sta
    and sendMsg3 (sta: ApSta) =
        sta.Replay <- sta.Replay + 1UL
        let kd = Array.concat [ rsne (); rsnxe (); Eapol.gtkKde gtkId gtk; (if sta.Mfp then Eapol.igtkKde igtkId ipn igtk else [||]) ]
        let wrapped = KeyWrap.wrap sta.Kek (Eapol.pad kd)
        let rsc = Array.init 8 (fun i -> if i < 6 then byte (groupPn >>> (8 * i)) else 0uy)
        sendEapol sta { Info = keyVer sta ||| KeyInfo.PAIRWISE ||| KeyInfo.INSTALL ||| KeyInfo.ACK ||| KeyInfo.MIC ||| KeyInfo.SECURE ||| KeyInfo.ENC_DATA
                        KeyLen = 16; Replay = sta.Replay; Nonce = sta.Anonce; Iv = Array.zeroCreate 16; Rsc = rsc
                        Mic = Array.zeroCreate micLen; Data = wrapped }
        armRetry sta
    and armRetry (sta: ApSta) =
        if not (isNull sta.HsTimer) then sta.HsTimer.Dispose()
        let step = sta.HsStep
        sta.HsTimer <- clock.Schedule(clock.NowNs() + 1_000_000_000L, fun () ->
            if sta.HsStep = step && sta.State = 2 then
                sta.HsTries <- sta.HsTries + 1
                if sta.HsTries >= 4 then
                    log 1 ($"{Mac.str sta.Mac}: 4-way handshake timeout at msg {step}")
                    this.Deauth(sta, 15)
                elif step = 1 then sendMsg1 sta
                else sendMsg3 sta)

    let handleEapol (sta: ApSta) (frame: byte[]) =
        match Eapol.parse micLen frame with
        | None -> log 1 "malformed EAPOL"
        | Some k when sta.HsStep = 1 && k.Info &&& KeyInfo.MIC <> 0 && k.Info &&& KeyInfo.SECURE = 0 && k.Replay = sta.Replay ->
            // message 2: derive PTK, check MIC
            let sha256 = sta.Akm <> Suite.AKM_PSK
            let ptk = Kdf.ptk sha256 sta.Pmk spec.Bssid sta.Mac sta.Anonce k.Nonce 384
            let kck = ptk.[0..15]
            let mic = Kdf.eapolMic kck (keyVer sta) (Eapol.zeroMic micLen frame)
            if not (CryptographicOperations.FixedTimeEquals(ReadOnlySpan mic.[0..15], ReadOnlySpan k.Mic)) then
                log 1 ($"{Mac.str sta.Mac}: msg 2 MIC mismatch (wrong passphrase?)")
            else
                sta.Kck <- kck; sta.Kek <- ptk.[16..31]
                sta.Tk <- null
                sta.HsStep <- 3
                sta.HsTries <- 0
                sta.Tk <- null
                this.PendingTk(sta, ptk.[32..47])
                sendMsg3 sta
        | Some k when sta.HsStep = 3 && k.Info &&& KeyInfo.MIC <> 0 && k.Info &&& KeyInfo.SECURE <> 0 && k.Replay = sta.Replay ->
            let mic = Kdf.eapolMic sta.Kck (keyVer sta) (Eapol.zeroMic micLen frame)
            if CryptographicOperations.FixedTimeEquals(ReadOnlySpan mic.[0..15], ReadOnlySpan k.Mic) then
                sta.HsStep <- 4
                if not (isNull sta.HsTimer) then sta.HsTimer.Dispose(); sta.HsTimer <- null
                this.InstallTk sta
                sta.State <- 3
                log 0 ($"{Mac.str sta.Mac}: 4-way handshake complete (AKM {sta.Akm}, PMF {sta.Mfp})")
            else log 1 ($"{Mac.str sta.Mac}: msg 4 MIC mismatch")
        | Some k when sta.State >= 3 && sta.HsStep = 4 && k.Info &&& KeyInfo.PAIRWISE = 0 && k.Info &&& KeyInfo.MIC <> 0 && k.Info &&& KeyInfo.SECURE <> 0 && k.Replay = sta.Replay ->
            let mic = Kdf.eapolMic sta.Kck (keyVer sta) (Eapol.zeroMic micLen frame)
            if CryptographicOperations.FixedTimeEquals(ReadOnlySpan mic.[0..15], ReadOnlySpan k.Mic) then
                if sta.PendingIgtkRekey then
                    sta.PendingIgtkRekey <- false
                    log 0 ($"{Mac.str sta.Mac}: IGTK rekey complete (key id {igtkId})")
                else
                    log 0 ($"{Mac.str sta.Mac}: GTK rekey complete (key id {gtkId})")
            else log 1 ($"{Mac.str sta.Mac}: group key msg 2 MIC mismatch")
        | Some k -> log 1 ($"{Mac.str sta.Mac}: unexpected EAPOL-Key info 0x{k.Info:x4} at step {sta.HsStep}")

    let pendingTk = Dictionary<string, byte[]>()

    // ---------------------------------------------------------------- RX
    let assocResp (sta: ApSta) (fc0: byte) (status: int) (extra: byte[]) =
        let w = List<byte>()
        let c = capInfo ()
        w.AddRange [| byte c; byte (c >>> 8); byte status; byte (status >>> 8); byte sta.Aid; byte ((sta.Aid >>> 8) ||| 0xC0) |]
        for r in ratesIes () do w.AddRange r
        if spec.Channel.Band <> Band.B6G then
            w.AddRange(htCap ()); w.AddRange(htOper ())
        w.AddRange(vhtIes ())
        w.AddRange(extCap ())
        w.AddRange(heIes ())
        w.AddRange(wmmParam ())
        w.AddRange extra
        sendMgmtTo sta fc0 (w.ToArray())

    let onProbeReq (f: Frame) =
        let ies = Ie.parse f.Bytes 24
        let ssid = Ie.find Ie.SSID ies |> Option.defaultValue [||]
        let mine = ssidBytes ()
        if (ssid.Length = 0 && not spec.Hidden) || Mac.eq ssid mine then
            if Mac.isGroup f.A3 || Mac.eq f.A3 spec.Bssid then
                let body = Array.append (fixedFields ()) (commonIes false)
                sendSoon (Array.append (Mgmt.header Fc.PROBE_RESP f.A2 spec.Bssid spec.Bssid (nextSeq ())) body) (mgmtRate ())

    let getSta (m: byte[]) =
        match stas.TryGetValue(staKey m) with
        | true, s -> s
        | _ -> let s = ApSta(Array.copy m) in stas.[staKey m] <- s; s

    let onAuth (f: Frame) =
        let b = f.Body
        if b.Length >= 6 then
            let alg = int b.[0] ||| (int b.[1] <<< 8)
            let trans = int b.[2] ||| (int b.[3] <<< 8)
            let sta = getSta f.A2
            match alg with
            | 0 when trans = 1 ->
                // hostapd's default auth_algs includes open even on an SAE BSS: an STA with
                // a PMKSA authenticates open and presents the PMKID at association
                sta.SaeAuthed <- false
                if true then
                    if sta.State >= 2 && sta.Mfp then
                        // PMF: an authenticated association isn't torn down by an
                        // unprotected Authentication frame (the SA query path decides)
                        sendMgmtTo sta Fc.AUTH (Mgmt.auth 0 2 0 [||])
                    else
                        sta.State <- 1; sta.Tk <- null; sta.HsStep <- 0
                        sendMgmtTo sta Fc.AUTH (Mgmt.auth 0 2 0 [||])
                else sendMgmtTo sta Fc.AUTH (Mgmt.auth 0 2 13 [||])
            | 3 ->
                match spec.Security with
                | Wpa3 p | Wpa23 p -> this.OnSae(sta, trans, f, p)
                | _ -> sendMgmtTo sta Fc.AUTH (Mgmt.auth 3 trans 13 [||])
            | _ -> sendMgmtTo sta Fc.AUTH (Mgmt.auth alg (trans + 1) 13 [||])

    let onAssoc (f: Frame) (reassoc: bool) =
        let sta = getSta f.A2
        let respFc = if reassoc then Fc.REASSOC_RESP else Fc.ASSOC_RESP
        let ies = Ie.parse f.Body (if reassoc then 10 else 4)
        if sta.State < 1 then
            // not authenticated: deauth with reason 6 (class 2 frame from nonauth STA)
            sendMgmtTo sta Fc.DEAUTH (Mgmt.reason 6)
        else
            let ssid = Ie.find Ie.SSID ies |> Option.defaultValue [||]
            let wmm = ies |> List.exists (fun (i, _, d) -> i = Ie.VENDOR && d.Length >= 4 && d.[0] = 0uy && d.[1] = 0x50uy && d.[2] = 0xF2uy && d.[3] = 2uy)
            if not (Mac.eq ssid (ssidBytes ())) then assocResp sta respFc 1 [||]
            else
                let status, akm, mfp =
                    if spec.Security = Open then 0, 0, false
                    else
                        match Ie.find Ie.RSN ies |> Option.bind Suite.parseRsne with
                        | None -> 43, 0, false                                  // invalid AKMP / no RSN
                        | Some r ->
                            let akm = r.Akms |> List.tryFind (fun a -> List.contains a (akms ()))
                            let mfpc = r.Caps &&& 0x80 <> 0
                            let mfpr = r.Caps &&& 0x40 <> 0
                            match akm with
                            | None -> 43, 0, false
                            | Some _ when not (List.contains Suite.CCMP r.Pairwise) -> 42, 0, false
                            | Some _ when pmfMode () = 2 && not mfpc -> 31, 0, false   // robust mgmt policy violation
                            | Some _ when mfpr && pmfMode () = 0 -> 31, 0, false
                            | Some a when a = Suite.AKM_SAE && not sta.SaeAuthed ->
                                // open auth: PMKSA caching; the PMKID must name a cached PMKSA
                                match pmksa.TryGetValue(staKey sta.Mac) with
                                | true, (pmk, pmkid) when r.Pmkids |> List.exists (fun x -> Mac.eq x pmkid) ->
                                    sta.Pmk <- pmk; sta.Pmkid <- pmkid; 0, a, (mfpc && pmfMode () >= 1)
                                | _ -> 53, 0, false                              // invalid PMKID
                            | Some a when a = Suite.AKM_SAE && (isNull sta.Pmk || sta.Akm <> Suite.AKM_SAE) -> 53, 0, false  // invalid PMKID
                            | Some a -> 0, a, (mfpc && pmfMode () >= 1)
                if status = 0 && sta.State >= 3 && sta.Mfp && not (isNull sta.Tk) then
                    // PMF: reject temporarily with SA Query (status 30 + Timeout Interval)
                    assocResp sta respFc 30 (Ie.make 56 [| 3uy; 0xE8uy; 0x03uy; 0uy; 0uy |])
                    this.SaQuery sta
                elif status <> 0 then
                    log 1 ($"{Mac.str sta.Mac}: association refused, status {status}")
                    assocResp sta respFc status [||]
                else
                    if sta.Aid = 0 then sta.Aid <- nextAid; nextAid <- nextAid + 1
                    sta.Qos <- wmm || (Ie.find Ie.HT_CAP ies).IsSome
                    // HE capabilities: MAC 6 + PHY 11, then the <=80 MHz Rx HE-MCS map;
                    // 1-SS field 0 = MCS 0-7, 1 = 0-9, 2 = 0-11, 3 = not supported
                    // (this AP's own map supports 0-11)
                    sta.HeMcs <-
                        match Ie.findExt 35 ies with
                        | Some d when d.Length >= 19 ->
                            match int d.[17] &&& 3 with 0 -> 7 | 1 -> 9 | 2 -> 11 | _ -> -1
                        | _ -> -1
                    sta.Akm <- akm
                    sta.Mfp <- mfp
                    sta.Tk <- null
                    for i in 0 .. 16 do sta.RxPn.[i] <- 0UL
                    sta.TxPn <- 0UL
                    // A new association does not inherit the sleeping station's
                    // pending Ethernet traffic, even when the AID is reused.
                    sta.PowerSave <- false
                    sta.PsBuffer.Clear()
                    sta.State <- 2
                    if akm = Suite.AKM_PSK || akm = Suite.AKM_PSK256 then
                        sta.Pmk <- Kdf.pskPmk (passphrase ()) (ssidBytes ())
                        sta.Pmkid <- null
                    assocResp sta respFc 0 [||]
                    log 0 ($"{Mac.str sta.Mac}: associated AID {sta.Aid} AKM {akm} PMF {mfp} QoS {sta.Qos}")
                    if spec.Security = Open then sta.State <- 3
                    else clock.Schedule(clock.NowNs() + 2_000_000L, fun () -> startHandshake sta) |> ignore

    let onData (f: Frame) =
        match stas.TryGetValue(staKey f.A2) with
        | true, sta when sta.State >= 2 && f.ToDs && Mac.eq f.A1 spec.Bssid ->
            sta.LastRxNs <- clock.NowNs()
            if sta.PowerSave <> f.PwrMgt then this.SetPowerSave(sta, f.PwrMgt)
            let hl = f.HdrLen
            let isNull' = f.Subtype &&& 4 <> 0
            let tid = if f.IsQos then f.Tid else 16
            // duplicate detection on retries
            let sc = (f.Seq <<< 4) ||| f.Frag
            if f.Retry && sc = sta.SeqCtl then ()
            else
            sta.SeqCtl <- sc
            if isNull' then ()
            else
            let body =
                if f.Protected then
                    if isNull sta.Tk then None
                    else
                        let ok, pn, pt = Ccmp.decrypt f.Bytes.[0 .. hl - 1] f.Bytes.[hl..] sta.Tk
                        if not ok then (log 1 ($"{Mac.str sta.Mac}: CCMP MIC failure"); None)
                        elif pn <= sta.RxPn.[tid] then (log 1 ($"{Mac.str sta.Mac}: replayed PN {pn} (last {sta.RxPn.[tid]}) tid {tid}"); None)
                        else sta.RxPn.[tid] <- pn; Some pt
                elif not (isNull sta.Tk) && not (Data.isEapol f.Body) then
                    log 1 ($"{Mac.str sta.Mac}: unprotected data frame after keys were installed, dropped"); None
                else Some f.Body
            match body with
            | None -> ()
            | Some b ->
                let amsdu = f.IsQos && (f.Bytes.[(if Hdr.hasA4 f.Bytes then 30 else 24)] &&& 0x80uy) <> 0uy
                let eths =
                    if amsdu then
                        Data.amsduSplit b |> List.choose (fun (da, sa, p) ->
                            if p.Length >= 8 then Some (Array.concat [ da; sa; p.[6..7]; p.[8..] ]) else None)
                    else (Data.to8023 f.Bytes hl b |> Option.toList)
                for eth in eths do
                    let etype = (int eth.[12] <<< 8) ||| int eth.[13]
                    if etype = Eapol.ETHERTYPE then handleEapol sta eth.[14..]
                    elif sta.State >= 3 then
                        sta.RxBytes <- sta.RxBytes + int64 eth.Length
                        let da = eth.[0..5]
                        match stas.TryGetValue(staKey da) with
                        | true, other when other.State >= 3 -> this.ToSta(other, eth)
                        | _ ->
                            if Mac.isGroup da then
                                for o in List.ofSeq stas.Values do
                                    if o.State >= 3 && not (obj.ReferenceEquals(o, sta)) then ()
                            uplink.Send eth |> ignore
                    else log 1 ($"{Mac.str sta.Mac}: data before authorization, dropped")
        | true, sta when sta.State < 2 ->
            // class 3 frame from a non-associated STA
            sendMgmtTo sta Fc.DEAUTH (Mgmt.reason 7)
        | _ -> ()

    let onDeauthDisassoc (f: Frame) =
        match stas.TryGetValue(staKey f.A2) with
        | true, sta ->
            let accept =
                if sta.Mfp && not (isNull sta.Tk) then
                    if f.Protected then
                        let hl = f.HdrLen
                        let ok, pn, _ = Ccmp.decrypt f.Bytes.[0 .. hl - 1] f.Bytes.[hl..] sta.Tk
                        ok && pn > sta.RxMgmtPn && (sta.RxMgmtPn <- pn; true)
                    else false
                else true
            if accept then
                let what = if f.TypeSub = Fc.DEAUTH then "deauthenticated" else "disassociated"
                log 0 ($"{Mac.str sta.Mac}: {what} by STA")
                if f.TypeSub = Fc.DEAUTH then stas.Remove(staKey f.A2) |> ignore
                else sta.State <- min sta.State 1; sta.Tk <- null
            else log 1 ($"{Mac.str sta.Mac}: unprotected deauth/disassoc ignored (PMF)")
        | _ -> ()

    let onAction (f: Frame) =
        match stas.TryGetValue(staKey f.A2) with
        | true, sta ->
            let body =
                if f.Protected && not (isNull sta.Tk) then
                    let hl = f.HdrLen
                    let ok, pn, pt = Ccmp.decrypt f.Bytes.[0 .. hl - 1] f.Bytes.[hl..] sta.Tk
                    if ok && pn > sta.RxMgmtPn then (sta.RxMgmtPn <- pn; Some pt) else None
                elif sta.Mfp && not (isNull sta.Tk) && f.Body.Length > 0 && f.Body.[0] = 8uy then None
                else Some f.Body
            match body with
            | Some b when b.Length >= 4 && b.[0] = 8uy && b.[1] = 0uy ->
                // SA Query request -> response with the same transaction id
                sendMgmtTo sta Fc.ACTION [| 8uy; 1uy; b.[2]; b.[3] |]
            | Some b when b.Length >= 2 && b.[0] = 3uy && b.[1] = 0uy && b.Length >= 9 ->
                // ADDBA request -> ADDBA response (success), echo token/params/timeout
                let resp = [| 3uy; 1uy; b.[2]; 0uy; 0uy; b.[3]; b.[4]; b.[5]; b.[6] |]
                sendMgmtTo sta Fc.ACTION resp
            | Some b when b.Length >= 2 && b.[0] = 3uy && b.[1] = 2uy -> ()   // DELBA
            | Some b when b.Length >= 1 && b.[0] = 8uy -> ()                 // SA query response
            | Some b when b.Length >= 1 -> log 1 ($"{Mac.str sta.Mac}: action category {b.[0]} ignored")
            | _ -> ()
        | _ -> ()

    let beacon () =
        if enabled then
            beacons <- beacons + 1L
            let body = Array.append (fixedFields ()) (commonIes true)
            let wasDtim = dtimCount = 0
            dtimCount <- (if dtimCount = 0 then spec.DtimPeriod - 1 else dtimCount - 1)
            send (Array.append (Mgmt.header Fc.BEACON Mac.broadcast spec.Bssid spec.Bssid (nextSeq ())) body) (mgmtRate ())
            // buffered group traffic goes out right after the DTIM beacon
            if wasDtim then
                while groupBuf.Count > 0 do sendGroupData (groupBuf.Dequeue())

    let rec scheduleBeacon () =
        let tu = int64 spec.BeaconTu * 1024_000L
        let now = clock.NowNs()
        let next = (now / tu + 1L) * tu + (tsfOffset % tu)
        beaconTimer <- clock.Schedule(next, fun () -> beacon (); scheduleBeacon ())

    let radio =
        { new IRadio with
            member _.Name = $"ap:{spec0.Ssid}"
            member _.WouldAck(ra) = enabled && ra.SequenceEqual(ReadOnlySpan spec.Bssid)
            member _.Receive(frame, info) =
                if enabled && frame.Length >= 10 then
                    let f = Frame(frame)
                    if f.IsMgmt && frame.Length >= 24 then
                        if f.TypeSub = Fc.PROBE_REQ then onProbeReq f
                        elif Mac.eq f.A1 spec.Bssid then
                            match f.TypeSub with
                            | t when t = Fc.AUTH -> onAuth f
                            | t when t = Fc.ASSOC_REQ -> onAssoc f false
                            | t when t = Fc.REASSOC_REQ -> onAssoc f true
                            | t when t = Fc.DEAUTH || t = Fc.DISASSOC -> onDeauthDisassoc f
                            | t when t = Fc.ACTION -> onAction f
                            | _ -> ()
                    elif f.IsData && frame.Length >= 24 then onData f
                    elif f.Type = 1 && f.TypeSub = Fc.PSPOLL && Mac.eq f.A1 spec.Bssid then
                        match stas.TryGetValue(staKey f.A2) with
                        | true, sta when sta.PsBuffer.Count > 0 -> this.FlushPs(sta, 1)
                        | _ -> () }

    do
        port <- medium.Attach radio
        port.Tune(Some spec0.Channel)
        scheduleBeacon ()

    member _.Spec = spec
    member _.Ssid = spec.Ssid
    member _.Bssid = spec.Bssid
    member _.Port = port
    member _.Beacons = beacons
    member _.Stations = stas.Values |> List.ofSeq
    member _.Enabled
        with get () = enabled
        and set v = enabled <- v; log 0 (if v then "on" else "off")
    member _.TxPowerDbm
        with get () = spec.TxPowerDbm
        and set v = spec <- { spec with TxPowerDbm = v }
    member _.Channel
        with get () = spec.Channel
        and set (c: Channel) = spec <- { spec with Channel = c }; port.Tune(Some c); log 0 ($"moved to {c}")
    member _.Gtk = gtk
    member _.GtkId = gtkId
    member _.Igtk = igtk
    member _.IgtkId = igtkId
    member _.Ipn = ipn

    /// Initiate an AP-driven Group Key handshake (GTK rekey) with every connected
    /// RSNA station (state >= 3). Returns the number of stations signalled.
    member _.RekeyGtk() : int =
        let targets =
            stas.Values
            |> Seq.filter (fun s -> s.State >= 3 && not (isNull s.Kck) && not (isNull s.Kek) && not (isNull s.Tk))
            |> List.ofSeq
        if spec.Security = Open || targets.IsEmpty then 0
        else
            gtk <- random 16
            gtkId <- (if gtkId = 1 then 2 else 1)
            groupPn <- 0UL
            for sta in targets do
                sendGroup1 false sta
            log 0 ($"GTK rekey initiated (key id {gtkId}) for {targets.Length} STA(s)")
            targets.Length

    /// Initiate an AP-driven Group Key handshake rotating IGTK (key id 4 <-> 5)
    /// with every connected PMF-enabled RSNA station (state >= 3, Mfp = true).
    /// The current GTK KDE is sent unchanged per IEEE 802.11-2020 12.7.7.2 so
    /// stations only install the rotated IGTK (allowing one-shot key-command
    /// fault injection to exercise the post-connect IGTK failure path directly).
    /// Returns the number of PMF stations signalled.
    member _.RekeyIgtk() : int =
        let targets =
            stas.Values
            |> Seq.filter (fun s -> s.State >= 3 && s.Mfp && not (isNull s.Kck) && not (isNull s.Kek) && not (isNull s.Tk))
            |> List.ofSeq
        if spec.Security = Open || targets.IsEmpty then 0
        else
            igtk <- random 16
            igtkId <- (if igtkId = 4 then 5 else 4)
            ipn <- 0UL
            for sta in targets do
                sendGroup1 true sta
            log 0 ($"IGTK rekey initiated (key id {igtkId}) for {targets.Length} PMF STA(s)")
            targets.Length

    member internal _.PendingTk(sta: ApSta, tk: byte[]) = pendingTk.[staKey sta.Mac] <- tk
    member internal _.InstallTk(sta: ApSta) =
        match pendingTk.TryGetValue(staKey sta.Mac) with
        | true, tk -> sta.Tk <- tk; sta.TxPn <- 0UL; pendingTk.Remove(staKey sta.Mac) |> ignore
        | _ -> ()

    /// Hook for SAE (set by Sae module registration).
    member val SaeHandler : (AccessPoint -> ApSta -> int -> Frame -> string -> unit) = (fun _ _ _ _ _ -> ()) with get, set
    member this.OnSae(sta: ApSta, trans: int, f: Frame, pw: string) = this.SaeHandler this sta trans f pw
    member _.Log(msg: string) = log 0 msg
    member _.SendAuth(sta: ApSta, alg: int, trans: int, status: int, rest: byte[]) =
        sendMgmtTo sta Fc.AUTH (Mgmt.auth alg trans status rest)
    member _.SetPmk(sta: ApSta, pmk: byte[], pmkid: byte[]) =
        sta.Pmk <- pmk; sta.Pmkid <- pmkid; sta.Akm <- Suite.AKM_SAE; sta.SaeAuthed <- true
        pmksa.[staKey sta.Mac] <- (pmk, pmkid)

    member _.SaQuery(sta: ApSta) =
        let tid = random 2
        sendMgmtTo sta Fc.ACTION [| 8uy; 0uy; tid.[0]; tid.[1] |]
        // no response within the timeout: the old association goes away
        clock.Schedule(clock.NowNs() + 1_000_000_000L, fun () ->
            if sta.State >= 3 && clock.NowNs() - sta.LastRxNs > 900_000_000L then
                sta.State <- 1; sta.Tk <- null) |> ignore

    member _.Deauth(sta: ApSta, reason: int) =
        sendMgmtTo sta Fc.DEAUTH (Mgmt.reason reason)
        clock.Schedule(clock.NowNs() + 100_000L, fun () -> stas.Remove(staKey sta.Mac) |> ignore) |> ignore

    /// Deauthenticate everyone (broadcast; BIP-protected when PMF is in use).
    member this.DeauthAll(reason: int) =
        for s in List.ofSeq stas.Values do this.Deauth(s, reason)

    /// AP-initiated disassociation: the STA stays authenticated (state 1); its keys
    /// and association are gone (CCMP-protected under MFP, like deauth).
    member _.Disassoc(sta: ApSta, reason: int) =
        sendMgmtTo sta Fc.DISASSOC (Mgmt.reason reason)
        clock.Schedule(clock.NowNs() + 100_000L, fun () ->
            if sta.State >= 2 then
                sta.State <- 1; sta.Tk <- null; sta.HsStep <- 0
                if not (isNull sta.HsTimer) then sta.HsTimer.Dispose()) |> ignore
    member this.DisassocAll(reason: int) =
        for s in List.ofSeq stas.Values do if s.State >= 2 then this.Disassoc(s, reason)

    member private _.SendBcastMgmt(subtype: byte, kind: string, reason: int, frameIpn: uint64, corruptMic: bool) : int =
        let targets =
            stas.Values
            |> Seq.filter (fun s -> s.State >= 3 && s.Mfp)
            |> List.ofSeq
        if spec.Security = Open || targets.IsEmpty then 0
        else
            let hdr = Mgmt.header subtype Mac.broadcast spec.Bssid spec.Bssid (nextSeq ())
            let body = Bip.protect hdr (Mgmt.reason reason) igtk igtkId frameIpn
            if corruptMic then
                body.[body.Length - 1] <- body.[body.Length - 1] ^^^ 0xFFuy
                log 0 ($"fault-inject: broadcast {kind} reason={reason} with corrupted MMIE MIC (key id {igtkId}, ipn {frameIpn})")
            elif frameIpn <= ipn then
                log 0 ($"fault-inject: broadcast {kind} reason={reason} with stale IPN (key id {igtkId}, ipn {frameIpn})")
            else
                log 0 ($"broadcast {kind} reason={reason} (key id {igtkId}, ipn {frameIpn})")
            sendSoon (Array.append hdr body) (mgmtRate ())
            targets.Length

    /// Unprotected deauthentication even under MFP (an attacker's frame, in effect):
    /// a PMF STA must drop it and start an SA Query, which this AP answers; the
    /// association is kept; a non-MFP STA is removed from the station table.
    /// Returns the number of STAs addressed.
    member _.DeauthUnprotected(reason: int) : int =
        let targets = List.ofSeq stas.Values
        for sta in targets do
            let hdr = Mgmt.header Fc.DEAUTH sta.Mac spec.Bssid spec.Bssid (nextSeq ())
            log 0 ($"fault-inject: unprotected deauth reason={reason} to {Mac.str sta.Mac} (pmf={sta.Mfp})")
            sendSoon (Array.append hdr (Mgmt.reason reason)) (mgmtRate ())
            if not sta.Mfp then
                clock.Schedule(clock.NowNs() + 100_000L, fun () ->
                    if not (isNull sta.HsTimer) then sta.HsTimer.Dispose()
                    stas.Remove(staKey sta.Mac) |> ignore) |> ignore
        targets.Length

    /// Unprotected disassociation even under MFP (an attacker's frame, in effect):
    /// a PMF STA must drop it and keep the association; a non-MFP STA is moved back
    /// to authenticated state (state 1) with its keys cleared. Returns the number
    /// of associated STAs addressed.
    member _.DisassocUnprotected(reason: int) : int =
        let targets = stas.Values |> Seq.filter (fun s -> s.State >= 2) |> List.ofSeq
        for sta in targets do
            let hdr = Mgmt.header Fc.DISASSOC sta.Mac spec.Bssid spec.Bssid (nextSeq ())
            log 0 ($"fault-inject: unprotected disassoc reason={reason} to {Mac.str sta.Mac} (pmf={sta.Mfp})")
            sendSoon (Array.append hdr (Mgmt.reason reason)) (mgmtRate ())
            if not sta.Mfp then
                clock.Schedule(clock.NowNs() + 100_000L, fun () ->
                    if sta.State >= 2 then
                        sta.State <- 1; sta.Tk <- null; sta.HsStep <- 0
                        if not (isNull sta.HsTimer) then sta.HsTimer.Dispose()) |> ignore
        targets.Length

    /// Transmit a valid BIP-CMAC-128 protected broadcast deauthentication frame
    /// using the current IGTK and a fresh IPN (ipn + 1). Advances the AP's IPN
    /// when at least one associated PMF STA is addressed so a subsequent
    /// DeauthBcastStaleIpn / DisassocBcastStaleIpn replays a non-zero IPN.
    /// Leaves the STA table untouched. Returns the number of associated PMF STAs addressed.
    member this.DeauthBcast(reason: int) : int =
        let nextIpn = ipn + 1UL
        let n = this.SendBcastMgmt(Fc.DEAUTH, "deauth", reason, nextIpn, false)
        if n > 0 then ipn <- nextIpn
        n

    /// Transmit a broadcast deauthentication frame protected with the current IGTK
    /// and a fresh IPN (ipn + 1) whose BIP-CMAC-128 MMIE MIC is deterministically
    /// corrupted (last byte flipped). A PMF STA must drop it without disconnecting
    /// or advancing its stored IPN; the AP's own IPN and STA table are untouched.
    /// Returns the number of associated PMF STAs addressed.
    member this.DeauthBcastBadMmie(reason: int) : int =
        this.SendBcastMgmt(Fc.DEAUTH, "deauth", reason, ipn + 1UL, true)

    /// Transmit a broadcast deauthentication frame with a valid BIP-CMAC-128 MMIE
    /// MIC reusing the AP's current (already-seen) IPN instead of advancing it.
    /// A PMF STA must drop it as a replay without disconnecting; the AP's own IPN
    /// and STA table are untouched. Returns the number of associated PMF STAs
    /// addressed.
    member this.DeauthBcastStaleIpn(reason: int) : int =
        this.SendBcastMgmt(Fc.DEAUTH, "deauth", reason, ipn, false)

    /// Transmit a valid BIP-CMAC-128 protected broadcast disassociation frame
    /// (subtype 0xA0) using the current IGTK and a fresh IPN (ipn + 1). Advances
    /// the AP's IPN when at least one associated PMF STA is addressed so a subsequent
    /// replay uses a non-zero IPN. Leaves the STA table untouched.
    /// Returns the number of associated PMF STAs addressed.
    member this.DisassocBcast(reason: int) : int =
        let nextIpn = ipn + 1UL
        let n = this.SendBcastMgmt(Fc.DISASSOC, "disassoc", reason, nextIpn, false)
        if n > 0 then ipn <- nextIpn
        n

    /// Transmit a broadcast disassociation frame (subtype 0xA0) protected with the
    /// current IGTK and a fresh IPN (ipn + 1) whose BIP-CMAC-128 MMIE MIC is
    /// deterministically corrupted (last byte flipped). Leaves AP IPN and STA
    /// table untouched. Returns the number of associated PMF STAs addressed.
    member this.DisassocBcastBadMmie(reason: int) : int =
        this.SendBcastMgmt(Fc.DISASSOC, "disassoc", reason, ipn + 1UL, true)

    /// Transmit a broadcast disassociation frame (subtype 0xA0) with a valid
    /// BIP-CMAC-128 MMIE MIC reusing the AP's current (already-seen) IPN.
    /// Leaves AP IPN and STA table untouched.
    /// Returns the number of associated PMF STAs addressed.
    member this.DisassocBcastStaleIpn(reason: int) : int =
        this.SendBcastMgmt(Fc.DISASSOC, "disassoc", reason, ipn, false)

    member internal _.SetPowerSave(sta: ApSta, ps: bool) =
        sta.PowerSave <- ps
        log 0 ($"PS aid={sta.Aid} sleeping={ps} buffered={sta.PsBuffer.Count}")
        if not ps then this.FlushPs(sta, Int32.MaxValue)

    member internal _.FlushPs(sta: ApSta, n: int) =
        let mutable k = n
        while k > 0 && sta.PsBuffer.Count > 0 do
            k <- k - 1
            sendData sta (sta.PsBuffer.Dequeue()) 0

    member internal _.ToSta(sta: ApSta, eth: byte[]) =
        if sta.PowerSave then
            if sta.PsBuffer.Count < 64 then sta.PsBuffer.Enqueue eth
        else
            let tid =
                if eth.Length >= 16 && eth.[12] = 0x08uy && eth.[13] = 0uy then (int eth.[15] >>> 5) else 0
            sendData sta eth tid

    /// Ethernet frame from the uplink for this BSS (unicast to a STA or group).
    member this.FromUplink(eth: byte[]) =
        if not enabled then false
        elif eth.[0] &&& 1uy <> 0uy then
            if stas.Values |> Seq.exists (fun s -> s.State >= 3) then
                if stas.Values |> Seq.exists (fun s -> s.State >= 3 && s.PowerSave) then
                    (if groupBuf.Count < 64 then groupBuf.Enqueue eth)
                else sendGroupData eth
            true
        else
            match stas.TryGetValue(staKey eth.[0..5]) with
            | true, sta when sta.State >= 3 -> this.ToSta(sta, eth); true
            | _ -> false

    member _.Stop() =
        if not (isNull beaconTimer) then beaconTimer.Dispose()
        port.Detach()
