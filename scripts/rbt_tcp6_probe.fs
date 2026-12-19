[<AutoOpen>]
module Tcp6Probe

let private streamBytes = 32768

let private fail why =
    putS "[TCP6] FAIL "
    putS why
    nl ()
    kernelPanic why

let private pattern i key = ((i * 31) ^^^ (i >>> 7) ^^^ (i >>> 13) ^^^ key) &&& 255
let private pause ms = syncUntil Never (deadlineInMs ms) |> ignore

type private Flow = {
    Channel: int
    Port: NetEndpoint
    mutable Sock: int64
    mutable Connecting: bool
    mutable Sent: int
    mutable Acked: int
    mutable Received: int
    mutable Eof: bool
    mutable Closing: bool
    mutable Closed: bool
}

let private flow channel port =
    { Channel = channel; Port = port; Sock = -1L; Connecting = false
      Sent = 0; Acked = 0; Received = 0; Eof = false; Closing = false; Closed = false }

let private post port h =
    if h <= 0 then false
    elif netSend port h = 1 then true
    else
        bufRelease h
        false

let private op (f: Flow) kind rid sock =
    let h = netMsgAllocWithReq kind rid
    if h > 0 then
        let mutable m = netMsgOf h
        m.sock <- sock
    post f.Port h

let private dial (f: Flow) =
    let h = netMsgAllocWithReq nmTcpConnect6 (int64 (1 + f.Channel))
    if h > 0 then
        let mutable m = netMsgOf h
        m.ip <- int64 (if f.Channel = 0 then 0xFD51004700010000UL else 0xFD51004700020000UL)
        m.arg <- int64 (1 + f.Channel)
        m.nd <- -1L
        m.port <- 31965L
    if post f.Port h then f.Connecting <- true

let private drain (f: Flow) (foreign: bool[]) =
    let mutable h = netTryRecv f.Port
    while h > 0 do
        let m = netMsgOf h
        let kind = int m.op
        if kind = nmTcpConnect6 then
            if m.req <> int64 (1 + f.Channel) then fail "connect correlation"
            f.Connecting <- false
            if m.status = 0L then f.Sock <- m.sock
            elif m.status <> -3L then
                putS "[TCP6] connect status="
                putd (int m.status)
                nl ()
                fail "connect"
        elif kind = nmTcpClosed && (m.req = 90L || m.req = 91L) then
            if m.status <> -5L then fail "foreign or stale socket accepted"
            foreign.[int m.req - 90] <- true
        else
            if m.sock <> f.Sock then fail "response on foreign connection"
            if kind = nmTcpSent then f.Acked <- f.Acked + int m.len
            elif kind = nmTcpData then
                let data = netData h
                let len = int m.len
                if len <= 0 || f.Received + len > streamBytes then fail "wrong stream length"
                for i = 0 to len - 1 do
                    if kRd8 data (i * 1<bytes>) <> pattern (f.Received + i) (116 + f.Channel * 53) then fail "stream content or order"
                f.Received <- f.Received + len
            elif kind = nmTcpEof then
                if f.Eof || f.Received <> streamBytes then fail "EOF before ordered bytes or duplicate EOF"
                f.Eof <- true
            elif kind = nmTcpClosed then
                if m.req <> int64 (10 + f.Channel) || m.status <> 0L then fail "graceful close"
                putS "[TCP6] channel="; putd f.Channel
                putS " sent="; putd f.Acked; putS " received="; putd f.Received
                putS " retransmitted="; putd (int m.arg); putS " reordered="; putd (int m.arg2); nl ()
                if f.Channel = 1 && (m.arg < 2L || m.arg2 <= 0L) then fail "recovery counters"
                f.Closed <- true
            else fail "unexpected response"
        bufRelease h
        h <- netTryRecv f.Port

let private upload (f: Flow) =
    let mutable go = true
    while go && f.Sent < streamBytes && f.Sent - f.Acked < 16384 do
        let h = netMsgAllocWithReq nmTcpSend 0L
        let len = min 1024 (streamBytes - f.Sent)
        if h > 0 then
            let mutable m = netMsgOf h
            m.sock <- f.Sock
            m.len <- int64 len
            for i = 0 to len - 1 do kWr8 (netData h) (i * 1<bytes>) (pattern (f.Sent + i) (17 + f.Channel * 53))
        if post f.Port h then f.Sent <- f.Sent + len else go <- false
    if f.Acked = streamBytes && f.Eof && not f.Closing then
        if op f nmTcpClose (int64 (10 + f.Channel)) f.Sock then f.Closing <- true

let private openSession port deadline =
    if netOpen port <> 1 then fail "open request"
    let mutable h = netTryRecv port
    while h <= 0 && not (deadlinePassed deadline) do
        pause 5L<ms>
        h <- netTryRecv port
    if h <= 0 then fail "open reply"
    let m = netMsgOf h
    if int m.op <> nmOpen || m.status <> 0L then fail "open status"
    bufRelease h

let private tcp6Probe (probe, witness) =
    bufCapStrict ()
    let a = flow 0 probe
    let b = flow 1 witness
    let denied = Array.zeroCreate 2
    let deadline = deadlineInMs 18000L<ms>
    openSession probe deadline
    openSession witness deadline
    while (a.Sock < 0L || b.Sock < 0L) && not (deadlinePassed deadline) do
        if a.Sock < 0L && not a.Connecting then dial a
        if b.Sock < 0L && not b.Connecting then dial b
        pause 20L<ms>
        drain a denied
        drain b denied
    if a.Sock < 0L || b.Sock < 0L then fail "both IPv6 connections did not open"
    if not (op b nmTcpAbort 90L a.Sock) then fail "foreign abort request"
    while not (a.Closed && b.Closed) && not (deadlinePassed deadline) do
        if not a.Closed then upload a
        if not b.Closed then upload b
        pause 5L<ms>
        drain a denied
        drain b denied
    if not (a.Closed && b.Closed && denied.[0]) then fail "completion or isolation"
    if not (op a nmTcpAbort 91L a.Sock) then fail "stale abort request"
    while not denied.[1] && not (deadlinePassed deadline) do
        pause 5L<ms>
        drain a denied
    if not denied.[1] then fail "stale socket did not return denial"
    putS "[TCP6] PASS two streams and foreign/stale socket denied\n"

let tcp6ProbeBoot probe witness =
    let id = spawnWithEndpointWiring "tcp6-probe" 0 (heapSize 1048576L<bytes>) 0L<bytes> (fun child ->
        let a = netMoveEndpoint probe child false
        let b = netMoveEndpoint witness child false
        if netEndpointValid a && netEndpointValid b then Some (a, b) else None) tcp6Probe
    if int64 id = 0L then fail "spawn probe"
