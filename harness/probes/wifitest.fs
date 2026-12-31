[<AutoOpen>]
module WifiTest

// ============================================================================
// wifitest: a Wi-Fi API client proc that runs a test script (track WF).
// Script from fw_cfg "opt/fsc/wifitest" (default "scan"), space-separated:
//   scan                     list the BSSs                 [WIFITEST] bss ... / scan N
//   connect:<ssid>[:<pw>]    connect, wait for the result  [WIFITEST] connected / FAIL
//   wait:<event>             connected|roaming|disconnected|rfkill|rfkill-off (60 s)
//   ctl:<cmd>                "[ctl] <cmd>" for the harness ('_' = space)
//   sleep:<ms>  status  disconnect  dhcp  ping:<n>  tcp:<port>  tcp-idle:<port>  tcp-bulk:<port>:<kb>  tcp-up:<port>:<kb>  ps:0|1
// Every step prints one result line; the last line is "[WIFITEST] done ok=N fail=M".
// It talks only to its wired station and network session.
// int32-clean (os/addr.fs): raw memory is KPtr; ring items / buf handles stay int until M6.
// ============================================================================

type WifiTestPorts = {
    Requests: SendEndpoint
    Replies: RecvEndpoint
    Network: NetEndpoint
    Device: int
    Script: string
}

type WifiTestState = {
    Ports: WifiTestPorts
    mutable wtOk: int
    mutable wtFail: int
    mutable wtScript: KPtr
    mutable wtLen: int
    mutable wtLastEv: int
    mutable wtLastArg: int
    mutable NetOpened: bool
    mutable Request: int
    mutable wnSock: int
    mutable wnF: KPtr
    mutable wnNd: int
    mutable wnIp: int
    mutable wnGw: int
}

let private newWifiTestState ports =
    {
      Ports = ports
      wtOk = 0
      wtFail = 0
      wtScript = kptrNull
      wtLen = 0
      wtLastEv = 0
      wtLastArg = 0
      NetOpened = false
      Request = 0
      wnSock = 0
      wnF = kptrNull
      wnNd = -1
      wnIp = 0
      wnGw = 0
    }


let wtTag () = putS "[WIFITEST] "
let wtPass (state0: WifiTestState) (what: string) =
    state0.wtOk <- state0.wtOk + 1
    wtTag ()
    putS what
    nl ()
let wtFailed (state0: WifiTestState) (what: string) =
    state0.wtFail <- state0.wtFail + 1
    wtTag ()
    putS "FAIL "
    putS what
    nl ()

let wtSend (state0: WifiTestState) (kind: int) (tail: KPtr) (tl: int) (fill: KPtr -> unit) =
    let h = wfMsgAlloc kind tl
    if h > 0 then
        fill (wfBody h)
        if tl > 0 then kCopy (wfTailAddr h) tail (tl * 1<bytes>)
        wfSend state0.Ports.Requests h |> ignore

// Events are remembered; callers keep the same deadline across unrelated replies.
let wtRecv (state0: WifiTestState) (deadline: Deadline) =
    let r = syncUntil (endpointRecvEvent state0.Ports.Replies) deadline
    if wfTake state0.Ports.Replies r then
        if wfKind r = wukEvent then
            let m = kStruct<WuMsg> (wfBody r)
            state0.wtLastEv <- m.op
            state0.wtLastArg <- m.arg
        r
    else 0

let wtSecName (s: int) = if s = wfSecOpen then "open" elif s = wfSecWpa2 then "wpa2" elif s = wfSecWpa3 then "wpa3" else "unsupported"

let wtScan (state0: WifiTestState) =
    wtSend state0 wukScan kptrNull 0 (fun _ -> ())
    let t0 = deadlineInMs (int64 30000 * 1L<ms>)
    let mutable n = 0
    let mutable fin = 0
    while fin = 0 && not (deadlinePassed t0) do
        let h = wtRecv state0 t0
        if h <= 0 then fin <- -1
        else
            let k = wfKind h
            let m = kStruct<WuMsg> (wfBody h)
            if k = wukBss then
                n <- n + 1
                wtTag ()
                putS "bss '"
                putBytesStr (wfTailAddr h) m.ssidLen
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
            elif k = wukScanEnd then fin <- if m.status = 0 && m.arg = n then 1 else -1
            bufRelease h
    wtTag ()
    putS "scan "
    putd n
    nl ()
    if fin = 1 && n > 0 then state0.wtOk <- state0.wtOk + 1 else state0.wtFail <- state0.wtFail + 1

let wtEvName (e: int) =
    if e = 1 then "connected" elif e = 2 then "disconnected" elif e = 3 then "roaming" elif e = 4 then "rfkill" else "failed"

// wait for event code ev (with rfkill arg for 4); 1 = seen
let wtWaitEv (state0: WifiTestState) (ev: int) (arg: int) (ms: int) =
    let t0 = deadlineInMs (int64 ms * 1L<ms>)
    let mutable seen = 0
    while seen = 0 && not (deadlinePassed t0) do
        let h = wtRecv state0 t0
        if h <= 0 then seen <- 2
        else
            if wfKind h = wukEvent then
                wtTag ()
                putS "event "
                putS (wtEvName state0.wtLastEv)
                putS " "
                putd state0.wtLastArg
                nl ()
                if state0.wtLastEv = ev && (ev <> 4 || state0.wtLastArg = arg) then seen <- 1
                if ev = 1 && state0.wtLastEv = 5 then seen <- 2
            bufRelease h
    seen

let wtStatus (state0: WifiTestState) =
    wtSend state0 wukStatus kptrNull 0 (fun _ -> ())
    let t0 = deadlineInMs (int64 5000 * 1L<ms>)
    let mutable fin = 0
    while fin = 0 && not (deadlinePassed t0) do
        let h = wtRecv state0 t0
        if h <= 0 then fin <- -1
        else
            if wfKind h = wukStatus then
                let m = kStruct<WuMsg> (wfBody h)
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
    if fin = 1 then state0.wtOk <- state0.wtOk + 1 else wtFailed state0 "status"

// connect:<ssid>[:<pw>] at p (len n)
let wtConnect (state0: WifiTestState) (p: KPtr) (n: int) =
    let mutable sl = 0
    while sl < n && kRd8 p (sl * 1<bytes>) <> 58 do sl <- sl + 1
    let pw = if sl < n then kAdd p ((sl + 1) * 1<bytes>) else kAdd p (n * 1<bytes>)
    let pl = if sl < n then n - sl - 1 else 0
    let buf = kAdd state0.wtScript 2048<bytes>
    kCopy buf p (sl * 1<bytes>)
    kCopy (kAdd buf (sl * 1<bytes>)) pw (pl * 1<bytes>)
    wtSend state0 wukConnect buf (sl + pl) (fun b ->
        let mutable m = kStruct<WuMsg> b
        m.ssidLen <- sl
        m.pwLen <- pl)
    let r = wtWaitEv state0 1 0 60000
    if r = 1 then
        wtTag ()
        putS "connected '"
        putBytesStr p sl
        putS "'\n"
        state0.wtOk <- state0.wtOk + 1
    else wtFailed state0 "connect"

let wtNum (p: KPtr) (n: int) =
    let mutable v = 0
    let mutable i = 0
    while i < n do
        v <- v * 10 + (kRd8 p (i * 1<bytes>) - 48)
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
            if kRd8 p (i * 1<bytes>) <> int (s.[i]) then ok <- 0
            i <- i + 1
        ok

let wtEvCode (p: KPtr) (n: int) =
    if n = 9 && wtIs p n "connected" = 1 then 1
    elif n = 7 && wtIs p n "roaming" = 1 then 3
    elif n = 12 && wtIs p n "disconnected" = 1 then 2
    elif n = 6 && wtIs p n "rfkill" = 1 then 4
    elif n = 10 && wtIs p n "rfkill-off" = 1 then 14
    else 0

let wtCtl (state0: WifiTestState) (p: KPtr) (n: int) =
    putS "[ctl] "
    let mutable i = 0
    while i < n do
        let c = kRd8 p (i * 1<bytes>)
        putc (if c = 95 then 32 else c)
        i <- i + 1
    nl ()
    state0.wtOk <- state0.wtOk + 1


// ---------------------------------------------------------------- netsvc client (DHCP / ping through the one stack)

let wnGet (state0: WifiTestState) (i: int) : int = int (kRd64 state0.wnF ((8 * i) * 1<bytes>))

// wait for a reply with op; 1 = got it (fields in wnF: nd ip port arg arg2 arg3 len status)
let wnWait (state0: WifiTestState) (op: int) (request: int) (ms: int) =
    let t0 = deadlineInMs (int64 ms * 1L<ms>)
    let mutable got = 0
    while got = 0 && not (deadlinePassed t0) do
        let h = syncUntil (netRecvEvent state0.Ports.Network) t0
        if h = ENDPOINT_CLOSED then got <- -1
        elif netTake state0.Ports.Network h = 1 then
            let m = netMsgOf h
            let lease = op <> nmWatch || (int m.sock = state0.Ports.Device && int m.arg2 = ndKindWifi && m.status = 2L)
            if int m.op = op && lease && (request = 0 || int m.req = request) then
                kWr64 state0.wnF 0<bytes> m.sock
                kWr64 state0.wnF 8<bytes> m.nd
                kWr64 state0.wnF 16<bytes> m.ip
                kWr64 state0.wnF 24<bytes> m.port
                kWr64 state0.wnF 32<bytes> m.arg
                kWr64 state0.wnF 40<bytes> m.arg2
                kWr64 state0.wnF 48<bytes> m.arg3
                kWr64 state0.wnF 56<bytes> m.len
                kWr64 state0.wnF 64<bytes> m.status
                got <- 1
            bufRelease h
    got

let wnCall (state0: WifiTestState) (op: int) (nd: int) (ip: int) (arg: int) (port: int) (ms: int) =
    let h = netMsgAlloc op
    if h <= 0 then 0
    else
        state0.Request <- state0.Request + 1
        let mutable m = netMsgOf h
        m.sock <- int64 state0.wnSock
        m.nd <- int64 nd
        m.ip <- int64 ip
        m.arg <- int64 arg
        m.port <- int64 port
        m.req <- int64 state0.Request
        if netSend state0.Ports.Network h = 1 then wnWait state0 op state0.Request ms
        else
            bufRelease h
            0

let wnInit (state0: WifiTestState) =
    if not state0.NetOpened && netOpen state0.Ports.Network = 1 && wnWait state0 nmOpen 0 5000 = 1 then
        state0.wnSock <- wnGet state0 0
        state0.NetOpened <- true
    state0.NetOpened

// The one Wi-Fi adapter granted to this session supplies the DHCP lease.
let wtDhcp (state0: WifiTestState) =
    let mutable fin = 0
    if wnInit state0 then
        let h = netMsgAlloc nmWatch
        if h > 0 then
            if netSend state0.Ports.Network h = 1 then fin <- wnWait state0 nmWatch 0 60000
            else bufRelease h
    if fin = 1 then
        state0.wnNd <- wnGet state0 1
        state0.wnIp <- wnGet state0 2
        state0.wnGw <- wnGet state0 4
        wtTag ()
        putS "dhcp ip "
        netPutIp state0.wnIp
        putS " gw "
        netPutIp state0.wnGw
        putS " nd "
        putd state0.wnNd
        nl ()
        state0.wtOk <- state0.wtOk + 1
    else wtFailed state0 "dhcp"

let wtPing (state0: WifiTestState) (count: int) =
    let ready = wnInit state0 && state0.wnNd >= 0
    let mutable ok = 0
    let mutable i = 0
    while ready && i < count do
        if wnCall state0 nmPing state0.wnNd state0.wnGw i 0 3000 = 1 && wnGet state0 8 = 0 then
            ok <- ok + 1
            wtTag ()
            putS "ping reply seq "
            putd i
            putS " rtt "
            putd (wnGet state0 5)
            putS " us\n"
        i <- i + 1
    wtTag ()
    putS "ping "
    putd ok
    putc 47
    putd count
    nl ()
    if ok = count && count > 0 then state0.wtOk <- state0.wtOk + 1 else wtFailed state0 "ping"

// The host fixture echoes a small request on the real QEMU uplink. Test
// application bytes, not just association or an endpoint OPEN reply.
let private wtTcp (state0: WifiTestState) (port: int) (idle: bool) =
    let ready = wnInit state0 && state0.wnNd >= 0
    let connected = ready && wnCall state0 nmTcpConnect state0.wnNd state0.wnGw 0 port 10000 = 1
    if not connected || wnGet state0 8 <> 0 then
        if connected then
            wtTag ()
            putS "tcp connect status "
            putd (wnGet state0 8)
            nl ()
        wtFailed state0 "tcp connect"
    else
        let conn = wnGet state0 0
        let h = netMsgAlloc nmTcpSend
        let mutable sent = false
        if h > 0 then
            let mutable m = netMsgOf h
            m.sock <- int64 conn
            m.len <- 5L
            let data = netData h
            kWr8 data 0<bytes> (if idle then 68 else 69) // D = delayed, E = immediate
            kWr32 data 1<bytes> 0x46534321
            sent <- netSend state0.Ports.Network h = 1
            if not sent then bufRelease h
        let mutable got = 0
        let mutable valid = sent
        let until = deadlineInMs 10000L<ms>
        let reply = netRecvEvent state0.Ports.Network
        while valid && got < 4 && not (deadlinePassed until) do
            let r = syncUntil reply until
            if netTake state0.Ports.Network r = 1 then
                let m = netMsgOf r
                if int m.sock = conn && int m.op = nmTcpData then
                    let n = int m.len
                    if n <= 0 || n > 4 - got then valid <- false
                    else
                        let data = netData r
                        for i in 0 .. n - 1 do
                            valid <- valid && kRd8 data (i * 1<bytes>) = ((0x46534321 >>> ((got + i) * 8)) &&& 255)
                        got <- got + n
                elif int m.sock = conn && int m.op = nmTcpEof then valid <- false
                bufRelease r
            elif r = ENDPOINT_CLOSED then valid <- false
        let close = netMsgAlloc (if valid && got = 4 then nmTcpClose else nmTcpAbort)
        if close > 0 then
            let mutable m = netMsgOf close
            m.sock <- int64 conn
            if netSend state0.Ports.Network close <> 1 then bufRelease close
        if valid && got = 4 then wtPass state0 "tcp echo" else wtFailed state0 "tcp echo"

// Shared deterministic pattern + overflow-safe Adler-32 helpers for bulk TX/RX.
let private wtPatternByte (i: int) = (i ^^^ (i >>> 8)) &&& 255
let private wtAdlerStep (s1: int) (s2: int) (b: int) =
    let s1' = (s1 + b) % 65521
    let s2' = (s2 + s1') % 65521
    struct (s1', s2')

let private wtParsePortKb (p: KPtr) (n: int) =
    let mutable sep = 0
    while sep < n && kRd8 p (sep * 1<bytes>) <> 58 do sep <- sep + 1
    let port = if sep > 0 then wtNum p sep else 0
    let kb = if sep + 1 < n then wtNum (kAdd p ((sep + 1) * 1<bytes>)) (n - sep - 1) else 0
    struct (port, kb)

// Sustained checksummed TCP bulk download from wifi_peer.py op 'C' (total_bytes <= 100 MiB).
let private wtTcpBulk (state0: WifiTestState) (p: KPtr) (n: int) =
    let struct (port, kb) = wtParsePortKb p n
    let total = kb * 1024
    if port <= 0 || kb <= 0 || kb > 102400 then wtFailed state0 "tcp bulk args"
    else
        let ready = wnInit state0 && state0.wnNd >= 0
        let connected = ready && wnCall state0 nmTcpConnect state0.wnNd state0.wnGw 0 port 10000 = 1
        if not connected || wnGet state0 8 <> 0 then
            if connected then
                wtTag ()
                putS "tcp bulk connect status "
                putd (wnGet state0 8)
                nl ()
            wtFailed state0 "tcp bulk connect"
        else
            let conn = wnGet state0 0
            let h = netMsgAlloc nmTcpSend
            let mutable sent = false
            if h > 0 then
                let mutable m = netMsgOf h
                m.sock <- int64 conn
                m.len <- 5L
                let data = netData h
                kWr8 data 0<bytes> 67 // 'C'
                kWr32 data 1<bytes> total
                sent <- netSend state0.Ports.Network h = 1
                if not sent then bufRelease h
            let mutable got = 0
            let mutable csumGot = 0
            let mutable s1 = 1
            let mutable s2 = 0
            let mutable valid = sent
            let mutable until = deadlineInMs 15000L<ms>
            let reply = netRecvEvent state0.Ports.Network
            while valid && csumGot < 4 && not (deadlinePassed until) do
                let r = syncUntil reply until
                if netTake state0.Ports.Network r = 1 then
                    let m = netMsgOf r
                    if int m.sock = conn && int m.op = nmTcpData then
                        let clen = int m.len
                        if clen <= 0 then valid <- false
                        else
                            until <- deadlineInMs 15000L<ms>
                            let data = netData r
                            let mutable i = 0
                            while valid && i < clen do
                                let b = kRd8 data (i * 1<bytes>)
                                if got < total then
                                    if b <> wtPatternByte got then valid <- false
                                    else
                                        let struct (ns1, ns2) = wtAdlerStep s1 s2 b
                                        s1 <- ns1
                                        s2 <- ns2
                                        got <- got + 1
                                elif csumGot < 4 then
                                    let adler = (s2 <<< 16) ||| s1
                                    let exp = (adler >>> (csumGot * 8)) &&& 255
                                    if b <> exp then valid <- false
                                    csumGot <- csumGot + 1
                                else valid <- false
                                i <- i + 1
                    elif int m.sock = conn && int m.op = nmTcpEof then valid <- false
                    bufRelease r
                elif r = ENDPOINT_CLOSED then valid <- false
            let close = netMsgAlloc (if valid && got = total && csumGot = 4 then nmTcpClose else nmTcpAbort)
            if close > 0 then
                let mutable m = netMsgOf close
                m.sock <- int64 conn
                if netSend state0.Ports.Network close <> 1 then bufRelease close
            if valid && got = total && csumGot = 4 then
                wtTag ()
                putS "tcp bulk ok bytes="
                putd got
                nl ()
                state0.wtOk <- state0.wtOk + 1
            else
                wtTag ()
                putS "tcp bulk got="
                putd got
                putS " csum="
                putd csumGot
                nl ()
                wtFailed state0 "tcp bulk"

// Sustained checksummed TCP bulk upload to wifi_peer.py op 'U' (total_bytes <= 100 MiB).
let private wtTcpUp (state0: WifiTestState) (p: KPtr) (n: int) =
    let struct (port, kb) = wtParsePortKb p n
    let total = kb * 1024
    if port <= 0 || kb <= 0 || kb > 102400 then wtFailed state0 "tcp up args"
    else
        let ready = wnInit state0 && state0.wnNd >= 0
        let connected = ready && wnCall state0 nmTcpConnect state0.wnNd state0.wnGw 0 port 10000 = 1
        if not connected || wnGet state0 8 <> 0 then
            if connected then
                wtTag ()
                putS "tcp up connect status "
                putd (wnGet state0 8)
                nl ()
            wtFailed state0 "tcp up connect"
        else
            let conn = wnGet state0 0
            let mutable sentHdr = false
            let hh = netMsgAlloc nmTcpSend
            if hh > 0 then
                let mutable m = netMsgOf hh
                m.sock <- int64 conn
                m.len <- 5L
                let data = netData hh
                kWr8 data 0<bytes> 85 // 'U'
                kWr32 data 1<bytes> total
                sentHdr <- netSend state0.Ports.Network hh = 1
                if not sentHdr then bufRelease hh
            let mutable sentBytes = 0
            let mutable ackedBytes = 0
            let mutable trailerSent = false
            let mutable s1 = 1
            let mutable s2 = 0
            let mutable repGot = 0
            let mutable repStatus = -1
            let mutable repAdler = 0
            let mutable valid = sentHdr
            let mutable until = deadlineInMs 15000L<ms>
            let reply = netRecvEvent state0.Ports.Network
            let window = 8 * netMaxData
            let writable = Wrap(netRequestWritable state0.Ports.Network, fun room -> if room = ENDPOINT_CLOSED then ENDPOINT_CLOSED else 0)
            while valid && repGot < 8 && not (deadlinePassed until) do
                let mutable sending = true
                let mutable wait = reply
                while valid && sending && sentBytes < total && sentBytes - ackedBytes < window do
                    let clen = min netMaxData (total - sentBytes)
                    let generation = bufGeneration ()
                    let room = netRequestRoom state0.Ports.Network
                    let sh = if room > 0 then netMsgAlloc nmTcpSend else 0
                    if room <= 0 then
                        sending <- false
                        wait <- Choose(reply, writable)
                    elif sh <= 0 then
                        sending <- false
                        wait <- Choose(reply, Wrap(BuffersChanged generation, fun _ -> 0))
                    else
                        let mutable m = netMsgOf sh
                        m.sock <- int64 conn
                        m.len <- int64 clen
                        let data = netData sh
                        let mutable i = 0
                        let mutable cs1 = s1
                        let mutable cs2 = s2
                        while i < clen do
                            let b = wtPatternByte (sentBytes + i)
                            kWr8 data (i * 1<bytes>) b
                            let struct (ns1, ns2) = wtAdlerStep cs1 cs2 b
                            cs1 <- ns1
                            cs2 <- ns2
                            i <- i + 1
                        if netSend state0.Ports.Network sh = 1 then
                            s1 <- cs1
                            s2 <- cs2
                            sentBytes <- sentBytes + clen
                            until <- deadlineInMs 15000L<ms>
                        else
                            bufRelease sh
                            valid <- false
                if valid && not trailerSent && sentBytes = total && sentBytes + 4 - ackedBytes <= window then
                    let generation = bufGeneration ()
                    let room = netRequestRoom state0.Ports.Network
                    let th = if room > 0 then netMsgAlloc nmTcpSend else 0
                    if room <= 0 then wait <- Choose(reply, writable)
                    elif th <= 0 then wait <- Choose(reply, Wrap(BuffersChanged generation, fun _ -> 0))
                    else
                        let adler = (s2 <<< 16) ||| s1
                        let mutable m = netMsgOf th
                        m.sock <- int64 conn
                        m.len <- 4L
                        kWr32 (netData th) 0<bytes> adler
                        if netSend state0.Ports.Network th = 1 then
                            trailerSent <- true
                            until <- deadlineInMs 15000L<ms>
                        else
                            bufRelease th
                            valid <- false
                let r = if valid then syncUntil wait until else ENDPOINT_CLOSED
                if netTake state0.Ports.Network r = 1 then
                    let m = netMsgOf r
                    if int m.sock = conn then
                        let op = int m.op
                        if op = nmTcpSent then
                            ackedBytes <- ackedBytes + int m.len
                            until <- deadlineInMs 15000L<ms>
                        elif op = nmTcpData then
                            let clen = int m.len
                            if clen <= 0 || repGot + clen > 8 then valid <- false
                            else
                                until <- deadlineInMs 15000L<ms>
                                let data = netData r
                                for i in 0 .. clen - 1 do
                                    let b = kRd8 data (i * 1<bytes>)
                                    let pos = repGot + i
                                    if pos < 4 then
                                        let v = if pos = 0 then 0 else repStatus
                                        repStatus <- v ||| (b <<< (pos * 8))
                                    else
                                        repAdler <- repAdler ||| (b <<< ((pos - 4) * 8))
                                repGot <- repGot + clen
                        elif op = nmTcpEof then valid <- false
                    bufRelease r
                elif r = ENDPOINT_CLOSED then valid <- false
            let expectedAdler = (s2 <<< 16) ||| s1
            let ok = valid && trailerSent && sentBytes = total && repGot = 8 && repStatus = 0 && repAdler = expectedAdler
            let close = netMsgAlloc (if ok then nmTcpClose else nmTcpAbort)
            if close > 0 then
                let mutable m = netMsgOf close
                m.sock <- int64 conn
                if netSend state0.Ports.Network close <> 1 then bufRelease close
            if ok then
                wtTag ()
                putS "tcp up ok bytes="
                putd sentBytes
                nl ()
                state0.wtOk <- state0.wtOk + 1
            else
                wtTag ()
                putS "tcp up sent="
                putd sentBytes
                putS " acked="
                putd ackedBytes
                putS " rep="
                putd repGot
                putS " st="
                putd repStatus
                nl ()
                wtFailed state0 "tcp up"

let wtStep (state0: WifiTestState) (p: KPtr) (n: int) =
    wtTag ()
    putS "step "
    let connect = wtIs p n "connect:" = 1
    if connect then putS "connect" else putBytesStr p n
    nl ()
    if wtIs p n "scan" = 1 then wtScan state0
    elif connect then wtConnect state0 (kAdd p 8<bytes>) (n - 8)
    elif wtIs p n "wait:" = 1 then
        let c = wtEvCode (kAdd p 5<bytes>) (n - 5)
        let ev = if c = 14 then 4 else c
        let arg = if c = 14 then 0 else 1
        if c = 0 then wtFailed state0 "bad wait"
        elif wtWaitEv state0 ev arg 60000 = 1 then wtPass state0 "wait ok"
        else wtFailed state0 "wait"
    elif wtIs p n "ctl:" = 1 then wtCtl state0 (kAdd p 4<bytes>) (n - 4)
    elif wtIs p n "sleep:" = 1 then
        wfSleepMs (wtNum (kAdd p 6<bytes>) (n - 6))
        state0.wtOk <- state0.wtOk + 1
    elif wtIs p n "status" = 1 then wtStatus state0
    elif wtIs p n "disconnect" = 1 then
        wtSend state0 wukDisconnect kptrNull 0 (fun _ -> ())
        if wtWaitEv state0 2 0 10000 = 1 then wtPass state0 "disconnected" else wtFailed state0 "disconnect"
    elif wtIs p n "dhcp" = 1 then wtDhcp state0
    elif wtIs p n "ping:" = 1 then wtPing state0 (wtNum (kAdd p 5<bytes>) (n - 5))
    elif wtIs p n "tcp:" = 1 then wtTcp state0 (wtNum (kAdd p 4<bytes>) (n - 4)) false
    elif wtIs p n "tcp-idle:" = 1 then wtTcp state0 (wtNum (kAdd p 9<bytes>) (n - 9)) true
    elif wtIs p n "tcp-bulk:" = 1 then wtTcpBulk state0 (kAdd p 9<bytes>) (n - 9)
    elif wtIs p n "tcp-up:" = 1 then wtTcpUp state0 (kAdd p 7<bytes>) (n - 7)
    elif wtIs p n "ps:" = 1 then
        let v = wtNum (kAdd p 3<bytes>) (n - 3)
        wtSend state0 wukPs kptrNull 0 (fun b ->
            let mutable m = kStruct<WuMsg> b
            m.arg <- v)
        let deadline = deadlineInMs 5000L<ms>
        let mutable result = -1
        while result = -1 && not (deadlinePassed deadline) do
            let h = wtRecv state0 deadline
            if h <= 0 then result <- 110
            else
                if wfKind h = wukPs then
                    let m = kStruct<WuMsg> (wfBody h)
                    if m.arg = v then result <- m.status
                bufRelease h
        if result = 0 then wtPass state0 (if v = 1 then "ps on" else "ps off")
        else
            wtTag ()
            putS "ps status "
            putd result
            nl ()
            wtFailed state0 "ps"
    else wtFailed state0 "unknown step"

let wtRun (state0: WifiTestState) =
    // wait for a Wi-Fi device to register with wlan (firmware load can take a while)
    let t0 = deadlineInMs (int64 90000 * 1L<ms>)
    let mutable devs = 0
    let mutable waiting = true
    wtSend state0 wukWatch kptrNull 0 (fun b ->
        let mutable m = kStruct<WuMsg> b
        m.requestId <- 1)
    while waiting && devs = 0 && not (deadlinePassed t0) do
        let r = wtRecv state0 t0
        if r <= 0 then waiting <- false
        else
            if wfKind r = wukStatus then
                let m = kStruct<WuMsg> (wfBody r)
                devs <- m.arg2
            bufRelease r
    wtSend state0 wukWatch kptrNull 0 (fun _ -> ())
    wtTag ()
    putS "devices "
    putd devs
    nl ()
    let mutable i = 0
    while i < state0.wtLen do
        let mutable j = i
        while j < state0.wtLen && kRd8 state0.wtScript (j * 1<bytes>) <> 32 do j <- j + 1
        if j > i then wtStep state0 (kAdd state0.wtScript (i * 1<bytes>)) (j - i)
        i <- j + 1
    wtTag ()
    putS "done ok="
    putd state0.wtOk
    putS " fail="
    putd state0.wtFail
    nl ()

let wifiTestMain (ports: WifiTestPorts) =
    bufCapStrict ()
    let state0 = newWifiTestState ports
    state0.wtScript <- pageAllocK ()
    state0.wnF <- pageAllocK ()
    if not (kIsNull state0.wtScript || kIsNull state0.wnF) then
        state0.wtLen <- int (strCopyBytes ports.Script state0.wtScript 2000<bytes>)
        if state0.wtLen > 0 then wtRun state0
    if not (kIsNull state0.wtScript) then
        kZero state0.wtScript 4096<bytes>
        pageFreeK state0.wtScript
    if not (kIsNull state0.wnF) then pageFreeK state0.wnF

let private wifiScript (name: string) =
    let key = fwcfgFind name
    if key = 0 then ""
    else
        let p = pageAllocK ()
        if kIsNull p then ""
        else
            fwcfgSel key
            let mutable len = 0
            let mutable c = fwcfgByte ()
            while len < 2000 && c <> 0 do
                kWr8 p (len * 1<bytes>) c
                len <- len + 1
                c <- fwcfgByte ()
            let script = strFromBytes p (len * 1<bytes>)
            kZero p 4096<bytes>
            pageFreeK p
            script

let private wifiStart (name: string) (radio: WfRadioResource) (nd: NdPort) (fw: FwPort) route
                      (test: NetEndpoint option) (script: string) (mgr: NetEndpoint option)
                      ([<HeapEntry>] driver: WfDriverPorts -> unit) =
    let wantCtl = test.IsSome || mgr.IsSome
    let struct (cc, ct, cr) = endpointCreate 64
    let struct (ec, et, er) = endpointCreate 256
    let struct (sc, st, sr) = endpointCreate 64
    let struct (pc, pt, pr) = endpointCreate 64
    let struct (qc, qt, qr) = if wantCtl then endpointCreate 16 else struct (0L<endpointctl>, 0L<sendendpoint>, 0L<recvendpoint>)
    let struct (ac, at, ar) = if wantCtl then endpointCreate 64 else struct (0L<endpointctl>, 0L<sendendpoint>, 0L<recvendpoint>)
    let close () =
        fwClosePort fw
        acpiCloseClient route
        ndClosePort nd
        match test with Some app -> netCloseEndpoint app | None -> ()
        match mgr with Some app -> netCloseEndpoint app | None -> ()
        endpointRevoke cc |> ignore
        endpointRevoke ec |> ignore
        endpointRevoke sc |> ignore
        endpointRevoke pc |> ignore
        if int64 qc <> 0L then endpointRevoke qc |> ignore
        if int64 ac <> 0L then endpointRevoke ac |> ignore
    if int64 cc = 0L || int64 ec = 0L || int64 sc = 0L || int64 pc = 0L ||
       (wantCtl && (int64 qc = 0L || int64 ac = 0L)) then close ()
    else
        let hs = heapSize 1048576L<bytes>
        let wpa = spawnWithEndpointWiring "wpa" 0 hs 0L<bytes> (fun child ->
            let rx = endpointMoveRecv sr child false
            let tx = endpointMoveSend pt child false
            if int64 rx = 0L || int64 tx = 0L then None else Some (rx, tx)) wpaMain
        let wlan =
            if int64 wpa = 0L then 0L<procidentity>
            else
                spawnWithEndpointWiring "wlan" 0 hs 0L<bytes> (fun child ->
                    let dtx = endpointMoveSend ct child false
                    let drx = endpointMoveRecv er child false
                    let stx = endpointMoveSend st child false
                    let srx = endpointMoveRecv pr child false
                    let trx = if wantCtl then endpointMoveRecv qr child false else 0L<recvendpoint>
                    let ttx = if wantCtl then endpointMoveSend at child false else 0L<sendendpoint>
                    if int64 dtx = 0L || int64 drx = 0L || int64 stx = 0L || int64 srx = 0L ||
                       (wantCtl && (int64 trx = 0L || int64 ttx = 0L)) then None
                    else Some { Commands = dtx; Events = drx; Supplicant = stx; SupplicantEvents = srx; Requests = trx; Replies = ttx }) wlanMain
        let hw =
            if int64 wlan = 0L then 0L<procidentity>
            else
                spawnWithEndpointWiring name 0 hs 0L<bytes> (fun child ->
                    let rx = endpointMoveRecv cr child false
                    let tx = endpointMoveSend et child false
                    let network = ndMovePort nd child false
                    let firmware = fwMovePort fw child false
                    match firmware, acpiBindClient route child with
                    | Some f, Some routing when int64 rx <> 0L && int64 tx <> 0L && ndPortValid network ->
                        Some { Radio = radio; Routing = routing; Commands = rx; Events = tx; Firmware = f; Network = network }
                    | _ -> None) driver
        if int64 hw = 0L then close ()
        else
            match test, mgr with
            | Some app, _ ->
                let tester = spawnWithEndpointWiring "wifitest" 0 hs 0L<bytes> (fun child ->
                    let tx = endpointMoveSend qt child false
                    let rx = endpointMoveRecv ar child false
                    let net = netMoveEndpoint app child false
                    if int64 tx = 0L || int64 rx = 0L || not (netEndpointValid net) then None
                    else Some { Requests = tx; Replies = rx; Network = net; Device = radio.Bdf; Script = script }) wifiTestMain
                if int64 tester = 0L then
                    netCloseEndpoint app
                    endpointRevoke qc |> ignore
                    endpointRevoke ac |> ignore
            | None, Some app ->
                if int64 (WifiMgr.start { Requests = qt; Replies = ar; Network = app; Device = radio.Bdf }) = 0L then
                    netCloseEndpoint app
                    endpointRevoke qc |> ignore
                    endpointRevoke ac |> ignore
            | None, None -> ()

// Board composition: bind the specifically granted Intel, MT7922, RTL8822BE, and BCM43602 resources.
// A test is an ordinary control peer of exactly one station, not a global admin.
let wifiBoot (iwlNet: NdPort) (mtNet: NdPort) (rtwNet: NdPort) (brcmNet: NdPort) (app: NetEndpoint)
             (iwlFw: FwPort) (mtFw: FwPort) (rtwFw: FwPort) (brcmFw: FwPort) iwlRoute mtRoute rtwRoute brcmRoute =
    let iwl = pciFindIds [| 0x27238086; 0x27258086; 0x51F08086; 0x7AF08086; 0x51F18086; 0x7A708086; 0x54F08086; 0x7F708086
                            0x095A8086; 0x24F38086; 0x24F48086; 0x24FD8086 |] 0
    let mt = pciFindId 0x14C3 0x0616 0
    let rtw = pciFindIds [| 0xB82210EC |] 0
    let brcm = pciFindIds [| 0x43BA14E4; 0x43BB14E4; 0x43BC14E4 |] 0
    let iwlScript = wifiScript "opt/fsc/wifitest/iwl"
    let mtScript = wifiScript "opt/fsc/wifitest/mt7922"
    let rtwScript = wifiScript "opt/fsc/wifitest/rtw88"
    let brcmScript = wifiScript "opt/fsc/wifitest/brcmfmac"
    let startIwl = iwl >= 0 && ndPortValid iwlNet
    let startMt = mt >= 0 && ndPortValid mtNet
    let startRtw = rtw >= 0 && ndPortValid rtwNet
    let startBrcm = brcm >= 0 && ndPortValid brcmNet
    let onlyIwl = startIwl && iwlScript <> "" && mtScript = "" && rtwScript = "" && brcmScript = "" && netEndpointValid app
    let onlyMt = startMt && mtScript <> "" && iwlScript = "" && rtwScript = "" && brcmScript = "" && netEndpointValid app
    let onlyRtw = startRtw && rtwScript <> "" && iwlScript = "" && mtScript = "" && brcmScript = "" && netEndpointValid app
    let onlyBrcm = startBrcm && brcmScript <> "" && iwlScript = "" && mtScript = "" && rtwScript = "" && netEndpointValid app
    let anyOnly = onlyIwl || onlyMt || onlyRtw || onlyBrcm
    let useMgrIwl = not anyOnly && startIwl && netEndpointValid app
    let useMgrMt = not anyOnly && not useMgrIwl && startMt && netEndpointValid app
    let useMgrRtw = not anyOnly && not useMgrIwl && not useMgrMt && startRtw && netEndpointValid app
    let useMgrBrcm = not anyOnly && not useMgrIwl && not useMgrMt && not useMgrRtw && startBrcm && netEndpointValid app
    if startIwl then
        wifiStart "iwl" (wifiResource iwl) iwlNet iwlFw iwlRoute
            (if onlyIwl then Some app else None) iwlScript
            (if useMgrIwl then Some app else None) iwlMain
    else
        fwClosePort iwlFw
        ndClosePort iwlNet; acpiCloseClient iwlRoute
    if startMt then
        wifiStart "mt7922" (wifiResource mt) mtNet mtFw mtRoute
            (if onlyMt then Some app else None) mtScript
            (if useMgrMt then Some app else None) mtMain
    else
        fwClosePort mtFw
        ndClosePort mtNet; acpiCloseClient mtRoute
    if startRtw then
        wifiStart "rtw88" (wifiResourceBar rtw 2) rtwNet rtwFw rtwRoute
            (if onlyRtw then Some app else None) rtwScript
            (if useMgrRtw then Some app else None) rtw88Main
    else
        fwClosePort rtwFw
        ndClosePort rtwNet; acpiCloseClient rtwRoute
    if startBrcm then
        wifiStart "brcmfmac" (wifiResource brcm) brcmNet brcmFw brcmRoute
            (if onlyBrcm then Some app else None) brcmScript
            (if useMgrBrcm then Some app else None) brcmfmacMain
    else
        fwClosePort brcmFw
        ndClosePort brcmNet; acpiCloseClient brcmRoute
    if not (anyOnly || useMgrIwl || useMgrMt || useMgrRtw || useMgrBrcm) then
        if netEndpointValid app then WifiMgr.startNetOnly app |> ignore
        else netCloseEndpoint app
