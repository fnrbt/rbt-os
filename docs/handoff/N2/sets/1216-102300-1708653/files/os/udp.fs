[<AutoOpen>]
module Udp

// ============================================================================
// UDP in the stack proc (track N2): the per-device DHCP client.  (App UDP
// sockets come when an app needs them; the message format has room.)
// ============================================================================

let netUdpHdr (f: int) (sport: int) (dport: int) (len: int) =
    let u = f + 34
    writeBE16 u sport
    writeBE16 (u + 2) dport
    writeBE16 (u + 4) (8 + len)
    writeBE16 (u + 6) 0

// ---------------------------------------------------------------- DHCP
let netDhcpSend (nd: int) (msgType: int) =
    let h = ndBufAlloc ()
    if h > 0 then
        let f = ndFrame h
        let dlen = 300
        memzero f (14 + 20 + 8 + dlen)
        netEth f nd 0 0x0800
        netIpHdr f 0 (netMask32) 17 (8 + dlen)
        netUdpHdr f 68 67 dlen
        let d = f + 42
        ptrWrite8 d 1; ptrWrite8 (d + 1) 1; ptrWrite8 (d + 2) 6
        writeBE32 (d + 4) netXid.[nd]
        ptrWrite8 (d + 10) 0x80                  // broadcast reply
        let mutable i = 0
        while i < 6 do
            ptrWrite8 (d + 28 + i) (ndMac nd i)
            i <- i + 1
        writeBE32 (d + 236) 0x63825363
        let o = d + 240
        ptrWrite8 o 53; ptrWrite8 (o + 1) 1; ptrWrite8 (o + 2) msgType
        ptrWrite8 (o + 3) 55; ptrWrite8 (o + 4) 3
        ptrWrite8 (o + 5) 1; ptrWrite8 (o + 6) 3; ptrWrite8 (o + 7) 6
        if msgType = 3 then
            ptrWrite8 (o + 8) 50; ptrWrite8 (o + 9) 4; writeBE32 (o + 10) netOffer.[nd]
            ptrWrite8 (o + 14) 54; ptrWrite8 (o + 15) 4; writeBE32 (o + 16) netServer.[nd]
            ptrWrite8 (o + 20) 255
        else ptrWrite8 (o + 8) 255
        writeBE16 (f + 40) (netPseudo 0 netMask32 17 (8 + dlen))
        netTx nd h (14 + 20 + 8 + dlen) (ndfTxIpCsum ||| ndfTxL4Csum)

// Start (or restart) DHCP on nd
let netDhcpStart (nd: int) =
    netDhcp.[nd] <- 1
    netXid.[nd] <- (0x4E320001 + nd * 256 + (netDhcpTries.[nd] &&& 0xFF)) &&& netMask32
    netDhcpTries.[nd] <- 0
    netDhcpAt.[nd] <- cpuRdtsc ()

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
    if netOfferGw.[nd] <> 0 then netArpSend nd 1 0 netOfferGw.[nd]

// DHCP options of a reply at d (n bytes of BOOTP payload); returns the type
let netDhcpOptions (nd: int) (d: int) (n: int) =
    let mutable t = 0
    let mutable oi = 240
    while oi < n && ptrRead8 (d + oi) <> 255 do
        let opt = ptrRead8 (d + oi)
        if opt = 0 then oi <- oi + 1
        else
            let v = d + oi + 2
            if opt = 53 then t <- ptrRead8 v
            if opt = 54 then netServer.[nd] <- readBE32 v
            if opt = 1 then netOfferMask.[nd] <- readBE32 v
            if opt = 3 then netOfferGw.[nd] <- readBE32 v
            if opt = 6 then netOfferDns.[nd] <- readBE32 v
            oi <- oi + 2 + ptrRead8 (d + oi + 1)
    t

let netOnDhcp (nd: int) (f: int) =
    let ihl = (ptrRead8 (f + 14) &&& 15) * 4
    let u = f + 14 + ihl
    let d = u + 8
    let n = netRd16 (u + 4) - 8
    if n > 240 && ptrRead8 d = 2 && readBE32 (d + 4) = netXid.[nd] then
        let yi = readBE32 (d + 16)
        let t = netDhcpOptions nd d n
        if t = 2 && netDhcp.[nd] = 1 then
            netOffer.[nd] <- yi
            netDhcp.[nd] <- 2
            netDhcpTries.[nd] <- 0
            netDhcpSend nd 3
            netDhcpAt.[nd] <- cpuRdtsc () + netMs 1000
        if t = 5 && netDhcp.[nd] = 2 then netDhcpBound nd
        if t = 6 && netDhcp.[nd] = 2 then netDhcpStart nd     // NAK: start over

// Tick: (re)send DISCOVER / REQUEST once a second while unbound
let netDhcpTick (nd: int) =
    let st = netDhcp.[nd]
    if (st = 1 || st = 2) && ndLinkUp.[nd] = 1 && cpuRdtsc () >= netDhcpAt.[nd] then
        netDhcpTries.[nd] <- netDhcpTries.[nd] + 1
        if st = 2 && netDhcpTries.[nd] > 4 then netDhcpStart nd
        else
            netDhcpSend nd (if st = 1 then 1 else 3)
            netDhcpAt.[nd] <- cpuRdtsc () + netMs 1000

// A VMM's virtio-net link: static 10.0.(100+n).1/24, no gateway, no DHCP
// n = the lowest vmnet index no live device holds: a VM that unregisters and
// comes back gets the same subnet.
let netVmFreeIdx () =
    let mutable n = 0
    let mutable found = 0
    while found = 0 do
        let mutable used = 0
        let mutable k = 0
        while k < ndCount do
            if ndGone.[k] = 0 && netVmIdx.[k] = n + 1 then used <- 1
            k <- k + 1
        if used = 0 then found <- 1 else n <- n + 1
    n

let netVmLink (nd: int) =
    let n = netVmFreeIdx ()
    netVmIdx.[nd] <- n + 1
    let ip = (10 <<< 24) ||| ((100 + n) <<< 8) ||| 1
    ndSetAddr nd ip 24 0 1
    netDhcp.[nd] <- 4
    netTag nd
    putS "vm link: static "
    netPutIp ip
    putS "/24\n"

// UDP in: DHCP replies to port 68 (others dropped for now)
let netOnUdp (nd: int) (f: int) =
    let ihl = (ptrRead8 (f + 14) &&& 15) * 4
    let u = f + 14 + ihl
    if netRd16 (u + 2) = 68 then netOnDhcp nd f
