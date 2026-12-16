[<AutoOpen>]
module Net

// ============================================================================
// The network stack (track N2): ONE native proc (netsvc.fs: netProc) owns
// every netdev device (os/netdev.fs) and all stack state below.  Files:
//   net.fs     helpers, per-device state, frame building, TX, ARP, ICMP,
//              the app message format
//   udp.fs     DHCP client per device
//   tcp.fs     TCP connections for apps
//   netsvc.fs  app sessions, dispatch, the proc loop, netBoot
// Apps (ndtest, later others) talk to the stack only through rings: they
// send OPEN {req ring, resp ring} on the boot-time netAppRing, then NetMsg
// requests on their req ring; replies and data come back on their resp ring.
// No closures, no shared tables, no kernel addresses in payloads.
// ============================================================================

// int32-clean (os/addr.fs): frames are reached through KPtr, TSC values are
// int64.  A 32-bit wire value (IPv4 address, TCP sequence number) is an int
// holding the raw bits, canonical sign-extended form netSx32 so it compares
// the same under fsc's 64-bit ints and standard int32: compare with = only.
// (x <<< 32) >>> 32: a no-op on int32 (shift counts are mod 32), and sign-
// extends the low 32 bits on fsc's 64-bit int.
let netSx32 (x: int) = (x <<< 32) >>> 32
let netMask32 = -1

// ---------------------------------------------------------------- helpers
let netRd16 (a: KPtr) = (kRd8 a 0 <<< 8) ||| kRd8 a 1

let readBE32 (a: KPtr) =
    netSx32 ((kRd8 a 0 <<< 24) ||| (kRd8 a 1 <<< 16) ||| (kRd8 a 2 <<< 8) ||| kRd8 a 3)

let writeBE32 (a: KPtr) (v: int) =
    kWr8 a 0 ((v >>> 24) &&& 0xFF)
    kWr8 a 1 ((v >>> 16) &&& 0xFF)
    kWr8 a 2 ((v >>> 8) &&& 0xFF)
    kWr8 a 3 (v &&& 0xFF)

let writeBE16 (a: KPtr) (v: int) =
    kWr8 a 0 ((v >>> 8) &&& 0xFF)
    kWr8 a 1 (v &&& 0xFF)

let netCopy (dst: KPtr) (src: KPtr) (n: int) = kCopy dst src n

let ipChecksum (a: KPtr) (len: int) =
    let mutable sum = 0
    let mutable i = 0
    while i < len do
        let hi = kRd8 a i <<< 8
        let lo = if i + 1 < len then kRd8 a (i + 1) else 0
        sum <- sum + (hi ||| lo)
        i <- i + 2
    sum <- (sum &&& 0xFFFF) + (sum >>> 16)
    sum <- (sum &&& 0xFFFF) + (sum >>> 16)
    (~~~sum) &&& 0xFFFF

// netMs: TSC ticks as int (callers not ported yet: ndtest); netMsL/netNow: int64
let netMs (ms: int) = if tscPerUs > 0 then ms * 1000 * tscPerUs else ms * 1000000
let netMsL (ms: int) : int64 = int64 ms * 1000L * int64 (if tscPerUs > 0 then tscPerUs else 1000)
let netNow () : int64 = int64 (cpuRdtsc ())

let netPutIp (ip: int) =
    putd ((ip >>> 24) &&& 0xFF); putc 46
    putd ((ip >>> 16) &&& 0xFF); putc 46
    putd ((ip >>> 8) &&& 0xFF); putc 46
    putd (ip &&& 0xFF)

let netIpAt (a: KPtr) = readBE32 a

let netTag (nd: int) =
    putS "[NET nd"
    putd nd
    putS "] "

// ---------------------------------------------------------------- app messages
// One NetMsg at ndFrame of a buf (flags ndfMsg); data ops carry the payload at
// ndFrame + netMsgData.  All fields int64.
[<Struct; RawOverlay>]
type NetMsg = {
    mutable op: int64
    mutable sock: int64      // TCP connection id / session id
    mutable nd: int64
    mutable ip: int64
    mutable port: int64
    mutable arg: int64
    mutable arg2: int64
    mutable arg3: int64
    mutable len: int64
    mutable status: int64    // 0 ok, < 0 error
}
let netMsgBytes = 80
let netMsgData = 128
let netMaxData = 1460

[<Struct; RawOverlay>]
type NetOpenMsg = {
    mutable op: int64
    mutable reqRing: int64
    mutable respRing: int64
}

let nmOpen = 1          // app -> netAppRing: NetOpenMsg; reply nmOpen sock=session
let nmStatus = 2        // {nd} -> {nd ip port=prefix arg=gw arg2=kind arg3=mbps(0 down) status=configured len=devices}
let nmStats = 3         // {nd} -> {nd ip=rxFrames port=txFrames arg=rxDrops arg2=irqs arg3=lost len=linkFlaps status=txDrops}
let nmPing = 4          // {ip arg=seq} -> {ip arg=seq arg2=rtt us status 0 / -1 timeout}
let nmTcpConnect = 5    // {ip port} -> {sock status}
let nmTcpSend = 6       // {sock len + data}; no reply (credit arrives as nmTcpSent)
let nmTcpSent = 7       // stack -> app {sock len = bytes acked}
let nmTcpData = 8       // stack -> app {sock len + data}
let nmTcpEof = 9        // stack -> app {sock}: peer closed its side
let nmTcpClose = 10     // app -> stack {sock}; reply nmTcpClosed
let nmTcpClosed = 11    // stack -> app {sock status arg=retransmits arg2=out-of-order}
let nmTcpAbort = 12     // app -> stack {sock}: RST
let nmRoute = 13        // {ip} -> {ip nd (-1 unreachable) arg=next hop}
let nmFeatures = 15     // {nd arg=cap mask (-1 = query)} -> after the driver's STATS:
                        //   {nd arg=tsoSegs arg2=rxCsumOk arg3=features ip=rxHashed port=stack TSO frames len=stack sw-checked rx}
let nmArp = 14          // {nd ip} -> {nd ip arg=mac bytes 0-1 arg2=mac bytes 2-5 status 0 / -1 asked}

// Message bufs
let netMsgAlloc (op: int) =
    let h = ndBufAlloc ()
    if h > 0 then
        kZero (ndFrameK h) netMsgBytes
        ndSetFlags h ndfMsg
        ndSetAux h op
        ndSetLen h netMsgBytes
        let mutable m = kStruct<NetMsg> (ndFrameK h)
        m.op <- int64 op
    h

let netMsgOf (h: int) = kStruct<NetMsg> (ndFrameK h)
let netMsgOp (h: int) = int (kStruct<NetMsg> (ndFrameK h)).op
let netDataK (h: int) : KPtr = kAdd (ndFrameK h) netMsgData
// raw form for callers not ported yet ndtest
let netData (h: int) = ndFrame h + netMsgData

// ---------------------------------------------------------------- boot ring
let mutable netAppRing = 0
let mutable netAppLock = kptrNull

// Boot (kernel.fs, before any proc): the apps' OPEN ring
let netInit () =
    netAppRing <- ringCreate 16
    netAppLock <- pageAllocContiguousK 1
    if netAppLock <> kptrNull then kZero netAppLock 8

// App side: open a session.  Returns 1 when the OPEN was posted.
let netOpen (reqRing: int) (respRing: int) =
    let h = ndBufAlloc ()
    if h <= 0 then 0
    else
        ndSetFlags h ndfMsg
        ndSetAux h nmOpen
        let mutable m = kStruct<NetOpenMsg> (ndFrameK h)
        m.op <- int64 nmOpen
        m.reqRing <- int64 reqRing
        m.respRing <- int64 respRing
        spinLock (kRaw netAppLock)
        let ok = ringTryWriteWake netAppRing h
        spinUnlock (kRaw netAppLock)
        if ok = 0 then bufRelease h
        ok

// ---------------------------------------------------------------- device state
// (stack proc only)
let netDhcp : int[] = Array.zeroCreate ndMax       // 0 idle, 1 discovering, 2 requesting, 3 bound, 4 static
let netXid : int[] = Array.zeroCreate ndMax
let netOffer : int[] = Array.zeroCreate ndMax
let netServer : int[] = Array.zeroCreate ndMax
let netOfferMask : int[] = Array.zeroCreate ndMax
let netOfferGw : int[] = Array.zeroCreate ndMax
let netOfferDns : int[] = Array.zeroCreate ndMax
let netDhcpAt : int64[] = Array.zeroCreate ndMax     // tsc of the next (re)send
let netDhcpTries : int[] = Array.zeroCreate ndMax
let netLinkSeen : int[] = Array.zeroCreate ndMax
let netArpAt : int64[] = Array.zeroCreate ndMax      // last ARP request tsc
let netVmIdx : int[] = Array.zeroCreate ndMax     // vmnet subnet index + 1 (0 = none)
let netSlotSeen : int[] = Array.zeroCreate ndMax   // ndSlotGen last seen
let netAddrChanged : int[] = Array.zeroCreate ndMax // DHCP bound a new address: end its TCP
let mutable netKnown = 0                           // devices set up by the stack

let netIp (nd: int) = ndIp.[nd]
let netPrefixOf (mask: int) =
    let mutable n = 0
    let mutable b = 31
    while b >= 0 && ((mask >>> b) &&& 1) = 1 do
        n <- n + 1
        b <- b - 1
    n

// ---------------------------------------------------------------- frames out
// Ethernet header; dst = 6 bytes at dstMac (0 = broadcast)
let netEth (f: KPtr) (nd: int) (dstMac: KPtr) (ethType: int) =
    let mutable i = 0
    while i < 6 do
        kWr8 f i (if dstMac = kptrNull then 0xFF else kRd8 dstMac i)
        kWr8 f (6 + i) (ndMac nd i)
        i <- i + 1
    writeBE16 (kAdd f 12) ethType

// Ethernet header to an ARP-cache entry
let netEthTo (f: KPtr) (nd: int) (ai: int) (ethType: int) =
    let hi = ndArpMacHi.[ai]
    let lo = ndArpMacLo.[ai]
    kWr8 f 0 ((hi >>> 8) &&& 0xFF)
    kWr8 f 1 (hi &&& 0xFF)
    kWr8 f 2 ((lo >>> 24) &&& 0xFF)
    kWr8 f 3 ((lo >>> 16) &&& 0xFF)
    kWr8 f 4 ((lo >>> 8) &&& 0xFF)
    kWr8 f 5 (lo &&& 0xFF)
    let mutable i = 0
    while i < 6 do
        kWr8 f (6 + i) (ndMac nd i)
        i <- i + 1
    writeBE16 (kAdd f 12) ethType

let mutable netIpId = 1

// IPv4 header at f+14 (checksum filled by netTx)
let netIpHdr (f: KPtr) (src: int) (dst: int) (proto: int) (l4len: int) =
    let ip = kAdd f 14
    kWr8 ip 0 0x45
    kWr8 ip 1 0
    writeBE16 (kAdd ip 2) (20 + l4len)
    writeBE16 (kAdd ip 4) netIpId
    netIpId <- (netIpId + 1) &&& 0xFFFF
    writeBE16 (kAdd ip 6) 0x4000
    kWr8 ip 8 64
    kWr8 ip 9 proto
    writeBE16 (kAdd ip 10) 0
    writeBE32 (kAdd ip 12) src
    writeBE32 (kAdd ip 16) dst

// Pseudo-header sum (folded, not inverted): the L4 checksum field starts as it
let netPseudo (src: int) (dst: int) (proto: int) (l4len: int) =
    let mutable s = ((src >>> 16) &&& 0xFFFF) + (src &&& 0xFFFF) + ((dst >>> 16) &&& 0xFFFF) + (dst &&& 0xFFFF) + proto + l4len
    s <- (s &&& 0xFFFF) + (s >>> 16)
    s <- (s &&& 0xFFFF) + (s >>> 16)
    s

let mutable netTxDrops = 0
let mutable netTsoFrames = 0

// A TSO super-frame buf for frameBytes (<= ndTsoBufBytes - headroom; physically
// contiguous pages), header zeroed.  Sized tight: 43 MSS + headers stays in 16 pages.
let netTsoBufAlloc (frameBytes: int) =
    let h = bufAlloc (ndHeadroom + frameBytes)
    if h > 0 then
        bufWr32 h ndOffFlags 0
        bufWr32 h ndOffAux 0
        bufWr32 h ndOffHdrs 0
        bufSetLen h 0
    h

// TSO usable on nd now: the device has it on, with both TX checksum offloads
let netTsoOk (nd: int) =
    let fe = ndFeatures.[nd] &&& ndCaps.[nd]
    let need = ndCapTso4 ||| ndCapTxIpCsum ||| ndCapTxL4Csum
    if (fe &&& need) = need then 1 else 0

// Send a built frame: flags = ndfTx* checksum requests.  Devices without the
// offload get the checksums done here.
let netTx (nd: int) (h: int) (len: int) (flags: int) =
    ndSetLen h len
    ndSetFlags h flags
    // offloads in effect (ndCtlFeatures may have turned some off)
    let fe = ndFeatures.[nd] &&& ndCaps.[nd]
    let need = (if flags &&& ndfTxIpCsum <> 0 && fe &&& ndCapTxIpCsum = 0 then 1 else 0) +
               (if flags &&& ndfTxL4Csum <> 0 && fe &&& ndCapTxL4Csum = 0 then 1 else 0)
    if need > 0 then ndSwCsum h
    if ndSend nd h = 0 then netTxDrops <- netTxDrops + 1

// ---------------------------------------------------------------- ARP
let netArpSend (nd: int) (op: int) (dstMacAddr: KPtr) (tip: int) =
    let h = ndBufAlloc ()
    if h > 0 then
        let f = ndFrameK h
        kZero f 64
        netEth f nd dstMacAddr 0x0806
        let a = kAdd f 14
        writeBE16 a 1
        writeBE16 (kAdd a 2) 0x0800
        kWr8 a 4 6
        kWr8 a 5 4
        writeBE16 (kAdd a 6) op
        let mutable j = 0
        while j < 6 do
            kWr8 a (8 + j) (ndMac nd j)
            kWr8 a (18 + j) (if dstMacAddr = kptrNull then 0 else kRd8 dstMacAddr j)
            j <- j + 1
        writeBE32 (kAdd a 14) (netIp nd)
        writeBE32 (kAdd a 24) tip
        netTx nd h 60 0

// Ask for ip's MAC on nd (at most every 100 ms per device)
let netArpResolve (nd: int) (ip: int) =
    let now = netNow ()
    if now - netArpAt.[nd] > netMsL 100 then
        netArpAt.[nd] <- now
        netArpSend nd 1 kptrNull ip

let netOnArp (nd: int) (f: KPtr) =
    let a = kAdd f 14
    let op = netRd16 (kAdd a 6)
    let sip = netIpAt (kAdd a 14)
    let tip = netIpAt (kAdd a 24)
    let hi = netRd16 (kAdd a 8)
    let lo = readBE32 (kAdd a 10)
    if sip <> 0 then ndArpLearn nd sip hi lo
    if op = 1 && tip = netIp nd && netIp nd <> 0 then netArpSend nd 2 (kAdd a 8) sip

// Next hop for dst: nd (next-hop IP in ndRouteHop), or -1
let netRoute (dst: int) = ndRoute dst

// ARP entry for the next hop of dst on nd, or -1 (a request goes out)
let netNextHopMac (nd: int) (hop: int) =
    let ai = ndArpFind nd hop
    if ai < 0 then netArpResolve nd hop
    ai

// ---------------------------------------------------------------- ICMP
let netPingMax = 16
let netPingSess : int[] = Array.zeroCreate netPingMax   // session + 1, 0 = free
let netPingIp : int[] = Array.zeroCreate netPingMax
let netPingSeq : int[] = Array.zeroCreate netPingMax
let netPingT0 : int64[] = Array.zeroCreate netPingMax
let netPingSent : int[] = Array.zeroCreate netPingMax   // 0 waiting for ARP, 1 sent
let netPingId = 0x4E54

let netIcmpEcho (nd: int) (ai: int) (dst: int) (typ: int) (ident: int) (seq: int) (data: KPtr) (dlen: int) =
    let h = ndBufAlloc ()
    if h > 0 then
        let f = ndFrameK h
        let l4 = 8 + dlen
        netEthTo f nd ai 0x0800
        netIpHdr f (netIp nd) dst 1 l4
        let c = kAdd f 34
        kWr8 c 0 typ
        kWr8 c 1 0
        writeBE16 (kAdd c 2) 0
        writeBE16 (kAdd c 4) ident
        writeBE16 (kAdd c 6) seq
        let mutable i = 0
        while i < dlen do
            kWr8 c (8 + i) (if data = kptrNull then 0x40 + (i &&& 0x3F) else kRd8 data i)
            i <- i + 1
        writeBE16 (kAdd c 2) (ipChecksum c l4)
        netTx nd h (14 + 20 + l4) ndfTxIpCsum

// ---------------------------------------------------------------- sessions
let netSessMax = 8
let netSessReq : int[] = Array.zeroCreate netSessMax
let netSessResp : int[] = Array.zeroCreate netSessMax
let mutable netSessCount = 0

// Reply buf h to session s (released if the app's ring is full).  1 = sent.
let netReply (s: int) (h: int) =
    if s < 0 || s >= netSessCount then
        bufRelease h
        0
    elif ringTryWriteWake netSessResp.[s] h = 1 then 1
    else
        bufRelease h
        0

// Reply with a fresh message: op, sock, nd, ip, port, status
let netReplyMsg (s: int) (op: int) (sock: int) (nd: int) (ip: int) (port: int) (status: int) =
    let h = netMsgAlloc op
    if h > 0 then
        let mutable m = netMsgOf h
        m.sock <- int64 sock
        m.nd <- int64 nd
        m.ip <- int64 ip
        m.port <- int64 port
        m.status <- int64 status
        netReply s h |> ignore

// ---------------------------------------------------------------- ping
let netPingFinish (i: int) (status: int) =
    let s = netPingSess.[i] - 1
    netPingSess.[i] <- 0
    let h = netMsgAlloc nmPing
    if h > 0 then
        let mutable m = netMsgOf h
        m.ip <- int64 netPingIp.[i]
        m.arg <- int64 netPingSeq.[i]
        m.arg2 <- (netNow () - netPingT0.[i]) / int64 (if tscPerUs > 0 then tscPerUs else 1000)
        m.status <- int64 status
        netReply s h |> ignore

// Try to send ping slot i (needs the next hop's MAC)
let netPingTry (i: int) =
    let r = netRoute netPingIp.[i]
    if r >= 0 then
        let nd = r
        let ai = netNextHopMac nd ndRouteHop
        if ai >= 0 then
            netIcmpEcho nd ai netPingIp.[i] 8 netPingId netPingSeq.[i] kptrNull 32
            netPingSent.[i] <- 1

let netPingStart (s: int) (ip: int) (seq: int) =
    let mutable slot = -1
    let mutable i = 0
    while i < netPingMax do
        if slot < 0 && netPingSess.[i] = 0 then slot <- i
        i <- i + 1
    if slot < 0 then netReplyMsg s nmPing 0 0 ip 0 -2
    else
        netPingSess.[slot] <- s + 1
        netPingIp.[slot] <- ip
        netPingSeq.[slot] <- seq
        netPingT0.[slot] <- netNow ()
        netPingSent.[slot] <- 0
        if netRoute ip < 0 then netPingFinish slot -3 else netPingTry slot

// Tick: unsent pings retry (ARP pending), old ones time out (1 s)
let netPingTick () =
    let mutable i = 0
    while i < netPingMax do
        if netPingSess.[i] <> 0 then
            if netNow () - netPingT0.[i] > netMsL 1000 then netPingFinish i -1
            elif netPingSent.[i] = 0 then netPingTry i
        i <- i + 1

let netOnIcmp (nd: int) (f: KPtr) =
    let ihl = (kRd8 f 14 &&& 15) * 4
    let c = kAdd f (14 + ihl)
    let total = netRd16 (kAdd f 16)
    let typ = kRd8 c 0
    let src = netIpAt (kAdd f 26)
    if typ = 8 then
        // echo request: answer from the device it came in on, same payload
        let ai = netNextHopMac nd src
        if ai >= 0 then
            let dlen = total - ihl - 8
            if dlen >= 0 && dlen <= 1472 then
                netIcmpEcho nd ai src 0 (netRd16 (kAdd c 4)) (netRd16 (kAdd c 6)) (kAdd c 8) dlen
    if typ = 0 && netRd16 (kAdd c 4) = netPingId then
        let seq = netRd16 (kAdd c 6)
        let mutable i = 0
        while i < netPingMax do
            if netPingSess.[i] <> 0 && netPingIp.[i] = src && netPingSeq.[i] = seq then netPingFinish i 0
            i <- i + 1
