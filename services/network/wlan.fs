[<AutoOpen>]
module Wlan

// One station for one radio. The composer wires one driver, one supplicant,
// and (optionally) one control peer. Indices in this block name private scan
// entries only; they never select a station, reply route, or another radio.

type WlanPorts = {
    Commands: SendEndpoint
    Events: RecvEndpoint
    Supplicant: SendEndpoint
    SupplicantEvents: RecvEndpoint
    Requests: RecvEndpoint
    Replies: SendEndpoint
}

let wlTag () = putS "[WLAN] "

// ---------------------------------------------------------------- devices
type WlanState = {
    Ports: WlanPorts
    mutable Ready: bool
    mutable Caps: int
    mutable MacLo: int
    mutable MacHi: int
    mutable Rfkill: bool
    mutable MediaTek: bool
    mutable Attempt: int
    mutable HoldLink: bool
    mutable Managed: bool
    mutable RetryShift: int
    mutable MinSecurity: int
    mutable RequirePmf: bool
    mutable ExLo: int
    mutable ExHi: int
    mutable ScanDeadline: Deadline
    mutable PsCookie: int
    mutable PsValue: int
    mutable PsDeadline: Deadline
    mutable IgtkMask: int
    mutable PmfBuf: KPtr
    Crypto: int
    mutable Bss: KPtr
    mutable BssN: int
    mutable State: int
    mutable Cookie: int
    mutable Want: int
    mutable WantSsid: KPtr
    mutable Cur: int
    mutable CurLo: int
    mutable CurHi: int
    mutable Aid: int
    mutable OfferedHe: bool
    mutable StepMs: Deadline
    mutable Tries: int
    mutable ScanReq: int
    mutable ScanClient: bool
    mutable ScanClientId: int
    mutable WatchId: int
    mutable WatchDirty: bool
    mutable WaitCookie: int
    mutable Roams: int
    mutable Connects: int
    mutable Sec: int
    mutable Mfp: int
    mutable SuppActive: int
    mutable KeysPending: int
    mutable EapolCookie: int
    mutable KeysInstalled: int
    mutable HandshakeDone: int
    mutable FrameBuf: KPtr
    mutable PendH: int
}

let private newWlanState ports =
    {
      Ports = ports
      Ready = false
      Caps = 0
      MacLo = 0
      MacHi = 0
      Rfkill = false
      MediaTek = false
      Attempt = 0
      HoldLink = false
      Managed = false
      RetryShift = 0
      MinSecurity = wfSecOpen
      RequirePmf = false
      ExLo = 0
      ExHi = 0
      WlanState.ScanDeadline = deadlineNever
      PsCookie = 0
      PsValue = 0
      PsDeadline = deadlineNever
      IgtkMask = 0
      PmfBuf = kptrNull
      Crypto = cryptoCpuFeatures ()
      Bss = kptrNull
      BssN = 0
      State = wfStIdle
      Cookie = 100
      Want = 0
      WantSsid = kptrNull
      Cur = -1
      CurLo = 0
      CurHi = 0
      Aid = 0
      OfferedHe = false
      WlanState.StepMs = deadlineNever
      Tries = 0
      ScanReq = 0
      ScanClient = false
      ScanClientId = 0
      WatchId = 0
      WatchDirty = false
      WaitCookie = 0
      Roams = 0
      Connects = 0
      Sec = 0
      Mfp = 0
      SuppActive = 0
      KeysPending = 0
      EapolCookie = 0
      KeysInstalled = 0
      HandshakeDone = 0
      FrameBuf = kptrNull
      PendH = 0
    }

// ---------------------------------------------------------------- BSS table
// entry 264 B: +0 bssidLo +8 bssidHi +16 band +24 chan +32 rssi +40 sec
// +48 beaconInt +56 dtim +64 cap +72 lastMs +80 mfp(0/1/2) +88 h2e +96 akm
// +104 ssidLen +112 ssid[32] +144 rsneLen +152 rsne[96] (IE incl. id/len) +248 scan cookie
// +256 usable HE capability/operation from the most recent survey
let private wlBssStride = 264
let wlBssMax = 48
let wlB (state0: WlanState) (i: int) (o: int) : int = int (kRd64 state0.Bss ((i * wlBssStride + o) * 1<bytes>))
let wlBSet (state0: WlanState) (i: int) (o: int) (v: int) = kWr64 state0.Bss ((i * wlBssStride + o) * 1<bytes>) (int64 v)
let wlBssSsid (state0: WlanState) (i: int) : KPtr = kAdd state0.Bss ((i * wlBssStride + 112) * 1<bytes>)
let wlBssRsne (state0: WlanState) (i: int) : KPtr = kAdd state0.Bss ((i * wlBssStride + 152) * 1<bytes>)

// IEEE 802.11ax HE capabilities: 6 MAC + 11 PHY + Rx/Tx MCS maps.
// Include wider-channel maps and variable PPE thresholds in the bounds check
// even though this station uses only the first map.
let private wlHeMap (d: KPtr) (n: int) =
    if n < 21 then 0
    else
        let width = kRd8 d 6<bytes>
        let mutable need = 21
        if width &&& 8 <> 0 then need <- need + 4
        if width &&& 16 <> 0 then need <- need + 4
        if kRd8 d 12<bytes> &&& 128 <> 0 then
            if need >= n then need <- n + 1
            else
                let hdr = kRd8 d (need * 1<bytes>)
                let mutable ru = 0
                for bit in 3 .. 6 do ru <- ru + ((hdr >>> bit) &&& 1)
                need <- need + (7 + 6 * ru * ((hdr &&& 7) + 1) + 7) / 8
        let rx = kRd8 d 17<bytes> &&& 3
        let tx = kRd8 d 19<bytes> &&& 3
        if n < need || rx = 3 || tx = 3 then 0
        else
            let ldpc = kRd8 d 7<bytes> &&& 0x20
            let top = if rx = 0 then 7 elif rx = 1 || ldpc = 0 then 9 else 11
            top ||| ldpc

// Validate all four WMM parameter records before passing them to firmware.
// We use TID 0; a BSS requiring admission control for BE is not usable.
let private wlEdcaValid (p: KPtr) =
    let mutable mask = 0
    for i in 0 .. 3 do
        let ac = kAdd p (i * 4 * 1<bytes>)
        let aifs = kRd8 ac 0<bytes>
        let aci = (aifs >>> 5) &&& 3
        let cw = kRd8 ac 1<bytes>
        if aifs &&& 15 <> 0 && (cw &&& 15) <= (cw >>> 4) && kRd16 ac 2<bytes> <= 2047 &&
           (aci <> 0 || aifs &&& 16 = 0) then mask <- mask ||| (1 <<< aci)
    mask = 15

// Return zero for an incomplete or incompatible offer. Only select HE with
// WMM, and require the 6 GHz operation's primary channel to match the survey.
let private wlHeParams (ies: KPtr) (len: int) (band: int) (chan: int) (edca: KPtr) =
    let mutable o = 0
    let mutable rates = 0
    let mutable op = 0
    let mutable wmm = false
    let mutable bandCap = false
    while o + 2 <= len do
        let e = kAdd ies (o * 1<bytes>)
        let n = kRd8 e 1<bytes>
        let id = kRd8 e 0<bytes>
        o <- o + 2 + n
        if o <= len then
            if id = 221 && n = 24 && kRd32 e 2<bytes> = 0x02f25000 && kRd16 e 6<bytes> = 0x0101 then
                let records = kAdd e 10<bytes>
                wmm <- wlEdcaValid records
                if wmm && not (kIsNull edca) then kCopy edca records 16<bytes>
            elif id = ieExt && n >= 1 then
                let ext = kRd8 e 2<bytes>
                let d = kAdd e 3<bytes>
                if ext = 35 then rates <- wlHeMap d (n - 1)
                elif ext = 59 && n = 3 then bandCap <- true
                elif ext = 36 && n >= 7 then
                    let p = kRd32 d 0<bytes>
                    let basic = kRd16 d 4<bytes>
                    let mutable off = 6
                    if p &&& 0x4000 <> 0 then off <- off + 3
                    if p &&& 0x8000 <> 0 then off <- off + 1
                    let six = p &&& 0x20000 <> 0
                    let valid =
                        if six then band = wfBand6 && n >= off + 6 && kRd8 d (off * 1<bytes>) = chan
                        else band <> wfBand6 && n >= off + 1
                    if valid && basic &&& 0xfffc = 0xfffc && basic &&& 3 <> 3 then
                        // BSS color byte, then default PE and TXOP RTS threshold.
                        op <- 0x40000000 ||| ((kRd8 d 3<bytes>) <<< 8) ||| ((p &&& 0x3fff) <<< 16)
    if o <> len || not wmm || rates = 0 || op = 0 || (band = wfBand6 && not bandCap) then 0
    else op ||| rates

let wlBssFind (state0: WlanState) (lo: int) (hi: int) =
    let mutable r = -1
    let mutable i = 0
    while i < state0.BssN && r < 0 do
        if wlB state0 i 0 = lo && wlB state0 i 8 = hi then r <- i
        i <- i + 1
    r

// RSN element: AKM + MFP bits -> (sec, akm, mfp)
let wlParseRsn (state0: WlanState) (e: KPtr) (i: int) =
    let len = kRd8 e 1<bytes>
    let p = kAdd e 2<bytes>
    // version 2, group 4, pairwise count 2 + 4n, akm count 2 + 4n, caps 2
    let pc = if len >= 8 then kRd16 p 6<bytes> else 0
    let ao = 8 + 4 * pc
    let ac = if len >= ao + 2 then kRd16 p (ao * 1<bytes>) else 0
    let mutable ccmp = false
    let mutable k = 0
    while k < pc && 8 + 4 * (k + 1) <= len do
        let s = 8 + 4 * k
        if kRd8 p (s * 1<bytes>) = 0 && kRd8 p ((s + 1) * 1<bytes>) = 0x0F &&
           kRd8 p ((s + 2) * 1<bytes>) = 0xAC && kRd8 p ((s + 3) * 1<bytes>) = 4 then ccmp <- true
        k <- k + 1
    let co = ao + 2 + 4 * ac
    let caps = if len >= co + 2 then kRd16 p (co * 1<bytes>) else 0
    let mfp = if caps &&& 0xC0 = 0xC0 then 2 elif caps &&& 0x80 <> 0 then 1 else 0
    let mutable akm = 0
    let mutable j = 0
    while j < ac && ao + 2 + 4 * (j + 1) <= len do
        let s = ao + 2 + 4 * j
        if kRd8 p (s * 1<bytes>) = 0 && kRd8 p ((s + 1) * 1<bytes>) = 0x0F && kRd8 p ((s + 2) * 1<bytes>) = 0xAC then
            let t = kRd8 p ((s + 3) * 1<bytes>)
            if t = 8 && akm <> 8 then akm <- 8
            elif t = 6 && mfp > 0 && akm <> 8 then akm <- 6
            elif t = 2 && akm = 0 then akm <- 2
        j <- j + 1
    let sec = if akm = 8 && mfp > 0 then wfSecWpa3 elif (akm = 6 && mfp > 0) || akm = 2 then wfSecWpa2 else -1
    let valid = len >= 8 && len + 2 <= 96 && kRd16 p 0<bytes> = 1 && kRd8 p 2<bytes> = 0 &&
                kRd8 p 3<bytes> = 0x0F && kRd8 p 4<bytes> = 0xAC && kRd8 p 5<bytes> = 4 &&
                ao + 2 + 4 * ac <= len && ccmp && (caps &&& 0xC0 <> 0x40) && sec >= 0
    wlBSet state0 i 96 (if valid then akm else 0)
    wlBSet state0 i 40 (if valid then sec else -1)
    wlBSet state0 i 80 (if valid then mfp else 0)
    if valid then
        let n = if len + 2 > 96 then 96 else len + 2
        kCopy (wlBssRsne state0 i) e (n * 1<bytes>)
        wlBSet state0 i 144 n
    else
        wlBSet state0 i 144 0

// Beacon / probe response (24-byte header, frame body at +24)
let wlOnBeacon (state0: WlanState) (f: KPtr) (len: int) (band: int) (chan: int) (rssi: int) =
    if len >= 36 then
        let lo = rd32le (kAdd f 16<bytes>)
        let hi = macHiAt (kAdd f 16<bytes>)
        if (lo <> 0 || hi <> 0) && (lo &&& 1) = 0 then
            let mutable i = wlBssFind state0 lo hi
            if i < 0 && state0.BssN < wlBssMax then
                i <- state0.BssN
                state0.BssN <- state0.BssN + 1
                kZero (kAdd state0.Bss ((i * wlBssStride) * 1<bytes>)) (wlBssStride * 1<bytes>)
                wlBSet state0 i 0 lo
                wlBSet state0 i 8 hi
            if i < 0 && state0.BssN = wlBssMax then
                let mutable oldest = 9223372036854775807L
                let mutable j = 0
                while j < state0.BssN do
                    let stamp = kRd64 state0.Bss ((j * wlBssStride + 72) * 1<bytes>)
                    if j <> state0.Cur && stamp < oldest then
                        oldest <- stamp
                        i <- j
                    j <- j + 1
                if i >= 0 then
                    kZero (kAdd state0.Bss ((i * wlBssStride) * 1<bytes>)) (wlBssStride * 1<bytes>)
                    wlBSet state0 i 0 lo
                    wlBSet state0 i 8 hi
            if i >= 0 then
                let ies = kAdd f 36<bytes>
                let ilen = len - 36
                wlBSet state0 i 16 band
                let ds = ieFind ies ilen 3
                let dsChan = if ds <> kptrNull && kRd8 ds 1<bytes> = 1 && band = wfBand2 then kRd8 ds 2<bytes> else 0
                let channel = if dsChan >= 1 && dsChan <= 14 then dsChan else chan
                if i = state0.Cur && state0.WatchId <> 0 &&
                   (wlB state0 i 24 <> channel || wlB state0 i 32 <> rssi) then
                    state0.WatchDirty <- true
                wlBSet state0 i 24 channel
                if state0.Caps &&& wfCapHe <> 0 then
                    wlBSet state0 i 256 (wlHeParams ies ilen band channel kptrNull)
                wlBSet state0 i 32 rssi
                wlBSet state0 i 48 (kRd16 f 32<bytes>)
                wlBSet state0 i 64 (kRd16 f 34<bytes>)
                kWr64 state0.Bss ((i * wlBssStride + 72) * 1<bytes>) (int64 (nowMs ()) + 1L)
                wlBSet state0 i 248 state0.ScanReq
                let tim = ieFind ies ilen 5
                if tim <> kptrNull && kRd8 tim 1<bytes> >= 2 then wlBSet state0 i 56 (kRd8 tim 3<bytes>)
                let ss = ieFind ies ilen ieSsid
                if ss <> kptrNull && kRd8 ss 1<bytes> > 0 && kRd8 ss 1<bytes> <= 32 then
                    let n = kRd8 ss 1<bytes>
                    wlBSet state0 i 104 n
                    kCopy (wlBssSsid state0 i) (kAdd ss 2<bytes>) (n * 1<bytes>)
                    if n < 32 then kZero (kAdd (wlBssSsid state0 i) (n * 1<bytes>)) ((32 - n) * 1<bytes>)
                let rsn = ieFind ies ilen 48
                if rsn <> kptrNull then wlParseRsn state0 rsn i
                else
                    // Privacy without RSN is not an open network (e.g. WEP).
                    wlBSet state0 i 40 (if kRd16 f 34<bytes> &&& 0x10 <> 0 then -1 else wfSecOpen)
                    wlBSet state0 i 80 0
                    wlBSet state0 i 96 0
                    wlBSet state0 i 144 0
                let x = ieFind ies ilen 244
                wlBSet state0 i 88 (if x <> kptrNull && kRd8 x 1<bytes> >= 1 && (kRd8 x 2<bytes> &&& 0x20) <> 0 then 1 else 0)

// Events and responses can only go to the bound control peer.
let private wlEvent (state0: WlanState) (code: int) (arg: int) (state: int) =
    state0.WatchDirty <- true
    let h = wfMsgAlloc wukEvent 0
    if h > 0 then
        let mutable m = kStruct<WuMsg> (wfBody h)
        m.op <- code
        m.arg <- arg
        m.state <- state
        m.requestId <- state0.WatchId
        wfSend state0.Ports.Replies h |> ignore

// states inside wfStAuth / wfStAssoc etc. are kept in wlState directly:
let wlSJoin = 10                       // waiting for join done
let wlSAuth = 11                       // waiting for auth response
let wlSAssoc = 12                      // waiting for assoc response
let wlSAssocDone = 13                  // waiting for driver assoc done
let wlSHandshake = 14                  // supplicant running
let wlSConnected = 15
let wlSScan = 16                       // connect scan
let wlSSae = 17                        // SAE exchange through the supplicant
let private wlSPort = 18               // waiting for driver to open the data port
let private wlSRetry = 19              // disconnected, waiting for next directed scan

let wlNextCookie (state0: WlanState) =
    state0.Cookie <- state0.Cookie + 1
    state0.Cookie

let wlUserState (state0: WlanState) =
    if state0.Rfkill then wfStRfkill
    elif state0.State = wlSConnected then wfStConnected
    elif state0.State = wlSHandshake || state0.State = wlSSae || (state0.State = wlSPort && state0.Sec <> wfSecOpen) then wfStHandshake
    elif state0.State = wlSAssoc || state0.State = wlSAssocDone || state0.State = wlSPort then wfStAssoc
    elif state0.State = wlSAuth || state0.State = wlSJoin then wfStAuth
    elif state0.State = wlSScan || state0.ScanReq <> 0 then wfStScanning
    else wfStIdle

// ---------------------------------------------------------------- requests to the driver
let wlCmdOk (state0: WlanState) (h: int) = wfSend state0.Ports.Commands h = 1
let wlCmd (state0: WlanState) (h: int) = wfSend state0.Ports.Commands h |> ignore

let wlSendScan (state0: WlanState) (ssid: KPtr) (ssidLen: int) =
    if state0.ScanReq <> 0 then true
    elif ssidLen < 0 || ssidLen > 32 || (ssidLen > 0 && kIsNull ssid) then false
    else
        let h = wfMsgAlloc wfkScan ssidLen
        if h <= 0 then false
        else
            let c = wlNextCookie state0
            let mutable m = kStruct<WfScan> (wfBody h)
            m.cookie <- c
            m.bands <- state0.Caps &&& (wfCapBand2 ||| wfCapBand5 ||| wfCapBand6)
            m.ssidLen <- ssidLen
            if ssidLen > 0 then kCopy (wfTailAddr h) ssid (ssidLen * 1<bytes>)
            if wfSend state0.Ports.Commands h <> 1 then false
            else
                state0.ScanReq <- c
                state0.ScanDeadline <- deadlineInMs 25000L<ms>
                true

let wlSendCookie (state0: WlanState) (kind: int) (arg: int) =
    let h = wfMsgAlloc kind 0
    let c = wlNextCookie state0
    if h > 0 then
        let mutable m = kStruct<WfCookie> (wfBody h)
        m.cookie <- c
        m.arg <- arg
        wlCmd state0 h
    c

// Management frame: 24-byte header to cur BSS + body (bodyLen bytes at wlFrameBuf + 24)
let wlTxMgmt (state0: WlanState) (fc: int) (bodyLen: int) (protect: int) =
    let len = 24 + bodyLen
    if bodyLen < 0 || len > wfMaxTail then false
    elif state0.Cur < 0 || state0.Cur >= state0.BssN || (state0.CurLo = 0 && state0.CurHi = 0) then false
    else
        let h = wfMsgAlloc wfkTxMgmt len
        if h <= 0 then false
        else
            let t = wfTailAddr h
            let f = state0.FrameBuf
            kZero f 24<bytes>
            kWr8 f 0<bytes> fc
            macPut (kAdd f 4<bytes>) state0.CurLo state0.CurHi
            macPut (kAdd f 10<bytes>) (state0.MacLo) (state0.MacHi)
            macPut (kAdd f 16<bytes>) state0.CurLo state0.CurHi
            kCopy t f (len * 1<bytes>)
            let mutable m = kStruct<WfTxMgmt> (wfBody h)
            m.cookie <- wlNextCookie state0
            m.len <- len
            m.protect <- protect
            wlCmdOk state0 h

let wlSendAuth (state0: WlanState) (alg: int) (seq: int) (status: int) (extra: KPtr) (extraLen: int) =
    if extraLen < 0 || 30 + extraLen > wfMaxTail || (extraLen > 0 && kIsNull extra) then false
    else
        let b = kAdd state0.FrameBuf 24<bytes>
        kWr16 b 0<bytes> alg
        kWr16 b 2<bytes> seq
        kWr16 b 4<bytes> status
        if extraLen > 0 then kCopy (kAdd b 6<bytes>) extra (extraLen * 1<bytes>)
        wlTxMgmt state0 0xB0 (6 + extraLen) 0

let wlSendDeauth (state0: WlanState) (reason: int) =
    kWr16 state0.FrameBuf 24<bytes> reason
    wlTxMgmt state0 0xC0 2 (if state0.Mfp > 0 && (state0.State = wlSConnected || state0.State = wlSPort) then 1 else 0) |> ignore

// IEs common to assoc / reassoc: SSID, rates, (RSNE)
let wlAssocIes (state0: WlanState) (p0: KPtr) =
    let i = state0.Cur
    let n = if i >= 0 && i < state0.BssN then wlB state0 i 104 else -1
    if i < 0 || i >= state0.BssN || n < 0 || n > 32 then 0
    else
        let mutable p = 0
        kWr8 p0 0<bytes> 0
        kWr8 p0 1<bytes> n
        kCopy (kAdd p0 2<bytes>) (wlBssSsid state0 i) (n * 1<bytes>)
        p <- 2 + n
        let rates = if wlB state0 i 16 = wfBand2 then [| 1; 8; 0x82; 0x84; 0x8b; 0x96; 0x0c; 0x12; 0x18; 0x24 |] else [| 1; 8; 0x8c; 0x12; 0x98; 0x24; 0xb0; 0x48; 0x60; 0x6c |]
        let mutable ri = 0
        while ri < Array.length rates do
            kWr8 p0 ((p + ri) * 1<bytes>) rates.[ri]
            ri <- ri + 1
        p <- p + Array.length rates
        if state0.Sec <> wfSecOpen then
            // own RSNE: CCMP group + pairwise, the BSS's AKM, MFP capable (required for SAE)
            let akm = wlB state0 i 96
            let rs = [| 48; 20; 1; 0; 0; 0x0F; 0xAC; 4; 1; 0; 0; 0x0F; 0xAC; 4; 1; 0; 0; 0x0F; 0xAC; akm; 0; 0 |]
            let mutable ri = 0
            while ri < Array.length rs do
                kWr8 p0 ((p + ri) * 1<bytes>) rs.[ri]
                ri <- ri + 1
            let caps = if state0.Mfp = 2 then 0xC0 elif state0.Mfp = 1 then 0x80 else 0
            kWr8 p0 ((p + 20) * 1<bytes>) caps
            p <- p + Array.length rs
        p

let private wlReassociating (state0: WlanState) =
    state0.HoldLink && (state0.CurLo <> state0.ExLo || state0.CurHi <> state0.ExHi)

// Append after the RSNE/RSNXE: wlSuppStart also uses wlAssocIes to obtain
// the station RSNE. Do not include HT/VHT elements on 6 GHz.
let private wlPutHe (p: KPtr) (band: int) =
    let mutable o = 0
    if band <> wfBand6 then
        kZero p 28<bytes>
        kWr8 p 0<bytes> ieHtCap
        kWr8 p 1<bytes> 26
        kWr8 p 5<bytes> 0xff                     // HT MCS 0-7
        kWr8 p 17<bytes> 1                       // Tx MCS set defined, equal to Rx
        o <- 28
        if band = wfBand5 then
            let v = kAdd p 28<bytes>
            kZero v 14<bytes>
            kWr8 v 0<bytes> 191
            kWr8 v 1<bytes> 12
            kWr16 v 6<bytes> 0xfffc
            kWr16 v 10<bytes> 0xfffc
            o <- o + 14
    let w = kAdd p (o * 1<bytes>)
    kWr8 w 0<bytes> 221
    kWr8 w 1<bytes> 7
    kWr32 w 2<bytes> 0x02f25000                  // WMM Information, no U-APSD
    kWr16 w 6<bytes> 0x0100
    kWr8 w 8<bytes> 0
    let h = kAdd w 9<bytes>
    kZero h 24<bytes>
    kWr8 h 0<bytes> ieExt
    kWr8 h 1<bytes> 22
    kWr8 h 2<bytes> 35
    kWr8 h 10<bytes> 0x20                       // LDPC
    kWr16 h 20<bytes> 0xfffe                     // Rx and Tx MCS 0-11, 1 SS
    kWr16 h 22<bytes> 0xfffe
    o <- o + 33
    if band = wfBand6 then
        kWr8 h 24<bytes> ieExt
        kWr8 h 25<bytes> 3
        kWr8 h 26<bytes> 59
        kWr16 h 27<bytes> 0x0600                 // static 1 SS radio, no SMPS
        o <- o + 5
    o

let wlSendAssoc (state0: WlanState) =
    if state0.Cur < 0 || state0.Cur >= state0.BssN then false
    else
        let b = kAdd state0.FrameBuf 24<bytes>
        kWr16 b 0<bytes> (wlB state0 state0.Cur 64 &&& 0x0431 ||| 1)  // ESS + privacy / short preamble / short slot as advertised
        kWr16 b 2<bytes> 10                               // listen interval
        // Only the immediate handoff has a current AP. A join after the
        // carrier has gone down is a new association, even in the same ESS.
        let roam = wlReassociating state0
        let fixedLen = if roam then 10 else 4
        if roam then macPut (kAdd b 4<bytes>) state0.ExLo state0.ExHi
        let n = wlAssocIes state0 (kAdd b (fixedLen * 1<bytes>))
        if n <= 0 then false
        else
            let rsnx = if state0.Sec = wfSecWpa3 && wlB state0 state0.Cur 88 = 1 then 3 else 0
            if rsnx <> 0 then
                let x = kAdd b ((fixedLen + n) * 1<bytes>)
                kWr8 x 0<bytes> ieRsnx
                kWr8 x 1<bytes> 1
                kWr8 x 2<bytes> 0x20
            let band = wlB state0 state0.Cur 16
            state0.OfferedHe <- state0.Caps &&& wfCapHe <> 0 && wlB state0 state0.Cur 256 <> 0
            let size = fixedLen + n + rsnx
            let extra = if state0.OfferedHe then wlPutHe (kAdd b (size * 1<bytes>)) band else 0
            wlTxMgmt state0 (if roam then fcReassocReq else fcAssocReq) (size + extra) 0

// ---------------------------------------------------------------- connect state machine
let wlSetStep (state0: WlanState) (st: int) (ms: int) =
    state0.State <- st
    state0.StepMs <- deadlineInMs (int64 ms * 1L<ms>)

let wlSsidMatches (state0: WlanState) (i: int) =
    let n = int (kRd64 state0.WantSsid 0<bytes>)
    if n > 0 && n <= 32 && wlB state0 i 104 = n && bytesEq (wlBssSsid state0 i) (kAdd state0.WantSsid 8<bytes>) n = 1 then 1 else 0

// Prefer the strongest compatible security, then the strongest signal. A
// loss-driven roam stays in the ESS and cannot downgrade the negotiated AKM.
let wlPick (state0: WlanState) (scan: int) (allowPrevious: bool) =
    let now = int64 (nowMs ())
    let passwordLen = int (kRd64 state0.WantSsid 64<bytes>)
    let mutable best = -1
    let mutable i = 0
    while i < state0.BssN do
        let last = kRd64 state0.Bss ((i * wlBssStride + 72) * 1<bytes>)
        let sec = wlB state0 i 40
        let band = wlB state0 i 16
        let supported =
            if sec = wfSecOpen then passwordLen = 0
            elif sec = wfSecWpa2 then
                passwordLen >= 8 && band <> wfBand6 &&
                (wlB state0 i 96 <> 6 || state0.Caps &&& wfCapPmf <> 0)
            elif sec = wfSecWpa3 then
                passwordLen > 0 && state0.Caps &&& wfCapPmf <> 0 &&
                (band <> wfBand6 || wlB state0 i 88 = 1)
            else false
        if band >= wfBand2 && band <= wfBand6 && wlB state0 i 24 > 0 && state0.Caps &&& (1 <<< band) <> 0 &&
           (band <> wfBand6 || state0.Caps &&& wfCapHe = 0 || wlB state0 i 256 <> 0) &&
           sec >= state0.MinSecurity && supported && (not state0.RequirePmf || wlB state0 i 80 > 0) &&
           wlSsidMatches state0 i = 1 &&
           last <> 0L && now - (last - 1L) < 30000L &&
           (scan = 0 || wlB state0 i 248 = scan) &&
           (allowPrevious || not (wlB state0 i 0 = state0.ExLo && wlB state0 i 8 = state0.ExHi)) then
            if best < 0 || sec > wlB state0 best 40 || (sec = wlB state0 best 40 && wlB state0 i 32 > wlB state0 best 32) then
                best <- i
        i <- i + 1
    best

// event codes (WuMsg.op of wukEvent)
let wlEvConnected = 1
let wlEvDisconnected = 2
let wlEvRoaming = 3
let wlEvRfkill = 4
let wlEvFailed = 5

let rec wlStartJoin (state0: WlanState) (i: int) =
    if i < 0 || i >= state0.BssN then wlFailBss state0
    else
        state0.Cur <- i
        state0.CurLo <- wlB state0 i 0
        state0.CurHi <- wlB state0 i 8
        state0.Sec <- wlB state0 i 40
        state0.Mfp <- (if state0.Sec = wfSecWpa3 then 2 else wlB state0 i 80)
        state0.Aid <- 0
        state0.Tries <- 0
        state0.IgtkMask <- 0
        kZero state0.PmfBuf 48<bytes>
        state0.KeysPending <- 0
        state0.EapolCookie <- 0
        state0.KeysInstalled <- 0
        state0.HandshakeDone <- 0
        wlTag ()
        putS "join "
        putMac state0.CurLo state0.CurHi
        putS " ch "
        putd (wlB state0 i 24)
        putS " rssi "
        putd (wfSx32 (wlB state0 i 32))
        putS (if state0.Sec = wfSecOpen then " open\n" elif state0.Sec = wfSecWpa2 then " wpa2\n" else " wpa3\n")
        let h = wfMsgAlloc wfkJoin 0
        if h <= 0 then wlFailBss state0
        else
            let c = wlNextCookie state0
            let mutable m = kStruct<WfJoin> (wfBody h)
            m.cookie <- c
            m.band <- wlB state0 i 16
            m.chan <- wlB state0 i 24
            m.beaconInt <- (if wlB state0 i 48 > 0 then wlB state0 i 48 else 100)
            m.dtim <- (if wlB state0 i 56 > 0 then wlB state0 i 56 else 1)
            m.bssidLo <- state0.CurLo
            m.bssidHi <- state0.CurHi
            m.mfp <- (if state0.Mfp > 0 then 1 else 0)
            if wlCmdOk state0 h then
                state0.WaitCookie <- c
                // MediaTek may perform a bounded MCU recovery in this
                // command: timeout, WFSYS reset, N9 start and ROC grant.
                wlSetStep state0 wlSJoin (if state0.MediaTek then 6000 else 2000)
            else wlFailBss state0

and wlConnectScan (state0: WlanState) =
    wlSetStep state0 wlSScan 25000
    wlSendScan state0 (kAdd state0.WantSsid 8<bytes>) (int (kRd64 state0.WantSsid 0<bytes>))

// try to (re)connect: a fresh-enough BSS or scan for one
and wlTryConnect (state0: WlanState) =
    let i = wlPick state0 0 false
    if i >= 0 then wlStartJoin state0 i
    elif not (wlConnectScan state0) then wlSetStep state0 wlSScan 500

// ---------------------------------------------------------------- supplicant glue
// WsStart tail: password | ssid | AP RSNE | own RSNE
and wlSuppStart (state0: WlanState) =
    if state0.Cur < 0 || state0.Cur >= state0.BssN then false
    else
        state0.Attempt <- state0.Attempt + 1
        let pwLen = int (kRd64 state0.WantSsid 64<bytes>)
        let sl = int (kRd64 state0.WantSsid 0<bytes>)
        let apr = wlB state0 state0.Cur 144
        let own = kAdd state0.FrameBuf 1024<bytes>
        let ol = wlAssocIes state0 (kAdd state0.FrameBuf 512<bytes>)
        if ol < 22 || pwLen < 0 || pwLen > 63 || sl <= 0 || sl > 32 || apr < 2 || apr > 96 then false
        else
            // own RSNE is the last IE wlAssocIes wrote (22 bytes)
            kCopy own (kAdd state0.FrameBuf ((512 + ol - 22) * 1<bytes>)) 22<bytes>
            let h = wfMsgAlloc wskStart (pwLen + sl + apr + 22)
            if h <= 0 then false
            else
                let mutable m = kStruct<WsStart> (wfBody h)
                m.attempt <- state0.Attempt
                m.akm <- wlB state0 state0.Cur 96
                m.mfp <- state0.Mfp
                m.pwLen <- pwLen
                m.ssidLen <- sl
                m.apRsneLen <- apr
                m.ownRsneLen <- 22
                m.ownLo <- state0.MacLo
                m.ownHi <- state0.MacHi
                m.bssidLo <- state0.CurLo
                m.bssidHi <- state0.CurHi
                m.h2e <- if state0.Sec = wfSecWpa3 then wlB state0 state0.Cur 88 else 0
                let t = wfTailAddr h
                kCopy t (kAdd state0.WantSsid 72<bytes>) (pwLen * 1<bytes>)
                kCopy (kAdd t (pwLen * 1<bytes>)) (kAdd state0.WantSsid 8<bytes>) (sl * 1<bytes>)
                kCopy (kAdd t ((pwLen + sl) * 1<bytes>)) (wlBssRsne state0 state0.Cur) (apr * 1<bytes>)
                kCopy (kAdd t ((pwLen + sl + apr) * 1<bytes>)) own 22<bytes>
                wfSend state0.Ports.Supplicant h = 1

and wlSuppStop (state0: WlanState) =
    if state0.SuppActive = 1 then
        state0.SuppActive <- 0
        let h = wfMsgAlloc wskStop 0
        if h > 0 then wfSend state0.Ports.Supplicant h |> ignore

and wlSuppData (state0: WlanState) (kind: int) (src: KPtr) (len: int) (seq: int) (status: int) =
    if len >= 0 && len <= wfMaxTail && (len = 0 || not (kIsNull src)) then
        let h = wfMsgAlloc kind len
        if h > 0 then
            let mutable m = kStruct<WsData> (wfBody h)
            m.attempt <- state0.Attempt
            m.len <- len
            m.seq <- seq
            m.status <- status
            if len > 0 then kCopy (wfTailAddr h) src (len * 1<bytes>)
            wfSend state0.Ports.Supplicant h |> ignore

and wlAuthStart (state0: WlanState) =
    if state0.Sec = wfSecWpa3 then
        wlSetStep state0 wlSSae 3000
        if wlSuppStart state0 then state0.SuppActive <- 1
        else wlFailBss state0
    elif wlSendAuth state0 0 1 0 kptrNull 0 then
        wlSetStep state0 wlSAuth 500
    else wlFailBss state0

// Power requests have a separate cookie: a scan can finish while the
// firmware is changing PM mode. Never acknowledge enqueue as completion.
and private wlPsReply (state0: WlanState) (value: int) (status: int) =
    let h = wfMsgAlloc wukPs 0
    if h > 0 then
        let mutable m = kStruct<WuMsg> (wfBody h)
        m.arg <- value
        m.status <- status
        wfSend state0.Ports.Replies h |> ignore

and private wlPsFinish (state0: WlanState) (status: int) =
    if state0.PsCookie <> 0 then
        state0.PsCookie <- 0
        state0.PsDeadline <- deadlineNever
        wlPsReply state0 state0.PsValue status

and private wlPsRequest (state0: WlanState) (value: int) =
    if value <> 0 && value <> 1 then wlPsReply state0 value 22
    elif not state0.Ready then wlPsReply state0 value 19
    elif state0.Caps &&& wfCapPs = 0 then wlPsReply state0 value 95
    elif state0.Rfkill then wlPsReply state0 value 132
    elif state0.State <> wlSConnected then wlPsReply state0 value 107
    elif state0.PsCookie <> 0 then wlPsReply state0 value 16
    else
        let h = wfMsgAlloc wfkPs 0
        if h <= 0 then wlPsReply state0 value 12
        else
            let c = wlNextCookie state0
            let mutable m = kStruct<WfCookie> (wfBody h)
            m.arg <- value
            m.cookie <- c
            if wfSend state0.Ports.Commands h <> 1 then wlPsReply state0 value 11
            else
                state0.PsCookie <- c
                state0.PsValue <- value
                state0.PsDeadline <- deadlineInMs 2000L<ms>

and wlGoIdle (state0: WlanState) =
    wlPsFinish state0 (if state0.Rfkill then 132 else 107)
    wlSuppStop state0
    state0.State <- wfStIdle
    state0.StepMs <- deadlineNever
    state0.Cur <- -1
    state0.CurLo <- 0
    state0.CurHi <- 0
    state0.Aid <- 0
    state0.Sec <- wfSecOpen
    state0.Mfp <- 0
    state0.WaitCookie <- 0
    state0.KeysPending <- 0
    state0.EapolCookie <- 0
    state0.KeysInstalled <- 0
    state0.HandshakeDone <- 0
    state0.IgtkMask <- 0
    kZero state0.PmfBuf 48<bytes>

and wlLeave (state0: WlanState) (keepLink: bool) =
    wlSendCookie state0 wfkLeave (if keepLink then 1 else 0) |> ignore
    state0.HoldLink <- keepLink
    wlGoIdle state0

and private wlForget (state0: WlanState) =
    // Preserve a client's independent survey, but never attach the next
    // network request to a directed scan for the previous SSID.
    if state0.ScanReq <> 0 && not state0.ScanClient then
        wlSendCookie state0 wfkScanAbort state0.ScanReq |> ignore
        state0.ScanReq <- 0
        state0.ScanDeadline <- deadlineNever
    state0.Want <- 0
    state0.Managed <- false
    state0.RetryShift <- 0
    state0.MinSecurity <- wfSecOpen
    state0.RequirePmf <- false
    state0.ExLo <- 0
    state0.ExHi <- 0
    kZero state0.WantSsid 136<bytes>

and private wlGiveUp (state0: WlanState) (reason: int) =
    wlLeave state0 false
    wlForget state0
    wlEvent state0 wlEvFailed reason wfStIdle

// Hold carrier only for the immediate same-ESS handoff. Once a survey
// misses or a join fails, drop carrier and retry from fresh observations.
// A never-authorized network still follows the bounded initial join policy.
and private wlBackoff (state0: WlanState) =
    if state0.HoldLink then
        wlLeave state0 false
        wlEvent state0 wlEvDisconnected 4 wfStIdle
    let delay = 500 <<< state0.RetryShift
    if state0.RetryShift < 5 then state0.RetryShift <- state0.RetryShift + 1
    wlSetStep state0 wlSRetry delay

and private wlRescan (state0: WlanState) =
    if not (wlConnectScan state0) then
        if state0.Managed then wlBackoff state0 else wlGiveUp state0 11

and wlFailBss (state0: WlanState) =
    if state0.Cur >= 0 && state0.Cur < state0.BssN then wlBSet state0 state0.Cur 72 0
    wlTag ()
    putS "connect attempt failed\n"
    if state0.Managed then
        // Prefer a different candidate next time, but allow this BSS if
        // it is the only compatible one left after the backoff.
        state0.ExLo <- state0.CurLo
        state0.ExHi <- state0.CurHi
        if not state0.HoldLink then wlLeave state0 false
        wlBackoff state0
    else
        state0.Connects <- state0.Connects + 1
        if state0.Want = 1 && state0.Connects < 6 then
            wlLeave state0 false
            wlTryConnect state0
        else wlGiveUp state0 5

let wlLost (state0: WlanState) (why: int) =
    state0.ExLo <- state0.CurLo
    state0.ExHi <- state0.CurHi
    if state0.Cur >= 0 && state0.Cur < state0.BssN then wlBSet state0 state0.Cur 72 0
    wlTag ()
    putS "link lost ("
    putd why
    putS ") from "
    putMac state0.CurLo state0.CurHi
    nl ()
    wlLeave state0 (state0.Want = 1)
    if state0.Want = 1 then
        wlEvent state0 wlEvRoaming why wfStScanning
        state0.Connects <- 0
        state0.Tries <- 0
        // Always refresh candidates after a loss; a cache entry alone is not
        // evidence another BSSID is still reachable on its last channel.
        wlRescan state0
    else wlEvent state0 wlEvDisconnected why wfStIdle

let private wlOpenPort (state0: WlanState) =
    let h = wfMsgAlloc wfkPort 0
    if h <= 0 then wlFailBss state0
    else
        let c = wlNextCookie state0
        let mutable m = kStruct<WfCookie> (wfBody h)
        m.cookie <- c
        m.arg <- 1
        if wlCmdOk state0 h then
            state0.WaitCookie <- c
            wlSetStep state0 wlSPort 2000
        else wlFailBss state0

let private wlFinishHandshake (state0: WlanState) =
    // Commands and data use different HW queues: key-install completions
    // do not imply the AP has ACKed our final EAPOL frame. In particular,
    // don't re-enable dynamic power save until that TX is complete.
    if state0.State = wlSHandshake && state0.HandshakeDone = 1 &&
       state0.KeysPending = 0 && state0.EapolCookie = 0 then
        let required = wfKeyPairwise ||| wfKeyGroup ||| (if state0.Mfp > 0 then wfKeyIgtk else 0)
        if state0.KeysInstalled &&& required = required then wlOpenPort state0 else wlFailBss state0

let wlConnected (state0: WlanState) =
    state0.State <- wlSConnected
    state0.Managed <- true
    state0.RetryShift <- 0
    state0.MinSecurity <- state0.Sec
    state0.RequirePmf <- state0.Mfp > 0
    if wlReassociating state0 then
        state0.Roams <- state0.Roams + 1
    state0.HoldLink <- false
    state0.Connects <- 0
    wlTag ()
    putS "connected to "
    putMac state0.CurLo state0.CurHi
    putS " aid "
    putd state0.Aid
    nl ()
    wlEvent state0 wlEvConnected state0.Aid wfStConnected

// ---------------------------------------------------------------- driver events
let wlScanReport (state0: WlanState) (scan: int) (status: int) =
    if state0.ScanClient then
        state0.ScanClient <- false
        // The following status follows ScanEnd in the same FIFO, even
        // during an associated survey where wlUserState stays connected.
        state0.WatchDirty <- true
        let r = state0.Ports.Replies
        let mutable count = 0
        let mutable result = status
        let mutable i = 0
        while result = 0 && i < state0.BssN do
            let len = wlB state0 i 104
            if len > 0 && len <= 32 && wlB state0 i 248 = scan then
                let h = wfMsgAlloc wukBss len
                if h > 0 then
                    let mutable m = kStruct<WuMsg> (wfBody h)
                    m.requestId <- state0.ScanClientId
                    m.sec <- wlB state0 i 40
                    m.ssidLen <- len
                    m.chan <- wlB state0 i 24
                    m.band <- wlB state0 i 16
                    m.rssi <- wlB state0 i 32
                    m.bssidLo <- wlB state0 i 0
                    m.bssidHi <- wlB state0 i 8
                    m.arg <- wlB state0 i 80
                    m.arg2 <- wlB state0 i 88
                    kCopy (wfTailAddr h) (wlBssSsid state0 i) (len * 1<bytes>)
                    if wfSend r h = 1 then count <- count + 1
                    else result <- 11
                else result <- 12
            i <- i + 1
        let h = wfMsgAlloc wukScanEnd 0
        let mutable sent = 0
        if h > 0 then
            let mutable m = kStruct<WuMsg> (wfBody h)
            m.requestId <- state0.ScanClientId
            m.status <- result
            m.arg <- count
            sent <- wfSend r h
        wlTag (); putS "scan report id="; putd state0.ScanClientId
        putS " cookie="; putd scan; putS " status="; putd result
        putS " bss="; putd count; putS " delivered="; putd sent; nl ()

let wlOnScanDone (state0: WlanState) (scan: int) (status: int) =
    state0.ScanReq <- 0
    state0.ScanDeadline <- deadlineNever
    wlTag ()
    putS "scan done status "
    putd status
    nl ()
    wlScanReport state0 scan status
    if state0.State = wlSScan then
        let i =
            if status <> 0 then -1
            else
                let alternate = wlPick state0 scan false
                if alternate < 0 && state0.Managed then wlPick state0 scan true else alternate
        if i >= 0 then wlStartJoin state0 i
        elif state0.Managed then wlBackoff state0
        else
            state0.Tries <- state0.Tries + 1
            if state0.Tries >= 3 then wlGiveUp state0 1 else wlRescan state0

let private wlRekeyFail (state0: WlanState) (isIgtk: bool) (st: int) =
    wlTag ()
    putS (if isIgtk then "IGTK rekey failed status " else "GTK rekey failed status ")
    putd st
    nl ()
    wlSendDeauth state0 16
    wlLost state0 16

let wlOnDone (state0: WlanState) (h: int) =
    let m = kStruct<WfDone> (wfBody h)
    let op = m.op
    let st = m.status
    if op = wfkScan && m.cookie = state0.ScanReq && state0.ScanReq <> 0 then wlOnScanDone state0 m.cookie st
    elif op = wfkPs && m.cookie = state0.PsCookie && state0.PsCookie <> 0 then wlPsFinish state0 st
    elif op = wfkJoin && state0.State = wlSJoin && m.cookie = state0.WaitCookie then
        if st = 0 then wlAuthStart state0 else wlFailBss state0
    elif op = wfkAssoc && state0.State = wlSAssocDone && m.cookie = state0.WaitCookie then
        if st <> 0 then wlFailBss state0
        elif state0.Sec = wfSecOpen then wlOpenPort state0
        else
            wlSetStep state0 wlSHandshake 5000
            wlFinishHandshake state0
    elif op = wfkSetKey && (state0.State = wlSAssocDone || state0.State = wlSHandshake) &&
         state0.KeysPending > 0 && m.cookie > state0.WaitCookie && m.cookie <= state0.Cookie then
        if st <> 0 then wlFailBss state0
        else
            state0.KeysPending <- state0.KeysPending - 1
            state0.KeysInstalled <- state0.KeysInstalled ||| (m.arg &&& (wfKeyPairwise ||| wfKeyGroup))
            wlFinishHandshake state0
    elif op = wfkSetKey && state0.State = wlSConnected && m.cookie > state0.WaitCookie && m.cookie <= state0.Cookie then
        if st <> 0 then wlRekeyFail state0 false st
    elif op = wfkPort && state0.State = wlSPort && m.cookie = state0.WaitCookie then
        if st = 0 then wlConnected state0 else wlFailBss state0

let wlOnAuthFrame (state0: WlanState) (f: KPtr) (len: int) =
    if len >= 30 then
        let alg = kRd16 f 24<bytes>
        let seq = kRd16 f 26<bytes>
        let st = kRd16 f 28<bytes>
        if alg = 3 && state0.State = wlSSae && state0.SuppActive = 1 then wlSuppData state0 wskSaeRx (kAdd f 30<bytes>) (len - 30) seq st
        elif alg = 0 && state0.State = wlSAuth && seq = 2 then
            if st = 0 then
                state0.Tries <- 0
                if wlSendAssoc state0 then wlSetStep state0 wlSAssoc 500
                else wlFailBss state0
            else wlFailBss state0

let wlOnAssocResp (state0: WlanState) (f: KPtr) (len: int) =
    if state0.State = wlSAssoc && state0.Cur >= 0 && state0.Cur < state0.BssN && len >= 30 then
        let st = kRd16 f 26<bytes>
        if st = 0 then
            let aid = kRd16 f 28<bytes> &&& 0x3FFF
            let band = wlB state0 state0.Cur 16
            if aid < 1 || aid > 2007 then wlFailBss state0
            else
                let h = wfMsgAlloc wfkAssoc (if state0.OfferedHe then 16 else 0)
                let he =
                    if h > 0 && state0.OfferedHe then
                        wlHeParams (kAdd f 30<bytes>) (len - 30) band (wlB state0 state0.Cur 24) (wfTailAddr h)
                    else 0
                if h > 0 && band = wfBand6 && state0.Caps &&& wfCapHe <> 0 && he = 0 then
                    bufRelease h
                    wlFailBss state0
                elif h > 0 then
                    state0.Aid <- aid
                    let c = wlNextCookie state0
                    let mutable m = kStruct<WfAssoc> (wfBody h)
                    m.cookie <- c
                    m.assoc <- 1
                    m.aid <- state0.Aid
                    m.he <- he
                    m.qos <- (if he <> 0 then 1 else 0)
                    m.dtim <- (if wlB state0 state0.Cur 56 > 0 then wlB state0 state0.Cur 56 else 1)
                    m.beaconInt <- (if wlB state0 state0.Cur 48 > 0 then wlB state0 state0.Cur 48 else 100)
                    m.mfp <- (if state0.Mfp > 0 then 1 else 0)
                    if wlCmdOk state0 h then
                        state0.WaitCookie <- c
                        // The AP can send M1 while firmware is still applying the association.
                        if state0.Sec = wfSecWpa2 then
                            if wlSuppStart state0 then
                                state0.SuppActive <- 1
                                wlSetStep state0 wlSAssocDone 2000
                            else wlFailBss state0
                        else wlSetStep state0 wlSAssocDone 2000
                    else wlFailBss state0
                else wlFailBss state0
        elif st = 30 then
            state0.Tries <- state0.Tries + 1
            if state0.Tries >= 3 then wlFailBss state0
            else wlSetStep state0 wlSAssoc 1100        // assoc comeback (PMF SA query)
        else wlFailBss state0

let private wlIpn (f: KPtr) (off: int<bytes>) =
    (int64 (kRd32 f off) &&& 0xFFFFFFFFL) ||| (int64 (kRd16 f (off + 4<bytes>)) <<< 32)

let private wlVerifyGroupMgmt (state0: WlanState) (f: KPtr) (len: int) =
    if len < 44 || len > 2500 then false
    else
        let mmie = kAdd f ((len - 18) * 1<bytes>)
        let idx = kRd16 mmie 2<bytes> - 4
        if kRd8 mmie 0<bytes> <> 76 || kRd8 mmie 1<bytes> <> 16 || idx < 0 || idx > 1 ||
           state0.IgtkMask &&& (1 <<< idx) = 0 then false
        else
            let key = kAdd state0.PmfBuf ((idx * 24) * 1<bytes>)
            let ipn = wlIpn mmie 4<bytes>
            if ipn <= kRd64 key 16<bytes> then false
            else
                let aes = kAdd state0.PmfBuf 64<bytes>
                let input = kAdd state0.PmfBuf 1600<bytes>
                let mac = kAdd state0.PmfBuf 1568<bytes>
                kWr16 input 0<bytes> (kRd16 f 0<bytes> &&& ~~~0x3800)
                kCopy (kAdd input 2<bytes>) (kAdd f 4<bytes>) 18<bytes>
                kCopy (kAdd input 20<bytes>) (kAdd f 24<bytes>) ((len - 32) * 1<bytes>)
                kZero (kAdd input ((len - 12) * 1<bytes>)) 8<bytes>
                let ok = cryptoAesInitK aes key 16<bytes> state0.Crypto > 0 &&
                         cryptoAesCmacK aes mac input ((len - 4) * 1<bytes>) state0.Crypto = 16 &&
                         cryptoCtEqK mac (kAdd mmie 10<bytes>) 8<bytes> = 1
                kZero aes 1472<bytes>
                kZero mac 16<bytes>
                if ok then kWr64 key 16<bytes> ipn
                ok

let wlOnRxMgmt (state0: WlanState) (h: int) =
    let m = kStruct<WfRxMgmt> (wfBody h)
    let f = wfTailAddr h
    let len = m.len
    if len >= 24 && wfFits h len && m.band >= wfBand2 && m.band <= wfBand6 && m.chan > 0 then
        let fc = kRd8 f 0<bytes>
        if fc = fcBeacon || fc = fcProbeResp then wlOnBeacon state0 f len m.band m.chan m.rssi
        elif state0.Cur >= 0 && state0.Cur < state0.BssN && m.chan = wlB state0 state0.Cur 24 && m.band = wlB state0 state0.Cur 16 &&
             kRd32 f 10<bytes> = state0.CurLo && kRd16 f 14<bytes> = state0.CurHi &&
             kRd32 f 16<bytes> = state0.CurLo && kRd16 f 20<bytes> = state0.CurHi then
            let unicast = kRd32 f 4<bytes> = state0.MacLo && kRd16 f 8<bytes> = state0.MacHi
            let group = kRd8 f 4<bytes> &&& 1 <> 0
            if unicast && fc = fcAuth && len >= 30 then wlOnAuthFrame state0 f len
            elif unicast && fc = (if wlReassociating state0 then fcReassocResp else fcAssocResp) then
                wlOnAssocResp state0 f len
            elif (unicast || group) && (fc = fcDeauth || fc = fcDisassoc) && len >= 26 then
                if state0.Mfp > 0 && (state0.State = wlSConnected || state0.State = wlSPort) &&
                   not ((unicast && m.flags &&& 1 <> 0) || (group && wlVerifyGroupMgmt state0 f len)) then
                    wlTag ()
                    putS "unauthenticated deauth ignored (PMF)\n"
                elif state0.State = wlSConnected then wlLost state0 (kRd16 f 24<bytes>)
                else wlFailBss state0

let private wlOnRegister (state0: WlanState) (h: int) =
    let m = kStruct<WfRegister> (wfBody h)
    let macHi = m.macHi &&& 0xFFFF
    if not state0.Ready && (m.macLo <> 0 || macHi <> 0) && (m.macLo &&& 1) = 0 then
        state0.Caps <- m.caps
        state0.MacLo <- m.macLo
        state0.MacHi <- macHi
        state0.Rfkill <- m.rfkill <> 0
        state0.MediaTek <- m.chip = wfChipMt
        state0.Ready <- true
        wlTag ()
        putS (if m.chip = wfChipIwl then "device Intel AX2xx "
              elif m.chip = wfChipRtw88 then "device Realtek RTL8822BE "
              elif m.chip = wfChipBrcm then "device Broadcom BCM43602 "
              else "device MT7922 ")
        putMac m.macLo macHi
        nl ()

let wlOnDevEvent (state0: WlanState) (h: int) =
    if wfValid h then
        let k = wfKind h
        if k = wfkRegister then wlOnRegister state0 h
        elif state0.Ready then
            if k = wfkDone then wlOnDone state0 h
            elif k = wfkRxMgmt && not state0.Rfkill then wlOnRxMgmt state0 h
            elif k = wfkRxEapol && not state0.Rfkill then
                let e = kStruct<WfEapol> (wfBody h)
                let f = wfTailAddr h
                if state0.SuppActive = 1 &&
                   (state0.State = wlSAssocDone || state0.State = wlSHandshake || state0.State = wlSConnected) &&
                   e.len >= 18 && wfFits h e.len &&
                   rd16be (kAdd f 12<bytes>) = 0x888E &&
                   kRd32 f 6<bytes> = state0.CurLo && kRd16 f 10<bytes> = state0.CurHi &&
                   kRd32 f 0<bytes> = state0.MacLo && kRd16 f 4<bytes> = state0.MacHi then
                    wlSuppData state0 wskEapolRx (kAdd f 14<bytes>) (e.len - 14) 0 0
            elif k = wfkTxStatus && (state0.State = wlSAssocDone || state0.State = wlSHandshake) then
                let e = kStruct<WfEvent> (wfBody h)
                if state0.EapolCookie <> 0 && e.code = state0.EapolCookie then
                    state0.EapolCookie <- 0
                    if e.arg = 1 then wlFinishHandshake state0 else wlFailBss state0
            elif k = wfkBeaconLoss && not state0.Rfkill && state0.State = wlSConnected then wlLost state0 4
            elif k = wfkRfkill then
                let e = kStruct<WfEvent> (wfBody h)
                let blocked = e.code <> 0
                if blocked <> state0.Rfkill then
                    state0.Rfkill <- blocked
                    if state0.Rfkill then
                        // A power cycle discards the firmware scan job. Retire
                        // its cookie before accepting any subsequent completion.
                        if state0.ScanReq <> 0 then
                            wlScanReport state0 state0.ScanReq 132
                            state0.ScanReq <- 0
                            state0.ScanDeadline <- deadlineNever
                        // The driver has already dropped the link and retired the
                        // station. Do not enqueue a leave against the next boot.
                        state0.HoldLink <- false
                        wlGoIdle state0
                        state0.BssN <- 0
                        state0.ExLo <- 0
                        state0.ExHi <- 0
                        wlEvent state0 wlEvRfkill 1 wfStRfkill
                    else
                        wlEvent state0 wlEvRfkill 0 wfStIdle
                        if state0.Want = 1 then
                            state0.Connects <- 0
                            state0.Tries <- 0
                            state0.RetryShift <- 0
                            wlRescan state0
    bufRelease h

// ---------------------------------------------------------------- supplicant output
let wlOnSupp (state0: WlanState) (h: int) =
    if wfValid h && state0.SuppActive = 1 && (kStruct<WsData> (wfBody h)).attempt = state0.Attempt then
        let k = wfKind h
        if k = wskSaeTx && state0.State = wlSSae then
            let m = kStruct<WsData> (wfBody h)
            if wfFits h m.len && m.len <= 512 && (m.seq = 1 || m.seq = 2) && (m.status = 0 || m.status = 126) && (m.seq = 1 || m.status = 0) then
                if wlSendAuth state0 3 m.seq m.status (wfTailAddr h) m.len then
                    state0.StepMs <- deadlineInMs 3000L<ms>
                else wlFailBss state0
        elif k = wskSaeDone && state0.State = wlSSae then
            let m = kStruct<WsData> (wfBody h)
            if m.status = 0 then
                state0.Tries <- 0
                if wlSendAssoc state0 then wlSetStep state0 wlSAssoc 500
                else wlFailBss state0
            else wlFailBss state0
        elif k = wskEapolTx && (state0.State = wlSAssocDone || state0.State = wlSHandshake || state0.State = wlSConnected) then
            let m = kStruct<WsData> (wfBody h)
            let n = 14 + m.len
            let e = if m.len >= 4 && m.len <= wfMaxTail - 14 && wfFits h m.len then wfMsgAlloc wfkTxEapol n else 0
            if e > 0 then
                let t = wfTailAddr e
                macPut (kAdd t 0<bytes>) state0.CurLo state0.CurHi
                macPut (kAdd t 6<bytes>) (state0.MacLo) (state0.MacHi)
                wr16be (kAdd t 12<bytes>) 0x888E
                kCopy (kAdd t 14<bytes>) (wfTailAddr h) (m.len * 1<bytes>)
                let mutable x = kStruct<WfEapol> (wfBody e)
                x.cookie <- wlNextCookie state0
                x.len <- n
                if state0.State <> wlSConnected then state0.EapolCookie <- x.cookie
                if wfSend state0.Ports.Commands e <> 1 && state0.State <> wlSConnected then wlFailBss state0
            elif state0.State <> wlSConnected then wlFailBss state0
        elif k = wskSetKey && (state0.State = wlSAssocDone || state0.State = wlSHandshake || state0.State = wlSConnected) then
            let m = kStruct<WsKey> (wfBody h)
            let handshake = state0.State <> wlSConnected
            if wfFits h m.keyLen && m.keyLen = 16 then
                let rscOk = m.rsc >= 0L && m.rsc <= 0xFFFFFFFFFFFFL
                if m.flags = wfKeyIgtk && m.cipher = wfCipherBipCmac && m.keyIdx >= 4 && m.keyIdx <= 5 && state0.Mfp > 0 && rscOk then
                    let idx = m.keyIdx - 4
                    let p = kAdd state0.PmfBuf ((idx * 24) * 1<bytes>)
                    kCopy p (wfTailAddr h) 16<bytes>
                    kWr64 p 16<bytes> m.rsc
                    state0.IgtkMask <- state0.IgtkMask ||| (1 <<< idx)
                    state0.KeysInstalled <- state0.KeysInstalled ||| wfKeyIgtk
                    wlFinishHandshake state0
                elif m.cipher = wfCipherCcmp && rscOk &&
                     ((m.flags = wfKeyGroup && m.keyIdx >= 0 && m.keyIdx <= 3) ||
                      (handshake && m.flags = wfKeyPairwise && m.keyIdx = 0)) then
                    let e = wfMsgAlloc wfkSetKey m.keyLen
                    if e > 0 then
                        let mutable x = kStruct<WfSetKey> (wfBody e)
                        x.cookie <- wlNextCookie state0
                        x.cipher <- m.cipher
                        x.keyIdx <- m.keyIdx
                        x.flags <- m.flags
                        x.keyLen <- m.keyLen
                        x.rsc <- m.rsc
                        kCopy (wfTailAddr e) (wfTailAddr h) 16<bytes>
                        let sent = wfSend state0.Ports.Commands e
                        if handshake then
                            if sent = 1 then state0.KeysPending <- state0.KeysPending + 1
                            else wlFailBss state0
                        elif sent <> 1 then wlRekeyFail state0 false 11
                    elif handshake then wlFailBss state0
                    else wlRekeyFail state0 false 12
                elif handshake then wlFailBss state0
                elif m.flags = wfKeyGroup || (m.flags = wfKeyIgtk && state0.Mfp > 0) then wlRekeyFail state0 (m.flags = wfKeyIgtk) 22
            elif handshake then wlFailBss state0
            elif m.flags = wfKeyGroup || (m.flags = wfKeyIgtk && state0.Mfp > 0) then wlRekeyFail state0 (m.flags = wfKeyIgtk) 22
        elif k = wskDone then
            let m = kStruct<WsData> (wfBody h)
            if m.status <> 0 && (state0.State = wlSAssocDone || state0.State = wlSHandshake) then
                wlSendDeauth state0 15
                wlFailBss state0
            elif m.status = 0 && (state0.State = wlSAssocDone || state0.State = wlSHandshake) then
                state0.HandshakeDone <- 1
                wlFinishHandshake state0
    if wfValid h && wfKind h = wskSetKey then kZero (wfTailAddr h) ((bufLen h - wfTail) * 1<bytes>)
    bufRelease h

// ---------------------------------------------------------------- control peer
let private wlStatusReply (state0: WlanState) (requestId: int) =
    let h = wfMsgAlloc wukStatus 0
    if h <= 0 then false
    else
        let mutable m = kStruct<WuMsg> (wfBody h)
        m.requestId <- requestId
        m.surveyId <- if state0.ScanClient then state0.ScanClientId else 0
        m.state <- wlUserState state0
        m.bssidLo <- state0.CurLo
        m.bssidHi <- state0.CurHi
        m.sec <- state0.Sec
        m.arg <- state0.Roams
        m.arg2 <- if state0.Ready then 1 else 0
        if state0.Cur >= 0 && state0.Cur < state0.BssN then
            m.chan <- wlB state0 state0.Cur 24
            m.band <- wlB state0 state0.Cur 16
            m.rssi <- wlB state0 state0.Cur 32
        wfSend state0.Ports.Replies h = 1

let wlOnClient (state0: WlanState) (h: int) =
    if wfValid h then
        let k = wfKind h
        let m = kStruct<WuMsg> (wfBody h)
        // A blocked station normally sends no requests to the driver.
        // Give query-only RF pins a fresh sample on explicit user actions.
        if state0.MediaTek && (k = wukStatus || k = wukWatch ||
           (state0.Rfkill && (k = wukScan || k = wukConnect || k = wukPs))) then
            wlSendCookie state0 wfkRefreshRadio 0 |> ignore
        // A command advances the watched epoch before any event it causes.
        // Always send the resulting image (also for a rejected command).
        if k = wukWatch || (state0.WatchId <> 0 && (k = wukScan || k = wukConnect || k = wukDisconnect)) then
            state0.WatchId <- m.requestId
            state0.WatchDirty <- true
        if k = wukStatus then wlStatusReply state0 m.requestId |> ignore
        elif k = wukScan then
            if state0.ScanReq <> 0 then
                // Never relabel a previous survey or directed connect scan
                // with the retry's id. Leave the original owner intact.
                let reply = wfMsgAlloc wukScanEnd 0
                if reply > 0 then
                    let mutable busy = kStruct<WuMsg> (wfBody reply)
                    busy.requestId <- m.requestId
                    busy.status <- 16
                    wfSend state0.Ports.Replies reply |> ignore
                wlTag (); putS "scan busy id="; putd m.requestId; nl ()
            else
                state0.ScanClientId <- m.requestId
                state0.ScanClient <- true
                if not state0.Ready then wlScanReport state0 0 19
                elif state0.Rfkill then wlScanReport state0 0 132
                elif not (wlSendScan state0 kptrNull 0) then wlScanReport state0 0 11
                else
                    wlTag (); putS "scan start id="; putd m.requestId
                    putS " cookie="; putd state0.ScanReq; nl ()
        elif k = wukConnect then
            let sl = m.ssidLen
            let pl = m.pwLen
            if not state0.Ready then
                kZero (wfTailAddr h) ((bufLen h - wfTail) * 1<bytes>)
                wlEvent state0 wlEvFailed 19 wfStIdle
            elif sl <= 0 || sl > 32 || pl < 0 || pl > 63 || not (wfFits h (sl + pl)) then
                kZero (wfTailAddr h) ((bufLen h - wfTail) * 1<bytes>)
                wlEvent state0 wlEvFailed 22 (wlUserState state0)
            else
                if state0.State <> wfStIdle then
                    if state0.State = wlSConnected || state0.State = wlSPort then wlSendDeauth state0 3
                    wlLeave state0 false
                wlForget state0
                kWr64 state0.WantSsid 0<bytes> (int64 sl)
                kCopy (kAdd state0.WantSsid 8<bytes>) (wfTailAddr h) (sl * 1<bytes>)
                kWr64 state0.WantSsid 64<bytes> (int64 pl)
                if pl > 0 then kCopy (kAdd state0.WantSsid 72<bytes>) (kAdd (wfTailAddr h) (sl * 1<bytes>)) (pl * 1<bytes>)
                kZero (wfTailAddr h) ((bufLen h - wfTail) * 1<bytes>)
                state0.Want <- 1
                state0.Connects <- 0
                state0.Tries <- 0
                if state0.Rfkill then wlEvent state0 wlEvRfkill 1 wfStRfkill else wlTryConnect state0
        elif k = wukDisconnect then
            if state0.State = wlSConnected || state0.State = wlSPort then wlSendDeauth state0 3
            if state0.State <> wfStIdle then wlLeave state0 false
            wlForget state0
            wlEvent state0 wlEvDisconnected 3 wfStIdle
        elif k = wukPs then wlPsRequest state0 m.arg
    bufRelease h

let wlTick (state0: WlanState) =
    if state0.PsCookie <> 0 && deadlinePassed state0.PsDeadline then wlPsFinish state0 110
    if state0.ScanReq <> 0 && deadlinePassed state0.ScanDeadline then
        let c = state0.ScanReq
        wlTag (); putS "scan timeout cookie="; putd c; nl ()
        wlSendCookie state0 wfkScanAbort c |> ignore
        wlOnScanDone state0 c 110
    if state0.State = wlSRetry then
        if deadlinePassed state0.StepMs && not state0.Rfkill then wlRescan state0
    elif state0.State = wlSScan then
        // An in-flight survey has its own cookie and deadline above.
        if state0.ScanReq = 0 && deadlinePassed state0.StepMs then wlRescan state0
    elif state0.State >= wlSJoin && state0.State <> wlSConnected && deadlinePassed state0.StepMs then
        state0.Tries <- state0.Tries + 1
        if state0.Tries >= 3 || (state0.State <> wlSAuth && state0.State <> wlSAssoc) then wlFailBss state0
        elif state0.State = wlSAuth then
            if wlSendAuth state0 0 1 0 kptrNull 0 then wlSetStep state0 wlSAuth 500
            else wlFailBss state0
        else
            if wlSendAssoc state0 then wlSetStep state0 wlSAssoc 500
            else wlFailBss state0

let wlanMain (ports: WlanPorts) =
    bufCapStrict ()
    let state0 = newWlanState ports
    let pages = (wlBssMax * wlBssStride + 4095) / 4096
    state0.Bss <- pageAllocContiguousK pages
    state0.WantSsid <- pageAllocK ()
    state0.FrameBuf <- pageAllocK ()
    state0.PmfBuf <- pageAllocK ()
    if not (kIsNull state0.Bss || kIsNull state0.WantSsid || kIsNull state0.FrameBuf || kIsNull state0.PmfBuf) then
        kZero state0.WantSsid 136<bytes>
        wlTag ()
        putS "up\n"
        let driver = Wrap(endpointRecvEvent ports.Events, fun h -> state0.PendH <- h; 2)
        let supplicant = Wrap(endpointRecvEvent ports.SupplicantEvents, fun h -> state0.PendH <- h; 3)
        let client = Wrap(endpointRecvEvent ports.Requests, fun h -> state0.PendH <- h; 4)
        let mutable supp = supplicant
        let mutable req = if int64 ports.Requests = 0L then Never else client
        let mutable evt = Choose(driver, Choose(supp, req))
        let mutable running = true
        let writable = Wrap(EndpointWritable(ports.Replies, 1), fun _ -> 5)
        let mutable retry = Never
        while running do
            let step =
                if state0.State = wlSConnected || (state0.State = wlSScan && state0.ScanReq <> 0) ||
                   (state0.State = wlSRetry && state0.Rfkill) then deadlineNever
                else state0.StepMs
            let due = deadlineEarliest step (deadlineEarliest state0.ScanDeadline state0.PsDeadline)
            let selected = syncUntil (if state0.WatchDirty && state0.WatchId <> 0 then Choose(retry, evt) else evt) due
            let h = state0.PendH
            let before = wlUserState state0
            let ready = state0.Ready
            let current = state0.Cur
            if selected >= 2 && selected <= 4 && h = ENDPOINT_CLOSED then
                if selected = 2 then running <- false
                elif selected = 3 then
                    supp <- Never
                    evt <- Choose(driver, Choose(supp, req))
                    if state0.SuppActive = 1 then wlGiveUp state0 19
                else
                    req <- Never
                    state0.WatchId <- 0
                    retry <- Never
                    evt <- Choose(driver, Choose(supp, req))
                    if state0.Ready && state0.Want = 1 then wlGiveUp state0 19
            elif selected = 2 && wfTake ports.Events h then wlOnDevEvent state0 h
            elif selected = 3 && wfTake ports.SupplicantEvents h then wlOnSupp state0 h
            elif selected = 4 && wfTake ports.Requests h then wlOnClient state0 h
            if running then
                wlTick state0
                if state0.WatchId <> 0 then
                    if before <> wlUserState state0 || ready <> state0.Ready || current <> state0.Cur then
                        state0.WatchDirty <- true
                    if state0.WatchDirty then
                        let room = endpointSendRoom ports.Replies
                        if room = ENDPOINT_CLOSED then
                            state0.WatchId <- 0
                            retry <- Never
                        elif room = 0 then retry <- writable
                        elif endpointReceiverForSend ports.Replies <= 0 then
                            retry <- Wrap(EndpointReceiverInstalled ports.Replies, fun _ -> 5)
                        else
                            let generation = bufGeneration ()
                            if wlStatusReply state0 state0.WatchId then
                                state0.WatchDirty <- false
                                retry <- Never
                            elif endpointSendRoom ports.Replies <= 0 then retry <- writable
                            else retry <- Wrap(BuffersChanged generation, fun _ -> 5)
        wlSuppStop state0
    if not (kIsNull state0.PmfBuf) then
        kZero state0.PmfBuf 4096<bytes>
        pageFreeK state0.PmfBuf
    if not (kIsNull state0.WantSsid) then
        kZero state0.WantSsid 4096<bytes>
        pageFreeK state0.WantSsid
    if not (kIsNull state0.FrameBuf) then pageFreeK state0.FrameBuf
    if not (kIsNull state0.Bss) then
        for i in 0 .. pages - 1 do pageFreeK (kAdd state0.Bss ((i * 4096) * 1<bytes>))
