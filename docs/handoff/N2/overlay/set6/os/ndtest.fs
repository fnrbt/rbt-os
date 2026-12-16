[<AutoOpen>]
module NdTest

// ============================================================================
// netdev test client (track N2): an APP of the network stack proc
// (netsvc.fs), talking to it only through its own request/response rings.
// Per NIC the stack brought up: link -> DHCP lease -> gateway ARP -> 4 pings
// -> TCP bulk to the host peer (fakenic/harness/bulk_peer.py, port from
// fw_cfg opt/fsc/nd_port[_<kind>]): 16-hex-digit length + deterministic
// bytes out, the same bytes XOR 0x5A back, every byte checked; optional soak
// (opt/fsc/nd_soak seconds); driver stats; then a route check across devices.
// Prints "[ND<n>:<kind>] ..." lines (the multi hooks grep them).
// ============================================================================

let mutable ntReq = 0
let mutable ntResp = 0
let mutable ntSess = -1
let mutable ntNd = 0
let mutable ntKind = 0
let mutable ntDevices = 0

let ndKindName (k: int) =
    if k = ndKindVirtio then putS "virtio"
    elif k = ndKindIgc then putS "igc"
    elif k = ndKindRtl8125 then putS "rtl8125"
    elif k = ndKindVmNet then putS "vmnet"
    elif k = ndKindWifi then putS "wifi"
    else putS "nic"

let ntTag () =
    putS "[ND"
    putd ntNd
    putc 58
    ndKindName ntKind
    putS "] "

let ntMs (ms: int) = netMs ms
let ntUs (t0: int) = if tscPerUs > 0 then (cpuRdtsc () - t0) / tscPerUs else 0

// ---------------------------------------------------------------- replies
// Last reply per kind (STATUS/STATS/PING/ROUTE/ARP): fields copied here
let ntGot : int[] = Array.zeroCreate 16          // generation per op
let ntF : int[] = Array.zeroCreate (16 * 10)      // op*10 + field (9 = request id)
let mutable ntReqId = 0
// TCP (one connection at a time)
let mutable ntSock = -1
let mutable ntTcpState = 0        // 0 none, 1 connecting, 2 open, 3 peer EOF, 4 closed, 9 failed
let mutable ntAcked = 0
let mutable ntRcvd = 0
let mutable ntRcvErr = 0
let mutable ntRexmit = 0
let mutable ntOoo = 0
let mutable ntCloseStatus = 0
let mutable ntDataT0 = 0           // tsc when the data phase started
let mutable ntTxDoneT = 0          // tsc when all our data was acked / all echo received
let mutable ntRxDoneT = 0
let mutable ntBulk = 256 * 1024
let mutable ntStreamLen = 16 + ntBulk

let ntDataByte (i: int) = (((i * 0x7E3779B1) >>> 16) ^^^ (i >>> 8)) &&& 0xFF
let ntHexDigit (v: int) = if v < 10 then 48 + v else 87 + v
let ntStreamByte (k: int) =
    if k < 16 then ntHexDigit ((ntBulk >>> ((15 - k) * 4)) &&& 0xF)
    else ntDataByte (k - 16)

let ntOnData (h: int) =
    let n = int (netMsgOf h).len
    let d = netData h
    let mutable i = 0
    while i < n do
        if ptrRead8 (d + i) <> (ntDataByte (ntRcvd + i) ^^^ 0x5A) then ntRcvErr <- ntRcvErr + 1
        i <- i + 1
    ntRcvd <- ntRcvd + n

let ntOnTcpMsg (op: int) (h: int) =
    let m = netMsgOf h
    if op = nmTcpConnect then
        if m.status = 0L then
            ntSock <- int m.sock
            ntTcpState <- 2
        else ntTcpState <- 9
    if op = nmTcpSent then ntAcked <- ntAcked + int m.len
    if op = nmTcpData then ntOnData h
    if op = nmTcpEof then ntTcpState <- 3
    if op = nmTcpClosed then
        ntCloseStatus <- int m.status
        ntRexmit <- int m.arg
        ntOoo <- int m.arg2
        ntTcpState <- (if m.status = 0L then 4 else 9)

let ntOnMsg (h: int) =
    if h > 0 then
        let op = netMsgOp h
        if op >= nmTcpConnect && op <= nmTcpClosed && op <> nmTcpSend then ntOnTcpMsg op h
        elif op >= 0 && op < 16 then
            let m = netMsgOf h
            let b = op * 10
            ntF.[b] <- int m.sock
            ntF.[b + 1] <- int m.nd
            ntF.[b + 2] <- int m.ip
            ntF.[b + 3] <- int m.port
            ntF.[b + 4] <- int m.arg
            ntF.[b + 5] <- int m.arg2
            ntF.[b + 6] <- int m.arg3
            ntF.[b + 7] <- int m.len
            ntF.[b + 8] <- int m.status
            ntF.[b + 9] <- int m.req
            ntGot.[op] <- ntGot.[op] + 1
        bufRelease h

// Wait up to ms for replies (handles everything that arrives)
let ntPump (ms: int) =
    let r = sync (Recv ntResp) (ntMs ms)
    if r > 0 then ntOnMsg r
    let mutable more = 1
    while more = 1 do
        let h = ringTryRead ntResp
        if h > 0 then ntOnMsg h else more <- 0

let ntRunFor (ms: int) =
    let deadline = cpuRdtsc () + ntMs ms
    while cpuRdtsc () < deadline do
        ntPump 5

// Post a request (op nd ip port arg).  1 = posted.
let ntPost (op: int) (nd: int) (ip: int) (port: int) (arg: int) =
    let h = netMsgAlloc op
    if h <= 0 then 0
    else
        let mutable m = netMsgOf h
        m.sock <- int64 ntSock
        m.nd <- int64 nd
        m.ip <- int64 ip
        m.port <- int64 port
        m.arg <- int64 arg
        ntReqId <- ntReqId + 1
        m.req <- int64 ntReqId
        if ringTryWriteWake ntReq h = 1 then 1
        else
            bufRelease h
            0

// Request and wait for its reply (ms).  1 = reply in ntF.[op*10 ..]
let ntCall (op: int) (nd: int) (ip: int) (port: int) (arg: int) (ms: int) =
    let g = ntGot.[op]
    if ntPost op nd ip port arg = 0 then 0
    else
        let deadline = cpuRdtsc () + ntMs ms
        while ntGot.[op] = g && cpuRdtsc () < deadline do
            ntPump 10
        if ntGot.[op] <> g then 1 else 0

let ntField (op: int) (i: int) = ntF.[op * 10 + i]

// ---------------------------------------------------------------- steps
let mutable ntIp = 0
let mutable ntGw = 0

let ntStatus (nd: int) =
    if ntCall nmStatus nd 0 0 0 500 = 1 then
        // a late reply to an earlier, timed-out request may land first on a
        // slow run: wait for the reply to THIS request (its id)
        let id = ntReqId
        let deadline = cpuRdtsc () + ntMs 500
        while ntField nmStatus 9 <> id && cpuRdtsc () < deadline do
            ntPump 10
        if ntField nmStatus 9 = id then
            ntDevices <- ntField nmStatus 7
            1
        else 0
    else 0

let ntLinkMbps () = ntField nmStatus 6

let ntWaitLink () =
    let mutable i = 0
    let mutable mbps = 0
    while mbps = 0 && i < 100 do
        if ntStatus ntNd = 1 then mbps <- ntLinkMbps ()
        if mbps = 0 then ntRunFor 100
        i <- i + 1
    mbps

let ntDhcp () =
    ntTag (); putS "dhcp discover\n"
    let mutable i = 0
    let mutable how = 0
    while how <> 2 && i < 150 do
        if ntStatus ntNd = 1 then how <- ntField nmStatus 8
        if how <> 2 then ntRunFor 100
        i <- i + 1
    if how = 2 then
        ntIp <- ntField nmStatus 2
        ntGw <- ntField nmStatus 4
        ntTag (); putS "dhcp lease "
        netPutIp ntIp
        putS " router "
        netPutIp ntGw
        nl ()
        1
    else
        ntTag (); putS "FAIL dhcp: no lease\n"
        0

let ntResolveGw () =
    let mutable tries = 0
    let mutable ok = 0
    while ok = 0 && tries < 20 do
        if ntCall nmArp ntNd ntGw 0 0 500 = 1 && ntField nmArp 8 = 0 then ok <- 1
        else ntRunFor 100
        tries <- tries + 1
    if ok = 1 then
        let hi = ntField nmArp 4
        let lo = ntField nmArp 5
        ntTag (); putS "arp gateway "
        putx8 ((hi >>> 8) &&& 0xFF); putc 58
        putx8 (hi &&& 0xFF); putc 58
        putx8 ((lo >>> 24) &&& 0xFF); putc 58
        putx8 ((lo >>> 16) &&& 0xFF); putc 58
        putx8 ((lo >>> 8) &&& 0xFF); putc 58
        putx8 (lo &&& 0xFF)
        nl ()
    ok

let ntPingTest () =
    let mutable sent = 0
    let mutable replies = 0
    while sent < 4 do
        if ntCall nmPing 0 ntGw 0 sent 1500 = 1 && ntField nmPing 8 = 0 then
            replies <- replies + 1
            ntTag (); putS "ping "
            netPutIp ntGw
            putS " seq="
            putd sent
            putS " ok us="
            putd (ntField nmPing 5)
            nl ()
        sent <- sent + 1
    ntTag (); putS "ping summary "
    putd replies
    putS "/4\n"
    replies

// Decimal number from a fw_cfg file (0 = absent)
let ntReadCfgNum (name: string) =
    let key = fwcfgFind name
    if key = 0 then 0
    else
        fwcfgSel key
        let mutable p = 0
        let mutable i = 0
        let mutable go = 1
        while go = 1 && i < 9 do
            let c = fwcfgByte ()
            if c >= 48 && c <= 57 then p <- p * 10 + (c - 48) else go <- 0
            i <- i + 1
        p

let ntReadPort () =
    let mutable p = 0
    if ntKind = ndKindRtl8125 then p <- ntReadCfgNum "opt/fsc/nd_port_rtl8125"
    if ntKind = ndKindIgc then p <- ntReadCfgNum "opt/fsc/nd_port_igc"
    if ntKind = ndKindVirtio then p <- ntReadCfgNum "opt/fsc/nd_port_virtio"
    if p = 0 then p <- ntReadCfgNum "opt/fsc/nd_port"
    p

// One TCP_SEND of the stream bytes [off, off+n)
let ntSendChunk (off: int) (n: int) =
    let h = netMsgAlloc nmTcpSend
    if h <= 0 then 0
    else
        let mutable m = netMsgOf h
        m.sock <- int64 ntSock
        m.len <- int64 n
        let d = netData h
        let mutable i = 0
        while i < n do
            ptrWrite8 (d + i) (ntStreamByte (off + i))
            i <- i + 1
        if ringTryWriteWake ntReq h = 1 then 1
        else
            bufRelease h
            0

let ntTcpReset (bulk: int) =
    ntBulk <- bulk
    ntStreamLen <- 16 + bulk
    ntSock <- -1
    ntTcpState <- 0
    ntAcked <- 0
    ntRcvd <- 0
    ntRcvErr <- 0
    ntRexmit <- 0
    ntOoo <- 0

let ntTcpTest () =
    let port = ntReadPort ()
    if port = 0 then
        ntTag (); putS "tcp skipped: no opt/fsc/nd_port\n"
        1
    else
    ntTag (); putS "tcp connect "
    netPutIp ntGw
    putc 58
    putd port
    nl ()
    let t0 = cpuRdtsc ()
    ntTcpState <- 1
    ntSock <- -1
    ntPost nmTcpConnect 0 ntGw port 0 |> ignore
    let cdl = cpuRdtsc () + ntMs 6000
    while ntTcpState = 1 && cpuRdtsc () < cdl do
        ntPump 20
    if ntTcpState <> 2 then
        ntTag (); putS "FAIL tcp: no SYN-ACK\n"
        0
    else
    // stream out with at most 48 segments in flight; echo checked as it comes
    let mutable sent = 0
    ntDataT0 <- cpuRdtsc ()
    ntTxDoneT <- 0
    ntRxDoneT <- 0
    let limitTsc = cpuRdtsc () + ntMs 60000
    while (ntAcked < ntStreamLen || ntRcvd < ntBulk) && (ntTcpState = 2 || ntTcpState = 3) && cpuRdtsc () < limitTsc do
        let mutable go = 1
        while go = 1 && sent < ntStreamLen && sent - ntAcked < 48 * tcMss do
            let n0 = ntStreamLen - sent
            let n = if n0 > tcMss then tcMss else n0
            if ntSendChunk sent n = 1 then sent <- sent + n else go <- 0
        ntPump 10
        if ntTxDoneT = 0 && ntAcked >= ntStreamLen then ntTxDoneT <- cpuRdtsc ()
        if ntRxDoneT = 0 && ntRcvd >= ntBulk then ntRxDoneT <- cpuRdtsc ()
    // close: the stack sends our FIN once everything is acked, waits for the peer's
    ntPost nmTcpClose 0 0 0 0 |> ignore
    let edl = cpuRdtsc () + ntMs 7000
    while ntTcpState <> 4 && ntTcpState <> 9 && cpuRdtsc () < edl do
        ntPump 20
    let us = ntUs t0
    ntTag (); putS "tcp bulk sent="
    let data = ntAcked - 16
    putd (if data > ntBulk then ntBulk else (if data < 0 then 0 else data))
    putS " recv="
    putd ntRcvd
    putS " errors="
    putd ntRcvErr
    putS " retrans="
    putd ntRexmit
    putS " ooo="
    putd ntOoo
    putS " us="
    putd us
    nl ()
    if ntAcked >= ntStreamLen && ntRcvd = ntBulk && ntRcvErr = 0 && ntTcpState = 4 then 1 else 0

// Soak (fw_cfg opt/fsc/nd_soak = seconds): back-to-back 1 MiB connections
let mutable ntSoakConns = 0
let mutable ntSoakFails = 0
let mutable ntSoakBytes = 0

let ntSoakOne () =
    let mutable w = 0
    while ntWaitLink () = 0 && w < 3 do
        w <- w + 1
    ntTcpReset (1024 * 1024)
    let r = ntTcpTest ()
    ntSoakConns <- ntSoakConns + 1
    if r = 1 then ntSoakBytes <- ntSoakBytes + ntBulk
    else
        ntSoakFails <- ntSoakFails + 1
        if ntSock >= 0 && ntTcpState <> 4 && ntTcpState <> 9 then
            ntPost nmTcpAbort 0 0 0 0 |> ignore
            ntRunFor 50

let ntSoak (secs: int) =
    ntTag (); putS "soak start secs="
    putd secs
    nl ()
    let t0 = cpuRdtsc ()
    let endTsc = t0 + ntMs (secs * 1000)
    while cpuRdtsc () < endTsc && ntSoakFails < 3 do
        ntSoakOne ()
    let el = if tscPerUs > 0 then (cpuRdtsc () - t0) / (tscPerUs * 1000000) else 0
    let flaps = if ntCall nmStats ntNd 0 0 0 500 = 1 then ntField nmStats 7 else 0
    ntTag (); putS "soak done secs="
    putd el
    putS " conns="
    putd ntSoakConns
    putS " fails="
    putd ntSoakFails
    putS " bytes="
    putd ntSoakBytes
    putS " linkdowns="
    putd flaps
    nl ()
    if ntSoakFails = 0 && ntSoakConns > 0 then 1 else 0

// Driver stats; returns the lost-interrupt count
let ntStats () =
    if ntCall nmStats ntNd 0 0 0 1000 = 0 then
        ntTag (); putS "warn: no stats reply\n"
        0
    else
        ntTag ()
        putS "driver rx="
        putd (ntField nmStats 2)
        putS " tx="
        putd (ntField nmStats 3)
        putS " rxdrop="
        putd (ntField nmStats 4)
        putS " irqs="
        putd (ntField nmStats 5)
        putS " lost="
        putd (ntField nmStats 6)
        nl ()
        ntTag ()
        putS "stats link_flaps="
        putd (ntField nmStats 7)
        putS " nd_txdrop="
        putd (ntField nmStats 8)
        nl ()
        ntField nmStats 6

// ---------------------------------------------------------------- offload perf
// fw_cfg opt/fsc/nd_perf_kb = KiB each way: one bulk with every offload off,
// one with all the device's offloads on; per-direction Mbps, then the offload
// counters proving the hardware path ran (TSO segments, RX csum verified).
let ntMbps (bytes: int) (t1: int) =
    if t1 = 0 || tscPerUs <= 0 then 0
    else
        let us = (t1 - ntDataT0) / tscPerUs
        if us <= 0 then 0 else (bytes * 8) / us

let ntPerfOne (on: int) (kb: int) =
    let ok0 = ntCall nmFeatures ntNd 0 0 (if on = 1 then 0xFFFFFF else 0) 1000
    let fe = ntField nmFeatures 6
    ntTcpReset (kb * 1024)
    let r = ntTcpTest ()
    ntTag ()
    putS "perf offload="
    if on = 1 then putS "on" else putS "off"
    putS " features="
    putx fe
    putS " tx_mbps="
    putd (ntMbps (ntBulk + 16) ntTxDoneT)
    putS " rx_mbps="
    putd (ntMbps ntBulk ntRxDoneT)
    putS " ok="
    putd (r &&& ok0)
    nl ()
    r &&& ok0

let ntPerf (kb: int) =
    let a = ntPerfOne 0 kb
    let b = ntPerfOne 1 kb
    let q = ntCall nmFeatures ntNd 0 0 -1 1000
    ntTag ()
    putS "offload stats tso_segs="
    putd (ntField nmFeatures 4)
    putS " rx_csum_ok="
    putd (ntField nmFeatures 5)
    putS " rx_hashed="
    putd (ntField nmFeatures 2)
    putS " stack_tso_frames="
    putd (ntField nmFeatures 3)
    putS " stack_sw_rx_csum="
    putd (ntField nmFeatures 7)
    nl ()
    a &&& b &&& q

let ntTestNic () =
    let mutable ok = 1
    ntTag ()
    putS "test start kind="
    putd ntKind
    nl ()
    let mbps = ntWaitLink ()
    if mbps = 0 then
        ntTag ()
        putS "FAIL no link\n"
        ok <- 0
    else
        ntTag ()
        putS "link up mbps="
        putd mbps
        nl ()
    if ok = 1 then ok <- ntDhcp ()
    if ok = 1 && ntResolveGw () = 0 then
        ntTag ()
        putS "FAIL arp: gateway did not answer\n"
        ok <- 0
    if ok = 1 && ntPingTest () < 3 then ok <- 0
    if ok = 1 then
        ntTcpReset (256 * 1024)
        ok <- ntTcpTest ()
    let perfKb = ntReadCfgNum "opt/fsc/nd_perf_kb"
    if ok = 1 && perfKb > 0 then ok <- ntPerf perfKb
    let soak = ntReadCfgNum "opt/fsc/nd_soak"
    if ok = 1 && soak > 0 then ok <- ntSoak soak
    let lost = ntStats ()
    // a lost interrupt is a driver/device bug even if the watchdog recovered
    if lost > 0 then
        ntTag ()
        putS "FAIL lost interrupts="
        putd lost
        nl ()
        ok <- 0
    ntTag ()
    if ok = 1 then putS "TEST PASS\n" else putS "TEST FAIL\n"
    ok

// A VMM's vmnet link: the stack configures it statically; report the address
let ntVmLink () =
    let mutable i = 0
    while ntField nmStatus 8 = 0 && i < 20 do
        ntRunFor 50
        ntStatus ntNd |> ignore
        i <- i + 1
    ntTag ()
    putS "vm link: static "
    netPutIp (ntField nmStatus 2)
    putS "/24\n"
    1

let ntTestDev (nd: int) =
    ntNd <- nd
    if ntStatus nd = 0 then 0
    elif ntField nmStatus 8 < 0 then
        putS "[ND"
        putd nd
        putS "] removed\n"
        1
    else
        ntKind <- ntField nmStatus 5
        if ntKind = ndKindVmNet then ntVmLink () else ntTestNic ()

// Routing across devices: each configured device's own subnet routes to it
let ntRouteOne (nd: int) =
    if ntStatus nd = 1 && ntField nmStatus 8 > 0 then
        let ip = ntField nmStatus 2
        if ntCall nmRoute 0 (ip ||| 1) 0 0 500 = 1 && ntField nmRoute 1 = nd then 1 else 0
    else 1

let ntRouteCheck () =
    let mutable ok = 1
    let mutable nd = 0
    while nd < ntDevices do
        if ntRouteOne nd = 0 then ok <- 0
        nd <- nd + 1
    putS "[ND] route check devices="
    putd ntDevices
    if ok = 1 then putS " ok\n" else putS " FAIL\n"
    ok

// Devices register asynchronously: wait until at least one has, and no new
// one arrived for a second (at most 10 s).
let ntAwaitDevices () =
    let mutable quiet = 0
    let mutable waited = 0
    let mutable last = 0
    while waited < 100 && (ntDevices = 0 || quiet < 10) do
        ntRunFor 100
        ntStatus 0 |> ignore
        if ntDevices <> last then
            last <- ntDevices
            quiet <- 0
        else quiet <- quiet + 1
        waited <- waited + 1
    ntDevices

// ---------------------------------------------------------------- unregister
// fw_cfg opt/fsc/nd_unreg_test=1: a dummy vmnet driver proc registers, links
// up, unregisters (waits for the stack's ack, frees its rings), registers
// again.  The client checks the stack reused the slot and the subnet.
// The dummy reports its phase to the client on a ring (word = phase | ack << 8):
// 1 registered, 2 unregistered (+ ack), 3 re-registered.
let mutable ntDumAck = 0            // client side
let mutable ntDumPhase = 0
let mutable ntDumRing = 0

let ntDumDrain (tx: int) (ms: int) =
    let deadline = cpuRdtsc () + netMs ms
    while cpuRdtsc () < deadline do
        let t = sync (Recv tx) (netMs 50)
        if t > 0 then bufRelease t

// Wait for the client's go token (up to 60 s); a return other than the token
// or NOT_READY is printed.
let ntDumWaitGo (goRing: int) =
    let deadline = cpuRdtsc () + netMs 60000
    let mutable got = 0
    while got = 0 && cpuRdtsc () < deadline do
        let r = sync (Recv goRing) (netMs 1000)
        if r > 0 then got <- 1
        elif r <> NOT_READY then
            putS "[ND] dummy: sync returned "
            putd r
            nl ()
    got

let ntDummyDrv (rep: int) (goRing: int) =
    let tx = ringCreate 16
    let rx = ringCreate 16
    let ctl = ringCreate 16
    let evt = ringCreate 16
    ndDrvRegister ndKindVmNet 0 1500 0 0x0AFE5452 0x0201 tx rx ctl evt |> ignore
    ndDrvLink evt 1 10000 |> ignore
    ringTryWriteWake rep 1 |> ignore
    // unregister only once the client has seen the slot (a slow, loaded run
    // may take longer than any fixed drain time to find it)
    ntDumWaitGo goRing |> ignore
    ntDumDrain tx 500
    ndDrvUnregister evt |> ignore
    let ack = ndDrvAwaitUnregAck ctl tx 3000
    if ack = 1 then ndDrvFreeRings tx rx ctl evt
    ringTryWriteWake rep (2 ||| (ack <<< 8)) |> ignore
    // its rings are freed: wait (on the client's ring, not tx) until the
    // client has seen the slot gone; on >1 CPU re-registering at once would
    // refill the slot before the client looks
    ntDumWaitGo goRing |> ignore
    let tx2 = ringCreate 16
    let rx2 = ringCreate 16
    let ctl2 = ringCreate 16
    let evt2 = ringCreate 16
    ndDrvRegister ndKindVmNet 0 1500 0 0x0BFE5452 0x0201 tx2 rx2 ctl2 evt2 |> ignore
    ndDrvLink evt2 1 10000 |> ignore
    ringTryWriteWake rep 3 |> ignore
    let mutable go = 1
    while go = 1 do
        ntDumDrain tx2 1000

// Find a live vmnet slot: with address ip, or (ip = 0) a new one at
// nd >= ntVmFrom (an existing vmnet link, e.g. a VM's, is not ours).  -1 = none
let mutable ntVmFrom = 0
let ntFindVm (ip: int) =
    let mutable r = -1
    let mutable nd = 0
    while nd < ntDevices do
        if ntStatus nd = 1 && ntField nmStatus 8 > 0 && ntField nmStatus 5 = ndKindVmNet then
            if (ip = 0 && nd >= ntVmFrom) || (ip <> 0 && ntField nmStatus 2 = ip) then r <- nd
        nd <- nd + 1
    r

let ntWaitVm (ip: int) (ms: int) =
    let mutable r = -1
    let mutable w = 0
    while r < 0 && w < ms / 100 do
        ntRunFor 100
        ntStatus 0 |> ignore
        r <- ntFindVm ip
        w <- w + 1
    r

let ntDumPoll () =
    let mutable more = 1
    while more = 1 do
        let w = ringTryRead ntDumRing
        if w > 0 then
            ntDumPhase <- w &&& 0xFF
            if ntDumPhase = 2 then ntDumAck <- w >>> 8
        else more <- 0

let ntUnregTest () =
    let before = ntDevices
    ntVmFrom <- before
    ntDumRing <- ringCreate 16
    let rep = ntDumRing
    let goRing = ringCreate 16
    spawn (fun () -> ntDummyDrv rep goRing) |> ignore
    let nd1 = ntWaitVm 0 30000
    let ip1 = if nd1 >= 0 then ntField nmStatus 2 else 0
    ringTryWriteWake goRing 1 |> ignore
    let mutable w = 0
    while ntDumPhase < 2 && w < 100 do
        ntRunFor 100
        ntDumPoll ()
        w <- w + 1
    let gone = if nd1 >= 0 && ntStatus nd1 = 1 && ntField nmStatus 8 < 0 then 1 else 0
    ringTryWriteWake goRing 1 |> ignore
    let mutable w2 = 0
    while ntDumPhase < 3 && w2 < 50 do
        ntRunFor 100
        ntDumPoll ()
        w2 <- w2 + 1
    let nd2 = if ip1 <> 0 then ntWaitVm ip1 5000 else -1
    ntStatus 0 |> ignore
    putS "[ND] unregister test nd="
    putd nd1
    putS " ip="
    netPutIp ip1
    putS " ack="
    putd ntDumAck
    putS " gone="
    putd gone
    putS " again nd="
    putd nd2
    putS " devices="
    putd before
    putc 62
    putd ntDevices
    let ok = if nd1 >= 0 && ntDumAck = 1 && gone = 1 && nd2 = nd1 && ntDevices = before + 1 then 1 else 0
    if ok = 1 then putS " ok\n" else putS " FAIL\n"
    ok

let ndTestRun () =
    let mutable pass = 0
    let mutable nd = 0
    let n = ntDevices
    while nd < n do
        pass <- pass + ntTestDev nd
        nd <- nd + 1
    let r0 = ntRouteCheck ()
    let r = if r0 = 1 && ntReadCfgNum "opt/fsc/nd_unreg_test" = 1 then ntUnregTest () else r0
    putS "[ND] summary devices="
    putd n
    putS " pass="
    putd pass
    nl ()
    if pass = n && n > 0 && r = 1 then putS "[ND] ALL PASS\n" else putS "[ND] FAIL\n"

let ndTestProc () =
    ntReq <- ringCreate 64
    ntResp <- ringCreate 256
    if netOpen ntReq ntResp = 0 then putS "[ND] FAIL: stack session\n"
    else
        let mutable w = 0
        while ntGot.[nmOpen] = 0 && w < 200 do
            ntPump 10
            w <- w + 1
        if ntGot.[nmOpen] = 0 then putS "[ND] FAIL: stack session\n"
        else
            ntSess <- ntField nmOpen 0
            ntAwaitDevices () |> ignore
            if ntDevices = 0 then putS "[ND] no network devices registered: idle\n"
            else ndTestRun ()

// kernel.fs hook (after netBoot and every NIC driver's boot hook)
let ndTestBoot () =
    let p = spawn (fun () -> ndTestProc ())
    putS "[ND] test client pid="
    putd p
    nl ()
