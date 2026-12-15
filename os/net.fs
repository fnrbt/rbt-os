[<AutoOpen>]
module Net

// ============================================================================
// Virtio-net MSI-X ISR stubs
// ============================================================================

let mutable notifyPage = 0

let msixIsrSetup (rxFlagAddr: int) =
    if isrStubPage = 0 then ()
    else
    let stub49 = isrStubPage + 64
    let eoiAddr = (0xFEE <<< 20) + 0xB0
    let fa0 = rxFlagAddr &&& 0xFF
    let fa1 = (rxFlagAddr >>> 8) &&& 0xFF
    let fa2 = (rxFlagAddr >>> 16) &&& 0xFF
    let fa3 = (rxFlagAddr >>> 24) &&& 0xFF
    let ea0 = eoiAddr &&& 0xFF
    let ea1 = (eoiAddr >>> 8) &&& 0xFF
    let ea2 = (eoiAddr >>> 16) &&& 0xFF
    let ea3 = (eoiAddr >>> 24) &&& 0xFF
    let rxBytes = [| 0x50; 0x51;
                     0xB9; fa0; fa1; fa2; fa3;
                     0xC7; 0x01; 0x01; 0x00; 0x00; 0x00;
                     0x8B; 0x41; 0x04;
                     0x85; 0xC0;
                     0x74; 0x13;
                     // waiter: SLEEPING(3) -> READY(1) only (a proc woken by
                     // another event may be running): lock cmpxchg [state], edx
                     0x48; 0x89; 0xC1; 0xB8; 0x03; 0x00; 0x00; 0x00;
                     0x52; 0xBA; 0x01; 0x00; 0x00; 0x00; 0xF0; 0x0F; 0xB1; 0x11; 0x5A;
                     0xB9; ea0; ea1; ea2; ea3;
                     0x31; 0xC0;
                     0x89; 0x01;
                     0x59; 0x58;
                     0x48; 0xCF |]
    let mutable i = 0
    while i < Array.length rxBytes do
        ptrWrite8 (stub49 + i) rxBytes.[i]
        i <- i + 1
    idtSetEntry 49 stub49

    let stub50 = isrStubPage + 128
    let txBytes = [| 0x50; 0x51;
                     0xB9; ea0; ea1; ea2; ea3;
                     0x31; 0xC0;
                     0x89; 0x01;
                     0x59; 0x58;
                     0x48; 0xCF |]
    let mutable j = 0
    while j < Array.length txBytes do
        ptrWrite8 (stub50 + j) txBytes.[j]
        j <- j + 1
    idtSetEntry 50 stub50

// ============================================================================
// Virtio-net PCI discovery + initialization
// ============================================================================

let mutable vnetBar0 = 0
let mutable vnetBus = 0
let mutable vnetDev = 0
let mutable vnetFunc = 0
let mutable vnetFound = 0
let mutable vnetRxQI = 1
let mutable vnetTxQI = 2
let mutable vnetMsixCap = 0
let mutable vnetMsixTableBase = 0
let mutable vnetRxFlag = 0

let virtioNetFind () =
    let mutable dev = 0
    while dev < 32 do
        let mutable func = 0
        while func < 8 do
            if vnetFound = 0 then
                let id = pciRead32 0 dev func 0x00
                let vid = id &&& 0xFFFF
                let did = (id >>> 16) &&& 0xFFFF
                if vid = 0x1AF4 && did = 0x1000 then
                    vnetBar0 <- pciRead32 0 dev func 0x10 &&& ~~~3
                    vnetBus <- 0
                    vnetDev <- dev
                    vnetFunc <- func
                    vnetFound <- 1
            func <- func + 1
        dev <- dev + 1

let virtioNetInit () =
    if vnetFound = 0 then ()
    else
    let bar0 = vnetBar0
    pciEnableBusMaster vnetBus vnetDev vnetFunc

    portOut8 (bar0 + 0x12) 0
    portOut8 (bar0 + 0x12) 1
    portOut8 (bar0 + 0x12) 3

    let features = portIn32 (bar0 + 0x00)
    portOut32 (bar0 + 0x04) (features &&& 0x20)

    let msixCap = pciFindCap vnetBus vnetDev vnetFunc 0x11
    if msixCap <> 0 then
        vnetMsixCap <- msixCap
        msixEnable vnetBus vnetDev vnetFunc msixCap
        vnetMsixTableBase <- msixLastTableBase
        msixSetEntry vnetMsixTableBase 0 49
        msixSetEntry vnetMsixTableBase 1 50
        portOut16 (bar0 + 0x14) 0xFFFF

    let rxSize = vqInitQueue vnetRxQI bar0 0
    if msixCap <> 0 then
        portOut16 (bar0 + 0x0E) 0
        portOut16 (bar0 + 0x16) 0

    let txSize = vqInitQueue vnetTxQI bar0 1
    if msixCap <> 0 then
        portOut16 (bar0 + 0x0E) 1
        portOut16 (bar0 + 0x16) 1

    if msixCap <> 0 then
        msixUnmask vnetBus vnetDev vnetFunc msixCap
        putS "[NET] MSI-X enabled\n"

    portOut8 (bar0 + 0x12) 7

    let cfgOff = if msixCap <> 0 then 0x18 else 0x14
    putS "[NET] MAC="
    let mutable mi = 0
    while mi < 6 do
        let b = portIn8 (bar0 + cfgOff + mi)
        putx8 b
        if mi < 5 then putc 58
        mi <- mi + 1
    nl ()

    putS "[NET] RXq="
    putd rxSize
    putS " TXq="
    putd txSize
    nl ()

// ============================================================================
// Network state globals
// ============================================================================

// IP addresses stored as 4 individual bytes (big-endian order)
let mutable myIp0 = 10
let mutable myIp1 = 0
let mutable myIp2 = 2
let mutable myIp3 = 15

let mutable gwIp0 = 10
let mutable gwIp1 = 0
let mutable gwIp2 = 2
let mutable gwIp3 = 2

let mutable dnsIp0 = 10
let mutable dnsIp1 = 0
let mutable dnsIp2 = 2
let mutable dnsIp3 = 3

// Gateway MAC (6 bytes stored individually)
let mutable gwMac0 = 0
let mutable gwMac1 = 0
let mutable gwMac2 = 0
let mutable gwMac3 = 0
let mutable gwMac4 = 0
let mutable gwMac5 = 0
let mutable gwMacKnown = 0

// ============================================================================
// Packet helpers
// ============================================================================

let vnetCfgOff () = if vnetMsixCap <> 0 then 0x18 else 0x14

// Write our MAC at dst
let writeSrcMac (dst: int) =
    let cfgOff = vnetCfgOff ()
    let mutable i = 0
    while i < 6 do
        ptrWrite8 (dst + i) (portIn8 (vnetBar0 + cfgOff + i))
        i <- i + 1

// Write gateway MAC at dst
let writeGwMac (dst: int) =
    ptrWrite8 dst gwMac0
    ptrWrite8 (dst + 1) gwMac1
    ptrWrite8 (dst + 2) gwMac2
    ptrWrite8 (dst + 3) gwMac3
    ptrWrite8 (dst + 4) gwMac4
    ptrWrite8 (dst + 5) gwMac5

// Zero N bytes
let zeroN (addr: int) (n: int) =
    let mutable i = 0
    while i < n do
        ptrWrite8 (addr + i) 0
        i <- i + 1

// IP checksum over len bytes at addr
let ipChecksum (addr: int) (len: int) =
    let mutable sum = 0
    let mutable i = 0
    while i < len do
        sum <- sum + ((ptrRead8 (addr + i) <<< 8) ||| ptrRead8 (addr + i + 1))
        i <- i + 2
    sum <- (sum &&& 0xFFFF) + (sum >>> 16)
    sum <- (sum &&& 0xFFFF) + (sum >>> 16)
    (~~~sum) &&& 0xFFFF

// Write ethernet header: dst MAC from gwMac globals, src MAC from device, ethertype
let writeEthHdr (eth: int) (ethertype: int) =
    writeGwMac eth
    writeSrcMac (eth + 6)
    ptrWrite8 (eth + 12) ((ethertype >>> 8) &&& 0xFF)
    ptrWrite8 (eth + 13) (ethertype &&& 0xFF)

// Write ethernet header with broadcast dst
let writeEthHdrBcast (eth: int) (ethertype: int) =
    let mutable i = 0
    while i < 6 do
        ptrWrite8 (eth + i) 0xFF
        i <- i + 1
    writeSrcMac (eth + 6)
    ptrWrite8 (eth + 12) ((ethertype >>> 8) &&& 0xFF)
    ptrWrite8 (eth + 13) (ethertype &&& 0xFF)

// Write ethernet header with specific dst MAC from memory
let writeEthHdrTo (eth: int) (dstMacAddr: int) (ethertype: int) =
    let mutable i = 0
    while i < 6 do
        ptrWrite8 (eth + i) (ptrRead8 (dstMacAddr + i))
        i <- i + 1
    writeSrcMac (eth + 6)
    ptrWrite8 (eth + 12) ((ethertype >>> 8) &&& 0xFF)
    ptrWrite8 (eth + 13) (ethertype &&& 0xFF)

// Write IPv4 header (20 bytes) at addr. Caller sets transport payload after.
// proto: 1=ICMP, 6=TCP, 17=UDP
let writeIpHdr (ip: int) (proto: int) (ipTotalLen: int) (dstIp0: int) (dstIp1: int) (dstIp2: int) (dstIp3: int) =
    ptrWrite8 ip 0x45
    ptrWrite8 (ip + 1) 0
    ptrWrite8 (ip + 2) ((ipTotalLen >>> 8) &&& 0xFF)
    ptrWrite8 (ip + 3) (ipTotalLen &&& 0xFF)
    ptrWrite8 (ip + 4) 0; ptrWrite8 (ip + 5) 0  // identification
    ptrWrite8 (ip + 6) 0x40; ptrWrite8 (ip + 7) 0  // flags=DF, frag=0
    ptrWrite8 (ip + 8) 64  // TTL
    ptrWrite8 (ip + 9) proto
    ptrWrite8 (ip + 10) 0; ptrWrite8 (ip + 11) 0  // checksum placeholder
    ptrWrite8 (ip + 12) myIp0; ptrWrite8 (ip + 13) myIp1
    ptrWrite8 (ip + 14) myIp2; ptrWrite8 (ip + 15) myIp3
    ptrWrite8 (ip + 16) dstIp0; ptrWrite8 (ip + 17) dstIp1
    ptrWrite8 (ip + 18) dstIp2; ptrWrite8 (ip + 19) dstIp3
    let ck = ipChecksum ip 20
    ptrWrite8 (ip + 10) ((ck >>> 8) &&& 0xFF)
    ptrWrite8 (ip + 11) (ck &&& 0xFF)

// Allocate a TX msg with virtio-net header + eth + IP headers filled in.
// Returns msg address (0 on failure). Transport header starts at msgPayload(msg) + 4 + 10 + 14 + 20.
// pktLen is stored at msg payload offset 0.
let txAllocIp (proto: int) (transportLen: int) (dstIp0: int) (dstIp1: int) (dstIp2: int) (dstIp3: int) =
    let ipLen = 20 + transportLen
    let frameLen = 14 + ipLen
    let msg = msgAlloc (4 + 10 + frameLen)
    if msg <> 0 then
        let pp = msgPayload msg
        msgWriteI32 msg 0 (10 + frameLen)
        zeroN (pp + 4) 10  // virtio-net header
        let eth = pp + 4 + 10
        writeEthHdr eth 0x0800
        writeIpHdr (eth + 14) proto ipLen dstIp0 dstIp1 dstIp2 dstIp3
    msg

// Allocate TX msg with broadcast ethernet dst (for DHCP)
let txAllocIpBcast (proto: int) (transportLen: int) (dstIp0: int) (dstIp1: int) (dstIp2: int) (dstIp3: int) =
    let ipLen = 20 + transportLen
    let frameLen = 14 + ipLen
    let msg = msgAlloc (4 + 10 + frameLen)
    if msg <> 0 then
        let pp = msgPayload msg
        msgWriteI32 msg 0 (10 + frameLen)
        zeroN (pp + 4) 10
        let eth = pp + 4 + 10
        writeEthHdrBcast eth 0x0800
        writeIpHdr (eth + 14) proto ipLen dstIp0 dstIp1 dstIp2 dstIp3
    msg

// Submit a TX message directly to virtio TX queue and poll completion
let txSubmit (msg: int) =
    let pp = msgPayload msg
    let pktLen = msgReadI32 msg 0
    let di = vqAllocDescQ vnetTxQI
    if di >= 0 then
        vqSetDesc vnetTxQI di (pp + 4) pktLen 0
        vqPushAvail vnetTxQI di
        portOut16 (vnetBar0 + 0x10) 1
        // Poll TX completion
        let mutable txDone = 0
        let mutable txTimeout = 100000
        while txDone = 0 && txTimeout > 0 do
            let ud = vqPollUsed vnetTxQI
            if ud >= 0 then
                vqFreeDescQ vnetTxQI ud
                txDone <- 1
            else
                txTimeout <- txTimeout - 1
                cpuPause ()
    msgRelease msg

// Transport header pointer from msg
let txTransport (msg: int) = msgPayload msg + 4 + 10 + 14 + 20

// ============================================================================
// ARP send/handle
// ============================================================================

let sendArpRequest (targetIp0: int) (targetIp1: int) (targetIp2: int) (targetIp3: int) =
    let msg = msgAlloc (4 + 10 + 42)
    if msg <> 0 then
        let pp = msgPayload msg
        msgWriteI32 msg 0 52
        zeroN (pp + 4) 10
        let eth = pp + 4 + 10
        writeEthHdrBcast eth 0x0806
        // ARP: HTYPE=1 PTYPE=0x0800 HLEN=6 PLEN=4 OPER=1 (request)
        ptrWrite8 (eth + 14) 0x00; ptrWrite8 (eth + 15) 0x01
        ptrWrite8 (eth + 16) 0x08; ptrWrite8 (eth + 17) 0x00
        ptrWrite8 (eth + 18) 6; ptrWrite8 (eth + 19) 4
        ptrWrite8 (eth + 20) 0x00; ptrWrite8 (eth + 21) 0x01
        writeSrcMac (eth + 22)
        ptrWrite8 (eth + 28) myIp0; ptrWrite8 (eth + 29) myIp1
        ptrWrite8 (eth + 30) myIp2; ptrWrite8 (eth + 31) myIp3
        zeroN (eth + 32) 6  // target HA
        ptrWrite8 (eth + 38) targetIp0; ptrWrite8 (eth + 39) targetIp1
        ptrWrite8 (eth + 40) targetIp2; ptrWrite8 (eth + 41) targetIp3
        txSubmit msg
        putS "[NET] ARP req\n"

let handleArpReply (eth: int) =
    // Sender HA at eth+22, sender PA at eth+28
    let sIp0 = ptrRead8 (eth + 28)
    let sIp1 = ptrRead8 (eth + 29)
    let sIp2 = ptrRead8 (eth + 30)
    let sIp3 = ptrRead8 (eth + 31)
    if sIp0 = gwIp0 && sIp1 = gwIp1 && sIp2 = gwIp2 && sIp3 = gwIp3 then
        gwMac0 <- ptrRead8 (eth + 22)
        gwMac1 <- ptrRead8 (eth + 23)
        gwMac2 <- ptrRead8 (eth + 24)
        gwMac3 <- ptrRead8 (eth + 25)
        gwMac4 <- ptrRead8 (eth + 26)
        gwMac5 <- ptrRead8 (eth + 27)
        gwMacKnown <- 1
        putS "[NET] GW MAC="
        putx8 gwMac0; putc 58; putx8 gwMac1; putc 58; putx8 gwMac2; putc 58
        putx8 gwMac3; putc 58; putx8 gwMac4; putc 58; putx8 gwMac5
        nl ()

let sendArpReply (eth: int) =
    let reply = msgAlloc (4 + 10 + 42)
    if reply <> 0 then
        let rp = msgPayload reply
        msgWriteI32 reply 0 52
        zeroN (rp + 4) 10
        let reth = rp + 4 + 10
        // Dst MAC = sender from request
        let mutable i = 0
        while i < 6 do
            ptrWrite8 (reth + i) (ptrRead8 (eth + 22 + i))
            i <- i + 1
        writeSrcMac (reth + 6)
        ptrWrite8 (reth + 12) 0x08; ptrWrite8 (reth + 13) 0x06
        ptrWrite8 (reth + 14) 0x00; ptrWrite8 (reth + 15) 0x01
        ptrWrite8 (reth + 16) 0x08; ptrWrite8 (reth + 17) 0x00
        ptrWrite8 (reth + 18) 6; ptrWrite8 (reth + 19) 4
        ptrWrite8 (reth + 20) 0x00; ptrWrite8 (reth + 21) 0x02
        writeSrcMac (reth + 22)
        // Sender PA = target PA from request
        let mutable pi = 0
        while pi < 4 do
            ptrWrite8 (reth + 28 + pi) (ptrRead8 (eth + 38 + pi))
            pi <- pi + 1
        // Target HA = sender from request
        let mutable ti = 0
        while ti < 6 do
            ptrWrite8 (reth + 32 + ti) (ptrRead8 (eth + 22 + ti))
            ti <- ti + 1
        // Target PA = sender PA from request
        let mutable qi = 0
        while qi < 4 do
            ptrWrite8 (reth + 38 + qi) (ptrRead8 (eth + 28 + qi))
            qi <- qi + 1
        txSubmit reply

// ============================================================================
// ICMP echo reply
// ============================================================================

let handleIcmpEchoReq (eth: int) =
    let ipTotalLen = (ptrRead8 (eth + 16) <<< 8) ||| ptrRead8 (eth + 17)
    let frameLen = 14 + ipTotalLen
    let reply = msgAlloc (4 + 10 + frameLen)
    if reply <> 0 then
        let rp = msgPayload reply
        msgWriteI32 reply 0 (10 + frameLen)
        zeroN (rp + 4) 10
        let reth = rp + 4 + 10
        // Copy original frame
        let mutable ci = 0
        while ci < frameLen do
            ptrWrite8 (reth + ci) (ptrRead8 (eth + ci))
            ci <- ci + 1
        // Swap MACs
        let mutable mi = 0
        while mi < 6 do
            let tmp = ptrRead8 (reth + mi)
            ptrWrite8 (reth + mi) (ptrRead8 (reth + 6 + mi))
            ptrWrite8 (reth + 6 + mi) tmp
            mi <- mi + 1
        // Swap IPs
        let mutable ii = 0
        while ii < 4 do
            let tmp = ptrRead8 (reth + 26 + ii)
            ptrWrite8 (reth + 26 + ii) (ptrRead8 (reth + 30 + ii))
            ptrWrite8 (reth + 30 + ii) tmp
            ii <- ii + 1
        // ICMP type=0 (reply)
        ptrWrite8 (reth + 34) 0
        ptrWrite8 (reth + 35) 0
        // Checksum adjust: type changed from 8 to 0
        let oldCk = (ptrRead8 (reth + 36) <<< 8) ||| ptrRead8 (reth + 37)
        let mutable newCk = oldCk + 0x0800
        if newCk > 0xFFFF then newCk <- (newCk &&& 0xFFFF) + 1
        ptrWrite8 (reth + 36) ((newCk >>> 8) &&& 0xFF)
        ptrWrite8 (reth + 37) (newCk &&& 0xFF)
        txSubmit reply

// ============================================================================
// UDP port dispatch (closure-based)
// ============================================================================

// Handlers are pinned closures (gcPin1): the tables live in the kernel boot
// heap, which no proc's collector scans, so storing closure pointers here
// dangled after the registering proc's first collection. A handler is only
// called from the proc that registered it (its pin lives in that ctx).
let mutable udpHandlers : int[] = Array.zeroCreate 32
let mutable udpOwners : int[] = Array.zeroCreate 32
let mutable udpPorts : int[] = Array.zeroCreate 32
let mutable udpPortCount = 0

let udpListen (port: int) (handler: int -> unit) =
    udpPorts.[udpPortCount] <- port
    udpHandlers.[udpPortCount] <- gcPin1 handler
    udpOwners.[udpPortCount] <- getMyPid ()
    udpPortCount <- udpPortCount + 1

// Dispatch incoming UDP: eth points to ethernet header
let udpDispatch (eth: int) =
    let ip = eth + 14
    let ihl = (ptrRead8 ip &&& 0x0F) * 4
    let udp = ip + ihl
    let dstPort = (ptrRead8 (udp + 2) <<< 8) ||| ptrRead8 (udp + 3)
    let mutable i = 0
    let mutable handled = 0
    while i < udpPortCount && handled = 0 do
        if udpPorts.[i] = dstPort && udpOwners.[i] = getMyPid () then
            gcPinCall1 udpHandlers.[i] eth
            handled <- 1
        i <- i + 1

// ============================================================================
// TCP connection dispatch (closure-based)
// ============================================================================

let mutable tcpHandlers : int[] = Array.zeroCreate 32   // pin indices (see udpHandlers)
let mutable tcpOwners : int[] = Array.zeroCreate 32
let mutable tcpLocalPorts : int[] = Array.zeroCreate 32
let mutable tcpRemotePorts : int[] = Array.zeroCreate 32
let mutable tcpRemoteIps : int[] = Array.zeroCreate 32  // packed IP
let mutable tcpConnCount = 0

let tcpRegister (localPort: int) (remoteIp: int) (remotePort: int) (handler: int -> unit) =
    tcpLocalPorts.[tcpConnCount] <- localPort
    tcpRemoteIps.[tcpConnCount] <- remoteIp
    tcpRemotePorts.[tcpConnCount] <- remotePort
    tcpHandlers.[tcpConnCount] <- gcPin1 handler
    tcpOwners.[tcpConnCount] <- getMyPid ()
    tcpConnCount <- tcpConnCount + 1

let tcpUnregister (localPort: int) =
    let mutable i = 0
    while i < tcpConnCount do
        if tcpLocalPorts.[i] = localPort then
            if tcpOwners.[i] = getMyPid () then gcUnpin tcpHandlers.[i]
            // Shift remaining entries down
            let mutable j = i
            while j < tcpConnCount - 1 do
                tcpLocalPorts.[j] <- tcpLocalPorts.[j + 1]
                tcpRemoteIps.[j] <- tcpRemoteIps.[j + 1]
                tcpRemotePorts.[j] <- tcpRemotePorts.[j + 1]
                tcpHandlers.[j] <- tcpHandlers.[j + 1]
                tcpOwners.[j] <- tcpOwners.[j + 1]
                j <- j + 1
            tcpConnCount <- tcpConnCount - 1
        else
            i <- i + 1

// Dispatch incoming TCP: eth points to ethernet header
let tcpDispatch (eth: int) =
    let ip = eth + 14
    let ihl = (ptrRead8 ip &&& 0x0F) * 4
    let tcp = ip + ihl
    let srcPort = (ptrRead8 tcp <<< 8) ||| ptrRead8 (tcp + 1)
    let dstPort = (ptrRead8 (tcp + 2) <<< 8) ||| ptrRead8 (tcp + 3)
    // Pack source IP for comparison
    let srcIp = (ptrRead8 (ip + 12) <<< 24) ||| (ptrRead8 (ip + 13) <<< 16) ||| (ptrRead8 (ip + 14) <<< 8) ||| ptrRead8 (ip + 15)
    let mutable i = 0
    let mutable handled = 0
    while i < tcpConnCount && handled = 0 do
        if tcpLocalPorts.[i] = dstPort && tcpRemotePorts.[i] = srcPort && tcpRemoteIps.[i] = srcIp && tcpOwners.[i] = getMyPid () then
            gcPinCall1 tcpHandlers.[i] eth
            handled <- 1
        i <- i + 1

// ============================================================================
// Merged NIC + network stack process
// ============================================================================

let mutable rxDescMap = 0

// Drain all completed RX descriptors, dispatch packets.
// Split into small helpers: the single big drainRx (while + nested
// if/else-if chains) miscompiled with the current fsc and hung in its
// msgAlloc/pageAllocContiguous call once it actually ran at boot.
let rxDispatchArp (eth: int) =
    let arpOp = (ptrRead8 (eth + 20) <<< 8) ||| ptrRead8 (eth + 21)
    if arpOp = 2 then handleArpReply eth
    if arpOp = 1 then sendArpReply eth

let rxDispatchIcmp (eth: int) =
    let icmpType = ptrRead8 (eth + 34)
    if icmpType = 8 then handleIcmpEchoReq eth
    if icmpType = 0 then putS "[NET] PONG\n"

let rxDispatchIp (eth: int) =
    let ipProto = ptrRead8 (eth + 23)
    if ipProto = 1 then rxDispatchIcmp eth
    if ipProto = 17 then udpDispatch eth
    if ipProto = 6 then tcpDispatch eth

let rxDispatchMsg (msg: int) =
    // Skip 10-byte virtio-net header
    let eth = msgPayload msg + 10
    let ethertype = (ptrRead8 (eth + 12) <<< 8) ||| ptrRead8 (eth + 13)
    if ethertype = 0x0806 then rxDispatchArp eth
    if ethertype = 0x0800 then rxDispatchIp eth
    msgRelease msg

let rxPostMsg (newMsg: int) =
    let di = vqAllocDescQ vnetRxQI
    if di >= 0 then
        vqSetDesc vnetRxQI di (msgPayload newMsg) 1600 2
        vqPushAvail vnetRxQI di
        ptrWrite64 (rxDescMap + di * 8) newMsg
        portOut16 (vnetBar0 + 0x10) 0

// Post a replacement RX buffer
let rxRepost () =
    let newMsg = msgAlloc 1600
    if newMsg <> 0 then rxPostMsg newMsg

let rxHandleOne (ud: int) =
    let msg = ptrRead64 (rxDescMap + ud * 8)
    if msg <> 0 then rxDispatchMsg msg
    vqFreeDescQ vnetRxQI ud
    rxRepost ()

let drainRx () =
    let mutable ud = vqPollUsed vnetRxQI
    while ud >= 0 do
        rxHandleOne ud
        ud <- vqPollUsed vnetRxQI

// App request ring for external processes to send commands to netProc
let mutable netAppRing = 0

let netProc () =
    rxDescMap <- pageAlloc ()
    if rxDescMap = 0 then ()
    else
    memzero rxDescMap 4096

    // Pre-populate RX queue
    let mutable posted = 0
    let mutable i = 0
    while i < 16 do
        let msg = msgAlloc 1600
        if msg <> 0 then
            let di = vqAllocDescQ vnetRxQI
            if di >= 0 then
                vqSetDesc vnetRxQI di (msgPayload msg) 1600 2
                vqPushAvail vnetRxQI di
                ptrWrite64 (rxDescMap + di * 8) msg
                posted <- posted + 1
        i <- i + 1
    portOut16 (vnetBar0 + 0x10) 0
    putS "[NET] RX posted "
    putd posted
    putS " bufs\n"

    // ARP for gateway
    sendArpRequest gwIp0 gwIp1 gwIp2 gwIp3

    // Main event loop
    let mutable running = 1
    while running = 1 do
        drainRx ()
        let pollTimeout = (5000000 / 256) * tscPerLapicX256
        if vnetRxFlag <> 0 then
            let _ = sync (WaitFlag vnetRxFlag) pollTimeout
            ()
        else
            yield_ ()
