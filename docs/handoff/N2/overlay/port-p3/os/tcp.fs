[<AutoOpen>]
module Tcp

// ============================================================================
// TCP in the stack proc (track N2): active-open connections for apps.
// Sequence numbers are kept as stream offsets from ISS/IRS (no wrap math;
// wire values are canonical 32-bit ints, netSx32, compared with = only);
// each app send buf (<= MSS) is one segment, queued until acked.  Go-back-N
// on a 300 ms stall; in-order receive only (out-of-order gets a dup ACK).
// Receive flow control is the app's ring: a full ring means no ACK, the
// peer retransmits.
// ============================================================================

let tcMax = 16
let tcQMax = 64                       // queued unacked send bufs per connection
let tcMss = 1460

let tcUsed : int[] = Array.zeroCreate tcMax
let tcSess : int[] = Array.zeroCreate tcMax
let tcState : int[] = Array.zeroCreate tcMax     // 1 SYN sent, 2 open, 3 closing, 9 dead
let tcNd : int[] = Array.zeroCreate tcMax
let tcLport : int[] = Array.zeroCreate tcMax
let tcRip : int[] = Array.zeroCreate tcMax
let tcRport : int[] = Array.zeroCreate tcMax
let tcHop : int[] = Array.zeroCreate tcMax
let tcIss : int[] = Array.zeroCreate tcMax
let tcIrs : int[] = Array.zeroCreate tcMax
let tcSndUna : int[] = Array.zeroCreate tcMax    // stream offsets (0 = first data byte)
let tcSndNxt : int[] = Array.zeroCreate tcMax
let tcQEnd : int[] = Array.zeroCreate tcMax      // bytes queued so far
let tcRcvd : int[] = Array.zeroCreate tcMax      // bytes received in order
let tcPeerWin : int[] = Array.zeroCreate tcMax
let tcProgress : int64[] = Array.zeroCreate tcMax  // tsc of the last ack progress / send start
let tcRexmit : int[] = Array.zeroCreate tcMax
let tcOoo : int[] = Array.zeroCreate tcMax
let tcAckDue : int[] = Array.zeroCreate tcMax
let tcSynTries : int[] = Array.zeroCreate tcMax
let tcSynAt : int64[] = Array.zeroCreate tcMax
let tcPeerFin : int[] = Array.zeroCreate tcMax
let tcCloseReq : int[] = Array.zeroCreate tcMax
let tcCloseAt : int64[] = Array.zeroCreate tcMax
let tcFinSent : int[] = Array.zeroCreate tcMax
let tcQBuf : int[] = Array.zeroCreate (tcMax * tcQMax)
let tcQOff : int[] = Array.zeroCreate (tcMax * tcQMax)
let tcQLen : int[] = Array.zeroCreate (tcMax * tcQMax)
let tcQHead : int[] = Array.zeroCreate tcMax     // oldest unacked entry
let tcQTail : int[] = Array.zeroCreate tcMax     // next free entry
let tcQNext : int[] = Array.zeroCreate tcMax     // next entry to send
let tcDirty : int[] = Array.zeroCreate tcMax     // queued data not pushed yet (TSO batching)
let mutable tcNextPort = 49152
let mutable tcNextIss = 0x4E320000

let tcSeqOf (c: int) (off: int) = netSx32 (tcIss.[c] + 1 + off)
let tcAckOf (c: int) = netSx32 (tcIrs.[c] + 1 + tcRcvd.[c] + tcPeerFin.[c])
let tcQi (c: int) (i: int) = c * tcQMax + (i % tcQMax)

// ---------------------------------------------------------------- segments out
// One segment: flags, stream offset, payload (len bytes at data, 0 = none)
let tcSeg (c: int) (flags: int) (off: int) (data: KPtr) (len: int) =
    let nd = tcNd.[c]
    let ai = netNextHopMac nd tcHop.[c]
    if ai >= 0 then
        let h = ndBufAlloc ()
        if h > 0 then
            let f = ndFrameK h
            let l4 = 20 + len
            netEthTo f nd ai 0x0800
            netIpHdr f (netIp nd) tcRip.[c] 6 l4
            let t = kAdd f 34
            writeBE16 t tcLport.[c]
            writeBE16 (kAdd t 2) tcRport.[c]
            writeBE32 (kAdd t 4) (if flags &&& 2 <> 0 then tcIss.[c] else tcSeqOf c off)
            writeBE32 (kAdd t 8) (if tcState.[c] >= 2 then tcAckOf c else 0)
            kWr8 t 12 0x50
            kWr8 t 13 flags
            writeBE16 (kAdd t 14) 65535
            writeBE16 (kAdd t 18) 0
            if len > 0 then netCopy (kAdd t 20) data len
            writeBE16 (kAdd t 16) (netPseudo (netIp nd) tcRip.[c] 6 l4)
            netTx nd h (14 + 20 + l4) (ndfTxIpCsum ||| ndfTxL4Csum)

// One TSO super-frame: queue entries [first, first+count) = bytes of stream
// from offset off.  The NIC cuts it into MSS segments (PSH only on the last).
// L4 checksum field = pseudo-header sum WITHOUT the length (netdev TSO rule).
let tcTsoMax = 43 * tcMss
let tcSegTso (c: int) (first: int) (count: int) (off: int) (bytes: int) =
    let nd = tcNd.[c]
    let ai = netNextHopMac nd tcHop.[c]
    if ai >= 0 then
        let h = netTsoBufAlloc (14 + 20 + 20 + bytes)
        if h > 0 then
            let f = ndFrameK h
            let l4 = 20 + bytes
            netEthTo f nd ai 0x0800
            netIpHdr f (netIp nd) tcRip.[c] 6 l4
            let t = kAdd f 34
            writeBE16 t tcLport.[c]
            writeBE16 (kAdd t 2) tcRport.[c]
            writeBE32 (kAdd t 4) (tcSeqOf c off)
            writeBE32 (kAdd t 8) (tcAckOf c)
            kWr8 t 12 0x50
            kWr8 t 13 0x18
            writeBE16 (kAdd t 14) 65535
            writeBE16 (kAdd t 18) 0
            let mutable pos = kAdd t 20
            let mutable k = 0
            while k < count do
                let q = tcQi c (first + k)
                netCopy pos (netDataK tcQBuf.[q]) tcQLen.[q]
                pos <- kAdd pos (tcQLen.[q])
                k <- k + 1
            writeBE16 (kAdd t 16) (netPseudo (netIp nd) tcRip.[c] 6 0)
            ndSetAux h tcMss
            ndSetHdrs h 14 34
            netTsoFrames <- netTsoFrames + 1
            netTx nd h (14 + 20 + l4) (ndfTxTso ||| ndfTxIpCsum ||| ndfTxL4Csum)

let tcAckNow (c: int) =
    tcSeg c 0x10 tcSndNxt.[c] kptrNull 0
    tcAckDue.[c] <- 0

// ---------------------------------------------------------------- lifecycle
let tcFree (c: int) =
    // release whatever is still queued
    let mutable i = tcQHead.[c]
    while i <> tcQTail.[c] do
        let q = tcQi c i
        if tcQBuf.[q] > 0 then bufRelease tcQBuf.[q]
        tcQBuf.[q] <- 0
        i <- i + 1
    tcUsed.[c] <- 0
    tcState.[c] <- 0

let tcClosedReply (c: int) (status: int) =
    let h = netMsgAlloc nmTcpClosed
    if h > 0 then
        let mutable m = netMsgOf h
        m.sock <- int64 c
        m.status <- int64 status
        m.arg <- int64 tcRexmit.[c]
        m.arg2 <- int64 tcOoo.[c]
        netReply tcSess.[c] h |> ignore
    tcFree c

let tcOpen (s: int) (ip: int) (port: int) =
    let r = netRoute ip
    let mutable c = -1
    let mutable i = 0
    while i < tcMax do
        if c < 0 && tcUsed.[i] = 0 then c <- i
        i <- i + 1
    if c < 0 || r < 0 then netReplyMsg s nmTcpConnect -1 0 ip port (if r < 0 then -3 else -2)
    else
        tcUsed.[c] <- 1
        tcSess.[c] <- s
        tcState.[c] <- 1
        tcNd.[c] <- r
        tcHop.[c] <- ndRouteHop
        tcRip.[c] <- ip
        tcRport.[c] <- port
        tcLport.[c] <- tcNextPort
        tcNextPort <- if tcNextPort >= 65000 then 49152 else tcNextPort + 1
        tcIss.[c] <- tcNextIss
        tcNextIss <- netSx32 (tcNextIss + 0x01000000)
        tcIrs.[c] <- 0
        tcSndUna.[c] <- 0
        tcSndNxt.[c] <- 0
        tcQEnd.[c] <- 0
        tcRcvd.[c] <- 0
        tcPeerWin.[c] <- 0
        tcRexmit.[c] <- 0
        tcOoo.[c] <- 0
        tcAckDue.[c] <- 0
        tcPeerFin.[c] <- 0
        tcCloseReq.[c] <- 0
        tcFinSent.[c] <- 0
        tcQHead.[c] <- 0
        tcQTail.[c] <- 0
        tcQNext.[c] <- 0
        tcSynTries.[c] <- 1
        tcSynAt.[c] <- netNow ()
        tcSeg c 0x02 0 kptrNull 0

// ---------------------------------------------------------------- sending
// Send queued segments the window allows
// How many queue entries from tcQNext fit one TSO frame within the window
// limit (0/1 = no point).  Sets tcBatchBytes.
let mutable tcBatchBytes = 0
let tcBatch (c: int) (limit: int) =
    let mutable n = 0
    let mutable bytes = 0
    let mutable go = 1
    while go = 1 && tcQNext.[c] + n <> tcQTail.[c] && n < tcQMax do
        let q = tcQi c (tcQNext.[c] + n)
        if bytes + tcQLen.[q] > tcTsoMax || tcQOff.[q] + tcQLen.[q] - tcSndUna.[c] > limit then go <- 0
        else
            bytes <- bytes + tcQLen.[q]
            n <- n + 1
    tcBatchBytes <- bytes
    n

let tcPush (c: int) =
    let win = if tcPeerWin.[c] < tcMss then tcMss else tcPeerWin.[c]
    let limit = if win > 44 * tcMss then 44 * tcMss else win
    let tso = netTsoOk tcNd.[c]
    let mutable go = 1
    while go = 1 && tcQNext.[c] <> tcQTail.[c] do
        let q = tcQi c tcQNext.[c]
        let off = tcQOff.[q]
        if off + tcQLen.[q] - tcSndUna.[c] > limit then go <- 0
        else
            if tcSndUna.[c] = tcSndNxt.[c] then tcProgress.[c] <- netNow ()
            let n = if tso = 1 then tcBatch c limit else 1
            if n >= 2 then
                let bytes = tcBatchBytes
                tcSegTso c tcQNext.[c] n off bytes
                tcSndNxt.[c] <- off + bytes
                tcQNext.[c] <- tcQNext.[c] + n
            else
                tcSeg c 0x18 off (netDataK tcQBuf.[q]) tcQLen.[q]
                tcSndNxt.[c] <- off + tcQLen.[q]
                tcQNext.[c] <- tcQNext.[c] + 1
    // all data out and the app asked to close: FIN
    if go = 1 && tcCloseReq.[c] = 1 && tcFinSent.[c] = 0 && tcQNext.[c] = tcQTail.[c] then
        tcSeg c 0x11 tcQEnd.[c] kptrNull 0
        tcFinSent.[c] <- 1
        tcSndNxt.[c] <- tcQEnd.[c] + 1
        tcProgress.[c] <- netNow ()

// App data (buf h, NetMsg + payload) onto c's queue.  The buf is kept until acked.
let tcEnqueue (c: int) (h: int) =
    let n = int (netMsgOf h).len
    if tcUsed.[c] = 0 || tcState.[c] <> 2 || tcCloseReq.[c] = 1 || n <= 0 || n > tcMss || tcQTail.[c] - tcQHead.[c] >= tcQMax then
        bufRelease h
        0
    else
        let q = tcQi c tcQTail.[c]
        tcQBuf.[q] <- h
        tcQOff.[q] <- tcQEnd.[c]
        tcQLen.[q] <- n
        tcQEnd.[c] <- tcQEnd.[c] + n
        tcQTail.[c] <- tcQTail.[c] + 1
        // TSO devices: batch everything the app queued in this round; the
        // stack proc pushes once after draining its requests (tcFlush)
        if netTsoOk tcNd.[c] = 1 then tcDirty.[c] <- 1 else tcPush c
        1

// Peer acked up to stream offset a: drop acked entries, credit the app
let tcAcked (c: int) (a: int) =
    // (after a go-back-N rewind an ack may be past tcSndNxt: take it)
    if a > tcSndUna.[c] && a <= tcQEnd.[c] + tcFinSent.[c] + tcCloseReq.[c] then
        tcSndUna.[c] <- a
        if a > tcSndNxt.[c] then tcSndNxt.[c] <- a
        tcProgress.[c] <- netNow ()
        let mutable credit = 0
        while tcQHead.[c] <> tcQTail.[c] && tcQOff.[tcQi c tcQHead.[c]] + tcQLen.[tcQi c tcQHead.[c]] <= a do
            let q = tcQi c tcQHead.[c]
            credit <- credit + tcQLen.[q]
            bufRelease tcQBuf.[q]
            tcQBuf.[q] <- 0
            tcQHead.[c] <- tcQHead.[c] + 1
        if tcQNext.[c] - tcQHead.[c] < 0 then tcQNext.[c] <- tcQHead.[c]
        if credit > 0 then
            let h = netMsgAlloc nmTcpSent
            if h > 0 then
                let mutable m = netMsgOf h
                m.sock <- int64 c
                m.len <- int64 credit
                netReply tcSess.[c] h |> ignore

// ---------------------------------------------------------------- receiving
let tcDeliver (c: int) (data: KPtr) (n: int) =
    let h = netMsgAlloc nmTcpData
    if h <= 0 then 0
    else
        let mutable m = netMsgOf h
        m.sock <- int64 c
        m.len <- int64 n
        netCopy (netDataK h) data n
        netReply tcSess.[c] h

let tcOnData (c: int) (seq: int) (data: KPtr) (n: int) =
    if n > 0 then
        let expect = netSx32 (tcIrs.[c] + 1 + tcRcvd.[c])
        if seq = expect && tcPeerFin.[c] = 0 then
            if tcDeliver c data n = 1 then
                tcRcvd.[c] <- tcRcvd.[c] + n
                tcAckDue.[c] <- tcAckDue.[c] + 1
                if tcAckDue.[c] >= 2 then tcAckNow c
        else
            tcOoo.[c] <- tcOoo.[c] + 1
            tcAckNow c

let tcOnFin (c: int) (seq: int) (n: int) =
    if tcPeerFin.[c] = 0 && netSx32 (seq + n) = netSx32 (tcIrs.[c] + 1 + tcRcvd.[c]) then
        tcPeerFin.[c] <- 1
        tcAckNow c
        netReplyMsg tcSess.[c] nmTcpEof c tcNd.[c] tcRip.[c] tcRport.[c] 0

let tcSynAcked (c: int) (seq: int) =
    tcIrs.[c] <- seq
    tcState.[c] <- 2
    tcAckNow c
    netReplyMsg tcSess.[c] nmTcpConnect c tcNd.[c] tcRip.[c] tcRport.[c] 0

let tcOnSegment (c: int) (t: KPtr) (dlen: int) =
    let seq = readBE32 (kAdd t 4)
    let ack = readBE32 (kAdd t 8)
    let fl = kRd8 t 13
    let hl = (kRd8 t 12 >>> 4) * 4
    tcPeerWin.[c] <- netRd16 (kAdd t 14)
    if fl &&& 4 <> 0 then
        if tcState.[c] = 1 then
            netReplyMsg tcSess.[c] nmTcpConnect c 0 tcRip.[c] tcRport.[c] -4
            tcFree c
        else tcClosedReply c -1
    elif tcState.[c] = 1 then
        if (fl &&& 0x12) = 0x12 then tcSynAcked c seq
    else
        // stream offset of the ack (< 2^31 bytes per connection)
        if fl &&& 0x10 <> 0 then tcAcked c (netSx32 (ack - tcIss.[c] - 1))
        tcOnData c seq (kAdd t hl) dlen
        if fl &&& 1 <> 0 then tcOnFin c seq dlen
        tcPush c

// TCP in: find the connection
let netOnTcp (nd: int) (f: KPtr) =
    let ihl = (kRd8 f 14 &&& 15) * 4
    let t = kAdd f (14 + ihl)
    let total = netRd16 (kAdd f 16)
    let src = netIpAt (kAdd f 26)
    let sport = netRd16 t
    let dport = netRd16 (kAdd t 2)
    let hl = (kRd8 t 12 >>> 4) * 4
    let mutable c = -1
    let mutable i = 0
    while i < tcMax do
        if c < 0 && tcUsed.[i] = 1 && tcLport.[i] = dport && tcRport.[i] = sport && tcRip.[i] = src then c <- i
        i <- i + 1
    if c >= 0 then tcOnSegment c t (total - ihl - hl)

// ---------------------------------------------------------------- app requests
let tcValid (c: int) (s: int) = if c >= 0 && c < tcMax && tcUsed.[c] = 1 && tcSess.[c] = s then 1 else 0

let tcClose (s: int) (c: int) =
    if tcValid c s = 1 then
        if tcState.[c] <> 2 then tcClosedReply c -1
        else
            tcCloseReq.[c] <- 1
            tcCloseAt.[c] <- netNow ()
            tcPush c
    else netReplyMsg s nmTcpClosed c 0 0 0 -5

let tcAbort (s: int) (c: int) =
    if tcValid c s = 1 then
        if tcState.[c] = 2 then tcSeg c 0x14 tcSndNxt.[c] kptrNull 0
        tcClosedReply c -2

// ---------------------------------------------------------------- timers
let tcTickOne (c: int) =
    let now = netNow ()
    if tcState.[c] = 1 then
        if now - tcSynAt.[c] > netMsL 500 then
            if tcSynTries.[c] >= 10 then
                netReplyMsg tcSess.[c] nmTcpConnect c 0 tcRip.[c] tcRport.[c] -1
                tcFree c
            else
                tcSynTries.[c] <- tcSynTries.[c] + 1
                tcSynAt.[c] <- now
                tcSeg c 0x02 0 kptrNull 0
    elif tcState.[c] = 2 then
        if tcAckDue.[c] > 0 then tcAckNow c
        if tcSndUna.[c] < tcSndNxt.[c] && now - tcProgress.[c] > netMsL 300 then
            // go-back-N from the oldest unacked entry (or the FIN)
            tcRexmit.[c] <- tcRexmit.[c] + 1
            tcProgress.[c] <- now
            if tcQHead.[c] <> tcQTail.[c] then
                tcQNext.[c] <- tcQHead.[c]
                tcSndNxt.[c] <- tcQOff.[tcQi c tcQHead.[c]]
            tcFinSent.[c] <- 0
            tcPush c
        // closed when our FIN is acked and the peer's FIN arrived (or 5 s passed)
        if tcCloseReq.[c] = 1 then
            let finAcked = if tcFinSent.[c] = 1 && tcSndUna.[c] >= tcQEnd.[c] + 1 then 1 else 0
            if finAcked = 1 && tcPeerFin.[c] = 1 then tcClosedReply c 0
            elif now - tcCloseAt.[c] > netMsL 5000 then tcClosedReply c (if finAcked = 1 then 0 else -6)

// Push connections with batched data (after the stack drained its requests)
let tcFlush () =
    let mutable c = 0
    while c < tcMax do
        if tcUsed.[c] = 1 && tcDirty.[c] = 1 then
            tcDirty.[c] <- 0
            tcPush c
        c <- c + 1

let tcTick () =
    let mutable c = 0
    while c < tcMax do
        if tcUsed.[c] = 1 then tcTickOne c
        c <- c + 1

// Device nd went away: its connections fail
let tcDropNd (nd: int) =
    let mutable c = 0
    while c < tcMax do
        if tcUsed.[c] = 1 && tcNd.[c] = nd then
            if tcState.[c] = 1 then
                netReplyMsg tcSess.[c] nmTcpConnect c 0 tcRip.[c] tcRport.[c] -7
                tcFree c
            else tcClosedReply c -7
        c <- c + 1

// Connections of a session that went away
let tcDropSession (s: int) =
    let mutable c = 0
    while c < tcMax do
        if tcUsed.[c] = 1 && tcSess.[c] = s then tcFree c
        c <- c + 1
