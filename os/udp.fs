[<AutoOpen>]
module Udp

// ============================================================================
// UDP in the stack proc (track N2): the per-device DHCP client.  (App UDP
// sockets come when an app needs them; the message format has room.)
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
    netDhcp.[nd] <- 1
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

// Tick: (re)send DISCOVER / REQUEST once a second while unbound
let netDhcpTick (nd: int) =
    let st = netDhcp.[nd]
    if (st = 1 || st = 2) && ndLinkUp.[nd] = 1 && nowUs () >= netDhcpAt.[nd] then
        netDhcpTries.[nd] <- netDhcpTries.[nd] + 1
        if st = 2 && netDhcpTries.[nd] > 4 then netDhcpStart nd
        else
            netDhcpSend nd (if st = 1 then 1 else 3)
            netDhcpAt.[nd] <- nowUs () + 1000000L<us>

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

// UDP in: DHCP replies to port 68 (others dropped for now)
let netOnUdp (nd: int) (f: KPtr) =
    let ihl = (kRd8 f 14<bytes> &&& 15) * 4
    let u = kAdd f ((14 + ihl) * 1<bytes>)
    if netRd16 (kAdd u 2<bytes>) = 68 then netOnDhcp nd f
