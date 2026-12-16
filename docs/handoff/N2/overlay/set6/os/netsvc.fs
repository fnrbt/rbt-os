[<AutoOpen>]
module NetSvc

// ============================================================================
// The network stack proc (track N2).  One native proc owns every netdev
// device (registrations, frames, link/stats events: os/netdev.fs) and the
// stack in net.fs/udp.fs/tcp.fs.  It configures each device itself as it
// appears (DHCP, or static for a VMM's vmnet link), answers ARP and ICMP echo
// for every address it holds for as long as the system runs, and serves
// apps over rings (see net.fs: NetMsg, nm* ops).
// ============================================================================

let netStatsSess : int[] = Array.zeroCreate ndMax   // session + 1 waiting for STATS
let netStatsGen0 : int[] = Array.zeroCreate ndMax
let netStatsAt : int[] = Array.zeroCreate ndMax
let netStatsOp : int[] = Array.zeroCreate ndMax     // reply op: nmStats or nmFeatures
let mutable netRxBad = 0

// ---------------------------------------------------------------- frames in
let netForMe (nd: int) (dst: int) =
    if dst = netMask32 then 1
    elif ndConfigured.[nd] = 0 then 1                 // DHCP may unicast the offer
    elif netDhcp.[nd] = 1 || netDhcp.[nd] = 2 then 1  // (also while renewing)
    elif dst = ndIp.[nd] then 1
    else 0

// Software RX checksum check for what the NIC did not verify.  1 = good.
let mutable netRxSwChecked = 0
let netRxCsumOk (h: int) (f: int) =
    let fl = ndFlags h
    let ihl = (ptrRead8 (f + 14) &&& 15) * 4
    let total = netRd16 (f + 16)
    let ipOk = if fl &&& ndfRxIpOk <> 0 then 1 elif ndFold (ndSum16 (f + 14) ihl) = 0xFFFF then 1 else 0
    let proto = ptrRead8 (f + 23)
    let l4 = f + 14 + ihl
    let l4len = total - ihl
    let mutable l4Ok = 1
    if fl &&& ndfRxL4Ok = 0 && (proto = 6 || proto = 17) && l4len >= 8 && 14 + total <= ndLen h then
        let udpNone = if proto = 17 && netRd16 (l4 + 6) = 0 then 1 else 0
        if udpNone = 0 then
            netRxSwChecked <- netRxSwChecked + 1
            let ps = netPseudo (netIpAt (f + 26)) (netIpAt (f + 30)) proto l4len
            if ndFold (ps + ndSum16 l4 l4len) <> 0xFFFF then l4Ok <- 0
    if ipOk = 1 && l4Ok = 1 && ihl >= 20 && 14 + total <= ndLen h then 1 else 0

let netOnIpv4 (nd: int) (h: int) (f: int) =
    if ndFlags h &&& (ndfRxIpBad ||| ndfRxL4Bad) <> 0 then netRxBad <- netRxBad + 1
    elif ndLen h >= 34 && netRxCsumOk h f = 0 then netRxBad <- netRxBad + 1
    elif ndLen h >= 34 && (ptrRead8 (f + 14) >>> 4) = 4 then
        let proto = ptrRead8 (f + 23)
        if netForMe nd (netIpAt (f + 30)) = 1 then
            if proto = 1 then netOnIcmp nd f
            if proto = 6 then netOnTcp nd f
            if proto = 17 then netOnUdp nd f

let netOnFrame (h: int) =
    let nd = ndDevOf h
    if nd >= 0 && nd < ndCount && ndLen h >= 14 then
        let f = ndFrame h
        let et = netRd16 (f + 12)
        if et = 0x0806 then netOnArp nd f
        if et = 0x0800 then netOnIpv4 nd h f
    bufRelease h

// ---------------------------------------------------------------- app requests
let netOnOpen (h: int) =
    if ndFlags h &&& ndfMsg <> 0 && ndAux h = nmOpen && netSessCount < netSessMax then
        let m = structAt<NetOpenMsg> (ndFrame h)
        let s = netSessCount
        netSessReq.[s] <- int m.reqRing
        netSessResp.[s] <- int m.respRing
        netSessCount <- s + 1
        putS "[NET] app session "
        putd s
        nl ()
        netReplyMsg s nmOpen s 0 0 0 0
    bufRelease h
    0

let netReqStatus (s: int) (nd: int) =
    let h = netMsgAlloc nmStatus
    if h > 0 then
        let mutable m = netMsgOf h
        m.nd <- int64 nd
        m.len <- int64 ndCount
        if ndLive nd = 1 then
            m.ip <- int64 ndIp.[nd]
            m.port <- int64 ndPrefix.[nd]
            m.arg <- int64 ndGw.[nd]
            m.arg2 <- int64 ndKind.[nd]
            m.arg3 <- int64 (if ndLinkUp.[nd] = 1 then ndLinkMbps.[nd] else 0)
            m.status <- int64 ndConfigured.[nd]
        else m.status <- -1L
        netReply s h |> ignore

let netStatsReply (nd: int) =
    let s = netStatsSess.[nd] - 1
    netStatsSess.[nd] <- 0
    let op = if netStatsOp.[nd] = nmFeatures then nmFeatures else nmStats
    let h = netMsgAlloc op
    if h > 0 && op = nmFeatures then
        let mutable m = netMsgOf h
        m.nd <- int64 nd
        m.arg <- int64 ndTsoSegs.[nd]
        m.arg2 <- int64 ndRxCsumOk.[nd]
        m.arg3 <- int64 ndFeatures.[nd]
        m.ip <- int64 ndRxHashed.[nd]
        m.port <- int64 netTsoFrames
        m.len <- int64 netRxSwChecked
        netReply s h |> ignore
    elif h > 0 then
        let mutable m = netMsgOf h
        m.nd <- int64 nd
        m.ip <- int64 ndRxFrames.[nd]
        m.port <- int64 ndTxFrames.[nd]
        m.arg <- int64 ndRxDrops.[nd]
        m.arg2 <- int64 ndIrqs.[nd]
        m.arg3 <- int64 ndLost.[nd]
        m.len <- int64 ndLinkFlaps.[nd]
        m.status <- int64 ndTxDrops.[nd]
        netReply s h |> ignore

let netReqStats (s: int) (nd: int) =
    if ndLive nd = 0 then netReplyMsg s nmStats 0 nd 0 0 -1
    else
        netStatsSess.[nd] <- s + 1
        netStatsOp.[nd] <- nmStats
        netStatsGen0.[nd] <- ndStatsGen.[nd]
        netStatsAt.[nd] <- cpuRdtsc ()
        ndControl nd ndCtlStats 0 |> ignore

// Offload features (like ethtool -K): the driver applies the mask and answers
// STATS with the mask in effect (ndFeatures); mask -1 only asks
let netReqFeatures (s: int) (nd: int) (mask: int) =
    if ndLive nd = 0 then netReplyMsg s nmFeatures 0 nd 0 0 -1
    else
        netStatsSess.[nd] <- s + 1
        netStatsOp.[nd] <- nmFeatures
        netStatsGen0.[nd] <- ndStatsGen.[nd]
        netStatsAt.[nd] <- cpuRdtsc ()
        if mask < 0 then ndControl nd ndCtlStats 0 |> ignore
        else ndControl nd ndCtlFeatures (mask &&& ndCaps.[nd]) |> ignore

let netReqRoute (s: int) (ip: int) =
    let r = netRoute ip
    let h = netMsgAlloc nmRoute
    if h > 0 then
        let mutable m = netMsgOf h
        m.ip <- int64 ip
        m.nd <- int64 (if r < 0 then -1 else r >>> 32)
        m.arg <- int64 (if r < 0 then 0 else r &&& netMask32)
        m.status <- int64 (if r < 0 then -1 else 0)
        netReply s h |> ignore

let netReqArp (s: int) (nd: int) (ip: int) =
    let h = netMsgAlloc nmArp
    if h > 0 then
        let mutable m = netMsgOf h
        m.nd <- int64 nd
        m.ip <- int64 ip
        let ai = if ndLive nd = 1 then netNextHopMac nd ip else -1
        if ai >= 0 then
            m.arg <- int64 ndArpMacHi.[ai]
            m.arg2 <- int64 ndArpMacLo.[ai]
            m.status <- 0L
        else m.status <- -1L
        netReply s h |> ignore

// One request (the buf is released here, except TCP data kept until acked)
let netReq (s: int) (h: int) (op: int) =
    let m = netMsgOf h
    netCurReq <- int m.req
    let nd = int m.nd
    let ip = int m.ip
    let port = int m.port
    let sock = int m.sock
    if op = nmStatus then netReqStatus s nd
    if op = nmStats then netReqStats s nd
    if op = nmPing then netPingStart s ip (int m.arg)
    if op = nmTcpConnect then tcOpen s ip port
    if op = nmTcpClose then tcClose s sock
    if op = nmTcpAbort then tcAbort s sock
    if op = nmRoute then netReqRoute s ip
    if op = nmArp then netReqArp s nd ip
    if op = nmFeatures then netReqFeatures s nd (int m.arg)
    netCurReq <- 0
    bufRelease h

let netOnReq (s: int) (h: int) =
    if h > 0 then
        if ndFlags h &&& ndfMsg = 0 then bufRelease h
        else
            let op = netMsgOp h
            if op = nmTcpSend then
                let c = int (netMsgOf h).sock
                if tcValid c s = 1 then tcEnqueue c h |> ignore else bufRelease h
            else netReq s h op
    0

// ---------------------------------------------------------------- timers
// Slot nd was (un)registered since we last looked: start its state afresh
let netSlotReset (nd: int) =
    netSlotSeen.[nd] <- ndSlotGen.[nd]
    netDhcp.[nd] <- 0
    netDhcpTries.[nd] <- 0
    netLinkSeen.[nd] <- 0
    netVmIdx.[nd] <- 0
    netAddrChanged.[nd] <- 0
    netOfferMask.[nd] <- 0
    netOfferGw.[nd] <- 0
    netOfferDns.[nd] <- 0
    if netStatsSess.[nd] <> 0 then netStatsReply nd
    tcDropNd nd

let netDevTick (nd: int) =
    if ndLinkUp.[nd] <> netLinkSeen.[nd] then
        netLinkSeen.[nd] <- ndLinkUp.[nd]
        netTag nd
        if ndLinkUp.[nd] = 1 then
            putS "link up mbps="
            putd ndLinkMbps.[nd]
            nl ()
            // back up after a down (reconnect, maybe another network): get the
            // lease again; the old address stays usable until the new one binds
            if netDhcp.[nd] = 3 then
                netTag nd
                putS "dhcp renew after link up\n"
                netDhcpStart nd
        else putS "link down\n"
    if netDhcp.[nd] = 0 then
        if ndKind.[nd] = ndKindVmNet then netVmLink nd
        elif ndLinkUp.[nd] = 1 then netDhcpStart nd
    netDhcpTick nd
    if netAddrChanged.[nd] = 1 then
        netAddrChanged.[nd] <- 0
        tcDropNd nd
    if netStatsSess.[nd] <> 0 then
        if ndStatsGen.[nd] <> netStatsGen0.[nd] || cpuRdtsc () - netStatsAt.[nd] > netMs 200 then netStatsReply nd

let netTick () =
    let mutable nd = 0
    while nd < ndCount do
        if ndSlotGen.[nd] <> netSlotSeen.[nd] then netSlotReset nd
        if ndGone.[nd] = 0 then netDevTick nd
        nd <- nd + 1
    netPingTick ()
    tcTick ()

// ---------------------------------------------------------------- the proc
// Everything the stack waits on: registrations, every device's EVT and RX
// ring, the OPEN ring, every session's request ring.  Built per wait in this
// proc (the closures never leave it).
// Wrap functions must be PURE (tag the value only): syncBlock re-runs the
// event's Wraps while holding schedLock, so a Wrap that wakes a proc (any
// ringTryWriteWake) deadlocks the CPU on schedLock.  Handlers run after sync.
let netTagOpen = 8
let netTagReq = 9
let netEvent () =
    let mutable e = Choose(Wrap(Recv netAppRing, fun h -> ndTag netTagOpen 0 h), ndStackEvent ())
    let mutable s = 0
    while s < netSessCount do
        let k = s
        e <- Choose(Wrap(Recv netSessReq.[k], fun h -> ndTag netTagReq k h), e)
        s <- s + 1
    e

// Drain without blocking: frames, then app requests
let netDrain () =
    let mutable n = 0
    let mutable go = 1
    while go = 1 && n < 256 do
        let b = ndStackPoll ()
        if b > 0 then
            netOnFrame b
            n <- n + 1
        else go <- 0
    let mutable s = 0
    while s < netSessCount do
        let mutable more = 1
        while more = 1 do
            let h = ringTryRead netSessReq.[s]
            if h > 0 then netOnReq s h |> ignore else more <- 0
        s <- s + 1

let netProc () =
    putS "[NET] stack up\n"
    let mutable go = 1
    while go = 1 do
        let r0 = sync (netEvent ()) (netMs 10)
        if r0 > 0 then
            let kind = (r0 >>> 40) &&& 0xFF
            if kind = netTagOpen then netOnOpen (r0 &&& 0xFFFFFFFF) |> ignore
            elif kind = netTagReq then netOnReq ((r0 >>> 32) &&& 0xFF) (r0 &&& 0xFFFFFFFF) |> ignore
            else
                let r = ndStackDispatch r0
                if r > 0 then netOnFrame r
        let mutable more = 1
        while more = 1 do
            let h = ringTryRead netAppRing
            if h > 0 then netOnOpen h |> ignore else more <- 0
        netDrain ()
        tcFlush ()
        netTick ()

// kernel.fs hook: the app ring, then the stack proc (after ndInit)
let netBoot () =
    netInit ()
    let p = spawn (fun () -> netProc ())
    putS "[NET] stack pid="
    putd p
    nl ()
