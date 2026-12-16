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
// int32-clean (os/addr.fs): raw memory is KPtr; ring items / buf handles stay int until M6.
// ============================================================================

let wlTag () = putS "[WLAN] "

// ---------------------------------------------------------------- devices
let mutable wlDevN = 0
let mutable wlDevTab : KPtr = kptrNull  // per dev 64 B: chip caps macLo macHi cmd evt rfkill (int64 each)
let wlDevF (d: int) (o: int) : int = int (kRd64 wlDevTab (d * 64 + o))
let wlDevChip (d: int) = wlDevF d 0
let wlDevCaps (d: int) = wlDevF d 8
let wlDevMacLo (d: int) = wlDevF d 16
let wlDevMacHi (d: int) = wlDevF d 24
let wlDevCmd (d: int) = wlDevF d 32
let wlDevEvt (d: int) = wlDevF d 40
let wlDevRfkill (d: int) = wlDevF d 48
let wlDevSetRfkill (d: int) (v: int) = kWr64 wlDevTab (d * 64 + 48) (int64 v)

// ---------------------------------------------------------------- BSS table
// entry 256 B: +0 bssidLo +8 bssidHi +16 band +24 chan +32 rssi +40 sec
// +48 beaconInt +56 dtim +64 cap +72 lastMs +80 mfp(0/1/2) +88 h2e +96 akm
// +104 ssidLen +112 ssid[32] +144 rsneLen +152 rsne[96] (IE incl. id/len)
let wlBssMax = 48
let mutable wlBss : KPtr = kptrNull
let mutable wlBssN = 0
let wlB (i: int) (o: int) : int = int (kRd64 wlBss (i * 256 + o))
let wlBSet (i: int) (o: int) (v: int) = kWr64 wlBss (i * 256 + o) (int64 v)
let wlBssSsid (i: int) : KPtr = kAdd wlBss (i * 256 + 112)
let wlBssRsne (i: int) : KPtr = kAdd wlBss (i * 256 + 152)

let wlBssFind (lo: int) (hi: int) =
    let mutable r = -1
    let mutable i = 0
    while i < wlBssN && r < 0 do
        if wlB i 0 = lo && wlB i 8 = hi then r <- i
        i <- i + 1
    r

// RSN element: AKM + MFP bits -> (sec, akm, mfp)
let wlParseRsn (e: KPtr) (i: int) =
    let len = kRd8 e 1
    let p = kAdd e 2
    // version 2, group 4, pairwise count 2 + 4n, akm count 2 + 4n, caps 2
    let pc = if len >= 8 then kRd16le p 6 else 0
    let ao = 8 + 4 * pc
    let ac = if len >= ao + 2 then kRd16le p ao else 0
    let mutable akm = 0
    let mutable j = 0
    while j < ac do
        let s = ao + 2 + 4 * j
        if kRd8 p s = 0 && kRd8 p (s + 1) = 0x0F && kRd8 p (s + 2) = 0xAC then
            let t = kRd8 p (s + 3)
            if t = 8 && akm <> 8 then akm <- 8
            elif t = 2 && akm = 0 then akm <- 2
        j <- j + 1
    let co = ao + 2 + 4 * ac
    let caps = if len >= co + 2 then kRd16le p co else 0
    let mfp = if caps &&& 0x40 <> 0 then 2 elif caps &&& 0x80 <> 0 then 1 else 0
    wlBSet i 96 akm
    wlBSet i 40 (if akm = 8 then wfSecWpa3 elif akm = 2 then wfSecWpa2 else wfSecWpa2)
    wlBSet i 80 mfp
    let n = if len + 2 > 96 then 96 else len + 2
    kCopy (wlBssRsne i) e n
    wlBSet i 144 n

// Beacon / probe response (24-byte header, frame body at +24)
let wlOnBeacon (f: KPtr) (len: int) (band: int) (chan: int) (rssi: int) =
    if len >= 36 then
        let lo = kMacLo f 16
        let hi = kMacHi f 16
        let mutable i = wlBssFind lo hi
        if i < 0 && wlBssN < wlBssMax then
            i <- wlBssN
            wlBssN <- wlBssN + 1
            kZero (kAdd wlBss (i * 256)) 256
            wlBSet i 0 lo
            wlBSet i 8 hi
        if i >= 0 then
            let ies = kAdd f 36
            let ilen = len - 36
            wlBSet i 16 band
            let ds = ieFindK ies ilen 3
            wlBSet i 24 (if ds <> kptrNull && band = wfBand2 then kRd8 ds 2 else chan)
            wlBSet i 32 rssi
            wlBSet i 48 (kRd16le f 32)
            wlBSet i 64 (kRd16le f 34)
            wlBSet i 72 (wfNowMs ())
            let tim = ieFindK ies ilen 5
            if tim <> kptrNull then wlBSet i 56 (kRd8 tim 3)
            let ss = ieFindK ies ilen ieSsid
            if ss <> kptrNull then
                let n = if kRd8 ss 1 > 32 then 32 else kRd8 ss 1
                wlBSet i 104 n
                kCopy (wlBssSsid i) (kAdd ss 2) n
            let rsn = ieFindK ies ilen 48
            if rsn <> kptrNull then wlParseRsn rsn i
            else
                wlBSet i 40 wfSecOpen
                wlBSet i 144 0
            let x = ieFindK ies ilen 244
            wlBSet i 88 (if x <> kptrNull && kRd8 x 1 >= 1 && (kRd8 x 2 &&& 0x20) <> 0 then 1 else 0)

// ---------------------------------------------------------------- clients
let wlCliMax = 8
let mutable wlCliN = 0
let mutable wlCliTab : KPtr = kptrNull  // per client 16 B: req, resp
let wlCliReq (c: int) : int = int (kRd64 wlCliTab (c * 16))
let wlCliResp (c: int) : int = int (kRd64 wlCliTab (c * 16 + 8))

// broadcast an event to every client
let wlEventAll (code: int) (arg: int) (state: int) =
    let mutable c = 0
    while c < wlCliN do
        let h = wfMsgAlloc wukEvent 0
        if h > 0 then
            let mutable m = kStruct<WuMsg> (wfBodyK h)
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
let mutable wlWantSsid : KPtr = kptrNull // page (int64 lengths): +0 ssidLen, +8 ssid[32], +64 pwLen, +72 pw[64]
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
let mutable wlFrameBuf : KPtr = kptrNull // page to build frames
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

let wlSendScan (bands: int) (ssid: KPtr) (ssidLen: int) =
    let h = wfMsgAlloc wfkScan ssidLen
    if h > 0 then
        let c = wlNextCookie ()
        let mutable m = kStruct<WfScan> (wfBodyK h)
        m.cookie <- c
        m.bands <- bands
        m.ssidLen <- ssidLen
        if ssidLen > 0 then kCopy (wfTailK h) ssid ssidLen
        wlScanReq <- c
        wlCmd h

let wlSendCookie (kind: int) (arg: int) =
    let h = wfMsgAlloc kind 0
    let c = wlNextCookie ()
    if h > 0 then
        let mutable m = kStruct<WfCookie> (wfBodyK h)
        m.cookie <- c
        m.arg <- arg
        wlCmd h
    c

// Management frame: 24-byte header to cur BSS + body (bodyLen bytes at wlFrameBuf + 24)
let wlTxMgmt (fc: int) (bodyLen: int) (protect: int) =
    let len = 24 + bodyLen
    let h = wfMsgAlloc wfkTxMgmt len
    if h > 0 then
        let t = wfTailK h
        let f = wlFrameBuf
        kZero f 24
        kWr8 f 0 fc
        kMacPut f 4 wlCurLo wlCurHi
        kMacPut f 10 (wlDevMacLo wlDev) (wlDevMacHi wlDev)
        kMacPut f 16 wlCurLo wlCurHi
        kCopy t f len
        let mutable m = kStruct<WfTxMgmt> (wfBodyK h)
        m.cookie <- wlNextCookie ()
        m.len <- len
        m.protect <- protect
        wlCmd h

let wlSendAuth (alg: int) (seq: int) (status: int) (extra: KPtr) (extraLen: int) =
    let b = kAdd wlFrameBuf 24
    kWr16le b 0 alg
    kWr16le b 2 seq
    kWr16le b 4 status
    if extraLen > 0 then kCopy (kAdd b 6) extra extraLen
    wlTxMgmt 0xB0 (6 + extraLen) 0

let wlSendDeauth (reason: int) =
    kWr16le wlFrameBuf 24 reason
    wlTxMgmt 0xC0 2 (if wlMfp > 0 && wlState = wlSConnected then 1 else 0)

// IEs common to assoc / reassoc: SSID, rates, (RSNE)
let wlAssocIes (p0: KPtr) =
    let mutable p = 0
    let i = wlCur
    let n = wlB i 104
    kWr8 p0 0 0
    kWr8 p0 1 n
    kCopy (kAdd p0 2) (wlBssSsid i) n
    p <- 2 + n
    let rates = if wlB i 16 = wfBand2 then [| 1; 8; 0x82; 0x84; 0x8b; 0x96; 0x0c; 0x12; 0x18; 0x24 |] else [| 1; 8; 0x8c; 0x12; 0x98; 0x24; 0xb0; 0x48; 0x60; 0x6c |]
    kBytesPut p0 p rates
    p <- p + Array.length rates
    if wlSec <> wfSecOpen then
        // own RSNE: CCMP group + pairwise, the BSS's AKM, MFP capable (required for SAE)
        let akm = wlB i 96
        let rs = [| 48; 20; 1; 0; 0; 0x0F; 0xAC; 4; 1; 0; 0; 0x0F; 0xAC; 4; 1; 0; 0; 0x0F; 0xAC; akm; 0; 0 |]
        kBytesPut p0 p rs
        let caps = if wlMfp = 2 then 0xC0 elif wlMfp = 1 then 0x80 else 0
        kWr8 p0 (p + 20) caps
        p <- p + Array.length rs
    p

let wlSendAssoc () =
    let b = kAdd wlFrameBuf 24
    kWr16le b 0 (wlB wlCur 64 &&& 0x0431 ||| 1)  // ESS + privacy / short preamble / short slot as advertised
    kWr16le b 2 10                               // listen interval
    let n = wlAssocIes (kAdd b 4)
    wlTxMgmt 0x00 (4 + n) 0

// ---------------------------------------------------------------- connect state machine
let wlSetStep (st: int) (ms: int) =
    wlState <- st
    wlStepMs <- wfNowMs () + ms

let wlSsidMatches (i: int) =
    let n = int (kRd64 wlWantSsid 0)
    if wlB i 104 = n && kBytesEq (wlBssSsid i) (kAdd wlWantSsid 8) n = 1 then 1 else 0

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
        let mutable m = kStruct<WfJoin> (wfBodyK h)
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
    wlSendScan 0 (kAdd wlWantSsid 8) (int (kRd64 wlWantSsid 0))

// try to (re)connect: a fresh-enough BSS or scan for one
let wlTryConnect (exLo: int) (exHi: int) =
    let i = wlPick exLo exHi
    if i >= 0 then wlStartJoin i else wlConnectScan ()

// ---------------------------------------------------------------- supplicant glue
// WsStart tail: password | ssid | AP RSNE | own RSNE
let wlSuppStart () =
    let pwLen = int (kRd64 wlWantSsid 64)
    let sl = int (kRd64 wlWantSsid 0)
    let apr = wlB wlCur 144
    let own = kAdd wlFrameBuf 1024
    let ol = wlAssocIes (kAdd wlFrameBuf 512)
    // own RSNE is the last IE wlAssocIes wrote (22 bytes)
    kCopy own (kAdd wlFrameBuf (512 + ol - 22)) 22
    let h = wfMsgAlloc wskStart (pwLen + sl + apr + 22)
    if h > 0 then
        let mutable m = kStruct<WsStart> (wfBodyK h)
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
        let t = wfTailK h
        kCopy t (kAdd wlWantSsid 72) pwLen
        kCopy (kAdd t pwLen) (kAdd wlWantSsid 8) sl
        kCopy (kAdd t (pwLen + sl)) (wlBssRsne wlCur) apr
        kCopy (kAdd t (pwLen + sl + apr)) own 22
        wfSend wfSuppRing h |> ignore

let wlSuppStop () =
    if wlSuppActive = 1 then
        wlSuppActive <- 0
        let h = wfMsgAlloc wskStop 0
        if h > 0 then wfSend wfSuppRing h |> ignore

let wlSuppData (kind: int) (src: KPtr) (len: int) (seq: int) (status: int) =
    let h = wfMsgAlloc kind len
    if h > 0 then
        let mutable m = kStruct<WsData> (wfBodyK h)
        m.dev <- wlDev
        m.len <- len
        m.seq <- seq
        m.status <- status
        kCopy (wfTailK h) src len
        wfSend wfSuppRing h |> ignore

let wlAuthStart () =
    if wlSec = wfSecWpa3 then
        wlSetStep wlSSae 3000
        wlSuppActive <- 1
        wlSuppStart ()
    else
        wlSetStep wlSAuth 500
        wlSendAuth 0 1 0 kptrNull 0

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
                let mutable m = kStruct<WuMsg> (wfBodyK h)
                m.sec <- wlB i 40
                m.ssidLen <- wlB i 104
                m.chan <- wlB i 24
                m.band <- wlB i 16
                m.rssi <- wlB i 32
                m.bssidLo <- wlB i 0
                m.bssidHi <- wlB i 8
                m.arg <- wlB i 80
                m.arg2 <- wlB i 88
                kCopy (wfTailK h) (wlBssSsid i) (wlB i 104)
                wfSend r h |> ignore
            i <- i + 1
        let h = wfMsgAlloc wukScanEnd 0
        if h > 0 then
            let mutable m = kStruct<WuMsg> (wfBodyK h)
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
    let m = kStruct<WfDone> (wfBodyK h)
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

let wlOnAuthFrame (f: KPtr) (len: int) =
    let alg = kRd16le f 24
    let seq = kRd16le f 26
    let st = kRd16le f 28
    if alg = 3 && wlState = wlSSae then wlSuppData wskSaeRx (kAdd f 30) (len - 30) seq st
    elif alg = 0 && wlState = wlSAuth && seq = 2 then
        if st = 0 then
            wlTries <- 0
            wlSetStep wlSAssoc 500
            wlSendAssoc ()
        else wlFailBss ()

let wlOnAssocResp (f: KPtr) (len: int) =
    if wlState = wlSAssoc && len >= 30 then
        let st = kRd16le f 26
        if st = 0 then
            wlAid <- kRd16le f 28 &&& 0x3FFF
            let h = wfMsgAlloc wfkAssoc 0
            if h > 0 then
                let mutable m = kStruct<WfAssoc> (wfBodyK h)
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
    let m = kStruct<WfRxMgmt> (wfBodyK h)
    let f = wfTailK h
    let len = m.len
    let fc = kRd8 f 0
    let fromCur = if kMacLo f 16 = wlCurLo && kMacHi f 16 = wlCurHi && wlState <> wfStIdle then 1 else 0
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
            elif wlState = wlSConnected then wlLost (kRd16le f 24)
            else wlFailBss ()

let wlOnDevEvent (d: int) (h: int) =
    let k = wfKind h
    if d = wlDev then
        if k = wfkDone then wlOnDone h
        elif k = wfkRxMgmt then wlOnRxMgmt h
        elif k = wfkRxEapol then
            let e = kStruct<WfEapol> (wfBodyK h)
            if wlSuppActive = 1 then wlSuppData wskEapolRx (kAdd (wfTailK h) 14) (e.len - 14) 0 0
        elif k = wfkBeaconLoss then
            if wlState = wlSConnected then wlLost 4
        elif k = wfkRfkill then
            let e = kStruct<WfEvent> (wfBodyK h)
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
            let m = kStruct<WsData> (wfBodyK h)
            wlSendAuth 3 m.seq m.status (wfTailK h) m.len
            wlStepMs <- wfNowMs () + 3000
        elif k = wskSaeDone then
            let m = kStruct<WsData> (wfBodyK h)
            if m.status = 0 && wlState = wlSSae then
                wlTries <- 0
                wlSetStep wlSAssoc 500
                wlSendAssoc ()
            else wlFailBss ()
        elif k = wskEapolTx then
            let m = kStruct<WsData> (wfBodyK h)
            let n = 14 + m.len
            let e = wfMsgAlloc wfkTxEapol n
            if e > 0 then
                let t = wfTailK e
                kMacPut t 0 wlCurLo wlCurHi
                kMacPut t 6 (wlDevMacLo wlDev) (wlDevMacHi wlDev)
                kWr16be t 12 0x888E
                kCopy (kAdd t 14) (wfTailK h) m.len
                let mutable x = kStruct<WfEapol> (wfBodyK e)
                x.cookie <- wlNextCookie ()
                x.len <- n
                wlCmd e
        elif k = wskSetKey then
            let m = kStruct<WsKey> (wfBodyK h)
            let e = wfMsgAlloc wfkSetKey m.keyLen
            if e > 0 then
                let mutable x = kStruct<WfSetKey> (wfBodyK e)
                x.cookie <- wlNextCookie ()
                x.cipher <- m.cipher
                x.keyIdx <- m.keyIdx
                x.flags <- m.flags
                x.keyLen <- m.keyLen
                x.rsc <- m.rsc
                kCopy (wfTailK e) (wfTailK h) m.keyLen
                wlCmd e
        elif k = wskDone then
            let m = kStruct<WsData> (wfBodyK h)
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
        let mutable m = kStruct<WuMsg> (wfBodyK h)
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
    let m = kStruct<WuMsg> (wfBodyK h)
    if k = wukStatus then wlStatusReply (wlCliResp c)
    elif wlDevN = 0 then wlEventAll wlEvFailed 9 wfStIdle
    elif k = wukScan then
        wlScanClient <- c
        if wlScanReq = 0 then wlSendScan 0 kptrNull 0
    elif k = wukConnect then
        let sl = if m.ssidLen > 32 then 32 else m.ssidLen
        let pl = if m.pwLen > 63 then 63 else m.pwLen
        kWr64 wlWantSsid 0 (int64 sl)
        kCopy (kAdd wlWantSsid 8) (wfTailK h) sl
        kWr64 wlWantSsid 64 (int64 pl)
        kCopy (kAdd wlWantSsid 72) (kAdd (wfTailK h) sl) pl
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
            wlSendAuth 0 1 0 kptrNull 0
        elif wlState = wlSAssoc then
            wlSetStep wlSAssoc 500
            wlSendAssoc ()

// ---------------------------------------------------------------- proc
let wlOnRegister (h: int) =
    let m = kStruct<WfRegister> (wfBodyK h)
    if wlDevN < wfMaxDev then
        let d = wlDevN
        let a = d * 64
        kWr64 wlDevTab a (int64 m.chip)
        kWr64 wlDevTab (a + 8) (int64 m.caps)
        kWr64 wlDevTab (a + 16) (int64 m.macLo)
        kWr64 wlDevTab (a + 24) (int64 m.macHi)
        kWr64 wlDevTab (a + 32) m.cmdRing
        kWr64 wlDevTab (a + 40) m.evtRing
        kWr64 wlDevTab (a + 48) (int64 m.rfkill)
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
    let m = kStruct<WuOpen> (wfBodyK h)
    if wlCliN < wlCliMax then
        kWr64 wlCliTab (wlCliN * 16) m.reqRing
        kWr64 wlCliTab (wlCliN * 16 + 8) m.respRing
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
    wlDevTab <- pageAllocContiguousK 1
    wlCliTab <- pageAllocContiguousK 1
    wlBss <- pageAllocContiguousK ((wlBssMax * 256 + 4095) / 4096)
    wlWantSsid <- pageAllocContiguousK 1
    wlFrameBuf <- pageAllocContiguousK 1
    kZero wlDevTab 4096
    kZero wlCliTab 4096
    kZero wlWantSsid 4096
    wlTag ()
    putS "up\n"
    let mutable evt = wlBuildEvent ()
    let mutable running = 1
    while running = 1 do
        let r = syncUs evt 50000
        if wlDispatch r = 1 then evt <- wlBuildEvent ()
        wlTick ()

let wlanBoot () =
    spawnWith 0 0 50 (fun () -> wlanMain ()) |> ignore
