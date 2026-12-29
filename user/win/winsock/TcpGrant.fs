module TcpGrant

// ============================================================================
// Outbound TCP for one guest process, limited to one IPv4 address and port.
//
// Each grant owns a fresh endpoint from netWebDelegate, and therefore its own
// netsvc session: no socket, credit or reply is shared with another grant.
// The guest names streams by opaque tokens; netsvc socket ids never leave here.
//
// Streams, credits and cleanup are written against Link, a bounded packet
// port. ofEndpoint (native build) carries it over the NetEndpoint.
//
// A grant belongs to the process its endpoint was delegated to, and its calls
// are serialized by that process.
// ============================================================================

// ---------------------------------------------------------------- results
let wsaDenied = -10013L
let wsaInvalid = -10022L
let wsaTooMany = -10024L
let wsaWouldBlock = -10035L
let wsaNotSocket = -10038L
let wsaUnsupported = -10045L
let wsaNetDown = -10050L
let wsaUnreachable = -10051L
let wsaAborted = -10053L
let wsaReset = -10054L
let wsaNoBuffers = -10055L
let wsaTimedOut = -10060L
let wsaRefused = -10061L

let opConnect = 1L
let opSend = 2L
let opRecv = 3L
let opPoll = 4L
let opClose = 5L

// Same bits as NetCap.
let pollRead = 1L
let pollWrite = 4L
let pollHangup = 16L
let pollInvalid = 32L

let maxTransfer = 1460
let maxStreams = 5          // netWebStreams
let receiveWindow = 16      // netWebWindow
let sendWindow = 32         // unacknowledged sends per stream; netsvc holds 64
let maxToken = 0x1FFFFFFFL
// One deadline covers everything a call waits for, below the caller's 5 s.
// netsvc may take 9.5 s to report a connect; see handle for a late reply.
let callWaitMs = 4500L
let controlWaitMs = 1000L

// ---------------------------------------------------------------- transport
let kindIgnored = 0
let kindReady = 1           // stack -> grant: the session is open
let kindConnect = 2         // Ip Port Req -> Req Status Sock
let kindSend = 3            // Sock Data
let kindSent = 4            // Sock Count = sends acknowledged
let kindData = 5            // Sock Data
let kindCredit = 6          // Sock Count = kindData packets consumed
let kindEof = 7             // Sock
let kindClose = 8           // Sock: orderly
let kindAbort = 9           // Sock: reset
let kindClosed = 10         // Sock Status
let kindDown = 11           // the transport is gone
let kindBarrier = 12        // answered by kindReady after all earlier requests

type Packet =
    { Kind: int; Sock: int64; Req: int64; Ip: int64; Port: int
      Count: int; Status: int; Data: byte[] }

type Link =
    { Clock: unit -> int64               // monotonic ms
      Room: unit -> int                  // free request slots; negative = closed
      Send: Packet -> int64 -> int       // wait ms; 1 sent, 0 no room, -1 closed
      Receive: int64 -> Packet option    // wait ms
      Shut: unit -> unit }

let private packet kind sock count =
    { Kind = kind; Sock = sock; Req = 0L; Ip = 0L; Port = 0
      Count = count; Status = 0; Data = Array.zeroCreate<byte> 0 }

// ---------------------------------------------------------------- state
type Stream = private {
    Token: int64
    Sock: int64
    Inbox: Packet option[]
    mutable Head: int
    mutable Count: int
    mutable Offset: int
    mutable Credit: int                  // consumed packets not yet returned
    mutable Outstanding: int
    mutable Eof: bool
    mutable Error: int64
}

type Grant = private {
    Link: Link
    Ip: int64
    Port: int
    Streams: Stream option[]
    Controls: ResizeArray<Packet>        // closes and aborts still to be sent
    Closing: ResizeArray<int64>          // sockets closed but not yet reported closed
    mutable Dialing: int                 // connects without a reply
    mutable NextToken: int64
    mutable NextReq: int64
    mutable Ready: bool
    mutable Down: bool
    mutable Revoked: bool
}

let private connectError status =
    if status = -1 then wsaTimedOut
    elif status = -2 then wsaNoBuffers
    elif status = -3 then wsaUnreachable
    elif status = -4 then wsaRefused
    elif status = -5 then wsaInvalid
    else wsaNetDown

let private streamError status =
    if status = -1 then wsaReset
    elif status = -6 then wsaTimedOut
    elif status = -7 then wsaNetDown
    else wsaAborted

let private slotOfToken (g: Grant) token =
    let mutable found = -1
    for i = 0 to maxStreams - 1 do
        match g.Streams.[i] with
        | Some s when s.Token = token -> found <- i
        | _ -> ()
    found

let private streamOfSock (g: Grant) sock =
    let mutable found : Stream option = None
    for i = 0 to maxStreams - 1 do
        match g.Streams.[i] with
        | Some s when s.Sock = sock -> found <- Some s
        | _ -> ()
    found

let private freeSlot (g: Grant) =
    let mutable found = -1
    for i = 0 to maxStreams - 1 do
        if found < 0 && Option.isNone g.Streams.[i] then found <- i
    found

// ---------------------------------------------------------------- events
let private goDown (g: Grant) =
    if not g.Down then
        g.Down <- true
        g.Controls.Clear()
        for i = 0 to maxStreams - 1 do
            match g.Streams.[i] with
            | Some s -> if s.Error = 0L then s.Error <- wsaNetDown
            | None -> ()
        g.Link.Shut ()

let private abandon (g: Grant) sock = g.Controls.Add (packet kindAbort sock 0)

let private handle (g: Grant) (p: Packet) =
    if p.Kind = kindDown then goDown g
    elif p.Kind = kindReady then
        if p.Status = 0 then g.Ready <- true
    elif p.Kind = kindConnect then
        // The matching reply is taken by awaitConnect. This one outlived its
        // caller, so nobody holds a token for the connection.
        g.Dialing <- g.Dialing - 1
        if p.Status = 0 && p.Sock > 0L then abandon g p.Sock
    else
        if p.Kind = kindClosed then
            let mutable i = 0
            while i < g.Closing.Count do
                if g.Closing.[i] = p.Sock then g.Closing.RemoveAt i
                else i <- i + 1
        match streamOfSock g p.Sock with
        | None -> ()                     // already closed by the guest
        | Some s ->
            if p.Kind = kindData then
                if s.Error = 0L then
                    if s.Count < receiveWindow && p.Data.Length > 0 && p.Data.Length <= maxTransfer then
                        s.Inbox.[(s.Head + s.Count) % receiveWindow] <- Some p
                        s.Count <- s.Count + 1
                    else
                        // Never skip bytes in a stream.
                        s.Error <- wsaAborted
                        abandon g s.Sock
            elif p.Kind = kindSent then
                let left = s.Outstanding - p.Count
                s.Outstanding <- if left > 0 then left else 0
            elif p.Kind = kindEof then s.Eof <- true
            elif p.Kind = kindClosed then
                if s.Error = 0L then s.Error <- streamError p.Status

let private drain (g: Grant) =
    let mutable budget = 256
    while budget > 0 && not g.Down do
        match g.Link.Receive 0L with
        | Some p ->
            handle g p
            budget <- budget - 1
        | None -> budget <- 0

let private remaining (g: Grant) until =
    let left = until - g.Link.Clock ()
    if left > 0L then left else 0L

let private post (g: Grant) p until =
    if g.Down then -1
    else
        let sent = g.Link.Send p (remaining g until)
        if sent < 0 then
            // Take the replies before Shut discards their queue: their
            // buffers were granted to this process.
            drain g
            goDown g
        sent

// Controls go out in order and are retained while the queue is full: a lost
// close or abort would strand a connection in netsvc. Credits follow. True
// when no control is left. until = 0 does not wait.
let private flush (g: Grant) until =
    let mutable go = true
    while go && not g.Down && g.Controls.Count > 0 do
        if post g g.Controls.[0] until = 1 then g.Controls.RemoveAt 0
        else go <- false
    for i = 0 to maxStreams - 1 do
        match g.Streams.[i] with
        | Some s when go && not g.Down && s.Credit > 0 && s.Error = 0L && not s.Eof ->
            if post g (packet kindCredit s.Sock s.Credit) 0L = 1 then s.Credit <- 0
            else go <- false
        | _ -> ()
    not g.Down && g.Controls.Count = 0

let private advance (g: Grant) =
    drain g
    flush g 0L |> ignore

// ---------------------------------------------------------------- connect
let private awaitReady (g: Grant) until =
    let mutable go = true
    while go && not g.Ready && not g.Down do
        let left = until - g.Link.Clock ()
        if left <= 0L then go <- false
        else
            match g.Link.Receive left with
            | Some p -> handle g p
            | None -> ()
    g.Ready && not g.Down

let private awaitConnect (g: Grant) req until =
    let mutable answer : Packet option = None
    let mutable go = true
    while go && not g.Down do
        let left = until - g.Link.Clock ()
        if left <= 0L then go <- false
        else
            match g.Link.Receive left with
            | Some p ->
                if p.Kind = kindConnect && p.Req = req then
                    g.Dialing <- g.Dialing - 1
                    answer <- Some p
                    go <- false
                else handle g p
            | None -> ()
    answer

let private openStream (g: Grant) =
    let until = g.Link.Clock () + callWaitMs
    advance g
    let slot = freeSlot g
    if g.Down then wsaNetDown
    elif slot < 0 || g.NextToken > maxToken then wsaTooMany
    elif not (awaitReady g until) then (if g.Down then wsaNetDown else wsaTimedOut)
    elif not (flush g until) then (if g.Down then wsaNetDown else wsaNoBuffers)
    else
        g.NextReq <- g.NextReq + 1L
        let req = g.NextReq
        let request : Packet =
            { Kind = kindConnect; Sock = 0L; Req = req; Ip = g.Ip; Port = g.Port
              Count = 0; Status = 0; Data = Array.zeroCreate<byte> 0 }
        let sent = post g request until
        if sent < 0 then wsaNetDown
        elif sent = 0 then wsaNoBuffers
        else
            g.Dialing <- g.Dialing + 1
            match awaitConnect g req until with
            | None ->
                flush g 0L |> ignore
                if g.Down then wsaNetDown else wsaTimedOut
            | Some p ->
                if p.Status <> 0 then connectError p.Status
                elif p.Sock <= 0L then wsaNetDown
                else
                    let token = g.NextToken
                    g.NextToken <- token + 1L
                    g.Streams.[slot] <-
                        Some { Token = token; Sock = p.Sock; Inbox = Array.zeroCreate receiveWindow
                               Head = 0; Count = 0; Offset = 0; Credit = 0; Outstanding = 0
                               Eof = false; Error = 0L }
                    token

let private connect (g: Grant) (buffer: byte[]) length token =
    if length <> 6L || token <> 0L || buffer.Length < 6 then wsaInvalid
    elif g.Revoked then wsaDenied
    else
        let ip =
            (int64 buffer.[0] <<< 24) ||| (int64 buffer.[1] <<< 16) |||
            (int64 buffer.[2] <<< 8) ||| int64 buffer.[3]
        let port = (int buffer.[4] <<< 8) ||| int buffer.[5]
        if ip = 0L || port = 0 || ip <> g.Ip || port <> g.Port then wsaDenied
        else openStream g

// ---------------------------------------------------------------- streams
let private send (g: Grant) (s: Stream) (buffer: byte[]) (count: int) =
    advance g
    if s.Error <> 0L then s.Error
    elif s.Outstanding >= sendWindow then wsaWouldBlock
    else
        let data = Array.zeroCreate<byte> count
        for i = 0 to count - 1 do data.[i] <- buffer.[i]
        let p : Packet =
            { Kind = kindSend; Sock = s.Sock; Req = 0L; Ip = 0L; Port = 0
              Count = 0; Status = 0; Data = data }
        let sent = post g p 0L
        if sent < 0 then wsaNetDown
        elif sent = 0 then wsaWouldBlock
        else
            s.Outstanding <- s.Outstanding + 1
            int64 count

// Data received before an error or EOF is delivered first. Zero is EOF.
let private recv (g: Grant) (s: Stream) (buffer: byte[]) (count: int) =
    advance g
    let mutable copied = 0
    while copied < count && s.Count > 0 do
        match s.Inbox.[s.Head] with
        | Some p ->
            let available = p.Data.Length - s.Offset
            let n = if available < count - copied then available else count - copied
            for i = 0 to n - 1 do buffer.[copied + i] <- p.Data.[s.Offset + i]
            copied <- copied + n
            s.Offset <- s.Offset + n
            if s.Offset = p.Data.Length then
                s.Inbox.[s.Head] <- None
                s.Head <- (s.Head + 1) % receiveWindow
                s.Count <- s.Count - 1
                s.Offset <- 0
                s.Credit <- s.Credit + 1
        | None -> s.Count <- 0
    if copied > 0 then
        flush g 0L |> ignore
        int64 copied
    elif s.Error <> 0L then s.Error
    elif s.Eof then 0L
    else wsaWouldBlock

let private poll (g: Grant) (s: Stream) =
    advance g
    let mutable mask = 0L
    if s.Count > 0 || s.Eof || s.Error <> 0L then mask <- mask ||| pollRead
    if s.Error <> 0L then mask <- mask ||| pollHangup
    elif s.Outstanding < sendWindow && g.Link.Room () > 0 then mask <- mask ||| pollWrite
    mask

let private close (g: Grant) slot (s: Stream) =
    drain g
    g.Streams.[slot] <- None
    // After an error netsvc has already released the connection, or its abort
    // is queued.
    if s.Error = 0L then
        g.Controls.Add (packet kindClose s.Sock 0)
        g.Closing.Add s.Sock
    flush g (g.Link.Clock () + controlWaitMs) |> ignore
    0L

// ---------------------------------------------------------------- interface
let createOn (link: Link) (ip: uint32) (port: int) : Grant =
    { Link = link; Ip = int64 ip &&& 0xFFFFFFFFL; Port = port
      Streams = Array.zeroCreate maxStreams; Controls = ResizeArray<Packet>()
      Closing = ResizeArray<int64>(); Dialing = 0
      NextToken = 1L; NextReq = 0L; Ready = false; Down = false; Revoked = false }

// A buffer posted between the last drain and Shut would stay granted to this
// process until it exits. Leave netsvc nothing to post first: reset every
// connection, collect the replies to abandoned connects, then wait for the
// barrier. netsvc handles requests in order, so no reply can follow it.
let private quiesce (g: Grant) =
    let start = g.Link.Clock ()
    let until = start + callWaitMs
    for i = 0 to maxStreams - 1 do
        match g.Streams.[i] with
        | Some s when s.Error = 0L -> abandon g s.Sock
        | _ -> ()
        g.Streams.[i] <- None
    for i = 0 to g.Closing.Count - 1 do abandon g g.Closing.[i]
    // A session that has not opened owes us only its opening message.
    if awaitReady g (start + controlWaitMs) then
        let dialUntil = until - controlWaitMs
        flush g dialUntil |> ignore
        while g.Dialing > 0 && not g.Down && remaining g dialUntil > 0L do
            match g.Link.Receive (remaining g dialUntil) with
            | Some p -> handle g p
            | None -> ()
        if flush g until then
            g.Ready <- false
            if post g (packet kindBarrier 0L 0) until = 1 then awaitReady g until |> ignore
    drain g

/// Idempotent. Authority ends at once; waits at most callWaitMs for netsvc to
/// let go. If it does not answer by then, closing the endpoint still ends the
/// session, and process exit reclaims a reply left in the closed queue.
let revoke (g: Grant) : unit =
    if not g.Revoked then
        g.Revoked <- true
        if not g.Down then quiesce g
        goDown g

let call (g: Grant) (op: int64) (buffer: byte[]) (length: int64) (token: int64) : int64 =
    if op = opConnect then connect g buffer length token
    elif op < opSend || op > opClose then wsaUnsupported
    elif token <= 0L then wsaInvalid
    elif (op = opSend || op = opRecv) &&
         (length < 1L || length > int64 maxTransfer || length > int64 buffer.Length) then wsaInvalid
    elif (op = opPoll || op = opClose) && length <> 0L then wsaInvalid
    else
        let slot = slotOfToken g token
        if slot < 0 then (if op = opPoll then pollInvalid else wsaNotSocket)
        else
            match g.Streams.[slot] with
            | None -> wsaNotSocket
            | Some s ->
                if op = opSend then send g s buffer (int length)
                elif op = opRecv then recv g s buffer (int length)
                elif op = opPoll then poll g s
                else close g slot s

#if RBT && !HOST_TEST

// ---------------------------------------------------------------- NetEndpoint
let private messageOf kind =
    if kind = kindConnect then nmWebConnect
    elif kind = kindSend then nmTcpSend
    elif kind = kindCredit then nmWebRead
    elif kind = kindClose then nmTcpClose
    elif kind = kindBarrier then nmOpen  // an open session just answers again
    else nmTcpAbort

let private kindOf op =
    if op = nmOpen then kindReady        // sent by netsvc on introduction
    elif op = nmWebConnect then kindConnect
    elif op = nmTcpSent then kindSent
    elif op = nmTcpData then kindData
    elif op = nmTcpEof then kindEof
    elif op = nmTcpClosed then kindClosed
    else kindIgnored

let private endpointSend ep (p: Packet) wait =
    let mutable room = netRequestRoom ep
    if room = 0 && wait > 0L then
        syncUntil (netRequestWritable ep) (deadlineInMs (wait * 1L<ms>)) |> ignore
        room <- netRequestRoom ep
    if room < 0 then -1
    elif room = 0 then 0
    else
        let h = netMsgAllocWithReq (messageOf p.Kind) p.Req
        if h <= 0 then 0
        else
            let mutable m = netMsgOf h
            m.sock <- p.Sock
            m.ip <- p.Ip
            m.port <- int64 p.Port
            m.arg <- int64 p.Count
            m.len <- int64 p.Data.Length
            let dst = netData h
            for i = 0 to p.Data.Length - 1 do kWr8 dst (i * 1<bytes>) (int p.Data.[i])
            if netSend ep h = 1 then 1
            else
                bufRelease h
                if netRequestRoom ep < 0 then -1 else 0

let private endpointReceive ep responses wait =
    let h =
        if wait > 0L then syncUntil responses (deadlineInMs (wait * 1L<ms>))
        else trySync responses
    if h = ENDPOINT_CLOSED then Some (packet kindDown 0L 0)
    elif h <= 0 then None
    elif netTake ep h <> 1 then Some (packet kindIgnored 0L 0)
    else
        let m = netMsgOf h
        let kind = kindOf (int m.op)
        let size = if kind = kindData && m.len > 0L && m.len <= int64 netMaxData then int m.len else 0
        let data = Array.zeroCreate<byte> size
        let src = netData h
        for i = 0 to size - 1 do data.[i] <- byte (kRd8 src (i * 1<bytes>))
        let p : Packet =
            { Kind = kind; Sock = m.sock; Req = m.req; Ip = 0L; Port = 0
              Count = int m.arg; Status = int m.status; Data = data }
        bufRelease h
        Some p

let private ofEndpoint (ep: NetEndpoint) : Link =
    let responses = netRecvEvent ep
    { Clock = fun () -> int64 (nowMs ())
      Room = fun () -> netRequestRoom ep
      Send = fun p wait -> endpointSend ep p wait
      Receive = fun wait -> endpointReceive ep responses wait
      Shut = fun () -> netCloseEndpoint ep }

/// ep: this process's own endpoint, fresh from netWebDelegate. The grant owns
/// it from here on. ip is a big-endian word: 127.0.0.1 = 0x7F000001u.
let create (ep: NetEndpoint) (ip: uint32) (port: int) : Grant = createOn (ofEndpoint ep) ip port

#endif
