/// Loopback servers, certificates, and a TcpGrant link over real sockets. The servers use
/// .NET's own TLS (OpenSSL), so the TLS client under test meets an independent peer.
module Fixtures

open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Security
open System.Net.Sockets
open System.Security.Authentication
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates
open System.Text
open System.Threading
open Fsssl

// ---------------------------------------------------------------- certificates
let private now = DateTimeOffset.UtcNow
let clock () = DateTimeOffset.UtcNow.ToUnixTimeSeconds()

let private newRequest (name: string) (key: ECDsa) ca =
    let request = CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256)
    request.CertificateExtensions.Add(X509BasicConstraintsExtension(ca, false, 0, true))
    let usage = if ca then X509KeyUsageFlags.KeyCertSign else X509KeyUsageFlags.DigitalSignature
    request.CertificateExtensions.Add(X509KeyUsageExtension(usage, true))
    request

let newRoot name =
    let key = ECDsa.Create ECCurve.NamedCurves.nistP256
    (newRequest name key true).CreateSelfSigned(now.AddDays -2.0, now.AddDays 2.0)

let newLeaf (root: X509Certificate2) (dns: string) (first: float) (last: float) =
    let key = ECDsa.Create ECCurve.NamedCurves.nistP256
    let request = newRequest "leaf" key false
    let names = SubjectAlternativeNameBuilder()
    names.AddDnsName dns
    request.CertificateExtensions.Add(names.Build())
    let usages = OidCollection()
    usages.Add(Oid "1.3.6.1.5.5.7.3.1") |> ignore
    request.CertificateExtensions.Add(X509EnhancedKeyUsageExtension(usages, false))
    use cert = request.Create(root, now.AddDays first, now.AddDays last, RandomNumberGenerator.GetBytes 8)
    use withKey = cert.CopyWithPrivateKey key
    X509CertificateLoader.LoadPkcs12(withKey.Export X509ContentType.Pkcs12, null)

let verifier : X509.PrimitiveVerifier =
    let verifyEc curve size (point: byte[]) (digest: byte[]) (raw: byte[]) =
        let q = ECPoint(X = Array.sub point 1 size, Y = Array.sub point (1 + size) size)
        use key = ECDsa.Create(ECParameters(Curve = curve, Q = q))
        key.VerifyHash(digest, raw, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
    { Hash = fun alg data ->
        match alg with
        | 3 -> SHA256.HashData data
        | 4 -> SHA384.HashData data
        | _ -> SHA512.HashData data
      VerifyP256 = verifyEc ECCurve.NamedCurves.nistP256 32
      VerifyP384 = verifyEc ECCurve.NamedCurves.nistP384 48
      VerifyP521 = verifyEc ECCurve.NamedCurves.nistP521 66
      VerifyRsa = fun _ _ _ _ _ _ -> false }

// ---------------------------------------------------------------- server
type Tls = { Certificate: X509Certificate2; Protocols: SslProtocols }

type Received = { Head: string; Body: byte[] }

let pattern size = Array.init size (fun i -> byte (i * 31 + (i >>> 8) * 7))

/// Serves one request per connection. Every request is recorded.
type Server(tls: Tls option) =
    let listener = new TcpListener(IPAddress.Loopback, 0)
    let requests = List<Received>()
    let mutable connections = 0
    let ascii (text: string) = Encoding.Latin1.GetBytes text
    do listener.Start()

    let readRequest (stream: Stream) =
        let bytes = List<byte>()
        let one = Array.zeroCreate<byte> 1
        let text () = Encoding.Latin1.GetString(bytes.ToArray())
        let mutable open_ = true
        while open_ && not (bytes.Count >= 4 && text().EndsWith "\r\n\r\n") do
            if stream.Read(one, 0, 1) = 0 then open_ <- false else bytes.Add one.[0]
            if bytes.Count = 1 && one.[0] = 22uy then open_ <- false // A ClientHello where none belongs.
        let head = text ()
        let size =
            head.Split "\r\n"
            |> Array.tryPick (fun line ->
                if line.StartsWith("Content-Length: ", StringComparison.OrdinalIgnoreCase) then Some(int (line.Substring 16)) else None)
            |> Option.defaultValue 0
        let body = Array.zeroCreate<byte> size
        if open_ then stream.ReadExactly(body, 0, size)
        if open_ then Some { Head = head; Body = body } else None

    member _.Port = (listener.LocalEndpoint :?> IPEndPoint).Port
    member _.Connections = Volatile.Read &connections
    member _.Requests = lock requests (fun () -> List.ofSeq requests)
    member _.Clear() = lock requests requests.Clear

    /// The response for a target; the stream allows pauses. The caller closes the connection.
    member private this.Answer(stream: Stream, request: Received) =
        let put (text: string) = stream.Write(ascii text, 0, text.Length); stream.Flush()
        let ok (body: byte[]) =
            put (sprintf "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: %d\r\n\r\n" body.Length)
            stream.Write(body, 0, body.Length)
        let moved (status: int) (location: string) =
            put (sprintf "HTTP/1.1 %d Moved\r\nLocation: %s\r\nContent-Length: 5\r\n\r\nmoved" status location)
        let line = request.Head.Split("\r\n").[0].Split ' '
        let scheme = if Option.isSome tls then "https" else "http"
        match line.[1] with
        | "/hello" -> ok (ascii "hello")
        | "/echo" -> ok request.Body
        | "/head" -> ok (ascii request.Head)
        | "/big" -> ok (pattern 300000)
        | "/empty" -> put "HTTP/1.1 204 No Content\r\n\r\n"
        | "/missing" -> put "HTTP/1.1 404 Not Here\r\nContent-Length: 4\r\nX-Twice: one\r\nx-twice: two\r\n\r\ngone"
        | "/chunked" ->
            put "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n"
            for part in [ "5;x=y\r\nfirst\r\n"; "B\r\n and"; " second\r"; "\n0\r\nTrailer: x\r\n\r\n" ] do
                put part
                Thread.Sleep 20
        | "/close" | "/cut" -> put "HTTP/1.0 200 OK\r\n\r\nuntil close"
        | "/interim" ->
            put "HTTP/1.1 103 Early Hints\r\nLink: x\r\n\r\n"
            ok (ascii "final")
        | "/slow" ->
            Thread.Sleep 1500
            ok (ascii "slow")
        | "/stall" ->
            put "HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\nstall"
            Thread.Sleep 1500
        | "/short" -> put "HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\nshort"
        | "/both" -> put "HTTP/1.1 200 OK\r\nContent-Length: 5\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n"
        | "/garbage" -> put "SSH-2.0-nothing\r\n\r\n"
        | "/badchunk" -> put "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\nzz\r\n"
        | "/upgrade" -> put "HTTP/1.1 101 Switching Protocols\r\nUpgrade: x\r\n\r\n"
        | "/nothing" -> ()
        | "/a/relative" -> moved 302 "../hello?x"
        | "/hello?x" -> ok (ascii "query")
        | "/absolute" -> moved 301 (sprintf "%s://localhost:%d/hello" scheme this.Port)
        | "/see" -> moved 303 "/echo"
        | "/again" -> moved 307 "/echo"
        | "/loop" -> moved 302 "/loop"
        | "/otherhost" -> moved 302 (sprintf "%s://127.0.0.1:%d/hello" scheme this.Port)
        | "/otherport" -> moved 302 (sprintf "%s://localhost:%d/hello" scheme (this.Port ^^^ 1))
        | "/otherscheme" -> moved 302 (sprintf "%s://localhost:%d/hello" (if scheme = "https" then "http" else "https") this.Port)
        | _ -> put "HTTP/1.1 400 Bad\r\nContent-Length: 0\r\n\r\n"

    member private this.Serve(client: TcpClient) =
        try
            use client = client
            client.ReceiveTimeout <- 20000
            client.SendTimeout <- 20000
            use stream =
                match tls with
                | None -> client.GetStream() :> Stream
                | Some tls ->
                    let ssl = new SslStream(client.GetStream(), false)
                    ssl.AuthenticateAsServer(tls.Certificate, false, tls.Protocols, false)
                    ssl
            match readRequest stream with
            | None ->
                let text = ascii "HTTP/1.1 400 Bad\r\nContent-Length: 0\r\n\r\n"
                stream.Write(text, 0, text.Length)
                client.Client.Shutdown SocketShutdown.Send
            | Some request ->
                lock requests (fun () -> requests.Add request)
                this.Answer(stream, request)
                // Over TLS these end without close_notify.
                let cut = request.Head.StartsWith "GET /short " || request.Head.StartsWith "GET /cut "
                match stream with
                | :? SslStream as ssl when not cut -> ssl.ShutdownAsync().Wait()
                | _ -> ()
                client.Client.Shutdown SocketShutdown.Send
        with _ -> () // The client may leave at any point; the test checks its own side.

    member this.Start() =
        let run () =
            try
                while true do
                    let client = listener.AcceptTcpClient()
                    Interlocked.Increment &connections |> ignore
                    Thread((fun () -> this.Serve client), IsBackground = true).Start()
            with _ -> ()
        Thread(run, IsBackground = true).Start()
        this
    member _.Stop() = listener.Stop()

// ---------------------------------------------------------------- netsvc
/// What netsvc does for TcpGrant: a bounded packet link, here over sockets.
type SocketLink() =
    let sockets = Dictionary<int64, Socket>()
    let credits = Dictionary<int64, int>()
    let replies = Queue<TcpGrant.Packet>()
    let watch = Diagnostics.Stopwatch.StartNew()
    let mutable next = 1L
    let reply kind sock req count status (data: byte[]) =
        replies.Enqueue { Kind = kind; Sock = sock; Req = req; Ip = 0L; Port = 0; Count = count; Status = status; Data = data }
    let drop sock status =
        match sockets.TryGetValue sock with
        | true, s ->
            s.Dispose()
            sockets.Remove sock |> ignore
            reply TcpGrant.kindClosed sock 0L 0 status [||]
        | _ -> ()
    let pump () =
        for sock in List.ofSeq sockets.Keys do
            let mutable go = credits.[sock] > 0
            while go do
                let buffer = Array.zeroCreate<byte> TcpGrant.maxTransfer
                let mutable error = SocketError.Success
                let count = sockets.[sock].Receive(buffer, 0, buffer.Length, SocketFlags.None, &error)
                if error = SocketError.WouldBlock then go <- false
                elif error <> SocketError.Success then
                    drop sock -1
                    go <- false
                elif count = 0 then
                    reply TcpGrant.kindEof sock 0L 0 0 [||]
                    credits.[sock] <- 0
                    go <- false
                else
                    credits.[sock] <- credits.[sock] - 1
                    reply TcpGrant.kindData sock 0L 0 0 (Array.sub buffer 0 count)
                    go <- credits.[sock] > 0
    do reply TcpGrant.kindReady 0L 0L 0 0 [||]

    member val Connects = List<struct (int64 * int)>()
    member _.Open = sockets.Count
    member private this.Handle(p: TcpGrant.Packet) =
        if p.Kind = TcpGrant.kindConnect then
            this.Connects.Add(struct (p.Ip, p.Port))
            let socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            try
                socket.NoDelay <- true
                socket.Connect(IPAddress [| byte (p.Ip >>> 24); byte (p.Ip >>> 16); byte (p.Ip >>> 8); byte p.Ip |], p.Port)
                socket.Blocking <- false
                sockets.[next] <- socket
                credits.[next] <- TcpGrant.receiveWindow
                reply TcpGrant.kindConnect next p.Req 0 0 [||]
                next <- next + 1L
            with :? SocketException -> socket.Dispose(); reply TcpGrant.kindConnect -1L p.Req 0 -4 [||]
        elif p.Kind = TcpGrant.kindSend then
            match sockets.TryGetValue p.Sock with
            | true, socket ->
                // netsvc queues; blocking a moment for the loopback peer is the same.
                try
                    let mutable at = 0
                    while at < p.Data.Length do
                        let mutable error = SocketError.Success
                        let sent = socket.Send(p.Data, at, p.Data.Length - at, SocketFlags.None, &error)
                        if error = SocketError.WouldBlock then Thread.Sleep 1
                        elif error <> SocketError.Success then raise (SocketException(int error))
                        else at <- at + sent
                    reply TcpGrant.kindSent p.Sock 0L 1 0 [||]
                with :? SocketException -> drop p.Sock -1
            | _ -> ()
        elif p.Kind = TcpGrant.kindCredit then
            if credits.ContainsKey p.Sock then credits.[p.Sock] <- credits.[p.Sock] + p.Count
        elif p.Kind = TcpGrant.kindClose || p.Kind = TcpGrant.kindAbort then drop p.Sock 0
        elif p.Kind = TcpGrant.kindBarrier then reply TcpGrant.kindReady 0L 0L 0 0 [||]

    member this.Link : TcpGrant.Link =
        { Clock = fun () -> watch.ElapsedMilliseconds
          Room = fun () -> 16
          Send = fun p _ -> this.Handle p; 1
          Receive = fun wait ->
            pump ()
            if replies.Count = 0 && wait > 0L then
                Thread.Sleep 1
                pump ()
            if replies.Count > 0 then Some(replies.Dequeue()) else None
          Shut = fun () -> for s in List.ofSeq sockets.Keys do drop s 0 }

// ---------------------------------------------------------------- grants
let loopback = 0x7F000001u

let trustIn (roots: X509Certificate2 list) =
    (NtTrust.create verifier clock (roots |> List.map (fun r -> r.RawData) |> Array.ofList)).Value

type Launch = { Link: SocketLink; Web: WebGrant.Grant }

let launch secure host port trust =
    let link = SocketLink()
    let origin : WebGrant.Origin = { Secure = secure; Host = host; Ip = loopback; Port = port }
    let tcp = TcpGrant.createOn link.Link loopback port
    { Link = link; Web = (WebGrant.createOn BclCrypto.provider tcp origin trust).Value }
