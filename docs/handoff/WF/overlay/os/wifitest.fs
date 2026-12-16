[<AutoOpen>]
module WifiTest

// ============================================================================
// wifitest: a Wi-Fi API client proc that runs a test script (track WF).
// Script from fw_cfg "opt/fsc/wifitest" (default "scan"), space-separated:
//   scan                     list the BSSs                 [WIFITEST] bss ... / scan N
//   connect:<ssid>[:<pw>]    connect, wait for the result  [WIFITEST] connected / FAIL
//   wait:<event>             connected|roaming|disconnected|rfkill|rfkill-off (60 s)
//   ctl:<cmd>                "[ctl] <cmd>" for the harness ('_' = space)
//   sleep:<ms>  status  disconnect  ps:<0|1>  dhcp  ping:<n>  (dhcp/ping: netsvc)
// Every step prints one result line; the last line is "[WIFITEST] done ok=N fail=M".
// It talks to wlan only through its own request / response rings.
// int32-clean (os/addr.fs): raw memory is KPtr; ring items / buf handles stay int until M6.
// ============================================================================

let mutable wtReq = 0
let mutable wtResp = 0
let mutable wtOk = 0
let mutable wtFail = 0
let mutable wtScript : KPtr = kptrNull  // page: script bytes, +2048 scratch
let mutable wtLen = 0
let mutable wtLastEv = 0
let mutable wtLastArg = 0

let wtTag () = putS "[WIFITEST] "
let wtPass (what: string) =
    wtOk <- wtOk + 1
    wtTag ()
    putS what
    nl ()
let wtFailed (what: string) =
    wtFail <- wtFail + 1
    wtTag ()
    putS "FAIL "
    putS what
    nl ()

let wtSend (kind: int) (tail: KPtr) (tl: int) (fill: KPtr -> unit) =
    let h = wfMsgAlloc kind tl
    if h > 0 then
        fill (wfBodyK h)
        if tl > 0 then kCopy (wfTailK h) tail tl
        wfSend wtReq h |> ignore

// Next response within ms; 0 = timeout.  Events are remembered.
let wtRecv (ms: int) =
    let r = syncUs (Recv wtResp) (ms * 1000)
    if r > 0 then
        if wfKind r = wukEvent then
            let m = kStruct<WuMsg> (wfBodyK r)
            wtLastEv <- m.op
            wtLastArg <- m.arg
        r
    else 0

let wtSecName (s: int) = if s = wfSecOpen then "open" elif s = wfSecWpa2 then "wpa2" else "wpa3"

let wtScan () =
    wtSend wukScan kptrNull 0 (fun _ -> ())
    let t0 = wfNowMs ()
    let mutable n = 0
    let mutable fin = 0
    while fin = 0 && wfNowMs () - t0 < 30000 do
        let h = wtRecv 1000
        if h > 0 then
            let k = wfKind h
            let m = kStruct<WuMsg> (wfBodyK h)
            if k = wukBss then
                n <- n + 1
                wtTag ()
                putS "bss '"
                kPutBytesStr (wfTailK h) m.ssidLen
                putS "' "
                putMac m.bssidLo m.bssidHi
                putS " band "
                putd m.band
                putS " ch "
                putd m.chan
                putS " rssi "
                putd (wfSx32 m.rssi)
                putS " sec "
                putS (wtSecName m.sec)
                putS " mfp "
                putd m.arg
                putS " h2e "
                putd m.arg2
                nl ()
            elif k = wukScanEnd then fin <- 1
            bufRelease h
    wtTag ()
    putS "scan "
    putd n
    nl ()
    if fin = 1 && n > 0 then wtOk <- wtOk + 1 else wtFail <- wtFail + 1

let wtEvName (e: int) =
    if e = 1 then "connected" elif e = 2 then "disconnected" elif e = 3 then "roaming" elif e = 4 then "rfkill" else "failed"

// wait for event code ev (with rfkill arg for 4); 1 = seen
let wtWaitEv (ev: int) (arg: int) (ms: int) =
    let t0 = wfNowMs ()
    let mutable seen = 0
    while seen = 0 && wfNowMs () - t0 < ms do
        let h = wtRecv 500
        if h > 0 then
            if wfKind h = wukEvent then
                wtTag ()
                putS "event "
                putS (wtEvName wtLastEv)
                putS " "
                putd wtLastArg
                nl ()
                if wtLastEv = ev && (ev <> 4 || wtLastArg = arg) then seen <- 1
                if ev = 1 && wtLastEv = 5 then seen <- 2
            bufRelease h
    seen

let wtStatus () =
    wtSend wukStatus kptrNull 0 (fun _ -> ())
    let t0 = wfNowMs ()
    let mutable fin = 0
    while fin = 0 && wfNowMs () - t0 < 5000 do
        let h = wtRecv 500
        if h > 0 then
            if wfKind h = wukStatus then
                let m = kStruct<WuMsg> (wfBodyK h)
                wtTag ()
                putS "status state "
                putd m.state
                putS " bssid "
                putMac m.bssidLo m.bssidHi
                putS " ch "
                putd m.chan
                putS " rssi "
                putd (wfSx32 m.rssi)
                putS " sec "
                putS (wtSecName m.sec)
                putS " roams "
                putd m.arg
                nl ()
                fin <- 1
            bufRelease h
    if fin = 1 then wtOk <- wtOk + 1 else wtFailed "status"

// connect:<ssid>[:<pw>] at p (len n)
let wtConnect (p: KPtr) (n: int) =
    let mutable sl = 0
    while sl < n && kRd8 p sl <> 58 do sl <- sl + 1
    let pw = if sl < n then kAdd p (sl + 1) else kAdd p n
    let pl = if sl < n then n - sl - 1 else 0
    let buf = kAdd wtScript 2048
    kCopy buf p sl
    kCopy (kAdd buf sl) pw pl
    wtSend wukConnect buf (sl + pl) (fun b ->
        let mutable m = kStruct<WuMsg> b
        m.ssidLen <- sl
        m.pwLen <- pl)
    let r = wtWaitEv 1 0 60000
    if r = 1 then
        wtTag ()
        putS "connected '"
        kPutBytesStr p sl
        putS "'\n"
        wtOk <- wtOk + 1
    else wtFailed "connect"

let wtEvCode (p: KPtr) (n: int) =
    if n = 9 && kRd8 p 0 = 99 then 1                  // connected
    elif n = 7 && kRd8 p 0 = 114 then 3               // roaming
    elif n = 12 then 2                                // disconnected
    elif n = 6 then 4                                 // rfkill
    elif n = 10 then 14                               // rfkill-off
    else 0

let wtNum (p: KPtr) (n: int) =
    let mutable v = 0
    let mutable i = 0
    while i < n do
        v <- v * 10 + (kRd8 p i - 48)
        i <- i + 1
    v

let wtIs (p: KPtr) (n: int) (s: string) =
    // compare a token prefix with s (ASCII)
    let sl = s.Length
    if n < sl then 0
    else
        let mutable ok = 1
        let mutable i = 0
        while i < sl && ok = 1 do
            if kRd8 p i <> int (s.[i]) then ok <- 0
            i <- i + 1
        ok

let wtCtl (p: KPtr) (n: int) =
    putS "[ctl] "
    let mutable i = 0
    while i < n do
        let c = kRd8 p i
        putc (if c = 95 then 32 else c)
        i <- i + 1
    nl ()
    wtOk <- wtOk + 1


// ---------------------------------------------------------------- netsvc client (DHCP / ping through the one stack)
let mutable wnReq = 0
let mutable wnResp = 0
let mutable wnSock = 0
let mutable wnF : KPtr = kptrNull       // page: reply fields of the last call (int64 each)
let mutable wnNd = -1
let mutable wnIp = 0
let mutable wnGw = 0

let wnGet (i: int) : int = int (kRd64 wnF (8 * i))

// wait for a reply with op; 1 = got it (fields in wnF: nd ip port arg arg2 arg3 len status)
let wnWait (op: int) (ms: int) =
    let t0 = wfNowMs ()
    let mutable got = 0
    while got = 0 && wfNowMs () - t0 < ms do
        let h = syncUs (Recv wnResp) 50000
        if h > 0 then
            let m = netMsgOf h
            if int m.op = op then
                kWr64 wnF 0 m.sock
                kWr64 wnF 8 m.nd
                kWr64 wnF 16 m.ip
                kWr64 wnF 24 m.port
                kWr64 wnF 32 m.arg
                kWr64 wnF 40 m.arg2
                kWr64 wnF 48 m.arg3
                kWr64 wnF 56 m.len
                kWr64 wnF 64 m.status
                got <- 1
            bufRelease h
    got

let wnCall (op: int) (nd: int) (ip: int) (arg: int) (ms: int) =
    let h = netMsgAlloc op
    if h <= 0 then 0
    else
        let mutable m = netMsgOf h
        m.sock <- int64 wnSock
        m.nd <- int64 nd
        m.ip <- int64 ip
        m.arg <- int64 arg
        if ringTryWriteWake wnReq h = 1 then wnWait op ms
        else
            bufRelease h
            0

let wnInit () =
    if wnReq = 0 then
        wnF <- pageAllocContiguousK 1
        wnReq <- ringCreate 16
        wnResp <- ringCreate 64
        if netOpen wnReq wnResp = 1 && wnWait nmOpen 5000 = 1 then wnSock <- wnGet 0

// the Wi-Fi netdev (kind 5): DHCP-configured within 60 s
let wtDhcp () =
    wnInit ()
    let t0 = wfNowMs ()
    let mutable fin = 0
    while fin = 0 && wfNowMs () - t0 < 60000 do
        let mutable nd = 0
        let mutable n = 8
        while nd < n && fin = 0 do
            if wnCall nmStatus nd 0 0 1000 = 1 then
                n <- wnGet 7
                if wnGet 5 = 5 && wnGet 8 = 2 then
                    wnNd <- nd
                    wnIp <- wnGet 2
                    wnGw <- wnGet 4
                    fin <- 1
            nd <- nd + 1
        if fin = 0 then wfSleepMs 500
    if fin = 1 then
        wtTag ()
        putS "dhcp ip "
        netPutIp wnIp
        putS " gw "
        netPutIp wnGw
        putS " nd "
        putd wnNd
        nl ()
        wtOk <- wtOk + 1
    else wtFailed "dhcp"

let wtPing (count: int) =
    wnInit ()
    let mutable ok = 0
    let mutable i = 0
    while i < count do
        if wnCall nmPing 0 wnGw i 3000 = 1 && wnGet 8 = 0 then
            ok <- ok + 1
            wtTag ()
            putS "ping reply seq "
            putd i
            putS " rtt "
            putd (wnGet 5)
            putS " us\n"
        i <- i + 1
    wtTag ()
    putS "ping "
    putd ok
    putc 47
    putd count
    nl ()
    if ok > 0 then wtOk <- wtOk + 1 else wtFailed "ping"

let wtStep (p: KPtr) (n: int) =
    wtTag ()
    putS "step "
    kPutBytesStr p n
    nl ()
    if wtIs p n "scan" = 1 then wtScan ()
    elif wtIs p n "connect:" = 1 then wtConnect (kAdd p 8) (n - 8)
    elif wtIs p n "wait:" = 1 then
        let c = wtEvCode (kAdd p 5) (n - 5)
        let ev = if c = 14 then 4 else c
        let arg = if c = 14 then 0 else 1
        if c = 0 then wtFailed "bad wait"
        elif wtWaitEv ev arg 60000 = 1 then wtPass "wait ok"
        else wtFailed "wait"
    elif wtIs p n "ctl:" = 1 then wtCtl (kAdd p 4) (n - 4)
    elif wtIs p n "sleep:" = 1 then
        wfSleepMs (wtNum (kAdd p 6) (n - 6))
        wtOk <- wtOk + 1
    elif wtIs p n "status" = 1 then wtStatus ()
    elif wtIs p n "disconnect" = 1 then
        wtSend wukDisconnect kptrNull 0 (fun _ -> ())
        if wtWaitEv 2 0 10000 = 1 then wtPass "disconnected" else wtFailed "disconnect"
    elif wtIs p n "dhcp" = 1 then wtDhcp ()
    elif wtIs p n "ping:" = 1 then wtPing (wtNum (kAdd p 5) (n - 5))
    elif wtIs p n "ps:" = 1 then
        let v = wtNum (kAdd p 3) (n - 3)
        wtSend wukPs kptrNull 0 (fun b ->
            let mutable m = kStruct<WuMsg> b
            m.arg <- v)
        wtOk <- wtOk + 1
    else wtFailed "unknown step"

let wtRun () =
    wtReq <- ringCreate 16
    wtResp <- ringCreate 256
    let h = wfMsgAlloc wukOpen 0
    if h > 0 then
        let mutable m = kStruct<WuOpen> (wfBodyK h)
        m.reqRing <- int64 wtReq
        m.respRing <- int64 wtResp
        wfSend wfAppRing h |> ignore
    // wait for a Wi-Fi device to register with wlan (firmware load can take a while)
    let t0 = wfNowMs ()
    let mutable devs = 0
    while devs = 0 && wfNowMs () - t0 < 90000 do
        wtSend wukStatus kptrNull 0 (fun _ -> ())
        let r = wtRecv 1000
        if r > 0 then
            if wfKind r = wukStatus then
                let m = kStruct<WuMsg> (wfBodyK r)
                devs <- m.arg2
            bufRelease r
        if devs = 0 then wfSleepMs 1000
    wtTag ()
    putS "devices "
    putd devs
    nl ()
    let mutable i = 0
    while i < wtLen do
        let mutable j = i
        while j < wtLen && kRd8 wtScript j <> 32 do j <- j + 1
        if j > i then wtStep (kAdd wtScript i) (j - i)
        i <- j + 1
    wtTag ()
    putS "done ok="
    putd wtOk
    putS " fail="
    putd wtFail
    nl ()

let wifiTestMain () =
    wtScript <- pageAllocContiguousK 1
    kZero wtScript 4096
    wtLen <- wfCfgStrK "opt/fsc/wifitest" wtScript 2000
    if wtLen > 0 then wtRun ()

let wifiTestBoot () =
    spawnWith 0 0 50 (fun () -> wifiTestMain ()) |> ignore

// Kernel hook: class rings, then the procs (layer, chip drivers, test client)
let wifiBoot () =
    wifiInit ()
    wpaBoot ()
    wlanBoot ()
    iwlBoot ()
    mt7922Boot ()
    wifiTestBoot ()
