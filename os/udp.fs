[<AutoOpen>]
module Udp

// ============================================================================
// UDP send
// ============================================================================

// Send a UDP packet. data = address of payload bytes, dataLen = payload length.
let udpSend (dstIp0: int) (dstIp1: int) (dstIp2: int) (dstIp3: int) (srcPort: int) (dstPort: int) (data: int) (dataLen: int) =
    let udpLen = 8 + dataLen
    let msg = txAllocIp 17 udpLen dstIp0 dstIp1 dstIp2 dstIp3
    if msg <> 0 then
        let udp = txTransport msg
        ptrWrite8 udp ((srcPort >>> 8) &&& 0xFF)
        ptrWrite8 (udp + 1) (srcPort &&& 0xFF)
        ptrWrite8 (udp + 2) ((dstPort >>> 8) &&& 0xFF)
        ptrWrite8 (udp + 3) (dstPort &&& 0xFF)
        ptrWrite8 (udp + 4) ((udpLen >>> 8) &&& 0xFF)
        ptrWrite8 (udp + 5) (udpLen &&& 0xFF)
        ptrWrite8 (udp + 6) 0; ptrWrite8 (udp + 7) 0  // checksum = 0 (optional for IPv4)
        // Copy payload
        let mutable i = 0
        while i < dataLen do
            ptrWrite8 (udp + 8 + i) (ptrRead8 (data + i))
            i <- i + 1
        txSubmit msg

// Send UDP with broadcast ethernet (for DHCP before we have an IP)
let udpSendBcast (srcPort: int) (dstPort: int) (data: int) (dataLen: int) =
    let udpLen = 8 + dataLen
    let msg = txAllocIpBcast 17 udpLen 255 255 255 255
    if msg <> 0 then
        // Override source IP to 0.0.0.0 for DHCP
        let pp = msgPayload msg
        let ip = pp + 4 + 10 + 14
        ptrWrite8 (ip + 12) 0; ptrWrite8 (ip + 13) 0
        ptrWrite8 (ip + 14) 0; ptrWrite8 (ip + 15) 0
        // Recompute IP checksum
        ptrWrite8 (ip + 10) 0; ptrWrite8 (ip + 11) 0
        let ck = ipChecksum ip 20
        ptrWrite8 (ip + 10) ((ck >>> 8) &&& 0xFF)
        ptrWrite8 (ip + 11) (ck &&& 0xFF)
        let udp = txTransport msg
        ptrWrite8 udp ((srcPort >>> 8) &&& 0xFF)
        ptrWrite8 (udp + 1) (srcPort &&& 0xFF)
        ptrWrite8 (udp + 2) ((dstPort >>> 8) &&& 0xFF)
        ptrWrite8 (udp + 3) (dstPort &&& 0xFF)
        ptrWrite8 (udp + 4) ((udpLen >>> 8) &&& 0xFF)
        ptrWrite8 (udp + 5) (udpLen &&& 0xFF)
        ptrWrite8 (udp + 6) 0; ptrWrite8 (udp + 7) 0
        let mutable i = 0
        while i < dataLen do
            ptrWrite8 (udp + 8 + i) (ptrRead8 (data + i))
            i <- i + 1
        txSubmit msg

// ============================================================================
// UDP socket (returns a ring that receives packets)
// ============================================================================

// Opens a UDP "socket": registers a handler that copies UDP payload into a ring.
// Returns the ring address. Caller reads from ring with sync(Recv ring).
let udpOpen (port: int) =
    let ring = ringCreate 16
    udpListen port (fun eth ->
        // eth points to ethernet header; extract UDP payload
        let ip = eth + 14
        let ihl = (ptrRead8 ip &&& 0x0F) * 4
        let udp = ip + ihl
        let udpLen = (ptrRead8 (udp + 4) <<< 8) ||| ptrRead8 (udp + 5)
        let payloadLen = udpLen - 8
        if payloadLen > 0 then
            // Allocate a msg, copy source IP + port + payload
            // Layout: [srcIp:4][srcPort:2][payloadLen:2][payload...]
            let m = msgAlloc (8 + payloadLen)
            if m <> 0 then
                let p = msgPayload m
                // Source IP (4 bytes from ip+12)
                ptrWrite8 p (ptrRead8 (ip + 12))
                ptrWrite8 (p + 1) (ptrRead8 (ip + 13))
                ptrWrite8 (p + 2) (ptrRead8 (ip + 14))
                ptrWrite8 (p + 3) (ptrRead8 (ip + 15))
                // Source port (2 bytes)
                ptrWrite8 (p + 4) (ptrRead8 udp)
                ptrWrite8 (p + 5) (ptrRead8 (udp + 1))
                // Payload length (2 bytes, big-endian)
                ptrWrite8 (p + 6) ((payloadLen >>> 8) &&& 0xFF)
                ptrWrite8 (p + 7) (payloadLen &&& 0xFF)
                // Payload
                let mutable i = 0
                while i < payloadLen do
                    ptrWrite8 (p + 8 + i) (ptrRead8 (udp + 8 + i))
                    i <- i + 1
                let _ = ringTryWriteWake ring m
                ()
    )
    ring

// ============================================================================
// DHCP client
// ============================================================================

// DHCP runs inside netProc at startup before main loop.
// Uses direct TX (txSubmit) and polls RX (drainRx).
let mutable dhcpDone = 0

let dhcpAcquire () =
    putS "[DHCP] discover\n"
    let dhcpRing = udpOpen 68

    // Build DHCP DISCOVER
    // DHCP message: 240 bytes base + options
    let dhcpBuf = pageAlloc ()
    if dhcpBuf = 0 then ()
    else
    memzero dhcpBuf 576

    // Transaction ID
    let xid = (cpuRdtsc () &&& 0x7FFFFFFF) ||| 1

    // BOOTP header
    ptrWrite8 dhcpBuf 1           // op: BOOTREQUEST
    ptrWrite8 (dhcpBuf + 1) 1     // htype: Ethernet
    ptrWrite8 (dhcpBuf + 2) 6     // hlen: 6
    ptrWrite8 (dhcpBuf + 3) 0     // hops
    // XID at offset 4 (big-endian)
    ptrWrite8 (dhcpBuf + 4) ((xid >>> 24) &&& 0xFF)
    ptrWrite8 (dhcpBuf + 5) ((xid >>> 16) &&& 0xFF)
    ptrWrite8 (dhcpBuf + 6) ((xid >>> 8) &&& 0xFF)
    ptrWrite8 (dhcpBuf + 7) (xid &&& 0xFF)
    // secs=0, flags=0x8000 (broadcast)
    ptrWrite8 (dhcpBuf + 8) 0; ptrWrite8 (dhcpBuf + 9) 0
    ptrWrite8 (dhcpBuf + 10) 0x80; ptrWrite8 (dhcpBuf + 11) 0x00
    // ciaddr, yiaddr, siaddr, giaddr = 0 (already zeroed)
    // chaddr at offset 28: our MAC
    writeSrcMac (dhcpBuf + 28)

    // DHCP magic cookie at offset 236
    ptrWrite8 (dhcpBuf + 236) 99
    ptrWrite8 (dhcpBuf + 237) 130
    ptrWrite8 (dhcpBuf + 238) 83
    ptrWrite8 (dhcpBuf + 239) 99

    // Options at offset 240
    let mutable optOff = 240
    // Option 53: DHCP Message Type = 1 (DISCOVER)
    ptrWrite8 (dhcpBuf + optOff) 53; optOff <- optOff + 1
    ptrWrite8 (dhcpBuf + optOff) 1; optOff <- optOff + 1
    ptrWrite8 (dhcpBuf + optOff) 1; optOff <- optOff + 1
    // Option 55: Parameter Request List
    ptrWrite8 (dhcpBuf + optOff) 55; optOff <- optOff + 1
    ptrWrite8 (dhcpBuf + optOff) 3; optOff <- optOff + 1
    ptrWrite8 (dhcpBuf + optOff) 1; optOff <- optOff + 1   // Subnet Mask
    ptrWrite8 (dhcpBuf + optOff) 3; optOff <- optOff + 1   // Router
    ptrWrite8 (dhcpBuf + optOff) 6; optOff <- optOff + 1   // DNS
    // End
    ptrWrite8 (dhcpBuf + optOff) 255; optOff <- optOff + 1

    // Send DISCOVER (300 bytes covers BOOTP + options)
    udpSendBcast 68 67 dhcpBuf 300

    // Wait for OFFER (poll RX + check dhcpRing)
    let mutable gotOffer = 0
    let mutable offerIp0 = 0
    let mutable offerIp1 = 0
    let mutable offerIp2 = 0
    let mutable offerIp3 = 0
    let mutable serverIp0 = 0
    let mutable serverIp1 = 0
    let mutable serverIp2 = 0
    let mutable serverIp3 = 0
    let mutable attempts = 0

    while gotOffer = 0 && attempts < 50 do
        drainRx ()
        let m = ringTryRead dhcpRing
        if m > 0 then
            let p = msgPayload m
            let payloadLen = (ptrRead8 (p + 6) <<< 8) ||| ptrRead8 (p + 7)
            let dhcp = p + 8  // UDP payload = DHCP message
            // Check XID matches
            let rxXid = (ptrRead8 (dhcp + 4) <<< 24) ||| (ptrRead8 (dhcp + 5) <<< 16) ||| (ptrRead8 (dhcp + 6) <<< 8) ||| ptrRead8 (dhcp + 7)
            if rxXid = xid && ptrRead8 dhcp = 2 then  // op=BOOTREPLY
                // Check option 53 for OFFER (2)
                let mutable oi = 240
                let mutable msgType = 0
                let mutable parsing = 1
                while oi < payloadLen && parsing = 1 do
                    let opt = ptrRead8 (dhcp + oi)
                    if opt = 255 then parsing <- 0
                    else if opt = 0 then oi <- oi + 1
                    else
                        let olen = ptrRead8 (dhcp + oi + 1)
                        if opt = 53 then
                            msgType <- ptrRead8 (dhcp + oi + 2)
                        else if opt = 54 then
                            serverIp0 <- ptrRead8 (dhcp + oi + 2)
                            serverIp1 <- ptrRead8 (dhcp + oi + 3)
                            serverIp2 <- ptrRead8 (dhcp + oi + 4)
                            serverIp3 <- ptrRead8 (dhcp + oi + 5)
                        oi <- oi + 2 + olen
                if msgType = 2 then  // OFFER
                    offerIp0 <- ptrRead8 (dhcp + 16)  // yiaddr
                    offerIp1 <- ptrRead8 (dhcp + 17)
                    offerIp2 <- ptrRead8 (dhcp + 18)
                    offerIp3 <- ptrRead8 (dhcp + 19)
                    gotOffer <- 1
                    putS "[DHCP] offer "
                    putd offerIp0; putc 46; putd offerIp1; putc 46; putd offerIp2; putc 46; putd offerIp3
                    nl ()
            msgRelease m
        else
            // Small delay then retry
            let mutable w = 0
            while w < 1000000 do
                cpuPause ()
                w <- w + 1
            attempts <- attempts + 1

    if gotOffer = 0 then
        putS "[DHCP] no offer\n"
    else
        // Send DHCP REQUEST
        memzero dhcpBuf 576
        ptrWrite8 dhcpBuf 1
        ptrWrite8 (dhcpBuf + 1) 1
        ptrWrite8 (dhcpBuf + 2) 6
        ptrWrite8 (dhcpBuf + 4) ((xid >>> 24) &&& 0xFF)
        ptrWrite8 (dhcpBuf + 5) ((xid >>> 16) &&& 0xFF)
        ptrWrite8 (dhcpBuf + 6) ((xid >>> 8) &&& 0xFF)
        ptrWrite8 (dhcpBuf + 7) (xid &&& 0xFF)
        ptrWrite8 (dhcpBuf + 10) 0x80; ptrWrite8 (dhcpBuf + 11) 0x00
        writeSrcMac (dhcpBuf + 28)

        // Magic cookie
        ptrWrite8 (dhcpBuf + 236) 99; ptrWrite8 (dhcpBuf + 237) 130
        ptrWrite8 (dhcpBuf + 238) 83; ptrWrite8 (dhcpBuf + 239) 99

        let mutable ro = 240
        // Option 53: REQUEST (3)
        ptrWrite8 (dhcpBuf + ro) 53; ro <- ro + 1
        ptrWrite8 (dhcpBuf + ro) 1; ro <- ro + 1
        ptrWrite8 (dhcpBuf + ro) 3; ro <- ro + 1
        // Option 50: Requested IP
        ptrWrite8 (dhcpBuf + ro) 50; ro <- ro + 1
        ptrWrite8 (dhcpBuf + ro) 4; ro <- ro + 1
        ptrWrite8 (dhcpBuf + ro) offerIp0; ro <- ro + 1
        ptrWrite8 (dhcpBuf + ro) offerIp1; ro <- ro + 1
        ptrWrite8 (dhcpBuf + ro) offerIp2; ro <- ro + 1
        ptrWrite8 (dhcpBuf + ro) offerIp3; ro <- ro + 1
        // Option 54: Server ID
        ptrWrite8 (dhcpBuf + ro) 54; ro <- ro + 1
        ptrWrite8 (dhcpBuf + ro) 4; ro <- ro + 1
        ptrWrite8 (dhcpBuf + ro) serverIp0; ro <- ro + 1
        ptrWrite8 (dhcpBuf + ro) serverIp1; ro <- ro + 1
        ptrWrite8 (dhcpBuf + ro) serverIp2; ro <- ro + 1
        ptrWrite8 (dhcpBuf + ro) serverIp3; ro <- ro + 1
        // End
        ptrWrite8 (dhcpBuf + ro) 255; ro <- ro + 1

        udpSendBcast 68 67 dhcpBuf 300
        putS "[DHCP] request\n"

        // Wait for ACK
        let mutable gotAck = 0
        let mutable ackAttempts = 0
        while gotAck = 0 && ackAttempts < 50 do
            drainRx ()
            let m2 = ringTryRead dhcpRing
            if m2 > 0 then
                let p2 = msgPayload m2
                let pl2 = (ptrRead8 (p2 + 6) <<< 8) ||| ptrRead8 (p2 + 7)
                let dhcp2 = p2 + 8
                let rxXid2 = (ptrRead8 (dhcp2 + 4) <<< 24) ||| (ptrRead8 (dhcp2 + 5) <<< 16) ||| (ptrRead8 (dhcp2 + 6) <<< 8) ||| ptrRead8 (dhcp2 + 7)
                if rxXid2 = xid && ptrRead8 dhcp2 = 2 then
                    // Parse options
                    let mutable oi2 = 240
                    let mutable mt2 = 0
                    let mutable p2run = 1
                    while oi2 < pl2 && p2run = 1 do
                        let opt2 = ptrRead8 (dhcp2 + oi2)
                        if opt2 = 255 then p2run <- 0
                        else if opt2 = 0 then oi2 <- oi2 + 1
                        else
                            let ol2 = ptrRead8 (dhcp2 + oi2 + 1)
                            if opt2 = 53 then
                                mt2 <- ptrRead8 (dhcp2 + oi2 + 2)
                            else if opt2 = 1 && ol2 = 4 then  // Subnet mask
                                ()  // could store if needed
                            else if opt2 = 3 && ol2 >= 4 then  // Router
                                gwIp0 <- ptrRead8 (dhcp2 + oi2 + 2)
                                gwIp1 <- ptrRead8 (dhcp2 + oi2 + 3)
                                gwIp2 <- ptrRead8 (dhcp2 + oi2 + 4)
                                gwIp3 <- ptrRead8 (dhcp2 + oi2 + 5)
                            else if opt2 = 6 && ol2 >= 4 then  // DNS
                                dnsIp0 <- ptrRead8 (dhcp2 + oi2 + 2)
                                dnsIp1 <- ptrRead8 (dhcp2 + oi2 + 3)
                                dnsIp2 <- ptrRead8 (dhcp2 + oi2 + 4)
                                dnsIp3 <- ptrRead8 (dhcp2 + oi2 + 5)
                            oi2 <- oi2 + 2 + ol2
                    if mt2 = 5 then  // ACK
                        myIp0 <- ptrRead8 (dhcp2 + 16)
                        myIp1 <- ptrRead8 (dhcp2 + 17)
                        myIp2 <- ptrRead8 (dhcp2 + 18)
                        myIp3 <- ptrRead8 (dhcp2 + 19)
                        gotAck <- 1
                        dhcpDone <- 1
                        putS "[DHCP] ack "
                        putd myIp0; putc 46; putd myIp1; putc 46; putd myIp2; putc 46; putd myIp3
                        putS " gw="
                        putd gwIp0; putc 46; putd gwIp1; putc 46; putd gwIp2; putc 46; putd gwIp3
                        putS " dns="
                        putd dnsIp0; putc 46; putd dnsIp1; putc 46; putd dnsIp2; putc 46; putd dnsIp3
                        nl ()
                msgRelease m2
            else
                let mutable w2 = 0
                while w2 < 1000000 do
                    cpuPause ()
                    w2 <- w2 + 1
                ackAttempts <- ackAttempts + 1

        if gotAck = 1 then
            // ARP for gateway to learn its MAC
            sendArpRequest gwIp0 gwIp1 gwIp2 gwIp3
            // Poll until we have gateway MAC (or timeout)
            let mutable arpWait = 0
            while gwMacKnown = 0 && arpWait < 50 do
                drainRx ()
                let mutable w3 = 0
                while w3 < 500000 do
                    cpuPause ()
                    w3 <- w3 + 1
                arpWait <- arpWait + 1
            if gwMacKnown = 0 then
                putS "[DHCP] gw ARP timeout\n"
        else
            putS "[DHCP] no ack\n"

// ============================================================================
// DNS resolver
// ============================================================================

// Encode a DNS QNAME from dotted label at src (null-terminated byte string)
// into dst. Returns total bytes written.
// e.g. "example.com" → [7]example[3]com[0]
let dnsEncodeName (dst: int) (nameAddr: int) (nameLen: int) =
    let mutable si = 0
    let mutable di = 0
    while si < nameLen do
        // Find next dot or end
        let labelStart = si
        while si < nameLen && ptrRead8 (nameAddr + si) <> 46 do  // '.'
            si <- si + 1
        let labelLen = si - labelStart
        ptrWrite8 (dst + di) labelLen
        di <- di + 1
        let mutable li = 0
        while li < labelLen do
            ptrWrite8 (dst + di) (ptrRead8 (nameAddr + labelStart + li))
            di <- di + 1
            li <- li + 1
        if si < nameLen then si <- si + 1  // skip dot
    ptrWrite8 (dst + di) 0  // terminating zero
    di + 1

// Resolve a hostname to an IP address (4 bytes stored at resultAddr).
// nameAddr/nameLen: hostname bytes (e.g. "example.com")
// Returns 1 on success, 0 on failure.
let dnsResolve (nameAddr: int) (nameLen: int) (resultAddr: int) =
    let dnsRing = udpOpen 10053  // ephemeral port for DNS

    // Build DNS query
    let qbuf = pageAlloc ()
    if qbuf = 0 then 0
    else
    memzero qbuf 512
    let txnId = (cpuRdtsc () &&& 0xFFFF) ||| 1
    // Header: ID, flags=0x0100 (RD), QDCOUNT=1
    ptrWrite8 qbuf ((txnId >>> 8) &&& 0xFF)
    ptrWrite8 (qbuf + 1) (txnId &&& 0xFF)
    ptrWrite8 (qbuf + 2) 0x01; ptrWrite8 (qbuf + 3) 0x00  // flags: RD
    ptrWrite8 (qbuf + 4) 0; ptrWrite8 (qbuf + 5) 1  // QDCOUNT=1
    ptrWrite8 (qbuf + 6) 0; ptrWrite8 (qbuf + 7) 0
    ptrWrite8 (qbuf + 8) 0; ptrWrite8 (qbuf + 9) 0
    ptrWrite8 (qbuf + 10) 0; ptrWrite8 (qbuf + 11) 0

    // Encode QNAME at offset 12
    let qnameLen = dnsEncodeName (qbuf + 12) nameAddr nameLen
    let qEnd = 12 + qnameLen
    // QTYPE = A (1), QCLASS = IN (1)
    ptrWrite8 (qbuf + qEnd) 0; ptrWrite8 (qbuf + qEnd + 1) 1
    ptrWrite8 (qbuf + qEnd + 2) 0; ptrWrite8 (qbuf + qEnd + 3) 1
    let queryLen = qEnd + 4

    udpSend dnsIp0 dnsIp1 dnsIp2 dnsIp3 10053 53 qbuf queryLen
    putS "[DNS] query l="
    putd queryLen
    nl ()

    // Wait for response
    let mutable resolved = 0
    let mutable dnsAttempts = 0
    while resolved = 0 && dnsAttempts < 100 do
        drainRx ()
        let m = ringTryRead dnsRing
        if m > 0 then
            let p = msgPayload m
            let payloadLen = (ptrRead8 (p + 6) <<< 8) ||| ptrRead8 (p + 7)
            let dns = p + 8  // DNS message starts here
            let rxId = (ptrRead8 dns <<< 8) ||| ptrRead8 (dns + 1)
            if rxId = txnId then
                let anCount = (ptrRead8 (dns + 6) <<< 8) ||| ptrRead8 (dns + 7)
                if anCount > 0 then
                    // Skip question section: header(12) + QNAME + QTYPE(2) + QCLASS(2)
                    let mutable si = 12
                    // Skip QNAME (walk labels until 0)
                    let mutable labelByte = ptrRead8 (dns + si)
                    while labelByte <> 0 && si < payloadLen do
                        si <- si + 1 + labelByte
                        labelByte <- ptrRead8 (dns + si)
                    si <- si + 1  // skip terminating 0
                    si <- si + 4  // skip QTYPE + QCLASS

                    // Parse first answer
                    // Name may be a pointer (0xC0xx) or inline
                    let nameByte = ptrRead8 (dns + si)
                    if nameByte &&& 0xC0 = 0xC0 then
                        si <- si + 2  // skip pointer
                    else
                        // walk labels
                        let mutable lb = ptrRead8 (dns + si)
                        while lb <> 0 && si < payloadLen do
                            si <- si + 1 + lb
                            lb <- ptrRead8 (dns + si)
                        si <- si + 1

                    // TYPE(2) CLASS(2) TTL(4) RDLENGTH(2) RDATA(...)
                    let aType = (ptrRead8 (dns + si) <<< 8) ||| ptrRead8 (dns + si + 1)
                    let rdLen = (ptrRead8 (dns + si + 8) <<< 8) ||| ptrRead8 (dns + si + 9)
                    if aType = 1 && rdLen = 4 then  // A record
                        ptrWrite8 resultAddr (ptrRead8 (dns + si + 10))
                        ptrWrite8 (resultAddr + 1) (ptrRead8 (dns + si + 11))
                        ptrWrite8 (resultAddr + 2) (ptrRead8 (dns + si + 12))
                        ptrWrite8 (resultAddr + 3) (ptrRead8 (dns + si + 13))
                        resolved <- 1
                        putS "[DNS] resolved "
                        putd (ptrRead8 resultAddr); putc 46
                        putd (ptrRead8 (resultAddr + 1)); putc 46
                        putd (ptrRead8 (resultAddr + 2)); putc 46
                        putd (ptrRead8 (resultAddr + 3))
                        nl ()
            msgRelease m
        else
            let mutable w = 0
            while w < 500000 do
                cpuPause ()
                w <- w + 1
            dnsAttempts <- dnsAttempts + 1
    if resolved = 0 then
        putS "[DNS] failed\n"
    resolved
