[<AutoOpen>]
module NdTest

// ============================================================================
// netdev test client (track N2): an APP of the network stack proc
// (netsvc.fs), talking to it only through its own request/response rings.
// Per NIC the stack brought up: link -> DHCP lease -> gateway ARP -> 4 pings
// -> TCP bulk to the host peer (models/nic/harness/bulk_peer.py, port from
// fw_cfg opt/fsc/nd_port[_<kind>]): 16-hex-digit length + deterministic
// bytes out, the same bytes XOR 0x5A back, every byte checked; optional soak
// (opt/fsc/nd_soak seconds); driver stats; then a route check across devices.
// Prints "[ND<n>:<kind>] ..." lines (the multi hooks grep them).
// ============================================================================

[<PerProc>]
let mutable private ntApp = Unchecked.defaultof<NetEndpoint>
[<PerProc>]
let mutable ntNd = 0
[<PerProc>]
let mutable ntKind = 0
[<PerProc>]
let mutable ntDevices = 0

let ndKindName (k: int) =
    if k = ndKindVirtio then putS "virtio"
    elif k = ndKindIgc then putS "igc"
    elif k = ndKindE1000 then putS "e1000"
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

let ntDeadline (ms: int) = deadlineInMs (int64 ms * 1L<ms>)

// ---------------------------------------------------------------- replies
// Last reply per kind: fields copied here
[<PerProc>]
let ntGot : int[] = Array.zeroCreate (nmFeatures + 1)
[<PerProc>]
let ntF : int[] = Array.zeroCreate ((nmFeatures + 1) * 10) // op*10 + field (9 = request id)
[<PerProc>]
let mutable ntReqId = 0
[<PerProc>]
let mutable ntPingIp = 0
[<PerProc>]
let mutable ntPingSeq = -1
// TCP (one connection at a time)
[<PerProc>]
let mutable ntSock = -1
[<PerProc>]
let mutable ntTcpState = 0        // 0 none, 1 connecting, 2 open, 3 peer EOF, 4 closed, 9 failed
[<PerProc>]
let mutable ntAcked = 0
[<PerProc>]
let mutable ntRcvd = 0
[<PerProc>]
let mutable ntRcvErr = 0
[<PerProc>]
let mutable ntRexmit = 0
[<PerProc>]
let mutable ntOoo = 0
[<PerProc>]
let mutable ntCloseStatus = 0
[<PerProc>]
let mutable ntDataAt = 0L<us>
[<PerProc>]
let mutable ntTxUs = 0L<us>
[<PerProc>]
let mutable ntRxUs = 0L<us>
[<PerProc>]
let mutable ntBulk = 256 * 1024
[<PerProc>]
let mutable ntStreamLen = 16 + ntBulk

let ntDataByte (i: int) = (((i * 0x7E3779B1) >>> 16) ^^^ (i >>> 8)) &&& 0xFF
let ntHexDigit (v: int) = if v < 10 then 48 + v else 87 + v
let ntStreamByte (k: int) =
    if k < 8 then 48
    elif k < 16 then ntHexDigit ((ntBulk >>> ((15 - k) * 4)) &&& 0xF)
    else ntDataByte (k - 16)

let ntOnData (h: int) =
    let n = int (netMsgOf h).len
    let d = netData h
    let mutable i = 0
    while i < n do
        if kRd8 d (i * 1<bytes>) <> (ntDataByte (ntRcvd + i) ^^^ 0x5A) then ntRcvErr <- ntRcvErr + 1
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

[<PerProc>]
let mutable private ntChange = 0
[<PerProc>]
let mutable private ntLive = true

let ntOnMsg (h: int) =
    if h > 0 then
        let op = netMsgOp h
        if op >= nmTcpConnect && op <= nmTcpClosed && op <> nmTcpSend then ntOnTcpMsg op h
        elif op = nmWatch then
            let m = netMsgOf h
            ntDevices <- int m.len
            ntChange <- ntChange + 1
        elif op >= 0 && op <= nmFeatures then
            let m = netMsgOf h
            // Probe traffic is asynchronous; its late replies must not
            // satisfy one of the post-recovery pings.
            if op <> nmPing || (int m.ip = ntPingIp && int m.arg = ntPingSeq) then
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

// Bound each drain and keep the original operation's absolute deadline.
let ntPump deadline =
    let r = syncUntil (netRecvEvent ntApp) deadline
    if r = ENDPOINT_CLOSED then ntLive <- false
    if netTake ntApp r = 1 then ntOnMsg r
    let mutable more = 63
    while more > 0 do
        more <- more - 1
        let h = netTryRecv ntApp
        if h > 0 then ntOnMsg h else more <- 0

let ntRunFor (ms: int) =
    let deadline = ntDeadline ms
    while ntLive && not (deadlinePassed deadline) do
        ntPump deadline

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
        if netSend ntApp h = 1 then 1
        else
            bufRelease h
            0

// Request and wait for its reply (ms).  1 = reply in ntF.[op*10 ..]
let ntCall (op: int) (nd: int) (ip: int) (port: int) (arg: int) (ms: int) =
    let g = ntGot.[op]
    if ntPost op nd ip port arg = 0 then 0
    else
        let deadline = ntDeadline ms
        if op = nmStats || op = nmFeatures then
            let id = ntReqId
            while ntF.[op * 10 + 9] <> id && ntLive && not (deadlinePassed deadline) do
                ntPump deadline
            if ntF.[op * 10 + 9] = id then 1 else 0
        else
            while ntGot.[op] = g && ntLive && not (deadlinePassed deadline) do
                ntPump deadline
            if ntGot.[op] <> g then 1 else 0

let ntField (op: int) (i: int) = ntF.[op * 10 + i]

// ---------------------------------------------------------------- steps
[<PerProc>]
let mutable ntIp = 0
[<PerProc>]
let mutable ntGw = 0

let ntStatusUntil (nd: int) (deadline: Deadline) =
    if ntPost nmStatus nd 0 0 0 = 0 then 0
    else
        let id = ntReqId
        // A late reply to an earlier call cannot satisfy this request.
        while ntField nmStatus 9 <> id && ntLive && not (deadlinePassed deadline) do
            ntPump deadline
        if ntField nmStatus 9 = id then
            ntDevices <- ntField nmStatus 7
            1
        else 0

let ntStatus (nd: int) = ntStatusUntil nd (deadlineInMs 500L<ms>)

let ntLinkMbps () = ntField nmStatus 6

let private ntWaitStatus deadline condition =
    let mutable done_ = false
    while ntLive && not done_ && not (deadlinePassed deadline) do
        let before = ntChange
        done_ <- ntStatusUntil ntNd deadline = 1 && condition ()
        while ntLive && not done_ && before = ntChange && not (deadlinePassed deadline) do ntPump deadline
    done_

let ntWaitLink () =
    if ntWaitStatus (ntDeadline 60000) (fun () -> ntLinkMbps () > 0) then ntLinkMbps () else 0

let ntDhcp () =
    ntTag (); putS "dhcp discover\n"
    if ntWaitStatus (ntDeadline 15000) (fun () -> ntField nmStatus 8 = 2) then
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
    ntPingIp <- ntGw
    while sent < 4 do
        ntPingSeq <- sent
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
    ntPingSeq <- -1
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
    if ntKind = ndKindE1000 then p <- ntReadCfgNum "opt/fsc/nd_port_e1000"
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
            kWr8 d (i * 1<bytes>) (ntStreamByte (off + i))
            i <- i + 1
        if netSend ntApp h = 1 then 1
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
    ntTxUs <- 0L<us>
    ntRxUs <- 0L<us>

let ntTcpTest (required: bool) =
    let port = ntReadPort ()
    if port = 0 then
        ntTag ()
        if required then
            putS "FAIL tcp: no bulk peer port\n"
            0
        else
            putS "tcp skipped: no opt/fsc/nd_port\n"
            1
    else
    ntTag (); putS "tcp connect "
    netPutIp ntGw
    putc 58
    putd port
    nl ()
    let t0 = nowUs ()
    ntTcpState <- 1
    ntSock <- -1
    ntPost nmTcpConnect 0 ntGw port 0 |> ignore
    let cdl = deadlineInMs 6000L<ms>
    while ntLive && ntTcpState = 1 && not (deadlinePassed cdl) do
        ntPump cdl
    if ntTcpState <> 2 then
        ntTag (); putS "FAIL tcp: no SYN-ACK\n"
        0
    else
    // stream out with at most 48 segments in flight; echo checked as it comes
    let mutable sent = 0
    let limit = deadlineInMs 60000L<ms>
    ntDataAt <- nowUs ()
    while ntLive && (ntAcked < ntStreamLen || ntRcvd < ntBulk) && (ntTcpState = 2 || ntTcpState = 3) && not (deadlinePassed limit) do
        let buffers = bufGeneration ()
        let mutable go = 1
        while go = 1 && sent < ntStreamLen && sent - ntAcked < 48 * tcMss do
            let n0 = ntStreamLen - sent
            let n = if n0 > tcMss then tcMss else n0
            if ntSendChunk sent n = 1 then sent <- sent + n else go <- 0
        if go = 0 then
            let room = if netRequestRoom ntApp = 0 then netRequestWritable ntApp else BuffersChanged buffers
            syncUntil (Choose (netReadableEvent ntApp, room)) limit |> ignore
            if evtReady (netReadableEvent ntApp) then ntPump limit
        else ntPump limit
        if ntTxUs = 0L<us> && ntAcked >= ntStreamLen then ntTxUs <- nowUs () - ntDataAt
        if ntRxUs = 0L<us> && ntRcvd >= ntBulk then ntRxUs <- nowUs () - ntDataAt
    // close: the stack sends our FIN once everything is acked, waits for the peer's
    ntPost nmTcpClose 0 0 0 0 |> ignore
    let edl = deadlineInMs 7000L<ms>
    while ntLive && ntTcpState <> 4 && ntTcpState <> 9 && not (deadlinePassed edl) do
        ntPump edl
    let us = int (nowUs () - t0)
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
[<PerProc>]
let mutable ntSoakConns = 0
[<PerProc>]
let mutable ntSoakFails = 0
[<PerProc>]
let mutable ntSoakBytes = 0

let ntSoakOne () =
    let mutable w = 0
    while ntWaitLink () = 0 && w < 3 do
        w <- w + 1
    ntTcpReset (1024 * 1024)
    let r = ntTcpTest true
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
    let t0 = nowUs ()
    let deadline = deadlineInMs (int64 secs * 1000L<ms>)
    while not (deadlinePassed deadline) && ntSoakFails < 3 do
        ntSoakOne ()
    let el = int (int64 (nowUs () - t0) / 1000000L)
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

let ntReadStats (nd: int) =
    ntCall nmStats nd 0 0 0 1000 = 1 && ntField nmStats 1 = nd && ntField nmStats 8 >= 0

// Driver stats; returns the lost-interrupt count, or -1 without valid stats.
let ntStats () =
    if not (ntReadStats ntNd) then
        ntTag (); putS "warn: no stats reply\n"
        -1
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

let private ntMbps (bytes: int) (us: int64<us>) =
    if us <= 0L<us> then 0 else int (int64 bytes * 8L / int64 us)

let private ntFeatures (mask: int) =
    ntCall nmFeatures ntNd 0 0 mask 1000 = 1 && ntField nmFeatures 8 = 0

// Check deltas for this device and transfer, not cumulative counters left
// by the initial bulk or another NIC.
let private ntPerfOne (on: bool) (kb: int) =
    let need = ndCapTso4 ||| ndCapTxIpCsum ||| ndCapTxL4Csum ||| ndCapRxCsum
    let set = ntFeatures (if on then 0xFFFFFF else 0)
    let fe = ntField nmFeatures 6
    let seg0 = ntField nmFeatures 4
    let rx0 = ntField nmFeatures 5
    let tx0 = ntField nmFeatures 3
    let sw0 = ntField nmFeatures 7
    ntTcpReset (kb * 1024)
    let bulk = if set then ntTcpTest true else 0
    let got = set && ntFeatures -1
    let segs = ntField nmFeatures 4 - seg0
    let rx = ntField nmFeatures 5 - rx0
    let tx = ntField nmFeatures 3 - tx0
    let sw = ntField nmFeatures 7 - sw0
    let paths =
        if on then fe &&& need = need && segs > 0 && rx > 0 && tx > 0
        else fe = 0 && segs = 0 && rx = 0 && tx = 0 && sw > 0
    let ok = if bulk = 1 && got && ntField nmFeatures 6 = fe && paths then 1 else 0
    ntTag ()
    putS "perf offload="
    putS (if on then "on" else "off")
    putS " features="
    putx fe
    putS " bytes="
    putd ntBulk
    putS " tx_mbps="
    putd (ntMbps ntStreamLen ntTxUs)
    putS " rx_mbps="
    putd (ntMbps ntBulk ntRxUs)
    putS " tso_segs="
    putd segs
    putS " rx_csum_ok="
    putd rx
    putS " stack_tso_frames="
    putd tx
    putS " stack_sw_rx_csum="
    putd sw
    putS " ok="
    putd ok
    nl ()
    ok

// A configured interface owns its connected route only while its link is up.
let private ntRouteMatches (nd: int) (ip: int) (up: bool) =
    ntCall nmRoute 0 (ip ||| 1) 0 0 500 = 1 && (ntField nmRoute 1 = nd) = up

// The QMP harness changes carrier only after our markers. Observe both
// directions through the stack, not driver diagnostics or a cached lease.
let private ntRecovery rounds =
    let bdf = ntField nmStatus 0
    let mutable ok = ntReadStats ntNd
    let start = ntField nmStats 7
    for round in 1 .. rounds do
        if ok then
            ntTag (); putS "recovery ready "; putd round; nl ()
            let deadline = deadlineInMs 10000L<ms>
            let down = ntWaitStatus deadline (fun () -> ntLinkMbps () = 0)
            ok <- down && ntRouteMatches ntNd ntIp false
        if ok then
            ntTag (); putS "recovery offline "; putd round; nl ()
            ok <- ntWaitLink () > 0 && ntField nmStatus 0 = bdf && ntField nmStatus 5 = ntKind &&
                  ntRouteMatches ntNd ntIp true && ntReadStats ntNd && ntField nmStats 7 = start + round
        if ok then
            ntPingIp <- ntGw
            ntPingSeq <- round + 100
            ok <- ntCall nmPing 0 ntGw 0 ntPingSeq 3000 = 1 && ntField nmPing 8 = 0
            ntPingSeq <- -1
    ntTag ()
    putS (if ok then "recovery pass " else "FAIL recovery ")
    putd rounds
    nl ()
    if ok then 1 else 0

let ntPrepareNic () =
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
    let rounds = ntReadCfgNum "opt/fsc/nd_recovery"
    if ok = 1 && rounds > 0 then ok <- ntRecovery rounds
    if ok = 1 && ntResolveGw () = 0 then
        ntTag ()
        putS "FAIL arp: gateway did not answer\n"
        ok <- 0
    ok

// IRQ counts sampled immediately after the watchdog ran. Only the two
// explicitly faulted devices may report a lost interrupt.
[<PerProc>]
let ntFaultIrqs : int[] = Array.zeroCreate ndMax

let ntTestNic () =
    let mutable ok = ntPrepareNic ()
    let irqFloor = ntFaultIrqs.[ntNd]
    if ok = 1 && ntPingTest () < 3 then ok <- 0
    if ok = 1 then
        ntTcpReset (256 * 1024)
        ok <- ntTcpTest (irqFloor > 0)
    if ok = 1 && ntKind = ndKindRtl8125 then
        let kb = ntReadCfgNum "opt/fsc/nd_perf_kb"
        if kb > 0 then
            let off = ntPerfOne false kb
            let on = ntPerfOne true kb
            ok <- off &&& on
    let soak = ntReadCfgNum "opt/fsc/nd_soak"
    if ok = 1 && soak > 0 then ok <- ntSoak soak
    let lost = ntStats ()
    let expectedLost = if irqFloor > 0 then 1 else 0
    if lost <> expectedLost then
        ntTag ()
        putS "FAIL lost interrupts="
        putd lost
        putS " expected="
        putd expectedLost
        nl ()
        ok <- 0
    if irqFloor > 0 && ntField nmStats 5 <= irqFloor then
        ntTag (); putS "FAIL interrupt delivery did not resume\n"
        ok <- 0
    ntTag ()
    if ok = 1 then putS "TEST PASS\n" else putS "TEST FAIL\n"
    ok

// A VMM's vmnet link: the stack configures it statically; report the address
let ntVmLink () =
    ntWaitStatus (ntDeadline 1000) (fun () -> ntField nmStatus 8 <> 0) |> ignore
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

// Prepare both links before sending interleaved traffic. This exercises the
// watchdogs in the same stack/VM without waiting for a per-device bulk test
// to finish before stimulating the other NIC.
let ntFaultGateway (kind: int) =
    let mutable found = 0
    let mutable nd = 0
    while nd < ntDevices && found = 0 do
        if ntStatus nd = 1 && ntField nmStatus 8 >= 0 && ntField nmStatus 5 = kind then
            ntNd <- nd
            ntKind <- kind
            if ntPrepareNic () = 1 && ntReadStats nd && ntField nmStats 6 = 0 then found <- ntGw
        nd <- nd + 1
    found

let ntFaultRecovered (nd: int) =
    if ntReadStats nd && ntField nmStats 6 = 1 && ntField nmStats 5 > 0 then
        ntFaultIrqs.[nd] <- ntField nmStats 5
        true
    else false

let ntFaultPair () =
    let igcGw = ntFaultGateway ndKindIgc
    let igc = ntNd
    let rtlGw = ntFaultGateway ndKindRtl8125
    let rtl = ntNd
    if igcGw = 0 || rtlGw = 0 || igcGw = rtlGw then
        putS "[ND] FAIL concurrent fault link setup\n"
        false
    else
        putS "[ND] concurrent fault probes start\n"
        let mutable seq = 16
        let mutable posted = true
        // At most two requests per 150 ms: even with no responses the
        // stack's one-second ping timeout keeps its 16 slots below capacity.
        while posted && seq < 48 do
            posted <- ntPost nmPing igc igcGw 0 seq = 1 && ntPost nmPing rtl rtlGw 0 seq = 1
            ntRunFor 150
            seq <- seq + 1
        if posted && ntFaultRecovered igc && ntFaultRecovered rtl then
            putS "[ND] concurrent fault recovery ready\n"
            true
        else
            putS "[ND] FAIL concurrent fault watchdogs\n"
            false

let ntRouteOne (nd: int) =
    if ntStatus nd = 1 && ntField nmStatus 8 > 0 then
        let ip = ntField nmStatus 2
        let up = ntLinkMbps () > 0
        if ntRouteMatches nd ip up then 1
        // Status and route are separate requests; retry if the link changed
        // between them (for example while Linux brings up the vmnet queues).
        elif ntStatus nd = 1 && ntField nmStatus 8 > 0 && (ntLinkMbps () > 0) <> up &&
             ntRouteMatches nd (ntField nmStatus 2) (not up) then 1
        else 0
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
    let limit = ntDeadline 10000
    let mutable quiet = limit
    if ntPost nmWatch 0 0 0 0 = 1 then
        while ntLive && not (deadlinePassed quiet) do
            let previous = ntDevices
            ntPump quiet
            if ntDevices <> previous then
                quiet <- if ntDevices = 0 then limit else deadlineEarliest limit (ntDeadline 1000)
    ntDevices

// ---------------------------------------------------------------- unregister
// fw_cfg opt/fsc/nd_unreg_test=1: a dummy vmnet driver proc registers, links
// up, unregisters (waits for the stack's ack, frees its rings), registers
// again.  The client checks the stack reused the slot and the subnet.
// The dummy reports completion on a ring: 2 | ack << 8 after unregister,
// then 3 after re-register. The client allows each transition on goRing.

let ntDumDrain (tx: int) (ms: int) =
    let deadline = ntDeadline ms
    while not (deadlinePassed deadline) do
        let t = syncUntil (Recv tx) deadline
        if t > 0 && bufTake t = 1 then bufRelease t

let ntDumWait (ring: int) =
    let deadline = deadlineInMs 60000L<ms>
    let mutable token = 0
    while token = 0 && not (deadlinePassed deadline) do
        let r = syncUntil (Recv ring) deadline
        if r > 0 then token <- r
    token

let ntDummyDrv port (rep: int) (goRing: int) =
    bufCapStrict ()
    let tx = ringCreate 16
    let rx = ringCreate 16
    let ctl = ringCreate 16
    let evt = ringCreate 16
    ndDrvRegister port ndKindVmNet 0 1500 0 0x0AFE5452 0x0201 tx rx ctl evt |> ignore
    ndDrvLink evt 1 10000 |> ignore
    // Wait for the client to see the slot, then unregister to release it,
    // even if the client timed out.
    let go = ntDumWait goRing
    ndDrvUnregister evt |> ignore
    let ack = ndDrvAwaitUnregAck ctl tx 3000
    if ack = 1 then ndDrvFreeRings tx rx ctl evt
    ringTryWriteWake rep (2 ||| (ack <<< 8)) |> ignore
    // Only refill the slot after the client observed its removal.
    if go = 1 && ack = 1 && ntDumWait goRing = 1 then
        let tx2 = ringCreate 16
        let rx2 = ringCreate 16
        let ctl2 = ringCreate 16
        let evt2 = ringCreate 16
        ndDrvRegister port ndKindVmNet 0 1500 0 0x0BFE5452 0x0201 tx2 rx2 ctl2 evt2 |> ignore
        ndDrvLink evt2 1 10000 |> ignore
        ringTryWriteWake rep 3 |> ignore
        while true do
            ntDumDrain tx2 1000

let ntDummyEntry (port, rep, goRing) = ntDummyDrv port rep goRing

// Exercise the same opt-in stream as the desktop. Wait on a notification,
// not a timer-driven status query. The driver gates each transition on the
// observer so detach and reattach cannot legitimately be coalesced.
let private ntWatchSlot nd count removed ms =
    let deadline = ntDeadline ms
    let mutable observed = false
    let mutable live = true
    while live && not observed && not (deadlinePassed deadline) do
        let h = syncUntil (netRecvEvent ntApp) deadline
        if h < 0 then live <- false
        elif netTake ntApp h = 1 then
            let m = netMsgOf h
            if int m.op = nmWatch && int m.nd = nd && int m.len = count then
                observed <-
                    if removed then m.status < 0L
                    elif nd = 0 then true // initial inventory, before the dummy exists
                    else m.status = 1L && m.ip <> 0L && int m.arg2 = ndKindVmNet && m.arg3 = 10000L
            ntOnMsg h
    observed

let ntUnregTest port =
    let before = ntDevices
    let subscribed = ntPost nmWatch 0 0 0 0 = 1 && ntWatchSlot 0 before false 5000
    let rep = ringCreate 16
    let goRing = ringCreate 16
    let p = spawnWithEndpointWiring "nd-dummy" 0 (heapSize 1048576L<bytes>) 0L<bytes> (fun child ->
        let moved = ndMovePort port child false
        if ndPortValid moved then Some (moved, rep, goRing) else None) ntDummyEntry
    if int64 p = 0L then kernelPanic "nd dummy port wiring"
    let nd1 =
        if subscribed && ntWatchSlot before (before + 1) false 30000 &&
           ntStatus before = 1 && ntField nmStatus 5 = ndKindVmNet && ntField nmStatus 8 > 0 then before
        else -1
    let ip1 = if nd1 >= 0 then ntField nmStatus 2 else 0
    let ack =
        if nd1 < 0 then 0
        else
            ringTryWriteWake goRing 1 |> ignore
            ntDumWait rep >>> 8
    // Also check the one-shot status contract independently after removal.
    let gone =
        if ack = 1 && ntWatchSlot nd1 (before + 1) true 30000 &&
           ntStatusUntil nd1 (deadlineInMs 30000L<ms>) = 1 && ntField nmStatus 8 < 0 then 1
        else 0
    let nd2 =
        if gone = 1 && ip1 <> 0 then
            ringTryWriteWake goRing 1 |> ignore
            if ntDumWait rep = 3 && ntWatchSlot nd1 (before + 1) false 5000 &&
               ntStatus nd1 = 1 && ntField nmStatus 5 = ndKindVmNet &&
               ntField nmStatus 8 > 0 && ntField nmStatus 2 = ip1 then nd1
            else -1
        else -1
    ntStatus 0 |> ignore
    putS "[ND] unregister test nd="
    putd nd1
    putS " ip="
    netPutIp ip1
    putS " ack="
    putd ack
    putS " gone="
    putd gone
    putS " again nd="
    putd nd2
    putS " devices="
    putd before
    putc 62
    putd ntDevices
    let ok = if nd1 >= 0 && ack = 1 && gone = 1 && nd2 = nd1 && ntDevices = before + 1 then 1 else 0
    if ok = 1 then putS " ok\n" else putS " FAIL\n"
    ok

let ndTestRun dummy =
    let mutable pass = 0
    let mutable nd = 0
    let n = ntDevices
    while nd < n do
        pass <- pass + ntTestDev nd
        nd <- nd + 1
    let r0 = ntRouteCheck ()
    let r =
        match dummy with
        | Some port when r0 = 1 -> ntUnregTest port
        | _ -> r0
    let caps = if ntCall nmBufCaps 0 0 0 0 5000 = 1 && ntField nmBufCaps 8 = 0 then 1 else 0
    if caps = 1 then putS "[ND] buffer ownership PASS\n"
    else putS "[ND] buffer ownership FAIL\n"
    putS "[ND] summary devices="
    putd n
    putS " pass="
    putd pass
    nl ()
    if pass = n && n > 0 && r = 1 && caps = 1 then putS "[ND] ALL PASS\n" else putS "[ND] FAIL\n"

let private ntCapPeer (inbox, result) =
    bufCapStrict ()
    let h = syncUntil (Recv inbox) (ntDeadline 3000)
    let ok = h > 0 && bufTakeGrant h = 1 && bufTakeGrant h = 0 && bufTake h = 1 &&
             bufRd64 h 0 = 4242 && bufMetaGet h 0 = 77
    if ok then bufRelease h
    ringTryWriteWake result (if ok then 1 else 0) |> ignore

let private ntCapUnowned (h, dest, result) =
    bufCapEnforceTest ()
    let privateBuf = bufAlloc 4096
    let denied0 = ipcCapDeniedOf (getMyPid ())
    let read = bufRd64 h 0
    let meta = bufMetaGet h 0
    bufWr64 h 0 0
    bufMetaSet h 0 0
    bufRetain h
    bufRelease h
    bufReclaim h dest
    let taken = bufTake h
    let denied = ipcCapDeniedOf (getMyPid ()) - denied0
    ringTryWriteWake result (if read = 0 && meta = 0 && taken = 0 && denied = 7 then privateBuf else 0) |> ignore
    // Intentionally leave privateBuf and any incoming grants to process reap.

let private ntWaitRetirement pid serial =
    waitRetired (procIdentityOf pid serial) (ntDeadline 1000)

let private ntCapabilityTest () =
    let result = ringCreate 8
    let inbox = ringCreate 4
    let h = bufAlloc 4096
    let pending = bufAlloc 4096
    if result = 0 || inbox = 0 || h = 0 || pending = 0 then kernelPanic "IPC isolation allocation"
    bufWr64 h 0 4242
    bufMetaSet h 0 77
    if not (kIsNull (bufAtPtr h 8 2147483647)) then kernelPanic "IPC isolation range"
    let peer = spawnWith "cap-peer" 0 (heapSize 0L<bytes>) 65536L<bytes> (inbox, result) ntCapPeer
    let dest = procSerialOf (int peer)
    let unowned = spawnWith "cap-unowned" 0 (heapSize 0L<bytes>) 65536L<bytes> (h, dest, result) ntCapUnowned
    let gone = procSerialOf (int unowned)
    if int peer = 0 || int unowned = 0 || bufShareTo h dest = 0 || bufGiveTo pending gone = 0 then
        kernelPanic "IPC isolation spawn and grant"
    // Both children are on this CPU and cannot read until we yield. A full
    // ring must roll back its transfer without taking back the earlier grant.
    ringSetReaderSerial inbox dest
    for word in 1 .. 3 do ringTryWrite inbox word |> ignore
    let blocked = ringSendBuf inbox h = 0
    let drained = ringTryRead inbox = 1 && ringTryRead inbox = 2 && ringTryRead inbox = 3
    let privateBuf = syncUntil (Recv result) (ntDeadline 1000)
    let isolated =
        ntWaitRetirement unowned gone && privateBuf > 0 && bufValid privateBuf = 0 && bufValid pending = 0 &&
        bufShareTo h gone = 0 && bufRefs h = 2 && bufRd64 h 0 = 4242 && bufMetaGet h 0 = 77
    // The legitimate grant must still be consumable after the rejected calls
    // and after the other proc has retired.
    ringTryWriteWake inbox h |> ignore
    let peerOK = syncUntil (Recv result) (ntDeadline 1000) = 1
    let finished = ntWaitRetirement peer dest
    let refsOK = bufRefs h = 1
    bufRelease h
    if finished then ringFree inbox
    if finished && procSerialAlive gone = 0 then ringFree result
    blocked && drained && isolated && peerOK && finished && refsOK && bufValid h = 0

// Enough payload per worker to wrap both 256-entry virtqueues, across
// separate TCP connections on the same application session.
let private ntVnetTraffic () =
    let mutable ok = ntDhcp () = 1 && ntResolveGw () = 1 && ntPingTest () = 4 && ntReadStats ntNd
    for round in 1 .. 2 do
        if ok then
            let rx = ntField nmStats 2
            let tx = ntField nmStats 3
            ntTcpReset (256 * 1024)
            ok <- ntTcpTest true = 1 && ntStats () = 0 &&
                  ntField nmStats 2 > rx && ntField nmStats 3 > tx &&
                  ntField nmStats 4 = 0 && ntField nmStats 8 = 0
    ok && ntCall nmBufCaps 0 0 0 0 5000 = 1 && ntField nmBufCaps 8 = 0

let private ntVnetRestart client =
    let mutable virtio = -1
    for nd in 0 .. ntDevices - 1 do
        if ntStatus nd = 1 && ntField nmStatus 5 = ndKindVirtio then virtio <- nd
    if virtio < 0 then putS "[GUARD] FAIL: virtio-net device missing\n"
    else
        ntNd <- virtio
        ntKind <- ndKindVirtio
        let isolation = ntCapabilityTest ()
        let restarted = ntVnetTraffic () && vnInjectFault client && vnAwaitRestart client
        // Keep the same app session, route slot and request/response handles.
        let after = restarted && ntVnetTraffic ()
        if isolation && after then putS "[GUARD] PASS: ownership, reap, and live client after driver restart\n"
        else putS "[GUARD] FAIL: isolation or restart I/O\n"

let private ntForeignOpen (app, reply) =
    bufCapStrict ()
    let h = netMsgAlloc nmOpen
    let denied = h > 0 && netSend app h = 0
    if denied then bufRelease h
    endpointTrySend reply (if denied then 1 else 0) |> ignore

let private ntCheckPort app =
    let struct (ctl, send, receive) = endpointCreate 4
    let child = spawnWithEndpointWiring "nd-foreign" 0 (heapSize 262144L<bytes>) 0L<bytes> (fun child ->
        let rx = endpointMoveSend send child false
        if int64 rx = 0L then None
        // Deliberately copy the numeric app ticket, not its ownership.
        else Some (app, rx)) ntForeignOpen
    // The probe performs one non-blocking operation then exits. Its reply
    // endpoint either publishes the verdict or closes on retirement.
    let result = if int64 child = 0L then -1 else syncUntil (endpointRecvEvent receive) deadlineNever
    endpointRevoke ctl |> ignore
    if result <> 1 then
        putS "[ND] foreign endpoint probe result="; putd result; nl ()
    result = 1

let ndTestProc (app, dummy, restart) =
    bufCapStrict ()
    ntApp <- app
    if not (ntCheckPort app) then putS "[ND] FAIL: foreign network endpoint\n"
    elif netOpen app = 0 then putS "[ND] FAIL: stack session\n"
    else
        let openDeadline = ntDeadline 2000
        while ntLive && ntGot.[nmOpen] = 0 && not (deadlinePassed openDeadline) do ntPump openDeadline
        if ntGot.[nmOpen] = 0 then putS "[ND] FAIL: stack session\n"
        else
            putS "[ND] foreign network endpoint denied\n"
            ntAwaitDevices () |> ignore
            match restart with
            | Some client -> ntVnetRestart client
            | None when ntDevices = 0 -> putS "[ND] no network devices registered: idle\n"
            | None ->
                let pair = ntReadCfgNum "opt/fsc/igc_fault" = 1 && ntReadCfgNum "opt/fsc/rtl_fault" = 1
                if not pair || ntFaultPair () then ndTestRun dummy

// Kernel composition passes only the native app grant and selected fixtures.
let ndTestBoot app dummy restart =
    let testUnregister = ntReadCfgNum "opt/fsc/nd_unreg_test" = 1
    if not testUnregister then ndClosePort dummy
    let p = spawnWithEndpointWiring "ndtest" 0 (heapSize 1048576L<bytes>) 0L<bytes> (fun child ->
        let a = netMoveEndpoint app child false
        let d =
            if testUnregister then
                let moved = ndMovePort dummy child true
                if ndPortValid moved then Some moved else None
            else None
        let r =
            match restart with
            | Some client -> vnMoveRestart client child
            | None -> None
        if not (netEndpointValid a) || (testUnregister && Option.isNone d) ||
           (Option.isSome restart && Option.isNone r) then None
        else Some (a, d, r)) ndTestProc
    if int64 p = 0L then kernelPanic "network test wiring"
    putS "[ND] test client pid="; putd (int (procIdentityPid p)); nl ()
