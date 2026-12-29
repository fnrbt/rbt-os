/// WebGrant and rbt-http as rbtc compiles them for the OS (their RBT branches), over a scripted peer.
/// Run returns 0, or the number of the check that failed. No TLS: its primitives need the OS.
module NativeHttp

open System.Runtime.InteropServices
open WebGrant

let private bytesOf (text: string) =
    let bytes = Array.zeroCreate<byte> text.Length
    for i = 0 to bytes.Length - 1 do bytes.[i] <- byte (int text.[i])
    bytes

let private has (data: ResizeArray<byte>) (text: string) =
    let mutable found = false
    for start = 0 to data.Count - text.Length do
        let mutable same = true
        for i = 0 to text.Length - 1 do
            if int data.[start + i] <> int text.[i] then same <- false
        if same then found <- true
    found

/// Answers connection n with the nth response, in pieces, once the request has ended.
type private Peer(responses: string[], ending: string) =
    let replies = ResizeArray<TcpGrant.Packet>()
    let received = ResizeArray<byte>()
    let mutable now = 0L
    let mutable sock = 0L
    let mutable answered = 0L
    let reply kind req count status (data: byte[]) =
        let p : TcpGrant.Packet =
            { Kind = kind; Sock = sock; Req = req; Ip = 0L; Port = 0; Count = count; Status = status; Data = data }
        replies.Add p
    member _.Received = received
    member _.Connects = sock
    member _.Link : TcpGrant.Link =
        reply TcpGrant.kindReady 0L 0 0 (Array.zeroCreate<byte> 0)
        { Clock = fun () ->
            now <- now + 1L
            now
          Room = fun () -> 16
          Send = fun p _ ->
            if p.Kind = TcpGrant.kindConnect then
                sock <- sock + 1L
                received.Clear()
                reply TcpGrant.kindConnect p.Req 0 0 (Array.zeroCreate<byte> 0)
            elif p.Kind = TcpGrant.kindSend then
                for b in p.Data do received.Add b
                reply TcpGrant.kindSent 0L 1 0 (Array.zeroCreate<byte> 0)
                if answered < sock && has received ending then
                    answered <- sock
                    let text = bytesOf responses.[int sock - 1]
                    let mutable at = 0
                    while at < text.Length do
                        let size = if text.Length - at < 700 then text.Length - at else 700
                        reply TcpGrant.kindData 0L 0 0 (Array.sub text at size)
                        at <- at + size
                    reply TcpGrant.kindEof 0L 0 0 (Array.zeroCreate<byte> 0)
            elif p.Kind = TcpGrant.kindBarrier then reply TcpGrant.kindReady 0L 0 0 (Array.zeroCreate<byte> 0)
            1
          Receive = fun _ ->
            if replies.Count = 0 then None
            else
                let p = replies.[0]
                replies.RemoveAt 0
                Some p
          Shut = fun () -> () }

let private noCrypto : Fsssl.Crypto.CryptoProvider =
    { Random = fun _ -> failwith "crypto"
      Hash = fun _ -> failwith "crypto"
      Aead = fun _ -> failwith "crypto"
      Kex = fun _ -> failwith "crypto"
      VerifySignature = fun _ _ _ _ -> false }

let private page = Array.zeroCreate<byte> pageSize
let private message (numbers: int64[]) (text: string) =
    for i = 0 to numbers.Length - 1 do
        for j = 0 to 3 do page.[4 * i + j] <- byte ((numbers.[i] >>> (8 * j)) &&& 255L)
    for i = 0 to text.Length - 1 do page.[4 * numbers.Length + i] <- byte (int text.[i])
    int64 (4 * numbers.Length + text.Length)

let private await g op numbers text =
    let mutable tries = 0
    let mutable result = call g op page (message numbers text)
    while result = webPending && tries < 1000 do
        tries <- tries + 1
        result <- call g op page (message numbers text)
    result

let private pageHas count (text: string) =
    let mutable same = count = int64 text.Length
    for i = 0 to text.Length - 1 do
        if same && int page.[i] <> int text.[i] then same <- false
    same

let private grantFor (peer: Peer) =
    let origin : Origin = { Secure = false; Host = "a.test"; Ip = 0x7F000001u; Port = 80 }
    WebGrant.createOn noCrypto (TcpGrant.createOn peer.Link origin.Ip origin.Port) origin None

[<UnmanagedCallersOnly(EntryPoint = "NativeHttpRun")>]
let run (_: int64) : int64 =
    let mutable failed = 0L
    let mutable count = 0L
    let check ok =
        count <- count + 1L
        if not ok && failed = 0L then failed <- count
    let responses =
        [| "HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 307 Moved\r\nLocation: http://A.test/x/../to?q\r\nContent-Length: 0\r\n\r\n"
           "HTTP/1.1 200 Fine\r\nTransfer-Encoding: chunked\r\nX-One: a\r\nx-one: b\r\n\r\n5;e\r\nhello\r\n6\r\n world\r\n0\r\nT: 1\r\n\r\n" |]
    let peer = Peer(responses, "\r\n\r\nbody")
    match grantFor peer with
    | None -> check false
    | Some g ->
        check (call g opOpen page (message [| 0L; 80L; 6L; 3L; 1L |] "b.testGET/") = webDenied)
        check (call g opOpen page (message [| 1L; 80L; 6L; 3L; 1L |] "a.testGET/") = webDenied)
        check (call g opOpen page (message [| 0L; 80L; 6L; 4L; 5L |] "a.testPOST/from") = 4L)
        let id = int64 page.[0]
        check (call g opHeader page (message [| id; 1L; 4L; 1L |] "Hosta") = webDenied)
        check (call g opHeader page (message [| id; 1L; 1L; 3L |] "Ab\r\n") = webInvalid)
        check (call g opHeader page (message [| id; 1L; 5L; 2L |] "X-ReqOK") = 0L)
        check (call g opSend page (message [| id; 7L; 4L |] "") = webPending)
        check (await g opStep [| id |] "" = 0L)
        check (await g opWrite [| id; 4L |] "body" = 0L)
        check (await g opReceive [| id |] "" = 0L)
        check (peer.Connects = 2L)
        check (has peer.Received "POST /to?q HTTP/1.1\r\n")
        check (has peer.Received "X-Req: OK\r\n" && has peer.Received "Content-Length: 4\r\n")
        check (has peer.Received "ost: a.test\r\n")
        check (call g opQuery page (message [| id; 19L; 0L; 0L; 0L |] "") = 7L && page.[4] = 50uy)
        check (call g opQuery page (message [| id; 65535L; 1L; 0L; 5L |] "X-ONE") = 5L && page.[4] = 98uy)
        check (pageHas (await g opRead [| id; 4096L |] (System.String(Array.create 4088 '.'))) "hello world")
        check (await g opRead [| id; 8L |] "" = 0L)
        check (call g opClose page (message [| id |] "") = 0L)
        revoke g
        check (call g opOpen page (message [| 0L; 80L; 6L; 3L; 1L |] "a.testGET/") = webDenied)
    // Cut short, and a redirect out of the origin.
    let peer =
        Peer([| "HTTP/1.1 200 OK\r\nContent-Length: 9\r\n\r\nshort"; "HTTP/1.1 302 X\r\nLocation: http://b.test/\r\n\r\n" |], "\r\n\r\n")
    match grantFor peer with
    | None -> check false
    | Some g ->
        for round = 1 to 2 do
            check (call g opOpen page (message [| 0L; 80L; 6L; 3L; 1L |] "a.testGET/") = 4L)
            let id = int64 page.[0]
            check (call g opSend page (message [| id; 7L; 0L |] "") = webPending)
            let result = await g opReceive [| id |] ""
            if round = 2 then check (result = webRedirect)
            else
                check (result = 0L)
                check (pageHas (await g opRead [| id; 16L |] "................") "short")
                check (await g opRead [| id; 8L |] "" = webBroken)
        check (peer.Connects = 2L)
        revoke g
    failed
