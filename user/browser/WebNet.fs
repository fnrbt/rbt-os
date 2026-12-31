module WebNet

// One synchronous browser worker per delegated endpoint. While it waits for
// a lookup, connect, credit or read, it must also service its other streams.
// Keep the grants until consumed; partial reads never copy a packet twice.
type private Stream =
    { Sock: int; Inbox: int[]
      mutable Head: int; mutable Count: int; mutable Offset: int
      mutable Outstanding: int; mutable Eof: bool; mutable Error: int
      mutable AwaitingRead: bool }

// Keep the sequence number on the worker heap alongside its endpoint.
// A module-level machine integer would be shared between simultaneous apps.
type private Client =
    { mutable App: NetEndpoint; mutable Streams: Stream option[]; mutable Request: int64
      mutable Wait: Event }

[<PerProc>]
let private client = { App = Unchecked.defaultof<NetEndpoint>; Streams = [||]; Request = 0L; Wait = Never }

let private index sock =
    let mutable i = 0
    let mutable found = -1
    while found < 0 && i < client.Streams.Length do
        match client.Streams.[i] with
        | None when sock = 0 -> found <- i
        | Some s when s.Sock = sock -> found <- i
        | _ -> ()
        i <- i + 1
    found

let private lookup sock =
    let i = index sock
    if i < 0 then None else client.Streams.[i]

let private post h =
    if h <= 0 then false
    else
        if netSendUntil client.App h (deadlineInMs 1000L<ms>) = 1 then true
        else
            bufRelease h
            false

let private control op sock count =
    let h = netMsgAllocWithReq op 0L
    if h > 0 then
        let mutable m = netMsgOf h
        m.sock <- int64 sock
        m.arg <- int64 count
    post h

let private event h =
    let m = netMsgOf h
    let op = int m.op
    let sock = int m.sock
    let mutable held = false
    if op = nmWebConnect && m.status = 0L then
        // This reply missed the deadline of its caller.
        control nmTcpAbort sock 0 |> ignore
    else
        match lookup sock with
        | None -> ()
        | Some s ->
            if op = nmTcpData then
                if s.Count < netWebWindow then
                    s.Inbox.[(s.Head + s.Count) % netWebWindow] <- h
                    s.Count <- s.Count + 1
                    held <- true
                else
                    s.Error <- -2
            elif op = nmTcpSent then s.Outstanding <- s.Outstanding - int m.arg
            elif op = nmTcpEof then s.Eof <- true
            elif op = nmTcpClosed then
                if m.status < 0L then s.Error <- int m.status else s.Eof <- true
    if not held then bufRelease h

let private drain () =
    let mutable budget = 128
    while budget > 0 do
        let h = netTryRecv client.App
        if h <= 0 then budget <- 0
        else
            event h
            budget <- budget - 1

// Outside synchronous calls there is no outstanding control RPC. Keep
// packets on their stream even if the owning tab is in the background.
let completionEvent endpoint =
    Wrap(netRecvEvent endpoint, fun h ->
        if netTake endpoint h = 1 then
            event h
            1
        elif h = ENDPOINT_CLOSED then
            for slot in client.Streams do
                match slot with
                | Some s -> s.Error <- -1
                | None -> ()
            ENDPOINT_CLOSED
        else 0)

// Edge-triggered: an unread packet alone must not spin a document that
// isn't interested in further reads. Re-arm on each nonblocking read.
let takeReadable sock =
    match lookup sock with
    | Some s when s.AwaitingRead && (s.Count > 0 || s.Eof || s.Error <> 0) ->
        s.AwaitingRead <- false
        true
    | _ -> false

// A surface event can stop a blocked DNS, connect, send or receive. Do not
// restart its deadline when ordinary input is queued for the next VM turn.
let private queued = -100
let interruptOn input =
    client.Wait <- Choose(netRecvEvent client.App, Wrap(input, fun stop -> if stop = 0 then queued else 0))

let private waitOne deadline =
    let mutable h = syncUntil client.Wait deadline
    while h = queued && not (deadlinePassed deadline) do h <- syncUntil client.Wait deadline
    if netTake client.App h = 1 then h else 0

let private reply op deadline =
    let mutable result = 0
    let mutable waiting = true
    while waiting && not (deadlinePassed deadline) do
        let h = waitOne deadline
        if h <= 0 then waiting <- false
        elif netMsgOp h = op && (netMsgOf h).req = client.Request then
            result <- h
            waiting <- false
        else event h
    result

let init endpoint =
    if client.Streams.Length <> 0 || not (netEndpointValid endpoint) then false
    else
        client.App <- endpoint
        client.Wait <- netRecvEvent endpoint
        let h = reply nmOpen (deadlineInMs 3000L<ms>)
        let ok = h > 0 && (netMsgOf h).status = 0L
        if h > 0 then bufRelease h
        if ok then client.Streams <- Array.zeroCreate netWebStreams
        else netCloseEndpoint endpoint
        ok

// Dotted decimal literals are already resolved. Reject malformed all-numeric
// input locally instead of giving it to a DNS search path.
let private literal (host: string) =
    let mutable numeric = true
    let mutable valid = true
    let mutable ip = 0
    let mutable octets = 0
    let mutable value = 0
    let mutable digits = 0
    let mutable i = 0
    while numeric && i <= host.Length do
        let ch = if i = host.Length then 46 else int host.[i]
        if ch = 46 then
            if digits = 0 || digits > 3 || value > 255 then valid <- false
            ip <- (ip <<< 8) ||| value
            octets <- octets + 1
            digits <- 0
            value <- 0
        elif ch >= 48 && ch <= 57 then
            if digits < 3 then value <- value * 10 + ch - 48
            digits <- digits + 1
        else numeric <- false
        i <- i + 1
    struct (numeric, if valid && octets = 4 then ip else 0)

// The result is a network-order bit pattern (127.0.0.1 = 0x7F000001).
// Zero means lookup failure. Addresses with the high bit set are valid.
let resolve (host: string) =
    if client.Streams.Length = 0 || host.Length = 0 || host.Length > 254 then 0
    else
        let struct (numeric, ip) = literal host
        if numeric then ip
        elif int (strByteLen host) <> host.Length then 0 // caller supplies IDNA ASCII
        else
            client.Request <- client.Request + 1L
            let h = netMsgAllocWithReq nmDns client.Request
            if h > 0 then
                let mutable m = netMsgOf h
                m.len <- int64 (strCopyBytes host (netData h) (host.Length * 1<bytes>))
            if not (post h) then 0
            else
                let answer = reply nmDns (deadlineInMs 6000L<ms>)
                if answer <= 0 then 0
                else
                    let m = netMsgOf answer
                    let result = if m.status = 0L then int m.ip else 0
                    bufRelease answer
                    result

// Egress policy guard for browser tabs: block loopback, RFC1918 private LANs,
// link-local / cloud metadata (169.254.0.0/16), CGNAT (100.64.0.0/10), unspecified,
// multicast, and broadcast/reserved ranges.
let isBlockedEgressIp (ip: int) =
    let a = (ip >>> 24) &&& 0xFF
    let b = (ip >>> 16) &&& 0xFF
    a = 0 ||                                      // 0.0.0.0/8 unspecified
    a = 10 ||                                     // 10.0.0.0/8 RFC1918 / vmnet guest
    a = 127 ||                                    // 127.0.0.0/8 loopback
    (a = 100 && (b &&& 0xC0) = 64) ||             // 100.64.0.0/10 CGNAT
    (a = 169 && b = 254) ||                       // 169.254.0.0/16 link-local / metadata
    (a = 172 && b >= 16 && b <= 31) ||            // 172.16.0.0/12 RFC1918
    (a = 192 && b = 168) ||                       // 192.168.0.0/16 RFC1918
    a >= 224                                      // 224.0.0.0/4 multicast + 240.0.0.0/4 reserved/broadcast

let private connectRaw (ip: int) (port: int) (enforceEgress: bool) =
    let slot = index 0
    if slot < 0 then -2
    elif ip = 0 || port <= 0 || port > 65535 || (enforceEgress && isBlockedEgressIp ip) then -5
    else
        // netsvc holds the request while DHCP is pending.
        let deadline = deadlineInMs 6000L<ms>
        client.Request <- client.Request + 1L
        let h = netMsgAllocWithReq nmWebConnect client.Request
        if h > 0 then
            let mutable m = netMsgOf h
            m.ip <- int64 ip
            m.port <- int64 port
        let mutable result = -2
        if post h then
            let answer = reply nmWebConnect deadline
            if answer <= 0 then result <- -1
            else
                let m = netMsgOf answer
                result <- if m.status = 0L then int m.sock else int m.status
                bufRelease answer
        if result > 0 then
            client.Streams.[slot] <-
                Some { Sock = result; Inbox = Array.zeroCreate netWebWindow; Head = 0; Count = 0
                       Offset = 0; Outstanding = 0; Eof = false; Error = 0; AwaitingRead = false }
        result

let connect (ip: int) (port: int) = connectRaw ip port true

/// Connect to an explicitly configured origin (e.g., signed OS package updates
/// verified by dual Ed25519 signatures, which may live on a private LAN or VM host).
let connectExplicit (ip: int) (port: int) = connectRaw ip port false

let private valid (buf: byte[]) off len = off >= 0 && len >= 0 && off <= buf.Length - len

// Word-bulk KPtr -> byte[] copy using 64-bit loads (8x fewer loads than scalar kRd8).
let private copyFromK (src: KPtr) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) =
    let mutable i = 0
    let limit8 = len - 7
    while i < limit8 do
        let w = kRd64 src ((srcOff + i) * 1<bytes>)
        let d = dstOff + i
        dst.[d]     <- byte w
        dst.[d + 1] <- byte (w >>> 8)
        dst.[d + 2] <- byte (w >>> 16)
        dst.[d + 3] <- byte (w >>> 24)
        dst.[d + 4] <- byte (w >>> 32)
        dst.[d + 5] <- byte (w >>> 40)
        dst.[d + 6] <- byte (w >>> 48)
        dst.[d + 7] <- byte (w >>> 56)
        i <- i + 8
    while i < len do
        dst.[dstOff + i] <- byte (kRd8 src ((srcOff + i) * 1<bytes>))
        i <- i + 1

// Short writes are permitted. Count grants, not bytes: even tiny writes
// occupy one slot until the remote TCP has acknowledged that whole buffer.
let send sock (buf: byte[]) off len =
    match lookup sock with
    | Some s when valid buf off len ->
        if len = 0 then 0
        else
            drain ()
            if s.Outstanding >= 32 then
                let deadline = deadlineInMs 15000L<ms>
                while s.Error = 0 && s.Outstanding >= 32 && not (deadlinePassed deadline) do
                    let h = waitOne deadline
                    if h > 0 then event h else s.Error <- -1
            if s.Error < 0 then s.Error
            elif s.Outstanding >= 32 then -1
            else
                let n = min len netMaxData
                let h = netMsgAllocWithReq nmTcpSend 0L
                if h > 0 then
                    let mutable m = netMsgOf h
                    m.sock <- int64 sock
                    m.len <- int64 n
                    kCopyArrayBytes (netData h) buf off n
                if not (post h) then -2
                else
                    s.Outstanding <- s.Outstanding + 1
                    n
    | _ -> -5

let private read wait deadline sock (buf: byte[]) off len =
    match lookup sock with
    | Some s when valid buf off len ->
        if len = 0 then 0
        else
            if not wait then drain ()
            elif s.Count = 0 && not s.Eof && s.Error = 0 then
                while s.Count = 0 && not s.Eof && s.Error = 0 && not (deadlinePassed deadline) do
                    let h = waitOne deadline
                    if h > 0 then event h else s.Error <- -1
                drain ()
            let mutable copied = 0
            let mutable consumed = 0
            while copied < len && s.Count > 0 do
                let h = s.Inbox.[s.Head]
                let rawSize = int (netMsgOf h).len
                let size = max 0 (min netMaxData rawSize)
                let n = min (max 0 (size - s.Offset)) (len - copied)
                if n > 0 then copyFromK (netData h) s.Offset buf (off + copied) n
                copied <- copied + n
                s.Offset <- s.Offset + n
                if s.Offset = size then
                    bufRelease h
                    s.Offset <- 0
                    s.Head <- (s.Head + 1) % netWebWindow
                    s.Count <- s.Count - 1
                    consumed <- consumed + 1
            if consumed > 0 && not s.Eof && s.Error = 0 && not (control nmWebRead sock consumed) then s.Error <- -2
            s.AwaitingRead <- not wait && (copied > 0 || (s.Error = 0 && not s.Eof))
            if copied > 0 then copied
            elif s.Error < 0 then s.Error
            elif s.Eof then 0
            elif wait then -1
            else -11
    | _ -> -5

let recvUntil sock buf off len deadline = read true deadline sock buf off len
let recv sock buf off len = recvUntil sock buf off len (deadlineInMs 15000L<ms>)
let tryRecv sock buf off len = read false deadlineNever sock buf off len

let close sock =
    let i = index sock
    if i >= 0 then
        match client.Streams.[i] with
        | None -> ()
        | Some s ->
            client.Streams.[i] <- None
            for j = 0 to s.Count - 1 do bufRelease s.Inbox.[(s.Head + j) % netWebWindow]
            control (if s.Error = 0 then nmTcpClose else nmTcpAbort) sock 0 |> ignore
            drain ()
