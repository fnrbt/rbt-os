[<AutoOpen>]
module NdTest

// ============================================================================
// netdev test client: runs the same bring-up sequence on every registered
// NIC (igc, rtl8125, ...) through the netdev API only.  Per device:
//   wait link -> DHCP lease (QEMU user-net) -> ARP gateway -> ICMP ping ->
//   TCP bulk to the host peer (fakenic/harness/bulk_peer.py, port from
//   fw_cfg opt/fsc/nd_port): 16-hex-digit length + deterministic bytes out,
//   the same bytes XOR 0x5A back, every byte checked.  Optional soak
//   (opt/fsc/nd_soak seconds).  Then the per-device config goes into the
//   netdev IP table (ndSetAddr) and ndRoute is checked across devices.
// Ported from track I's igc_test.fs.  Prints "[ND<n>:<kind>] ..." lines.
// ============================================================================

let mutable ntNd = 0
let ntMask32 = (1 <<< 32) - 1

let ndKindName (k: int) =
    if k = ndKindVirtio then putS "virtio"
    elif k = ndKindIgc then putS "igc"
    elif k = ndKindRtl8125 then putS "rtl8125"
    elif k = ndKindVmNet then putS "vmnet"
    else putS "nic"

// "[ND<n>:<kind>] ": nd follows registration order, so hooks match the kind
let ntTag () =
    putS "[ND"
    putd ntNd
    putc 58
    ndKindName ndKind.[ntNd]
    putS "] "

let mutable ntIp0 = 0
let mutable ntIp1 = 0
let mutable ntIp2 = 0
let mutable ntIp3 = 0
let mutable ntGw0 = 10
let mutable ntGw1 = 0
let mutable ntGw2 = 2
let mutable ntGw3 = 2
let ntGwMac : int[] = Array.zeroCreate 6
let mutable ntGwMacKnown = 0
let mutable ntXid = 0x81250001
let mutable ntDhcpState = 0          // 0 none, 1 offered, 2 acked
let mutable ntOffer = 0              // packed offered IP
let mutable ntServer = 0             // packed server id
let mutable ntPingReplies = 0
let mutable ntTxDrops = 0

let ntMs (ms: int) = if tscPerUs > 0 then ms * 1000 * tscPerUs else ms * 1000000

let ntPutIp (a: int) (b: int) (c: int) (d: int) =
    putd a; putc 46; putd b; putc 46; putd c; putc 46; putd d

let rd16 (a: int) = (ptrRead8 a <<< 8) ||| ptrRead8 (a + 1)

// ---------------------------------------------------------------- frames out

let ntSend (buf: int) (len: int) (flags: int) =
    ndSetLen buf len
    ndSetFlags buf flags
    if ndSend ntNd buf = 0 then ntTxDrops <- ntTxDrops + 1


let ntEth (f: int) (dstMac: int) (ethType: int) =
    // dstMac: 0 = broadcast, 1 = gateway
    let mutable i = 0
    while i < 6 do
        ptrWrite8 (f + i) (if dstMac = 0 then 0xFF else ntGwMac.[i])
        ptrWrite8 (f + 6 + i) (ndMac ntNd i)
        i <- i + 1
    writeBE16 (f + 12) ethType

// IPv4 header at f+14; checksum left to the NIC (flag bit 0)
let ntIpHdr (f: int) (proto: int) (l4len: int) (d0: int) (d1: int) (d2: int) (d3: int) =
    let ip = f + 14
    ptrWrite8 ip 0x45
    ptrWrite8 (ip + 1) 0
    writeBE16 (ip + 2) (20 + l4len)
    writeBE16 (ip + 4) 0
    writeBE16 (ip + 6) 0x4000
    ptrWrite8 (ip + 8) 64
    ptrWrite8 (ip + 9) proto
    writeBE16 (ip + 10) 0
    ptrWrite8 (ip + 12) ntIp0; ptrWrite8 (ip + 13) ntIp1
    ptrWrite8 (ip + 14) ntIp2; ptrWrite8 (ip + 15) ntIp3
    ptrWrite8 (ip + 16) d0; ptrWrite8 (ip + 17) d1
    ptrWrite8 (ip + 18) d2; ptrWrite8 (ip + 19) d3

// Pseudo-header sum (with length), folded, not inverted: the NIC finishes it
let ntPseudo (proto: int) (l4len: int) (d0: int) (d1: int) (d2: int) (d3: int) =
    let mutable s = ((ntIp0 <<< 8) ||| ntIp1) + ((ntIp2 <<< 8) ||| ntIp3)
    s <- s + ((d0 <<< 8) ||| d1) + ((d2 <<< 8) ||| d3) + proto + l4len
    s <- (s &&& 0xFFFF) + (s >>> 16)
    s <- (s &&& 0xFFFF) + (s >>> 16)
    s

// ---------------------------------------------------------------- ARP

let ntArp (op: int) (dstMac: int) (tMacAddr: int) (t0: int) (t1: int) (t2: int) (t3: int) =
    let buf = ndBufAlloc ()
    if buf <> 0 then
        let f = ndFrame buf
        memzero f 64
        if dstMac = 2 then
            let mutable i = 0
            while i < 6 do
                ptrWrite8 (f + i) (ptrRead8 (tMacAddr + i))
                ptrWrite8 (f + 6 + i) (ndMac ntNd i)
                i <- i + 1
            writeBE16 (f + 12) 0x0806
        else ntEth f 0 0x0806
        let a = f + 14
        writeBE16 a 1
        writeBE16 (a + 2) 0x0800
        ptrWrite8 (a + 4) 6
        ptrWrite8 (a + 5) 4
        writeBE16 (a + 6) op
        let mutable j = 0
        while j < 6 do
            ptrWrite8 (a + 8 + j) (ndMac ntNd j)
            ptrWrite8 (a + 18 + j) (if dstMac = 2 then ptrRead8 (tMacAddr + j) else 0)
            j <- j + 1
        ptrWrite8 (a + 14) ntIp0; ptrWrite8 (a + 15) ntIp1
        ptrWrite8 (a + 16) ntIp2; ptrWrite8 (a + 17) ntIp3
        ptrWrite8 (a + 24) t0; ptrWrite8 (a + 25) t1
        ptrWrite8 (a + 26) t2; ptrWrite8 (a + 27) t3
        ntSend buf 60 0

let ntOnArp (f: int) =
    let a = f + 14
    let op = rd16 (a + 6)
    let s0 = ptrRead8 (a + 14)
    let s1 = ptrRead8 (a + 15)
    let s2 = ptrRead8 (a + 16)
    let s3 = ptrRead8 (a + 17)
    if op = 2 && s0 = ntGw0 && s1 = ntGw1 && s2 = ntGw2 && s3 = ntGw3 then
        let mutable i = 0
        while i < 6 do
            ntGwMac.[i] <- ptrRead8 (a + 8 + i)
            i <- i + 1
        ntGwMacKnown <- 1
    let isMe = ptrRead8 (a + 24) = ntIp0 && ptrRead8 (a + 25) = ntIp1 && ptrRead8 (a + 26) = ntIp2 && ptrRead8 (a + 27) = ntIp3
    if op = 1 && isMe && ntDhcpState = 2 then ntArp 2 2 (a + 8) s0 s1 s2 s3

// ---------------------------------------------------------------- DHCP

let ntDhcpSend (msgType: int) =
    let buf = ndBufAlloc ()
    if buf <> 0 then
        let f = ndFrame buf
        let udpLen = 8 + 300
        memzero f (14 + 20 + udpLen)
        ntEth f 0 0x0800
        ntIpHdr f 17 udpLen 255 255 255 255
        let u = f + 34
        writeBE16 u 68
        writeBE16 (u + 2) 67
        writeBE16 (u + 4) udpLen
        let d = u + 8
        ptrWrite8 d 1; ptrWrite8 (d + 1) 1; ptrWrite8 (d + 2) 6
        writeBE32 (d + 4) ntXid
        ptrWrite8 (d + 10) 0x80
        let mutable i = 0
        while i < 6 do
            ptrWrite8 (d + 28 + i) (ndMac ntNd i)
            i <- i + 1
        writeBE32 (d + 236) 0x63825363
        let o = d + 240
        ptrWrite8 o 53; ptrWrite8 (o + 1) 1; ptrWrite8 (o + 2) msgType
        ptrWrite8 (o + 3) 55; ptrWrite8 (o + 4) 3
        ptrWrite8 (o + 5) 1; ptrWrite8 (o + 6) 3; ptrWrite8 (o + 7) 6
        if msgType = 3 then
            ptrWrite8 (o + 8) 50; ptrWrite8 (o + 9) 4; writeBE32 (o + 10) ntOffer
            ptrWrite8 (o + 14) 54; ptrWrite8 (o + 15) 4; writeBE32 (o + 16) ntServer
            ptrWrite8 (o + 20) 255
        else ptrWrite8 (o + 8) 255
        // source address 0.0.0.0 until the lease; IP + UDP checksums by the NIC
        writeBE16 (u + 6) (ntPseudo 17 udpLen 255 255 255 255)
        ntSend buf (14 + 20 + udpLen) 3

let ntOnDhcp (f: int) =
    let u = f + 14 + (ptrRead8 (f + 14) &&& 0x0F) * 4
    let d = u + 8
    let n = rd16 (u + 4) - 8
    if ptrRead8 d = 2 && readBE32 (d + 4) = ntXid then
        let mutable t = 0
        let mutable oi = 240
        while oi < n && ptrRead8 (d + oi) <> 255 do
            let opt = ptrRead8 (d + oi)
            if opt = 0 then oi <- oi + 1
            else
                if opt = 53 then t <- ptrRead8 (d + oi + 2)
                if opt = 54 then ntServer <- readBE32 (d + oi + 2)
                if opt = 3 then
                    ntGw0 <- ptrRead8 (d + oi + 2); ntGw1 <- ptrRead8 (d + oi + 3)
                    ntGw2 <- ptrRead8 (d + oi + 4); ntGw3 <- ptrRead8 (d + oi + 5)
                oi <- oi + 2 + ptrRead8 (d + oi + 1)
        if t = 2 && ntDhcpState = 0 then
            ntOffer <- readBE32 (d + 16)
            ntDhcpState <- 1
        if t = 5 && ntDhcpState = 1 then
            let y = readBE32 (d + 16)
            ntIp0 <- (y >>> 24) &&& 0xFF; ntIp1 <- (y >>> 16) &&& 0xFF
            ntIp2 <- (y >>> 8) &&& 0xFF; ntIp3 <- y &&& 0xFF
            ntDhcpState <- 2

// ---------------------------------------------------------------- ICMP

let ntPing (seq: int) =
    let buf = ndBufAlloc ()
    if buf <> 0 then
        let f = ndFrame buf
        let l4 = 8 + 32
        ntEth f 1 0x0800
        ntIpHdr f 1 l4 ntGw0 ntGw1 ntGw2 ntGw3
        let c = f + 34
        ptrWrite8 c 8; ptrWrite8 (c + 1) 0
        writeBE16 (c + 2) 0
        writeBE16 (c + 4) 0x8125
        writeBE16 (c + 6) seq
        let mutable i = 0
        while i < 32 do
            ptrWrite8 (c + 8 + i) (0x40 + i)
            i <- i + 1
        writeBE16 (c + 2) (ipChecksum c l4)
        ntSend buf (14 + 20 + l4) 1

let ntOnIcmp (f: int) =
    let c = f + 14 + (ptrRead8 (f + 14) &&& 0x0F) * 4
    if ptrRead8 c = 0 && rd16 (c + 4) = 0x8125 then ntPingReplies <- ntPingReplies + 1

// ---------------------------------------------------------------- TCP bulk

let mutable ntBulk = 256 * 1024  // data bytes per connection
let ntMss = 1460
let mutable ntLocalPort = 40226
let mutable ntPeerPort = 0
let mutable ntTcpState = 0       // 0 closed, 1 syn-sent, 2 established, 3 peer FIN seen
let mutable ntIss = 0x81250000
let mutable ntSndUna = 0         // stream offsets (0 = first byte after SYN)
let mutable ntSndNxt = 0
let mutable ntPeerWin = 0
let mutable ntIrs = 0
let mutable ntRcvd = 0           // response bytes received in order
let mutable ntRcvErr = 0
let mutable ntAckDue = 0
let mutable ntDupData = 0

let mutable ntStreamLen = 16 + ntBulk

// Deterministic payload; fakenic/multi/nic/host.sh recomputes it in Python
let ntDataByte (i: int) = (((i * 0x7E3779B1) >>> 16) ^^^ (i >>> 8)) &&& 0xFF

let ntHexDigit (v: int) = if v < 10 then 48 + v else 87 + v

let ntStreamByte (k: int) =
    if k < 16 then ntHexDigit ((ntBulk >>> ((15 - k) * 4)) &&& 0xF)
    else ntDataByte (k - 16)

let ntTcpSeg (flags: int) (off: int) (len: int) =
    let buf = ndBufAlloc ()
    if buf <> 0 then
        let f = ndFrame buf
        let l4 = 20 + len
        ntEth f 1 0x0800
        ntIpHdr f 6 l4 ntGw0 ntGw1 ntGw2 ntGw3
        let t = f + 34
        writeBE16 t ntLocalPort
        writeBE16 (t + 2) ntPeerPort
        let seqOff = if flags &&& 2 <> 0 then 0 else 1 + off
        writeBE32 (t + 4) ((ntIss + seqOff) &&& ntMask32)
        writeBE32 (t + 8) (if ntTcpState >= 2 then (ntIrs + 1 + ntRcvd + (if ntTcpState = 3 then 1 else 0)) &&& ntMask32 else 0)
        ptrWrite8 (t + 12) 0x50
        ptrWrite8 (t + 13) flags
        writeBE16 (t + 14) 65535
        writeBE16 (t + 18) 0
        let mutable i = 0
        while i < len do
            ptrWrite8 (t + 20 + i) (ntStreamByte (off + i))
            i <- i + 1
        writeBE16 (t + 16) (ntPseudo 6 l4 ntGw0 ntGw1 ntGw2 ntGw3)
        ntSend buf (14 + 20 + l4) 3

let ntTcpAckNow () =
    ntTcpSeg 0x10 ntSndNxt 0
    ntAckDue <- 0

let ntOnTcpData (t: int) (hl: int) (dlen: int) (seq: int) =
    let expect = (ntIrs + 1 + ntRcvd) &&& ntMask32
    if dlen > 0 then
        if seq = expect then
            let mutable i = 0
            while i < dlen do
                if ptrRead8 (t + hl + i) <> (ntDataByte (ntRcvd + i) ^^^ 0x5A) then ntRcvErr <- ntRcvErr + 1
                i <- i + 1
            ntRcvd <- ntRcvd + dlen
            ntAckDue <- ntAckDue + 1
            if ntAckDue >= 2 then ntTcpAckNow ()
        else
            ntDupData <- ntDupData + 1
            ntTcpAckNow ()

let ntOnTcp (f: int) =
    let t = f + 14 + (ptrRead8 (f + 14) &&& 0x0F) * 4
    let ipLen = rd16 (f + 16)
    let ihl = (ptrRead8 (f + 14) &&& 0x0F) * 4
    if rd16 t = ntPeerPort && rd16 (t + 2) = ntLocalPort then
        let seq = readBE32 (t + 4)
        let ack = readBE32 (t + 8)
        let fl = ptrRead8 (t + 13)
        let hl = (ptrRead8 (t + 12) >>> 4) * 4
        let dlen = ipLen - ihl - hl
        ntPeerWin <- rd16 (t + 14)
        if fl &&& 4 <> 0 then
            ntTag (); putS "tcp RST from peer\n"
            ntTcpState <- 9
        elif ntTcpState = 1 && (fl &&& 0x12) = 0x12 then
            ntIrs <- seq
            ntTcpState <- 2
            ntTcpAckNow ()
        elif ntTcpState >= 2 then
            if fl &&& 0x10 <> 0 then
                let a = (ack - ntIss - 1 + (1 <<< 32)) &&& ntMask32
                if a > ntSndUna && a <= ntStreamLen + 1 then ntSndUna <- a
            ntOnTcpData t hl dlen seq
            if fl &&& 1 <> 0 && seq + dlen = ((ntIrs + 1 + ntRcvd) &&& ntMask32) && ntTcpState = 2 then
                ntTcpState <- 3
                ntTcpAckNow ()

// ---------------------------------------------------------------- RX dispatch

let ntIsMe (f: int) =
    if ntDhcpState < 2 then 1
    elif ptrRead8 (f + 30) = ntIp0 && ptrRead8 (f + 31) = ntIp1 && ptrRead8 (f + 32) = ntIp2 && ptrRead8 (f + 33) = ntIp3 then 1
    else 0

let ntOnIp (f: int) (flags: int) =
    if flags &&& 12 <> 0 then ntTag (); putS "warn: rx checksum error flagged\n"
    else
        let proto = ptrRead8 (f + 23)
        if ntIsMe f = 1 then
            if proto = 17 && rd16 (f + 34 + 2) = 68 then ntOnDhcp f
            if proto = 1 then ntOnIcmp f
            if proto = 6 then ntOnTcp f

let ntOnOwnFrame (buf: int) =
    let f = ndFrame buf
    let et = rd16 (f + 12)
    if et = 0x0806 then ntOnArp f
    if et = 0x0800 then ntOnIp f (ndFlags buf)
    bufRelease buf

// Handle everything received within ms milliseconds (returns early if none)
// frames for other devices (not under test right now) are dropped
let ntOnFrame (buf: int) =
    if ndDevOf buf <> ntNd then bufRelease buf
    else ntOnOwnFrame buf

// The stack's wait: registrations, link/stats events and frames of every
// device (ndStackEvent).  Built per call: an event kept in a module global
// would point into this proc's GC heap from outside it.
let ntPump (ms: int) =
    let r = sync (ndStackEvent ()) (ntMs ms)
    if r > 0 then ntOnFrame r
    let mutable more = 1
    while more = 1 do
        let b = ndStackPoll ()
        if b > 0 then ntOnFrame b else more <- 0

let ntRunFor (ms: int) =
    let deadline = cpuRdtsc () + ntMs ms
    while cpuRdtsc () < deadline do
        ntPump 5

// ---------------------------------------------------------------- steps

let ntWaitLink () =
    let mutable i = 0
    while ndLinkUp.[ntNd] = 0 && i < 100 do
        ntRunFor 100
        i <- i + 1
    ndLinkUp.[ntNd]

let ntDhcp () =
    ntTag (); putS "dhcp discover\n"
    let mutable tries = 0
    while ntDhcpState < 2 && tries < 5 do
        if ntDhcpState = 0 then ntDhcpSend 1
        let mutable w = 0
        while ntDhcpState = 0 && w < 20 do
            ntPump 50
            w <- w + 1
        if ntDhcpState = 1 then
            ntDhcpSend 3
            let mutable w2 = 0
            while ntDhcpState = 1 && w2 < 20 do
                ntPump 50
                w2 <- w2 + 1
        tries <- tries + 1
    if ntDhcpState = 2 then
        ntTag (); putS "dhcp lease "
        ntPutIp ntIp0 ntIp1 ntIp2 ntIp3
        putS " router "
        ntPutIp ntGw0 ntGw1 ntGw2 ntGw3
        nl ()
        1
    else
        ntTag (); putS "FAIL dhcp: no lease\n"
        0

let ntResolveGw () =
    let mutable tries = 0
    while ntGwMacKnown = 0 && tries < 10 do
        ntArp 1 0 0 ntGw0 ntGw1 ntGw2 ntGw3
        let mutable w = 0
        while ntGwMacKnown = 0 && w < 10 do
            ntPump 20
            w <- w + 1
        tries <- tries + 1
    ntGwMacKnown

let ntPingTest () =
    let mutable sent = 0
    while sent < 4 do
        let before = ntPingReplies
        let t0 = cpuRdtsc ()
        ntPing sent
        let mutable w = 0
        while ntPingReplies = before && w < 50 do
            ntPump 20
            w <- w + 1
        if ntPingReplies > before then
            ntTag (); putS "ping "
            ntPutIp ntGw0 ntGw1 ntGw2 ntGw3
            putS " seq="
            putd sent
            putS " ok us="
            putd (if tscPerUs > 0 then (cpuRdtsc () - t0) / tscPerUs else 0)
            nl ()
        sent <- sent + 1
    ntTag (); putS "ping summary "
    putd ntPingReplies
    putS "/4\n"
    ntPingReplies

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

// Bulk peer port: per device kind (several NIC hooks in one boot), else common
let ntReadPort () =
    let k = ndKind.[ntNd]
    let mutable p = 0
    if k = ndKindRtl8125 then p <- ntReadCfgNum "opt/fsc/nd_port_rtl8125"
    if k = ndKindIgc then p <- ntReadCfgNum "opt/fsc/nd_port_igc"
    if k = ndKindVirtio then p <- ntReadCfgNum "opt/fsc/nd_port_virtio"
    if p = 0 then p <- ntReadCfgNum "opt/fsc/nd_port"
    p

// Send whatever the window allows (go-back-N on timeout)
let ntTcpSendSome () =
    let win = if ntPeerWin < ntMss then ntMss else ntPeerWin
    let limit = if win > 16 * ntMss then 16 * ntMss else win
    let mutable go = 1
    while go = 1 && ntSndNxt < ntStreamLen && ntSndNxt - ntSndUna < limit do
        let n0 = ntStreamLen - ntSndNxt
        let n = if n0 > ntMss then ntMss else n0
        ntTcpSeg 0x18 ntSndNxt n
        ntSndNxt <- ntSndNxt + n

// Fresh connection state: new local port and ISS each time
let ntTcpReset (bulk: int) =
    ntBulk <- bulk
    ntStreamLen <- 16 + bulk
    ntLocalPort <- ntLocalPort + 1
    ntIss <- (ntIss + 0x01000000) &&& ntMask32
    ntTcpState <- 0
    ntSndUna <- 0
    ntSndNxt <- 0
    ntPeerWin <- 0
    ntIrs <- 0
    ntRcvd <- 0
    ntRcvErr <- 0
    ntAckDue <- 0
    ntDupData <- 0

let ntTcpTest () =
    ntPeerPort <- ntReadPort ()
    if ntPeerPort = 0 then
        ntTag (); putS "tcp skipped: no opt/fsc/nd_port\n"
        1
    else
    ntTag (); putS "tcp connect "
    ntPutIp ntGw0 ntGw1 ntGw2 ntGw3
    putc 58
    putd ntPeerPort
    nl ()
    let t0 = cpuRdtsc ()
    ntTcpState <- 1
    let mutable tries = 0
    while ntTcpState = 1 && tries < 10 do
        ntTcpSeg 0x02 0 0
        let mutable w = 0
        while ntTcpState = 1 && w < 25 do
            ntPump 20
            w <- w + 1
        tries <- tries + 1
    if ntTcpState <> 2 then
        ntTag (); putS "FAIL tcp: no SYN-ACK\n"
        0
    else
    // send the stream, collect the echo; stall timer for go-back-N
    let mutable lastProgress = cpuRdtsc ()
    let mutable lastUna = 0
    let mutable lastRcvd = 0
    let mutable stalls = 0
    let limitTsc = cpuRdtsc () + ntMs 60000
    while (ntSndUna < ntStreamLen || ntRcvd < ntBulk) && ntTcpState = 2 && cpuRdtsc () < limitTsc do
        ntTcpSendSome ()
        ntPump 10
        if ntAckDue > 0 then ntTcpAckNow ()
        if ntSndUna <> lastUna || ntRcvd <> lastRcvd then
            lastUna <- ntSndUna
            lastRcvd <- ntRcvd
            lastProgress <- cpuRdtsc ()
        elif cpuRdtsc () - lastProgress > ntMs 300 then
            ntSndNxt <- ntSndUna
            stalls <- stalls + 1
            lastProgress <- cpuRdtsc ()
            ntTcpAckNow ()
    // close: wait for the peer's FIN, then send ours
    let mutable w = 0
    while ntTcpState = 2 && w < 50 do
        ntPump 20
        w <- w + 1
    ntTcpSeg 0x11 ntStreamLen 0
    ntRunFor 50
    let us = if tscPerUs > 0 then (cpuRdtsc () - t0) / tscPerUs else 0
    ntTag (); putS "tcp bulk sent="
    // data bytes acked (excludes the 16-byte length header and the FIN)
    putd (if ntSndUna - 16 > ntBulk then ntBulk else ntSndUna - 16)
    putS " recv="
    putd ntRcvd
    putS " errors="
    putd ntRcvErr
    putS " retrans="
    putd stalls
    putS " ooo="
    putd ntDupData
    putS " us="
    putd us
    nl ()
    if ntSndUna >= ntStreamLen && ntRcvd = ntBulk && ntRcvErr = 0 then 1 else 0

// Soak (fw_cfg opt/fsc/nd_soak = seconds): back-to-back 1 MiB TCP
// connections, both directions, for that long. Survives link flaps (the
// host toggles the link): each connection waits for link first, stalls
// are retransmitted go-back-N. Every connection must complete intact.
let mutable ntSoakConns = 0
let mutable ntSoakFails = 0
let mutable ntSoakBytes = 0

let ntSoakOne () =
    let mutable w = 0
    while ndLinkUp.[ntNd] = 0 && w < 300 do
        ntRunFor 100
        w <- w + 1
    ntTcpReset (1024 * 1024)
    let r = ntTcpTest ()
    ntSoakConns <- ntSoakConns + 1
    if r = 1 then ntSoakBytes <- ntSoakBytes + ntBulk
    else
        ntSoakFails <- ntSoakFails + 1
        ntTcpSeg 0x14 ntSndNxt 0     // RST: free the peer for the next connection
        ntRunFor 20

let ntSoak (secs: int) =
    ntTag (); putS "soak start secs="
    putd secs
    nl ()
    let t0 = cpuRdtsc ()
    let endTsc = t0 + ntMs (secs * 1000)
    while cpuRdtsc () < endTsc && ntSoakFails < 3 do
        ntSoakOne ()
    let el = if tscPerUs > 0 then (cpuRdtsc () - t0) / (tscPerUs * 1000000) else 0
    ntTag (); putS "soak done secs="
    putd el
    putS " conns="
    putd ntSoakConns
    putS " fails="
    putd ntSoakFails
    putS " bytes="
    putd ntSoakBytes
    putS " linkdowns="
    putd ndLinkFlaps.[ntNd]
    nl ()
    if ntSoakFails = 0 && ntSoakConns > 0 then 1 else 0

let ntPack (a: int) (b: int) (c: int) (d: int) = (a <<< 24) ||| (b <<< 16) ||| (c <<< 8) ||| d

// Fresh per-device state (a test pass per NIC)
let ntResetDev (nd: int) =
    ntNd <- nd
    ntIp0 <- 0; ntIp1 <- 0; ntIp2 <- 0; ntIp3 <- 0
    ntGw0 <- 10; ntGw1 <- 0; ntGw2 <- 2; ntGw3 <- 2
    ntGwMacKnown <- 0
    ntDhcpState <- 0
    ntPingReplies <- 0
    ntXid <- 0x52500001 + nd * 256
    ntLocalPort <- 40000 + nd * 1000
    ntTcpReset (256 * 1024)

let ntStats () =
    let g = ndStatsGen.[ntNd]
    ndControl ntNd ndCtlStats 0 |> ignore
    let mutable w = 0
    while ndStatsGen.[ntNd] = g && w < 20 do
        ntPump 10
        w <- w + 1
    ntTag ()
    putS "driver rx="
    putd ndRxFrames.[ntNd]
    putS " tx="
    putd ndTxFrames.[ntNd]
    putS " rxdrop="
    putd ndRxDrops.[ntNd]
    putS " irqs="
    putd ndIrqs.[ntNd]
    putS " lost="
    putd ndLost.[ntNd]
    nl ()
    ntTag ()
    putS "stats link_flaps="
    putd ndLinkFlaps.[ntNd]
    putS " nd_txdrop="
    putd ndTxDrops.[ntNd]
    putS " nd_rxdrop="
    putd ndRxDrops.[ntNd]
    putS " test_txdrop="
    putd ntTxDrops
    nl ()

let ntPutMac () =
    let mutable i = 0
    while i < 6 do
        putx8 ntGwMac.[i]
        if i < 5 then putc 58
        i <- i + 1

// A VMM's virtio-net link (kind vmnet): our end is static 10.0.(100+n).1/24,
// n = the vmnet link's order, no gateway, no DHCP.  The guest (10.0.(100+n).2)
// runs its own checks, so here it only gets its address.
let mutable ntVmLinks = 0
let ntVmLink (nd: int) =
    let n = ntVmLinks
    ntVmLinks <- ntVmLinks + 1
    let ip = (10 <<< 24) ||| ((100 + n) <<< 8) ||| 1
    ndSetAddr nd ip 24 0 1
    ntTag ()
    putS "vm link: static 10.0."
    putd (100 + n)
    putS ".1/24\n"
    1

let ntTestNic (nd: int) =
    ntResetDev nd
    let mutable ok = 1
    ntTag ()
    putS "test start kind="
    putd ndKind.[nd]
    nl ()
    if ntWaitLink () = 0 then
        ntTag ()
        putS "FAIL no link\n"
        ok <- 0
    else
        ntTag ()
        putS "link up mbps="
        putd ndLinkMbps.[nd]
        nl ()
    if ok = 1 then ok <- ntDhcp ()
    if ok = 1 then
        ndSetAddr nd (ntPack ntIp0 ntIp1 ntIp2 ntIp3) 24 (ntPack ntGw0 ntGw1 ntGw2 ntGw3) 2
        if ntResolveGw () = 0 then
            ntTag ()
            putS "FAIL arp: gateway did not answer\n"
            ok <- 0
        else
            ntTag ()
            putS "arp gateway "
            ntPutMac ()
            nl ()
    if ok = 1 then
        if ntPingTest () < 3 then ok <- 0
    if ok = 1 then ok <- ntTcpTest ()
    let soak = ntReadCfgNum "opt/fsc/nd_soak"
    if ok = 1 && soak > 0 then ok <- ntSoak soak
    ntStats ()
    // a lost interrupt is a driver/device bug even if the watchdog recovered
    if ndLost.[ntNd] > 0 then
        ntTag ()
        putS "FAIL lost interrupts="
        putd ndLost.[ntNd]
        nl ()
        ok <- 0
    ntTag ()
    if ok = 1 then putS "TEST PASS\n" else putS "TEST FAIL\n"
    ok

let ntTestDev (nd: int) =
    if ndKind.[nd] = ndKindVmNet then ntVmLink nd else ntTestNic nd

// Routing across devices: each device's own subnet routes to it, anything
// else to the default route's device.
let ntRouteCheck () =
    let mutable ok = 1
    let mutable nd = 0
    while nd < ndCount do
        if ndConfigured.[nd] <> 0 then
            let r = ndRoute (ndIp.[nd] ||| 1)
            if r < 0 || (r >>> 32) <> nd then ok <- 0
        nd <- nd + 1
    putS "[ND] route check devices="
    putd ndCount
    putS " default="
    putd ndDefault
    if ok = 1 then putS " ok\n" else putS " FAIL\n"
    ok

// Devices register asynchronously: wait until at least one has, and no new
// one arrived for a second (at most 10 s).
let ntAwaitDevices () =
    let mutable quiet = 0
    let mutable waited = 0
    let mutable last = 0
    while waited < 100 && (ndCount = 0 || quiet < 10) do
        ntPump 100
        if ndCount <> last then
            last <- ndCount
            quiet <- 0
        else quiet <- quiet + 1
        waited <- waited + 1
    ndCount

let ndTestRun () =
    let mutable pass = 0
    let mutable nd = 0
    while nd < ndCount do
        pass <- pass + ntTestDev nd
        nd <- nd + 1
    let r = ntRouteCheck ()
    putS "[ND] summary devices="
    putd ndCount
    putS " pass="
    putd pass
    nl ()
    if pass = ndCount && ndCount > 0 && r = 1 then putS "[ND] ALL PASS\n" else putS "[ND] FAIL\n"

let ndTestProc () =
    ntAwaitDevices () |> ignore
    if ndCount = 0 then putS "[ND] no network devices registered: idle\n"
    else ndTestRun ()

// kernel.fs hook (after every NIC driver's boot hook): one test client
let ndTestBoot () =
    let p = spawn (fun () -> ndTestProc ())
    putS "[ND] test client pid="
    putd p
    nl ()
