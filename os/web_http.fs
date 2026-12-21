module WebHttp

open System
open Rbt.Http
open Rbt.Http.WebSocket
open Rbt.Stdlib.Compression

// Native HTTP/1.1 + WebSocket client over a pluggable synchronous Transport seam.
// Reuses verified rbtc --kernel-clean sans-I/O entry points from Rbt.Http
// (ChunkedDecoder, WebSocketCore.tryPeekFrameHeader, WebSocketCore.frameHeaderSize,
// TextEncoding.Utf8StreamValidator) and full streaming decoders from
// Rbt.Stdlib.Compression (DeflateDecoder, ZlibDecoder, GzipDecoder, BrotliDecoder).
// Contains no System.Buffer.BlockCopy, System.Text.Encoding, System.Uri,
// interpolated strings, IBufferWriter, BitConverter, or task { }.

type Transport =
    { Send: byte[] -> int -> int -> Result<int, string>
      Recv: byte[] -> int -> int -> Result<int, string>
      Close: unit -> unit }

type Connector = string -> int -> bool -> int -> Result<Transport, string>

type Request =
    { Method: string
      Url: string
      Headers: (string * string) list
      Body: byte[] option
      MaxResponseBytes: int
      MaxRedirects: int
      TimeoutMs: int }

type Response =
    { Status: int
      Reason: string
      FinalUrl: string
      Headers: (string * string) list
      Body: byte[] }

type WsMessage =
    | WsText of string
    | WsBinary of byte[]
    | WsPing of byte[]
    | WsPong of byte[]
    | WsClose of code: uint16 * reason: string

// ---------------------------------------------------------------------------
// Pure-F# byte / string / buffer helpers (RBT --kernel clean)
// ---------------------------------------------------------------------------

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) =
    for i = 0 to len - 1 do
        dst.[dstOff + i] <- src.[srcOff + i]

let private sliceBytes (src: byte[]) (off: int) (len: int) : byte[] =
    if len <= 0 then Array.empty<byte>
    else
        let out = Array.zeroCreate<byte> len
        copyBytes src off out 0 len
        out

let private toLowerByte (b: byte) : byte =
    if b >= 0x41uy && b <= 0x5Auy then b + 32uy else b

let private toUpperChar (c: char) : char =
    if c >= 'a' && c <= 'z' then char (int c - 32) else c

let private toLowerChar (c: char) : char =
    if c >= 'A' && c <= 'Z' then char (int c + 32) else c

let private eqIgnoreCase (a: string) (b: string) : bool =
    if a.Length <> b.Length then false
    else
        let mutable i = 0
        let mutable eq = true
        while eq && i < a.Length do
            if toLowerChar a.[i] <> toLowerChar b.[i] then eq <- false
            i <- i + 1
        eq

let private bytesEqAsciiIgnoreCase (a: byte[]) (aOff: int) (aLen: int) (b: byte[]) : bool =
    if aLen <> b.Length then false
    else
        let mutable i = 0
        let mutable eq = true
        while eq && i < aLen do
            if toLowerByte a.[aOff + i] <> toLowerByte b.[i] then eq <- false
            i <- i + 1
        eq

let private strToLower (s: string) : string =
    if s.Length = 0 then ""
    else
        let chars = Array.zeroCreate<char> s.Length
        for i = 0 to s.Length - 1 do
            chars.[i] <- toLowerChar s.[i]
        String(chars)

let private strToUpper (s: string) : string =
    if s.Length = 0 then ""
    else
        let chars = Array.zeroCreate<char> s.Length
        for i = 0 to s.Length - 1 do
            chars.[i] <- toUpperChar s.[i]
        String(chars)

let private strSlice (s: string) (off: int) (len: int) : string =
    if len <= 0 then ""
    else
        let chars = Array.zeroCreate<char> len
        for i = 0 to len - 1 do
            chars.[i] <- s.[off + i]
        String(chars)

let private strStartsWithIgnoreCase (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable i = 0
        let mutable ok = true
        while ok && i < prefix.Length do
            if toLowerChar s.[i] <> toLowerChar prefix.[i] then ok <- false
            i <- i + 1
        ok

let private strTrim (s: string) : string =
    let mutable a = 0
    let mutable b = s.Length
    while a < b && (s.[a] = ' ' || s.[a] = '\t' || s.[a] = '\r' || s.[a] = '\n') do a <- a + 1
    while b > a && (s.[b - 1] = ' ' || s.[b - 1] = '\t' || s.[b - 1] = '\r' || s.[b - 1] = '\n') do b <- b - 1
    strSlice s a (b - a)

let private strIndexOf (s: string) (ch: char) (start: int) : int =
    let mutable i = start
    let mutable found = -1
    while found < 0 && i < s.Length do
        if s.[i] = ch then found <- i
        i <- i + 1
    found

let private strToAsciiBytes (s: string) : byte[] =
    if s.Length = 0 then Array.empty<byte>
    else
        let out = Array.zeroCreate<byte> s.Length
        for i = 0 to s.Length - 1 do
            out.[i] <- byte (int s.[i] &&& 0xFF)
        out

let private bytesToAscii (buf: byte[]) (off: int) (len: int) : string =
    if len <= 0 then ""
    else
        let chars = Array.zeroCreate<char> len
        for i = 0 to len - 1 do
            chars.[i] <- char buf.[off + i]
        String(chars)

let private encodeUtf8 (s: string) : byte[] =
    if s.Length = 0 then Array.empty<byte>
    else
        let out = ResizeArray<byte>(s.Length)
        let mutable i = 0
        while i < s.Length do
            let c = int s.[i]
            let cp =
                if c >= 0xD800 && c <= 0xDBFF && i + 1 < s.Length then
                    let lo = int s.[i + 1]
                    if lo >= 0xDC00 && lo <= 0xDFFF then
                        i <- i + 1
                        0x10000 + ((c - 0xD800) <<< 10) + (lo - 0xDC00)
                    else 0xFFFD
                elif c >= 0xD800 && c <= 0xDFFF then 0xFFFD
                else c
            if cp < 0x80 then
                out.Add(byte cp)
            elif cp < 0x800 then
                out.Add(byte (0xC0 ||| (cp >>> 6)))
                out.Add(byte (0x80 ||| (cp &&& 0x3F)))
            elif cp < 0x10000 then
                out.Add(byte (0xE0 ||| (cp >>> 12)))
                out.Add(byte (0x80 ||| ((cp >>> 6) &&& 0x3F)))
                out.Add(byte (0x80 ||| (cp &&& 0x3F)))
            else
                out.Add(byte (0xF0 ||| (cp >>> 18)))
                out.Add(byte (0x80 ||| ((cp >>> 12) &&& 0x3F)))
                out.Add(byte (0x80 ||| ((cp >>> 6) &&& 0x3F)))
                out.Add(byte (0x80 ||| (cp &&& 0x3F)))
            i <- i + 1
        let arr = Array.zeroCreate<byte> out.Count
        for j = 0 to out.Count - 1 do arr.[j] <- out.[j]
        arr

let private decodeUtf8Strict (buf: byte[]) (off: int) (len: int) : Result<string, string> =
    if len <= 0 then Ok ""
    else
        let validator = TextEncoding.Utf8StreamValidator()
        if not (validator.ValidateFinal(ReadOnlySpan<byte>(buf, off, len))) then
            Error "Invalid UTF-8 sequence"
        else
            let chars = ResizeArray<char>(len)
            let mutable i = off
            let stop = off + len
            while i < stop do
                let b0 = int buf.[i]
                if b0 < 0x80 then
                    chars.Add(char b0)
                    i <- i + 1
                elif b0 < 0xE0 then
                    let cp = ((b0 &&& 0x1F) <<< 6) ||| (int buf.[i + 1] &&& 0x3F)
                    chars.Add(char cp)
                    i <- i + 2
                elif b0 < 0xF0 then
                    let cp = ((b0 &&& 0x0F) <<< 12) ||| ((int buf.[i + 1] &&& 0x3F) <<< 6) ||| (int buf.[i + 2] &&& 0x3F)
                    chars.Add(char cp)
                    i <- i + 3
                else
                    let cp =
                        ((b0 &&& 0x07) <<< 18)
                        ||| ((int buf.[i + 1] &&& 0x3F) <<< 12)
                        ||| ((int buf.[i + 2] &&& 0x3F) <<< 6)
                        ||| (int buf.[i + 3] &&& 0x3F)
                    let u = cp - 0x10000
                    chars.Add(char (0xD800 + (u >>> 10)))
                    chars.Add(char (0xDC00 + (u &&& 0x3FF)))
                    i <- i + 4
            let arr = Array.zeroCreate<char> chars.Count
            for j = 0 to chars.Count - 1 do arr.[j] <- chars.[j]
            Ok (String(arr))

let private intToStr (value: int) : string =
    if value = 0 then "0"
    elif value = Int32.MinValue then "-2147483648"
    else
        let neg = value < 0
        let mutable n = if neg then -value else value
        let buf = Array.zeroCreate<char> 16
        let mutable p = buf.Length
        while n > 0 do
            p <- p - 1
            buf.[p] <- char (int '0' + (n % 10))
            n <- n / 10
        if neg then
            p <- p - 1
            buf.[p] <- '-'
        let len = buf.Length - p
        let out = Array.zeroCreate<char> len
        for i = 0 to len - 1 do out.[i] <- buf.[p + i]
        String(out)

let private int64ToStr (value: int64) : string =
    if value = 0L then "0"
    elif value = Int64.MinValue then "-9223372036854775808"
    else
        let neg = value < 0L
        let mutable n = if neg then -value else value
        let buf = Array.zeroCreate<char> 24
        let mutable p = buf.Length
        while n > 0L do
            p <- p - 1
            buf.[p] <- char (int '0' + int (n % 10L))
            n <- n / 10L
        if neg then
            p <- p - 1
            buf.[p] <- '-'
        let len = buf.Length - p
        let out = Array.zeroCreate<char> len
        for i = 0 to len - 1 do out.[i] <- buf.[p + i]
        String(out)

let private parseInt64Ascii (s: string) : int64 option =
    let t = strTrim s
    if t.Length = 0 then None
    else
        let mutable acc = 0L
        let mutable i = 0
        let mutable ok = true
        while ok && i < t.Length do
            let c = t.[i]
            if c >= '0' && c <= '9' then
                let d = int64 (int c - int '0')
                if acc > (Int64.MaxValue - d) / 10L then ok <- false
                else acc <- acc * 10L + d
            else
                ok <- false
            i <- i + 1
        if ok then Some acc else None

type private GrowBuf(initialCap: int) =
    let mutable buf = Array.zeroCreate<byte> (max 64 initialCap)
    let mutable len = 0

    let ensure (extra: int) =
        let needed = len + extra
        if needed > buf.Length then
            let mutable cap = buf.Length
            while cap < needed do cap <- cap * 2
            let next = Array.zeroCreate<byte> cap
            if len > 0 then copyBytes buf 0 next 0 len
            buf <- next

    member _.Length = len

    member _.WriteByte(b: byte) =
        ensure 1
        buf.[len] <- b
        len <- len + 1

    member _.WriteBytes(src: byte[], off: int, count: int) =
        if count > 0 then
            ensure count
            copyBytes src off buf len count
            len <- len + count

    member _.WriteAscii(s: string) =
        if s.Length > 0 then
            ensure s.Length
            for i = 0 to s.Length - 1 do
                buf.[len + i] <- byte (int s.[i] &&& 0xFF)
            len <- len + s.Length

    member _.ToArray() : byte[] =
        sliceBytes buf 0 len

type ByteStream(initialCap: int) =
    let mutable buf = Array.zeroCreate<byte> (max 256 initialCap)
    let mutable readPos = 0
    let mutable writePos = 0

    let ensure (minBytes: int) =
        if buf.Length - writePos < minBytes then
            let live = writePos - readPos
            if readPos > 0 && buf.Length - live >= minBytes then
                if live > 0 then copyBytes buf readPos buf 0 live
                readPos <- 0
                writePos <- live
            else
                let mutable cap = buf.Length
                let needed = live + minBytes
                while cap < needed do cap <- cap * 2
                let next = Array.zeroCreate<byte> cap
                if live > 0 then copyBytes buf readPos next 0 live
                buf <- next
                readPos <- 0
                writePos <- live

    member _.Buffer = buf
    member _.ReadOffset = readPos
    member _.ReadableLength = writePos - readPos

    member _.Append(src: byte[], off: int, count: int) =
        if count > 0 then
            ensure count
            copyBytes src off buf writePos count
            writePos <- writePos + count

    member _.Consume(count: int) =
        let n = min count (writePos - readPos)
        readPos <- readPos + n
        if readPos = writePos then
            readPos <- 0
            writePos <- 0

    member _.ReadSpan() : ReadOnlySpan<byte> =
        ReadOnlySpan<byte>(buf, readPos, writePos - readPos)

    member _.TakeAll() : byte[] =
        let n = writePos - readPos
        let out = sliceBytes buf readPos n
        readPos <- 0
        writePos <- 0
        out

// ---------------------------------------------------------------------------
// Pure-F# SHA-1 + Base64 (for RFC 6455 Sec-WebSocket-Accept)
// ---------------------------------------------------------------------------

let private rotl32 (x: uint32) (n: int) : uint32 =
    (x <<< n) ||| (x >>> (32 - n))

let private sha1 (data: byte[]) : byte[] =
    let bitLen = uint64 data.Length * 8UL
    let padLen =
        let rem = (data.Length + 1 + 8) % 64
        if rem = 0 then data.Length + 1 + 8 else data.Length + 1 + 8 + (64 - rem)
    let msg = Array.zeroCreate<byte> padLen
    if data.Length > 0 then copyBytes data 0 msg 0 data.Length
    msg.[data.Length] <- 0x80uy
    for i = 0 to 7 do
        msg.[padLen - 1 - i] <- byte (bitLen >>> (i * 8))

    let mutable h0 = 0x67452301u
    let mutable h1 = 0xEFCDAB89u
    let mutable h2 = 0x98BADCFEu
    let mutable h3 = 0x10325476u
    let mutable h4 = 0xC3D2E1F0u
    let w = Array.zeroCreate<uint32> 80

    let mutable off = 0
    while off < padLen do
        for i = 0 to 15 do
            let j = off + i * 4
            w.[i] <-
                (uint32 msg.[j] <<< 24)
                ||| (uint32 msg.[j + 1] <<< 16)
                ||| (uint32 msg.[j + 2] <<< 8)
                ||| uint32 msg.[j + 3]
        for i = 16 to 79 do
            w.[i] <- rotl32 (w.[i - 3] ^^^ w.[i - 8] ^^^ w.[i - 14] ^^^ w.[i - 16]) 1

        let mutable a = h0
        let mutable b = h1
        let mutable c = h2
        let mutable d = h3
        let mutable e = h4

        for i = 0 to 79 do
            let struct (f, k) =
                if i < 20 then struct ((b &&& c) ||| ((~~~b) &&& d), 0x5A827999u)
                elif i < 40 then struct (b ^^^ c ^^^ d, 0x6ED9EBA1u)
                elif i < 60 then struct ((b &&& c) ||| (b &&& d) ||| (c &&& d), 0x8F1BBCDCu)
                else struct (b ^^^ c ^^^ d, 0xCA62C1D6u)
            let tmp = rotl32 a 5 + f + e + k + w.[i]
            e <- d
            d <- c
            c <- rotl32 b 30
            b <- a
            a <- tmp

        h0 <- h0 + a
        h1 <- h1 + b
        h2 <- h2 + c
        h3 <- h3 + d
        h4 <- h4 + e
        off <- off + 64

    let out = Array.zeroCreate<byte> 20
    let writeWord (idx: int) (v: uint32) =
        out.[idx] <- byte (v >>> 24)
        out.[idx + 1] <- byte (v >>> 16)
        out.[idx + 2] <- byte (v >>> 8)
        out.[idx + 3] <- byte v
    writeWord 0 h0
    writeWord 4 h1
    writeWord 8 h2
    writeWord 12 h3
    writeWord 16 h4
    out

let private base64Encode (data: byte[]) : string =
    let alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
    let n = data.Length
    let outLen = ((n + 2) / 3) * 4
    let chars = Array.zeroCreate<char> outLen
    let mutable i = 0
    let mutable o = 0
    while i < n do
        let b0 = int data.[i]
        let has1 = i + 1 < n
        let has2 = i + 2 < n
        let b1 = if has1 then int data.[i + 1] else 0
        let b2 = if has2 then int data.[i + 2] else 0
        let triple = (b0 <<< 16) ||| (b1 <<< 8) ||| b2
        chars.[o] <- alphabet.[(triple >>> 18) &&& 0x3F]
        chars.[o + 1] <- alphabet.[(triple >>> 12) &&& 0x3F]
        chars.[o + 2] <- if has1 then alphabet.[(triple >>> 6) &&& 0x3F] else '='
        chars.[o + 3] <- if has2 then alphabet.[triple &&& 0x3F] else '='
        i <- i + 3
        o <- o + 4
    String(chars)

let private computeWsAccept (secKey: string) : string =
    let combined = strToAsciiBytes (secKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")
    base64Encode (sha1 combined)

// ---------------------------------------------------------------------------
// Strict URL parsing & relative redirect resolution (http/https/ws/wss)
// ---------------------------------------------------------------------------

type ParsedUrl =
    { Scheme: string
      Host: string
      Port: int
      IsDefaultPort: bool
      PathAndQuery: string
      Authority: string }

let private formatUrl (u: ParsedUrl) : string =
    u.Scheme + "://" + u.Authority + u.PathAndQuery

let private isSameOrigin (a: ParsedUrl) (b: ParsedUrl) : bool =
    a.Scheme = b.Scheme && eqIgnoreCase a.Host b.Host && a.Port = b.Port

let private hasCtlOrSpace (s: string) : bool =
    let mutable bad = false
    let mutable i = 0
    while not bad && i < s.Length do
        let c = int s.[i]
        if c <= 0x20 || c >= 0x7F then bad <- true
        i <- i + 1
    bad

let private isValidHostChar (c: char) : bool =
    (c >= 'a' && c <= 'z')
    || (c >= 'A' && c <= 'Z')
    || (c >= '0' && c <= '9')
    || c = '-' || c = '.' || c = '_'

let private parseUrlWithSchemes (rawUrl: string) (allowWs: bool) : Result<ParsedUrl, string> =
    if rawUrl.Length = 0 || rawUrl.Length > 8192 then Error "Invalid URL length"
    elif hasCtlOrSpace rawUrl then Error "Invalid control or whitespace character in URL"
    else
        let hashPos = strIndexOf rawUrl '#' 0
        let noFrag = if hashPos >= 0 then strSlice rawUrl 0 hashPos else rawUrl
        let mutable scheme = ""
        let mutable rest = ""
        let mutable defaultPort = 0
        let mutable validScheme = true
        if strStartsWithIgnoreCase noFrag "http://" then
            scheme <- "http"
            rest <- strSlice noFrag 7 (noFrag.Length - 7)
            defaultPort <- 80
        elif strStartsWithIgnoreCase noFrag "https://" then
            scheme <- "https"
            rest <- strSlice noFrag 8 (noFrag.Length - 8)
            defaultPort <- 443
        elif allowWs && strStartsWithIgnoreCase noFrag "ws://" then
            scheme <- "http"
            rest <- strSlice noFrag 5 (noFrag.Length - 5)
            defaultPort <- 80
        elif allowWs && strStartsWithIgnoreCase noFrag "wss://" then
            scheme <- "https"
            rest <- strSlice noFrag 6 (noFrag.Length - 6)
            defaultPort <- 443
        else
            validScheme <- false

        if not validScheme then Error "Unsupported URL scheme"
        else
            // Split authority from path/query
            let mutable authEnd = rest.Length
            let mutable i = 0
            while i < rest.Length do
                let c = rest.[i]
                if c = '/' || c = '?' then
                    authEnd <- i
                    i <- rest.Length
                else
                    i <- i + 1
            let rawAuth = strSlice rest 0 authEnd
            let rawPath = strSlice rest authEnd (rest.Length - authEnd)
            let pathAndQuery =
                if rawPath.Length = 0 then "/"
                elif rawPath.[0] = '?' then "/" + rawPath
                else rawPath
            if rawAuth.Length = 0 then Error "Missing URL host"
            elif strIndexOf rawAuth '@' 0 >= 0 then Error "URL userinfo is not supported"
            elif rawAuth.[0] = '[' then Error "IPv6 literal URLs are not supported"
            else
                let colon = strIndexOf rawAuth ':' 0
                let host = if colon >= 0 then strSlice rawAuth 0 colon else rawAuth
                let portRes =
                    if colon < 0 then Ok defaultPort
                    else
                        let ps = strSlice rawAuth (colon + 1) (rawAuth.Length - colon - 1)
                        match parseInt64Ascii ps with
                        | Some p when p >= 1L && p <= 65535L -> Ok (int p)
                        | _ -> Error "Invalid URL port"
                match portRes with
                | Error e -> Error e
                | Ok port ->
                    if host.Length = 0 || host.Length > 253 then Error "Invalid URL host length"
                    else
                        let mutable hostOk = true
                        for j = 0 to host.Length - 1 do
                            if not (isValidHostChar host.[j]) then hostOk <- false
                        if not hostOk || host.[0] = '.' || host.[0] = '-' then Error "Invalid URL host"
                        else
                            let lowerHost = strToLower host
                            let isDefault = port = defaultPort
                            let authority = if isDefault then lowerHost else lowerHost + ":" + intToStr port
                            Ok { Scheme = scheme; Host = lowerHost; Port = port; IsDefaultPort = isDefault; PathAndQuery = pathAndQuery; Authority = authority }

let parseUrl (rawUrl: string) : Result<ParsedUrl, string> =
    parseUrlWithSchemes rawUrl false

let private removeDotSegments (path: string) : string =
    let segs = ResizeArray<string>()
    let mutable i = 0
    let n = path.Length
    let mutable trailingSlash = n > 0 && path.[n - 1] = '/'
    while i < n do
        while i < n && path.[i] = '/' do i <- i + 1
        if i < n then
            let mutable j = i
            while j < n && path.[j] <> '/' do j <- j + 1
            let seg = strSlice path i (j - i)
            if seg = "." then
                if j = n then trailingSlash <- true
            elif seg = ".." then
                if segs.Count > 0 then segs.RemoveAt(segs.Count - 1)
                if j = n then trailingSlash <- true
            else
                segs.Add seg
            i <- j
    if segs.Count = 0 then "/"
    else
        let mutable out = ""
        for k = 0 to segs.Count - 1 do
            out <- out + "/" + segs.[k]
        if trailingSlash then out + "/" else out

let resolveRedirectUrl (current: ParsedUrl) (location: string) : Result<ParsedUrl, string> =
    let loc = strTrim location
    if loc.Length = 0 || hasCtlOrSpace loc then Error "Invalid redirect Location"
    else
        let hashPos = strIndexOf loc '#' 0
        let noFrag = if hashPos >= 0 then strSlice loc 0 hashPos else loc
        if noFrag.Length = 0 then Ok current
        else
            let colon = strIndexOf noFrag ':' 0
            let slash = strIndexOf noFrag '/' 0
            let qmark = strIndexOf noFrag '?' 0
            let firstDelim =
                let a = if slash < 0 then noFrag.Length else slash
                let b = if qmark < 0 then noFrag.Length else qmark
                min a b
            if colon > 0 && colon < firstDelim then
                // Absolute URL with scheme — only http/https allowed
                parseUrlWithSchemes noFrag false
            elif noFrag.Length >= 2 && noFrag.[0] = '/' && noFrag.[1] = '/' then
                parseUrlWithSchemes (current.Scheme + ":" + noFrag) false
            elif noFrag.[0] = '/' then
                let q = strIndexOf noFrag '?' 0
                let p = if q >= 0 then strSlice noFrag 0 q else noFrag
                let qs = if q >= 0 then strSlice noFrag q (noFrag.Length - q) else ""
                Ok { current with PathAndQuery = removeDotSegments p + qs }
            elif noFrag.[0] = '?' then
                let cq = strIndexOf current.PathAndQuery '?' 0
                let basePath = if cq >= 0 then strSlice current.PathAndQuery 0 cq else current.PathAndQuery
                Ok { current with PathAndQuery = basePath + noFrag }
            else
                let cq = strIndexOf current.PathAndQuery '?' 0
                let curPath = if cq >= 0 then strSlice current.PathAndQuery 0 cq else current.PathAndQuery
                let mutable lastSlash = -1
                for k = 0 to curPath.Length - 1 do
                    if curPath.[k] = '/' then lastSlash <- k
                let dir = if lastSlash >= 0 then strSlice curPath 0 (lastSlash + 1) else "/"
                let q = strIndexOf noFrag '?' 0
                let relPath = if q >= 0 then strSlice noFrag 0 q else noFrag
                let qs = if q >= 0 then strSlice noFrag q (noFrag.Length - q) else ""
                Ok { current with PathAndQuery = removeDotSegments (dir + relPath) + qs }

// ---------------------------------------------------------------------------
// Strict HTTP/1.x response head parser & header helpers (RFC 9112)
// ---------------------------------------------------------------------------

let private maxHeaderBytes = 65536
let private maxHeaderCount = 128

let private isTokenChar (b: byte) : bool =
    (b >= 0x30uy && b <= 0x39uy)
    || (b >= 0x41uy && b <= 0x5Auy)
    || (b >= 0x61uy && b <= 0x7Auy)
    || b = byte '!' || b = byte '#' || b = byte '$' || b = byte '%' || b = byte '&'
    || b = byte '\'' || b = byte '*' || b = byte '+' || b = byte '-' || b = byte '.'
    || b = byte '^' || b = byte '_' || b = byte '`' || b = byte '|' || b = byte '~'

let private isValidHeaderAscii (s: string) (allowTab: bool) : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < s.Length do
        let c = int s.[i]
        if c > 0x7F || c = 0x7F || (c < 0x20 && not (allowTab && c = 0x09)) then
            ok <- false
        i <- i + 1
    ok

let private findHeaderEnd (buf: byte[]) (off: int) (len: int) : struct (int * bool) =
    let limit = min len maxHeaderBytes
    let mutable i = 0
    let mutable found = -1
    let mutable bareLf = false
    while found < 0 && not bareLf && i < limit do
        if buf.[off + i] = 0x0Auy && (i = 0 || buf.[off + i - 1] <> 0x0Duy) then
            bareLf <- true
        elif i + 3 < limit
             && buf.[off + i] = 0x0Duy && buf.[off + i + 1] = 0x0Auy
             && buf.[off + i + 2] = 0x0Duy && buf.[off + i + 3] = 0x0Auy then
            found <- i + 4
        else
            i <- i + 1
    if bareLf then struct (-2, false)
    elif found >= 0 then struct (found, false)
    elif len >= maxHeaderBytes then struct (-1, true)
    else struct (-1, false)

let private findCrlf (buf: byte[]) (start: int) (stop: int) : int =
    let mutable i = start
    let mutable found = -1
    while found < 0 && i + 1 < stop do
        if buf.[i] = 0x0Duy && buf.[i + 1] = 0x0Auy then found <- i
        elif buf.[i] = 0x0Auy then found <- -2
        else i <- i + 1
    found

type private ParsedHead =
    { Status: int
      Reason: string
      VersionMinor: int
      Headers: (string * string) list }

type private HeadResult =
    | HeadNeedMore
    | HeadComplete of ParsedHead
    | HeadError of string

let private tryParseResponseHead (rx: ByteStream) : HeadResult =
    let len = rx.ReadableLength
    if len < 4 then HeadNeedMore
    else
        let buf = rx.Buffer
        let off = rx.ReadOffset
        let struct (headEnd, overflow) = findHeaderEnd buf off len
        if headEnd = -2 then HeadError "Bare LF in HTTP response headers"
        elif overflow then HeadError "HTTP response header block exceeds maximum size"
        elif headEnd < 0 then HeadNeedMore
        else
            let lineStop = off + headEnd
            let lineEnd = findCrlf buf off lineStop
            if lineEnd < 0 || lineEnd - off < 12 then HeadError "Malformed HTTP status line"
            elif buf.[off] <> byte 'H' || buf.[off + 1] <> byte 'T' || buf.[off + 2] <> byte 'T' || buf.[off + 3] <> byte 'P'
                 || buf.[off + 4] <> byte '/' || buf.[off + 5] <> byte '1' || buf.[off + 6] <> byte '.'
                 || (buf.[off + 7] <> byte '0' && buf.[off + 7] <> byte '1')
                 || buf.[off + 8] <> byte ' ' then
                HeadError "Unsupported HTTP version in response"
            elif buf.[off + 9] < byte '0' || buf.[off + 9] > byte '9'
                 || buf.[off + 10] < byte '0' || buf.[off + 10] > byte '9'
                 || buf.[off + 11] < byte '0' || buf.[off + 11] > byte '9'
                 || (lineEnd - off > 12 && buf.[off + 12] <> byte ' ') then
                HeadError "Malformed HTTP status code"
            else
                let minor = int (buf.[off + 7] - byte '0')
                let status =
                    int (buf.[off + 9] - byte '0') * 100
                    + int (buf.[off + 10] - byte '0') * 10
                    + int (buf.[off + 11] - byte '0')
                let reasonStart = if lineEnd - off > 12 then off + 13 else off + 12
                let reason = bytesToAscii buf reasonStart (max 0 (lineEnd - reasonStart))
                let headers = ResizeArray<string * string>()
                let mutable pos = lineEnd + 2
                let mutable err : string option = None
                while err.IsNone && pos < lineStop - 2 do
                    let nl = findCrlf buf pos lineStop
                    if nl < 0 then err <- Some "Malformed header line terminator"
                    elif nl = pos then pos <- lineStop
                    elif buf.[pos] = 0x20uy || buf.[pos] = 0x09uy then
                        err <- Some "Obsolete header line folding is not allowed"
                    else
                        let mutable colon = -1
                        let mutable j = pos
                        while colon < 0 && j < nl do
                            let b = buf.[j]
                            if b = byte ':' then colon <- j
                            elif not (isTokenChar b) then
                                err <- Some "Invalid character in header field name"
                                colon <- -2
                            else j <- j + 1
                        if err.IsNone then
                            if colon <= pos then err <- Some "Empty or missing header field name"
                            elif headers.Count >= maxHeaderCount then err <- Some "Too many HTTP response headers"
                            else
                                let mutable vs = colon + 1
                                let mutable ve = nl
                                while vs < ve && (buf.[vs] = 0x20uy || buf.[vs] = 0x09uy) do vs <- vs + 1
                                while ve > vs && (buf.[ve - 1] = 0x20uy || buf.[ve - 1] = 0x09uy) do ve <- ve - 1
                                for k = vs to ve - 1 do
                                    let b = buf.[k]
                                    if b = 0x00uy || b = 0x0Duy || b = 0x0Auy then
                                        err <- Some "Control character in header value"
                                if err.IsNone then
                                    let name = bytesToAscii buf pos (colon - pos)
                                    let value = bytesToAscii buf vs (ve - vs)
                                    headers.Add(name, value)
                                    pos <- nl + 2
                match err with
                | Some e -> HeadError e
                | None ->
                    rx.Consume headEnd
                    let pairs = [ for k in 0 .. headers.Count - 1 -> headers.[k] ]
                    HeadComplete { Status = status; Reason = reason; VersionMinor = minor; Headers = pairs }

let private findHeader (headers: (string * string) list) (name: string) : string option =
    let rec loop xs =
        match xs with
        | [] -> None
        | (k, v) :: rest -> if eqIgnoreCase k name then Some v else loop rest
    loop headers

let private hasHeader (headers: (string * string) list) (name: string) : bool =
    (findHeader headers name).IsSome

let private hasTokenIgnoreCase (headers: (string * string) list) (name: string) (token: string) : bool =
    let mutable found = false
    for (k, v) in headers do
        if not found && eqIgnoreCase k name then
            let mutable i = 0
            while not found && i <= v.Length do
                let comma = strIndexOf v ',' i
                let stop = if comma < 0 then v.Length else comma
                let part = strTrim (strSlice v i (stop - i))
                if eqIgnoreCase part token then found <- true
                i <- if comma < 0 then v.Length + 1 else comma + 1
    found

type private ResponseFraming =
    | NoBody
    | EmptyBody
    | FixedBody of int64
    | ChunkedBody
    | CloseBody

let private classifyResponse (methodUpper: string) (head: ParsedHead) : Result<ResponseFraming, string> =
    let hasTe = hasHeader head.Headers "Transfer-Encoding"
    let isChunked = hasTokenIgnoreCase head.Headers "Transfer-Encoding" "chunked"
    let mutable clCount = 0
    let mutable clValue = -1L
    let mutable clErr : string option = None
    for (k, v) in head.Headers do
        if clErr.IsNone && eqIgnoreCase k "Content-Length" then
            match parseInt64Ascii v with
            | None -> clErr <- Some "Invalid Content-Length header"
            | Some n ->
                if clCount = 0 then clValue <- n
                elif n <> clValue then clErr <- Some "Conflicting duplicate Content-Length headers"
                clCount <- clCount + 1
    match clErr with
    | Some e -> Error e
    | None ->
        if hasTe && clCount > 0 then Error "Response contains both Transfer-Encoding and Content-Length"
        elif hasTe && not isChunked then Error "Unsupported Transfer-Encoding in response"
        elif methodUpper = "HEAD" || (head.Status >= 100 && head.Status < 200) || head.Status = 204 || head.Status = 304 then
            Ok NoBody
        elif isChunked then Ok ChunkedBody
        elif clCount > 0 then
            if clValue = 0L then Ok EmptyBody else Ok (FixedBody clValue)
        else Ok CloseBody

let private writeAll (t: Transport) (data: byte[]) : Result<unit, string> =
    let mutable off = 0
    let mutable err : string option = None
    while err.IsNone && off < data.Length do
        match t.Send data off (data.Length - off) with
        | Ok n when n > 0 -> off <- off + n
        | Ok _ -> err <- Some "Transport send returned 0 bytes"
        | Error e -> err <- Some e
    match err with
    | Some e -> Error e
    | None -> Ok ()

let private recvInto (t: Transport) (rx: ByteStream) (scratch: byte[]) : Result<int, string> =
    match t.Recv scratch 0 scratch.Length with
    | Ok n when n > 0 ->
        rx.Append(scratch, 0, n)
        Ok n
    | Ok _ -> Ok 0
    | Error e -> Error e

let private readHead (t: Transport) (rx: ByteStream) (scratch: byte[]) : Result<ParsedHead, string> =
    let mutable result : Result<ParsedHead, string> option = None
    while result.IsNone do
        match tryParseResponseHead rx with
        | HeadComplete h -> result <- Some (Ok h)
        | HeadError e -> result <- Some (Error e)
        | HeadNeedMore ->
            match recvInto t rx scratch with
            | Error e -> result <- Some (Error e)
            | Ok 0 -> result <- Some (Error "Connection closed before HTTP response headers completed")
            | Ok _ -> ()
    result.Value

let private serializeRequest (methodUpper: string) (url: ParsedUrl) (headers: (string * string) list) (body: byte[] option) : Result<byte[], string> =
    if methodUpper.Length = 0 || not (isValidHeaderAscii methodUpper false) then Error "Invalid HTTP method"
    elif not (isValidHeaderAscii url.PathAndQuery false) then Error "Invalid HTTP request target"
    else
        let out = GrowBuf(512)
        out.WriteAscii methodUpper
        out.WriteAscii " "
        out.WriteAscii url.PathAndQuery
        out.WriteAscii " HTTP/1.1\r\n"
        let mutable err : string option = None
        let writeHdr (k: string) (v: string) =
            if err.IsNone then
                if k.Length = 0 || not (isValidHeaderAscii k false) then err <- Some "Invalid header name"
                elif not (isValidHeaderAscii v true) then err <- Some "Invalid header value"
                else
                    out.WriteAscii k
                    out.WriteAscii ": "
                    out.WriteAscii v
                    out.WriteAscii "\r\n"
        if not (hasHeader headers "Host") then writeHdr "Host" url.Authority
        if not (hasHeader headers "Accept-Encoding") then writeHdr "Accept-Encoding" "gzip, deflate, br"
        if not (hasHeader headers "Connection") then writeHdr "Connection" "close"
        for (k, v) in headers do writeHdr k v
        match body with
        | Some b ->
            if not (hasHeader headers "Content-Length") && not (hasHeader headers "Transfer-Encoding") then
                writeHdr "Content-Length" (intToStr b.Length)
        | None -> ()
        match err with
        | Some e -> Error e
        | None ->
            out.WriteAscii "\r\n"
            match body with
            | Some b when b.Length > 0 -> out.WriteBytes(b, 0, b.Length)
            | _ -> ()
            Ok (out.ToArray())

let private readBodyBytes (t: Transport) (rx: ByteStream) (scratch: byte[]) (framing: ResponseFraming) (maxWireBytes: int) : Result<byte[], string> =
    match framing with
    | NoBody | EmptyBody -> Ok Array.empty<byte>
    | FixedBody expected ->
        if expected < 0L || expected > int64 maxWireBytes then
            Error "Response body exceeds MaxResponseBytes"
        else
            let target = int expected
            let out = GrowBuf(min target 16384)
            let mutable err : string option = None
            while err.IsNone && out.Length < target do
                let avail = rx.ReadableLength
                if avail > 0 then
                    let take = min avail (target - out.Length)
                    out.WriteBytes(rx.Buffer, rx.ReadOffset, take)
                    rx.Consume take
                else
                    match recvInto t rx scratch with
                    | Error e -> err <- Some e
                    | Ok 0 -> err <- Some "Truncated HTTP response body"
                    | Ok _ -> ()
            match err with
            | Some e -> Error e
            | None -> Ok (out.ToArray())
    | CloseBody ->
        let out = GrowBuf(4096)
        let mutable done_ = false
        let mutable err : string option = None
        while not done_ && err.IsNone do
            let avail = rx.ReadableLength
            if avail > 0 then
                if out.Length + avail > maxWireBytes then
                    err <- Some "Response body exceeds MaxResponseBytes"
                else
                    out.WriteBytes(rx.Buffer, rx.ReadOffset, avail)
                    rx.Consume avail
            else
                match recvInto t rx scratch with
                | Error e -> err <- Some e
                | Ok 0 -> done_ <- true
                | Ok _ -> ()
        match err with
        | Some e -> Error e
        | None -> Ok (out.ToArray())
    | ChunkedBody ->
        let decoder = ChunkedDecoder()
        let out = GrowBuf(4096)
        let mutable done_ = false
        let mutable err : string option = None
        while not done_ && err.IsNone do
            let step = decoder.Step(rx.ReadSpan())
            match step with
            | ChunkData(relOff, chunkLen, consumed) ->
                if out.Length + chunkLen > maxWireBytes then
                    err <- Some "Response body exceeds MaxResponseBytes"
                else
                    out.WriteBytes(rx.Buffer, rx.ReadOffset + relOff, chunkLen)
                    rx.Consume consumed
            | EndOfBody consumed ->
                rx.Consume consumed
                done_ <- true
            | ChunkError msg ->
                err <- Some msg
            | NeedMoreBytes consumed ->
                if consumed > 0 then rx.Consume consumed
                match recvInto t rx scratch with
                | Error e -> err <- Some e
                | Ok 0 -> err <- Some "Truncated chunked HTTP response body"
                | Ok _ -> ()
        match err with
        | Some e -> Error e
        | None -> Ok (out.ToArray())

// ---------------------------------------------------------------------------
// Streaming decompression via Rbt.Stdlib.Compression (bounded by MaxResponseBytes)
// ---------------------------------------------------------------------------

let private runDecoder
    (step: byte[] -> int -> int -> byte[] -> int -> int -> struct (DecodeStatus * int * int))
    (lastError: unit -> string)
    (input: byte[])
    (maxOut: int)
    : Result<byte[], string> =
    if maxOut < 0 then Error "Negative MaxResponseBytes"
    else
        let out = GrowBuf(min 4096 (max 64 maxOut))
        let outChunk = Array.zeroCreate<byte> 16384
        let mutable inOff = 0
        let mutable finished = false
        let mutable err : string option = None
        let mutable stalls = 0
        while not finished && err.IsNone do
            let inRem = input.Length - inOff
            let struct (status, consumed, written) = step input inOff inRem outChunk 0 outChunk.Length
            if written > 0 then
                if out.Length + written > maxOut then
                    err <- Some "Decompressed response exceeds MaxResponseBytes"
                else
                    out.WriteBytes(outChunk, 0, written)
            inOff <- inOff + consumed
            if err.IsNone then
                match status with
                | Done -> finished <- true
                | InvalidData ->
                    let msg = lastError ()
                    err <- Some (if msg.Length > 0 then msg else "Corrupt compressed response body")
                | DestinationTooSmall ->
                    if consumed = 0 && written = 0 then
                        stalls <- stalls + 1
                        if stalls > 8 then err <- Some "Decompressor made no progress"
                    else stalls <- 0
                | NeedMoreData ->
                    if inRem = 0 then
                        err <- Some "Truncated compressed response body"
                    elif consumed = 0 && written = 0 then
                        stalls <- stalls + 1
                        if stalls > 8 then err <- Some "Decompressor stalled on input"
                    else stalls <- 0
        match err with
        | Some e -> Error e
        | None -> Ok (out.ToArray())

let private decompressSingle (enc: string) (data: byte[]) (maxOut: int) : Result<byte[], string> =
    let name = strToLower (strTrim enc)
    if name = "" || name = "identity" then
        if data.Length > maxOut then Error "Response body exceeds MaxResponseBytes"
        else Ok data
    elif name = "gzip" || name = "x-gzip" then
        let d = GzipDecoder(maxOut)
        runDecoder (fun i io il o oo ol -> d.Decompress(i, io, il, o, oo, ol)) (fun () -> d.LastError) data maxOut
    elif name = "deflate" then
        let zd = ZlibDecoder(maxOut)
        match runDecoder (fun i io il o oo ol -> zd.Decompress(i, io, il, o, oo, ol)) (fun () -> zd.LastError) data maxOut with
        | Ok res -> Ok res
        | Error _ when zd.TotalOutput = 0 ->
            let dd = DeflateDecoder(maxOut)
            runDecoder (fun i io il o oo ol -> dd.Decompress(i, io, il, o, oo, ol)) (fun () -> dd.LastError) data maxOut
        | Error e -> Error e
    elif name = "br" then
        let d = BrotliDecoder(maxOut)
        runDecoder (fun i io il o oo ol -> d.Decompress(i, io, il, o, oo, ol)) (fun () -> d.LastError) data maxOut
    else
        Error ("Unsupported Content-Encoding: " + name)

let private parseEncodings (headers: (string * string) list) : string list =
    let out = ResizeArray<string>()
    for (k, v) in headers do
        if eqIgnoreCase k "Content-Encoding" then
            let mutable i = 0
            while i <= v.Length do
                let comma = strIndexOf v ',' i
                let stop = if comma < 0 then v.Length else comma
                let part = strTrim (strSlice v i (stop - i))
                if part.Length > 0 && not (eqIgnoreCase part "identity") then
                    out.Add(strToLower part)
                i <- if comma < 0 then v.Length + 1 else comma + 1
    [ for k = out.Count - 1 downto 0 do yield out.[k] ]

let private decompressBody (headers: (string * string) list) (raw: byte[]) (maxOut: int) : Result<byte[], string> =
    let encs = parseEncodings headers
    if List.isEmpty encs then
        if raw.Length > maxOut then Error "Response body exceeds MaxResponseBytes"
        else Ok raw
    else
        let rec apply (cur: byte[]) (rem: string list) =
            match rem with
            | [] -> Ok cur
            | e :: rest ->
                match decompressSingle e cur maxOut with
                | Ok next -> apply next rest
                | Error err -> Error err
        apply raw encs

// ---------------------------------------------------------------------------
// HTTP/1.1 client with strict redirects
// ---------------------------------------------------------------------------

let private isRedirectStatus (status: int) : bool =
    status = 301 || status = 302 || status = 303 || status = 307 || status = 308

let private stripHeadersForRedirect (headers: (string * string) list) (crossOrigin: bool) (dropBody: bool) : (string * string) list =
    headers
    |> List.filter (fun (k, _) ->
        if eqIgnoreCase k "Host" then false
        elif crossOrigin && (eqIgnoreCase k "Authorization" || eqIgnoreCase k "Proxy-Authorization" || eqIgnoreCase k "Cookie") then false
        elif dropBody && (eqIgnoreCase k "Content-Type" || eqIgnoreCase k "Content-Length" || eqIgnoreCase k "Transfer-Encoding") then false
        else true)

let fetchWith (connector: Connector) (req: Request) : Result<Response, string> =
    if req.MaxResponseBytes < 0 then Error "Negative MaxResponseBytes"
    elif req.MaxRedirects < 0 then Error "Negative MaxRedirects"
    else
        match parseUrl req.Url with
        | Error e -> Error e
        | Ok startUrl ->
            let mutable curUrl = startUrl
            let mutable curMethod = strToUpper (strTrim req.Method)
            if curMethod.Length = 0 then curMethod <- "GET"
            let mutable curHeaders = req.Headers
            let mutable curBody = req.Body
            let mutable redirects = 0
            let mutable result : Result<Response, string> option = None
            let scratch = Array.zeroCreate<byte> 16384

            while result.IsNone do
                match connector curUrl.Host curUrl.Port (curUrl.Scheme = "https") req.TimeoutMs with
                | Error e -> result <- Some (Error e)
                | Ok transport ->
                    let outcome =
                        try
                            match serializeRequest curMethod curUrl curHeaders curBody with
                            | Error e -> Error e
                            | Ok wireReq ->
                                match writeAll transport wireReq with
                                | Error e -> Error e
                                | Ok () ->
                                    let rx = ByteStream(8192)
                                    let mutable headRes = readHead transport rx scratch
                                    let mutable interimCount = 0
                                    while (match headRes with
                                           | Ok h when h.Status >= 100 && h.Status < 200 && h.Status <> 101 && interimCount < 4 -> true
                                           | _ -> false) do
                                        interimCount <- interimCount + 1
                                        headRes <- readHead transport rx scratch
                                    match headRes with
                                    | Error e -> Error e
                                    | Ok head ->
                                        match classifyResponse curMethod head with
                                        | Error e -> Error e
                                        | Ok framing ->
                                            if isRedirectStatus head.Status && (findHeader head.Headers "Location").IsSome then
                                                Ok (Choice1Of2 head)
                                            else
                                                let hasEnc = not (List.isEmpty (parseEncodings head.Headers))
                                                let maxWire =
                                                    if hasEnc then
                                                        let cap = req.MaxResponseBytes + 65536
                                                        if cap < req.MaxResponseBytes then Int32.MaxValue else max cap req.MaxResponseBytes
                                                    else req.MaxResponseBytes
                                                match readBodyBytes transport rx scratch framing maxWire with
                                                | Error e -> Error e
                                                | Ok rawBody ->
                                                    match decompressBody head.Headers rawBody req.MaxResponseBytes with
                                                    | Error e -> Error e
                                                    | Ok body ->
                                                        Ok (Choice2Of2 { Status = head.Status; Reason = head.Reason; FinalUrl = formatUrl curUrl; Headers = head.Headers; Body = body })
                        finally
                            transport.Close ()

                    match outcome with
                    | Error e -> result <- Some (Error e)
                    | Ok (Choice2Of2 resp) -> result <- Some (Ok resp)
                    | Ok (Choice1Of2 head) ->
                        if redirects >= req.MaxRedirects then
                            result <- Some (Error "Too many redirects")
                        else
                            let loc = Option.defaultValue "" (findHeader head.Headers "Location")
                            match resolveRedirectUrl curUrl loc with
                            | Error e -> result <- Some (Error e)
                            | Ok nextUrl ->
                                let crossOrigin = not (isSameOrigin curUrl nextUrl)
                                let toGet = (head.Status = 303 && curMethod <> "HEAD") || ((head.Status = 301 || head.Status = 302) && curMethod = "POST")
                                if toGet then
                                    curMethod <- "GET"
                                    curBody <- None
                                curHeaders <- stripHeadersForRedirect curHeaders crossOrigin toGet
                                curUrl <- nextUrl
                                redirects <- redirects + 1
            result.Value

// ---------------------------------------------------------------------------
// RFC 6455 WebSocket client
// ---------------------------------------------------------------------------

type WsClient =
    { Transport: Transport
      RxBuf: ByteStream
      Scratch: byte[]
      RandBytes: int -> byte[]
      NegotiatedProtocol: string option
      mutable Closed: bool }

let private encodeWsFrame (rawOpcode: byte) (fin: bool) (maskKey: byte[]) (payload: byte[]) (off: int) (len: int) : byte[] =
    let masked = maskKey.Length = 4
    let hdrSize = WebSocketCore.frameHeaderSize len masked
    let out = Array.zeroCreate<byte> (hdrSize + len)
    out.[0] <- (if fin then 0x80uy else 0x00uy) ||| (rawOpcode &&& 0x0Fuy)
    let maskBit = if masked then 0x80uy else 0x00uy
    let mutable p = 1
    if len < 126 then
        out.[p] <- maskBit ||| byte len
        p <- p + 1
    elif len <= 65535 then
        out.[p] <- maskBit ||| 126uy
        out.[p + 1] <- byte (len >>> 8)
        out.[p + 2] <- byte len
        p <- p + 3
    else
        out.[p] <- maskBit ||| 127uy
        let ulen = uint64 len
        for k = 0 to 7 do
            out.[p + 1 + k] <- byte (ulen >>> (8 * (7 - k)))
        p <- p + 9
    if masked then
        out.[p] <- maskKey.[0]
        out.[p + 1] <- maskKey.[1]
        out.[p + 2] <- maskKey.[2]
        out.[p + 3] <- maskKey.[3]
        p <- p + 4
        for i = 0 to len - 1 do
            out.[p + i] <- payload.[off + i] ^^^ maskKey.[i &&& 3]
    elif len > 0 then
        copyBytes payload off out p len
    out

let private buildClosePayload (code: uint16) (reason: string) : byte[] =
    let rb = encodeUtf8 reason
    let rlen = min 123 rb.Length
    let out = Array.zeroCreate<byte> (2 + rlen)
    out.[0] <- byte (code >>> 8)
    out.[1] <- byte code
    if rlen > 0 then copyBytes rb 0 out 2 rlen
    out

let private parseClosePayload (buf: byte[]) (off: int) (len: int) : Result<uint16 * string, string> =
    if len = 1 then Error "Invalid 1-byte WebSocket close payload"
    elif len = 0 then Ok (1005us, "")
    else
        let code = (uint16 buf.[off] <<< 8) ||| uint16 buf.[off + 1]
        if len = 2 then Ok (code, "")
        else
            match decodeUtf8Strict buf (off + 2) (len - 2) with
            | Ok reason -> Ok (code, reason)
            | Error e -> Error e

let private serializeWsUpgrade (url: ParsedUrl) (secKey: string) (subprotocols: string list) (extraHeaders: (string * string) list) : Result<string list * byte[], string> =
    let cleanProtos = subprotocols |> List.map strTrim |> List.filter (fun s -> s.Length > 0)
    if not (isValidHeaderAscii url.PathAndQuery false) then Error "Invalid WebSocket request target"
    else
        let out = GrowBuf(512)
        out.WriteAscii "GET "
        out.WriteAscii url.PathAndQuery
        out.WriteAscii " HTTP/1.1\r\n"
        let mutable err : string option = None
        let writeHdr (k: string) (v: string) =
            if err.IsNone then
                if k.Length = 0 || not (isValidHeaderAscii k false) then err <- Some "Invalid header name"
                elif not (isValidHeaderAscii v true) then err <- Some "Invalid header value"
                else
                    out.WriteAscii k
                    out.WriteAscii ": "
                    out.WriteAscii v
                    out.WriteAscii "\r\n"
        writeHdr "Host" url.Authority
        writeHdr "Upgrade" "websocket"
        writeHdr "Connection" "Upgrade"
        writeHdr "Sec-WebSocket-Key" secKey
        writeHdr "Sec-WebSocket-Version" "13"
        if not (List.isEmpty cleanProtos) then
            let mutable joined = ""
            let mutable first = true
            for p in cleanProtos do
                if first then joined <- p; first <- false
                else joined <- joined + ", " + p
            writeHdr "Sec-WebSocket-Protocol" joined
        for (k, v) in extraHeaders do writeHdr k v
        match err with
        | Some e -> Error e
        | None ->
            out.WriteAscii "\r\n"
            Ok (cleanProtos, out.ToArray())

let private validateWsUpgrade (head: ParsedHead) (expectedAccept: string) (requestedProtos: string list) : Result<string option, string> =
    if head.Status <> 101 then
        Error ("WebSocket upgrade rejected: HTTP " + intToStr head.Status)
    elif not (hasTokenIgnoreCase head.Headers "Upgrade" "websocket")
         || not (hasTokenIgnoreCase head.Headers "Connection" "upgrade") then
        Error "WebSocket upgrade response missing Upgrade/Connection headers"
    else
        match findHeader head.Headers "Sec-WebSocket-Accept" with
        | Some acc when acc = expectedAccept ->
            match findHeader head.Headers "Sec-WebSocket-Protocol" with
            | Some p when not (requestedProtos |> List.exists (fun r -> r = p)) ->
                Error "Server negotiated unrequested WebSocket subprotocol"
            | neg -> Ok neg
        | _ -> Error "WebSocket Sec-WebSocket-Accept mismatch"

let wsConnectWithRng
    (connector: Connector)
    (randBytes: int -> byte[])
    (url: string)
    (extraHeaders: (string * string) list)
    (subprotocols: string list)
    (timeoutMs: int)
    : Result<WsClient, string> =
    match parseUrlWithSchemes url true with
    | Error e -> Error e
    | Ok target ->
        let nonce = randBytes 16
        if nonce.Length <> 16 then Error "WebSocket RNG must return 16 bytes"
        else
            let secKey = base64Encode nonce
            let expectedAccept = computeWsAccept secKey
            match serializeWsUpgrade target secKey subprotocols extraHeaders with
            | Error e -> Error e
            | Ok (cleanProtos, wireReq) ->
                match connector target.Host target.Port (target.Scheme = "https") timeoutMs with
                | Error e -> Error e
                | Ok transport ->
                    let rx = ByteStream(8192)
                    let scratch = Array.zeroCreate<byte> 16384
                    let res =
                        match writeAll transport wireReq with
                        | Error e -> Error e
                        | Ok () ->
                            match readHead transport rx scratch with
                            | Error e -> Error e
                            | Ok head ->
                                match validateWsUpgrade head expectedAccept cleanProtos with
                                | Error e -> Error e
                                | Ok neg ->
                                    Ok { Transport = transport; RxBuf = rx; Scratch = scratch; RandBytes = randBytes; NegotiatedProtocol = neg; Closed = false }
                    match res with
                    | Ok client -> Ok client
                    | Error e ->
                        transport.Close ()
                        Error e

let wsSend (ws: WsClient) (msg: WsMessage) : Result<unit, string> =
    if ws.Closed then Error "WebSocket is closed"
    else
        let mask = ws.RandBytes 4
        if mask.Length <> 4 then Error "WebSocket RNG must return 4 bytes"
        else
            let frameRes =
                match msg with
                | WsText text ->
                    let payload = encodeUtf8 text
                    Ok (encodeWsFrame 0x1uy true mask payload 0 payload.Length)
                | WsBinary data ->
                    Ok (encodeWsFrame 0x2uy true mask data 0 data.Length)
                | WsPing data ->
                    if data.Length > 125 then Error "WebSocket ping payload exceeds 125 bytes"
                    else Ok (encodeWsFrame 0x9uy true mask data 0 data.Length)
                | WsPong data ->
                    if data.Length > 125 then Error "WebSocket pong payload exceeds 125 bytes"
                    else Ok (encodeWsFrame 0xAuy true mask data 0 data.Length)
                | WsClose(code, reason) ->
                    let payload = buildClosePayload code reason
                    Ok (encodeWsFrame 0x8uy true mask payload 0 payload.Length)
            match frameRes with
            | Error e -> Error e
            | Ok frame ->
                match writeAll ws.Transport frame with
                | Error e -> Error e
                | Ok () ->
                    match msg with
                    | WsClose _ -> ws.Closed <- true
                    | _ -> ()
                    Ok ()

let wsRecv (ws: WsClient) : Result<WsMessage, string> =
    let maxFrameBytes = 16777216
    let mutable fragOpcode : byte = 0uy
    let mutable fragActive = false
    let fragBuf = GrowBuf(256)
    let mutable result : Result<WsMessage, string> option = None

    while result.IsNone do
        match WebSocketCore.tryPeekFrameHeader (ws.RxBuf.ReadSpan()) true with
        | HeaderError msg -> result <- Some (Error msg)
        | NeedMoreHeader ->
            match recvInto ws.Transport ws.RxBuf ws.Scratch with
            | Error e -> result <- Some (Error e)
            | Ok 0 -> result <- Some (Error "WebSocket connection closed unexpectedly")
            | Ok _ -> ()
        | HeaderOk hdr ->
            if hdr.PayloadLength > uint64 maxFrameBytes then
                result <- Some (Error "WebSocket frame exceeds maximum size")
            else
                let plen = int hdr.PayloadLength
                let totalNeed = hdr.HeaderLength + plen
                let isControl = (hdr.Opcode &&& 0x08uy) <> 0uy
                if isControl && (not hdr.Fin || plen > 125) then
                    result <- Some (Error "Invalid WebSocket control frame")
                else
                    let mutable haveAll = ws.RxBuf.ReadableLength >= totalNeed
                    while not haveAll && result.IsNone do
                        match recvInto ws.Transport ws.RxBuf ws.Scratch with
                        | Error e -> result <- Some (Error e)
                        | Ok 0 -> result <- Some (Error "WebSocket frame truncated")
                        | Ok _ -> haveAll <- ws.RxBuf.ReadableLength >= totalNeed
                    if result.IsNone then
                        let payOff = ws.RxBuf.ReadOffset + hdr.HeaderLength
                        let buf = ws.RxBuf.Buffer
                        if hdr.Opcode = 0x8uy then
                            match parseClosePayload buf payOff plen with
                            | Error e -> result <- Some (Error e)
                            | Ok (code, reason) ->
                                ws.RxBuf.Consume totalNeed
                                ws.Closed <- true
                                result <- Some (Ok (WsClose(code, reason)))
                        elif hdr.Opcode = 0x9uy then
                            let data = sliceBytes buf payOff plen
                            ws.RxBuf.Consume totalNeed
                            result <- Some (Ok (WsPing data))
                        elif hdr.Opcode = 0xAuy then
                            let data = sliceBytes buf payOff plen
                            ws.RxBuf.Consume totalNeed
                            result <- Some (Ok (WsPong data))
                        elif hdr.Opcode = 0x1uy || hdr.Opcode = 0x2uy then
                            if fragActive then
                                result <- Some (Error "Unexpected new data frame during fragmented message")
                            elif hdr.Fin then
                                let res =
                                    if hdr.Opcode = 0x1uy then
                                        match decodeUtf8Strict buf payOff plen with
                                        | Ok text -> Ok (WsText text)
                                        | Error e -> Error e
                                    else
                                        Ok (WsBinary (sliceBytes buf payOff plen))
                                ws.RxBuf.Consume totalNeed
                                result <- Some res
                            else
                                fragActive <- true
                                fragOpcode <- hdr.Opcode
                                fragBuf.WriteBytes(buf, payOff, plen)
                                ws.RxBuf.Consume totalNeed
                        elif hdr.Opcode = 0x0uy then
                            if not fragActive then
                                result <- Some (Error "Unexpected WebSocket continuation frame")
                            elif fragBuf.Length + plen > maxFrameBytes then
                                result <- Some (Error "Fragmented WebSocket message exceeds maximum size")
                            else
                                fragBuf.WriteBytes(buf, payOff, plen)
                                ws.RxBuf.Consume totalNeed
                                if hdr.Fin then
                                    let assembled = fragBuf.ToArray()
                                    if fragOpcode = 0x1uy then
                                        match decodeUtf8Strict assembled 0 assembled.Length with
                                        | Ok text -> result <- Some (Ok (WsText text))
                                        | Error e -> result <- Some (Error e)
                                    else
                                        result <- Some (Ok (WsBinary assembled))
                        else
                            result <- Some (Error "Unsupported WebSocket opcode")
    result.Value

let wsClose (ws: WsClient) (code: uint16) (reason: string) : Result<unit, string> =
    let sendRes =
        if ws.Closed then Ok ()
        else wsSend ws (WsClose(code, reason))
    ws.Closed <- true
    ws.Transport.Close ()
    sendRes

// ---------------------------------------------------------------------------
// Native WebNet + WebTls bindings (excluded under HOST_TEST)
// ---------------------------------------------------------------------------

#if !HOST_TEST
let private cryptoRandBytes (n: int) : byte[] =
    if n <= 0 then Array.empty<byte>
    else
        let h = cryptoCtxNew (max 64 n)
        if bufRaw h = 0 then Array.empty<byte>
        else
            try
                let ptr = bufAddrK h
                if cryptoRandom ptr n <> 1 then Array.empty<byte>
                else
                    let out = Array.zeroCreate<byte> n
                    for i = 0 to n - 1 do
                        out.[i] <- byte (kRd8 ptr (i * 1<bytes>))
                    out
            finally
                cryptoCtxFree h

/// Create a Connector backed strictly by WebNet + WebTls.
/// TLS connections verify server certificates against `anchors` with SNI and
/// NEVER fall back to plaintext on any error.
let webNetTlsConnector (anchors: FrozenBuf) (nowSec: unit -> int64) : Connector =
    let anchorList = WebTls.loadAnchors anchors
    fun (host: string) (port: int) (useTls: bool) (_timeoutMs: int) ->
        let ip = WebNet.resolve host
        if ip = 0 then Error ("DNS lookup failed: " + host)
        else
            let sock = WebNet.connect ip port
            if sock <= 0 then Error ("TCP connect failed: " + intToStr sock)
            elif useTls then
                if List.isEmpty anchorList then
                    WebNet.close sock
                    Error "TLS trust anchors unavailable"
                else
                    match WebTls.openClient anchorList nowSec sock host with
                    | None ->
                        WebNet.close sock
                        Error "TLS handshake failed"
                    | Some tls ->
                        Ok { Send = fun buf off len ->
                                 let n = WebTls.write tls buf off len
                                 if n < 0 then Error "TLS write failed" else Ok n
                             Recv = fun buf off len ->
                                 let n = WebTls.read true tls buf off len
                                 if n < 0 then Error "TLS read failed" else Ok n
                             Close = fun () ->
                                 WebTls.close tls
                                 WebNet.close sock }
            else
                Ok { Send = fun buf off len ->
                         let n = WebNet.send sock buf off len
                         if n < 0 then Error ("TCP send failed: " + intToStr n) else Ok n
                     Recv = fun buf off len ->
                         let n = WebNet.recv sock buf off len
                         if n < 0 then Error ("TCP recv failed: " + intToStr n) else Ok n
                     Close = fun () -> WebNet.close sock }

let fetch (anchors: FrozenBuf) (nowSec: unit -> int64) (req: Request) : Result<Response, string> =
    fetchWith (webNetTlsConnector anchors nowSec) req

let wsConnectWith
    (connector: Connector)
    (url: string)
    (extraHeaders: (string * string) list)
    (subprotocols: string list)
    (timeoutMs: int)
    : Result<WsClient, string> =
    wsConnectWithRng connector cryptoRandBytes url extraHeaders subprotocols timeoutMs

let wsConnect
    (anchors: FrozenBuf)
    (nowSec: unit -> int64)
    (url: string)
    (extraHeaders: (string * string) list)
    (subprotocols: string list)
    (timeoutMs: int)
    : Result<WsClient, string> =
    wsConnectWith (webNetTlsConnector anchors nowSec) url extraHeaders subprotocols timeoutMs
#else
let wsConnectWith
    (connector: Connector)
    (url: string)
    (extraHeaders: (string * string) list)
    (subprotocols: string list)
    (timeoutMs: int)
    : Result<WsClient, string> =
    let rng n =
        let out = Array.zeroCreate<byte> n
        for i = 0 to n - 1 do out.[i] <- byte ((i * 37 + 17) &&& 0xFF)
        out
    wsConnectWithRng connector rng url extraHeaders subprotocols timeoutMs
#endif
