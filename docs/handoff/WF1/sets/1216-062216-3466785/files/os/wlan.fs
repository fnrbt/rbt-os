[<AutoOpen>]
module Wlan

// ============================================================================
// wlan: the chip-agnostic 802.11 station layer ("mac80211-lite"), one proc for
// every Wi-Fi device (track WF).
//
//   drivers --wfRegRing--> wlan            (WfRegister: cmd + evt rings)
//   wlan --dev cmd ring--> driver          (scan / join / tx mgmt / assoc / keys / port)
//   driver --dev evt ring--> wlan          (done, rx mgmt, rx eapol, tx status, beacon loss, rfkill)
//   wlan <--> supplicant (wfSuppRing / wfSuppOut)  WPA2-PSK / WPA3-SAE
//   clients --wfAppRing--> wlan (WuOpen), then their own req / resp rings
//
// wlan builds and parses every management frame (auth, assoc, deauth), keeps
// the BSS table, runs the connect state machine, roams on beacon loss / AP
// loss inside the ESS, and drives the supplicant.  Data never passes through
// wlan: the driver talks 802.3 to the network stack (netdev).
// All tables are out-of-heap pages owned by this proc.
// ============================================================================

let wlTag () = putS "[WLAN] "

// ---------------------------------------------------------------- devices
let mutable wlDevN = 0
let mutable wlDevTab = 0               // per dev 64 B: chip caps macLo macHi cmd evt rfkill
let wlDevChip (d: int) = ptrRead64 (wlDevTab + d * 64)
let wlDevCaps (d: int) = ptrRead64 (wlDevTab + d * 64 + 8)
let wlDevMacLo (d: int) = ptrRead64 (wlDevTab + d * 64 + 16)
let wlDevMacHi (d: int) = ptrRead64 (wlDevTab + d * 64 + 24)
let wlDevCmd (d: int) = ptrRead64 (wlDevTab + d * 64 + 32)
let wlDevEvt (d: int) = ptrRead64 (wlDevTab + d * 64 + 40)
let wlDevRfkill (d: int) = ptrRead64 (wlDevTab + d * 64 + 48)
let wlDevSetRfkill (d: int) (v: int) = ptrWrite64 (wlDevTab + d * 64 + 48) v

// ---------------------------------------------------------------- BSS table
// entry 256 B: +0 bssidLo +8 bssidHi +16 band +24 chan +32 rssi +40 sec
// +48 beaconInt +56 dtim +64 cap +72 lastMs +80 mfp(0/1/2) +88 h2e +96 akm
// +104 ssidLen +112 ssid[32] +144 rsneLen +152 rsne[96] (IE incl. id/len)
let wlBssMax = 48
let mutable wlBss = 0
let mutable wlBssN = 0
let wlB (i: int) (o: int) = ptrRead64 (wlBss + i * 256 + o)
let wlBSet (i: int) (o: int) (v: int) = ptrWrite64 (wlBss + i * 256 + o) v
let wlBssSsid (i: int) = wlBss + i * 256 + 112
let wlBssRsne (i: int) = wlBss + i * 256 + 152

let wlBssFind (lo: int) (hi: int) =
    let mutable r = -1
    let mutable i = 0
    while i < wlBssN && r < 0 do
        if wlB i 0 = lo && wlB i 8 = hi then r <- i
        i <- i + 1
    r

// RSN element: AKM + MFP bits -> (sec, akm, mfp)
let wlParseRsn (e: int) (i: int) =
    let len = rd8 (e + 1)
    let p = e + 2
    // version 2, group 4, pairwise count 2 + 4n, akm count 2 + 4n, caps 2
    let pc = if len >= 8 then rd16le (p + 6) else 0
    let ao = 8 + 4 * pc
    let ac = if len >= ao + 2 then rd16le (p + ao) else 0
    let mutable akm = 0
    let mutable j = 0
    while j < ac do
        let s = p + ao + 2 + 4 * j
        if rd8 s = 0 && rd8 (s + 1) = 0x0F && rd8 (s + 2) = 0xAC then
            let t = rd8 (s + 3)
            if t = 8 && akm <> 8 then akm <- 8
            elif t = 2 && akm = 0 then akm <- 2
        j <- j + 1
    let co = ao + 2 + 4 * ac
    let caps = if len >= co + 2 then rd16le (p + co) else 0
    let mfp = if caps &&& 0x40 <> 0 then 2 elif caps &&& 0x80 <> 0 then 1 else 0
    wlBSet i 96 akm
    wlBSet i 40 (if akm = 8 then wfSecWpa3 elif akm = 2 then wfSecWpa2 else wfSecWpa2)
    wlBSet i 80 mfp
    let n = if len + 2 > 96 then 96 else len + 2
    memCopy (wlBssRsne i) e n
    wlBSet i 144 n

// Beacon / probe response (24-byte header, frame body at +24)
let wlOnBeacon (f: int) (len: int) (band: int) (chan: int) (rssi: int) =
    if len >= 36 then
        let lo = macLoAt (f + 16)
        let hi = macHiAt (f + 16)
        let mutable i = wlBssFind lo hi
        if i < 0 && wlBssN < wlBssMax then
            i <- wlBssN
            wlBssN <- wlBssN + 1
            memzero (wlBss + i * 256) 256
            wlBSet i 0 lo
            wlBSet i 8 hi
        if i >= 0 then
            let ies = f + 36
            let ilen = len - 36
            wlBSet i 16 band
            let ds = ieFind ies ilen 3
            wlBSet i 24 (if ds <> 0 && band = wfBand2 then rd8 (ds + 2) else chan)
            wlBSet i 32 rssi
            wlBSet i 48 (rd16le (f + 32))
            wlBSet i 64 (rd16le (f + 34))
            wlBSet i 72 (wfNowMs ())
            let tim = ieFind ies ilen 5
            if tim <> 0 then wlBSet i 56 (rd8 (tim + 3))
            let ss = ieFind ies ilen ieSsid
            if ss <> 0 then
                let n = if rd8 (ss + 1) > 32 then 32 else rd8 (ss + 1)
                wlBSet i 104 n
                memCopy (wlBssSsid i) (ss + 2) n
            let rsn = ieFind ies ilen 48
            if rsn <> 0 then wlParseRsn rsn i
            else
                wlBSet i 40 wfSecOpen
                wlBSet i 144 0
            let x = ieFind ies ilen 244
            wlBSet i 88 (if x <> 0 && rd8 (x + 1) >= 1 && (rd8 (x + 2) &&& 0x20) <> 0 then 1 else 0)

// ---------------------------------------------------------------- clients
let wlCliMax = 8
let mutable wlCliN = 0
let mutable wlCliTab = 0               // per client 16 B: req, resp
let wlCliReq (c: int) = ptrRead64 (wlCliTab + c * 16)
let wlCliResp (c: int) = ptrRead64 (wlCliTab + c * 16 + 8)

let wlReply (ring: int) (kind: int) (fill: int -> unit) (tail: int) (tailLen: int) =
    let h = wfMsgAlloc kind tailLen
    if h > 0 then
        let m = wfBody h
        fill m
        if tailLen > 0 then memCopy (wfTailAddr h) tail tailLen
        wfSend ring h |> ignore

// broadcast an event to every client
let wlEventAll (code: int) (arg: int) (state: int) =
    let mutable c = 0
    while c < wlCliN do
        let h = wfMsgAlloc wukEvent 0
        if h > 0 then
            let mutable m = structAt<WuMsg> (wfBody h)
            m.op <- code
            m.arg <- arg
            m.state <- state
            wfSend (wlCliResp c) h |> ignore
        c <- c + 1

// ---------------------------------------------------------------- connection state (device 0 drives the link)
let mutable wlDev = 0
let mutable wlState = wfStIdle
let mutable wlCookie = 100
let mutable wlWant = 0                 // 1 = user wants a connection
let mutable wlWantSsid = 0             // page: +0 ssidLen, +8 ssid[32], +64 pwLen, +72 pw[64]
let mutable wlCur = -1                 // BSS index we use
let mutable wlCurLo = 0
let mutable wlCurHi = 0
let mutable wlAid = 0
let mutable wlStepMs = 0               // deadline of the current step
let mutable wlTries = 0
let mutable wlScanReq = 0              // cookie of our outstanding scan (0 none)
let mutable wlScanClient = -1          // client that asked for a scan (-1 = internal)
let mutable wlWaitCookie = 0
let mutable wlRoams = 0
let mutable wlConnects = 0
let mutable wlSec = 0
let mutable wlMfp = 0
let mutable wlSuppActive = 0
let mutable wlFrameBuf = 0             // page to build frames
let mutable wlSeq = 0

// states inside wfStAuth / wfStAssoc etc. are kept in wlState directly:
let wlSJoin = 10                       // waiting for join done
let wlSAuth = 11                       // waiting for auth response
let wlSAssoc = 12                      // waiting for assoc response
let wlSAssocDone = 13                  // waiting for driver assoc done
let wlSHandshake = 14                  // supplicant running
let wlSConnected = 15
let wlSScan = 16                       // connect scan
let wlSSae = 17                        // SAE exchange through the supplicant

let wlNextCookie () =
    wlCookie <- wlCookie + 1
    wlCookie

let wlUserState () =
    if wlDevN > 0 && wlDevRfkill wlDev = 1 then wfStRfkill
    elif wlState = wlSConnected then wfStConnected
    elif wlState = wlSHandshake || wlState = wlSSae then wfStHandshake
    elif wlState = wlSAssoc || wlState = wlSAssocDone then wfStAssoc
    elif wlState = wlSAuth || wlState = wlSJoin then wfStAuth
    elif wlState = wlSScan then wfStScanning
    else wfStIdle

// ---------------------------------------------------------------- requests to the driver
let wlCmd (h: int) = wfSend (wlDevCmd wlDev) h |> ignore

let wlSendScan (bands: int) (ssid: int) (ssidLen: int) =
    let h = wfMsgAlloc wfkScan ssidLen
    if h > 0 then
        let c = wlNextCookie ()
        let mutable m = structAt<WfScan> (wfBody h)
        m.cookie <- c
        m.bands <- bands
        m.ssidLen <- ssidLen
        if ssidLen > 0 then memCopy (wfTailAddr h) ssid ssidLen
        wlScanReq <- c
        wlCmd h

let wlSendCookie (kind: int) (arg: int) =
    let h = wfMsgAlloc kind 0
    let c = wlNextCookie ()
    if h > 0 then
        let mutable m = structAt<WfCookie> (wfBody h)
        m.cookie <- c
        m.arg <- arg
        wlCmd h
    c

// Management frame: 24-byte header to cur BSS + body (bodyLen bytes at wlFrameBuf + 24)
let wlTxMgmt (fc: int) (bodyLen: int) (protect: int) =
    let len = 24 + bodyLen
    let h = wfMsgAlloc wfkTxMgmt len
    if h > 0 then
        let t = wfTailAddr h
        let f = wlFrameBuf
        memzero f 24
        ptrWrite8 f fc
        macPut (f + 4) wlCurLo wlCurHi
        macPut (f + 10) (wlDevMacLo wlDev) (wlDevMacHi wlDev)
        macPut (f + 16) wlCurLo wlCurHi
        memCopy t f len
        let mutable m = structAt<WfTxMgmt> (wfBody h)
        m.cookie <- wlNextCookie ()
        m.len <- len
        m.protect <- protect
        wlCmd h

let wlSendAuth (alg: int) (seq: int) (status: int) (extra: int) (extraLen: int) =
    let b = wlFrameBuf + 24
    wr16le b alg
    wr16le (b + 2) seq
    wr16le (b + 4) status
    if extraLen > 0 then memCopy (b + 6) extra extraLen
    wlTxMgmt 0xB0 (6 + extraLen) 0

let wlSendDeauth (reason: int) =
    wr16le (wlFrameBuf + 24) reason
    wlTxMgmt 0xC0 2 (if wlMfp > 0 && wlState = wlSConnected then 1 else 0)

// IEs common to assoc / reassoc: SSID, rates, (RSNE)
let wlAssocIes (p0: int) =
    let mutable p = p0
    let i = wlCur
    let n = wlB i 104
    ptrWrite8 p 0
    ptrWrite8 (p + 1) n
    memCopy (p + 2) (wlBssSsid i) n
    p <- p + 2 + n
    let rates = if wlB i 16 = wfBand2 then [| 1; 8; 0x82; 0x84; 0x8b; 0x96; 0x0c; 0x12; 0x18; 0x24 |] else [| 1; 8; 0x8c; 0x12; 0x98; 0x24; 0xb0; 0x48; 0x60; 0x6c |]
    let mutable k = 0
    while k < Array.length rates do
        ptrWrite8 (p + k) rates.[k]
        k <- k + 1
    p <- p + Array.length rates
    if wlSec <> wfSecOpen then
        // own RSNE: CCMP group + pairwise, the BSS's AKM, MFP capable (required for SAE)
        let akm = wlB i 96
        let rs = [| 48; 20; 1; 0; 0; 0x0F; 0xAC; 4; 1; 0; 0; 0x0F; 0xAC; 4; 1; 0; 0; 0x0F; 0xAC; akm; 0; 0 |]
        k <- 0
        while k < Array.length rs do
            ptrWrite8 (p + k) rs.[k]
            k <- k + 1
        let caps = if wlMfp = 2 then 0xC0 elif wlMfp = 1 then 0x80 else 0
        ptrWrite8 (p + 20) caps
        p <- p + Array.length rs
    p - p0

let wlSendAssoc () =
    let b = wlFrameBuf + 24
    wr16le b (wlB wlCur 64 &&& 0x0431 ||| 1)    // ESS + privacy / short preamble / short slot as advertised
    wr16le (b + 2) 10                            // listen interval
    let n = wlAssocIes (b + 4)
    wlTxMgmt 0x00 (4 + n) 0

// ---------------------------------------------------------------- connect state machine
let wlSetStep (st: int) (ms: int) =
    wlState <- st
    wlStepMs <- wfNowMs () + ms

let wlSsidMatches (i: int) =
    let n = ptrRead64 wlWantSsid
    if wlB i 104 = n && bytesEq (wlBssSsid i) (wlWantSsid + 8) n = 1 then 1 else 0

// best BSS for the wanted SSID, excluding (exLo, exHi); -1 = none
let wlPick (exLo: int) (exHi: int) =
    let now = wfNowMs ()
    let mutable best = -1
    let mutable i = 0
    while i < wlBssN do
        if wlSsidMatches i = 1 && now - wlB i 72 < 30000 && not (wlB i 0 = exLo && wlB i 8 = exHi) then
            if best < 0 || wlB i 32 > wlB best 32 then best <- i
        i <- i + 1
    best

let wlStartJoin (i: int) =
    wlCur <- i
    wlCurLo <- wlB i 0
    wlCurHi <- wlB i 8
    wlSec <- wlB i 40
    wlMfp <- (if wlSec = wfSecWpa3 then 2 else wlB i 80)
    wlTries <- 0
    wlTag ()
    putS "join "
    putMac wlCurLo wlCurHi
    putS " ch "
    putd (wlB i 24)
    putS " rssi "
    putd (wfSx32 (wlB i 32))
    putS (if wlSec = wfSecOpen then " open\n" elif wlSec = wfSecWpa2 then " wpa2\n" else " wpa3\n")
    let h = wfMsgAlloc wfkJoin 0
    if h > 0 then
        let c = wlNextCookie ()
        let mutable m = structAt<WfJoin> (wfBody h)
        m.cookie <- c
        m.band <- wlB i 16
        m.chan <- wlB i 24
        m.beaconInt <- (if wlB i 48 > 0 then wlB i 48 else 100)
        m.dtim <- (if wlB i 56 > 0 then wlB i 56 else 1)
        m.bssidLo <- wlCurLo
        m.bssidHi <- wlCurHi
        m.mfp <- (if wlMfp > 0 then 1 else 0)
        wlWaitCookie <- c
        wlCmd h
    wlSetStep wlSJoin 2000

let wlConnectScan () =
    wlSetStep wlSScan 25000
    wlScanClient <- -1
    wlSendScan 0 (wlWantSsid + 8) (ptrRead64 wlWantSsid)

// try to (re)connect: a fresh-enough BSS or scan for one
let wlTryConnect (exLo: int) (exHi: int) =
    let i = wlPick exLo exHi
    if i >= 0 then wlStartJoin i else wlConnectScan ()

// ---------------------------------------------------------------- supplicant glue
// WsStart tail: password | ssid | AP RSNE | own RSNE
let wlSuppStart () =
    let pwLen = ptrRead64 (wlWantSsid + 64)
    let sl = ptrRead64 wlWantSsid
    let apr = wlB wlCur 144
    let own = wlFrameBuf + 1024
    let ol = wlAssocIes (wlFrameBuf + 512)
    // own RSNE is the last IE wlAssocIes wrote (22 bytes)
    memCopy own (wlFrameBuf + 512 + ol - 22) 22
    let h = wfMsgAlloc wskStart (pwLen + sl + apr + 22)
    if h > 0 then
        let mutable m = structAt<WsStart> (wfBody h)
        m.dev <- wlDev
        m.akm <- wlB wlCur 96
        m.mfp <- wlMfp
        m.pwLen <- pwLen
        m.ssidLen <- sl
        m.apRsneLen <- apr
        m.ownRsneLen <- 22
        m.ownLo <- wlDevMacLo wlDev
        m.ownHi <- wlDevMacHi wlDev
        m.bssidLo <- wlCurLo
        m.bssidHi <- wlCurHi
        m.h2e <- wlB wlCur 88
        let t = wfTailAddr h
        memCopy t (wlWantSsid + 72) pwLen
        memCopy (t + pwLen) (wlWantSsid + 8) sl
        memCopy (t + pwLen + sl) (wlBssRsne wlCur) apr
        memCopy (t + pwLen + sl + apr) own 22
        wfSend wfSuppRing h |> ignore

let wlSuppStop () =
    if wlSuppActive = 1 then
        wlSuppActive <- 0
        let h = wfMsgAlloc wskStop 0
        if h > 0 then wfSend wfSuppRing h |> ignore

let wlSuppData (kind: int) (src: int) (len: int) (seq: int) (status: int) =
    let h = wfMsgAlloc kind len
    if h > 0 then
        let mutable m = structAt<WsData> (wfBody h)
        m.dev <- wlDev
        m.len <- len
        m.seq <- seq
        m.status <- status
        memCopy (wfTailAddr h) src len
        wfSend wfSuppRing h |> ignore

let wlAuthStart () =
    if wlSec = wfSecWpa3 then
        wlSetStep wlSSae 3000
        wlSuppActive <- 1
        wlSuppStart ()
    else
        wlSetStep wlSAuth 500
        wlSendAuth 0 1 0 0 0

// event codes (WuMsg.op of wukEvent)
let wlEvConnected = 1
let wlEvDisconnected = 2
let wlEvRoaming = 3
let wlEvRfkill = 4
let wlEvFailed = 5

let wlGoIdle () =
    wlSuppStop ()
    wlState <- wfStIdle
    wlCur <- -1

// Drop the current BSS (keep the netdev link up when we will reconnect)
let wlLeave (keepLink: int) =
    wlSendCookie wfkLeave keepLink |> ignore
    wlGoIdle ()

let wlFailBss () =
    let lo = wlCurLo
    let hi = wlCurHi
    let i = wlBssFind lo hi
    if i >= 0 then wlBSet i 72 0
    wlLeave 0
    wlTag ()
    putS "connect attempt failed\n"
    wlConnects <- wlConnects + 1
    if wlWant = 1 && wlConnects < 6 then wlTryConnect lo hi
    else
        wlWant <- 0
        wlEventAll wlEvFailed 0 wfStIdle

// Connection lost (beacon loss / deauth / disassoc): roam within the ESS
let wlLost (why: int) =
    let lo = wlCurLo
    let hi = wlCurHi
    let i = wlBssFind lo hi
    if i >= 0 then wlBSet i 72 0
    wlTag ()
    putS "link lost ("
    putd why
    putS ") from "
    putMac lo hi
    nl ()
    wlRoams <- wlRoams + 1
    wlLeave wlWant
    if wlWant = 1 then
        wlEventAll wlEvRoaming why wfStScanning
        wlConnects <- 0
        wlTryConnect lo hi
    else wlEventAll wlEvDisconnected why wfStIdle

let wlConnected () =
    wlSendCookie wfkPort 1 |> ignore
    wlState <- wlSConnected
    wlConnects <- 0
    wlTag ()
    putS "connected to "
    putMac wlCurLo wlCurHi
    putS " aid "
    putd wlAid
    nl ()
    wlEventAll wlEvConnected wlAid wfStConnected

// ---------------------------------------------------------------- driver events
let wlScanReport () =
    if wlScanClient >= 0 && wlScanClient < wlCliN then
        let r = wlCliResp wlScanClient
        let mutable i = 0
        while i < wlBssN do
            let h = wfMsgAlloc wukBss (wlB i 104)
            if h > 0 then
                let mutable m = structAt<WuMsg> (wfBody h)
                m.sec <- wlB i 40
                m.ssidLen <- wlB i 104
                m.chan <- wlB i 24
                m.band <- wlB i 16
                m.rssi <- wlB i 32
                m.bssidLo <- wlB i 0
                m.bssidHi <- wlB i 8
                m.arg <- wlB i 80
                m.arg2 <- wlB i 88
                memCopy (wfTailAddr h) (wlBssSsid i) (wlB i 104)
                wfSend r h |> ignore
            i <- i + 1
        let h = wfMsgAlloc wukScanEnd 0
        if h > 0 then
            let mutable m = structAt<WuMsg> (wfBody h)
            m.arg <- wlBssN
            wfSend r h |> ignore
    wlScanClient <- -1

let wlOnScanDone (status: int) =
    wlScanReq <- 0
    wlTag ()
    putS "scan done status "
    putd status
    putS " bss "
    putd wlBssN
    nl ()
    wlScanReport ()
    if wlState = wlSScan then
        let i = wlPick 0 0
        if i >= 0 then wlStartJoin i
        else
            wlTries <- wlTries + 1
            if wlTries < 4 then wlConnectScan ()
            else
                wlGoIdle ()
                wlWant <- 0
                wlEventAll wlEvFailed 1 wfStIdle

let wlOnDone (h: int) =
    let m = structAt<WfDone> (wfBody h)
    let op = m.op
    let st = m.status
    if op = wfkScan then wlOnScanDone st
    elif op = wfkJoin && wlState = wlSJoin && m.cookie = wlWaitCookie then
        if st = 0 then wlAuthStart () else wlFailBss ()
    elif op = wfkAssoc && wlState = wlSAssocDone then
        if st <> 0 then wlFailBss ()
        elif wlSec = wfSecOpen then wlConnected ()
        else
            wlSetStep wlSHandshake 5000
            if wlSec = wfSecWpa2 then
                wlSuppActive <- 1
                wlSuppStart ()

let wlOnAuthFrame (f: int) (len: int) =
    let alg = rd16le (f + 24)
    let seq = rd16le (f + 26)
    let st = rd16le (f + 28)
    if alg = 3 && wlState = wlSSae then wlSuppData wskSaeRx (f + 30) (len - 30) seq st
    elif alg = 0 && wlState = wlSAuth && seq = 2 then
        if st = 0 then
            wlTries <- 0
            wlSetStep wlSAssoc 500
            wlSendAssoc ()
        else wlFailBss ()

let wlOnAssocResp (f: int) (len: int) =
    if wlState = wlSAssoc && len >= 30 then
        let st = rd16le (f + 26)
        if st = 0 then
            wlAid <- rd16le (f + 28) &&& 0x3FFF
            let h = wfMsgAlloc wfkAssoc 0
            if h > 0 then
                let mutable m = structAt<WfAssoc> (wfBody h)
                m.cookie <- wlNextCookie ()
                m.assoc <- 1
                m.aid <- wlAid
                m.dtim <- wlB wlCur 56
                m.beaconInt <- wlB wlCur 48
                m.mfp <- (if wlMfp > 0 then 1 else 0)
                wlCmd h
            wlSetStep wlSAssocDone 2000
        elif st = 30 then wlSetStep wlSAssoc 1100        // assoc comeback (PMF SA query)
        else wlFailBss ()

let wlOnRxMgmt (h: int) =
    let m = structAt<WfRxMgmt> (wfBody h)
    let f = wfTailAddr h
    let len = m.len
    let fc = rd8 f
    let fromCur = if macLoAt (f + 16) = wlCurLo && macHiAt (f + 16) = wlCurHi && wlState <> wfStIdle then 1 else 0
    if fc = fcBeacon || fc = fcProbeResp then wlOnBeacon f len m.band m.chan m.rssi
    elif fromCur = 1 then
        if fc = 0xB0 then wlOnAuthFrame f len
        elif fc = 0x10 || fc = 0x30 then wlOnAssocResp f len
        elif fc = 0xC0 || fc = 0xA0 then
            // an unprotected deauth/disassoc is ignored under PMF once keys exist
            let prot = m.flags &&& 1
            if wlMfp > 0 && wlState = wlSConnected && prot = 0 then
                wlTag ()
                putS "unprotected deauth ignored (PMF)\n"
            elif wlState = wlSConnected then wlLost (rd16le (f + 24))
            else wlFailBss ()

let wlOnDevEvent (d: int) (h: int) =
    let k = wfKind h
    if d = wlDev then
        if k = wfkDone then wlOnDone h
        elif k = wfkRxMgmt then wlOnRxMgmt h
        elif k = wfkRxEapol then
            let e = structAt<WfEapol> (wfBody h)
            if wlSuppActive = 1 then wlSuppData wskEapolRx (wfTailAddr h + 14) (e.len - 14) 0 0
        elif k = wfkBeaconLoss then
            if wlState = wlSConnected then wlLost 4
        elif k = wfkRfkill then
            let e = structAt<WfEvent> (wfBody h)
            wlDevSetRfkill d e.code
            wlTag ()
            putS (if e.code = 1 then "rfkill blocked\n" else "rfkill unblocked\n")
            if e.code = 1 then
                if wlState <> wfStIdle then wlLeave 0
                wlEventAll wlEvRfkill 1 wfStRfkill
            else
                wlEventAll wlEvRfkill 0 wfStIdle
                if wlWant = 1 then
                    wlConnects <- 0
                    wlTryConnect 0 0
    bufRelease h

// ---------------------------------------------------------------- supplicant output
let wlOnSupp (h: int) =
    let k = wfKind h
    if wlSuppActive = 1 then
        if k = wskSaeTx then
            let m = structAt<WsData> (wfBody h)
            wlSendAuth 3 m.seq m.status (wfTailAddr h) m.len
            wlStepMs <- wfNowMs () + 3000
        elif k = wskSaeDone then
            let m = structAt<WsData> (wfBody h)
            if m.status = 0 && wlState = wlSSae then
                wlTries <- 0
                wlSetStep wlSAssoc 500
                wlSendAssoc ()
            else wlFailBss ()
        elif k = wskEapolTx then
            let m = structAt<WsData> (wfBody h)
            let n = 14 + m.len
            let e = wfMsgAlloc wfkTxEapol n
            if e > 0 then
                let t = wfTailAddr e
                macPut t wlCurLo wlCurHi
                macPut (t + 6) (wlDevMacLo wlDev) (wlDevMacHi wlDev)
                wr16be (t + 12) 0x888E
                memCopy (t + 14) (wfTailAddr h) m.len
                let mutable x = structAt<WfEapol> (wfBody e)
                x.cookie <- wlNextCookie ()
                x.len <- n
                wlCmd e
        elif k = wskSetKey then
            let m = structAt<WsKey> (wfBody h)
            let e = wfMsgAlloc wfkSetKey m.keyLen
            if e > 0 then
                let mutable x = structAt<WfSetKey> (wfBody e)
                x.cookie <- wlNextCookie ()
                x.cipher <- m.cipher
                x.keyIdx <- m.keyIdx
                x.flags <- m.flags
                x.keyLen <- m.keyLen
                x.rsc <- m.rsc
                memCopy (wfTailAddr e) (wfTailAddr h) m.keyLen
                wlCmd e
        elif k = wskDone then
            let m = structAt<WsData> (wfBody h)
            if wlState = wlSHandshake then
                if m.status = 0 then wlConnected ()
                else
                    wlSendDeauth 15
                    wlFailBss ()
    bufRelease h

// ---------------------------------------------------------------- clients
let wlStatusReply (r: int) =
    let h = wfMsgAlloc wukStatus 0
    if h > 0 then
        let mutable m = structAt<WuMsg> (wfBody h)
        m.state <- wlUserState ()
        m.bssidLo <- wlCurLo
        m.bssidHi <- wlCurHi
        m.sec <- wlSec
        m.arg <- wlRoams
        m.arg2 <- wlDevN
        if wlCur >= 0 then
            m.chan <- wlB wlCur 24
            m.band <- wlB wlCur 16
            m.rssi <- wlB wlCur 32
        wfSend r h |> ignore

let wlOnClient (c: int) (h: int) =
    let k = wfKind h
    let m = structAt<WuMsg> (wfBody h)
    if k = wukStatus then wlStatusReply (wlCliResp c)
    elif wlDevN = 0 then wlEventAll wlEvFailed 9 wfStIdle
    elif k = wukScan then
        wlScanClient <- c
        if wlScanReq = 0 then wlSendScan 0 0 0
    elif k = wukConnect then
        let sl = if m.ssidLen > 32 then 32 else m.ssidLen
        let pl = if m.pwLen > 63 then 63 else m.pwLen
        ptrWrite64 wlWantSsid sl
        memCopy (wlWantSsid + 8) (wfTailAddr h) sl
        ptrWrite64 (wlWantSsid + 64) pl
        memCopy (wlWantSsid + 72) (wfTailAddr h + sl) pl
        if wlState <> wfStIdle then wlLeave 0
        wlWant <- 1
        wlConnects <- 0
        wlTries <- 0
        if wlDevRfkill wlDev = 1 then wlEventAll wlEvRfkill 1 wfStRfkill
        else wlTryConnect 0 0
    elif k = wukDisconnect then
        wlWant <- 0
        if wlState = wlSConnected then wlSendDeauth 3
        if wlState <> wfStIdle then wlLeave 0
        wlEventAll wlEvDisconnected 3 wfStIdle
    elif k = wukPs then wlSendCookie wfkPs m.arg |> ignore
    bufRelease h

// ---------------------------------------------------------------- timers
let wlTick () =
    if wlState >= wlSJoin && wlState <> wlSConnected && wfNowMs () > wlStepMs then
        wlTries <- wlTries + 1
        if wlTries >= 3 || wlState = wlSJoin || wlState = wlSHandshake || wlState = wlSSae || wlState = wlSScan || wlState = wlSAssocDone then wlFailBss ()
        elif wlState = wlSAuth then
            wlSetStep wlSAuth 500
            wlSendAuth 0 1 0 0 0
        elif wlState = wlSAssoc then
            wlSetStep wlSAssoc 500
            wlSendAssoc ()

// ---------------------------------------------------------------- proc
let wlOnRegister (h: int) =
    let m = structAt<WfRegister> (wfBody h)
    if wlDevN < wfMaxDev then
        let d = wlDevN
        let a = wlDevTab + d * 64
        ptrWrite64 a m.chip
        ptrWrite64 (a + 8) m.caps
        ptrWrite64 (a + 16) m.macLo
        ptrWrite64 (a + 24) m.macHi
        ptrWrite64 (a + 32) (int m.cmdRing)
        ptrWrite64 (a + 40) (int m.evtRing)
        ptrWrite64 (a + 48) m.rfkill
        wlDevN <- wlDevN + 1
        wlTag ()
        putS "device "
        putd d
        putS (if m.chip = wfChipIwl then " iwl " else " mt7922 ")
        putMac m.macLo m.macHi
        putS " caps "
        putx16 m.caps
        putS (if m.rfkill = 1 then " rfkill\n" else "\n")
    bufRelease h

let wlOnOpen (h: int) =
    let m = structAt<WuOpen> (wfBody h)
    if wlCliN < wlCliMax then
        ptrWrite64 (wlCliTab + wlCliN * 16) (int m.reqRing)
        ptrWrite64 (wlCliTab + wlCliN * 16 + 8) (int m.respRing)
        wlCliN <- wlCliN + 1
    bufRelease h

// one event over every ring this proc listens on
// Wraps are pure: they stash (source, handle); the work runs after sync returns
let mutable wlPendH = 0
let mutable wlPendI = 0
let wlBuildEvent () =
    let mutable e = Choose(Wrap(Recv wfRegRing, fun h -> wlPendH <- h; 2),
                           Choose(Wrap(Recv wfAppRing, fun h -> wlPendH <- h; 3),
                                  Wrap(Recv wfSuppOut, fun h -> wlPendH <- h; 4)))
    let mutable d = 0
    while d < wlDevN do
        let dd = d
        e <- Choose(Wrap(Recv (wlDevEvt dd), fun h -> wlPendH <- h; wlPendI <- dd; 5), e)
        d <- d + 1
    let mutable c = 0
    while c < wlCliN do
        let cc = c
        e <- Choose(Wrap(Recv (wlCliReq cc), fun h -> wlPendH <- h; wlPendI <- cc; 6), e)
        c <- c + 1
    e

// 1 = the ring set changed (rebuild the event)
let wlDispatch (r: int) =
    if r = 2 then
        wlOnRegister wlPendH
        1
    elif r = 3 then
        wlOnOpen wlPendH
        1
    elif r = 4 then
        wlOnSupp wlPendH
        0
    elif r = 5 then
        wlOnDevEvent wlPendI wlPendH
        0
    elif r = 6 then
        wlOnClient wlPendI wlPendH
        0
    else 0

let wlanMain () =
    wlDevTab <- pageAllocContiguous 1
    wlCliTab <- pageAllocContiguous 1
    wlBss <- pageAllocContiguous ((wlBssMax * 256 + 4095) / 4096)
    wlWantSsid <- pageAllocContiguous 1
    wlFrameBuf <- pageAllocContiguous 1
    memzero wlDevTab 4096
    memzero wlCliTab 4096
    memzero wlWantSsid 4096
    wlTag ()
    putS "up\n"
    let mutable evt = wlBuildEvent ()
    let mutable running = 1
    while running = 1 do
        let r = sync evt (wfMs 50)
        if wlDispatch r = 1 then evt <- wlBuildEvent ()
        wlTick ()

let wlanBoot () =
    spawnWith 0 0 50 (fun () -> wlanMain ()) |> ignore
