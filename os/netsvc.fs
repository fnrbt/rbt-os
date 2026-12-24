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

[<PerProc>]
let netStatsSess : int[] = Array.zeroCreate ndMax   // session + 1 waiting for STATS
[<PerProc>]
let netStatsGen0 : int[] = Array.zeroCreate ndMax
[<PerProc>]
let netStatsAt : int64<us>[] = Array.zeroCreate ndMax
[<PerProc>]
let netStatsOp : int[] = Array.zeroCreate ndMax
[<PerProc>]
let netStatsReq : int64[] = Array.zeroCreate ndMax
[<PerProc>]
let netStatsMask : int[] = Array.zeroCreate ndMax
[<PerProc>]
let mutable netRxBad = 0

// Opt-in, fixed-capacity IPv4 masquerade. Each slot owns a port outside the
// native TCP client's range (49152..65000). State belongs only to this proc;
// the driver receives the same buffer grant after the headers are rewritten.
let private natBase = 40000
let private natCount = 64
[<PerProc>]
let private natGuest : int[] = Array.zeroCreate natCount
[<PerProc>]
let private natUplink : int[] = Array.zeroCreate natCount
[<PerProc>]
let private natOuter : int[] = Array.zeroCreate natCount
[<PerProc>]
let private natRemote : int[] = Array.zeroCreate natCount
[<PerProc>]
let private natLocalPort : int[] = Array.zeroCreate natCount
[<PerProc>]
let private natRemotePort : int[] = Array.zeroCreate natCount
[<PerProc>]
let private natProto : int[] = Array.zeroCreate natCount
[<PerProc>]
let private natUntil : int64<us>[] = Array.zeroCreate natCount
[<PerProc>]
let mutable private natNext = 0

let private netEgressUplink nd =
    match ndRouting.[nd] with
    | NdForwardUplink ->
        ndLive nd = 1 && ndLinkUp.[nd] = 1 && netSlotSeen.[nd] = ndSlotGen.[nd] &&
        netDhcp.[nd] = 3
    | _ -> false

let private natFlush nd =
    for i = 0 to natCount - 1 do
        if natGuest.[i] = nd || natUplink.[i] = nd then natUntil.[i] <- 0L<us>

let private natFind guest uplink dst sport dport proto now =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < natCount do
        if natUntil.[i] > now && natGuest.[i] = guest && natUplink.[i] = uplink &&
           natOuter.[i] = ndIp.[uplink] && natRemote.[i] = dst && natLocalPort.[i] = sport &&
           natRemotePort.[i] = dport && natProto.[i] = proto then found <- i
        i <- i + 1
    found

let private natOpen guest uplink dst sport dport proto now =
    let mutable i = 0
    let mutable slot = -1
    while slot < 0 && i < natCount do
        let at = (natNext + i) % natCount
        if natUntil.[at] <= now then slot <- at
        i <- i + 1
    if slot >= 0 then
        natNext <- (slot + 1) % natCount
        natGuest.[slot] <- guest
        natUplink.[slot] <- uplink
        natOuter.[slot] <- ndIp.[uplink]
        natRemote.[slot] <- dst
        natLocalPort.[slot] <- sport
        natRemotePort.[slot] <- dport
        natProto.[slot] <- proto
    slot

let private natForward (h: int) (f: KPtr) (nd: int) (ai: int) (slot: int) (outbound: bool) (now: int64<us>) =
    let total = netRd16 (kAdd f 16<bytes>)
    let l4 = kAdd f 34<bytes> // IPv4 options are not forwarded
    let proto = natProto.[slot]
    let src = if outbound then natOuter.[slot] else natRemote.[slot]
    let dst = if outbound then natRemote.[slot] else ndIp.[nd] + 1
    let tcpFlags = if proto = 6 then kRd8 l4 13<bytes> else 0
    natUntil.[slot] <- now + (if proto = 17 || tcpFlags &&& 4 <> 0 then 10000000L<us> else 120000000L<us>)
    netEthTo f nd ai 0x0800
    kWr8 f 22<bytes> (kRd8 f 22<bytes> - 1)
    writeBE32 (kAdd f 26<bytes>) src
    writeBE32 (kAdd f 30<bytes>) dst
    if outbound then writeBE16 l4 (natBase + slot)
    else writeBE16 (kAdd l4 2<bytes>) natLocalPort.[slot]
    writeBE16 (kAdd l4 (if proto = 6 then 16<bytes> else 6<bytes>)) (netPseudo src dst proto (total - 20))
    netTx nd h (14 + total) (ndfTxIpCsum ||| ndfTxL4Csum)
    true

let private natOnIpv4 (nd: int) (h: int) (f: KPtr) (proto: int) (src: int) (dst: int) =
    if (proto <> 6 && proto <> 17) || kRd8 f 14<bytes> <> 0x45 || kRd8 f 22<bytes> <= 1 ||
       ndLinkUp.[nd] = 0 || netSlotSeen.[nd] <> ndSlotGen.[nd] then false
    else
        let u = kAdd f 34<bytes>
        let sport = netRd16 u
        let dport = netRd16 (kAdd u 2<bytes>)
        match ndRouting.[nd] with
        | NdForwardGuest grant when src = ndVmHostIp ndSubnet.[nd] + 1 && sport <> 0 &&
              ((proto = 6 && dst = grant.Address && dport = grant.Port) ||
               (proto = 17 && grant.Dns <> 0 && dst = grant.Dns && dport = 53)) ->
            let r = netRoute dst
            let uplink = int (r >>> 32)
            if r < 0L || not (netEgressUplink uplink) || ndOwner dst >= 0 ||
               netRd16 (kAdd f 16<bytes>) > ndMtu.[uplink] then false
            else
                let ai = netNextHopMac uplink (int (r &&& 0xFFFFFFFFL))
                if ai < 0 then false // TCP/DNS retransmit after ARP completes
                else
                    let now = nowUs ()
                    let old = natFind nd uplink dst sport dport proto now
                    let slot =
                        if old >= 0 then old
                        elif proto = 17 || kRd8 u 13<bytes> &&& 0x17 = 2 then natOpen nd uplink dst sport dport proto now
                        else -1
                    if slot < 0 then false
                    else
                        // Identity already checked by the scoped virtio worker.
                        if old < 0 then ndArpLearn nd src (netRd16 (kAdd f 6<bytes>)) (readBE32 (kAdd f 8<bytes>))
                        natForward h f uplink ai slot true now
        | NdForwardUplink when dst = ndIp.[nd] && dport >= natBase && dport < natBase + natCount &&
                               netEgressUplink nd ->
            let now = nowUs ()
            let slot = dport - natBase
            let guest = natGuest.[slot]
            if natUntil.[slot] <= now || natUplink.[slot] <> nd || natOuter.[slot] <> dst ||
               natRemote.[slot] <> src || natRemotePort.[slot] <> sport || natProto.[slot] <> proto ||
               ndLive guest = 0 || ndLinkUp.[guest] = 0 || netSlotSeen.[guest] <> ndSlotGen.[guest] then false
            else
                let ai = netNextHopMac guest (ndIp.[guest] + 1)
                if ai < 0 then false else natForward h f guest ai slot false now
        | _ -> false

// ---------------------------------------------------------------- frames in
let netForMe (nd: int) (dst: int) =
    if ndSubnet.[nd] >= 0 then if dst = ndVmHostIp ndSubnet.[nd] then 1 else 0
    elif dst = netMask32 then 1
    elif ndConfigured.[nd] = 0 then 1                 // DHCP may unicast the offer
    elif netDhcp.[nd] = 1 || netDhcp.[nd] = 2 then 1  // (also while renewing)
    elif dst = ndIp.[nd] then 1
    else 0

// Software RX checksum check for what the NIC did not verify.  1 = good.
[<PerProc>]
let netRxSwChecked : int[] = Array.zeroCreate ndMax
let netRxCsumOk (nd: int) (h: int) (f: KPtr) =
    let ver = kRd8 f 14<bytes>
    let ihl = (ver &&& 15) * 4
    let total = netRd16 (kAdd f 16<bytes>)
    let l4len = total - ihl
    let proto = kRd8 f 23<bytes>
    if ver >>> 4 <> 4 || ihl < 20 || l4len < 0 || 14 + total > ndLen h ||
       netRd16 (kAdd f 20<bytes>) &&& 0x3FFF <> 0 then 0 // no IPv4 reassembly
    else
        let l4 = kAdd f ((14 + ihl) * 1<bytes>)
        let geometry =
            if proto = 6 then
                if l4len < 20 then false
                else
                    let header = (kRd8 l4 12<bytes> >>> 4) * 4
                    header >= 20 && header <= l4len
            elif proto = 17 then l4len >= 8 && netRd16 (kAdd l4 4<bytes>) = l4len
            elif proto = 1 then l4len >= 8
            else true
        let fl = ndFlags h
        if not geometry || (fl &&& ndfRxIpOk = 0 && ndFold (ndSum16K (kAdd f 14<bytes>) (ihl * 1<bytes>)) <> 0xFFFF) then 0
        elif fl &&& ndfRxL4Ok <> 0 || (proto <> 6 && proto <> 17) ||
             (proto = 17 && netRd16 (kAdd l4 6<bytes>) = 0) then 1
        else
            netRxSwChecked.[nd] <- netRxSwChecked.[nd] + 1
            let ps = netPseudo (netIpAt (kAdd f 26<bytes>)) (netIpAt (kAdd f 30<bytes>)) proto l4len
            if ndFold (ps + ndSum16K l4 (l4len * 1<bytes>)) = 0xFFFF then 1 else 0

// True iff the incoming buffer has been transferred to another device.
let private netOnIpv4 egress tcp (nd: int) (h: int) (f: KPtr) =
    if ndLen h < 34 || ndFlags h &&& (ndfRxIpBad ||| ndfRxL4Bad) <> 0 || netRxCsumOk nd h f = 0 then
        netRxBad <- netRxBad + 1
        false
    else
        let proto = kRd8 f 23<bytes>
        let src = netIpAt (kAdd f 26<bytes>)
        let dst = netIpAt (kAdd f 30<bytes>)
        if egress && natOnIpv4 nd h f proto src dst then true
        else
            if proto = 17 && ndSubnet.[nd] >= 0 then
                match ndRouting.[nd] with
                | NdForwardGuest grant when netDhcp.[nd] = 4 && (dst = netMask32 || dst = ndIp.[nd]) ->
                    netOnGuestDhcp nd f grant.Dns
                | _ -> ()
            elif netForMe nd dst = 1 then
                if proto = 1 then netOnIcmp nd f
                if proto = 6 && netSlotSeen.[nd] = ndSlotGen.[nd] then
                    let ihl = (kRd8 f 14<bytes> &&& 15) * 4
                    let total = netRd16 (kAdd f 16<bytes>)
                    tcOnIp tcp nd h (ip4Address src) (ip4Address dst) (14 + ihl) (total - ihl)
                if proto = 17 then netOnUdp nd f
            false

let private netOnIpv6 ip6 tcp nd h f =
    if ndLen h >= 54 && kRd8 f 14<bytes> >>> 4 = 6 && netSlotSeen.[nd] = ndSlotGen.[nd] then
        let len = netRd16 (kAdd f 18<bytes>)
        let proto = kRd8 f 20<bytes>
        if (proto = 6 || proto = 58) && len <= ndLen h - 54 then
            let l4 = kAdd f 54<bytes>
            if ip6Checksum f l4 proto len = 0 then
                let src = ip6Read (kAdd f 22<bytes>)
                let dst = ip6Read (kAdd f 38<bytes>)
                if proto = 58 then ip6OnNd ip6 nd f l4 len src dst
                elif ip6Owns ip6 nd dst then tcOnIp tcp nd h src dst 54 len
            else netRxBad <- netRxBad + 1

let netOnFrame egress ip6 tcp (h: int) =
    let nd = ndDevOf h
    let mutable forwarded = false
    if nd >= 0 && nd < ndCount && ndLen h >= 14 then
        let f = ndFrameK h
        let et = netRd16 (kAdd f 12<bytes>)
        if et = 0x0806 && ndLen h >= 42 then netOnArp nd f
        if et = 0x0800 then forwarded <- netOnIpv4 egress tcp nd h f
        if et = 0x86DD && ndSubnet.[nd] < 0 then netOnIpv6 ip6 tcp nd h f
    if not forwarded then bufRelease h

// ---------------------------------------------------------------- app requests

let netReqStatus (s: int) (nd: int) =
    let h = netMsgAlloc nmStatus
    if h > 0 then
        let mutable m = netMsgOf h
        m.nd <- int64 nd
        m.len <- int64 ndCount
        if ndLive nd = 1 then
            m.sock <- int64 ndBdf.[nd]
            m.ip <- int64 ndIp.[nd]
            m.port <- int64 ndPrefix.[nd]
            m.arg <- int64 ndGw.[nd]
            m.arg2 <- int64 ndKind.[nd]
            m.arg3 <- int64 (if ndLinkUp.[nd] = 1 then ndLinkMbps.[nd] else 0)
            m.status <- int64 ndConfigured.[nd]
        else m.status <- -1L
        netReply s h |> ignore

let netStatsReply (nd: int) (status: int) =
    let s = netStatsSess.[nd] - 1
    let op = netStatsOp.[nd]
    netStatsSess.[nd] <- 0
    let h = netMsgAllocWithReq op netStatsReq.[nd]
    if h > 0 then
        let mutable m = netMsgOf h
        m.nd <- int64 nd
        m.status <- int64 status
        if status = 0 && op = nmFeatures then
            m.ip <- int64 ndRxHashed.[nd]
            m.port <- int64 netTsoFrames.[nd]
            m.arg <- int64 ndTsoSegs.[nd]
            m.arg2 <- int64 ndRxCsumOk.[nd]
            m.arg3 <- int64 ndFeatures.[nd]
            m.len <- int64 netRxSwChecked.[nd]
        elif status = 0 then
            m.ip <- int64 ndRxFrames.[nd]
            m.port <- int64 ndTxFrames.[nd]
            m.arg <- int64 ndRxDrops.[nd]
            m.arg2 <- int64 ndIrqs.[nd]
            m.arg3 <- int64 ndLost.[nd]
            m.len <- int64 ndLinkFlaps.[nd]
            m.status <- int64 ndTxDrops.[nd]
        netReply s h |> ignore

// One device STATS exchange is outstanding at a time. The driver's reply
// confirms the features actually in effect, not just the mask we sent.
let netReqStats (s: int) (nd: int) (op: int) (mask: int) =
    if ndLive nd = 0 || mask < -1 then netReplyMsg s op 0 nd 0 0 -1
    elif netStatsSess.[nd] <> 0 then netReplyMsg s op 0 nd 0 0 -2
    else
        let want = if mask >= 0 then mask &&& ndCaps.[nd] else -1
        let ctl = if want >= 0 && ndCaps.[nd] <> 0 then ndCtlFeatures else ndCtlStats
        if ndControl nd ctl (if want < 0 then 0 else want) = 0 then netReplyMsg s op 0 nd 0 0 -2
        else
            netStatsSess.[nd] <- s + 1
            netStatsOp.[nd] <- op
            netStatsReq.[nd] <- netCurReq
            netStatsMask.[nd] <- want
            netStatsGen0.[nd] <- ndStatsGen.[nd]
            netStatsAt.[nd] <- nowUs ()

let netReqRoute (s: int) (ip: int) =
    let r = netRoute ip
    let h = netMsgAlloc nmRoute
    if h > 0 then
        let mutable m = netMsgOf h
        m.ip <- int64 ip
        m.nd <- if r < 0L then -1L else r >>> 32
        m.arg <- if r < 0L then 0L else r &&& 0xFFFFFFFFL
        m.status <- if r < 0L then -1L else 0L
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

// Inspect live owners by spawn serial, not pid, so pid reuse cannot make a
// missing reader look like a clean driver.
let netCapPid (serial: int) =
    let mutable p = 1
    while p < maxProcs && ipcSerialOfPid p <> serial do p <- p + 1
    if serial <= 0 || p >= maxProcs then 0 else p

let netCapBad (serial: int) =
    let p = netCapPid serial
    if p = 0 || ipcCapStrictOf p <> 1 ||
       ipcCapImplicitOf p <> 0 || ipcCapDeniedOf p <> 0 then 1 else 0

let private netSessionDevice (session: NetSession) nd =
    session.subnet < 0 || (ndLive nd = 1 && ndSubnet.[nd] = session.subnet)

let private netSessionPeer (session: NetSession) ip =
    if session.subnet < 0 then true
    elif ip <> ndVmHostIp session.subnet + 1 then false
    else
        let route = netRoute ip
        route >= 0L && netSessionDevice session (int (route >>> 32)) && int route = ip

let netReqBufCaps (session: NetSession) (s: int) =
    let mutable bad = netCapBad (bufMe ())
    bad <- bad + netCapBad (endpointReceiverForSend session.reply)
    let mutable nd = 0
    while nd < ndCount do
        if ndLive nd = 1 && netSessionDevice session nd then bad <- bad + netCapBad ndDriverSerial.[nd]
        nd <- nd + 1
    netReplyMsg s nmBufCaps 0 0 0 0 (if bad = 0 then 0 else -bad)

let private netTcpRoute4 ip =
    let r = netRoute ip
    if r < 0L then None
    else
        let nd = int (r >>> 32)
        if ndMtu.[nd] < 68 then None
        else Some { Link = nd; Source = ip4Address (netIp nd); Destination = ip4Address ip
                    Hop = ip4Address (int (r &&& 0xFFFFFFFFL)); Mtu = ndMtu.[nd] }

let netReq ip6 tcp (session: NetSession) (s: int) (h: int) (op: int) =
    let m = netMsgOf h
    netCurReq <- m.req
    let nd = int m.nd
    let ip = int m.ip
    let port = int m.port
    if (session.web && op <> nmDns && op <> nmWebConnect && op <> nmWebRead &&
        op <> nmTcpClose && op <> nmTcpAbort) ||
       (not session.web && (op = nmDns || op = nmWebConnect || op = nmWebRead)) then
        netReplyMsg s op -1 -1 0 0 -1
    elif (op = nmStatus || op = nmStats || op = nmFeatures || op = nmArp) &&
       not (netSessionDevice session nd) then netReplyMsg s op 0 nd ip port -1
    elif ((op = nmRoute || op = nmPing || op = nmTcpConnect || op = nmArp) &&
          not (netSessionPeer session ip)) ||
         (op = nmTcpConnect6 && session.subnet >= 0) then
        netReplyMsg s op -1 -1 ip port -1
    else
        if op = nmStatus then netReqStatus s nd
        if op = nmStats then netReqStats s nd op -1
        if op = nmFeatures then netReqStats s nd op (int m.arg)
        if op = nmPing then netPingStart s ip (int m.arg) m.req
        if op = nmDns then netDnsStart s m.req h m.len
        if op = nmWebRead then tcConsumed tcp s m.sock m.arg
        if op = nmTcpConnect || op = nmWebConnect then
            let route = netTcpRoute4 ip
            let route = match route with Some r when netSessionDevice session r.Link -> route | _ -> None
            tcOpen tcp s op m.req m.port route
        if op = nmTcpConnect6 then
            let route =
                if m.nd < -1L || m.nd >= int64 ndMax then None
                else ip6Route ip6 (int m.nd) (ip6Address m.ip m.arg)
            tcOpen tcp s op m.req m.port route
        if op = nmTcpListen then tcListen tcp s op m.req m.port
        if op = nmTcpClose then tcClose tcp s m.sock m.req
        if op = nmTcpAbort then tcAbort tcp s m.sock m.req
        if op = nmRoute then netReqRoute s ip
        if op = nmArp then netReqArp s nd ip
        if op = nmBufCaps then netReqBufCaps session s
    netCurReq <- 0L
    bufRelease h

let netOnReq ip6 tcp (sessions: NetSession[]) (opened: bool[]) (s: int) (h: int) =
    if kIsNull (bufAtPtr h ndHeadroom netMsgBytes) || ndFlags h &&& ndfMsg = 0 || ndLen h <> netMsgBytes then bufRelease h
    else
        let op = netMsgOp h
        if op = nmOpen then
            if not opened.[s] then
                putS "[NET] app session "; putd s; nl ()
                opened.[s] <- true
            netReplyMsg s nmOpen s 0 0 0 0
            bufRelease h
        elif not opened.[s] then bufRelease h
        elif op = nmTcpSend then tcEnqueue tcp s h
        else netReq ip6 tcp sessions.[s] s h op

let private netCloseSession tcp (opened: bool[]) s =
    opened.[s] <- false
    tcDropSession tcp s
    netDnsDrop s
    for i = 0 to netPingMax - 1 do
        if netPingSess.[i] = s + 1 then netPingSess.[i] <- 0
    for i = 0 to ndCount - 1 do
        if netStatsSess.[i] = s + 1 then netStatsSess.[i] <- 0

// ---------------------------------------------------------------- timers
// Slot nd was (un)registered since we last looked: start its state afresh
let netSlotReset egress ip6 tcp (nd: int) =
    netSlotSeen.[nd] <- ndSlotGen.[nd]
    netDhcp.[nd] <- 0
    netDhcpTries.[nd] <- 0
    netLinkSeen.[nd] <- 0
    netAddrChanged.[nd] <- 0
    netOfferMask.[nd] <- 0
    netOfferGw.[nd] <- 0
    netOfferDns.[nd] <- 0
    if netStatsSess.[nd] <> 0 then netStatsReply nd -1
    netTsoFrames.[nd] <- 0
    netRxSwChecked.[nd] <- 0
    if egress then natFlush nd
    ip6SetLink ip6 nd 0L 0
    tcDropNd tcp nd false

let netDevTick egress ip6 tcp (nd: int) =
    if ndLinkUp.[nd] <> netLinkSeen.[nd] then
        netLinkSeen.[nd] <- ndLinkUp.[nd]
        netTag nd
        if ndLinkUp.[nd] = 1 then
            putS "link up mbps="
            putd ndLinkMbps.[nd]
            nl ()
            if ndKind.[nd] <> ndKindVmNet then
                let mutable mac = 0L
                for i = 0 to 5 do mac <- (mac <<< 8) ||| int64 (ndMac nd i)
                ip6SetLink ip6 nd mac ndMtu.[nd]
            // back up after a down (reconnect, maybe another network): get the
            // lease again; the old address stays usable until the new one binds
            if netDhcp.[nd] = 3 then
                netTag nd
                putS "dhcp renew after link up\n"
                netDhcpStart nd
        else
            if egress then natFlush nd
            putS "link down\n"
            ip6SetLink ip6 nd 0L 0
    ip6Tick ip6 nd
    if netDhcp.[nd] = 0 then
        if ndKind.[nd] = ndKindVmNet then netVmLink nd
        elif ndLinkUp.[nd] = 1 then netDhcpStart nd
    netDhcpTick nd
    if netAddrChanged.[nd] = 1 then
        netAddrChanged.[nd] <- 0
        if egress then natFlush nd
        tcDropNd tcp nd true
    if netStatsSess.[nd] <> 0 then
        let want = netStatsMask.[nd]
        if ndStatsGen.[nd] <> netStatsGen0.[nd] && (want < 0 || want = ndFeatures.[nd]) then netStatsReply nd 0
        elif nowUs () - netStatsAt.[nd] > 200000L<us> then
            // Ordinary stats retain the cached counters on drivers without STATS.
            netStatsReply nd (if netStatsOp.[nd] = nmFeatures then -3 else 0)

let netTick egress ip6 tcp =
    let mutable nd = 0
    while nd < ndCount do
        if ndLive nd = 1 && procSerialAlive ndDriverSerial.[nd] = 0 then ndStackOnUnregister nd false
        if ndSlotGen.[nd] <> netSlotSeen.[nd] then netSlotReset egress ip6 tcp nd
        if ndGone.[nd] = 0 then netDevTick egress ip6 tcp nd
        nd <- nd + 1
    netPingTick ()
    netDnsTick ()
    tcTick tcp

// ---------------------------------------------------------------- the proc
let private netTagReg = 1
let private netTagEvt = 2
let private netTagRx = 3
let private netTagReq = 4

// Idle browser slots have no channels. Each introduction transfers the
// lifetime of a fresh pair to netsvc. Only the factory can introduce pairs.
let private vacantWeb () =
    { receive = 0L<recvendpoint>; reply = 0L<sendendpoint>; subnet = -1; web = true }

let private acceptWeb factory (sessions: NetSession[]) (opened: bool[]) =
    let mutable i = sessions.Length - netWebSlots
    while i < sessions.Length do
        if int64 sessions.[i].receive = 0L then
            let struct (tag, _, tx, rx) = endpointTryRecv4 factory
            if tag < 0 then i <- sessions.Length
            else
                let struct (reply, receive) = endpointAccept factory tx rx
                if int64 receive <> 0L then
                    sessions.[i] <- { receive = receive; reply = reply; subnet = -1; web = true }
                    // The introduction itself opens the session. Until this
                    // acknowledgement the client must not send buffer grants:
                    // a pending introduction can still be revoked as a pair.
                    opened.[i] <- true
                    netReplyMsg i nmOpen i 0 0 0 0
        i <- i + 1

let private netEvent (registrations: NdRegistration[]) (sessions: NetSession[]) select =
    let mutable e = Never
    for i = 0 to registrations.Length - 1 do
        let port = registrations.[i].receive
        if procSerialAlive (endpointSenderForRecv port) = 1 then
            let k = i
            e <- Choose(Wrap(endpointRecvEvent port, fun h -> select netTagReg k h), e)
    for i = 0 to ndCount - 1 do
        let k = i
        if ndGone.[k] = 0 then
            e <- Choose(Wrap(ndStackEvtEvent k, fun h -> select netTagEvt k h),
                        Choose(Wrap(ndStackRxEvent k, fun h -> select netTagRx k h), e))
    for i = 0 to sessions.Length - 1 do
        let port = sessions.[i].receive
        if int64 port <> 0L && procSerialAlive (endpointSenderForRecv port) = 1 then
            let k = i
            e <- Choose(Wrap(endpointRecvEvent port, fun h -> select netTagReq k h), e)
    e

// Drain without blocking or letting a busy port starve other clients.
let private netDrain egress ip6 tcp (registrations: NdRegistration[]) (sessions: NetSession[]) (opened: bool[]) =
    for i = 0 to registrations.Length - 1 do
        let port = registrations.[i]
        let mutable n = 0
        let mutable go = true
        while go && n < 8 do
            let h = endpointTryRecv port.receive
            if h > 0 then
                if bufTakeFrom h (endpointSenderForRecv port.receive) = 1 then ndStackOnRegister port h
                n <- n + 1
            else go <- false
    let mutable n = 0
    let mutable go = true
    while go && n < 256 do
        let b = ndStackPoll ()
        if b > 0 then
            netOnFrame egress ip6 tcp b
            n <- n + 1
        else go <- false
    for s = 0 to sessions.Length - 1 do
        let session = sessions.[s]
        let port = session.receive
        if int64 port <> 0L then
            let sender = endpointSenderForRecv port
            let alive = procSerialAlive sender = 1
            if not alive && opened.[s] then netCloseSession tcp opened s
            let mutable n = 0
            let mutable more = true
            while more && n < 32 do
                let h = endpointTryRecv port
                if h > 0 then
                    if bufTakeFrom h sender = 1 then
                        if alive then netOnReq ip6 tcp sessions opened s h else bufRelease h
                    n <- n + 1
                else
                    more <- false
                    if h = ENDPOINT_CLOSED && session.web then
                        if opened.[s] then netCloseSession tcp opened s
                        endpointCloseSend session.reply |> ignore
                        sessions.[s] <- vacantWeb ()

let private netProc (egress, registrations: NdRegistration[], fixedSessions: NetSession[], factory) =
    bufCapStrict ()
    let sessions = Array.init (fixedSessions.Length + netWebSlots) (fun i ->
        if i < fixedSessions.Length then fixedSessions.[i] else vacantWeb ())
    netInstallReplies sessions
    let opened = Array.zeroCreate<bool> sessions.Length
    let ip6 = ip6Create ndMax (fun nd h len -> netTxFrame nd h len 0) (fun nd hash -> ndControl nd ndCtlMcAdd hash |> ignore) nowUs
    let tcp =
        tcCreate
            (fun r ->
                if r.Source.V6 then ip6Resolve ip6 r
                else
                    let ai = netNextHopMac r.Link (int r.Hop.Lo)
                    if ai < 0 then -1L
                    else (int64 ndArpMacHi.[ai] <<< 32) ||| u32ToI64 ndArpMacLo.[ai])
            (fun r ->
                ndLive r.Link = 1 && netSlotSeen.[r.Link] = ndSlotGen.[r.Link] &&
                (if r.Source.V6 then ip6RouteAlive ip6 r else int r.Source.Lo = netIp r.Link))
            netTcpRoute4
            netTxFrame netTsoOk (fun nd -> netTsoFrames.[nd] <- netTsoFrames.[nd] + 1) netReply nowUs
    putS "[NET] stack up\n"
    let mutable eventKind = 0
    let mutable eventIndex = 0
    let select kind index h =
        eventKind <- kind
        eventIndex <- index
        h
    while true do
        let r = syncUntil (netEvent registrations sessions select) (deadlineInMs 10L<ms>)
        if r > 0 then
            if eventKind = netTagReq then
                let sender = endpointSenderForRecv sessions.[eventIndex].receive
                if bufTakeFrom r sender = 1 then
                    if procSerialAlive sender = 1 then netOnReq ip6 tcp sessions opened eventIndex r
                    else bufRelease r
            elif eventKind = netTagReg then
                let port = registrations.[eventIndex]
                if bufTakeFrom r (endpointSenderForRecv port.receive) = 1 then ndStackOnRegister port r
            elif bufTakeFrom r ndDriverSerial.[eventIndex] = 1 then
                if eventKind = netTagEvt then ndStackEvt eventIndex r |> ignore
                elif eventKind = netTagRx then
                    let frame = ndStackRx eventIndex r
                    if frame > 0 then netOnFrame egress ip6 tcp frame
        acceptWeb factory sessions opened
        netDrain egress ip6 tcp registrations sessions opened
        netTick egress ip6 tcp

type NetWiring = {
    vnet: NdPort
    vnetReplacement: NdPort
    rtl: NdPort
    igc: NdPort
    e1000: NdPort
    iwl: NdPort
    mt: NdPort
    guests: NdPort[]
    dummy: NdPort
    test: NetEndpoint
    wifi: NetEndpoint
    hvTest0: NetEndpoint
    hvTest1: NetEndpoint
    probe: NetEndpoint
    probeWitness: NetEndpoint
    palNet: NetEndpoint
    web: WebFactory
}

let netBoot guestCount concurrent (forward: (int * NdForward) option) =
    let struct (vnet, vnetReg) = ndPortCreate ndKindVirtio -1
    let uplink =
        match forward with
        | Some _ -> { vnetReg with routing = NdForwardUplink }
        | None -> vnetReg
    let struct (vnetReplacement, vnetReplacementReg) = ndPortCreate ndKindVirtio -1
    let struct (rtl, rtlReg) = ndPortCreate ndKindRtl8125 -1
    let struct (igc, igcReg) = ndPortCreate ndKindIgc -1
    let struct (e1000, e1000Reg) = ndPortCreate ndKindE1000 -1
    let struct (iwl, iwlReg) = ndPortCreate ndKindWifi -1
    let struct (mt, mtReg) = ndPortCreate ndKindWifi -1
    let guests = Array.zeroCreate<NdPort> guestCount
    let struct (dummy, dummyReg) = ndPortCreate ndKindVmNet 2
    let struct (_, _, test, testSession) = netEndpointCreate 64 256 -1
    let struct (_, _, wifi, wifiSession) = netEndpointCreate 32 32 -1
    let struct (_, _, hvTest0, hvSession0) = netEndpointCreate 32 64 0
    let struct (_, _, hvTest1, hvSession1) = netEndpointCreate 32 64 1
    let struct (_, _, probe, probeSession) = netEndpointCreate 32 64 -1
    let struct (_, _, probeWitness, probeWitnessSession) = netEndpointCreate 32 64 -1
    let struct (_, _, palNet, palNetSession) = netEndpointCreate 64 256 -1
    let fixedPorts = [| uplink; vnetReplacementReg; rtlReg; igcReg; e1000Reg; iwlReg; mtReg; dummyReg |]
    let registrations = Array.init (fixedPorts.Length + guestCount) (fun i ->
        if i < fixedPorts.Length then fixedPorts.[i]
        else
            let index = i - fixedPorts.Length
            let struct (port, registration) = ndVmPortCreate (if concurrent then index else 0)
            guests.[index] <- port
            match forward with
            | Some (launch, grant) when index = launch -> { registration with routing = NdForwardGuest grant }
            | _ -> registration)
    let sessions = [| testSession; wifiSession; hvSession0; hvSession1; probeSession; probeWitnessSession; palNetSession |]
    let struct (web, accept) = netWebFactoryCreate ()
    let p = spawnWithEndpointWiring "netsvc" 0 (heapSize 1048576L<bytes>) 0L<bytes> (fun child ->
        let rs = Array.map (fun port -> ndMoveRegistration port child) registrations
        let ss = Array.map (fun (port: NetSession) ->
            { port with receive = endpointMoveRecv port.receive child false
                        reply = endpointMoveSend port.reply child false }) sessions
        let factory = endpointMoveRecv accept child false
        if int64 factory = 0L || Array.exists (fun port -> not (ndRegistrationValid port)) rs ||
           Array.exists (fun (port: NetSession) -> int64 port.receive = 0L || int64 port.reply = 0L) ss then None
        else Some (Option.isSome forward, rs, ss, factory)) netProc
    if int64 p = 0L then kernelPanic "network provider wiring"
    putS "[NET] stack pid="; putd (int (procIdentityPid p)); nl ()
    { vnet = vnet; vnetReplacement = vnetReplacement; rtl = rtl; igc = igc; e1000 = e1000; iwl = iwl; mt = mt
      guests = guests; dummy = dummy; test = test; wifi = wifi; hvTest0 = hvTest0; hvTest1 = hvTest1
      probe = probe; probeWitness = probeWitness; palNet = palNet; web = web }
