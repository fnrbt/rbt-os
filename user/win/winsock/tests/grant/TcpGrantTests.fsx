// dotnet fsi --define:HOST_TEST user/win/winsock/tests/grant/TcpGrantTests.fsx
//
// Runs the grant logic of TcpGrant.fs against an in-memory echo peer. The peer
// enforces netsvc's rules: 16 unread packets per stream, 5 connections per
// session, exact credits, and ordered requests. No network is involved.
// The NetEndpoint carrier (ofEndpoint) is native-only and not covered here.
#load "../../TcpGrant.fs"

open System.Collections.Generic
open TcpGrant

let mutable checks = 0
let equal label (actual: 'T) (expected: 'T) =
    checks <- checks + 1
    if actual <> expected then failwithf "%s: got %A, expected %A" label actual expected

type Connection =
    { Id: int64; mutable Slots: int; mutable Unacked: int; mutable Closing: bool; Backlog: Queue<byte[]> }

type EchoPeer(capacity: int) =
    let requests = Queue<Packet>()
    let replies = Queue<Packet>()
    let held = Queue<Packet>()
    let live = Dictionary<int64, Connection>()
    let mutable now = 1000L
    let mutable nextSock = 16L
    let mutable down = false
    let mutable releaseAt = System.Int64.MaxValue
    let reply kind sock req count status data =
        replies.Enqueue { Kind = kind; Sock = sock; Req = req; Ip = 0L; Port = 0
                          Count = count; Status = status; Data = data }
    let deliver (c: Connection) =
        while not c.Closing && c.Slots > 0 && c.Backlog.Count > 0 do
            c.Slots <- c.Slots - 1
            reply kindData c.Id 0L 0 0 (c.Backlog.Dequeue())

    member val Stalled = false with get, set      // the stack does not run
    member val HoldConnects = false with get, set
    member val HoldAcks = false with get, set
    member val HoldCloses = false with get, set   // orderly closes linger
    member val Refuse = 0 with get, set
    member val Sent = 0 with get, set
    member val Shuts = 0 with get, set
    member val Owned = -1 with get, set           // buffers and work left at Shut
    member val Connects = List<struct (int64 * int)>()
    member val Aborted = List<int64>()
    member _.Now = now
    member _.Live = live.Count
    member _.Socks = [ for k in live.Keys -> k ]
    member _.Connection sock = live.[sock]
    member _.Ready() = reply kindReady 0L 0L 0 0 [||]
    member _.Inject kind sock count status data = reply kind sock 0L count status data
    member _.Kill() = down <- true
    member _.ReleaseConnectsAt time = releaseAt <- time

    member private this.Accept(p: Packet) =
        if this.Refuse <> 0 then reply kindConnect -1L p.Req 0 this.Refuse [||]
        elif live.Count >= 5 then reply kindConnect -1L p.Req 0 -2 [||]
        else
            nextSock <- nextSock + 16L
            live.Add(nextSock, { Id = nextSock; Slots = 16; Unacked = 0; Closing = false; Backlog = Queue() })
            reply kindConnect nextSock p.Req 0 0 [||]

    member this.ReleaseConnects() =
        this.HoldConnects <- false
        while held.Count > 0 do this.Accept(held.Dequeue())

    member this.ReleaseAcks() =
        this.HoldAcks <- false
        for c in live.Values do
            if c.Unacked > 0 then
                reply kindSent c.Id 0L c.Unacked 0 [||]
                c.Unacked <- 0

    member private this.Serve(p: Packet) =
        if p.Kind = kindConnect then
            this.Connects.Add(struct (p.Ip, p.Port))
            if this.HoldConnects then held.Enqueue p else this.Accept p
        elif p.Kind = kindBarrier then this.Ready()
        elif not (live.ContainsKey p.Sock) then
            // netsvc answers a stale close or abort; nothing else may be stale.
            if p.Kind = kindAbort || p.Kind = kindClose then reply kindClosed p.Sock 0L 0 -5 [||]
            else failwithf "peer: kind %d on dead socket %d" p.Kind p.Sock
        else
            let c = live.[p.Sock]
            if p.Kind = kindSend then
                if p.Data.Length < 1 || p.Data.Length > 1460 then failwith "peer: send size"
                c.Backlog.Enqueue p.Data
                c.Unacked <- c.Unacked + 1
                if c.Unacked > 64 then failwith "peer: send queue overrun"
                if not this.HoldAcks then
                    reply kindSent c.Id 0L c.Unacked 0 [||]
                    c.Unacked <- 0
                deliver c
            elif p.Kind = kindCredit then
                if p.Count < 1 || p.Count > 16 - c.Slots then failwithf "peer: bad credit %d" p.Count
                c.Slots <- c.Slots + p.Count
                deliver c
            elif p.Kind = kindClose then
                if this.HoldCloses then c.Closing <- true
                else
                    live.Remove p.Sock |> ignore
                    reply kindClosed p.Sock 0L 0 0 [||]
            elif p.Kind = kindAbort then
                this.Aborted.Add p.Sock
                live.Remove p.Sock |> ignore
                reply kindClosed p.Sock 0L 0 -2 [||]
            else failwithf "peer: unexpected kind %d" p.Kind

    member private this.Run() =
        if not this.Stalled then
            if now >= releaseAt then
                releaseAt <- System.Int64.MaxValue
                this.ReleaseConnects()
            while requests.Count > 0 do this.Serve(requests.Dequeue())

    member this.Link : Link =
        { Clock = fun () -> now
          Room = fun () -> if down then -1 else capacity - requests.Count
          Send = fun p wait ->
            if this.Shuts > 0 then failwith "peer: used after shut"
            if down then -1
            else
                this.Run()
                if requests.Count >= capacity then now <- now + wait
                if requests.Count >= capacity then 0
                else
                    requests.Enqueue p
                    this.Sent <- this.Sent + 1
                    1
          Receive = fun wait ->
            if this.Shuts > 0 then failwith "peer: used after shut"
            if not down then this.Run()
            if replies.Count = 0 && not down && wait > 0L then
                now <- if releaseAt > now && releaseAt < now + wait then releaseAt else now + wait
                this.Run()
            if replies.Count > 0 then Some (replies.Dequeue())
            elif down then
                Some { Kind = kindDown; Sock = 0L; Req = 0L; Ip = 0L; Port = 0; Count = 0; Status = 0; Data = [||] }
            else None
          Shut = fun () ->
            this.Shuts <- this.Shuts + 1
            // Anything here could still post, or has posted, an unread buffer.
            this.Owned <- replies.Count + requests.Count + held.Count + live.Count
            requests.Clear()
            live.Clear() }

let ip = 0xC0A80A02u                    // 192.168.10.2: high bit set
let port = 8443
let address = [| 192uy; 168uy; 10uy; 2uy; 0x20uy; 0xFBuy |]
let start capacity =
    let peer = EchoPeer capacity
    peer.Ready()
    peer, createOn peer.Link ip port
let dial g = call g opConnect address 6L 0L
let connected g =
    let token = dial g
    equal "token range" (token > 0L && token <= 0x1FFFFFFFL) true
    token
let sendBytes g token (data: byte[]) = call g opSend data (int64 data.Length) token
let poll g token = call g opPoll [||] 0L token
let close g token = call g opClose [||] 0L token
let recvBytes g token size =
    let b = Array.create 1460 0xEEuy
    let n = call g opRecv b (int64 size) token
    if n > 0L then
        for i in int n .. b.Length - 1 do
            if b.[i] <> 0xEEuy then failwith "recv wrote past its result"
        n, b.[.. int n - 1]
    else n, [||]
let pattern n seed = Array.init n (fun i -> byte (i * 37 + (i >>> 8) + seed))
let bounded label (peer: EchoPeer) limit body =
    let before = peer.Now
    let result = body ()
    if peer.Now - before > limit then failwithf "%s took %d ms" label (peer.Now - before)
    result

let tests = List<string * (unit -> unit)>()
let test name body = tests.Add((name, body))

test "only the delegated address and port" (fun () ->
    let peer, g = start 63
    for i in 0 .. 5 do
        let other = Array.copy address
        other.[i] <- other.[i] ^^^ 1uy
        equal (sprintf "byte %d" i) (call g opConnect other 6L 0L) -10013L
    equal "all zero" (call g opConnect (Array.zeroCreate 6) 6L 0L) -10013L
    equal "nothing reached the stack" peer.Sent 0
    connected g |> ignore
    equal "requested address" (List.ofSeq peer.Connects) [ struct (0xC0A80A02L, 8443) ])

test "argument validation" (fun () ->
    let _, g = start 63
    equal "short address" (call g opConnect address 5L 0L) -10022L
    equal "connect with token" (call g opConnect address 6L 1L) -10022L
    equal "short buffer" (call g opConnect [| 1uy |] 6L 0L) -10022L
    let t = connected g
    let b = Array.zeroCreate<byte> 2000
    for op in [ opSend; opRecv ] do
        for length in [ -1L; 0L; 1461L; 0x100000001L ] do
            equal "transfer length" (call g op b length t) -10022L
        equal "beyond buffer" (call g op [| 0uy |] 2L t) -10022L
        equal "zero token" (call g op b 1L 0L) -10022L
    equal "poll length" (call g opPoll b 1L t) -10022L
    equal "close length" (call g opClose b 1L t) -10022L
    equal "negative token" (call g opClose [||] 0L -1L) -10022L
    equal "unknown token" (call g opRecv b 1L (t + 1L)) -10038L
    equal "unknown poll" (poll g (t + 1L)) 32L
    for op in [ 0L; 6L; -1L; 0x100000001L ] do equal "unknown op" (call g op b 1L t) -10045L)

test "echo with partial reads" (fun () ->
    let _, g = start 63
    let t = connected g
    equal "nothing yet" (fst (recvBytes g t 10)) -10035L
    equal "idle poll" (poll g t) 4L
    let data = pattern 1460 3
    equal "send" (sendBytes g t data) 1460L
    equal "ready poll" (poll g t) 5L
    let n1, a = recvBytes g t 1
    let n2, b = recvBytes g t 700
    let n3, c = recvBytes g t 1460
    equal "sizes" (n1, n2, n3) (1L, 700L, 759L)
    equal "bytes" (Array.concat [ a; b; c ]) data
    equal "drained" (fst (recvBytes g t 1)) -10035L)

test "credit follows consumption" (fun () ->
    let peer, g = start 63
    let t = connected g
    let c = peer.Connection peer.Socks.Head
    let data = pattern 4000 9
    for i in 0 .. 39 do equal "send" (sendBytes g t data.[i * 100 .. i * 100 + 99]) 100L
    poll g t |> ignore
    equal "window closed" (c.Slots, c.Backlog.Count) (0, 24)
    let n, first = recvBytes g t 50
    equal "half a packet" n 50L
    poll g t |> ignore
    equal "no credit for a partial read" c.Backlog.Count 24
    let got = List<byte>(first)
    let mutable go = true
    while go do
        let n, b = recvBytes g t 333
        if n > 0L then got.AddRange b else go <- false
    equal "order" (got.ToArray()) data
    equal "all credit returned" (c.Slots, c.Backlog.Count) (16, 0))

test "send window" (fun () ->
    let peer, g = start 63
    let t = connected g
    peer.HoldAcks <- true
    for _ in 1 .. 32 do equal "send" (sendBytes g t [| 1uy |]) 1L
    equal "window full" (sendBytes g t [| 1uy |]) -10035L
    equal "not writable" (poll g t &&& 4L) 0L
    peer.ReleaseAcks()
    equal "writable" (poll g t &&& 4L) 4L
    equal "resumed" (sendBytes g t [| 1uy |]) 1L)

test "a full queue delays credits and closes but loses neither" (fun () ->
    let peer, g = start 4
    let a = connected g
    let b = connected g
    for _ in 1 .. 3 do equal "send" (sendBytes g a [| 7uy |]) 1L
    poll g a |> ignore
    let sockB = List.max peer.Socks
    let c = peer.Connection (List.min peer.Socks)
    peer.Stalled <- true
    for _ in 1 .. 4 do equal "queue" (sendBytes g b [| 8uy |]) 1L
    equal "queue full" (sendBytes g b [| 8uy |]) -10035L
    equal "poll agrees" (poll g b &&& 4L) 0L
    equal "read" (fst (recvBytes g a 3)) 3L
    equal "credit withheld" c.Slots 13
    equal "close" (bounded "close" peer 1000L (fun () -> close g b)) 0L
    equal "closed to the guest at once" (sendBytes g b [| 8uy |]) -10038L
    equal "stalled connect" (bounded "connect" peer 5000L (fun () -> dial g)) -10055L
    peer.Stalled <- false
    poll g a |> ignore
    poll g a |> ignore
    equal "connection closed" (List.contains sockB peer.Socks) false
    equal "credit returned" c.Slots 16)

test "a late connect reply is aborted, not adopted" (fun () ->
    let peer, g = start 63
    peer.HoldConnects <- true
    equal "timeout" (bounded "connect" peer 5000L (fun () -> dial g)) -10060L
    peer.ReleaseConnects()
    let late = peer.Socks.Head
    let t = connected g
    poll g t |> ignore
    equal "late socket aborted" (List.ofSeq peer.Aborted) [ late ]
    equal "one connection left" peer.Live 1
    equal "send" (sendBytes g t [| 5uy |]) 1L
    equal "own stream" (recvBytes g t 9) (1L, [| 5uy |]))

test "connect failures" (fun () ->
    let peer, g = start 63
    for status, expected in [ -1, -10060L; -2, -10055L; -3, -10051L; -4, -10061L; -7, -10050L ] do
        peer.Refuse <- status
        equal (sprintf "status %d" status) (dial g) expected
    peer.Refuse <- 0
    connected g |> ignore)

test "the session opens lazily within the call deadline" (fun () ->
    let peer = EchoPeer 63
    let g = createOn peer.Link ip port
    equal "create does nothing" (peer.Now, peer.Sent) (1000L, 0)
    equal "timeout" (bounded "connect" peer 5000L (fun () -> dial g)) -10060L
    equal "nothing sent before the session opened" peer.Sent 0
    peer.Ready()
    peer.HoldConnects <- true
    equal "one deadline for all stages" (bounded "connect" peer 5000L (fun () -> dial g)) -10060L
    peer.ReleaseConnects()
    connected g |> ignore)

test "reset after data" (fun () ->
    let peer, g = start 63
    let t = connected g
    let sock = peer.Socks.Head
    peer.Inject kindData sock 0 0 [| 1uy; 2uy |]
    peer.Inject kindClosed sock 0 -1 [||]
    equal "poll" (poll g t) 17L
    equal "data first" (recvBytes g t 9) (2L, [| 1uy; 2uy |])
    equal "then the reset" (fst (recvBytes g t 9)) -10054L
    equal "send" (sendBytes g t [| 1uy |]) -10054L
    let sent = peer.Sent
    equal "close" (close g t) 0L
    equal "socket already released" peer.Sent sent)

test "end of stream" (fun () ->
    let peer, g = start 63
    let t = connected g
    let sock = peer.Socks.Head
    peer.Inject kindData sock 0 0 [| 9uy |]
    peer.Inject kindEof sock 0 0 [||]
    equal "poll" (poll g t) 5L
    equal "data" (recvBytes g t 9) (1L, [| 9uy |])
    equal "eof" (fst (recvBytes g t 9)) 0L
    equal "eof repeats" (fst (recvBytes g t 9)) 0L
    equal "half-closed send" (sendBytes g t [| 1uy |]) 1L)

test "a peer beyond the window ends the stream" (fun () ->
    let peer, g = start 63
    let t = connected g
    let sock = peer.Socks.Head
    for i in 1 .. 17 do peer.Inject kindData sock 0 0 [| byte i |]
    equal "accepted part" (recvBytes g t 100) (16L, Array.init 16 (fun i -> byte (i + 1)))
    equal "no gap" (fst (recvBytes g t 9)) -10053L
    poll g t |> ignore
    equal "aborted" peer.Live 0)

test "stream limit and token reuse" (fun () ->
    let peer, g = start 63
    let first = [ for _ in 1 .. 5 -> connected g ]
    equal "sixth" (dial g) -10024L
    let mutable seen = Set.ofList first
    equal "distinct" seen.Count 5
    let mutable last = first.Head
    for _ in 1 .. 50 do
        equal "close" (close g last) 0L
        equal "stale send" (sendBytes g last [| 1uy |]) -10038L
        equal "stale close" (close g last) -10038L
        equal "stale poll" (poll g last) 32L
        let t = connected g
        equal "never reused" (seen.Contains t) false
        seen <- seen.Add t
        last <- t
    equal "no leaked connection" peer.Live 5)

test "closing with unread and late data" (fun () ->
    let peer, g = start 63
    let a = connected g
    let sock = peer.Socks.Head
    sendBytes g a [| 1uy; 2uy |] |> ignore
    equal "close" (close g a) 0L
    peer.Inject kindData sock 0 0 [| 3uy |]
    let b = connected g
    equal "nothing crosses streams" (fst (recvBytes g b 9)) -10035L)

test "instances and revocation" (fun () ->
    let peerA, a = start 63
    let peerB, b = start 63
    let ta = connected a
    let tb = connected b
    sendBytes a ta [| 1uy |] |> ignore
    sendBytes b tb [| 2uy |] |> ignore
    equal "A" (recvBytes a ta 9) (1L, [| 1uy |])
    sendBytes a ta [| 1uy |] |> ignore
    revoke a
    revoke a
    equal "shut once, nothing outstanding" (peerA.Shuts, peerA.Owned) (1, 0)
    equal "connect" (dial a) -10013L
    equal "send" (sendBytes a ta [| 1uy |]) -10038L
    equal "recv" (fst (recvBytes a ta 9)) -10038L
    equal "poll" (poll a ta) 32L
    equal "close" (close a ta) -10038L
    equal "B unaffected" (recvBytes b tb 9) (1L, [| 2uy |])
    equal "B open" (peerB.Shuts, peerB.Live) (0, 1))

test "revoke collects every reply before teardown" (fun () ->
    // Streams with unread data, a lingering close and an abandoned connect
    // whose success arrives while revoke is waiting.
    let peer, g = start 63
    let a = connected g
    let b = connected g
    for _ in 1 .. 30 do sendBytes g a [| 1uy |] |> ignore
    peer.HoldCloses <- true
    equal "close" (close g b) 0L
    peer.HoldConnects <- true
    equal "abandoned connect" (dial g) -10060L
    peer.ReleaseConnectsAt (peer.Now + 2000L)
    bounded "revoke" peer 5000L (fun () -> revoke g)
    equal "nothing outstanding" (peer.Shuts, peer.Owned) (1, 0)
    equal "all three reset" peer.Aborted.Count 3)

test "revoke before the session is used" (fun () ->
    let peer, g = start 63
    revoke g
    equal "opening message collected" (peer.Shuts, peer.Owned) (1, 0)
    let silent = EchoPeer 63
    let g = createOn silent.Link ip port
    bounded "revoke" silent 5000L (fun () -> revoke g)
    equal "unopened session" (silent.Shuts, silent.Owned) (1, 0))

test "revoke is bounded when the stack is stuck" (fun () ->
    let peer, g = start 4
    let t = connected g
    peer.Stalled <- true
    for _ in 1 .. 4 do sendBytes g t [| 1uy |] |> ignore
    bounded "revoke" peer 5000L (fun () -> revoke g)
    equal "shut" peer.Shuts 1
    equal "connect" (dial g) -10013L)

test "transport loss" (fun () ->
    let peer, g = start 63
    let t = connected g
    sendBytes g t [| 4uy |] |> ignore
    poll g t |> ignore
    peer.Kill()
    equal "poll" (poll g t) 17L
    equal "replies collected" peer.Owned 1       // only the dead peer's connection
    equal "received data" (recvBytes g t 9) (1L, [| 4uy |])
    equal "recv" (fst (recvBytes g t 9)) -10050L
    equal "connect" (dial g) -10050L
    equal "close" (close g t) 0L
    revoke g
    equal "shut once" peer.Shuts 1)

test "zero-copy SPSC rbt_ring with ndHeadroom=128 and doorbell-only wakeup" (fun () ->
    let _, g = start 63
    let mutable bells = 0
    let ring = createTcpRing (fun () -> bells <- bells + 1)
    // Connect over SPSC ring without ringing doorbell while consumer is awake (SqWaiting = 0)
    equal "ndHeadroom alignment" (ringSlotDataOffset 0) ndHeadroom
    equal "ndHeadroom slot 1" (ringSlotDataOffset 1) (ringSlotBytes + ndHeadroom)
    let cslot = ringEnqueue ring (int opConnect) 0L address 0 6
    equal "connect enqueued" (cslot >= 0) true
    equal "0 doorbells when consumer awake" bells 0
    equal "served connect" (serveRing ring g) 1
    let token =
        match ringDequeue ring with
        | Some cqe when cqe.Result > 0L -> cqe.Result
        | other -> failwithf "expected token CQE, got %A" other
    // Batch multiple zero-copy TX + RX ops over SPSC ring with doorbell only when parked
    let payload = pattern 1024 19
    ring.SqWaiting <- 1
    let sslot = ringEnqueue ring (int opSend) token payload 0 payload.Length
    equal "send enqueued" (sslot >= 0) true
    equal "doorbell rung once when consumer parked" bells 1
    ring.SqWaiting <- 0
    let rslot = ringEnqueue ring (int opRecv) token [||] 0 payload.Length
    equal "recv enqueued" (rslot >= 0) true
    equal "no extra doorbell when consumer awake" bells 1
    equal "served batch" (serveRing ring g) 2
    match ringDequeue ring with
    | Some cqe -> equal "send CQE bytes" cqe.Result (int64 payload.Length)
    | None -> failwith "missing send CQE"
    match ringDequeue ring with
    | Some cqe ->
        equal "recv CQE bytes" cqe.Result (int64 payload.Length)
        equal "recv payload matches" (Array.sub ring.Payload cqe.SlotOff payload.Length) payload
    | None -> failwith "missing recv CQE"
    let zcTx, zcRx, staging = zeroCopyStats g
    equal "zero-copy TX count" (zcTx > 0L) true
    equal "zero-copy RX count" (zcRx > 0L) true
    equal "zero staging copies on ring path" staging 0L
    equal "ring ops tracked" ring.RingOps 3L
    equal "close" (close g token) 0L
    revoke g)

let mutable failed = 0
for name, body in tests do
    try
        body ()
        printfn "ok    %s" name
    with e ->
        failed <- failed + 1
        printfn "FAIL  %s: %s" name e.Message
printfn "tcp grant: %d tests, %d checks, %d failed" tests.Count checks failed
exit (if failed = 0 then 0 else 1)
