#load "../../rbt-compiler/stdlib/Compression.fs"
#load "../../rbt-http/src/BufferPipe.fs"
#load "../../rbt-http/src/Encoding.fs"
#load "../../rbt-http/src/Headers.fs"
#load "../../rbt-http/src/Http1Core.fs"
#load "../../rbt-http/src/WebSocketCore.fs"
#load "../os/web_http.fs"

open System
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open System.Text
open WebHttp

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) (detail: string) =
    if cond then
        passed <- passed + 1
        printfn "  PASS: %s" name
    else
        failed <- failed + 1
        printfn "  FAIL: %s -- %s" name detail

let checkEq (name: string) (expected: 'a) (actual: 'a) =
    check name (expected = actual) (sprintf "expected=%A actual=%A" expected actual)

let ascii (s: string) = Encoding.ASCII.GetBytes(s)
let utf8 (s: string) = Encoding.UTF8.GetBytes(s)
let fromUtf8 (b: byte[]) = Encoding.UTF8.GetString(b)
let fromAscii (b: byte[]) = Encoding.ASCII.GetString(b)

let concatBytes (parts: byte[] list) : byte[] =
    use ms = new MemoryStream()
    for p in parts do ms.Write(p, 0, p.Length)
    ms.ToArray()

let gzipCompress (data: byte[]) : byte[] =
    use ms = new MemoryStream()
    do
        use gz = new GZipStream(ms, CompressionLevel.Optimal, true)
        gz.Write(data, 0, data.Length)
    ms.ToArray()

let zlibCompress (data: byte[]) : byte[] =
    use ms = new MemoryStream()
    do
        use zl = new ZLibStream(ms, CompressionLevel.Optimal, true)
        zl.Write(data, 0, data.Length)
    ms.ToArray()

let rawDeflateCompress (data: byte[]) : byte[] =
    use ms = new MemoryStream()
    do
        use df = new DeflateStream(ms, CompressionLevel.Optimal, true)
        df.Write(data, 0, data.Length)
    ms.ToArray()

let brotliCompress (data: byte[]) : byte[] =
    use ms = new MemoryStream()
    do
        use br = new BrotliStream(ms, CompressionLevel.Optimal, true)
        br.Write(data, 0, data.Length)
    ms.ToArray()

let makeReq url : Request =
    { Method = "GET"
      Url = url
      Headers = []
      Body = None
      MaxResponseBytes = 1024 * 1024
      MaxRedirects = 5
      TimeoutMs = 5000 }

/// Mock transport delivering `responseBytes` in chunks of at most `maxChunk` bytes
/// while recording everything sent by the client.
let makeMockTransport (responseBytes: byte[]) (maxChunk: int) =
    let sent = new MemoryStream()
    let mutable off = 0
    let mutable closed = false
    let t : Transport =
        { Send = fun buf sOff sLen ->
              sent.Write(buf, sOff, sLen)
              Ok sLen
          Recv = fun buf dOff dLen ->
              if off >= responseBytes.Length then Ok 0
              else
                  let n = min (min dLen maxChunk) (responseBytes.Length - off)
                  Array.Copy(responseBytes, off, buf, dOff, n)
                  off <- off + n
                  Ok n
          Close = fun () -> closed <- true }
    t, (fun () -> sent.ToArray()), (fun () -> closed)

let makeOneShotConnector (responseBytes: byte[]) (maxChunk: int) =
    let mutable sentData = Array.empty<byte>
    let mutable seenTarget = ("", 0, false)
    let mutable wasClosed = false
    let conn : Connector = fun host port useTls _ ->
        seenTarget <- (host, port, useTls)
        let t, getSent, isClosed = makeMockTransport responseBytes maxChunk
        Ok { t with Close = fun () ->
                 sentData <- getSent ()
                 t.Close ()
                 wasClosed <- isClosed () }
    conn, (fun () -> sentData), (fun () -> seenTarget), (fun () -> wasClosed)

let makeScriptedConnector (handler: int -> string -> int -> bool -> string -> byte[]) =
    let requests = ResizeArray<string * int * bool * string>()
    let conn : Connector = fun host port useTls _ ->
        let idx = requests.Count
        let sent = new MemoryStream()
        let mutable respOpt : byte[] option = None
        let mutable rOff = 0
        let ensureResp () =
            match respOpt with
            | Some r -> r
            | None ->
                let reqStr = Encoding.UTF8.GetString(sent.ToArray())
                requests.Add(host, port, useTls, reqStr)
                let r = handler idx host port useTls reqStr
                respOpt <- Some r
                r
        Ok { Send = fun buf off len ->
                 sent.Write(buf, off, len)
                 Ok len
             Recv = fun buf off len ->
                 let resp = ensureResp ()
                 if rOff >= resp.Length then Ok 0
                 else
                     let n = min len (resp.Length - rOff)
                     Array.Copy(resp, rOff, buf, off, n)
                     rOff <- rOff + n
                     Ok n
             Close = fun () -> () }
    conn, requests

let encodeServerWsFrame (opcode: byte) (fin: bool) (payload: byte[]) : byte[] =
    use ms = new MemoryStream()
    ms.WriteByte((if fin then 0x80uy else 0x00uy) ||| (opcode &&& 0x0Fuy))
    let len = payload.Length
    if len < 126 then
        ms.WriteByte(byte len)
    elif len <= 65535 then
        ms.WriteByte(126uy)
        ms.WriteByte(byte (len >>> 8))
        ms.WriteByte(byte len)
    else
        ms.WriteByte(127uy)
        let u = uint64 len
        for k = 0 to 7 do ms.WriteByte(byte (u >>> (8 * (7 - k))))
    if len > 0 then ms.Write(payload, 0, len)
    ms.ToArray()

let decodeClientWsFrame (wire: byte[]) : byte * bool * byte[] =
    let fin = (wire.[0] &&& 0x80uy) <> 0uy
    let op = wire.[0] &&& 0x0Fuy
    let masked = (wire.[1] &&& 0x80uy) <> 0uy
    if not masked then failwith "Client WebSocket frame MUST be masked"
    let len7 = int (wire.[1] &&& 0x7Fuy)
    let plen, maskOff =
        if len7 < 126 then len7, 2
        elif len7 = 126 then ((int wire.[2] <<< 8) ||| int wire.[3]), 4
        else
            let mutable u = 0UL
            for k = 0 to 7 do u <- (u <<< 8) ||| uint64 wire.[2 + k]
            int u, 10
    let payOff = maskOff + 4
    let out = Array.zeroCreate<byte> plen
    for i = 0 to plen - 1 do
        out.[i] <- wire.[payOff + i] ^^^ wire.[maskOff + (i &&& 3)]
    op, fin, out

let computeRfc6455Accept (key: string) : string =
    let raw = ascii (key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")
    Convert.ToBase64String(SHA1.HashData(raw))

printfn "=== 1. Plain HTTP/1.1 GET + Content-Length ==="
do
    let rawResp = ascii "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 13\r\n\r\nHello, RBTOS!"
    let conn, getSent, getTarget, isClosed = makeOneShotConnector rawResp 5
    match fetchWith conn (makeReq "http://example.com/hello?a=1#frag") with
    | Error e -> check "plain GET" false e
    | Ok r ->
        checkEq "plain GET status" 200 r.Status
        checkEq "plain GET reason" "OK" r.Reason
        checkEq "plain GET body" "Hello, RBTOS!" (fromUtf8 r.Body)
        checkEq "plain GET final url strips fragment" "http://example.com/hello?a=1" r.FinalUrl
        checkEq "plain GET target" ("example.com", 80, false) (getTarget ())
        check "plain GET closes transport" (isClosed ()) "not closed"
        let sent = fromAscii (getSent ())
        check "request line has path+query without fragment" (sent.StartsWith("GET /hello?a=1 HTTP/1.1\r\n")) sent
        check "request has Host" (sent.Contains("\r\nHost: example.com\r\n")) sent
        check "request has Accept-Encoding" (sent.Contains("\r\nAccept-Encoding: gzip, deflate, br\r\n")) sent
        check "request has Connection: close" (sent.Contains("\r\nConnection: close\r\n")) sent

printfn "=== 2. HTTPS scheme + custom port + IPv4 literal ==="
do
    let rawResp = ascii "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"
    let conn, _, getTarget, _ = makeOneShotConnector rawResp 64
    match fetchWith conn (makeReq "https://127.0.0.1:8443/api") with
    | Error e -> check "https GET" false e
    | Ok r ->
        checkEq "https target" ("127.0.0.1", 8443, true) (getTarget ())
        checkEq "https body" "ok" (fromUtf8 r.Body)

printfn "=== 3. Transfer-Encoding: chunked (byte-by-byte) ==="
do
    let rawResp =
        ascii "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5;ext=1\r\nHello\r\n7\r\n World!\r\n0\r\nX-Trailer: yes\r\n\r\n"
    let conn, _, _, _ = makeOneShotConnector rawResp 1
    match fetchWith conn (makeReq "http://example.com/chunked") with
    | Error e -> check "chunked GET" false e
    | Ok r ->
        checkEq "chunked body" "Hello World!" (fromUtf8 r.Body)

printfn "=== 4. Close-delimited body ==="
do
    let rawResp = ascii "HTTP/1.0 200 OK\r\nContent-Type: text/plain\r\n\r\nclose-delimited-payload"
    let conn, _, _, _ = makeOneShotConnector rawResp 7
    match fetchWith conn (makeReq "http://example.com/close") with
    | Error e -> check "close-delimited GET" false e
    | Ok r ->
        checkEq "close-delimited body" "close-delimited-payload" (fromUtf8 r.Body)

printfn "=== 5. Streaming decompression: gzip, deflate (zlib & raw), br ==="
do
    let payload = utf8 (String.replicate 200 "The quick brown fox jumps over the lazy dog. ")
    let testEnc enc (compressed: byte[]) =
        let hdr = ascii (sprintf "HTTP/1.1 200 OK\r\nContent-Encoding: %s\r\nContent-Length: %d\r\n\r\n" enc compressed.Length)
        let conn, _, _, _ = makeOneShotConnector (concatBytes [ hdr; compressed ]) 13
        match fetchWith conn (makeReq ("http://example.com/" + enc)) with
        | Error e -> check (enc + " decompress") false e
        | Ok r -> checkEq (enc + " decompress exact") payload r.Body
    testEnc "gzip" (gzipCompress payload)
    testEnc "deflate" (zlibCompress payload)
    let rawDf = rawDeflateCompress payload
    let hdrRaw = ascii (sprintf "HTTP/1.1 200 OK\r\nContent-Encoding: deflate\r\nContent-Length: %d\r\n\r\n" rawDf.Length)
    let connRaw, _, _, _ = makeOneShotConnector (concatBytes [ hdrRaw; rawDf ]) 17
    match fetchWith connRaw (makeReq "http://example.com/raw-deflate") with
    | Error e -> check "raw deflate fallback" false e
    | Ok r -> checkEq "raw deflate fallback exact" payload r.Body
    testEnc "br" (brotliCompress payload)

printfn "=== 6. Decompression bomb protection (MaxResponseBytes) ==="
do
    let big = Array.create (200 * 1024) (byte 'A')
    let testBomb enc (compressed: byte[]) =
        let hdr = ascii (sprintf "HTTP/1.1 200 OK\r\nContent-Encoding: %s\r\nContent-Length: %d\r\n\r\n" enc compressed.Length)
        let conn, _, _, _ = makeOneShotConnector (concatBytes [ hdr; compressed ]) 64
        let req = { makeReq "http://example.com/bomb" with MaxResponseBytes = 4096 }
        match fetchWith conn req with
        | Ok r -> check (enc + " bomb rejected") false (sprintf "unexpectedly returned %d bytes" r.Body.Length)
        | Error _ -> check (enc + " bomb rejected") true ""
    testBomb "gzip" (gzipCompress big)
    testBomb "deflate" (zlibCompress big)
    testBomb "br" (brotliCompress big)

    // Uncompressed exceeding MaxResponseBytes
    let hdrBig = ascii "HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\n"
    let connBig, _, _, _ = makeOneShotConnector (concatBytes [ hdrBig; Array.create 100 0x42uy ]) 64
    match fetchWith connBig { makeReq "http://example.com/big" with MaxResponseBytes = 50 } with
    | Ok _ -> check "uncompressed max bytes rejected" false "should error"
    | Error _ -> check "uncompressed max bytes rejected" true ""

printfn "=== 7. Strict URL parsing & rejection ==="
do
    let dummyConn : Connector = fun _ _ _ _ -> Error "should not connect"
    for bad in [ "file:///etc/passwd"; "javascript:alert(1)"; "ftp://example.com/"; "http://user:pass@example.com/"; "http://example.com:99999/"; "http://example.com/\r\nbad" ] do
        match fetchWith dummyConn (makeReq bad) with
        | Ok _ -> check ("reject bad URL: " + bad) false "accepted"
        | Error _ -> check ("reject bad URL: " + bad) true ""

printfn "=== 8. Redirects (301/302/303/307/308, relative, POST->GET, header strip, loop cap) ==="
do
    // 303 POST -> GET with relative Location, same-origin keeps Authorization & Cookie
    let conn303, reqs303 = makeScriptedConnector (fun idx _ _ _ _ ->
        match idx with
        | 0 -> ascii "HTTP/1.1 303 See Other\r\nLocation: ../done?ok=1#sec\r\nContent-Length: 0\r\n\r\n"
        | _ -> ascii "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\ndone")
    let postReq =
        { makeReq "http://example.com/a/b/submit" with
            Method = "POST"
            Headers = [ ("Authorization", "Bearer tok"); ("Cookie", "sid=1"); ("Content-Type", "text/plain") ]
            Body = Some (ascii "payload") }
    match fetchWith conn303 postReq with
    | Error e -> check "303 redirect" false e
    | Ok r ->
        checkEq "303 final status" 200 r.Status
        checkEq "303 final url" "http://example.com/a/done?ok=1" r.FinalUrl
        let (_, _, _, r1) = reqs303.[1]
        check "303 rewrites POST->GET" (r1.StartsWith("GET /a/done?ok=1 HTTP/1.1\r\n")) r1
        check "303 strips Content-Type" (not (r1.Contains("Content-Type"))) r1
        check "303 strips Content-Length" (not (r1.Contains("Content-Length"))) r1
        check "303 same-origin keeps Authorization" (r1.Contains("Authorization: Bearer tok")) r1
        check "303 same-origin keeps Cookie" (r1.Contains("Cookie: sid=1")) r1

    // Cross-origin 301/302 strips Authorization & Cookie and rewrites POST->GET
    for code in [ 301; 302 ] do
        let conn, reqs = makeScriptedConnector (fun idx _ _ _ _ ->
            match idx with
            | 0 -> ascii (sprintf "HTTP/1.1 %d Redirect\r\nLocation: https://other.test/final\r\nContent-Length: 0\r\n\r\n" code)
            | _ -> ascii "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok")
        let req =
            { makeReq "http://example.com/start" with
                Method = "POST"
                Headers = [ ("Authorization", "Bearer secret"); ("Cookie", "c=1") ]
                Body = Some (ascii "abc") }
        match fetchWith conn req with
        | Error e -> check (sprintf "%d cross-origin redirect" code) false e
        | Ok r ->
            checkEq (sprintf "%d final url" code) "https://other.test/final" r.FinalUrl
            let (h, p, tls, r1) = reqs.[1]
            checkEq (sprintf "%d switched to tls" code) ("other.test", 443, true) (h, p, tls)
            check (sprintf "%d rewrites POST->GET" code) (r1.StartsWith("GET /final HTTP/1.1\r\n")) r1
            check (sprintf "%d strips Authorization" code) (not (r1.Contains("Authorization"))) r1
            check (sprintf "%d strips Cookie" code) (not (r1.Contains("Cookie"))) r1

    // 307/308 preserve POST method & body
    for code in [ 307; 308 ] do
        let conn, reqs = makeScriptedConnector (fun idx _ _ _ _ ->
            match idx with
            | 0 -> ascii (sprintf "HTTP/1.1 %d Preserve\r\nLocation: /target\r\nContent-Length: 0\r\n\r\n" code)
            | _ -> ascii "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok")
        let req = { makeReq "http://example.com/src" with Method = "POST"; Body = Some (ascii "keepme") }
        match fetchWith conn req with
        | Error e -> check (sprintf "%d redirect" code) false e
        | Ok _ ->
            let (_, _, _, r1) = reqs.[1]
            check (sprintf "%d preserves POST" code) (r1.StartsWith("POST /target HTTP/1.1\r\n")) r1
            check (sprintf "%d preserves body" code) (r1.EndsWith("\r\n\r\nkeepme")) r1

    // Redirect loop limit
    let connLoop, _ = makeScriptedConnector (fun _ _ _ _ _ ->
        ascii "HTTP/1.1 302 Found\r\nLocation: /loop\r\nContent-Length: 0\r\n\r\n")
    match fetchWith connLoop { makeReq "http://example.com/loop" with MaxRedirects = 3 } with
    | Ok _ -> check "redirect loop rejected" false "should error"
    | Error _ -> check "redirect loop rejected" true ""

    // Redirect to disallowed scheme rejected
    let connFile, _ = makeScriptedConnector (fun _ _ _ _ _ ->
        ascii "HTTP/1.1 302 Found\r\nLocation: file:///etc/passwd\r\nContent-Length: 0\r\n\r\n")
    match fetchWith connFile (makeReq "http://example.com/evil") with
    | Ok _ -> check "redirect to file:// rejected" false "should error"
    | Error _ -> check "redirect to file:// rejected" true ""

printfn "=== 9. HTTP smuggling / malformed header rejection ==="
do
    let badCases =
        [ "bare LF", "HTTP/1.1 200 OK\nContent-Length: 0\r\n\r\n"
          "TE + CL", "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Length: 5\r\n\r\n0\r\n\r\n"
          "conflicting CL", "HTTP/1.1 200 OK\r\nContent-Length: 5\r\nContent-Length: 6\r\n\r\nhello"
          "obs-fold", "HTTP/1.1 200 OK\r\nX-A: 1\r\n continued\r\nContent-Length: 0\r\n\r\n" ]
    for name, raw in badCases do
        let conn, _, _, _ = makeOneShotConnector (ascii raw) 64
        match fetchWith conn (makeReq "http://example.com/") with
        | Ok _ -> check ("reject " + name) false "accepted"
        | Error _ -> check ("reject " + name) true ""

printfn "=== 10. WebSocket handshake + frames (text/binary/frag/16-bit/ping/pong/close) ==="
do
    // Verify RFC 6455 known key -> accept vector ("dGhlIHNhbXBsZSBub25jZQ==" -> "s3pPLMBiTxaQ9kYGzzhZRbK+xOo=")
    let rfcNonce = Convert.FromBase64String("dGhlIHNhbXBsZSBub25jZQ==")
    let rfcAccept = "s3pPLMBiTxaQ9kYGzzhZRbK+xOo="
    let sentFrames = ResizeArray<byte[]>()
    let bigBin = Array.init 300 (fun i -> byte (i &&& 0xFF))
    let serverTail =
        concatBytes
            [ encodeServerWsFrame 0x1uy true (utf8 "hi 🌍")
              encodeServerWsFrame 0x1uy false (utf8 "hel")
              encodeServerWsFrame 0x0uy true (utf8 "lo")
              encodeServerWsFrame 0x2uy true bigBin
              encodeServerWsFrame 0x9uy true (ascii "p1")
              encodeServerWsFrame 0xAuy true (ascii "p2")
              encodeServerWsFrame 0x8uy true (concatBytes [ [| 0x03uy; 0xE8uy |]; utf8 "bye" ]) ]
    let serverResp =
        concatBytes
            [ ascii (sprintf "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: %s\r\nSec-WebSocket-Protocol: chat\r\n\r\n" rfcAccept)
              serverTail ]
    let mutable rOff = 0
    let mutable reqCaptured = ""
    let wsConn : Connector = fun _ _ _ _ ->
        Ok { Send = fun buf off len ->
                 let copy = Array.zeroCreate<byte> len
                 Array.Copy(buf, off, copy, 0, len)
                 if reqCaptured = "" then reqCaptured <- fromAscii copy
                 else sentFrames.Add copy
                 Ok len
             Recv = fun buf off len ->
                 if rOff >= serverResp.Length then Ok 0
                 else
                     let n = min (min len 11) (serverResp.Length - rOff)
                     Array.Copy(serverResp, rOff, buf, off, n)
                     rOff <- rOff + n
                     Ok n
             Close = fun () -> () }
    let rng n = if n = 16 then rfcNonce else [| 0x11uy; 0x22uy; 0x33uy; 0x44uy |]
    match wsConnectWithRng wsConn rng "wss://example.com/ws" [] [ "chat"; "superchat" ] 5000 with
    | Error e -> check "ws connect" false e
    | Ok ws ->
        check "ws upgrade request has key" (reqCaptured.Contains("Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n")) reqCaptured
        checkEq "ws negotiated subprotocol" (Some "chat") ws.NegotiatedProtocol
        checkEq "ws recv text+utf8" (Ok (WsText "hi 🌍")) (wsRecv ws)
        checkEq "ws recv fragmented text" (Ok (WsText "hello")) (wsRecv ws)
        match wsRecv ws with
        | Ok (WsBinary b) -> checkEq "ws recv 16-bit binary" bigBin b
        | other -> check "ws recv 16-bit binary" false (sprintf "%A" other)
        match wsRecv ws with
        | Ok (WsPing b) -> checkEq "ws recv ping" (ascii "p1") b
        | other -> check "ws recv ping" false (sprintf "%A" other)
        match wsRecv ws with
        | Ok (WsPong b) -> checkEq "ws recv pong" (ascii "p2") b
        | other -> check "ws recv pong" false (sprintf "%A" other)
        checkEq "ws send text" (Ok ()) (wsSend ws (WsText "client"))
        let (op, fin, pay) = decodeClientWsFrame sentFrames.[0]
        checkEq "ws client text masked frame" (0x1uy, true, utf8 "client") (op, fin, pay)
        checkEq "ws send ping" (Ok ()) (wsSend ws (WsPing (ascii "hey")))
        let (pop, pfin, ppay) = decodeClientWsFrame sentFrames.[1]
        checkEq "ws client ping masked frame" (0x9uy, true, ascii "hey") (pop, pfin, ppay)
        checkEq "ws recv close" (Ok (WsClose(1000us, "bye"))) (wsRecv ws)
        checkEq "ws close ok" (Ok ()) (wsClose ws 1000us "bye")

    // Wrong Sec-WebSocket-Accept rejected
    let badAcceptResp =
        ascii "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: WRONG=\r\n\r\n"
    let badConn, _, _, _ = makeOneShotConnector badAcceptResp 64
    match wsConnectWithRng badConn rng "ws://example.com/ws" [] [] 5000 with
    | Ok _ -> check "ws bad accept rejected" false "accepted"
    | Error _ -> check "ws bad accept rejected" true ""

    // Server masked frame rejected
    let validAccept = computeRfc6455Accept "dGhlIHNhbXBsZSBub25jZQ=="
    let maskedSrv = concatBytes [ ascii (sprintf "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: %s\r\n\r\n" validAccept); [| 0x81uy; 0x82uy; 1uy; 2uy; 3uy; 4uy; 0x41uy; 0x42uy |] ]
    let mConn, _, _, _ = makeOneShotConnector maskedSrv 64
    match wsConnectWithRng mConn rng "ws://example.com/ws" [] [] 5000 with
    | Error e -> check "ws masked connect" false e
    | Ok ws ->
        match wsRecv ws with
        | Ok _ -> check "ws server masked frame rejected" false "accepted"
        | Error _ -> check "ws server masked frame rejected" true ""

printfn "\nSummary: %d passed, %d failed" passed failed
if failed > 0 then exit 1
