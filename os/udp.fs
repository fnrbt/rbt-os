[<AutoOpen>]
module Udp

// ============================================================================
// UDP in the stack proc: per-device DHCP and DNS via the leased resolver.
// Clients can request an A lookup, not choose a UDP destination or payload.
// ============================================================================

let netUdpHdr (f: KPtr) (sport: int) (dport: int) (len: int) =
    let u = kAdd f 34<bytes>
    writeBE16 u sport
    writeBE16 (kAdd u 2<bytes>) dport
    writeBE16 (kAdd u 4<bytes>) (8 + len)
    writeBE16 (kAdd u 6<bytes>) 0

// ---------------------------------------------------------------- DHCP
let netDhcpSend (nd: int) (msgType: int) =
    let h = ndBufAlloc ()
    if h > 0 then
        let f = ndFrameK h
        let dlen = 300
        kZero f ((14 + 20 + 8 + dlen) * 1<bytes>)
        netEth f nd kptrNull 0x0800
        netIpHdr f 0 netMask32 17 (8 + dlen)
        netUdpHdr f 68 67 dlen
        let d = kAdd f 42<bytes>
        kWr8 d 0<bytes> 1; kWr8 d 1<bytes> 1; kWr8 d 2<bytes> 6
        writeBE32 (kAdd d 4<bytes>) netXid.[nd]
        kWr8 d 10<bytes> 0x80                  // broadcast reply
        let mutable i = 0
        while i < 6 do
            kWr8 d ((28 + i) * 1<bytes>) (ndMac nd i)
            i <- i + 1
        writeBE32 (kAdd d 236<bytes>) 0x63825363
        let o = kAdd d 240<bytes>
        kWr8 o 0<bytes> 53; kWr8 o 1<bytes> 1; kWr8 o 2<bytes> msgType
        kWr8 o 3<bytes> 55; kWr8 o 4<bytes> 3
        kWr8 o 5<bytes> 1; kWr8 o 6<bytes> 3; kWr8 o 7<bytes> 6
        if msgType = 3 then
            kWr8 o 8<bytes> 50; kWr8 o 9<bytes> 4; writeBE32 (kAdd o 10<bytes>) netOffer.[nd]
            kWr8 o 14<bytes> 54; kWr8 o 15<bytes> 4; writeBE32 (kAdd o 16<bytes>) netServer.[nd]
            kWr8 o 20<bytes> 255
        else kWr8 o 8<bytes> 255
        writeBE16 (kAdd f 40<bytes>) (netPseudo 0 netMask32 17 (8 + dlen))
        netTx nd h (14 + 20 + 8 + dlen) (ndfTxIpCsum ||| ndfTxL4Csum)

// Start (or restart) DHCP on nd
let netDhcpStart (nd: int) =
    // A retained address is not a confirmed lease on the new link.
    if netDhcp.[nd] = 3 then ndStatusChanged nd
    netDhcp.[nd] <- 1
    netOfferDns.[nd] <- 0
    netXid.[nd] <- (0x4E320001 + nd * 256 + (netDhcpTries.[nd] &&& 0xFF)) &&& netMask32
    netDhcpTries.[nd] <- 0
    netDhcpAt.[nd] <- nowUs ()

let netDhcpBound (nd: int) =
    // a different address than before (another network): its connections end
    if ndConfigured.[nd] = 2 && ndIp.[nd] <> 0 && ndIp.[nd] <> netOffer.[nd] then netAddrChanged.[nd] <- 1
    let mask = if netOfferMask.[nd] <> 0 then netOfferMask.[nd] else (netMask32 <<< 8) &&& netMask32
    ndSetAddr nd netOffer.[nd] (netPrefixOf mask) netOfferGw.[nd] 2
    ndDns.[nd] <- netOfferDns.[nd]
    netDhcp.[nd] <- 3
    netTag nd
    putS "dhcp lease "
    netPutIp netOffer.[nd]
    putc 47
    putd (netPrefixOf mask)
    putS " router "
    netPutIp netOfferGw.[nd]
    nl ()
    // learn the router's MAC right away
    if netOfferGw.[nd] <> 0 then netArpSend nd 1 kptrNull netOfferGw.[nd]

// DHCP options of a reply at d (n bytes of BOOTP payload); returns the type
let netDhcpOptions (nd: int) (d: KPtr) (n: int) =
    let mutable t = 0
    let mutable oi = 240
    while oi < n && kRd8 d (oi * 1<bytes>) <> 255 do
        let opt = kRd8 d (oi * 1<bytes>)
        if opt = 0 then oi <- oi + 1
        elif oi + 1 >= n then oi <- n
        else
            let len = kRd8 d ((oi + 1) * 1<bytes>)
            if len > n - oi - 2 then oi <- n
            else
                let v = kAdd d ((oi + 2) * 1<bytes>)
                if opt = 53 && len = 1 then t <- kRd8 v 0<bytes>
                if opt = 54 && len = 4 then netServer.[nd] <- readBE32 v
                if opt = 1 && len = 4 then netOfferMask.[nd] <- readBE32 v
                if opt = 3 && len >= 4 then netOfferGw.[nd] <- readBE32 v
                if opt = 6 && len >= 4 then netOfferDns.[nd] <- readBE32 v
                oi <- oi + 2 + len
    t

let netOnDhcp (nd: int) (f: KPtr) =
    let ihl = (kRd8 f 14<bytes> &&& 15) * 4
    let u = kAdd f ((14 + ihl) * 1<bytes>)
    let d = kAdd u 8<bytes>
    let n = netRd16 (kAdd u 4<bytes>) - 8
    if n > 240 && kRd8 d 0<bytes> = 2 && readBE32 (kAdd d 4<bytes>) = netXid.[nd] &&
       readBE32 (kAdd d 236<bytes>) = 0x63825363 then
        let yi = readBE32 (kAdd d 16<bytes>)
        let t = netDhcpOptions nd d n
        if t = 2 && netDhcp.[nd] = 1 then
            netOffer.[nd] <- yi
            netDhcp.[nd] <- 2
            netDhcpTries.[nd] <- 0
            netDhcpSend nd 3
            netDhcpAt.[nd] <- nowUs () + 1000000L<us>
        if t = 5 && netDhcp.[nd] = 2 then netDhcpBound nd
        if t = 6 && netDhcp.[nd] = 2 then netDhcpStart nd     // NAK: start over

// (Re)send DISCOVER / REQUEST once a second only while unbound.
let netDhcpAdvance (nd: int) =
    let st = netDhcp.[nd]
    if (st = 1 || st = 2) && ndLinkUp.[nd] = 1 && nowUs () >= netDhcpAt.[nd] then
        netDhcpTries.[nd] <- netDhcpTries.[nd] + 1
        if st = 2 && netDhcpTries.[nd] > 4 then netDhcpStart nd
        else
            netDhcpSend nd (if st = 1 then 1 else 3)
            netDhcpAt.[nd] <- nowUs () + 1000000L<us>
    if (netDhcp.[nd] = 1 || netDhcp.[nd] = 2) && ndLinkUp.[nd] = 1 then deadlineAtUs netDhcpAt.[nd]
    else deadlineNever

// The registration grant fixes the subnet across detach and reset.
let netVmLink (nd: int) =
    let ip = ndVmHostIp ndSubnet.[nd]
    ndSetAddr nd ip 24 0 1
    netDhcp.[nd] <- 4
    netTag nd
    putS "vm link: static "
    netPutIp ip
    putS "/24\n"

let private netDhcp4Option (d: KPtr) (i: int<bytes>) code value =
    kWr8 d i code
    kWr8 d (i + 1<bytes>) 4
    writeBE32 (kAdd d (i + 2<bytes>)) value

let private netGuestDhcpReply (nd: int) (request: KPtr) (dns: int) (reply: int) =
    let h = ndBufAlloc ()
    if h > 0 then
        let f = ndFrameK h
        let n = 300
        let router = ndIp.[nd]
        kZero f ((42 + n) * 1<bytes>)
        netEth f nd kptrNull 0x0800
        netIpHdr f router netMask32 17 (8 + n)
        netUdpHdr f 67 68 n
        let d = kAdd f 42<bytes>
        kWr8 d 0<bytes> 2
        kWr8 d 1<bytes> 1
        kWr8 d 2<bytes> 6
        kCopy (kAdd d 4<bytes>) (kAdd request 4<bytes>) 8<bytes> // xid, secs, flags
        writeBE32 (kAdd d 16<bytes>) (router + 1)
        kCopy (kAdd d 28<bytes>) (kAdd request 28<bytes>) 6<bytes>
        writeBE32 (kAdd d 236<bytes>) 0x63825363
        kWr8 d 240<bytes> 53; kWr8 d 241<bytes> 1; kWr8 d 242<bytes> reply
        netDhcp4Option d 243<bytes> 54 router
        netDhcp4Option d 249<bytes> 1 0xFFFFFF00
        netDhcp4Option d 255<bytes> 3 router
        let leaseAt =
            if dns = 0 then 261<bytes>
            else
                netDhcp4Option d 261<bytes> 6 dns
                267<bytes>
        netDhcp4Option d leaseAt 51 3600
        kWr8 d (leaseAt + 6<bytes>) 255
        writeBE16 (kAdd f 40<bytes>) (netPseudo router netMask32 17 (8 + n))
        netTx nd h (42 + n) (ndfTxIpCsum ||| ndfTxL4Csum)

// One lease per point-to-point link, matching the address used by static
// vmnet clients. A selecting REQUEST for a different server is ignored.
let netOnGuestDhcp (nd: int) (f: KPtr) (dns: int) =
    let ihl = (kRd8 f 14<bytes> &&& 15) * 4
    let u = kAdd f ((14 + ihl) * 1<bytes>)
    let d = kAdd u 8<bytes>
    let n = netRd16 (kAdd u 4<bytes>) - 8
    if n > 240 && netRd16 u = 68 && netRd16 (kAdd u 2<bytes>) = 67 &&
       kRd8 d 0<bytes> = 1 && kRd8 d 1<bytes> = 1 && kRd8 d 2<bytes> = 6 &&
       kRd32 d 28<bytes> = ndGuestMacLo && kRd16 d 32<bytes> = ndGuestMacHi ndSubnet.[nd] &&
       readBE32 (kAdd d 236<bytes>) = 0x63825363 then
        let mutable i = 240
        let mutable kind = 0
        let mutable requested = 0
        let mutable server = 0
        while i < n && kRd8 d (i * 1<bytes>) <> 255 do
            let opt = kRd8 d (i * 1<bytes>)
            if opt = 0 then i <- i + 1
            elif i + 1 >= n then i <- n
            else
                let len = kRd8 d ((i + 1) * 1<bytes>)
                if len > n - i - 2 then i <- n
                else
                    let v = kAdd d ((i + 2) * 1<bytes>)
                    if opt = 53 && len = 1 then kind <- kRd8 v 0<bytes>
                    if opt = 50 && len = 4 then requested <- readBE32 v
                    if opt = 54 && len = 4 then server <- readBE32 v
                    i <- i + 2 + len
        if kind = 1 then netGuestDhcpReply nd d dns 2
        if kind = 3 && (server = 0 || server = ndIp.[nd]) then
            let ip = if requested = 0 then readBE32 (kAdd d 12<bytes>) else requested
            if ip = ndIp.[nd] + 1 then netGuestDhcpReply nd d dns 5

// ---------------------------------------------------------------- DNS
// Keep only the canonical, wire-encoded name, never a client-owned buffer.
type private DnsQuery =
    { Session: int; Req: int64; Name: byte[]; Id: int; Port: int; Until: int64<us>
      mutable Next: int64<us>; mutable Link: int; mutable Generation: int
      mutable Server: int; mutable Local: int }

[<PerProc>]
let private queries : DnsQuery option[] = Array.zeroCreate netWebSlots
[<PerProc>]
let private dnsOwner : byte[] = Array.zeroCreate 255
[<PerProc>]
let private dnsTarget : byte[] = Array.zeroCreate 255

let private dnsLower ch = if ch >= 65 && ch <= 90 then ch + 32 else ch

let private dnsEncode (src: KPtr) n =
    let size = if kRd8 src ((n - 1) * 1<bytes>) = 46 then n - 1 else n
    let name = Array.zeroCreate<byte> (size + 2)
    let mutable start = 0
    let mutable valid = size > 0 && size <= 253
    let mutable i = 0
    while i <= size && valid do
        let ch = if i = size then 46 else dnsLower (kRd8 src (i * 1<bytes>))
        if ch = 46 then
            valid <- i > start && i - start <= 63
            name.[start] <- byte (i - start)
            start <- i + 1
        elif (ch >= 97 && ch <= 122) || (ch >= 48 && ch <= 57) || ch = 45 || ch = 95 then
            name.[i + 1] <- byte ch
        else valid <- false
        i <- i + 1
    if valid then Some name else None

let netDnsStart session req h length =
    let slot = session % netWebSlots
    if Option.isSome queries.[slot] then netReplyMsg session nmDns 0 0 0 0 -2
    elif length < 1L || length > 254L || kIsNull (bufAtPtr h (ndHeadroom + netMsgData) (int length)) then
        netReplyMsg session nmDns 0 0 0 0 -5
    else
        match dnsEncode (netData h) (int length) with
        | None -> netReplyMsg session nmDns 0 0 0 0 -5
        | Some name ->
            let nonce = (int64 (cycles ()) ^^^ req) * 0x5851F42D4C957F2DL
            // Disjoint port sets for simultaneous queries, independent of TCP.
            let port = 49152 + (int (nonce >>> 24) &&& 0x3FFF) / netWebSlots * netWebSlots + slot
            queries.[slot] <- Some {
                Session = session; Req = req; Name = name; Id = int (nonce >>> 48) &&& 65535
                Port = port; Until = nowUs () + 5000000L<us>; Next = 0L<us>
                Link = -1; Generation = 0; Server = 0; Local = 0 }

let netDnsDrop session =
    let slot = session % netWebSlots
    match queries.[slot] with
    | Some q when q.Session = session -> queries.[slot] <- None
    | _ -> ()

let private dnsFinish slot (q: DnsQuery) ip status =
    queries.[slot] <- None
    let h = netMsgAllocWithReq nmDns q.Req
    if h > 0 then
        let mutable m = netMsgOf h
        m.ip <- int64 ip
        m.status <- int64 status
        netReply q.Session h |> ignore

let private dnsBound nd =
    ndLive nd = 1 && ndLinkUp.[nd] = 1 && netDhcp.[nd] = 3 && ndDns.[nd] <> 0 &&
    netSlotSeen.[nd] = ndSlotGen.[nd]

let private dnsAlive (q: DnsQuery) =
    dnsBound q.Link && q.Generation = ndSlotGen.[q.Link] && q.Local = ndIp.[q.Link] && q.Server = ndDns.[q.Link]

let private dnsSend (q: DnsQuery) ai =
    let h = ndBufAlloc ()
    if h > 0 then
        let f = ndFrameK h
        let n = q.Name.Length
        let size = 12 + n + 4
        netEthTo f q.Link ai 0x0800
        netIpHdr f q.Local q.Server 17 (8 + size)
        netUdpHdr f q.Port 53 size
        let d = kAdd f 42<bytes>
        writeBE16 d q.Id
        writeBE16 (kAdd d 2<bytes>) 0x0100 // recursion desired
        writeBE16 (kAdd d 4<bytes>) 1
        kZero (kAdd d 6<bytes>) 6<bytes>
        bytesCopyIn q.Name (kAdd d 12<bytes>)
        writeBE32 (kAdd d ((12 + n) * 1<bytes>)) 0x00010001 // A IN
        writeBE16 (kAdd f 40<bytes>) (netPseudo q.Local q.Server 17 (8 + size))
        netTx q.Link h (42 + size) (ndfTxIpCsum ||| ndfTxL4Csum)

let netDnsAdvance now =
    let mutable due = deadlineNever
    for i = 0 to queries.Length - 1 do
        match queries.[i] with
        | None -> ()
        | Some q ->
            if now >= q.Until then dnsFinish i q 0 -1
            elif q.Link >= 0 && not (dnsAlive q) then dnsFinish i q 0 -3
            elif now >= q.Next then
                if q.Link < 0 then
                    // A browser can launch before the first DHCP ACK.
                    let mutable nd = ndDefault
                    if not (dnsBound nd) then
                        nd <- 0
                        while nd < ndCount && not (dnsBound nd) do nd <- nd + 1
                    if nd < ndCount then
                        q.Link <- nd
                        q.Local <- ndIp.[nd]
                        q.Server <- ndDns.[nd]
                        q.Generation <- ndSlotGen.[nd]
                if q.Link >= 0 then
                    let route = netRoute q.Server
                    if route < 0L || int (route >>> 32) <> q.Link then dnsFinish i q 0 -3
                    else
                        let ai = netNextHopMac q.Link (int route)
                        if ai >= 0 then
                            dnsSend q ai
                            q.Next <- now + 1000000L<us>
                        else due <- deadlineEarliest due (deadlineAtUs (netArpRetry q.Link))
            // No link yet: DHCP binding wakes us, not an expired send date.
            if Option.isSome queries.[i] then
                due <- deadlineEarliest due (deadlineAtUs q.Until)
                if q.Next > now then due <- deadlineEarliest due (deadlineAtUs q.Next)
    due

// Decode labels into a length-prefixed name. Keep the wire cursor separate
// from the expansion cursor and bound both compression jumps and output.
let private dnsName (d: KPtr) size start (dst: byte[]) =
    let mutable pos = start
    let mutable next = 0
    let mutable len = 0
    let mutable jumps = 0
    let mutable doneName = false
    while not doneName && pos < size && len < 255 do
        let n = kRd8 d (pos * 1<bytes>)
        if n = 0 then
            dst.[len] <- 0uy
            len <- len + 1
            if next = 0 then next <- pos + 1
            doneName <- true
        elif n >= 192 && pos + 1 < size && jumps < 16 then
            let ptr = (n &&& 63) * 256 + kRd8 d ((pos + 1) * 1<bytes>)
            if next = 0 then next <- pos + 2
            pos <- if ptr >= 12 && ptr < pos then ptr else size
            jumps <- jumps + 1
        elif n <= 63 && pos + n < size && len + n + 1 < 255 then
            dst.[len] <- byte n
            for i = 1 to n do dst.[len + i] <- byte (dnsLower (kRd8 d ((pos + i) * 1<bytes>)))
            len <- len + n + 1
            pos <- pos + n + 1
        else pos <- size
    if doneName then struct (next, len) else struct (-1, 0)

let private dnsMatches len (expected: byte[]) size =
    let mutable i = 0
    while i < len && i < size && dnsOwner.[i] = expected.[i] do i <- i + 1
    len = size && i = len

// Do not take an arbitrary A from the answer/additional sections. Follow
// only aliases of the exact question, even when the RRs arrive out of order.
let private dnsAnswers d size start count (name: byte[]) =
    let mutable at = start
    let mutable left = count
    let mutable aliases = 0
    let mutable target = name
    let mutable targetLen = name.Length
    let mutable ip = 0
    while left > 0 && ip = 0 do
        let struct (fields, n) = dnsName d size at dnsOwner
        if fields < 0 || fields + 10 > size then left <- 0
        else
            let rr = kAdd d (fields * 1<bytes>)
            let kind = netRd16 rr
            let bytes = netRd16 (kAdd rr 8<bytes>)
            let data = fields + 10
            at <- data + bytes
            left <- left - 1
            if at > size then left <- 0
            elif netRd16 (kAdd rr 2<bytes>) = 1 && dnsMatches n target targetLen then
                if kind = 1 && bytes = 4 then ip <- readBE32 (kAdd d (data * 1<bytes>))
                elif kind = 5 && aliases < 8 then
                    let struct (after, expanded) = dnsName d size data dnsTarget
                    if after <> at then left <- 0
                    else
                        target <- dnsTarget
                        targetLen <- expanded
                        aliases <- aliases + 1
                        at <- start
                        left <- count
    ip

let private dnsReceive nd f u port =
    let slot = (port - 49152) % netWebSlots
    let d = kAdd u 8<bytes>
    let size = netRd16 (kAdd u 4<bytes>) - 8
    match queries.[slot] with
    | Some q when q.Link = nd && q.Port = port && size >= 12 && dnsAlive q &&
                  netIpAt (kAdd f 26<bytes>) = q.Server && netIpAt (kAdd f 30<bytes>) = q.Local &&
                  netRd16 d = q.Id && netRd16 (kAdd d 4<bytes>) = 1 ->
        let flags = netRd16 (kAdd d 2<bytes>)
        let struct (fields, n) = dnsName d size 12 dnsOwner
        if flags &&& 0xF800 = 0x8000 && fields >= 0 && fields + 4 <= size &&
           dnsMatches n q.Name q.Name.Length && readBE32 (kAdd d (fields * 1<bytes>)) = 0x00010001 then
            let ip =
                if flags &&& 0x020F <> 0 then 0 // truncated or failure
                else dnsAnswers d size (fields + 4) (netRd16 (kAdd d 6<bytes>)) q.Name
            dnsFinish slot q ip (if ip = 0 then -1 else 0)
    | _ -> ()

let netOnUdp (nd: int) (f: KPtr) =
    let ihl = (kRd8 f 14<bytes> &&& 15) * 4
    let u = kAdd f ((14 + ihl) * 1<bytes>)
    let port = netRd16 (kAdd u 2<bytes>)
    if port = 68 then netOnDhcp nd f
    elif port >= 49152 && netRd16 u = 53 then dnsReceive nd f u port
