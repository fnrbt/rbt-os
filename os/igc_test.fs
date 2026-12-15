[<AutoOpen>]
module IgcTest

// ============================================================================
// I226 bring-up test client: talks to the driver ONLY through its four
// rings (tx / rx / ctl / st, see igc.fs) and buf handles - no shared
// globals - so it is also the reference for wiring the real stack
// (net/udp/tcp) to igc.  MAC, link state and driver stats arrive as
// status bufs on st.
//   DHCP lease from QEMU user-net -> ARP gateway -> ICMP ping ->
//   TCP bulk to the host peer (fakenic/harness/bulk_peer.py, port from
//   fw_cfg opt/fsc/igc_port): 16-hex-digit length + deterministic bytes out,
//   the same bytes XOR 0x5A back, every byte checked.
// Prints "[I226] ..." lines for the multi harness (fakenic/multi/nic).
// ============================================================================

let mutable itIp0 = 0
let mutable itIp1 = 0
let mutable itIp2 = 0
let mutable itIp3 = 0
let mutable itGw0 = 10
let mutable itGw1 = 0
let mutable itGw2 = 2
let mutable itGw3 = 2
let mutable itGwMac = 0             // 48-bit, nicStMac layout
let itGwMacByte (i: int) = nicMacByte itGwMac i
// Client-private copies of the driver's state (from status bufs)
let mutable itTx = 0
let mutable itRx = 0
let mutable itCtl = 0
let mutable itSt = 0
let mutable itMac = 0
let mutable itLinkUp = 0
let mutable itLinkDowns = 0
let mutable itDrvTx = 0
let mutable itDrvRx = 0
let mutable itDrvRxDrops = 0
let mutable itDrvIrqs = 0
let mutable itDrvLost = 0
let mutable itStatsSeen = 0
let itMacB (i: int) = nicMacByte itMac i
let mutable itGwMacKnown = 0
let mutable itXid = 0x12260001
let mutable itDhcpState = 0          // 0 none, 1 offered, 2 acked
let mutable itOffer = 0              // packed offered IP
let mutable itServer = 0             // packed server id
let mutable itPingReplies = 0
let mutable itTxDrops = 0

let itMs (ms: int) = if tscPerUs > 0 then ms * 1000 * tscPerUs else ms * 1000000

let itPutIp (a: int) (b: int) (c: int) (d: int) =
    putd a; putc 46; putd b; putc 46; putd c; putc 46; putd d

let rd16 (a: int) = (ptrRead8 a <<< 8) ||| ptrRead8 (a + 1)

// ---------------------------------------------------------------- frames out

let itSend (buf: int) (len: int) (flags: int) =
    nicSetFrameLen buf len
    nicSetFlags buf flags
    if ringTryWriteWake itTx buf = 0 then
        itTxDrops <- itTxDrops + 1
        nicBufRelease buf

let itEth (f: int) (dstMac: int) (ethType: int) =
    // dstMac: 0 = broadcast, 1 = gateway
    let mutable i = 0
    while i < 6 do
        ptrWrite8 (f + i) (if dstMac = 0 then 0xFF else itGwMacByte i)
        ptrWrite8 (f + 6 + i) (itMacB i)
        i <- i + 1
    writeBE16 (f + 12) ethType

// IPv4 header at f+14; checksum left to the NIC (flag bit 0)
let itIpHdr (f: int) (proto: int) (l4len: int) (d0: int) (d1: int) (d2: int) (d3: int) =
    let ip = f + 14
    ptrWrite8 ip 0x45
    ptrWrite8 (ip + 1) 0
    writeBE16 (ip + 2) (20 + l4len)
    writeBE16 (ip + 4) 0
    writeBE16 (ip + 6) 0x4000
    ptrWrite8 (ip + 8) 64
    ptrWrite8 (ip + 9) proto
    writeBE16 (ip + 10) 0
    ptrWrite8 (ip + 12) itIp0; ptrWrite8 (ip + 13) itIp1
    ptrWrite8 (ip + 14) itIp2; ptrWrite8 (ip + 15) itIp3
    ptrWrite8 (ip + 16) d0; ptrWrite8 (ip + 17) d1
    ptrWrite8 (ip + 18) d2; ptrWrite8 (ip + 19) d3

// Pseudo-header sum (with length), folded, not inverted: the NIC finishes it
let itPseudo (proto: int) (l4len: int) (d0: int) (d1: int) (d2: int) (d3: int) =
    let mutable s = ((itIp0 <<< 8) ||| itIp1) + ((itIp2 <<< 8) ||| itIp3)
    s <- s + ((d0 <<< 8) ||| d1) + ((d2 <<< 8) ||| d3) + proto + l4len
    s <- (s &&& 0xFFFF) + (s >>> 16)
    s <- (s &&& 0xFFFF) + (s >>> 16)
    s

// ---------------------------------------------------------------- ARP

let itArp (op: int) (dstMac: int) (tMacAddr: int) (t0: int) (t1: int) (t2: int) (t3: int) =
    let buf = nicBufAlloc ()
    if buf <> 0 then
        let f = nicFrame buf
        memzero f 64
        if dstMac = 2 then
            let mutable i = 0
            while i < 6 do
                ptrWrite8 (f + i) (ptrRead8 (tMacAddr + i))
                ptrWrite8 (f + 6 + i) (itMacB i)
                i <- i + 1
            writeBE16 (f + 12) 0x0806
        else itEth f 0 0x0806
        let a = f + 14
        writeBE16 a 1
        writeBE16 (a + 2) 0x0800
        ptrWrite8 (a + 4) 6
        ptrWrite8 (a + 5) 4
        writeBE16 (a + 6) op
        let mutable j = 0
        while j < 6 do
            ptrWrite8 (a + 8 + j) (itMacB j)
            ptrWrite8 (a + 18 + j) (if dstMac = 2 then ptrRead8 (tMacAddr + j) else 0)
            j <- j + 1
        ptrWrite8 (a + 14) itIp0; ptrWrite8 (a + 15) itIp1
        ptrWrite8 (a + 16) itIp2; ptrWrite8 (a + 17) itIp3
        ptrWrite8 (a + 24) t0; ptrWrite8 (a + 25) t1
        ptrWrite8 (a + 26) t2; ptrWrite8 (a + 27) t3
        itSend buf 60 0

let itOnArp (f: int) =
    let a = f + 14
    let op = rd16 (a + 6)
    let s0 = ptrRead8 (a + 14)
    let s1 = ptrRead8 (a + 15)
    let s2 = ptrRead8 (a + 16)
    let s3 = ptrRead8 (a + 17)
    if op = 2 && s0 = itGw0 && s1 = itGw1 && s2 = itGw2 && s3 = itGw3 then
        let mutable m = 0
        let mutable i = 0
        while i < 6 do
            m <- m ||| (ptrRead8 (a + 8 + i) <<< (i * 8))
            i <- i + 1
        itGwMac <- m
        itGwMacKnown <- 1
    let isMe = ptrRead8 (a + 24) = itIp0 && ptrRead8 (a + 25) = itIp1 && ptrRead8 (a + 26) = itIp2 && ptrRead8 (a + 27) = itIp3
    if op = 1 && isMe && itDhcpState = 2 then itArp 2 2 (a + 8) s0 s1 s2 s3

// ---------------------------------------------------------------- DHCP

let itDhcpSend (msgType: int) =
    let buf = nicBufAlloc ()
    if buf <> 0 then
        let f = nicFrame buf
        let udpLen = 8 + 300
        memzero f (14 + 20 + udpLen)
        itEth f 0 0x0800
        itIpHdr f 17 udpLen 255 255 255 255
        let u = f + 34
        writeBE16 u 68
        writeBE16 (u + 2) 67
        writeBE16 (u + 4) udpLen
        let d = u + 8
        ptrWrite8 d 1; ptrWrite8 (d + 1) 1; ptrWrite8 (d + 2) 6
        writeBE32 (d + 4) itXid
        ptrWrite8 (d + 10) 0x80
        let mutable i = 0
        while i < 6 do
            ptrWrite8 (d + 28 + i) (itMacB i)
            i <- i + 1
        writeBE32 (d + 236) 0x63825363
        let o = d + 240
        ptrWrite8 o 53; ptrWrite8 (o + 1) 1; ptrWrite8 (o + 2) msgType
        ptrWrite8 (o + 3) 55; ptrWrite8 (o + 4) 3
        ptrWrite8 (o + 5) 1; ptrWrite8 (o + 6) 3; ptrWrite8 (o + 7) 6
        if msgType = 3 then
            ptrWrite8 (o + 8) 50; ptrWrite8 (o + 9) 4; writeBE32 (o + 10) itOffer
            ptrWrite8 (o + 14) 54; ptrWrite8 (o + 15) 4; writeBE32 (o + 16) itServer
            ptrWrite8 (o + 20) 255
        else ptrWrite8 (o + 8) 255
        // source address 0.0.0.0 until the lease; IP + UDP checksums by the NIC
        writeBE16 (u + 6) (itPseudo 17 udpLen 255 255 255 255)
        itSend buf (14 + 20 + udpLen) 3

let itOnDhcp (f: int) =
    let u = f + 14 + (ptrRead8 (f + 14) &&& 0x0F) * 4
    let d = u + 8
    let n = rd16 (u + 4) - 8
    if ptrRead8 d = 2 && readBE32 (d + 4) = itXid then
        let mutable t = 0
        let mutable oi = 240
        while oi < n && ptrRead8 (d + oi) <> 255 do
            let opt = ptrRead8 (d + oi)
            if opt = 0 then oi <- oi + 1
            else
                if opt = 53 then t <- ptrRead8 (d + oi + 2)
                if opt = 54 then itServer <- readBE32 (d + oi + 2)
                if opt = 3 then
                    itGw0 <- ptrRead8 (d + oi + 2); itGw1 <- ptrRead8 (d + oi + 3)
                    itGw2 <- ptrRead8 (d + oi + 4); itGw3 <- ptrRead8 (d + oi + 5)
                oi <- oi + 2 + ptrRead8 (d + oi + 1)
        if t = 2 && itDhcpState = 0 then
            itOffer <- readBE32 (d + 16)
            itDhcpState <- 1
        if t = 5 && itDhcpState = 1 then
            let y = readBE32 (d + 16)
            itIp0 <- (y >>> 24) &&& 0xFF; itIp1 <- (y >>> 16) &&& 0xFF
            itIp2 <- (y >>> 8) &&& 0xFF; itIp3 <- y &&& 0xFF
            itDhcpState <- 2

// ---------------------------------------------------------------- ICMP

let itPing (seq: int) =
    let buf = nicBufAlloc ()
    if buf <> 0 then
        let f = nicFrame buf
        let l4 = 8 + 32
        itEth f 1 0x0800
        itIpHdr f 1 l4 itGw0 itGw1 itGw2 itGw3
        let c = f + 34
        ptrWrite8 c 8; ptrWrite8 (c + 1) 0
        writeBE16 (c + 2) 0
        writeBE16 (c + 4) 0x1226
        writeBE16 (c + 6) seq
        let mutable i = 0
        while i < 32 do
            ptrWrite8 (c + 8 + i) (0x40 + i)
            i <- i + 1
        writeBE16 (c + 2) (ipChecksum c l4)
        itSend buf (14 + 20 + l4) 1

let itOnIcmp (f: int) =
    let c = f + 14 + (ptrRead8 (f + 14) &&& 0x0F) * 4
    if ptrRead8 c = 0 && rd16 (c + 4) = 0x1226 then itPingReplies <- itPingReplies + 1

// ---------------------------------------------------------------- TCP bulk

let mutable itBulk = 256 * 1024  // data bytes per connection
let itMss = 1460
let mutable itLocalPort = 40226
let mutable itPeerPort = 0
let mutable itTcpState = 0       // 0 closed, 1 syn-sent, 2 established, 3 peer FIN seen
let mutable itIss = 0x12260000
let mutable itSndUna = 0         // stream offsets (0 = first byte after SYN)
let mutable itSndNxt = 0
let mutable itPeerWin = 0
let mutable itIrs = 0
let mutable itRcvd = 0           // response bytes received in order
let mutable itRcvErr = 0
let mutable itAckDue = 0
let mutable itDupData = 0

let mutable itStreamLen = 16 + itBulk

// Deterministic payload; fakenic/multi/nic/host.sh recomputes it in Python
let itDataByte (i: int) = (((i * 0x7E3779B1) >>> 16) ^^^ (i >>> 8)) &&& 0xFF

let itHexDigit (v: int) = if v < 10 then 48 + v else 87 + v

let itStreamByte (k: int) =
    if k < 16 then itHexDigit ((itBulk >>> ((15 - k) * 4)) &&& 0xF)
    else itDataByte (k - 16)

let itTcpSeg (flags: int) (off: int) (len: int) =
    let buf = nicBufAlloc ()
    if buf <> 0 then
        let f = nicFrame buf
        let l4 = 20 + len
        itEth f 1 0x0800
        itIpHdr f 6 l4 itGw0 itGw1 itGw2 itGw3
        let t = f + 34
        writeBE16 t itLocalPort
        writeBE16 (t + 2) itPeerPort
        let seqOff = if flags &&& 2 <> 0 then 0 else 1 + off
        writeBE32 (t + 4) ((itIss + seqOff) &&& igcMask32)
        writeBE32 (t + 8) (if itTcpState >= 2 then (itIrs + 1 + itRcvd + (if itTcpState = 3 then 1 else 0)) &&& igcMask32 else 0)
        ptrWrite8 (t + 12) 0x50
        ptrWrite8 (t + 13) flags
        writeBE16 (t + 14) 65535
        writeBE16 (t + 18) 0
        let mutable i = 0
        while i < len do
            ptrWrite8 (t + 20 + i) (itStreamByte (off + i))
            i <- i + 1
        writeBE16 (t + 16) (itPseudo 6 l4 itGw0 itGw1 itGw2 itGw3)
        itSend buf (14 + 20 + l4) 3

let itTcpAckNow () =
    itTcpSeg 0x10 itSndNxt 0
    itAckDue <- 0

let itOnTcpData (t: int) (hl: int) (dlen: int) (seq: int) =
    let expect = (itIrs + 1 + itRcvd) &&& igcMask32
    if dlen > 0 then
        if seq = expect then
            let mutable i = 0
            while i < dlen do
                if ptrRead8 (t + hl + i) <> (itDataByte (itRcvd + i) ^^^ 0x5A) then itRcvErr <- itRcvErr + 1
                i <- i + 1
            itRcvd <- itRcvd + dlen
            itAckDue <- itAckDue + 1
            if itAckDue >= 2 then itTcpAckNow ()
        else
            itDupData <- itDupData + 1
            itTcpAckNow ()

let itOnTcp (f: int) =
    let t = f + 14 + (ptrRead8 (f + 14) &&& 0x0F) * 4
    let ipLen = rd16 (f + 16)
    let ihl = (ptrRead8 (f + 14) &&& 0x0F) * 4
    if rd16 t = itPeerPort && rd16 (t + 2) = itLocalPort then
        let seq = readBE32 (t + 4)
        let ack = readBE32 (t + 8)
        let fl = ptrRead8 (t + 13)
        let hl = (ptrRead8 (t + 12) >>> 4) * 4
        let dlen = ipLen - ihl - hl
        itPeerWin <- rd16 (t + 14)
        if fl &&& 4 <> 0 then
            putS "[I226] tcp RST from peer\n"
            itTcpState <- 9
        elif itTcpState = 1 && (fl &&& 0x12) = 0x12 then
            itIrs <- seq
            itTcpState <- 2
            itTcpAckNow ()
        elif itTcpState >= 2 then
            if fl &&& 0x10 <> 0 then
                let a = (ack - itIss - 1 + (1 <<< 32)) &&& igcMask32
                if a > itSndUna && a <= itStreamLen + 1 then itSndUna <- a
            itOnTcpData t hl dlen seq
            if fl &&& 1 <> 0 && seq + dlen = ((itIrs + 1 + itRcvd) &&& igcMask32) && itTcpState = 2 then
                itTcpState <- 3
                itTcpAckNow ()

// ---------------------------------------------------------------- RX dispatch

let itIsMe (f: int) =
    if itDhcpState < 2 then 1
    elif ptrRead8 (f + 30) = itIp0 && ptrRead8 (f + 31) = itIp1 && ptrRead8 (f + 32) = itIp2 && ptrRead8 (f + 33) = itIp3 then 1
    else 0

let itOnIp (f: int) (flags: int) =
    if flags &&& 12 <> 0 then putS "[I226] warn: rx checksum error flagged\n"
    else
        let proto = ptrRead8 (f + 23)
        if itIsMe f = 1 then
            if proto = 17 && rd16 (f + 34 + 2) = 68 then itOnDhcp f
            if proto = 1 then itOnIcmp f
            if proto = 6 then itOnTcp f

let itOnFrame (buf: int) =
    let f = nicFrame buf
    let et = rd16 (f + 12)
    if et = 0x0806 then itOnArp f
    if et = 0x0800 then itOnIp f (nicFlags buf)
    nicBufRelease buf

// Status bufs from the driver: copy the snapshot, release the buf
let itOnStatus (h: int) =
    let kind = bufRd64 h nicStKind
    itMac <- bufRd64 h nicStMac
    itLinkUp <- bufRd64 h nicStLinkUp
    itLinkDowns <- bufRd64 h nicStLinkDowns
    itDrvTx <- bufRd64 h nicStTx
    itDrvRx <- bufRd64 h nicStRx
    itDrvRxDrops <- bufRd64 h nicStRxDrops
    itDrvIrqs <- bufRd64 h nicStIrqs
    itDrvLost <- bufRd64 h nicStLost
    if kind = nicStStats then itStatsSeen <- 1
    bufRelease h
    kind

let itDrainStatus () =
    let mutable more = 1
    while more = 1 do
        let h = ringTryRead itSt
        if h > 0 then itOnStatus h |> ignore else more <- 0

// Handle everything received within ms milliseconds (returns early if none)
let itPump (ms: int) =
    itDrainStatus ()
    // Block until a frame arrives on the rx ring (the driver wakes us) or ms pass
    let r = sync (Recv itRx) (itMs ms)
    if r > 0 then
        itOnFrame r
        let mutable more = 1
        while more = 1 do
            let b = ringTryRead itRx
            if b > 0 then itOnFrame b else more <- 0

let itRunFor (ms: int) =
    let deadline = cpuRdtsc () + itMs ms
    while cpuRdtsc () < deadline do
        itPump 5

// ---------------------------------------------------------------- steps

let itWaitLink () =
    let mutable i = 0
    while itLinkUp = 0 && i < 100 do
        itRunFor 100
        i <- i + 1
    itLinkUp

let itDhcp () =
    putS "[I226] dhcp discover\n"
    let mutable tries = 0
    while itDhcpState < 2 && tries < 5 do
        if itDhcpState = 0 then itDhcpSend 1
        let mutable w = 0
        while itDhcpState = 0 && w < 20 do
            itPump 50
            w <- w + 1
        if itDhcpState = 1 then
            itDhcpSend 3
            let mutable w2 = 0
            while itDhcpState = 1 && w2 < 20 do
                itPump 50
                w2 <- w2 + 1
        tries <- tries + 1
    if itDhcpState = 2 then
        putS "[I226] dhcp lease "
        itPutIp itIp0 itIp1 itIp2 itIp3
        putS " router "
        itPutIp itGw0 itGw1 itGw2 itGw3
        nl ()
        1
    else
        putS "[I226] FAIL dhcp: no lease\n"
        0

let itResolveGw () =
    let mutable tries = 0
    while itGwMacKnown = 0 && tries < 10 do
        itArp 1 0 0 itGw0 itGw1 itGw2 itGw3
        let mutable w = 0
        while itGwMacKnown = 0 && w < 10 do
            itPump 20
            w <- w + 1
        tries <- tries + 1
    itGwMacKnown

let itPingTest () =
    let mutable sent = 0
    while sent < 4 do
        let before = itPingReplies
        let t0 = cpuRdtsc ()
        itPing sent
        let mutable w = 0
        while itPingReplies = before && w < 50 do
            itPump 20
            w <- w + 1
        if itPingReplies > before then
            putS "[I226] ping "
            itPutIp itGw0 itGw1 itGw2 itGw3
            putS " seq="
            putd sent
            putS " ok us="
            putd (if tscPerUs > 0 then (cpuRdtsc () - t0) / tscPerUs else 0)
            nl ()
        sent <- sent + 1
    putS "[I226] ping summary "
    putd itPingReplies
    putS "/4\n"
    itPingReplies

// Decimal number from a fw_cfg file (0 = absent)
let itReadCfgNum (name: string) =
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

let itReadPort () = itReadCfgNum "opt/fsc/igc_port"

// Send whatever the window allows (go-back-N on timeout)
let itTcpSendSome () =
    let win = if itPeerWin < itMss then itMss else itPeerWin
    let limit = if win > 16 * itMss then 16 * itMss else win
    let mutable go = 1
    while go = 1 && itSndNxt < itStreamLen && itSndNxt - itSndUna < limit do
        let n0 = itStreamLen - itSndNxt
        let n = if n0 > itMss then itMss else n0
        itTcpSeg 0x18 itSndNxt n
        itSndNxt <- itSndNxt + n

// Fresh connection state: new local port and ISS each time
let itTcpReset (bulk: int) =
    itBulk <- bulk
    itStreamLen <- 16 + bulk
    itLocalPort <- itLocalPort + 1
    itIss <- (itIss + 0x01000000) &&& igcMask32
    itTcpState <- 0
    itSndUna <- 0
    itSndNxt <- 0
    itPeerWin <- 0
    itIrs <- 0
    itRcvd <- 0
    itRcvErr <- 0
    itAckDue <- 0
    itDupData <- 0

let itTcpTest () =
    itPeerPort <- itReadPort ()
    if itPeerPort = 0 then
        putS "[I226] tcp skipped: no opt/fsc/igc_port\n"
        1
    else
    putS "[I226] tcp connect "
    itPutIp itGw0 itGw1 itGw2 itGw3
    putc 58
    putd itPeerPort
    nl ()
    let t0 = cpuRdtsc ()
    itTcpState <- 1
    let mutable tries = 0
    while itTcpState = 1 && tries < 10 do
        itTcpSeg 0x02 0 0
        let mutable w = 0
        while itTcpState = 1 && w < 25 do
            itPump 20
            w <- w + 1
        tries <- tries + 1
    if itTcpState <> 2 then
        putS "[I226] FAIL tcp: no SYN-ACK\n"
        0
    else
    // send the stream, collect the echo; stall timer for go-back-N
    let mutable lastProgress = cpuRdtsc ()
    let mutable lastUna = 0
    let mutable lastRcvd = 0
    let mutable stalls = 0
    let limitTsc = cpuRdtsc () + itMs 60000
    while (itSndUna < itStreamLen || itRcvd < itBulk) && itTcpState = 2 && cpuRdtsc () < limitTsc do
        itTcpSendSome ()
        itPump 10
        if itAckDue > 0 then itTcpAckNow ()
        if itSndUna <> lastUna || itRcvd <> lastRcvd then
            lastUna <- itSndUna
            lastRcvd <- itRcvd
            lastProgress <- cpuRdtsc ()
        elif cpuRdtsc () - lastProgress > itMs 300 then
            itSndNxt <- itSndUna
            stalls <- stalls + 1
            lastProgress <- cpuRdtsc ()
            itTcpAckNow ()
    // close: wait for the peer's FIN, then send ours
    let mutable w = 0
    while itTcpState = 2 && w < 50 do
        itPump 20
        w <- w + 1
    itTcpSeg 0x11 itStreamLen 0
    itRunFor 50
    let us = if tscPerUs > 0 then (cpuRdtsc () - t0) / tscPerUs else 0
    putS "[I226] tcp bulk sent="
    // data bytes acked (excludes the 16-byte length header and the FIN)
    putd (if itSndUna - 16 > itBulk then itBulk else itSndUna - 16)
    putS " recv="
    putd itRcvd
    putS " errors="
    putd itRcvErr
    putS " retrans="
    putd stalls
    putS " ooo="
    putd itDupData
    putS " us="
    putd us
    nl ()
    if itSndUna >= itStreamLen && itRcvd = itBulk && itRcvErr = 0 then 1 else 0

// Soak (fw_cfg opt/fsc/igc_soak = seconds): back-to-back 1 MiB TCP
// connections, both directions, for that long. Survives link flaps (the
// host toggles the link): each connection waits for link first, stalls
// are retransmitted go-back-N. Every connection must complete intact.
let mutable itSoakConns = 0
let mutable itSoakFails = 0
let mutable itSoakBytes = 0

let itSoakOne () =
    let mutable w = 0
    while itLinkUp = 0 && w < 300 do
        itRunFor 100
        w <- w + 1
    itTcpReset (1024 * 1024)
    let r = itTcpTest ()
    itSoakConns <- itSoakConns + 1
    if r = 1 then itSoakBytes <- itSoakBytes + itBulk
    else
        itSoakFails <- itSoakFails + 1
        itTcpSeg 0x14 itSndNxt 0     // RST: free the peer for the next connection
        itRunFor 20

let itSoak (secs: int) =
    putS "[I226] soak start secs="
    putd secs
    nl ()
    let t0 = cpuRdtsc ()
    let endTsc = t0 + itMs (secs * 1000)
    while cpuRdtsc () < endTsc && itSoakFails < 3 do
        itSoakOne ()
    let el = if tscPerUs > 0 then (cpuRdtsc () - t0) / (tscPerUs * 1000000) else 0
    putS "[I226] soak done secs="
    putd el
    putS " conns="
    putd itSoakConns
    putS " fails="
    putd itSoakFails
    putS " bytes="
    putd itSoakBytes
    putS " linkdowns="
    putd itLinkDowns
    nl ()
    if itSoakFails = 0 && itSoakConns > 0 then 1 else 0

// Ask the driver for its counters (nicCtlStats) and wait for the reply
let itFetchStats () =
    itStatsSeen <- 0
    if ringTryWriteWake itCtl nicCtlStats = 1 then
        let mutable i = 0
        while itStatsSeen = 0 && i < 50 do
            itRunFor 20
            i <- i + 1

let itStats () =
    itFetchStats ()
    putS "[I226] stats tx="
    putd itDrvTx
    putS " rx="
    putd itDrvRx
    putS " rxdrop="
    putd itDrvRxDrops
    putS " irqs="
    putd itDrvIrqs
    putS " lost="
    putd itDrvLost
    putS " txdrop="
    putd itTxDrops
    nl ()
    procHeapDump ()
    bufStatsPrint ()

// First status from the driver: nicStHello (NIC up) or nicStAbsent (none)
let itWaitHello () =
    let mutable kind = -1
    let mutable i = 0
    while kind < 0 && i < 300 do
        let h = sync (Recv itSt) (itMs 100)
        if h > 0 then kind <- itOnStatus h
        i <- i + 1
    kind

let igcTestRun () =
    let mutable ok = 1
    putS "[I226] test start\n"
    if itWaitLink () = 0 then
        putS "[I226] FAIL no link\n"
        ok <- 0
    if ok = 1 then ok <- itDhcp ()
    if ok = 1 then
        if itResolveGw () = 0 then
            putS "[I226] FAIL arp: gateway did not answer\n"
            ok <- 0
        else
            putS "[I226] arp gateway "
            let mutable i = 0
            while i < 6 do
                putx8 (itGwMacByte i)
                if i < 5 then putc 58
                i <- i + 1
            nl ()
    if ok = 1 then
        if itPingTest () < 3 then ok <- 0
    if ok = 1 then ok <- itTcpTest ()
    let soak = itReadCfgNum "opt/fsc/igc_soak"
    if ok = 1 && soak > 0 then ok <- itSoak soak
    itStats ()
    // a lost interrupt is a driver bug even when TCP recovered from it
    if itDrvLost > 0 then
        putS "[I226] FAIL lost interrupts="
        putd itDrvLost
        nl ()
        ok <- 0
    if ok = 1 then putS "[I226] TEST PASS\n" else putS "[I226] TEST FAIL\n"

let igcTestProc (tx: int) (rx: int) (ctl: int) (st: int) =
    itTx <- tx
    itRx <- rx
    itCtl <- ctl
    itSt <- st
    let k = itWaitHello ()
    if k = nicStHello then igcTestRun ()
    if k < 0 then putS "[I226] FAIL driver never reported\n"

// Kernel init hook: create the four rings and spawn the driver and its
// client.  The kernel touches no igc state: the driver probes and inits
// the NIC itself and reports to the client over the status ring.
let igcBoot () =
    let tx = ringCreate 256
    let rx = ringCreate 256
    let ctl = ringCreate 16
    let st = ringCreate 16
    if tx <> 0 && rx <> 0 && ctl <> 0 && st <> 0 then
        spawnWith 0 0 50 (fun () -> igcProc tx rx ctl st) |> ignore
        spawn (fun () -> igcTestProc tx rx ctl st) |> ignore
