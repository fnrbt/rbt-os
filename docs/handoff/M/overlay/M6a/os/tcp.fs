[<AutoOpen>]
module Tcp

// ============================================================================
// TCP constants
// ============================================================================

let TCP_SYN_SENT = 1
let TCP_ESTABLISHED = 2
let TCP_FIN_WAIT1 = 3
let TCP_FIN_WAIT2 = 4
let TCP_CLOSE_WAIT = 5
let TCP_LAST_ACK = 6
let TCP_CLOSED = 7

let TCP_FIN = 0x01
let TCP_SYN = 0x02
let TCP_RST = 0x04
let TCP_PSH = 0x08
let TCP_ACK = 0x10

// ============================================================================
// TCP helpers
// ============================================================================

// Next ephemeral port (starts at 49152)
let mutable tcpNextPort = 49152

let tcpAllocPort () =
    let p = tcpNextPort
    tcpNextPort <- tcpNextPort + 1
    if tcpNextPort > 65000 then tcpNextPort <- 49152
    p

// Read 32-bit big-endian value from addr
let readBE32 (addr: int) =
    ((ptrRead8 addr <<< 24) ||| (ptrRead8 (addr + 1) <<< 16) ||| (ptrRead8 (addr + 2) <<< 8) ||| ptrRead8 (addr + 3)) &&& 0xFFFFFFFF

// Write 32-bit big-endian value at addr
let writeBE32 (addr: int) (v: int) =
    ptrWrite8 addr ((v >>> 24) &&& 0xFF)
    ptrWrite8 (addr + 1) ((v >>> 16) &&& 0xFF)
    ptrWrite8 (addr + 2) ((v >>> 8) &&& 0xFF)
    ptrWrite8 (addr + 3) (v &&& 0xFF)

// Write 16-bit big-endian value at addr
let writeBE16 (addr: int) (v: int) =
    ptrWrite8 addr ((v >>> 8) &&& 0xFF)
    ptrWrite8 (addr + 1) (v &&& 0xFF)

// TCP checksum (pseudo-header + TCP segment)
let tcpChecksum (srcIp0: int) (srcIp1: int) (srcIp2: int) (srcIp3: int) (dstIp0: int) (dstIp1: int) (dstIp2: int) (dstIp3: int) (tcpAddr: int) (tcpLen: int) =
    let mutable sum = 0
    // Pseudo-header: src IP, dst IP, zero, proto=6, TCP length
    sum <- sum + (srcIp0 <<< 8) + srcIp1
    sum <- sum + (srcIp2 <<< 8) + srcIp3
    sum <- sum + (dstIp0 <<< 8) + dstIp1
    sum <- sum + (dstIp2 <<< 8) + dstIp3
    sum <- sum + 6  // protocol
    sum <- sum + tcpLen
    // TCP segment (pad with 0 if odd length)
    let mutable i = 0
    while i < tcpLen - 1 do
        sum <- sum + ((ptrRead8 (tcpAddr + i) <<< 8) ||| ptrRead8 (tcpAddr + i + 1))
        i <- i + 2
    if tcpLen &&& 1 = 1 then
        sum <- sum + (ptrRead8 (tcpAddr + tcpLen - 1) <<< 8)
    sum <- (sum &&& 0xFFFF) + (sum >>> 16)
    sum <- (sum &&& 0xFFFF) + (sum >>> 16)
    (~~~sum) &&& 0xFFFF

// Send a TCP segment with given flags, seq, ack, and optional payload
let tcpSendSegment (dstIp0: int) (dstIp1: int) (dstIp2: int) (dstIp3: int) (srcPort: int) (dstPort: int) (seq: int) (ack: int) (flags: int) (data: int) (dataLen: int) =
    let tcpHdrLen = 20
    let tcpLen = tcpHdrLen + dataLen
    let msg = txAllocIp 6 tcpLen dstIp0 dstIp1 dstIp2 dstIp3
    if msg <> 0 then
        let tcp = txTransport msg
        writeBE16 tcp srcPort
        writeBE16 (tcp + 2) dstPort
        writeBE32 (tcp + 4) (seq &&& 0xFFFFFFFF)
        writeBE32 (tcp + 8) (ack &&& 0xFFFFFFFF)
        // Data offset = 5 (20 bytes), flags
        ptrWrite8 (tcp + 12) 0x50  // data offset = 5 << 4
        ptrWrite8 (tcp + 13) flags
        writeBE16 (tcp + 14) 8192  // window size
        ptrWrite8 (tcp + 16) 0; ptrWrite8 (tcp + 17) 0  // checksum placeholder
        ptrWrite8 (tcp + 18) 0; ptrWrite8 (tcp + 19) 0  // urgent ptr
        // Copy payload
        let mutable i = 0
        while i < dataLen do
            ptrWrite8 (tcp + 20 + i) (ptrRead8 (data + i))
            i <- i + 1
        // Compute TCP checksum
        let ck = tcpChecksum myIp0 myIp1 myIp2 myIp3 dstIp0 dstIp1 dstIp2 dstIp3 tcp tcpLen
        ptrWrite8 (tcp + 16) ((ck >>> 8) &&& 0xFF)
        ptrWrite8 (tcp + 17) (ck &&& 0xFF)
        txSubmit msg

// ============================================================================
// Retransmit list (simple deadline-based)
// ============================================================================

// Pinned closures (gcPin0), see udpHandlers in net.fs; run by their owner.
let mutable retransmitClosures : int[] = Array.zeroCreate 16
let mutable retransmitOwners : int[] = Array.zeroCreate 16
let mutable retransmitDeadlines : int[] = Array.zeroCreate 16
let mutable retransmitIntervals : int[] = Array.zeroCreate 16
let mutable retransmitPorts : int[] = Array.zeroCreate 16
let mutable retransmitCount = 0

let retransmitAdd (localPort: int) (deadline: int) (action: unit -> unit) =
    if retransmitCount < 16 then
        let now = cpuRdtsc ()
        retransmitPorts.[retransmitCount] <- localPort
        retransmitDeadlines.[retransmitCount] <- deadline
        // fsc stores 0 for `arr.[i] <- if ...` — bind the value first.
        let interval = if deadline > now then deadline - now else 100000000
        retransmitIntervals.[retransmitCount] <- interval
        retransmitClosures.[retransmitCount] <- gcPin0 action
        retransmitOwners.[retransmitCount] <- getMyPid ()
        retransmitCount <- retransmitCount + 1

let retransmitRemove (localPort: int) =
    let mutable i = 0
    while i < retransmitCount do
        if retransmitPorts.[i] = localPort then
            if retransmitOwners.[i] = getMyPid () then gcUnpin retransmitClosures.[i]
            let mutable j = i
            while j < retransmitCount - 1 do
                retransmitPorts.[j] <- retransmitPorts.[j + 1]
                retransmitDeadlines.[j] <- retransmitDeadlines.[j + 1]
                retransmitIntervals.[j] <- retransmitIntervals.[j + 1]
                retransmitClosures.[j] <- retransmitClosures.[j + 1]
                retransmitOwners.[j] <- retransmitOwners.[j + 1]
                j <- j + 1
            retransmitCount <- retransmitCount - 1
        else
            i <- i + 1

let checkRetransmitTimers () =
    let now = cpuRdtsc ()
    let mutable i = 0
    while i < retransmitCount do
        if retransmitDeadlines.[i] <= now && retransmitOwners.[i] = getMyPid () then
            gcPinCall0 retransmitClosures.[i]
            let mutable nextInterval = retransmitIntervals.[i] * 2
            if nextInterval <= 0 || nextInterval > 1000000000 then
                nextInterval <- 1000000000
            retransmitIntervals.[i] <- nextInterval
            retransmitDeadlines.[i] <- now + nextInterval
        i <- i + 1

// ============================================================================
// TCP connect (closure-based connection)
// ============================================================================

// Connect to a remote host. Returns a data ring for reading received data.
// All connection state lives in closure-captured mutable variables.
let tcpConnect (dstIp0: int) (dstIp1: int) (dstIp2: int) (dstIp3: int) (dstPort: int) =
    let localPort = tcpAllocPort ()
    let dataRing = ringCreate 16
    let mutable state = TCP_SYN_SENT
    let mutable sndNxt = (cpuRdtsc () &&& 0x7FFFFFFF) ||| 1
    let mutable rcvNxt = 0

    let packedIp = (dstIp0 <<< 24) ||| (dstIp1 <<< 16) ||| (dstIp2 <<< 8) ||| dstIp3

    // Handler closure — called by tcpDispatch for matching packets
    let onSegment (eth: int) =
        let ip = eth + 14
        let ihl = (ptrRead8 ip &&& 0x0F) * 4
        let tcp = ip + ihl
        let flags = ptrRead8 (tcp + 13)
        let seq = readBE32 (tcp + 4)
        let ack = readBE32 (tcp + 8)
        let dataOff = ((ptrRead8 (tcp + 12) >>> 4) &&& 0xF) * 4
        let ipTotalLen = (ptrRead8 (ip + 2) <<< 8) ||| ptrRead8 (ip + 3)
        let payloadLen = ipTotalLen - ihl - dataOff

        if state = TCP_SYN_SENT then
            // Expecting SYN+ACK
            if flags &&& (TCP_SYN ||| TCP_ACK) = (TCP_SYN ||| TCP_ACK) then
                rcvNxt <- (seq + 1) &&& 0xFFFFFFFF
                sndNxt <- ack &&& 0xFFFFFFFF
                state <- TCP_ESTABLISHED
                retransmitRemove localPort
                tcpSendSegment dstIp0 dstIp1 dstIp2 dstIp3 localPort dstPort sndNxt rcvNxt TCP_ACK 0 0
                putS "[TCP] established port="
                putd localPort
                nl ()

        else if state = TCP_ESTABLISHED then
            if flags &&& TCP_RST <> 0 then
                state <- TCP_CLOSED
                retransmitRemove localPort
                putS "[TCP] reset\n"
            else if flags &&& TCP_FIN <> 0 then
                rcvNxt <- (seq + 1) &&& 0xFFFFFFFF
                state <- TCP_CLOSE_WAIT
                tcpSendSegment dstIp0 dstIp1 dstIp2 dstIp3 localPort dstPort sndNxt rcvNxt TCP_ACK 0 0
                // Immediately send FIN
                tcpSendSegment dstIp0 dstIp1 dstIp2 dstIp3 localPort dstPort sndNxt rcvNxt (TCP_FIN ||| TCP_ACK) 0 0
                sndNxt <- (sndNxt + 1) &&& 0xFFFFFFFF
                state <- TCP_LAST_ACK
            else
                if payloadLen > 0 then
                    // Copy payload into a msg and push to data ring
                    let payloadStart = tcp + dataOff
                    let m = msgAlloc payloadLen
                    if m <> 0 then
                        let mp = msgPayload m
                        let mutable ci = 0
                        while ci < payloadLen do
                            ptrWrite8 (mp + ci) (ptrRead8 (payloadStart + ci))
                            ci <- ci + 1
                        // (msgAlloc already set the size; m is a handle, not an address)
                        let _ = ringTryWriteWake dataRing m
                        ()
                    rcvNxt <- (seq + payloadLen) &&& 0xFFFFFFFF
                    tcpSendSegment dstIp0 dstIp1 dstIp2 dstIp3 localPort dstPort sndNxt rcvNxt TCP_ACK 0 0
                // Update sndNxt if ACK advances it
                if flags &&& TCP_ACK <> 0 then
                    sndNxt <- ack &&& 0xFFFFFFFF

        else if state = TCP_LAST_ACK then
            if flags &&& TCP_ACK <> 0 then
                state <- TCP_CLOSED
                retransmitRemove localPort
                tcpUnregister localPort

        else if state = TCP_FIN_WAIT1 then
            if flags &&& TCP_ACK <> 0 then
                state <- TCP_FIN_WAIT2
            if flags &&& TCP_FIN <> 0 then
                rcvNxt <- (seq + 1) &&& 0xFFFFFFFF
                tcpSendSegment dstIp0 dstIp1 dstIp2 dstIp3 localPort dstPort sndNxt rcvNxt TCP_ACK 0 0
                state <- TCP_CLOSED
                retransmitRemove localPort
                tcpUnregister localPort

        else if state = TCP_FIN_WAIT2 then
            if flags &&& TCP_FIN <> 0 then
                rcvNxt <- (seq + 1) &&& 0xFFFFFFFF
                tcpSendSegment dstIp0 dstIp1 dstIp2 dstIp3 localPort dstPort sndNxt rcvNxt TCP_ACK 0 0
                state <- TCP_CLOSED
                retransmitRemove localPort
                tcpUnregister localPort

    // Register handler
    tcpRegister localPort packedIp dstPort onSegment

    // Send SYN
    tcpSendSegment dstIp0 dstIp1 dstIp2 dstIp3 localPort dstPort sndNxt 0 TCP_SYN 0 0
    sndNxt <- (sndNxt + 1) &&& 0xFFFFFFFF
    putS "[TCP] SYN port="
    putd localPort
    nl ()

    // Register retransmit for SYN
    let retransmitTimeout = 50000000  // ~50M TSC ticks
    retransmitAdd localPort (cpuRdtsc () + retransmitTimeout) (fun () ->
        if state = TCP_SYN_SENT then
            tcpSendSegment dstIp0 dstIp1 dstIp2 dstIp3 localPort dstPort (sndNxt - 1) 0 TCP_SYN 0 0
            putS "[TCP] SYN retry\n"
    )

    dataRing

// Send data on an established connection.
// connPort: the local port returned implicitly (caller tracks it).
// We need a way to send — use a helper that takes connection state.
// For simplicity, expose a send function that takes destination info + seq/ack.
let tcpSendData (dstIp0: int) (dstIp1: int) (dstIp2: int) (dstIp3: int) (srcPort: int) (dstPort: int) (seq: int) (ack: int) (data: int) (dataLen: int) =
    tcpSendSegment dstIp0 dstIp1 dstIp2 dstIp3 srcPort dstPort seq ack (TCP_ACK ||| TCP_PSH) data dataLen

// Close a connection (send FIN)
let tcpClose (dstIp0: int) (dstIp1: int) (dstIp2: int) (dstIp3: int) (srcPort: int) (dstPort: int) (seq: int) (ack: int) =
    tcpSendSegment dstIp0 dstIp1 dstIp2 dstIp3 srcPort dstPort seq ack (TCP_FIN ||| TCP_ACK) 0 0
