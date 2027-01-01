[<AutoOpen>]
module Tcp

// Maximum app message payload; a connection segments it to the peer's MSS.
let tcMss = netMaxData

let private tcMax = 128
let private tcIdMask = 0x7FFFFF80
let private tcSessionQuota = 64
let private tcSynBacklogMax = 8
let private tcMinMss = 536
// A sender may enqueue this many grants before waiting for nmTcpSent.
let tcQMax = 64
let private tcRxMax = 16
let private tcWindow = 16384
let private tcRto = 300000L<us>
let private tcSeqMask = 0xFFFFFFFFL

[<Struct>]
type TcpQueued = { Buf: int; At: int64; Len: int }

type TcpReceived = { mutable Buf: int; mutable At: int64; mutable Len: int; mutable Start: int<bytes> }

type TcpConn = {
    Route: StackRoute
    Session: int
    Socket: int
    ParentSock: int
    ConnectOp: int
    ConnectReq: int64
    LocalPort: int
    RemotePort: int
    Iss: int64
    LocalMss: int
    Queue: TcpQueued[]
    Pending: TcpReceived[]
    mutable PendingCount: int
    mutable State: int // 1 SYN-SENT, 2 ESTABLISHED, 3 TIME-WAIT, 4 LISTEN, 5 SYN-RCVD, negative = undelivered error
    mutable Irs: int64
    mutable PeerMss: int
    mutable Una: int64
    mutable Nxt: int64
    mutable End: int64
    mutable Head: int
    mutable Tail: int
    mutable Next: int
    mutable Rcv: int64
    mutable RemoteFin: int64
    mutable PeerFin: bool
    mutable AckDue: bool
    mutable EofDue: bool
    mutable ConnectDue: bool
    mutable Credit: int64
    mutable CreditedBuffers: int
    mutable ReadSlots: int
    mutable WindowEnd: int64
    mutable WindowSeq: int64
    mutable WindowAck: int64
    mutable Dup: int
    mutable Cwnd: int
    mutable Threshold: int
    mutable CaCredit: int64
    mutable RecoveryEnd: int64
    mutable Deadline: int64<us>
    mutable Rto: int64<us>
    mutable Retries: int
    mutable Rexmit: int
    mutable OutOfOrder: int
    mutable Closing: bool
    mutable CloseReq: int64
    mutable CloseAt: int64<us>
    mutable FinSent: bool
}

type TcpStack = {
    Connections: TcpConn option[]
    Resolve: StackRoute -> int64
    RouteAlive: StackRoute -> bool
    Route4: int -> StackRoute option
    Tx: int -> int -> int -> int -> int
    Tso: int -> bool
    TsoQueued: int -> unit
    Reply: int -> int -> int
    Now: unit -> int64<us>
    mutable NextId: int
    mutable NextPort: int
    mutable NextIss: int64
    mutable Blocked: Event
}

let private tcNextIss (s: TcpStack) =
    let seed = (s.NextIss * 6364136223846793005L + 1442695040888963407L) ^^^ int64 (cycles ()) ^^^ int64 (s.Now ())
    s.NextIss <- (seed >>> 16) &&& tcSeqMask
    s.NextIss

let tcCreate resolve alive route4 tx tso tsoQueued reply now =
    let initIss = (int64 (now ()) ^^^ (int64 (cycles ()) * 0x9E3779B97F4A7C15L)) &&& tcSeqMask
    { Connections = Array.zeroCreate tcMax; Resolve = resolve; RouteAlive = alive; Route4 = route4; Tx = tx; Tso = tso
      TsoQueued = tsoQueued; Reply = reply; Now = now; NextId = 0; NextPort = 49152; NextIss = initIss
      Blocked = Never }

let private tcDiff left right =
    let w = (left - right) &&& tcSeqMask
    if w >= 0x80000000L then w - 0x100000000L else w

// Don't allocate and discard grants while a consumer is stalled. The
// service retries retained data and notifications when that queue drains.
let private tcMessage (s: TcpStack) session op req =
    let port = netReplyPort session
    let room = endpointSendRoom port
    if room <= 0 then
        if room = 0 then s.Blocked <- Choose(EndpointWritable(port, 1), s.Blocked)
        0
    else
        let generation = bufGeneration ()
        let h = netMsgAllocWithReq op req
        if h <= 0 then s.Blocked <- Choose(BuffersChanged generation, s.Blocked)
        h

let private tcReply (s: TcpStack) (c: TcpConn) op req status =
    let h = tcMessage s c.Session op req
    if h > 0 then
        let mutable m = netMsgOf h
        m.sock <- int64 (if op = nmTcpAccept then c.ParentSock else c.Socket)
        m.nd <- int64 c.Route.Link
        m.ip <- if c.Route.Destination.V6 then c.Route.Destination.Hi else c.Route.Destination.Lo
        m.port <- int64 c.RemotePort
        m.status <- int64 status
        if op = nmTcpAccept then
            m.arg <- int64 c.Socket
        elif op = nmTcpClosed then
            m.arg <- int64 c.Rexmit
            m.arg2 <- int64 c.OutOfOrder
        elif c.Route.Destination.V6 then m.arg <- c.Route.Destination.Lo
        s.Reply c.Session h = 1
    else false

let private tcReject (s: TcpStack) session sock op req status =
    let h = netMsgAllocWithReq op req
    if h > 0 then
        let mutable m = netMsgOf h
        m.sock <- sock
        m.status <- int64 status
        s.Reply session h |> ignore

let private tcAckOffset (c: TcpConn) = c.Rcv + (if c.PeerFin then 1L else 0L)

let private tcHeader (c: TcpConn) f mac flags off len tso =
    let r = c.Route
    let l3 = if r.Source.V6 then 54 else 34
    let syn = flags &&& 2 <> 0
    let hl = if syn then 24 else 20
    let l4 = hl + len
    if r.Source.V6 then
        netEthMac f r.Link mac 0x86DD
        ip6Header f r.Source r.Destination 6 64 l4
    else
        netEthMac f r.Link mac 0x0800
        // Atomic (DF) TCP datagrams do not need an IPv4 identification.
        netIpHdrId f (int r.Source.Lo) (int r.Destination.Lo) 6 l4 0
    let t = kAdd f (l3 * 1<bytes>)
    writeBE16 t c.LocalPort
    writeBE16 (kAdd t 2<bytes>) c.RemotePort
    writeBE32 (kAdd t 4<bytes>) (int (if syn then c.Iss else (c.Iss + 1L + off) &&& tcSeqMask))
    writeBE32 (kAdd t 8<bytes>) (int (if syn && (flags &&& 16 = 0) then 0L else (c.Irs + 1L + tcAckOffset c) &&& tcSeqMask))
    kWr8 t 12<bytes> (hl <<< 2)
    kWr8 t 13<bytes> flags
    writeBE16 (kAdd t 14<bytes>) tcWindow
    writeBE16 (kAdd t 16<bytes>) (if r.Source.V6 then 0 else netPseudo (int r.Source.Lo) (int r.Destination.Lo) 6 (if tso then 0 else l4))
    writeBE16 (kAdd t 18<bytes>) 0
    if syn then
        writeBE16 (kAdd t 20<bytes>) 0x0204
        writeBE16 (kAdd t 22<bytes>) c.LocalMss
    l3 + hl

let private tcSeg (s: TcpStack) (c: TcpConn) flags off data len =
    let r = c.Route
    let mac = if ndLinkUp.[r.Link] = 0 then -1L else s.Resolve r
    let room = if mac < 0L then -1 else ndTxSpace r.Link
    if room <= 0 then
        if room = 0 then s.Blocked <- Choose(ndStackWritable r.Link, s.Blocked)
        false
    else
        let generation = bufGeneration ()
        let h = ndBufAlloc ()
        if h <= 0 then
            s.Blocked <- Choose(BuffersChanged generation, s.Blocked)
            false
        else
            let f = ndFrameK h
            let head = tcHeader c f mac flags off len false
            if len > 0 then netCopy (kAdd f (head * 1<bytes>)) data len
            let features =
                if r.Source.V6 then
                    let t = kAdd f 54<bytes>
                    writeBE16 (kAdd t 16<bytes>) (ip6Checksum f t 6 (head + len - 54))
                    0
                else ndfTxIpCsum ||| ndfTxL4Csum
            let sent = s.Tx r.Link h (head + len) features = 1
            if sent && flags &&& 16 <> 0 then c.AckDue <- false
            sent

let private tcAckNow s (c: TcpConn) =
    c.AckDue <- true
    tcSeg s c 0x10 c.Nxt kptrNull 0 |> ignore

let private tcDiscardPayload (c: TcpConn) =
    for i = c.Head to c.Tail - 1 do bufRelease c.Queue.[i % tcQMax].Buf
    c.Head <- c.Tail
    if c.PendingCount <> 0 then
        for i = 0 to tcRxMax - 1 do
            let h = c.Pending.[i].Buf
            if h > 0 then bufRelease h
        c.PendingCount <- 0

let private tcRelease (s: TcpStack) slot (c: TcpConn) =
    tcDiscardPayload c
    s.Connections.[slot] <- None

// A reader waiting for send credits also needs a terminal error to wake
// it. Keep the slot until the error is published or its reader is gone.
let private tcReportFailure s slot (c: TcpConn) =
    let sent =
        if c.ConnectDue then tcReply s c c.ConnectOp c.ConnectReq c.State
        else tcReply s c nmTcpClosed c.CloseReq c.State
    if sent || endpointSendRoom (netReplyPort c.Session) = ENDPOINT_CLOSED then tcRelease s slot c

let private tcFail s slot (c: TcpConn) status =
    if c.State = 1 || c.State = 2 then
        c.ConnectDue <- c.State = 1 || (c.ConnectDue && c.ParentSock < 0)
        c.State <- status
        c.Closing <- false
        // Free discarded grants before attempting to allocate the error.
        tcDiscardPayload c
        tcReportFailure s slot c
    elif c.State > 0 then tcRelease s slot c

let tcOpen (s: TcpStack) session op req port (route: StackRoute option) =
    match route with
    | None -> tcReject s session -1L op req -3
    | Some r ->
        let mutable slot = 0
        while slot < tcMax && Option.isSome s.Connections.[slot] do slot <- slot + 1
        let mutable active = 0
        let mutable sessTotal = 0
        let mutable i = 0
        while i < tcMax do
            match s.Connections.[i] with
            | Some c when c.Session = session ->
                sessTotal <- sessTotal + 1
                if op = nmWebConnect && not c.Closing then active <- active + 1
            | _ -> ()
            i <- i + 1
        if port <= 0L || port > 65535L then tcReject s session -1L op req -5
        elif slot = tcMax || sessTotal >= tcSessionQuota || (op = nmWebConnect && active >= netWebStreams) then
            tcReject s session -1L op req -2
        else
            let mutable local = s.NextPort
            let mutable taken = true
            while taken do
                taken <- false
                for i = 0 to tcMax - 1 do
                    match s.Connections.[i] with
                    | Some existing when existing.LocalPort = local -> taken <- true
                    | _ -> ()
                s.NextPort <- if local = 65535 then 49152 else local + 1
                if taken then local <- s.NextPort
            s.NextId <- (s.NextId + tcMax) &&& tcIdMask
            let iss = tcNextIss s
            let c =
                { Route = r; Session = session; Socket = s.NextId + slot; ParentSock = -1; ConnectOp = op; ConnectReq = req
                  LocalPort = local; RemotePort = int port; Iss = iss
                  LocalMss = min netMaxData (r.Mtu - (if r.Source.V6 then 60 else 40))
                  Queue = Array.zeroCreate tcQMax
                  Pending = Array.init tcRxMax (fun _ -> { Buf = 0; At = 0L; Len = 0; Start = 0<bytes> }); PendingCount = 0
                  State = 1; Irs = 0L; PeerMss = 0; Una = 0L; Nxt = 0L; End = 0L; Head = 0; Tail = 0; Next = 0
                  Rcv = 0L; RemoteFin = -1L; PeerFin = false; AckDue = false; EofDue = false; ConnectDue = false
                  Credit = 0L; CreditedBuffers = 0; ReadSlots = (if op = nmWebConnect then netWebWindow else -1)
                  WindowEnd = 0L; WindowSeq = 0L; WindowAck = 0L; Dup = 0
                  Cwnd = 0; Threshold = 65535; CaCredit = 0L; RecoveryEnd = 0L
                  Deadline = s.Now () + tcRto; Rto = tcRto; Retries = 0; Rexmit = 0; OutOfOrder = 0
                  Closing = false; CloseReq = 0L; CloseAt = 0L<us>; FinSent = false }
            s.Connections.[slot] <- Some c
            tcSeg s c 0x02 0L kptrNull 0 |> ignore

let tcListen (s: TcpStack) session op req port =
    if port <= 0L || port > 65535L then tcReject s session -1L op req -5
    else
        let mutable slot = -1
        let mutable dup = false
        let mutable sessTotal = 0
        for i = 0 to tcMax - 1 do
            match s.Connections.[i] with
            | None when slot < 0 -> slot <- i
            | Some existing ->
                if existing.Session = session then sessTotal <- sessTotal + 1
                if existing.State = 4 && existing.LocalPort = int port then dup <- true
            | _ -> ()
        if dup then tcReject s session -1L op req -3
        elif slot < 0 || sessTotal >= tcSessionQuota then tcReject s session -1L op req -2
        else
            s.NextId <- (s.NextId + tcMax) &&& tcIdMask
            let dummyAddr = { V6 = false; Hi = 0L; Lo = 0L }
            let dummyRoute = { Link = -1; Source = dummyAddr; Destination = dummyAddr; Hop = dummyAddr; Mtu = 1500 }
            let c =
                { Route = dummyRoute; Session = session; Socket = s.NextId + slot; ParentSock = -1
                  ConnectOp = op; ConnectReq = req; LocalPort = int port; RemotePort = 0; Iss = 0L
                  LocalMss = netMaxData; Queue = Array.zeroCreate tcQMax
                  Pending = Array.init tcRxMax (fun _ -> { Buf = 0; At = 0L; Len = 0; Start = 0<bytes> }); PendingCount = 0
                  State = 4; Irs = 0L; PeerMss = 0; Una = 0L; Nxt = 0L; End = 0L; Head = 0; Tail = 0; Next = 0
                  Rcv = 0L; RemoteFin = -1L; PeerFin = false; AckDue = false; EofDue = false; ConnectDue = false
                  Credit = 0L; CreditedBuffers = 0; ReadSlots = -1
                  WindowEnd = 0L; WindowSeq = 0L; WindowAck = 0L; Dup = 0
                  Cwnd = 0; Threshold = 65535; CaCredit = 0L; RecoveryEnd = 0L
                  Deadline = 0L<us>; Rto = tcRto; Retries = 0; Rexmit = 0; OutOfOrder = 0
                  Closing = false; CloseReq = 0L; CloseAt = 0L<us>; FinSent = false }
            s.Connections.[slot] <- Some c
            tcReply s c op req 0 |> ignore

let private tcFind (s: TcpStack) session sock =
    match s.Connections.[int sock &&& (tcMax - 1)] with
    | Some c when c.Session = session && int64 c.Socket = sock && c.State = 2 -> Some c
    | _ -> None

let tcConsumed s session sock count =
    match tcFind s session sock with
    | Some c when c.ReadSlots >= 0 && count > 0L && count <= int64 (netWebWindow - c.ReadSlots) ->
        c.ReadSlots <- c.ReadSlots + int count
    | _ -> ()

let tcEnqueue (s: TcpStack) session h =
    let m = netMsgOf h
    match tcFind s session m.sock with
    | Some c when not c.Closing && m.len > 0L && m.len <= int64 netMaxData &&
                  c.Tail - c.Head < tcQMax && not (kIsNull (bufAtPtr h (ndHeadroom + netMsgData) (int m.len))) ->
        let len = int m.len
        c.Queue.[c.Tail % tcQMax] <- { Buf = h; Len = len; At = c.End }
        c.End <- c.End + int64 len
        c.Tail <- c.Tail + 1
    | _ -> bufRelease h

let private tcPayload (q: TcpQueued) offset = kAdd (netData q.Buf) ((int (offset - q.At)) * 1<bytes>)

// Zero-copy TX fast path: when sending a complete app-owned nmTcpSend buffer
// whose payload already sits at +(ndHeadroom + netMsgData) = +256 and no NIC
// TX ring entry still holds a reference (bufRefs = 1), prepend L2/L3/L4
// headers directly ahead of +256 and hand the retained grant to the NIC (0 copies).
let private tcSegBuf (s: TcpStack) (c: TcpConn) flags off (q: TcpQueued) len =
    let r = c.Route
    let head = if r.Source.V6 then 74 else 54
    let frameOff = ndHeadroom + netMsgData - head
    if len <= 0 || off <> q.At || len <> q.Len || flags &&& 2 <> 0 ||
       frameOff < 48 || bufRefs q.Buf <> 1 then
        tcSeg s c flags off (tcPayload q off) len
    else
        let mac = if ndLinkUp.[r.Link] = 0 then -1L else s.Resolve r
        let room = if mac < 0L then -1 else ndTxSpace r.Link
        if room <= 0 then
            if room = 0 then s.Blocked <- Choose(ndStackWritable r.Link, s.Blocked)
            false
        else
            let h = q.Buf
            ndSetFrameOff h frameOff
            ndSetDataOff h (ndHeadroom + netMsgData)
            ndSetAux h 0
            ndSetHdrs h 0
            let f = ndFrameK h
            tcHeader c f mac flags off len false |> ignore
            let features =
                if r.Source.V6 then
                    let t = kAdd f 54<bytes>
                    writeBE16 (kAdd t 16<bytes>) (ip6Checksum f t 6 (head + len - 54))
                    0
                else ndfTxIpCsum ||| ndfTxL4Csum
            bufRetain h
            let sent = s.Tx r.Link h (head + len) features = 1
            if not sent then ndSetFrameOff h 0
            elif flags &&& 16 <> 0 then c.AckDue <- false
            sent

let private tcTso (s: TcpStack) (c: TcpConn) winEnd =
    let mss = c.PeerMss
    let mutable stop = c.Next
    let mutable go = true
    let mutable bytes = 0
    while go && stop < c.Tail do
        let q = c.Queue.[stop % tcQMax]
        if q.Len > mss || q.At + int64 q.Len > winEnd || bytes + q.Len > 43 * netMaxData then go <- false
        else
            stop <- stop + 1
            bytes <- bytes + q.Len
            go <- q.Len = mss
    if stop <= c.Next + 1 || ndLinkUp.[c.Route.Link] = 0 || ndTxSpace c.Route.Link <= 0 then false
    else
        let mac = s.Resolve c.Route
        if mac < 0L then false
        else
            let h = bufAlloc (ndHeadroom + 54 + bytes)
            if h <= 0 then false
            else
                ndSetFrameOff h 0
                ndSetDataOff h 0
                let f = ndFrameK h
                tcHeader c f mac 0x18 c.Nxt mss true |> ignore
                let mutable at = kAdd f 54<bytes>
                for i = c.Next to stop - 1 do
                    let q = c.Queue.[i % tcQMax]
                    netCopy at (netData q.Buf) q.Len
                    at <- kAdd at (q.Len * 1<bytes>)
                ndSetAux h mss
                ndSetHdrs h 14 34
                if s.Tx c.Route.Link h (54 + bytes) (ndfTxTso ||| ndfTxIpCsum ||| ndfTxL4Csum) = 0 then false
                else
                    c.Nxt <- c.Nxt + int64 bytes
                    c.Next <- stop
                    c.AckDue <- false
                    s.TsoQueued c.Route.Link
                    true

let private tcPush (s: TcpStack) (c: TcpConn) =
    let wasIdle = c.Nxt = c.Una
    let tso = not c.Route.Source.V6 && s.Tso c.Route.Link
    let flight = min c.Cwnd ((if tso then 44 else 32) * c.PeerMss)
    let winEnd = min c.WindowEnd (c.Una + int64 flight)
    let mutable go = true
    while go && c.Nxt < c.End && c.Nxt < winEnd do
        let q = c.Queue.[c.Next % tcQMax]
        if not (tso && c.Nxt = q.At && q.Len = c.PeerMss && tcTso s c winEnd) then
            let len = int (min (int64 c.PeerMss) (min (winEnd - c.Nxt) (q.At + int64 q.Len - c.Nxt)))
            if tcSegBuf s c 0x18 c.Nxt q len then
                c.Nxt <- c.Nxt + int64 len
                if c.Nxt = q.At + int64 q.Len then c.Next <- c.Next + 1
            else go <- false
    if go && c.Closing && not c.FinSent && c.Nxt = c.End && c.Nxt < winEnd then
        if tcSeg s c 0x11 c.Nxt kptrNull 0 then
            c.FinSent <- true
            c.Nxt <- c.Nxt + 1L
    if wasIdle && c.Nxt > c.Una then c.Deadline <- s.Now () + c.Rto

let private tcRetransmit (s: TcpStack) (c: TcpConn) =
    if c.Una < c.End then
        let q = c.Queue.[c.Head % tcQMax]
        let len = int (min (int64 c.PeerMss) (min (c.Nxt - c.Una) (q.At + int64 q.Len - c.Una)))
        tcSegBuf s c 0x18 c.Una q len
    elif c.FinSent then tcSeg s c 0x11 c.Una kptrNull 0
    else false

let private tcReduceWindow (c: TcpConn) =
    c.Threshold <- max (2 * c.PeerMss) (int (c.Nxt - c.Una) / 2)
    c.CaCredit <- 0L

let private tcAck (s: TcpStack) (c: TcpConn) a seq win pure =
    let right = a + int64 win
    if a > c.Una then
        let newlyAcked = a - c.Una
        c.Una <- a
        c.Dup <- 0
        c.Retries <- 0
        c.Rto <- tcRto
        c.Deadline <- s.Now () + tcRto
        let mutable go = true
        while go && c.Head < c.Tail do
            let q = c.Queue.[c.Head % tcQMax]
            if q.At + int64 q.Len > a then go <- false
            else
                c.Credit <- c.Credit + int64 q.Len
                c.CreditedBuffers <- c.CreditedBuffers + 1
                bufRelease q.Buf
                c.Head <- c.Head + 1
        if c.RecoveryEnd > 0L then
            if a >= c.RecoveryEnd then
                c.RecoveryEnd <- 0L
                c.Cwnd <- c.Threshold
            elif tcRetransmit s c then c.Rexmit <- c.Rexmit + 1
        elif c.Cwnd < c.Threshold then
            c.Cwnd <- c.Cwnd + int (min newlyAcked (int64 c.PeerMss))
        elif c.Cwnd < 65535 then
            c.CaCredit <- c.CaCredit + newlyAcked
            if c.CaCredit >= int64 c.Cwnd then
                c.CaCredit <- c.CaCredit - int64 c.Cwnd
                c.Cwnd <- c.Cwnd + c.PeerMss
    elif pure && seq = tcAckOffset c && c.Una < c.Nxt && c.WindowEnd = right then
        c.Dup <- c.Dup + 1
        if c.Dup = 3 && c.RecoveryEnd = 0L && tcRetransmit s c then
            c.Rexmit <- c.Rexmit + 1
            tcReduceWindow c
            c.Cwnd <- c.Threshold
            c.RecoveryEnd <- c.Nxt
            c.Deadline <- s.Now () + c.Rto
    if seq > c.WindowSeq || (seq = c.WindowSeq && a >= c.WindowAck) then
        c.WindowEnd <- right
        c.WindowSeq <- seq
        c.WindowAck <- a

let private tcDeliver (s: TcpStack) (c: TcpConn) h start len =
    // A browser may be reading another socket. Stop advancing Rcv (hence
    // the peer's send window) rather than overrunning its bounded inbox.
    if c.Closing && c.ReadSlots >= 0 then true  // full close, not a half-close
    elif c.ReadSlots = 0 then false
    else
        let port = netReplyPort c.Session
        let room = endpointSendRoom port
        if room <= 0 then
            if room = 0 then s.Blocked <- Choose(EndpointWritable(port, 1), s.Blocked)
            false
        else
            let dataOff = ndHeadroom + int start
            // Zero-copy RX fast path: write NetMsg into the pre-reserved ndHeadroom=128
            // region (+32..+120, untouched by NIC DMA at +128..), point ndOffData at the
            // TCP payload in-place, and hand the NIC grant straight to the app (0 copies).
            if bufRefs h = 1 && ndFrameOff h = ndHeadroom &&
               dataOff >= netMsgRxOff + netMsgBytes && not (kIsNull (bufAtPtr h dataOff len)) then
                bufRetain h
                ndSetFrameOff h netMsgRxOff
                ndSetDataOff h dataOff
                kZero (ndFrameK h) (netMsgBytes * 1<bytes>)
                ndSetFlags h ndfMsg
                ndSetAux h nmTcpData
                ndSetLen h netMsgBytes
                let mutable m = netMsgOf h
                m.op <- int64 nmTcpData
                m.req <- 0L
                m.sock <- int64 c.Socket
                m.len <- int64 len
                if s.Reply c.Session h = 1 then
                    if c.ReadSlots > 0 then c.ReadSlots <- c.ReadSlots - 1
                    true
                else
                    // Restore header metadata; Ethernet/IP/TCP frame at +128.. was untouched.
                    ndSetFrameOff h 0
                    ndSetDataOff h 0
                    ndSetFlags h 0
                    ndSetAux h 0
                    false
            else
                let out = tcMessage s c.Session nmTcpData 0L
                if out <= 0 then false
                else
                    let mutable m = netMsgOf out
                    m.sock <- int64 c.Socket
                    m.len <- int64 len
                    netCopy (netData out) (kAdd (ndFrameK h) start) len
                    if s.Reply c.Session out <> 1 then false
                    else
                        if c.ReadSlots > 0 then c.ReadSlots <- c.ReadSlots - 1
                        true

let private tcFlushReceive (s: TcpStack) (c: TcpConn) =
    if not c.ConnectDue && not c.PeerFin then
        let mutable go = true
        while go && c.PendingCount > 0 do
            let mutable best = -1
            let mutable furthest = c.Rcv
            for i = 0 to tcRxMax - 1 do
                let p = c.Pending.[i]
                if p.Buf > 0 then
                    let stop = if c.RemoteFin >= 0L then min c.RemoteFin (p.At + int64 p.Len) else p.At + int64 p.Len
                    if stop <= c.Rcv then
                        bufRelease p.Buf
                        p.Buf <- 0
                        c.PendingCount <- c.PendingCount - 1
                    elif p.At <= c.Rcv && stop > furthest then
                        best <- i
                        furthest <- stop
            if best < 0 then go <- false
            else
                let p = c.Pending.[best]
                let advance = int (furthest - c.Rcv)
                if tcDeliver s c p.Buf (p.Start + int (c.Rcv - p.At) * 1<bytes>) advance then
                    c.Rcv <- furthest
                    c.AckDue <- true
                    bufRelease p.Buf
                    p.Buf <- 0
                    c.PendingCount <- c.PendingCount - 1
                else go <- false
        if c.RemoteFin = c.Rcv then
            c.PeerFin <- true
            c.EofDue <- true
            c.AckDue <- true
            for i = 0 to tcRxMax - 1 do
                let p = c.Pending.[i]
                if p.Buf > 0 then
                    bufRelease p.Buf
                    p.Buf <- 0
            c.PendingCount <- 0

let private tcReceive (s: TcpStack) (c: TcpConn) h start offset len fin =
    let expect = c.Rcv
    let limit = expect + int64 tcWindow
    let tail = offset + int64 len
    if fin && tail >= expect && tail < limit && (c.RemoteFin < 0L || tail < c.RemoteFin) then c.RemoteFin <- tail
    let first = max offset expect
    let stop = min tail (if c.RemoteFin >= 0L then c.RemoteFin else limit)
    if stop > first then
        let bytes = int (stop - first)
        let at = (start + int (first - offset)) * 1<bytes>
        if first = expect && not c.ConnectDue && tcDeliver s c h at bytes then c.Rcv <- stop
        else
            let mutable slot = -1
            let mutable duplicate = false
            for i = 0 to tcRxMax - 1 do
                let p = c.Pending.[i]
                if p.Buf = 0 && slot < 0 then slot <- i
                elif p.Buf > 0 && p.At <= first && p.At + int64 p.Len >= stop then duplicate <- true
            if slot >= 0 && not duplicate then
                bufRetain h
                let p = c.Pending.[slot]
                p.Buf <- h
                p.At <- first
                p.Len <- bytes
                p.Start <- at
                c.PendingCount <- c.PendingCount + 1
                if first > expect then c.OutOfOrder <- c.OutOfOrder + 1
    tcFlushReceive s c
    if offset <> expect || fin || c.Rcv > tail || c.AckDue then tcAckNow s c
    elif c.Rcv > expect then c.AckDue <- true

let private tcPeerMss t hl fallback =
    let mutable mss = fallback
    let mutable i = 20
    while i < hl do
        let kind = kRd8 t (i * 1<bytes>)
        if kind = 0 then i <- hl
        elif kind = 1 then i <- i + 1
        elif i + 1 >= hl then i <- hl
        else
            let n = kRd8 t ((i + 1) * 1<bytes>)
            if n < 2 || n > hl - i then i <- hl
            else
                if kind = 2 && n = 4 then
                    let requested = netRd16 (kAdd t ((i + 2) * 1<bytes>))
                    if requested > 0 then mss <- max tcMinMss requested
                i <- i + n
    mss

let private tcOnSegment (s: TcpStack) slot (c: TcpConn) h start hl len =
    let t = kAdd (ndFrameK h) (start * 1<bytes>)
    let seq = u32ToI64 (readBE32 (kAdd t 4<bytes>))
    let ack = u32ToI64 (readBE32 (kAdd t 8<bytes>))
    let flags = kRd8 t 13<bytes>
    let win = netRd16 (kAdd t 14<bytes>)
    let hasAck = flags &&& 16 <> 0
    let rst = flags &&& 4 <> 0
    let syn = flags &&& 2 <> 0
    let fin = flags &&& 1 <> 0
    if c.State = 1 then
        if hasAck && ack = ((c.Iss + 1L) &&& tcSeqMask) then
            if rst then tcFail s slot c -4
            elif syn then
                c.Irs <- seq
                c.State <- 2
                c.PeerMss <- min c.LocalMss (tcPeerMss t hl (if c.Route.Source.V6 then 1220 else 536))
                c.Cwnd <- min (10 * c.PeerMss) (max (2 * c.PeerMss) 14600)
                c.WindowEnd <- int64 win
                c.Retries <- 0
                c.Rto <- tcRto
                c.Deadline <- s.Now () + tcRto
                c.ConnectDue <- not (tcReply s c c.ConnectOp c.ConnectReq 0)
                tcAckNow s c
                if len > 0 || fin then tcReceive s c h (start + hl) 0L len fin
    elif c.State = 5 then
        let expect = (c.Irs + 1L) &&& tcSeqMask
        if rst then
            // RFC 5961 / 793: require exact sequence match in SYN-RCVD before dropping half-open slot.
            if seq = expect then tcRelease s slot c
        elif syn && not hasAck then tcSeg s c 0x12 0L kptrNull 0 |> ignore
        elif hasAck && ack = ((c.Iss + 1L) &&& tcSeqMask) then
            c.State <- 2
            c.WindowEnd <- int64 win
            c.Retries <- 0
            c.Rto <- tcRto
            c.Deadline <- s.Now () + tcRto
            c.ConnectDue <- not (tcReply s c nmTcpAccept 0L 0)
            if len > 0 || fin then tcReceive s c h (start + hl) 0L len fin
    else
        let expect = tcAckOffset c
        let offset = expect + tcDiff seq (c.Irs + 1L + expect)
        let segEnd = offset + int64 len + (if fin then 1L else 0L)
        if c.State = 3 then
            if fin && segEnd = expect then
                c.CloseAt <- s.Now () + 2000000L<us>
                tcAckNow s c
        elif rst then
            if offset = expect then tcFail s slot c -1
            elif offset > expect && offset < expect + int64 tcWindow then tcAckNow s c
        elif syn then tcAckNow s c  // includes a repeated SYN-ACK after our ACK was lost
        elif offset >= expect + int64 tcWindow || (if len > 0 || fin then segEnd <= expect else offset < expect) then tcAckNow s c
        elif hasAck then
            let a = c.Una + tcDiff ack (c.Iss + 1L + c.Una)
            if a > c.Nxt then tcAckNow s c
            else
                if a >= c.Una then tcAck s c a offset win (len = 0 && not fin)
                if not c.PeerFin && (len > 0 || fin) then tcReceive s c h (start + hl) offset len fin
                elif c.PeerFin && (len > 0 || fin) then tcAckNow s c

let tcOnIp (s: TcpStack) nd h src dst start bytes =
    if bytes >= 20 then
        let t = kAdd (ndFrameK h) (start * 1<bytes>)
        let hl = (kRd8 t 12<bytes> >>> 4) * 4
        if hl >= 20 && hl <= bytes && bytes - hl <= netMaxData then
            let rp = netRd16 t
            let lp = netRd16 (kAdd t 2<bytes>)
            let mutable slot = 0
            let mutable matched = false
            while not matched && slot < tcMax do
                match s.Connections.[slot] with
                | Some c when c.State > 0 && c.State <> 4 && c.Route.Link = nd && c.LocalPort = lp && c.RemotePort = rp &&
                              c.Route.Destination = src && c.Route.Source = dst ->
                    tcOnSegment s slot c h start hl (bytes - hl)
                    matched <- true
                | _ -> ()
                slot <- slot + 1
            if not matched && not src.V6 then
                let flags = kRd8 t 13<bytes>
                let syn = flags &&& 2 <> 0
                let hasAck = flags &&& 16 <> 0
                let rst = flags &&& 4 <> 0
                if syn && not hasAck && not rst then
                    let mutable listener : TcpConn option = None
                    for i = 0 to tcMax - 1 do
                        match s.Connections.[i] with
                        | Some c when c.State = 4 && c.LocalPort = lp -> listener <- Some c
                        | _ -> ()
                    match listener with
                    | Some lst ->
                        let mutable freeSlot = -1
                        let mutable halfOpen = 0
                        let mutable sessTotal = 0
                        for i = 0 to tcMax - 1 do
                            match s.Connections.[i] with
                            | None when freeSlot < 0 -> freeSlot <- i
                            | Some existing ->
                                if existing.Session = lst.Session then sessTotal <- sessTotal + 1
                                if existing.State = 5 && existing.ParentSock = lst.Socket then halfOpen <- halfOpen + 1
                            | _ -> ()
                        if freeSlot >= 0 && halfOpen < tcSynBacklogMax && sessTotal < tcSessionQuota then
                            match s.Route4 (int src.Lo) with
                            | Some r ->
                                let childRoute = { r with Link = nd; Source = dst; Destination = src }
                                let peerMss = min (min netMaxData (childRoute.Mtu - 40)) (tcPeerMss t hl 536)
                                s.NextId <- (s.NextId + tcMax) &&& tcIdMask
                                let iss = tcNextIss s
                                let seq = u32ToI64 (readBE32 (kAdd t 4<bytes>))
                                let win = netRd16 (kAdd t 14<bytes>)
                                let child =
                                    { Route = childRoute; Session = lst.Session; Socket = s.NextId + freeSlot
                                      ParentSock = lst.Socket; ConnectOp = nmTcpAccept; ConnectReq = 0L
                                      LocalPort = lp; RemotePort = rp; Iss = iss
                                      LocalMss = min netMaxData (childRoute.Mtu - 40)
                                      Queue = Array.zeroCreate tcQMax
                                      Pending = Array.init tcRxMax (fun _ -> { Buf = 0; At = 0L; Len = 0; Start = 0<bytes> }); PendingCount = 0
                                      State = 5; Irs = seq; PeerMss = peerMss; Una = 0L; Nxt = 0L; End = 0L; Head = 0; Tail = 0; Next = 0
                                      Rcv = 0L; RemoteFin = -1L; PeerFin = false; AckDue = false; EofDue = false; ConnectDue = false
                                      Credit = 0L; CreditedBuffers = 0; ReadSlots = -1
                                      WindowEnd = int64 win; WindowSeq = 0L; WindowAck = 0L; Dup = 0
                                      Cwnd = min (10 * peerMss) (max (2 * peerMss) 14600); Threshold = 65535; CaCredit = 0L; RecoveryEnd = 0L
                                      Deadline = s.Now () + tcRto; Rto = tcRto; Retries = 0; Rexmit = 0; OutOfOrder = 0
                                      Closing = false; CloseReq = 0L; CloseAt = 0L<us>; FinSent = false }
                                s.Connections.[freeSlot] <- Some child
                                tcSeg s child 0x12 0L kptrNull 0 |> ignore
                            | None -> ()
                    | None -> ()

let tcClose (s: TcpStack) session sock req =
    let slot = int sock &&& (tcMax - 1)
    match s.Connections.[slot] with
    | Some c when c.Session = session && int64 c.Socket = sock && c.State = 4 ->
        tcReply s c nmTcpClosed req 0 |> ignore
        tcRelease s slot c
    | Some c when c.Session = session && int64 c.Socket = sock && c.State = 2 && not c.Closing ->
        c.Closing <- true
        c.CloseReq <- req
        c.CloseAt <- s.Now () + 5000000L<us>
    | _ -> tcReject s session sock nmTcpClosed req -5

let tcAbort (s: TcpStack) session sock req =
    match tcFind s session sock with
    | Some c ->
        tcSeg s c 0x14 c.Nxt kptrNull 0 |> ignore
        c.CloseReq <- req
        tcFail s (int sock &&& (tcMax - 1)) c -2
    | None -> tcReject s session sock nmTcpClosed req -5

let private tcNotify (s: TcpStack) (c: TcpConn) =
    if c.ConnectDue then c.ConnectDue <- not (tcReply s c c.ConnectOp c.ConnectReq 0)
    // Flushing after a credit or reply-space wake can itself make EOF due.
    tcFlushReceive s c
    if c.EofDue then c.EofDue <- not (tcReply s c nmTcpEof 0L 0)
    if c.Credit > 0L then
        let h = tcMessage s c.Session nmTcpSent 0L
        if h > 0 then
            let mutable m = netMsgOf h
            m.sock <- int64 c.Socket
            m.len <- c.Credit
            m.arg <- int64 c.CreditedBuffers
            if s.Reply c.Session h = 1 then
                c.Credit <- 0L
                c.CreditedBuffers <- 0

let private tcProbeWindow (s: TcpStack) (c: TcpConn) =
    let q = c.Queue.[c.Next % tcQMax]
    if tcSeg s c 0x10 c.Nxt (tcPayload q c.Nxt) 1 then
        c.Nxt <- c.Nxt + 1L
        if c.Nxt = q.At + int64 q.Len then c.Next <- c.Next + 1

let tcAdvance (s: TcpStack) =
    let now = s.Now ()
    let mutable due = deadlineNever
    s.Blocked <- Never
    for slot = 0 to tcMax - 1 do
        match s.Connections.[slot] with
        | None -> ()
        | Some c ->
            if c.State < 0 then tcReportFailure s slot c
            elif c.State = 4 then ()
            elif not (s.RouteAlive c.Route) then tcFail s slot c -7
            elif c.State = 1 then
                if now >= c.Deadline then
                    if c.Retries >= 7 then tcFail s slot c -1
                    else
                        c.Retries <- c.Retries + 1
                        c.Deadline <- now + 600000L<us>
                        tcSeg s c 0x02 0L kptrNull 0 |> ignore
            elif c.State = 5 then
                if now >= c.Deadline then
                    if c.Retries >= 7 then tcRelease s slot c
                    else
                        c.Retries <- c.Retries + 1
                        c.Deadline <- now + 600000L<us>
                        tcSeg s c 0x12 0L kptrNull 0 |> ignore
            elif c.State = 3 then
                if now >= c.CloseAt then tcRelease s slot c
                elif c.AckDue then tcAckNow s c
            else
                if c.ConnectDue || c.PendingCount > 0 || c.EofDue || c.Credit > 0L || (not c.PeerFin && c.RemoteFin = c.Rcv) then
                    tcNotify s c
                if c.Nxt < c.End || (c.Closing && not c.FinSent) then tcPush s c
                if c.AckDue then tcAckNow s c
                if c.Closing && c.FinSent && c.Una = c.Nxt && c.PeerFin && not c.EofDue && c.Credit = 0L then
                    if tcReply s c nmTcpClosed c.CloseReq 0 then
                        c.State <- 3
                        c.CloseAt <- now + 2000000L<us>
                    elif now >= c.CloseAt then tcRelease s slot c
                elif c.Closing && now >= c.CloseAt then tcFail s slot c -6
                elif now >= c.Deadline then
                    if c.Una < c.Nxt then
                        if c.Retries >= 8 then tcFail s slot c -6
                        else
                            if tcRetransmit s c then c.Rexmit <- c.Rexmit + 1
                            c.Retries <- c.Retries + 1
                            c.Dup <- 0
                            tcReduceWindow c
                            c.Cwnd <- c.PeerMss
                            c.RecoveryEnd <- 0L
                            c.Rto <- min (c.Rto * 2L) 2400000L<us>
                            c.Deadline <- now + c.Rto
                    elif c.Nxt < c.End && c.WindowEnd <= c.Nxt then
                        tcProbeWindow s c
                        c.Deadline <- now + tcRto
                    elif c.Closing && not c.FinSent && c.Nxt = c.End && c.WindowEnd <= c.Nxt then
                        // Zero-window probe while closing so the peer re-opens its window and we can send FIN.
                        tcSeg s c 0x10 (c.Nxt - 1L) kptrNull 0 |> ignore
                        c.Deadline <- now + tcRto
            // An idle established socket (or a listener) has no clock.
            // A persist probe needs a zero window AND queued data or FIN.
            if Option.isSome s.Connections.[slot] then
                if c.State = 3 || c.Closing then due <- deadlineEarliest due (deadlineAtUs c.CloseAt)
                if c.State = 1 || c.State = 5 ||
                   (c.State = 2 && (c.Una < c.Nxt ||
                    (c.WindowEnd <= c.Nxt && (c.Nxt < c.End || (c.Closing && not c.FinSent))))) then
                    due <- deadlineEarliest due (deadlineAtUs c.Deadline)
    due

let tcDropNd (s: TcpStack) nd onlyV4 =
    for slot = 0 to tcMax - 1 do
        match s.Connections.[slot] with
        | Some c when c.State <> 4 && c.Route.Link = nd && (not onlyV4 || not c.Route.Source.V6) -> tcFail s slot c -7
        | _ -> ()

let tcDropSession (s: TcpStack) session =
    for slot = 0 to tcMax - 1 do
        match s.Connections.[slot] with
        | Some c when c.Session = session ->
            if c.State = 2 && not c.FinSent && s.RouteAlive c.Route then
                tcSeg s c 0x14 c.Nxt kptrNull 0 |> ignore
            tcRelease s slot c
        | _ -> ()
