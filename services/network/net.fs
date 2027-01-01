[<AutoOpen>]
module NetStack

// ============================================================================
// The network stack (track N2): ONE native proc (netsvc.fs: netProc) owns
// every netdev device (services/network/netdev.fs) and all stack state below.  Files:
//   net.fs     helpers, per-device state, frame building, TX, ARP, ICMP,
//              the app message format
//   udp.fs     DHCP client per device, DNS A queries
//   tcp.fs     TCP connections for apps
//   netsvc.fs  app sessions, dispatch, the proc loop, netBoot
// Applications speak NetMsg over a wired pair of endpoints. OPEN has no
// payload: the request channel selects the session and the reply channel.
// No closures, no shared tables, no kernel addresses in payloads.
// ============================================================================

let netMask32 = int 0xFFFFFFFFL

// ---------------------------------------------------------------- helpers
let netRd16 (a: KPtr) = (kRd8 a 0<bytes> <<< 8) ||| kRd8 a 1<bytes>

let readBE32 (addr: KPtr) =
    (kRd8 addr 0<bytes> <<< 24) ||| (kRd8 addr 1<bytes> <<< 16) ||| (kRd8 addr 2<bytes> <<< 8) ||| kRd8 addr 3<bytes>

let writeBE32 (addr: KPtr) (v: int) =
    kWr8 addr 0<bytes> ((v >>> 24) &&& 0xFF)
    kWr8 addr 1<bytes> ((v >>> 16) &&& 0xFF)
    kWr8 addr 2<bytes> ((v >>> 8) &&& 0xFF)
    kWr8 addr 3<bytes> (v &&& 0xFF)

let writeBE16 (addr: KPtr) (v: int) =
    kWr8 addr 0<bytes> ((v >>> 8) &&& 0xFF)
    kWr8 addr 1<bytes> (v &&& 0xFF)

let netCopy (dst: KPtr) (src: KPtr) (n: int) =
    kCopy dst src (n * 1<bytes>)

let ipChecksum (addr: KPtr) (len: int) =
    let mutable sum = 0
    let mutable i = 0
    while i < len do
        let hi = kRd8 addr (i * 1<bytes>) <<< 8
        let lo = if i + 1 < len then kRd8 addr ((i + 1) * 1<bytes>) else 0
        sum <- sum + (hi ||| lo)
        i <- i + 2
    sum <- (sum &&& 0xFFFF) + (sum >>> 16)
    sum <- (sum &&& 0xFFFF) + (sum >>> 16)
    (~~~sum) &&& 0xFFFF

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
    mutable req: int64       // request id: a reply carries its request's id
}
let netMsgBytes = 88
let netMsgData = 128
let netMsgRxOff = 32    // 8-byte aligned NetMsg slot inside ndHeadroom=128 (+32..+120 < +128) for 0-copy RX
let netMaxData = 1460

let nmOpen = 1          // opens the wired session; reply nmOpen sock=session
let nmStatus = 2        // {nd} -> {nd sock=bdf ip port=prefix arg=gw arg2=kind arg3=mbps(0 down) status=configured len=devices}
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
let nmArp = 14          // {nd ip} -> {nd ip arg=mac bytes 0-1 arg2=mac bytes 2-5 status 0 / -1 asked}
let nmBufCaps = 15      // ownership audit for this session, stack and registered drivers
let nmFeatures = 16    // {nd arg=enabled cap mask (-1 query)} -> {nd arg=tsoSegs arg2=rxCsumOk
                       // arg3=enabled caps ip=rxHashed port=stack TSO frames len=stack SW RX checks status}
let nmTcpConnect6 = 17 // {ip=high64 arg=low64 port nd=scope (-1: unscoped)} -> {sock status}
let nmDns = 18         // {len + ASCII hostname} -> {ip status}, DHCP resolver only
let nmWebConnect = 19  // like nmTcpConnect with bounded, consumer-paced receive
let nmWebRead = 20     // {sock arg=number of consumed nmTcpData buffers}
let nmTcpListen = 21   // {port} -> {sock status}: bind IPv4 TCP listener
let nmTcpAccept = 22   // stack -> app {sock=listenSock arg=clientSock ip port}
// Opt-in stream (only the assigned subnet for guest sessions). Initial image then changed slots
// in nmStatus format, with status=0 for carrier down or DHCP revalidation.
// Removed slots have status=-1. The subscription lasts until endpoint close.
let nmWatch = 23
let netWebWindow = 16  // max outstanding nmTcpData grants per browser socket
let netWebStreams = 48 // concurrent web/browser streams per session
let netWebSlots = 8    // contiguous browser sessions; one outstanding lookup each

// Message bufs.  netCurReq: id of the request being served (stack proc);
// a reply made while serving it carries it, so the app can match replies to
// requests (a late reply to a timed-out request is not the answer to a new one)
[<PerProc>]
let mutable netCurReq = 0L
let netMsgAllocWithReq (op: int) (req: int64) =
    let h = ndBufAlloc ()
    if h > 0 then
        kZero (ndFrameK h) (netMsgBytes * 1<bytes>)
        ndSetFlags h ndfMsg
        ndSetAux h op
        ndSetLen h netMsgBytes
        let mutable m = overlay<NetMsg> (ndFrameK h)
        m.op <- int64 op
        m.req <- req
    h

let netMsgAlloc (op: int) = netMsgAllocWithReq op netCurReq

let netMsgOf (h: int) = overlay<NetMsg> (ndFrameK h)
let netMsgOp (h: int) = int (overlay<NetMsg> (ndFrameK h)).op
let netData (h: int) =
    let o = ndDataOff h
    if o > 0 then kAdd (bufAddrPtr h) (o * 1<bytes>)
    else kAdd (bufAddrPtr h) ((ndHeadroom + netMsgData) * 1<bytes>)

// ---------------------------------------------------------------- app port
type NetEndpoint = private { request: SendEndpoint; response: RecvEndpoint }
type NetSession = { receive: RecvEndpoint; reply: SendEndpoint; subnet: int; web: bool }

let netEndpointCreate reqCapacity replyCapacity subnet =
    let struct (reqCtl, reqTx, reqRx) = endpointCreate reqCapacity
    let struct (rspCtl, rspTx, rspRx) = endpointCreate replyCapacity
    struct (reqCtl, rspCtl, { request = reqTx; response = rspRx },
            { receive = reqRx; reply = rspTx; subnet = subnet; web = false })

let netEndpointValid (app: NetEndpoint) = int64 app.request <> 0L && int64 app.response <> 0L

// Composer cleanup for an unopened app connection that will not be handed off.
let netCloseEndpoint (app: NetEndpoint) =
    endpointCloseSend app.request |> ignore
    endpointCloseRecv app.response |> ignore

let netMoveEndpoint (app: NetEndpoint) identity keepTransfer =
    { request = endpointMoveSend app.request identity keepTransfer
      response = endpointMoveRecv app.response identity keepTransfer }

// The desktop keeps the factory. For each new browser it binds the client
// halves irrevocably to that child and introduces the complementary pair to
// netsvc. The carrier authenticates both rings; no caller-selected reply ID.
type WebFactory = private WebFactory of SendEndpoint
let netWebFactoryCreate () =
    let struct (_, tx, rx) = endpointCreate 64
    struct (WebFactory tx, rx)
let netWebFactoryValid (WebFactory tx) = int64 tx <> 0L
let netMoveWebFactory (WebFactory tx) child keepTransfer =
    WebFactory (endpointMoveSend tx child keepTransfer)

let netWebDelegate (WebFactory tx) child =
    let struct (req, rsp, app, service) = netEndpointCreate 64 128 -1
    let moved = netMoveEndpoint app child false
    if netEndpointValid moved && endpointIntroduce tx 1 0 service.reply service.receive then moved
    else
        endpointRevoke req |> ignore
        endpointRevoke rsp |> ignore
        { request = 0L<sendendpoint>; response = 0L<recvendpoint> }

/// Delegate a live `Net/1` endpoint to `child` together with an idempotent
/// kernel revocation closure (`endpointRevoke req; endpointRevoke rsp`) so
/// `RootAppHost` / `CapInspector` can sever live `Net/1` access immediately.
let netWebDelegateRevocable (WebFactory tx) child : struct (NetEndpoint * (unit -> unit)) =
    let struct (req, rsp, app, service) = netEndpointCreate 64 128 -1
    let moved = netMoveEndpoint app child false
    if netEndpointValid moved && endpointIntroduce tx 1 0 service.reply service.receive then
        let mutable revoked = false
        let revoke () =
            if not revoked then
                revoked <- true
                endpointRevoke req |> ignore
                endpointRevoke rsp |> ignore
        struct (moved, revoke)
    else
        endpointRevoke req |> ignore
        endpointRevoke rsp |> ignore
        struct ({ request = 0L<sendendpoint>; response = 0L<recvendpoint> }, fun () -> ())

let netSpawn name heap stack app ([<HeapEntry>] entry: NetEndpoint -> unit) =
    spawnWithEndpointWiring name 0 heap stack (fun child ->
        let moved = netMoveEndpoint app child false
        if netEndpointValid moved then Some moved else None) entry
    |> procIdentityPid

let netSend (app: NetEndpoint) h = ndSendBuf app.request h
let netRequestRoom (app: NetEndpoint) = endpointSendRoom app.request
let netRequestWritable (app: NetEndpoint) = EndpointWritable(app.request, 1)

// Only a successful publication transfers the grant. A single writer owns
// this endpoint, so a failed send with space is not queue back-pressure.
let netSendUntil (app: NetEndpoint) h deadline =
    let room = netRequestRoom app
    if room > 0 then netSend app h
    elif room = 0 && syncUntil (netRequestWritable app) deadline = 1 then netSend app h
    else 0

let netRecvEvent (app: NetEndpoint) = endpointRecvEvent app.response
let netReadableEvent (app: NetEndpoint) = EndpointReadable app.response
let netTake (app: NetEndpoint) h =
    if h <= 0 then 0 else bufTakeFrom h (endpointSenderForRecv app.response)

let netTryRecv (app: NetEndpoint) =
    let h = endpointTryRecv app.response
    if netTake app h = 1 then h else 0

let netOpen app =
    let h = netMsgAlloc nmOpen
    if h <= 0 then 0
    elif netSend app h = 1 then 1
    else
        bufRelease h
        0

// ---------------------------------------------------------------- device state
// (stack proc only)
[<PerProc>]
let netDhcp : int[] = Array.zeroCreate ndMax       // 0 idle, 1 discovering, 2 requesting, 3 bound, 4 static
[<PerProc>]
let netXid : int[] = Array.zeroCreate ndMax
[<PerProc>]
let netOffer : int[] = Array.zeroCreate ndMax
[<PerProc>]
let netServer : int[] = Array.zeroCreate ndMax
[<PerProc>]
let netOfferMask : int[] = Array.zeroCreate ndMax
[<PerProc>]
let netOfferGw : int[] = Array.zeroCreate ndMax
[<PerProc>]
let netOfferDns : int[] = Array.zeroCreate ndMax
[<PerProc>]
let netDhcpAt : int64<us>[] = Array.zeroCreate ndMax // time of the next (re)send
[<PerProc>]
let netDhcpTries : int[] = Array.zeroCreate ndMax
[<PerProc>]
let netLinkSeen : int[] = Array.zeroCreate ndMax
[<PerProc>]
let netFlapsSeen : int[] = Array.zeroCreate ndMax
[<PerProc>]
let netArpAt : int64<us>[] = Array.zeroCreate ndMax // last ARP request time
[<PerProc>]
let netSlotSeen : int[] = Array.zeroCreate ndMax   // ndSlotGen last seen
[<PerProc>]
let netAddrChanged : int[] = Array.zeroCreate ndMax // DHCP bound a new address: end its TCP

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
        kWr8 f (i * 1<bytes>) (if kIsNull dstMac then 0xFF else kRd8 dstMac (i * 1<bytes>))
        kWr8 f ((6 + i) * 1<bytes>) (ndMac nd i)
        i <- i + 1
    writeBE16 (kAdd f 12<bytes>) ethType

// Ethernet header to a packed 48-bit link address.
let netEthMac (f: KPtr) (nd: int) (mac: int64) (ethType: int) =
    let hi = int (mac >>> 32)
    let lo = int mac
    kWr8 f 0<bytes> ((hi >>> 8) &&& 0xFF)
    kWr8 f 1<bytes> (hi &&& 0xFF)
    kWr8 f 2<bytes> ((lo >>> 24) &&& 0xFF)
    kWr8 f 3<bytes> ((lo >>> 16) &&& 0xFF)
    kWr8 f 4<bytes> ((lo >>> 8) &&& 0xFF)
    kWr8 f 5<bytes> (lo &&& 0xFF)
    let mutable i = 0
    while i < 6 do
        kWr8 f ((6 + i) * 1<bytes>) (ndMac nd i)
        i <- i + 1
    writeBE16 (kAdd f 12<bytes>) ethType

let netMacAt (a: KPtr) = (int64 (netRd16 a) <<< 32) ||| u32ToI64 (readBE32 (kAdd a 2<bytes>))

let netEthTo (f: KPtr) (nd: int) (ai: int) (ethType: int) =
    netEthMac f nd ((int64 ndArpMacHi.[ai] <<< 32) ||| u32ToI64 ndArpMacLo.[ai]) ethType

[<PerProc>]
let mutable netIpId = 1

// IPv4 header at f+14 (checksum filled by the transmit path).
let netIpHdrId (f: KPtr) (src: int) (dst: int) (proto: int) (l4len: int) (id: int) =
    let ip = kAdd f 14<bytes>
    kWr8 ip 0<bytes> 0x45
    kWr8 ip 1<bytes> 0
    writeBE16 (kAdd ip 2<bytes>) (20 + l4len)
    writeBE16 (kAdd ip 4<bytes>) id
    writeBE16 (kAdd ip 6<bytes>) 0x4000
    kWr8 ip 8<bytes> 64
    kWr8 ip 9<bytes> proto
    writeBE16 (kAdd ip 10<bytes>) 0
    writeBE32 (kAdd ip 12<bytes>) src
    writeBE32 (kAdd ip 16<bytes>) dst

let netIpHdr (f: KPtr) (src: int) (dst: int) (proto: int) (l4len: int) =
    netIpHdrId f src dst proto l4len netIpId
    netIpId <- (netIpId + 1) &&& 0xFFFF

// Pseudo-header sum (folded, not inverted): the L4 checksum field starts as it
let netPseudo (src: int) (dst: int) (proto: int) (l4len: int) =
    let mutable s = ((src >>> 16) &&& 0xFFFF) + (src &&& 0xFFFF) + ((dst >>> 16) &&& 0xFFFF) + (dst &&& 0xFFFF) + proto + l4len
    s <- (s &&& 0xFFFF) + (s >>> 16)
    s <- (s &&& 0xFFFF) + (s >>> 16)
    s

[<PerProc>]
let mutable netTxDrops = 0
[<PerProc>]
let netTsoFrames : int[] = Array.zeroCreate ndMax
let netTsoOk (nd: int) =
    let need = ndCapTso4 ||| ndCapTxIpCsum ||| ndCapTxL4Csum
    (ndFeatures.[nd] &&& ndCaps.[nd] &&& need) = need

// Send a built frame: flags = ndfTx* checksum requests.  Devices without the
// offload get the checksums done here.
let netTxFrame (nd: int) (h: int) (len: int) (flags: int) =
    ndSetLen h len
    ndSetFlags h flags
    // offloads in effect (ndCtlFeatures may have turned some off)
    let fe = ndFeatures.[nd] &&& ndCaps.[nd]
    let need = (if flags &&& ndfTxIpCsum <> 0 && fe &&& ndCapTxIpCsum = 0 then 1 else 0) +
               (if flags &&& ndfTxL4Csum <> 0 && fe &&& ndCapTxL4Csum = 0 then 1 else 0)
    if need > 0 then ndSwCsum h
    ndSend nd h

let netTx (nd: int) (h: int) (len: int) (flags: int) =
    if netTxFrame nd h len flags = 0 then netTxDrops <- netTxDrops + 1

// ---------------------------------------------------------------- ARP
let netArpSend (nd: int) (op: int) (dstMacAddr: KPtr) (tip: int) =
    let h = ndBufAlloc ()
    if h > 0 then
        let f = ndFrameK h
        kZero f 64<bytes>
        netEth f nd dstMacAddr 0x0806
        let a = kAdd f 14<bytes>
        writeBE16 a 1
        writeBE16 (kAdd a 2<bytes>) 0x0800
        kWr8 a 4<bytes> 6
        kWr8 a 5<bytes> 4
        writeBE16 (kAdd a 6<bytes>) op
        let mutable j = 0
        while j < 6 do
            kWr8 a ((8 + j) * 1<bytes>) (ndMac nd j)
            kWr8 a ((18 + j) * 1<bytes>) (if kIsNull dstMacAddr then 0 else kRd8 dstMacAddr (j * 1<bytes>))
            j <- j + 1
        writeBE32 (kAdd a 14<bytes>) (netIp nd)
        writeBE32 (kAdd a 24<bytes>) tip
        netTx nd h 60 0

// Ask for ip's MAC on nd (at most every 100 ms per device)
let netArpRetry nd = netArpAt.[nd] + 100000L<us>
let netArpResolve (nd: int) (ip: int) =
    let now = nowUs ()
    if now >= netArpRetry nd then
        netArpAt.[nd] <- now
        netArpSend nd 1 kptrNull ip

let netOnArp (nd: int) (f: KPtr) =
    let a = kAdd f 14<bytes>
    let htype = netRd16 a
    let ptype = netRd16 (kAdd a 2<bytes>)
    let hlen = kRd8 a 4<bytes>
    let plen = kRd8 a 5<bytes>
    if htype = 1 && ptype = 0x0800 && hlen = 6 && plen = 4 then
        let op = netRd16 (kAdd a 6<bytes>)
        let sip = netIpAt (kAdd a 14<bytes>)
        let tip = netIpAt (kAdd a 24<bytes>)
        let hi = netRd16 (kAdd a 8<bytes>)
        let lo = readBE32 (kAdd a 10<bytes>)
        // Verify ARP sender hardware address matches Ethernet source MAC.
        let ethHi = netRd16 (kAdd f 6<bytes>)
        let ethLo = readBE32 (kAdd f 8<bytes>)
        let firstOctet = (sip >>> 24) &&& 0xFF
        let badSrc =
            sip = 0 || sip = -1 || firstOctet = 0 || firstOctet = 127 || firstOctet >= 224 ||
            (netIp nd <> 0 && sip = netIp nd)
        if hi = ethHi && lo = ethLo && not badSrc && (op = 1 || op = 2) then
            ndArpLearn nd sip hi lo
            if op = 1 && tip = netIp nd && netIp nd <> 0 then netArpSend nd 2 (kAdd a 8<bytes>) sip

// Next hop for dst: (nd <<< 32) | ip, or -1
let netRoute (dst: int) = ndRoute64 dst

// ARP entry for the next hop of dst on nd, or -1 (a request goes out)
let netNextHopMac (nd: int) (hop: int) =
    let ai = ndArpFind nd hop
    if ai < 0 then netArpResolve nd hop
    ai

// ---------------------------------------------------------------- ICMP
let netPingMax = 16
[<PerProc>]
let netPingSess : int[] = Array.zeroCreate netPingMax   // session + 1, 0 = free
[<PerProc>]
let private netPingIp : int[] = Array.zeroCreate netPingMax
[<PerProc>]
let private netPingReq : int64[] = Array.zeroCreate netPingMax
[<PerProc>]
let private netPingSeq : int[] = Array.zeroCreate netPingMax
[<PerProc>]
let private netPingWire : int[] = Array.zeroCreate netPingMax
[<PerProc>]
let private netPingT0 : int64<us>[] = Array.zeroCreate netPingMax
[<PerProc>]
let private netPingRoute : int64[] = Array.zeroCreate netPingMax
[<PerProc>]
let private netPingGen : int[] = Array.zeroCreate netPingMax
[<PerProc>]
let private netPingSent : bool[] = Array.zeroCreate netPingMax
[<PerProc>]
let mutable private netPingNext = 0x4E540000

let netIcmpEcho (nd: int) (ai: int) (dst: int) (typ: int) (ident: int) (seq: int) (data: KPtr) (dlen: int) =
    let h = ndBufAlloc ()
    if h > 0 then
        let f = ndFrameK h
        let l4 = 8 + dlen
        netEthTo f nd ai 0x0800
        netIpHdr f (netIp nd) dst 1 l4
        let c = kAdd f 34<bytes>
        kWr8 c 0<bytes> typ
        kWr8 c 1<bytes> 0
        writeBE16 (kAdd c 2<bytes>) 0
        writeBE16 (kAdd c 4<bytes>) ident
        writeBE16 (kAdd c 6<bytes>) seq
        let mutable i = 0
        while i < dlen do
            kWr8 c ((8 + i) * 1<bytes>) (if kIsNull data then 0x40 + (i &&& 0x3F) else kRd8 data (i * 1<bytes>))
            i <- i + 1
        writeBE16 (kAdd c 2<bytes>) (ipChecksum c l4)
        netTx nd h (14 + 20 + l4) ndfTxIpCsum

// ---------------------------------------------------------------- sessions
// This adapter is installed only in the stack proc's heap from its spawn
// root, for IPv4 ping and TCP replies. No client reads these module slots.
[<PerProc>]
let mutable private netReplies : NetSession[] = [||]

let netInstallReplies (sessions: NetSession[]) = netReplies <- sessions
let netReplyPort s = netReplies.[s].reply

// Reply buf h to session s (released if the app's ring is full).  1 = sent.
let netReply (s: int) (h: int) =
    if s >= 0 && s < netReplies.Length && ndSendBuf netReplies.[s].reply h = 1 then 1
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
    let h = netMsgAllocWithReq nmPing netPingReq.[i]
    if h > 0 then
        let mutable m = netMsgOf h
        m.ip <- int64 netPingIp.[i]
        m.arg <- int64 netPingSeq.[i]
        m.arg2 <- int64 (nowUs () - netPingT0.[i])
        m.status <- int64 status
        netReply s h |> ignore

// Try to send ping slot i (needs the next hop's MAC)
let netPingTry (i: int) =
    let r = netPingRoute.[i]
    let nd = int (r >>> 32)
    if ndLive nd = 0 || ndSlotGen.[nd] <> netPingGen.[i] then netPingFinish i -3
    else
        let ai = netNextHopMac nd (int r)
        if ai >= 0 then
            let token = netPingWire.[i]
            netIcmpEcho nd ai netPingIp.[i] 8 ((token >>> 16) &&& 0xFFFF) (token &&& 0xFFFF) kptrNull 32
            netPingSent.[i] <- true

let netPingStart (s: int) (ip: int) (seq: int) (req: int64) =
    let mutable slot = -1
    let mutable i = 0
    while i < netPingMax do
        if slot < 0 && netPingSess.[i] = 0 then slot <- i
        i <- i + 1
    if slot < 0 then netReplyMsg s nmPing 0 0 ip 0 -2
    else
        netPingNext <- netPingNext + 1
        netPingSess.[slot] <- s + 1
        netPingIp.[slot] <- ip
        netPingReq.[slot] <- req
        netPingSeq.[slot] <- seq
        netPingWire.[slot] <- netPingNext
        netPingT0.[slot] <- nowUs ()
        netPingSent.[slot] <- false
        let route = netRoute ip
        if route < 0L then netPingFinish slot -3
        else
            netPingRoute.[slot] <- route
            netPingGen.[slot] <- ndSlotGen.[int (route >>> 32)]
            netPingTry slot

// ARP arrivals can unblock a ping before its next ARP retransmission.
let netPingAdvance now =
    let mutable due = deadlineNever
    for i = 0 to netPingMax - 1 do
        if netPingSess.[i] <> 0 then
            let expires = netPingT0.[i] + 1000000L<us>
            if now >= expires then netPingFinish i -1
            else
                if not netPingSent.[i] then netPingTry i
                if netPingSess.[i] <> 0 then
                    due <- deadlineEarliest due (deadlineAtUs expires)
                    if not netPingSent.[i] then
                        let nd = int (netPingRoute.[i] >>> 32)
                        due <- deadlineEarliest due (deadlineAtUs (netArpRetry nd))
    due

let netOnIcmp (nd: int) (f: KPtr) =
    let ihl = (kRd8 f 14<bytes> &&& 15) * 4
    let c = kAdd f ((14 + ihl) * 1<bytes>)
    let total = netRd16 (kAdd f 16<bytes>)
    let typ = kRd8 c 0<bytes>
    let src = netIpAt (kAdd f 26<bytes>)
    if typ = 8 then
        // echo request: answer from the device it came in on, same payload
        let ai = netNextHopMac nd src
        if ai >= 0 then
            let dlen = total - ihl - 8
            if dlen >= 0 && dlen <= 1472 then
                netIcmpEcho nd ai src 0 (netRd16 (kAdd c 4<bytes>)) (netRd16 (kAdd c 6<bytes>)) (kAdd c 8<bytes>) dlen
    if typ = 0 then
        let token = readBE32 (kAdd c 4<bytes>)
        let mutable i = 0
        let mutable matched = false
        while i < netPingMax && not matched do
            if netPingSess.[i] <> 0 && netPingSent.[i] && int (netPingRoute.[i] >>> 32) = nd &&
               netPingGen.[i] = ndSlotGen.[nd] && netPingIp.[i] = src && netPingWire.[i] = token then
                netPingFinish i 0
                matched <- true
            i <- i + 1
