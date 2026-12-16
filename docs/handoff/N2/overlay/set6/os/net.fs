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

let netMask32 = (1 <<< 32) - 1

// ---------------------------------------------------------------- helpers
let netRd16 (a: int) = (ptrRead8 a <<< 8) ||| ptrRead8 (a + 1)

let readBE32 (addr: int) =
    ((ptrRead8 addr <<< 24) ||| (ptrRead8 (addr + 1) <<< 16) ||| (ptrRead8 (addr + 2) <<< 8) ||| ptrRead8 (addr + 3)) &&& 0xFFFFFFFF

let writeBE32 (addr: int) (v: int) =
    ptrWrite8 addr ((v >>> 24) &&& 0xFF)
    ptrWrite8 (addr + 1) ((v >>> 16) &&& 0xFF)
    ptrWrite8 (addr + 2) ((v >>> 8) &&& 0xFF)
    ptrWrite8 (addr + 3) (v &&& 0xFF)

let writeBE16 (addr: int) (v: int) =
    ptrWrite8 addr ((v >>> 8) &&& 0xFF)
    ptrWrite8 (addr + 1) (v &&& 0xFF)

let netCopy (dst: int) (src: int) (n: int) =
    let mutable i = 0
    while i + 8 <= n do
        ptrWrite64 (dst + i) (ptrRead64 (src + i))
        i <- i + 8
    while i < n do
        ptrWrite8 (dst + i) (ptrRead8 (src + i))
        i <- i + 1

let ipChecksum (addr: int) (len: int) =
    let mutable sum = 0
    let mutable i = 0
    while i < len do
        let hi = ptrRead8 (addr + i) <<< 8
        let lo = if i + 1 < len then ptrRead8 (addr + i + 1) else 0
        sum <- sum + (hi ||| lo)
        i <- i + 2
    sum <- (sum &&& 0xFFFF) + (sum >>> 16)
    sum <- (sum &&& 0xFFFF) + (sum >>> 16)
    (~~~sum) &&& 0xFFFF

let netMs (ms: int) = if tscPerUs > 0 then ms * 1000 * tscPerUs else ms * 1000000
let netNowUs () = if tscPerUs > 0 then cpuRdtsc () / tscPerUs else 0

let netPutIp (ip: int) =
    putd ((ip >>> 24) &&& 0xFF); putc 46
    putd ((ip >>> 16) &&& 0xFF); putc 46
    putd ((ip >>> 8) &&& 0xFF); putc 46
    putd (ip &&& 0xFF)

let netIpAt (a: int) = readBE32 a

let netTag (nd: int) =
    putS "[NET nd"
    putd nd
    putS "] "

// ---------------------------------------------------------------- app messages
// One NetMsg at ndFrame of a buf (flags ndfMsg); data ops carry the payload at
// ndFrame + netMsgData.  All fields int64.
[<Struct>]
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
    mutable req: int64       // request id: a reply carries its request's id
}
let netMsgBytes = 88
let netMsgData = 128
let netMaxData = 1460

[<Struct>]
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

// Message bufs.  netCurReq: id of the request being served (stack proc);
// a reply made while serving it carries it, so the app can match replies to
// requests (a late reply to a timed-out request is not the answer to a new one)
let mutable netCurReq = 0
let netMsgAlloc (op: int) =
    let h = ndBufAlloc ()
    if h > 0 then
        memzero (ndFrame h) netMsgBytes
        ndSetFlags h ndfMsg
        ndSetAux h op
        ndSetLen h netMsgBytes
        let mutable m = structAt<NetMsg> (ndFrame h)
        m.op <- int64 op
        m.req <- int64 netCurReq
    h

let netMsgOf (h: int) = structAt<NetMsg> (ndFrame h)
let netMsgOp (h: int) = int (structAt<NetMsg> (ndFrame h)).op
let netData (h: int) = ndFrame h + netMsgData

// ---------------------------------------------------------------- boot ring
let mutable netAppRing = 0
let mutable netAppLock = 0

// Boot (kernel.fs, before any proc): the apps' OPEN ring
let netInit () =
    netAppRing <- ringCreate 16
    netAppLock <- pageAllocContiguous 1
    if netAppLock <> 0 then memzero netAppLock 8

// App side: open a session.  Returns 1 when the OPEN was posted.
let netOpen (reqRing: int) (respRing: int) =
    let h = ndBufAlloc ()
    if h <= 0 then 0
    else
        ndSetFlags h ndfMsg
        ndSetAux h nmOpen
        let mutable m = structAt<NetOpenMsg> (ndFrame h)
        m.op <- int64 nmOpen
        m.reqRing <- int64 reqRing
        m.respRing <- int64 respRing
        spinLock netAppLock
        let ok = ringTryWriteWake netAppRing h
        spinUnlock netAppLock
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
let netDhcpAt : int[] = Array.zeroCreate ndMax     // tsc of the next (re)send
let netDhcpTries : int[] = Array.zeroCreate ndMax
let netLinkSeen : int[] = Array.zeroCreate ndMax
let netArpAt : int[] = Array.zeroCreate ndMax      // last ARP request tsc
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
let netEth (f: int) (nd: int) (dstMac: int) (ethType: int) =
    let mutable i = 0
    while i < 6 do
        ptrWrite8 (f + i) (if dstMac = 0 then 0xFF else ptrRead8 (dstMac + i))
        ptrWrite8 (f + 6 + i) (ndMac nd i)
        i <- i + 1
    writeBE16 (f + 12) ethType

// Ethernet header to an ARP-cache entry
let netEthTo (f: int) (nd: int) (ai: int) (ethType: int) =
    let hi = ndArpMacHi.[ai]
    let lo = ndArpMacLo.[ai]
    ptrWrite8 f ((hi >>> 8) &&& 0xFF)
    ptrWrite8 (f + 1) (hi &&& 0xFF)
    ptrWrite8 (f + 2) ((lo >>> 24) &&& 0xFF)
    ptrWrite8 (f + 3) ((lo >>> 16) &&& 0xFF)
    ptrWrite8 (f + 4) ((lo >>> 8) &&& 0xFF)
    ptrWrite8 (f + 5) (lo &&& 0xFF)
    let mutable i = 0
    while i < 6 do
        ptrWrite8 (f + 6 + i) (ndMac nd i)
        i <- i + 1
    writeBE16 (f + 12) ethType

let mutable netIpId = 1

// IPv4 header at f+14 (checksum filled by netTx)
let netIpHdr (f: int) (src: int) (dst: int) (proto: int) (l4len: int) =
    let ip = f + 14
    ptrWrite8 ip 0x45
    ptrWrite8 (ip + 1) 0
    writeBE16 (ip + 2) (20 + l4len)
    writeBE16 (ip + 4) netIpId
    netIpId <- (netIpId + 1) &&& 0xFFFF
    writeBE16 (ip + 6) 0x4000
    ptrWrite8 (ip + 8) 64
    ptrWrite8 (ip + 9) proto
    writeBE16 (ip + 10) 0
    writeBE32 (ip + 12) src
    writeBE32 (ip + 16) dst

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
let netArpSend (nd: int) (op: int) (dstMacAddr: int) (tip: int) =
    let h = ndBufAlloc ()
    if h > 0 then
        let f = ndFrame h
        memzero f 64
        netEth f nd dstMacAddr 0x0806
        let a = f + 14
        writeBE16 a 1
        writeBE16 (a + 2) 0x0800
        ptrWrite8 (a + 4) 6
        ptrWrite8 (a + 5) 4
        writeBE16 (a + 6) op
        let mutable j = 0
        while j < 6 do
            ptrWrite8 (a + 8 + j) (ndMac nd j)
            ptrWrite8 (a + 18 + j) (if dstMacAddr = 0 then 0 else ptrRead8 (dstMacAddr + j))
            j <- j + 1
        writeBE32 (a + 14) (netIp nd)
        writeBE32 (a + 24) tip
        netTx nd h 60 0

// Ask for ip's MAC on nd (at most every 100 ms per device)
let netArpResolve (nd: int) (ip: int) =
    let now = cpuRdtsc ()
    if now - netArpAt.[nd] > netMs 100 then
        netArpAt.[nd] <- now
        netArpSend nd 1 0 ip

let netOnArp (nd: int) (f: int) =
    let a = f + 14
    let op = netRd16 (a + 6)
    let sip = netIpAt (a + 14)
    let tip = netIpAt (a + 24)
    let hi = netRd16 (a + 8)
    let lo = readBE32 (a + 10)
    if sip <> 0 then ndArpLearn nd sip hi lo
    if op = 1 && tip = netIp nd && netIp nd <> 0 then netArpSend nd 2 (a + 8) sip

// Next hop for dst: (nd <<< 32) | ip, or -1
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
let netPingT0 : int[] = Array.zeroCreate netPingMax
let netPingSent : int[] = Array.zeroCreate netPingMax   // 0 waiting for ARP, 1 sent
let netPingId = 0x4E54

let netIcmpEcho (nd: int) (ai: int) (dst: int) (typ: int) (ident: int) (seq: int) (data: int) (dlen: int) =
    let h = ndBufAlloc ()
    if h > 0 then
        let f = ndFrame h
        let l4 = 8 + dlen
        netEthTo f nd ai 0x0800
        netIpHdr f (netIp nd) dst 1 l4
        let c = f + 34
        ptrWrite8 c typ
        ptrWrite8 (c + 1) 0
        writeBE16 (c + 2) 0
        writeBE16 (c + 4) ident
        writeBE16 (c + 6) seq
        let mutable i = 0
        while i < dlen do
            ptrWrite8 (c + 8 + i) (if data = 0 then 0x40 + (i &&& 0x3F) else ptrRead8 (data + i))
            i <- i + 1
        writeBE16 (c + 2) (ipChecksum c l4)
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
        m.arg2 <- int64 ((cpuRdtsc () - netPingT0.[i]) / (if tscPerUs > 0 then tscPerUs else 1000))
        m.status <- int64 status
        netReply s h |> ignore

// Try to send ping slot i (needs the next hop's MAC)
let netPingTry (i: int) =
    let r = netRoute netPingIp.[i]
    if r >= 0 then
        let nd = r >>> 32
        let ai = netNextHopMac nd (r &&& netMask32)
        if ai >= 0 then
            netIcmpEcho nd ai netPingIp.[i] 8 netPingId netPingSeq.[i] 0 32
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
        netPingT0.[slot] <- cpuRdtsc ()
        netPingSent.[slot] <- 0
        if netRoute ip < 0 then netPingFinish slot -3 else netPingTry slot

// Tick: unsent pings retry (ARP pending), old ones time out (1 s)
let netPingTick () =
    let mutable i = 0
    while i < netPingMax do
        if netPingSess.[i] <> 0 then
            if cpuRdtsc () - netPingT0.[i] > netMs 1000 then netPingFinish i -1
            elif netPingSent.[i] = 0 then netPingTry i
        i <- i + 1

let netOnIcmp (nd: int) (f: int) =
    let ihl = (ptrRead8 (f + 14) &&& 15) * 4
    let c = f + 14 + ihl
    let total = netRd16 (f + 16)
    let typ = ptrRead8 c
    let src = netIpAt (f + 26)
    if typ = 8 then
        // echo request: answer from the device it came in on, same payload
        let ai = netNextHopMac nd src
        if ai >= 0 then
            let dlen = total - ihl - 8
            if dlen >= 0 && dlen <= 1472 then
                netIcmpEcho nd ai src 0 (netRd16 (c + 4)) (netRd16 (c + 6)) (c + 8) dlen
    if typ = 0 && netRd16 (c + 4) = netPingId then
        let seq = netRd16 (c + 6)
        let mutable i = 0
        while i < netPingMax do
            if netPingSess.[i] <> 0 && netPingIp.[i] = src && netPingSeq.[i] = seq then netPingFinish i 0
            i <- i + 1
