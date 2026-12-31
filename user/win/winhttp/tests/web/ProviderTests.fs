/// WebGrant itself, called as a hostile or careless client DLL might call it.
module ProviderTests

open System
open System.Security.Authentication
open System.Text
open System.Threading
open Fixtures
open WebGrant

let mutable checks = 0
let equal label (actual: 'T) (expected: 'T) =
    checks <- checks + 1
    if actual <> expected then failwithf "%s: got %A, expected %A" label actual expected
let check label ok = equal label ok true

let ascii (text: string) = Encoding.Latin1.GetBytes text
let page = Array.zeroCreate<byte> pageSize

/// Numbers, then bytes, in the shared page.
let message (numbers: int64 list) (data: byte[]) =
    Array.Clear page
    numbers |> List.iteri (fun i n -> BitConverter.TryWriteBytes(Span<byte>(page, 4 * i, 4), uint32 n) |> ignore)
    data.CopyTo(page, 4 * numbers.Length)
    int64 (4 * numbers.Length + data.Length)

let reply at = int64 (BitConverter.ToUInt32(page, at))
let request (g: Grant) op numbers data = call g op page (message numbers data)

/// As the DLL waits.
let await (g: Grant) op numbers data =
    let until = Environment.TickCount64 + 15000L
    let mutable result = request g op numbers data
    while result = webPending && Environment.TickCount64 < until do
        Thread.Sleep 1
        result <- request g op numbers data
    result

let openWith g secure (port: int) host verb target =
    let text = ascii (host + verb + target)
    let result = request g opOpen [ secure; int64 port; int64 (String.length host); int64 (String.length verb); int64 (String.length target) ] text
    if result = 4L then reply 0 else result

let openAt (g: Grant) (server: Server) secure verb target = openWith g (if secure then 1L else 0L) server.Port "localhost" verb target
let header g id mode name value =
    request g opHeader [ id; int64 mode; int64 (String.length name); int64 (String.length value) ] (ascii (name + value))
let versions = sendTls12 ||| sendTls13

/// Send with this body, up to the response head.
let exchangeWith g id options (body: byte[]) =
    let started = request g opSend [ id; int64 options; int64 body.Length ] [||]
    if started <> webPending then started
    else
        let stepped = await g opStep [ id ] [||]
        if stepped <> 0L then stepped
        else
            let mutable result = 0L
            for part in Array.chunkBySize 4000 body do
                if result = 0L then result <- await g opWrite [ id; int64 part.Length ] part
            if result = 0L then await g opReceive [ id ] [||] else result
let exchange g id = exchangeWith g id (sendFollow ||| versions) [||]

/// The body as text, or the error that ended it.
let bodyBytes g id =
    let bytes = ResizeArray<byte>()
    let mutable result = 1L
    while result > 0L do
        result <- await g opRead [ id; 4096L ] (Array.zeroCreate 4088)
        if result > 0L then bytes.AddRange(Array.sub page 0 (int result))
    result, bytes.ToArray()
let body g id =
    let result, bytes = bodyBytes g id
    if result = 0L then Encoding.Latin1.GetString bytes else sprintf "%s|%d" (Encoding.Latin1.GetString bytes) result

let queryAt g id kind index name =
    let result = request g opQuery [ id; int64 kind; int64 index; 0L; int64 (String.length name) ] (Array.append (ascii name) (Array.zeroCreate 1000))
    if result < 0L then string result else Encoding.Latin1.GetString(page, 4, int result - 4)

let get g (server: Server) secure target =
    let id = openAt g server secure "GET" target
    let result = exchange g id
    let text = if result = 0L then body g id else string result
    equal (target + " close") (request g opClose [ id ] [||]) 0L
    text

// ---------------------------------------------------------------- http and https alike
let transfers secure (server: Server) trust =
    let l = launch secure "localhost" server.Port trust
    let g = l.Web
    let get = get g server secure
    equal "hello" (get "/hello") "hello"
    equal "chunked" (get "/chunked") "first and second"
    equal "close" (get "/close") "until close"
    equal "interim" (get "/interim") "final"
    equal "empty" (get "/empty") ""
    equal "relative redirect" (get "/a/relative") "query"
    equal "absolute redirect" (get "/absolute") "hello"
    equal "short" (get "/short") (sprintf "short|%d" webBroken)
    if secure then equal "cut" (get "/cut") (sprintf "until close|%d" webBroken)
    equal "bad chunk" (get "/badchunk") (sprintf "|%d" webBadResponse)
    for target in [ "/both"; "/garbage"; "/upgrade" ] do equal target (get target) (string webBadResponse)
    equal "nothing" (get "/nothing") (string webBroken)

    // Nothing outside the origin is even contacted.
    let connects () = l.Link.Connects.Count
    for target in [ "/otherhost"; "/otherport"; "/otherscheme" ] do
        let before = connects ()
        equal target (get target) (string webRedirect)
        equal (target + " connects") (connects ()) (before + 1)
    let before = connects ()
    equal "loop" (get "/loop") (string webRedirect)
    equal "loop connects" (connects ()) (before + 1 + maxRedirects)

    // Not following gives the redirect itself.
    let id = openAt g server secure "GET" "/otherhost"
    equal "unfollowed" (exchangeWith g id versions [||]) 0L
    equal "unfollowed status" (queryAt g id 19 0 "") "302"
    equal "unfollowed body" (body g id) "moved"
    request g opClose [ id ] [||] |> ignore

    let id = openAt g server secure "GET" "/big"
    equal "big" (exchange g id) 0L
    let result, bytes = bodyBytes g id
    check "big body" (result = 0L && bytes = pattern 300000)
    request g opClose [ id ] [||] |> ignore

    // Bodies up, also through redirects.
    let post target size =
        let id = openAt g server secure "POST" target
        let result = exchangeWith g id (sendFollow ||| versions) (pattern size)
        let answer = if result = 0L then snd (bodyBytes g id) else [||]
        request g opClose [ id ] [||] |> ignore
        result, answer
    equal "echo" (post "/echo" 100000) (0L, pattern 100000)
    equal "307 repeats the body" (post "/again" 9000) (0L, pattern 9000)
    equal "307 with too much" (post "/again" (maxKeptBody + 1)) (webResend, [||])
    server.Clear()
    equal "303 drops it" (post "/see" 9000) (0L, [||])
    check "303 becomes GET" ((List.last server.Requests).Head.StartsWith "GET /echo HTTP/1.1\r\n")
    let zcFlush, zcRecv, stagingCopies = zeroCopyStats g
    check "zero-copy flushes used" (zcFlush > 0L)
    check "zero-copy receives used" (zcRecv > 0L)
    equal "zero WebGrant staging copies" stagingCopies 0L
    // Also exercise WebRing SPSC zero-copy in-place submission + doorbell-only wakeup
    if not secure then
        let mutable bells = 0
        let ring = createWebRing (fun () -> bells <- bells + 1)
        let host, verb, target = "localhost", "GET", "/hello"
        let text = ascii (host + verb + target)
        let openLen = 20 + text.Length
        let fillOpen (p: byte[]) =
            let nums = [ 0L; int64 server.Port; int64 host.Length; int64 verb.Length; int64 target.Length ]
            nums |> List.iteri (fun i n -> BitConverter.TryWriteBytes(Span<byte>(p, 4 * i, 4), uint32 n) |> ignore)
            text.CopyTo(p, 20)
        check "webRing submit open" (webRingSubmit ring opOpen openLen fillOpen >= 0)
        equal "webRing 0 doorbells when awake" bells 0
        equal "webRing serve open" (serveWebRing ring g) 1
        let reqId =
            match webRingDequeue ring with
            | Some (cqe, p) when cqe.Result = 4L -> int64 (BitConverter.ToUInt32(p, 0))
            | other -> failwithf "webRing open failed: %A" other
        ring.SqWaiting <- 1
        check "webRing submit close" (webRingSubmit ring opClose 4 (fun p -> BitConverter.TryWriteBytes(Span<byte>(p, 0, 4), uint32 reqId) |> ignore) >= 0)
        equal "webRing 1 doorbell when parked" bells 1
        equal "webRing serve close" (serveWebRing ring g) 1
        match webRingDequeue ring with
        | Some (cqe, _) -> equal "webRing close ok" cqe.Result 0L
        | None -> failwith "webRing missing close CQE"
        equal "webRing ops" ring.RingOps 2L
    equal "connections left" l.Link.Open 0
    revoke g

let head (server: Server) =
    let l = launch false "localhost" server.Port None
    let g = l.Web
    let id = openAt g server false "HEAD" "/hello"
    equal "HEAD" (exchange g id) 0L
    equal "HEAD length" (queryAt g id 5 0 "") "5"
    equal "HEAD body" (body g id) ""
    let id = openAt g server false "GET" "/missing"
    equal "404" (exchange g id) 0L
    equal "status" (queryAt g id 19 0 "") "404"
    equal "reason" (queryAt g id 20 0 "") "Not Here"
    equal "first" (queryAt g id 65535 0 "X-TWICE") "one"
    equal "second" (queryAt g id 65535 1 "x-twice") "two"
    equal "third" (queryAt g id 65535 2 "x-twice") (string webNoHeader)
    equal "raw" (queryAt g id 22 0 "") "HTTP/1.1 404 Not Here\r\nContent-Length: 4\r\nX-Twice: one\r\nx-twice: two\r\n\r\n"
    equal "404 body" (body g id) "gone"
    revoke g

// ---------------------------------------------------------------- a hostile client
let authority (server: Server) (other: Server) =
    let l = launch false "localhost" server.Port None
    let g = l.Web
    let denied label secure port host verb = equal label (openWith g secure port host verb "/hello") webDenied
    denied "other port" 0L other.Port "localhost" "GET"
    denied "other host" 0L server.Port "127.0.0.1" "GET"
    denied "longer host" 0L server.Port "localhost.evil" "GET"
    denied "https" 1L server.Port "localhost" "GET"
    denied "scheme 2" 2L server.Port "localhost" "GET"
    denied "CONNECT" 0L server.Port "localhost" "connect"
    denied "TRACE" 0L server.Port "localhost" "TRACE"
    for verb, target in
        [ "", "/"; "GE T", "/"; "GET", ""; "GET", "http://x/"; "GET", "/a b"; "GET", "/ HTTP/1.1\r\nHost: evil"
          "GET\r\nX", "/"; "GET", "/#x"; "GET", "/\u00ff" ] do
        equal (sprintf "%A" (verb, target)) (openWith g 0L server.Port "localhost" verb target) webInvalid
    equal "nothing was contacted" l.Link.Connects.Count 0

    // Sizes that lie
    for sizes in [ [ 9L; 4000L; 4000L ]; [ 0xFFFFFFFFL; 3L; 1L ]; [ 0x7FFFFFFFL; 0x7FFFFFFFL; 1L ]; [ 9L; 0x80000000L; 1L ] ] do
        equal "open sizes" (request g opOpen ([ 0L; int64 server.Port ] @ sizes) (ascii "localhostGET/")) webInvalid
    for length in [ -1L; 0L; 3L; 4097L; Int64.MaxValue; Int64.MinValue ] do
        equal "length" (call g opOpen page length) webInvalid
    equal "short open" (call g opOpen page 4L) webInvalid

    let id = openAt g server false "GET" "/head"
    for op in [ 0L; 11L; -1L; Int64.MaxValue ] do equal "unknown operation" (request g op [ id ] [||]) webInvalid
    for op in opHeader .. opClose do
        for bad in [ 0L; id + 1L; 0xFFFFFFFFL ] do equal "unknown request" (request g op [ bad ] [||]) webNoRequest
    for op in [ opStep; opWrite; opReceive; opQuery; opRead; opAvailable ] do
        equal "before send" (request g op [ id; 0L; 0L; 0L; 0L ] [||]) webBadState
    equal "no TLS version" (request g opSend [ id; 1L; 0L ] [||]) webInvalid
    equal "unknown option" (request g opSend [ id; 14L; 0L ] [||]) webInvalid

    // Headers
    for name in [ "Host"; "hOST"; "Content-Length"; "Transfer-Encoding"; "TE"; "Upgrade"; "Expect"; "Trailer" ] do
        equal name (header g id headerAdd name "x") webDenied
    equal "Connection: upgrade" (header g id headerAdd "Connection" "upgrade") webDenied
    equal "Connection: Keep-Alive" (header g id headerAdd "Connection" "Keep-Alive") 0L
    for name, value in [ "", "x"; "A B", "x"; "A:", "x"; "A\r\nB", "x"; "A", "x\r\nHost: evil"; "A", "x\ny"; "A", "\000"; "A", "\u00e9" ] do
        equal (sprintf "header %A" (name, value)) (header g id headerAdd name value) webInvalid
    equal "header sizes" (request g opHeader [ id; 1L; 0x7FFFFFFFL; 0x7FFFFFFFL ] (ascii "Ax")) webInvalid
    equal "continue nothing" (header g id headerContinue "" "x") webInvalid
    equal "add" (header g id headerAdd "A" "1") 0L
    equal "if new" (header g id headerIfNew "a" "2") webHeaderExists
    equal "comma" (header g id headerComma "a" "2") 0L
    equal "continue" (header g id headerContinue "" "3") 0L
    equal "replace" (header g id headerReplace "B" "1") webNoHeader
    equal "add or replace" (header g id (headerAdd ||| headerReplace) "B" "2") 0L
    equal "again" (header g id (headerAdd ||| headerReplace) "b" "4") 0L
    equal "long" (header g id headerAdd "Long" (String('x', 4000))) 0L
    for _ = 1 to 7 do equal "longer" (header g id headerContinue "" (String('x', 4000))) 0L
    equal "too long" (header g id headerContinue "" (String('x', 4000))) webLimit
    equal "a part is not sent" (header g id headerReplace "Long" "x") webNoHeader
    equal "exchange" (exchange g id) 0L
    equal "head on the wire" (body g id)
        (sprintf "GET /head HTTP/1.1\r\nhost: localhost:%d\r\nA: 1, 23\r\nb: 4\r\nConnection: close\r\n\r\n" server.Port)
    equal "header after the response" (header g id headerAdd "C" "1") 0L
    equal "query sizes" (request g opQuery [ id; 19L; 0L; 0L; 0x7FFFFFFFL ] [||]) webInvalid
    equal "query offset" (request g opQuery [ id; 19L; 0L; 4L; 0L ] [||]) webInvalid
    equal "read limit" (request g opRead [ id; 9L ] [||]) webInvalid
    equal "read limit 0" (request g opRead [ id; 0L ] [||]) webInvalid

    // Body sizes
    let post = openAt g server false "POST" "/echo"
    equal "start" (request g opSend [ post; int64 versions; 5L ] [||]) webPending
    equal "step" (await g opStep [ post ] [||]) 0L
    equal "too much body" (request g opWrite [ post; 6L ] (ascii "123456")) webInvalid
    equal "size beyond the message" (request g opWrite [ post; 5L ] (ascii "123")) webInvalid
    equal "receive too early" (request g opReceive [ post ] [||]) webBadState
    equal "header while sending" (header g post headerAdd "C" "1") webBadState
    equal "body" (await g opWrite [ post; 5L ] (ascii "12345")) 0L
    equal "response" (await g opReceive [ post ] [||]) 0L
    equal "echoed" (body g post) "12345"

    for i = 3 to maxRequests do check "room" (openAt g server false "GET" "/hello" > 0L)
    equal "too many" (openAt g server false "GET" "/hello") webLimit

    equal "one address" (l.Link.Connects |> Seq.forall (fun c -> c = struct (int64 loopback, server.Port))) true
    revoke g
    equal "closed" l.Link.Open 0
    equal "after revoke" (openAt g server false "GET" "/hello") webDenied
    revoke g
    equal "the other server" other.Connections 0

let refusedConfigurations () =
    let make secure host port trust =
        let link = SocketLink()
        let tcp = TcpGrant.createOn link.Link loopback port
        WebGrant.createOn Fsssl.BclCrypto.provider tcp { Secure = secure; Host = host; Ip = loopback; Port = port } trust
        |> Option.isSome
    let trust = Some(trustIn [ newRoot "root" ])
    let revoked = Some(trustIn [ newRoot "root" ])
    NtTrust.revoke revoked.Value
    check "http" (make false "a" 80 None)
    check "https" (make true "a" 443 trust)
    check "https without trust" (not (make true "a" 443 None))
    check "https with revoked trust" (not (make true "a" 443 revoked))
    for host in [ ""; "a b"; "a:1"; "a/"; "a\r\nX: y"; String('a', 254) ] do check "host" (not (make false host 80 None))
    for port in [ 0; -1; 65536 ] do check "port" (not (make false "a" port None))

let redirects () =
    let http = { Secure = false; Host = "a.test"; Ip = 1u; Port = 80 }
    let https = { Secure = true; Host = "a.test"; Ip = 1u; Port = 8443 }
    let target origin location = redirectTarget origin "/x/y?q" location
    for location, expected in
        [ "/z", Some "/z"; "z", Some "/x/z"; "?r", Some "/x/y?r"; "#f", Some "/x/y?q"; "../../../z/.", Some "/z/"
          "/a/../b?c/../d", Some "/b?c/../d"; "http://A.test", Some "/"; "HTTP://a.test:80/z#f", Some "/z"; "//a.test/z", Some "/z"
          "http://a.test?r", Some "/?r"; "//b.test/z", None; "http://a.test:81/", None; "https://a.test/", None; "", None
          "http://a.test@b.test/", None; "http://a.test:80:80/", None; "http:/z", None; "javascript:x", None; "/a b", None
          "/z\r\nX: y", None; "http://a.test\\@b.test/", None ] do
        equal location (target http location) expected
    for location, expected in
        [ "https://a.test:8443/z", Some "/z"; "https://a.test/z", None; "http://a.test:8443/z", None; "http://a.test/z", None ] do
        equal location (target https location) expected

// ---------------------------------------------------------------- TLS
let tls (good: Server) root otherRoot (certificate: Security.Cryptography.X509Certificates.X509Certificate2) =
    let attempt label (server: Server) host trust options expected =
        let l = launch true host server.Port trust
        server.Clear()
        let id = openWith l.Web 1L server.Port host "GET" "/hello"
        equal label (exchangeWith l.Web id options [||]) expected
        if expected <> 0L then
            equal (label + " sends no request") server.Requests []
            equal (label + " does not try again") l.Link.Connects.Count 1
        else equal (label + " body") (body l.Web id) "hello"
        equal (label + " closed") l.Link.Open 0
        revoke l.Web
    let trust = Some(trustIn [ root ])
    let serve certificate protocols = (Server(Some { Certificate = certificate; Protocols = protocols })).Start()
    attempt "trusted" good "localhost" trust versions 0L
    attempt "second root" good "localhost" (Some(trustIn [ otherRoot; root ])) versions 0L
    attempt "untrusted" good "localhost" (Some(trustIn [ otherRoot ])) versions webInsecure
    attempt "other name" good "localhost.example" trust versions webInsecure
    attempt "expired" (serve (newLeaf root "localhost" -1.5 -0.5) SslProtocols.None) "localhost" trust versions webInsecure
    let only12 = serve certificate SslProtocols.Tls12
    let only13 = serve certificate SslProtocols.Tls13
    attempt "TLS 1.2" only12 "localhost" trust versions 0L
    attempt "TLS 1.3" only13 "localhost" trust versions 0L
    attempt "1.2 with 1.2" only12 "localhost" trust sendTls12 0L
    attempt "1.3 with 1.3" only13 "localhost" trust sendTls13 0L
    attempt "1.2 with 1.3" only13 "localhost" trust sendTls12 webInsecure
    attempt "1.3 with 1.2" only12 "localhost" trust sendTls13 webInsecure
    // A peer without TLS gets a ClientHello and nothing else.
    attempt "plain peer" ((Server None).Start()) "localhost" trust versions webInsecure

let revocation (secure: Server) (plain: Server) root =
    // Each launch has a trust grant of its own, although origin and root are the same.
    let trusts = [ for _ in 1 .. 3 -> trustIn [ root ] ]
    let tlsLaunch i = launch true "localhost" secure.Port (Some trusts.[i])
    let first, second, third = tlsLaunch 0, tlsLaunch 1, tlsLaunch 2
    let http = launch false "localhost" plain.Port None
    let ids = [ for l, s, server in [ first, true, secure; second, true, secure; http, false, plain; third, true, secure ] do
                    let id = openAt l.Web server s "GET" "/big"
                    equal "before" (exchange l.Web id) 0L
                    check "data before" (await l.Web opRead [ id; 100L ] (Array.zeroCreate 100) > 0L)
                    yield id ]
    revoke first.Web
    equal "own revocation" (request first.Web opRead [ ids.[0]; 100L ] (Array.zeroCreate 100)) webDenied
    equal "first closed" first.Link.Open 0
    check "others go on" (await second.Web opRead [ ids.[1]; 100L ] (Array.zeroCreate 100) > 0L)
    // Trust withdrawn mid-transfer: buffered plaintext is withheld as well.
    NtTrust.revoke trusts.[1]
    for op in [ opRead; opAvailable; opQuery ] do
        equal "trust revoked" (request second.Web op [ ids.[1]; 100L; 0L; 0L; 0L ] (Array.zeroCreate 100)) webDenied
    equal "second closed" second.Link.Open 0
    equal "cannot reopen" (openAt second.Web secure true "GET" "/hello") webDenied
    // The third launch's trust is untouched, so its transfer completes.
    let result, rest = bodyBytes third.Web ids.[3]
    equal "other trust goes on" result 0L
    check "other trust body" (rest.Length >= 300000 - 100 && rest = Array.skip (300000 - rest.Length) (pattern 300000))
    revoke third.Web
    check "http needs no trust" (await http.Web opRead [ ids.[2]; 100L ] (Array.zeroCreate 100) > 0L)
    revoke http.Web

    // Trust withdrawn during the handshake, by the certificate check's own clock.
    let mutable current : NtTrust.Grant option = None
    let mutable armed = false
    let clock () =
        if armed then NtTrust.revoke current.Value
        clock ()
    current <- NtTrust.create verifier clock [| root.RawData |]
    let l = launch true "localhost" secure.Port current
    secure.Clear()
    let id = openAt l.Web secure true "GET" "/hello"
    armed <- true
    equal "revoked by the check" (exchange l.Web id) webDenied
    equal "nothing sent" secure.Requests []
