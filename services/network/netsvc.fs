[<AutoOpen>]
module NetSvc

// ============================================================================
// The network stack proc (track N2).  One native proc owns every netdev
// device (registrations, frames, link/stats events: services/network/netdev.fs) and the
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
let private natCount = 256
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
              ((grant.Address = 0 && grant.Port = 0 && dport <> 0) ||
               (proto = 6 && dst = grant.Address && dport = grant.Port) ||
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

let private sendStatus op (s: int) (nd: int) =
    let h = netMsgAlloc op
    if h <= 0 then false
    else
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
            let pending = ndConfigured.[nd] = 2 && netDhcp.[nd] <> 3
            m.status <- if op = nmWatch && (ndLinkUp.[nd] = 0 || pending) then 0L else int64 ndConfigured.[nd]
        else m.status <- -1L
        netReply s h = 1

// -1 means unsubscribed. Retain dirty bits on congestion or allocation
// failure: the next dispatch retries the latest image, never a stale grant.
[<PerProc>]
let mutable private watchSlots : int[] = [||]
[<PerProc>]
let mutable private watchPending = false

// Publish on the same edge as nmWatch. One aligned store per changed
// interface; no IP/MAC addresses or cross-heap references.
let mutable private interfaceState = kptrNull

let netInterfaceStatus nd =
    let row = if kIsNull interfaceState then 0L else kRd64 interfaceState (nd * 8<bytes>)
    struct (int row &&& 255, row &&& 256L <> 0L, int (row >>> 9) &&& 7,
            int (row >>> 32), int (row >>> 16) &&& 65535)

let private publishInterfaces () =
    if not (kIsNull interfaceState) then
        for nd = 0 to ndCount - 1 do
            if ndStatusDirty &&& (1 <<< nd) <> 0 then
                let row =
                    if ndLive nd <> 1 then 0L
                    else int64 ndKind.[nd] ||| (int64 ndLinkUp.[nd] <<< 8) |||
                         (int64 netDhcp.[nd] <<< 9) ||| (int64 (ndBdf.[nd] &&& 65535) <<< 16) |||
                         (int64 ndLinkMbps.[nd] <<< 32)
                kWr64 interfaceState (nd * 8<bytes>) row

let private publishStatus (sessions: NetSession[]) blocked =
    let mutable wait = blocked
    if ndStatusDirty <> 0 || watchPending then
        if ndStatusDirty <> 0 then publishInterfaces ()
        watchPending <- false
        for s = 0 to watchSlots.Length - 1 do
            if watchSlots.[s] >= 0 then
                let mutable mask = watchSlots.[s] ||| ndStatusDirty
                let mutable nd = 0
                while mask > 0 && nd < ndMax do
                    let bit = 1 <<< nd
                    if mask &&& bit <> 0 then
                        let session = sessions.[s]
                        if session.subnet >= 0 && (nd >= ndCount || ndSubnet.[nd] <> session.subnet) then
                            mask <- mask ^^^ bit
                        else
                            let room = endpointSendRoom session.reply
                            if room = ENDPOINT_CLOSED then mask <- -1
                            elif room = 0 then
                                wait <- Choose(EndpointWritable(session.reply, 1), wait)
                                nd <- ndMax
                            else
                                let generation = bufGeneration ()
                                if sendStatus nmWatch s nd then mask <- mask ^^^ bit
                                else
                                    wait <- Choose(BuffersChanged generation, wait)
                                    nd <- ndMax
                    nd <- nd + 1
                watchSlots.[s] <- mask
                if mask > 0 then watchPending <- true
        ndStatusDirty <- 0
    wait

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

// A browser can start before DHCP, even with a numeric destination (no
// resolver request). Hold bounded requests until a route appears or expires.
type private WebOpen = { Session: int; Ip: int; Port: int64; Req: int64; Until: Deadline }
[<PerProc>]
let private webOpens : WebOpen option[] = Array.zeroCreate (netWebSlots * netWebStreams)
[<PerProc>]
let mutable private webOpenCount = 0

let private deferWebOpen s ip port req =
    let start = (s % netWebSlots) * netWebStreams
    let mutable i = start
    while i < start + netWebStreams && Option.isSome webOpens.[i] do i <- i + 1
    if i = start + netWebStreams then netReplyMsg s nmWebConnect -1 -1 ip 0 -2
    else
        webOpens.[i] <- Some { Session = s; Ip = ip; Port = port; Req = req; Until = deadlineInMs 5000L<ms> }
        webOpenCount <- webOpenCount + 1

let private advanceWebOpens tcp changed =
    let mutable due = deadlineNever
    if webOpenCount > 0 then
        for i = 0 to webOpens.Length - 1 do
            match webOpens.[i] with
            | Some q ->
                let route = if changed then netTcpRoute4 q.Ip else None
                if Option.isSome route || deadlinePassed q.Until then
                    webOpens.[i] <- None
                    webOpenCount <- webOpenCount - 1
                    tcOpen tcp q.Session nmWebConnect q.Req q.Port route
                else due <- deadlineEarliest due q.Until
            | None -> ()
    due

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
         ((op = nmTcpConnect6 || op = nmTcpListen) && session.subnet >= 0) then
        netReplyMsg s op -1 -1 ip port -1
    else
        if op = nmStatus then sendStatus nmStatus s nd |> ignore
        if op = nmWatch then
            // Slot zero also conveys an empty initial inventory. Restricted
            // sessions are filtered at publication, including after slot reuse.
            watchSlots.[s] <- (1 <<< (max 1 ndCount)) - 1
            watchPending <- true
        if op = nmStats then netReqStats s nd op -1
        if op = nmFeatures then netReqStats s nd op (int m.arg)
        if op = nmPing then netPingStart s ip (int m.arg) m.req
        if op = nmDns then netDnsStart s m.req h m.len
        if op = nmWebRead then tcConsumed tcp s m.sock m.arg
        if op = nmTcpConnect || op = nmWebConnect then
            let route = netTcpRoute4 ip
            let route = match route with Some r when netSessionDevice session r.Link -> route | _ -> None
            if op = nmWebConnect && Option.isNone route then deferWebOpen s ip m.port m.req
            else tcOpen tcp s op m.req m.port route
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
    watchSlots.[s] <- -1
    tcDropSession tcp s
    netDnsDrop s
    if webOpenCount > 0 then
        for i = 0 to webOpens.Length - 1 do
            match webOpens.[i] with
            | Some q when q.Session = s ->
                webOpens.[i] <- None
                webOpenCount <- webOpenCount - 1
            | _ -> ()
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
    netFlapsSeen.[nd] <- 0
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

let private netDevAdvance egress ip6 tcp (nd: int) =
    // Down and up can both be drained in one dispatch. Even if the final
    // carrier is unchanged, do not publish a lease from the previous link.
    if ndLinkUp.[nd] <> netLinkSeen.[nd] || ndLinkFlaps.[nd] <> netFlapsSeen.[nd] then
        netLinkSeen.[nd] <- ndLinkUp.[nd]
        netFlapsSeen.[nd] <- ndLinkFlaps.[nd]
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
    let solicit = ip6Advance ip6 nd
    if netDhcp.[nd] = 0 then
        if ndKind.[nd] = ndKindVmNet then netVmLink nd
        elif ndLinkUp.[nd] = 1 then netDhcpStart nd
    let dhcp = netDhcpAdvance nd
    if netAddrChanged.[nd] = 1 then
        netAddrChanged.[nd] <- 0
        if egress then natFlush nd
        tcDropNd tcp nd true
    deadlineEarliest solicit dhcp

let private netStatsDeadline nd =
    let expires = netStatsAt.[nd] + 200000L<us>
    if netStatsSess.[nd] <> 0 then
        let want = netStatsMask.[nd]
        if ndStatsGen.[nd] <> netStatsGen0.[nd] && (want < 0 || want = ndFeatures.[nd]) then netStatsReply nd 0
        elif nowUs () >= expires then
            // Ordinary stats retain the cached counters on drivers without STATS.
            netStatsReply nd (if netStatsOp.[nd] = nmFeatures then -3 else 0)
    if netStatsSess.[nd] <> 0 then deadlineAtUs expires else deadlineNever

// ---------------------------------------------------------------- the proc
// 0/1 and negative results are reserved for wake-only events and timeout.
// The array is owned by this actor; only topology changes refresh watches.
let private netLane i source = Wrap(source, fun _ -> i + 2)
let private factoryLane = 0
let private eventBase = 1
let private frameBase = eventBase + ndMax
let private requestBase = frameBase + ndMax

// Idle browser slots have no channels. Each introduction transfers the
// lifetime of a fresh pair to netsvc. Only the factory can introduce pairs.
let private vacantWeb () =
    { receive = 0L<recvendpoint>; reply = 0L<sendendpoint>; subnet = -1; web = true }

let private acceptWeb factory (sessions: NetSession[]) (opened: bool[]) (lanes: Event[]) =
    let mutable i = sessions.Length - netWebSlots
    let mutable go = true
    let mutable left = netWebSlots
    while go && left > 0 && i < sessions.Length do
        if int64 sessions.[i].receive = 0L then
            let struct (tag, _, tx, rx) = endpointTryRecv4 factory
            left <- left - 1
            if tag < 0 then
                go <- false
                if tag = ENDPOINT_CLOSED then lanes.[factoryLane] <- Never
            else
                let struct (reply, receive) = endpointAccept factory tx rx
                if int64 receive <> 0L then
                    sessions.[i] <- { receive = receive; reply = reply; subnet = -1; web = true }
                    let k = requestBase + i
                    lanes.[k] <- netLane k (EndpointReadable receive)
                    // Acknowledge before the client can post buffer grants.
                    opened.[i] <- true
                    netReplyMsg i nmOpen i 0 0 0 0
                else i <- i - 1
        i <- i + 1
    // Suspend introductions while all slots are occupied. Re-arm on EOF.
    let full = go && i = sessions.Length
    if full then
        endpointArmRecv factory false
        lanes.[factoryLane] <- Never
    full

let private serviceClient ip6 tcp (sessions: NetSession[]) (opened: bool[]) s =
    let session = sessions.[s]
    let sender = endpointSenderForRecv session.receive
    let alive = procSerialAlive sender = 1
    let mutable n = 0
    let mutable h = 0
    while h >= 0 && n < 32 do
        h <- endpointTryRecv session.receive
        if h > 0 && bufTakeFrom h sender = 1 then
            if alive then netOnReq ip6 tcp sessions opened s h else bufRelease h
        n <- n + 1
    if h = ENDPOINT_CLOSED then
        if opened.[s] then netCloseSession tcp opened s
        endpointCloseSend session.reply |> ignore
        if session.web then sessions.[s] <- vacantWeb ()
    h = ENDPOINT_CLOSED

let private serviceDevice egress ip6 tcp nd events =
    let mutable n = 0
    let mutable h = 0
    let limit = if events then 16 else 64
    while h >= 0 && n < limit && ndGone.[nd] = 0 do
        h <- ndStackRead nd events
        if h = ENDPOINT_CLOSED then ndStackOnUnregister nd false
        elif h > 0 && bufTakeFrom h ndDriverSerial.[nd] = 1 then
            if events then ndStackEvt nd h
            else
                let frame = ndStackRx nd h
                if frame > 0 then netOnFrame egress ip6 tcp frame
        n <- n + 1

let private netProc (egress, registrations: NdRegistration[], fixedSessions: NetSession[], factory) =
    bufCapStrict ()
    let status = pageAllocK ()
    if not (kIsNull status) then
        kZero status pageBytes
        interfaceState <- status
    let sessions = Array.init (fixedSessions.Length + netWebSlots) (fun i ->
        if i < fixedSessions.Length then fixedSessions.[i] else vacantWeb ())
    netInstallReplies sessions
    watchSlots <- Array.create sessions.Length -1
    let opened = Array.zeroCreate<bool> sessions.Length
    let ip6 = ip6Create ndMax (fun nd h len -> netTxFrame nd h len 0) (fun nd hash -> ndControl nd ndCtlMcAdd hash |> ignore) nowUs
    let mutable routeDue = deadlineNever
    let tcp =
        tcCreate
            (fun r ->
                if r.Source.V6 then
                    let mac = ip6Resolve ip6 r
                    if mac < 0L then routeDue <- deadlineEarliest routeDue (ip6ResolveRetry ip6 r)
                    mac
                else
                    let ai = netNextHopMac r.Link (int r.Hop.Lo)
                    if ai < 0 then
                        routeDue <- deadlineEarliest routeDue (deadlineAtUs (netArpRetry r.Link))
                        -1L
                    else (int64 ndArpMacHi.[ai] <<< 32) ||| u32ToI64 ndArpMacLo.[ai])
            (fun r ->
                if ndLive r.Link = 0 || netSlotSeen.[r.Link] <> ndSlotGen.[r.Link] then false
                elif not r.Source.V6 then int r.Source.Lo = netIp r.Link
                else
                    let expires = ip6RouteUntil ip6 r
                    if deadlinePassed expires then false
                    else
                        routeDue <- deadlineEarliest routeDue expires
                        true)
            netTcpRoute4
            netTxFrame netTsoOk (fun nd -> netTsoFrames.[nd] <- netTsoFrames.[nd] + 1) netReply nowUs
    putS "[NET] stack up\n"
    let registrationBase = requestBase + sessions.Length
    let lanes = Array.create (registrationBase + registrations.Length) Never
    let factoryReady = netLane factoryLane (EndpointReadable factory)
    lanes.[factoryLane] <- factoryReady
    for i = 0 to fixedSessions.Length - 1 do
        lanes.[requestBase + i] <- netLane (requestBase + i) (EndpointReadable sessions.[i].receive)
    for i = 0 to registrations.Length - 1 do
        lanes.[registrationBase + i] <- netLane (registrationBase + i) (EndpointReadable registrations.[i].receive)
    let origin = Array.create ndMax -1
    let deviceDue = Array.create ndMax deadlineNever
    let ready = sourcesCreate lanes
    let mutable full = false
    let mutable due = deadlineNever
    let mutable blocked = Never
    while true do
        let lane = sourcesWait ready blocked due - 2
        let mutable refresh = false
        let mutable device = -1
        if lane >= registrationBase then
            let index = lane - registrationBase
            let port = registrations.[index]
            let sender = endpointSenderForRecv port.receive
            let mutable h = 0
            let mutable n = 0
            while h >= 0 && n < 8 do
                h <- endpointTryRecv port.receive
                if h > 0 && bufTakeFrom h sender = 1 then
                    let nd = ndStackOnRegister port h
                    if nd >= 0 then origin.[nd] <- index
                elif h = ENDPOINT_CLOSED then
                    // The registration endpoint is the lifetime notification
                    // even for a physical driver whose data queues are raw.
                    lanes.[lane] <- Never
                    for nd = 0 to ndCount - 1 do
                        if origin.[nd] = index && ndLive nd = 1 then ndStackOnUnregister nd false
                n <- n + 1
            refresh <- true
        elif lane >= requestBase then
            let s = lane - requestBase
            if serviceClient ip6 tcp sessions opened s then
                lanes.[lane] <- Never
                if full && s >= fixedSessions.Length then
                    lanes.[factoryLane] <- factoryReady
                    full <- false
                refresh <- true
        elif lane >= eventBase then
            let events = lane < frameBase
            device <- lane - (if events then eventBase else frameBase)
            serviceDevice egress ip6 tcp device events
        elif lane = factoryLane then
            full <- acceptWeb factory sessions opened lanes
            refresh <- true

        due <- deadlineNever
        for nd = 0 to ndCount - 1 do
            let changed = ndSlotGen.[nd] <> netSlotSeen.[nd]
            if changed then
                netSlotReset egress ip6 tcp nd
                if ndGone.[nd] = 0 then
                    lanes.[eventBase + nd] <- netLane (eventBase + nd) (ndStackInput nd true)
                    lanes.[frameBase + nd] <- netLane (frameBase + nd) (ndStackInput nd false)
                else
                    lanes.[eventBase + nd] <- Never
                    lanes.[frameBase + nd] <- Never
                    origin.[nd] <- -1
                refresh <- true
            if ndGone.[nd] = 0 then
                if changed || nd = device || deadlinePassed deviceDue.[nd] then
                    deviceDue.[nd] <- netDevAdvance egress ip6 tcp nd
                due <- deadlineEarliest due deviceDue.[nd]
                if netStatsSess.[nd] <> 0 then due <- deadlineEarliest due (netStatsDeadline nd)
        if refresh then sourcesRefresh ready
        let now = nowUs ()
        due <- deadlineEarliest due (netPingAdvance now)
        due <- deadlineEarliest due (netDnsAdvance now)
        due <- deadlineEarliest due (advanceWebOpens tcp (ndStatusDirty <> 0))
        routeDue <- deadlineNever
        due <- deadlineEarliest due (tcAdvance tcp)
        due <- deadlineEarliest due routeDue
        blocked <- publishStatus sessions tcp.Blocked

type NetWiring = {
    vnet: NdPort
    vnetReplacement: NdPort
    rtl: NdPort
    igc: NdPort
    e1000: NdPort
    tg3: NdPort
    iwl: NdPort
    mt: NdPort
    rtw: NdPort
    brcm: NdPort
    guests: NdPort[]
    dummy: NdPort
    test: NetEndpoint
    wifi: NetEndpoint
    hvTest0: NetEndpoint
    hvTest1: NetEndpoint
    probe: NetEndpoint
    probeWitness: NetEndpoint
    palNet: NetEndpoint
    sshd: NetEndpoint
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
    let struct (tg3, tg3Reg) = ndPortCreate ndKindTg3 -1
    let struct (iwl, iwlReg) = ndPortCreate ndKindWifi -1
    let struct (mt, mtReg) = ndPortCreate ndKindWifi -1
    let struct (rtw, rtwReg) = ndPortCreate ndKindWifi -1
    let struct (brcm, brcmReg) = ndPortCreate ndKindWifi -1
    let guests = Array.zeroCreate<NdPort> guestCount
    let struct (dummy, dummyReg) = ndPortCreate ndKindVmNet 2
    let struct (_, _, test, testSession) = netEndpointCreate 64 256 -1
    let struct (_, _, wifi, wifiSession) = netEndpointCreate 32 32 -1
    let struct (_, _, hvTest0, hvSession0) = netEndpointCreate 32 64 0
    let struct (_, _, hvTest1, hvSession1) = netEndpointCreate 32 64 1
    let struct (_, _, probe, probeSession) = netEndpointCreate 32 64 -1
    let struct (_, _, probeWitness, probeWitnessSession) = netEndpointCreate 32 64 -1
    let struct (_, _, palNet, palNetSession) = netEndpointCreate 64 256 -1
    let struct (_, _, sshd, sshdSession) = netEndpointCreate 64 256 -1
    let fixedPorts = [| uplink; vnetReplacementReg; rtlReg; igcReg; e1000Reg; tg3Reg; iwlReg; mtReg; rtwReg; brcmReg; dummyReg |]
    let registrations = Array.init (fixedPorts.Length + guestCount) (fun i ->
        if i < fixedPorts.Length then fixedPorts.[i]
        else
            let index = i - fixedPorts.Length
            let struct (port, registration) = ndVmPortCreate (if concurrent then index else 0)
            guests.[index] <- port
            match forward with
            | Some (launch, grant) when index = launch -> { registration with routing = NdForwardGuest grant }
            | _ -> registration)
    let sessions = [| testSession; wifiSession; hvSession0; hvSession1; probeSession; probeWitnessSession; palNetSession; sshdSession |]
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
    { vnet = vnet; vnetReplacement = vnetReplacement; rtl = rtl; igc = igc; e1000 = e1000; tg3 = tg3; iwl = iwl; mt = mt; rtw = rtw; brcm = brcm
      guests = guests; dummy = dummy; test = test; wifi = wifi; hvTest0 = hvTest0; hvTest1 = hvTest1
      probe = probe; probeWitness = probeWitness; palNet = palNet; sshd = sshd; web = web }
