/// HTTP/1.1 for one guest process, limited to one origin: scheme, host name, port and address.
///
/// The client is untrusted. It names a scheme, host and port when it opens a request, and gets
/// nothing unless they are the granted ones. The address comes only from the grant, so there is
/// no name lookup, and TcpGrant enforces it again. TLS trusts only the roots in the given NtTrust
/// grant and checks the granted host name. There is no way to skip that check, no other root
/// store, no proxy, and no path from https to http. A redirect is followed only within the origin.
///
/// Calls never wait for the peer, except that connecting takes as long as TcpGrant allows:
/// a request that cannot go on answers `pending`, and the client calls again.
module WebGrant

open Rbt.Http
open Fsssl
open Fsssl.Constants
open Fsssl.Connection

// ---------------------------------------------------------------- operations
// Integers are little-endian u32 at fixed offsets; text and data follow them. Replies start at
// offset 0, and the result is their size.
let opOpen = 1L         // 0 secure (0 or 1), 4 port, 8 host size, 12 method size, 16 target size, 20 text -> 0 request
let opHeader = 2L       // 0 request, 4 mode, 8 name size, 12 value size, 16 text
let opSend = 3L         // 0 request, 4 options, 8 body size: start, or start again
let opStep = 4L         // 0 request: 0 once everything given so far is sent
let opWrite = 5L        // 0 request, 4 size, 8 data: accepts all of it, or is pending
let opReceive = 6L      // 0 request: 0 once there is a response head
let opQuery = 7L        // 0 request, 4 attribute, 8 index, 12 offset, 16 name size, 20 name -> 0 total size, 4 text
let opRead = 8L         // 0 request, 4 limit -> data; none is the end of the body
let opAvailable = 9L    // 0 request -> 0 bytes that opRead has ready; 0 is the end of the body
let opClose = 10L       // 0 request

// Header modes
let headerAdd = 1
let headerIfNew = 2
let headerReplace = 4
let headerComma = 8
let headerSemicolon = 16
let headerContinue = 32 // more of the value given last

// Send options
let sendFollow = 1      // follow redirects
let sendTls12 = 2
let sendTls13 = 4

// ---------------------------------------------------------------- results
// NtResources has its own errors above -100.
let webDenied = -1L
let webPending = -100L
let webInvalid = -101L
let webBadState = -102L
let webNoRequest = -103L
let webLimit = -104L
let webCannotConnect = -105L
let webBroken = -106L
let webInsecure = -107L         // the TLS handshake failed, for whatever reason
let webBadResponse = -108L
let webRedirect = -109L         // too many redirects, or one that leaves the origin
let webResend = -110L           // a redirect needs a body too large to have been kept
let webNoHeader = -111L
let webHeaderExists = -112L
let webTimedOut = -113L

let pageSize = 4096
let maxRequests = 8
let maxHeaders = 64
let maxHeaderText = 32768       // all request headers together
let maxKeptBody = 65536
let maxRedirects = 10
let maxResponseHead = 65536
let maxResponseHeaders = 128
let maxBuffered = 32768         // received but not yet read; a record or packet may exceed it

// ---------------------------------------------------------------- state
type Origin = { Secure: bool; Host: string; Ip: uint32; Port: int }

type Phase =
    | WebOpened
    | WebSending                // connected: handshake, request, and waiting for the response
    | WebResponded
    | WebFailed of int64

type Response =
    { Status: int
      Minor: int
      Reason: byte[]
      Fields: (string * byte[])[]
      Framing: BodyFraming }

type Request = private {
    Id: int
    Fields: ResizeArray<string * string>
    mutable LastField: int              // for headerContinue, or -1
    mutable Method: string              // a redirect may change these two
    mutable Target: string
    mutable FirstMethod: string
    mutable FirstTarget: string
    mutable Phase: Phase
    // The connection
    mutable Token: int64                // TcpGrant stream, or 0
    mutable Tls: TlsConnection option
    mutable Options: int
    mutable Ready: bool                 // plain, or the handshake is complete
    mutable Out: byte[]                 // wire bytes not yet accepted by TcpGrant
    mutable OutAt: int
    mutable SendFailed: bool
    mutable In: SlabBuffer              // plaintext
    mutable End: int64                  // 0 open, 1 closed in order, or the error after In
    // The request being sent
    mutable HeadQueued: bool
    mutable BodySize: int64
    mutable BodyLeft: int64
    mutable Kept: SlabBuffer option     // the body so far, while small enough to repeat
    mutable Repeat: byte[]              // body to send with the head after a redirect
    mutable Redirects: int
    // The response
    mutable Interim: int
    mutable Response: Response option
    mutable Left: int64                 // of a body with a Content-Length
    mutable Chunks: ChunkedDecoder
    mutable BodyDone: bool
    mutable Body: SlabBuffer
}

type Grant = private {
    Origin: Origin
    Tcp: TcpGrant.Grant
    Trust: NtTrust.Grant option
    Crypto: Crypto.CryptoProvider
    Requests: Request option[]
    Packet: byte[]
    mutable NextId: int
    mutable Closed: bool
    mutable ZeroCopyFlushes: int64
    mutable ZeroCopyReceives: int64
    mutable StagingCopies: int64
}

// ---------------------------------------------------------------- text
let private lower (c: char) = if c >= 'A' && c <= 'Z' then char (int c + 32) else c

let private sameText (a: string) (b: string) =
    let mutable same = a.Length = b.Length
    let mutable i = 0
    while same && i < a.Length do
        if lower a.[i] <> lower b.[i] then same <- false
        i <- i + 1
    same

let private slice (text: string) start stop =
    let chars = Array.zeroCreate<char> (if stop > start then stop - start else 0)
    for i = 0 to chars.Length - 1 do chars.[i] <- text.[start + i]
    System.String(chars)

let private find (text: string) (c: char) start =
    let mutable i = start
    while i < text.Length && text.[i] <> c do i <- i + 1
    if i < text.Length then i else -1

let private isTokenChar (c: char) =
    (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || find "!#$%&'*+-.^_`|~" c 0 >= 0

let private isToken (text: string) =
    let mutable ok = text.Length > 0
    for i = 0 to text.Length - 1 do
        if not (isTokenChar text.[i]) then ok <- false
    ok

/// Visible ASCII, and with blanks also space and tab.
let private isVisible (text: string) blanks =
    let mutable ok = true
    for i = 0 to text.Length - 1 do
        let c = text.[i]
        if not ((c > ' ' && c <= '~') || (blanks && (c = ' ' || c = '\t'))) then ok <- false
    ok

let private decimal (value: int64) =
    let digits = Array.zeroCreate<char> 20
    let mutable at = 20
    let mutable left = value
    while at = 20 || left > 0L do
        at <- at - 1
        digits.[at] <- char (48 + int (left % 10L))
        left <- left / 10L
    let text = Array.zeroCreate<char> (20 - at)
    for i = 0 to text.Length - 1 do text.[i] <- digits.[at + i]
    System.String(text)

let private latin1 (text: string) : byte[] =
    let bytes = Array.zeroCreate<byte> text.Length
    for i = 0 to bytes.Length - 1 do bytes.[i] <- byte (int text.[i])
    bytes

let private textOf (page: byte[]) start size =
    let chars = Array.zeroCreate<char> size
    for i = 0 to size - 1 do chars.[i] <- char (int page.[start + i])
    System.String(chars)

/// A u32 as a number from 0, or -1 if it exceeds what any size, count or port here may be.
let private number (page: byte[]) at =
    let value =
        int64 page.[at] ||| (int64 page.[at + 1] <<< 8) ||| (int64 page.[at + 2] <<< 16) ||| (int64 page.[at + 3] <<< 24)
    if value > 0x7FFFFFFFL then -1 else int value

let private putNumber (page: byte[]) at (value: int) =
    for i = 0 to 3 do page.[at + i] <- byte ((value >>> (8 * i)) &&& 255)

// ---------------------------------------------------------------- redirects
let private withoutDots (path: string) =
    let parts = ResizeArray<string>()
    let mutable at = 1
    let mutable ended = false
    while not ended do
        let slash = find path '/' at
        let stop = if slash < 0 then path.Length else slash
        let part = slice path at stop
        if slash < 0 then ended <- true
        if part = "." || part = ".." then
            if part = ".." && parts.Count > 0 then parts.RemoveAt(parts.Count - 1)
            if ended then parts.Add ""
        else parts.Add part
        at <- stop + 1
    let mutable result = ""
    for i = 0 to parts.Count - 1 do result <- result + "/" + parts.[i]
    if result = "" then "/" else result

/// The target after `scheme://` or `//`, if its authority is exactly the origin's.
let private targetInOrigin (origin: Origin) (rest: string) =
    let mutable stop = 0
    while stop < rest.Length && rest.[stop] <> '/' && rest.[stop] <> '?' do stop <- stop + 1
    let authority = slice rest 0 stop
    let withPort = origin.Host + ":" + decimal (int64 origin.Port)
    let isDefault = origin.Port = (if origin.Secure then 443 else 80)
    if not (sameText authority withPort || (isDefault && sameText authority origin.Host)) then None
    else
        let target = slice rest stop rest.Length
        if target = "" || target.[0] = '?' then Some("/" + target) else Some target

/// The request target that a Location names, or None if it is not in this origin.
let redirectTarget (origin: Origin) (current: string) (location: string) : string option =
    if location = "" || not (isVisible location false) then None
    else
        let hash = find location '#' 0
        let text = if hash < 0 then location else slice location 0 hash
        let mutable stop = 0
        while stop < text.Length && text.[stop] <> '/' && text.[stop] <> '?' do stop <- stop + 1
        let colon = find text ':' 0
        let query = find current '?' 0
        let path = if query < 0 then current else slice current 0 query
        let target =
            if colon >= 0 && colon < stop then
                let scheme = if origin.Secure then "https" else "http"
                if sameText (slice text 0 colon) scheme && colon + 2 < text.Length
                   && text.[colon + 1] = '/' && text.[colon + 2] = '/' then
                    targetInOrigin origin (slice text (colon + 3) text.Length)
                else None
            elif text.Length > 1 && text.[0] = '/' && text.[1] = '/' then
                targetInOrigin origin (slice text 2 text.Length)
            elif text = "" then Some current
            elif text.[0] = '/' then Some text
            elif text.[0] = '?' then Some(path + text)
            else
                let mutable last = 0
                for i = 0 to path.Length - 1 do
                    if path.[i] = '/' then last <- i
                Some(slice path 0 (last + 1) + text)
        match target with
        | None -> None
        | Some target ->
            let query = find target '?' 0
            if query < 0 then Some(withoutDots target)
            else Some(withoutDots (slice target 0 query) + slice target query target.Length)

// ---------------------------------------------------------------- connection
let private queue (r: Request) (bytes: byte[]) =
    if not r.SendFailed && bytes.Length > 0 then
        let left = r.Out.Length - r.OutAt
        if left = 0 then r.Out <- bytes
        else
            let joined = Array.zeroCreate<byte> (left + bytes.Length)
            for i = 0 to left - 1 do joined.[i] <- r.Out.[r.OutAt + i]
            for i = 0 to bytes.Length - 1 do joined.[left + i] <- bytes.[i]
            r.Out <- joined
        r.OutAt <- 0

let private queueSlice (r: Request) (bytes: byte[]) (offset: int) (count: int) =
    if not r.SendFailed && count > 0 then
        let left = r.Out.Length - r.OutAt
        let joined = Array.zeroCreate<byte> (left + count)
        for i = 0 to left - 1 do joined.[i] <- r.Out.[r.OutAt + i]
        for i = 0 to count - 1 do joined.[left + i] <- bytes.[offset + i]
        r.Out <- joined
        r.OutAt <- 0

let private queuePlain (r: Request) (bytes: byte[]) =
    if bytes.Length > 0 then
        match r.Tls with
        | Some tls -> queue r (tls.Send bytes)
        | None -> queue r bytes

let private isSent (r: Request) = r.OutAt = r.Out.Length

/// Send what fits now directly from r.Out[r.OutAt..] via TcpGrant.sendSlice (0 g.Packet staging
/// copy, 0 intermediate byte[] alloc on native RBT NetEndpoint). After a failure the peer's answer,
/// if any, can still be received.
let private flush (g: Grant) (r: Request) =
    let mutable go = r.Token > 0L
    while go && not (isSent r) do
        let left = r.Out.Length - r.OutAt
        let count = if left < TcpGrant.maxTransfer then left else TcpGrant.maxTransfer
        let sent = TcpGrant.sendSlice g.Tcp r.Token r.Out r.OutAt count
        if sent > 0L then
            r.OutAt <- r.OutAt + int sent
            g.ZeroCopyFlushes <- g.ZeroCopyFlushes + 1L
        else
            go <- false
            if sent <> TcpGrant.wsaWouldBlock then
                r.SendFailed <- true
                r.OutAt <- r.Out.Length

/// Let go of the connection. Received data stays.
let private disconnect (g: Grant) (r: Request) =
    if r.Token > 0L then
        match r.Tls with
        | Some tls when r.Ready && not tls.IsClosed && isSent r ->
            queue r (tls.Close())
            flush g r
        | _ -> ()
        TcpGrant.call g.Tcp TcpGrant.opClose g.Packet 0L r.Token |> ignore
    r.Token <- 0L
    r.Tls <- None
    r.Out <- Array.zeroCreate<byte> 0
    r.OutAt <- 0

let private fail (g: Grant) (r: Request) error =
    disconnect g r
    r.Phase <- WebFailed error
    error

let private decrypt (r: Request) (tls: TlsConnection) (bytes: byte[]) =
    try
        let result = tls.Receive bytes
        queue r result.Send
        for event in result.Events do
            match event with
            | HandshakeComplete -> r.Ready <- true
            | ApplicationData data -> r.In.WriteBytes(data, 0, data.Length)
            | PeerClosed -> if r.End = 0L then r.End <- 1L
            | LocalFatalAlert _ -> if r.End = 0L then r.End <- webBroken
            | PeerAlert(level, code) ->
                if r.End = 0L && code <> Alert.closeNotify && (level = AlertLevel.fatal || code <> Alert.userCanceled) then
                    r.End <- webBroken
            | _ -> ()
    with _ -> if r.End = 0L then r.End <- webBroken

let private receive (g: Grant) (r: Request) =
    let mutable budget = 64
    while budget > 0 && r.Token > 0L && r.End = 0L && r.In.ReadableLength < maxBuffered do
        budget <- budget - 1
        match r.Tls with
        | None ->
            // Zero-copy RX: receive directly from TcpGrant's ndHeadroom=128 RX buffer into
            // r.In's writable tail slab (eliminating g.Packet staging copy and WriteBytes copy).
            let dst = r.In.GetWritableArray TcpGrant.maxTransfer
            let off = r.In.WriteOffset
            let count = TcpGrant.recvInto g.Tcp r.Token dst off TcpGrant.maxTransfer
            if count = TcpGrant.wsaWouldBlock then budget <- 0
            elif count < 0L then r.End <- webBroken
            elif count = 0L then r.End <- 1L
            else
                r.In.Advance(int count)
                g.ZeroCopyReceives <- g.ZeroCopyReceives + 1L
        | Some tls ->
            let count = TcpGrant.recvInto g.Tcp r.Token g.Packet 0 TcpGrant.maxTransfer
            if count = TcpGrant.wsaWouldBlock then budget <- 0
            elif count < 0L then r.End <- webBroken
            elif count = 0L then
                // Without close_notify anyone on the path could have cut the stream short.
                r.End <- webBroken
            else
                g.ZeroCopyReceives <- g.ZeroCopyReceives + 1L
                let wire =
                    if int count = g.Packet.Length then g.Packet
                    else
                        let exact = Array.zeroCreate<byte> (int count)
                        for i = 0 to int count - 1 do exact.[i] <- g.Packet.[i]
                        exact
                decrypt r tls wire

let private headOf (g: Grant) (r: Request) : byte[] option =
    let fields = ResizeArray<string * string>()
    for i = 0 to r.Fields.Count - 1 do fields.Add r.Fields.[i]
    fields.Add(("Connection", "close"))
    if r.BodySize > 0L || r.Method = "POST" || r.Method = "PUT" || r.Method = "PATCH" then
        fields.Add(("Content-Length", decimal r.BodySize))
    let isDefault = g.Origin.Port = (if g.Origin.Secure then 443 else 80)
    let authority = if isDefault then g.Origin.Host else g.Origin.Host + ":" + decimal (int64 g.Origin.Port)
    let head = new SlabBuffer(1024)
    match Http1Core.serializeRequestHead (Custom r.Method) r.Target authority fields Empty false head with
    | Error _ -> None
    | Ok _ -> Some(Array.sub head.RawBuffer head.ReadOffset head.ReadableLength)

/// Move the connection on: 0, or the error that ended it before the request could be sent.
let private advance (g: Grant) (r: Request) =
    flush g r
    receive g r
    if not r.Ready then
        flush g r // The alert that explains a failure, too.
        if r.End <> 0L || r.SendFailed then webInsecure else 0L
    else
        let mutable result = 0L
        if not r.HeadQueued then
            match headOf g r with
            | None -> result <- webInvalid
            | Some head ->
                r.HeadQueued <- true
                queuePlain r head
                queuePlain r r.Repeat
        flush g r
        result

/// An address is not a server name, so it is verified but not sent.
let private serverName (host: string) =
    let mutable numeric = true
    for i = 0 to host.Length - 1 do
        if not ((host.[i] >= '0' && host.[i] <= '9') || host.[i] = '.') then numeric <- false
    if numeric then None else Some host

let private tlsOf (g: Grant) (trust: NtTrust.Grant) options =
    let config : ClientConfig =
        { ServerName = serverName g.Origin.Host
          CipherSuites =
            (if options &&& sendTls13 <> 0 then
                [ CipherSuite.TLS_AES_128_GCM_SHA256
                  CipherSuite.TLS_AES_256_GCM_SHA384
                  CipherSuite.TLS_CHACHA20_POLY1305_SHA256 ]
             else [])
            // Listed here, not taken from Fsssl's module list: see attributeNames.
            @ (if options &&& sendTls12 <> 0 then
                [ CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256
                  CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256
                  CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384
                  CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384
                  CipherSuite.TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256
                  CipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256 ]
               else [])
          SupportedGroups = [ NamedGroup.x25519; NamedGroup.secp256r1; NamedGroup.secp384r1 ]
          SupportedSignatureSchemes =
            [ SignatureScheme.ecdsa_secp256r1_sha256
              SignatureScheme.ecdsa_secp384r1_sha384
              SignatureScheme.ecdsa_secp521r1_sha512
              SignatureScheme.rsa_pss_rsae_sha256
              SignatureScheme.rsa_pss_rsae_sha384
              SignatureScheme.rsa_pss_rsae_sha512
              SignatureScheme.rsa_pkcs1_sha256
              SignatureScheme.rsa_pkcs1_sha384
              SignatureScheme.rsa_pkcs1_sha512 ]
          VerifyCertificate = fun chain -> NtTrust.verify trust (Some g.Origin.Host) chain
          ClientCertificate = None
          KeyShareGroups = Some [ NamedGroup.x25519 ]
          Resume = None
          EarlyData = None }
    TlsConnection.CreateClient(g.Crypto, config, applicationProtocols = [ "http/1.1" ])

/// Connect for the current method, target and body. 0, or an error.
let private connect (g: Grant) (r: Request) =
    disconnect g r
    r.Ready <- not g.Origin.Secure
    r.SendFailed <- false
    r.In <- new SlabBuffer(4096)
    r.End <- 0L
    r.HeadQueued <- false
    r.Interim <- 0
    r.Response <- None
    r.BodyDone <- false
    r.Body <- new SlabBuffer(4096)
    r.Phase <- WebSending
    let ip = g.Origin.Ip
    for i = 0 to 3 do g.Packet.[i] <- byte ((ip >>> (24 - 8 * i)) &&& 255u)
    g.Packet.[4] <- byte (g.Origin.Port >>> 8)
    g.Packet.[5] <- byte (g.Origin.Port &&& 255)
    let token = TcpGrant.call g.Tcp TcpGrant.opConnect g.Packet 6L 0L
    if token <= 0L then
        if token = TcpGrant.wsaDenied then webDenied
        elif token = TcpGrant.wsaTimedOut then webTimedOut
        elif token = TcpGrant.wsaTooMany then webLimit
        else webCannotConnect
    else
        r.Token <- token
        if not g.Origin.Secure then 0L
        else
            match g.Trust with
            | None -> webDenied
            | Some trust ->
                try
                    let tls = tlsOf g trust r.Options
                    r.Tls <- Some tls
                    queue r (tls.Start())
                    0L
                with _ -> webInsecure

// ---------------------------------------------------------------- request
/// These frame the message or choose the site, which is not the client's business.
let private isReserved name =
    sameText name "Host" || sameText name "Content-Length" || sameText name "Transfer-Encoding" || sameText name "TE"
    || sameText name "Trailer" || sameText name "Upgrade" || sameText name "Expect" || sameText name "Keep-Alive"

let private openRequest (g: Grant) (page: byte[]) (length: int) =
    if length < 20 then webInvalid
    else
        let secure, port = number page 0, number page 4
        let hostSize, methodSize, targetSize = number page 8, number page 12, number page 16
        let room = length - 20
        if hostSize < 0 || hostSize > room || methodSize < 0 || methodSize > room - hostSize
           || targetSize < 0 || targetSize > room - hostSize - methodSize then webInvalid
        else
            let host = textOf page 20 hostSize
            let verb = textOf page (20 + hostSize) methodSize
            let target = textOf page (20 + hostSize + methodSize) targetSize
            if secure <> (if g.Origin.Secure then 1 else 0) || port <> g.Origin.Port || not (sameText host g.Origin.Host) then
                webDenied
            // CONNECT would make a tunnel of the peer, and TRACE returns credentials.
            elif sameText verb "CONNECT" || sameText verb "TRACE" then webDenied
            elif not (isToken verb) || verb.Length > 32 || target = "" || target.[0] <> '/'
                 || not (isVisible target false) || find target '#' 0 >= 0 then webInvalid
            else
                let mutable slot = 0
                while slot < maxRequests && Option.isSome g.Requests.[slot] do slot <- slot + 1
                if slot = maxRequests || g.NextId = 0x7FFFFFFF then webLimit
                else
                    let id = g.NextId
                    g.NextId <- id + 1
                    g.Requests.[slot] <-
                        Some { Id = id; Fields = ResizeArray<string * string>(); LastField = -1
                               Method = verb; Target = target; FirstMethod = verb; FirstTarget = target
                               Phase = WebOpened; Token = 0L; Tls = None; Options = 0; Ready = false
                               Out = Array.zeroCreate<byte> 0; OutAt = 0; SendFailed = false
                               In = new SlabBuffer(256); End = 0L
                               HeadQueued = false; BodySize = 0L; BodyLeft = 0L; Kept = None
                               Repeat = Array.zeroCreate<byte> 0; Redirects = 0
                               Interim = 0; Response = None; Left = 0L; Chunks = ChunkedDecoder(); BodyDone = false
                               Body = new SlabBuffer(256) }
                    putNumber page 0 id
                    4L

let private fieldText (r: Request) =
    let mutable size = 0
    for i = 0 to r.Fields.Count - 1 do
        let name, value = r.Fields.[i]
        size <- size + name.Length + value.Length + 4
    size

let private firstField (r: Request) name =
    let mutable found = -1
    for i = 0 to r.Fields.Count - 1 do
        if found < 0 && sameText (fst r.Fields.[i]) name then found <- i
    found

let private addField (r: Request) (name: string) (value: string) =
    if r.Fields.Count = maxHeaders || fieldText r + name.Length + value.Length + 4 > maxHeaderText then webLimit
    else
        r.LastField <- r.Fields.Count
        r.Fields.Add((name, value))
        0L

let private extendField (r: Request) index (more: string) =
    if fieldText r + more.Length > maxHeaderText then webLimit
    else
        let name, value = r.Fields.[index]
        r.Fields.[index] <- (name, value + more)
        r.LastField <- index
        0L

let private header (r: Request) (page: byte[]) (length: int) =
    let mode = if length < 16 then -1 else number page 4
    let nameSize = if length < 16 then -1 else number page 8
    let valueSize = if length < 16 then -1 else number page 12
    if mode < 0 || nameSize < 0 || nameSize > length - 16 || valueSize < 0 || valueSize > length - 16 - nameSize then webInvalid
    elif r.Phase = WebSending then webBadState
    else
        let name = textOf page 16 nameSize
        let value = textOf page (16 + nameSize) valueSize
        let last = r.LastField
        r.LastField <- -1
        if not (isVisible value true) then webInvalid
        elif mode = headerContinue then
            if last < 0 || last >= r.Fields.Count || nameSize <> 0 then webInvalid
            else
                let result = extendField r last value
                // Never send part of a value.
                if result <> 0L then r.Fields.RemoveAt last
                result
        elif not (isToken name) then webInvalid
        elif isReserved name then webDenied
        // Every connection carries one request, and says so itself.
        elif sameText name "Connection" || sameText name "Proxy-Connection" then
            if value = "" || sameText value "close" || sameText value "keep-alive" then 0L else webDenied
        else
            let first = firstField r name
            if mode &&& headerIfNew <> 0 then (if first >= 0 then webHeaderExists else addField r name value)
            elif mode &&& headerReplace <> 0 then
                if first < 0 && mode &&& headerAdd = 0 then webNoHeader
                else
                    while firstField r name >= 0 do r.Fields.RemoveAt(firstField r name)
                    if value = "" then 0L else addField r name value
            elif mode &&& (headerComma ||| headerSemicolon) <> 0 && first >= 0 then
                extendField r first ((if mode &&& headerComma <> 0 then ", " else "; ") + value)
            elif mode &&& (headerAdd ||| headerComma ||| headerSemicolon) <> 0 then addField r name value
            else webInvalid

let private send (g: Grant) (r: Request) (page: byte[]) (length: int) =
    let options = if length < 12 then -1 else number page 4
    // A u32, so a body may be up to 4 GiB.
    let size =
        if length < 12 then 0L
        else
            int64 page.[8] ||| (int64 page.[9] <<< 8) ||| (int64 page.[10] <<< 16) ||| (int64 page.[11] <<< 24)
    if options < 0 || options &&& (sendTls12 ||| sendTls13) = 0 || options > 7 then webInvalid
    else
        r.Method <- r.FirstMethod
        r.Target <- r.FirstTarget
        r.Options <- options
        r.BodySize <- size
        r.BodyLeft <- size
        r.Kept <- if size <= int64 maxKeptBody then Some(new SlabBuffer(256)) else None
        r.Repeat <- Array.zeroCreate<byte> 0
        r.Redirects <- 0
        let result = connect g r
        if result <> 0L then fail g r result else webPending

let private step (g: Grant) (r: Request) =
    let result = advance g r
    if result <> 0L then fail g r result
    elif r.SendFailed then fail g r webBroken
    elif r.HeadQueued && isSent r then 0L
    else webPending

let private write (g: Grant) (r: Request) (page: byte[]) (length: int) =
    let size = if length < 8 then -1 else number page 4
    if size < 0 || size > length - 8 || int64 size > r.BodyLeft then webInvalid
    else
        let ready = step g r
        if ready <> 0L then ready
        else
            match r.Kept with
            | Some kept -> kept.WriteBytes(page, 8, size)
            | None -> ()
            // Zero-copy plaintext fast path: send directly from page[8..8+size] via
            // TcpGrant.sendSlice without allocating an Array.sub copy or queueing in r.Out.
            match r.Tls with
            | None when isSent r && not r.SendFailed && r.Token > 0L ->
                let mutable at = 0
                let mutable go = true
                while go && at < size do
                    let chunk = if size - at < TcpGrant.maxTransfer then size - at else TcpGrant.maxTransfer
                    let sent = TcpGrant.sendSlice g.Tcp r.Token page (8 + at) chunk
                    if sent > 0L then
                        at <- at + int sent
                        g.ZeroCopyFlushes <- g.ZeroCopyFlushes + 1L
                    else
                        go <- false
                        if sent <> TcpGrant.wsaWouldBlock then
                            r.SendFailed <- true
                if at < size && not r.SendFailed then
                    queueSlice r page (8 + at) (size - at)
            | None ->
                queueSlice r page 8 size
            | Some tls ->
                let data = Array.zeroCreate<byte> size
                for i = 0 to size - 1 do data.[i] <- page.[8 + i]
                queue r (tls.Send data)
            r.BodyLeft <- r.BodyLeft - int64 size
            flush g r
            0L

// ---------------------------------------------------------------- response
let private fieldOf (response: Response) name index =
    let mutable found = -1
    let mutable seen = 0
    for i = 0 to response.Fields.Length - 1 do
        if sameText (fst response.Fields.[i]) name then
            if seen = index then found <- i
            seen <- seen + 1
    found

/// Start again at the target of a redirect. Pending, or an error.
let private redirect (g: Grant) (r: Request) status (location: string) =
    match redirectTarget g.Origin r.Target location with
    | None -> webRedirect
    | Some _ when r.Redirects = maxRedirects -> webRedirect
    | Some target ->
        let toGet = (status = 303 && r.Method <> "HEAD") || ((status = 301 || status = 302) && r.Method = "POST")
        if not toGet && r.BodySize > 0L && Option.isNone r.Kept then webResend
        else
            r.Redirects <- r.Redirects + 1
            r.Target <- target
            if toGet then
                r.Method <- "GET"
                r.BodySize <- 0L
                r.Repeat <- Array.zeroCreate<byte> 0
            else
                match r.Kept with
                | Some kept -> r.Repeat <- Array.sub kept.RawBuffer kept.ReadOffset kept.ReadableLength
                | None -> ()
            let result = connect g r
            if result <> 0L then result else webPending

let private accept (g: Grant) (r: Request) status minor (reason: ByteView) (headers: HeaderBlock) =
    match Http1Core.validateAndClassify (if r.Method = "HEAD" then Head else Get) status minor headers with
    | Error _ -> webBadResponse
    | Ok(framing, _) ->
        let fields = Array.zeroCreate<string * byte[]> headers.Count
        for i = 0 to fields.Length - 1 do
            let field = headers.Item i
            fields.[i] <- (field.Name.ToAsciiString(), field.Value.ToArray())
        let response = { Status = status; Minor = minor; Reason = reason.ToArray(); Fields = fields; Framing = framing }
        let location = fieldOf response "Location" 0
        let redirects = status = 301 || status = 302 || status = 303 || status = 307 || status = 308
        if redirects && location >= 0 && r.Options &&& sendFollow <> 0 then
            let value = snd fields.[location]
            redirect g r status (textOf value 0 value.Length)
        else
            r.Response <- Some response
            r.Left <- (match framing with FrameContentLength size -> size | _ -> 0L)
            r.Chunks <- ChunkedDecoder()
            r.Phase <- WebResponded
            0L

let private receiveHead (g: Grant) (r: Request) =
    if r.BodyLeft > 0L then webBadState
    else
        let moved = advance g r
        let mutable result = if moved <> 0L then moved else webPending
        let mutable go = moved = 0L && r.HeadQueued
        while go do
            go <- false
            match HttpParser.tryParseResponseHead r.In maxResponseHead maxResponseHeaders with
            | Malformed _ -> result <- webBadResponse
            | NeedMore ->
                if r.End <> 0L then result <- webBroken
            | Complete(status, reason, minor, headers, _) ->
                // No upgrade was asked for, so 101 is an error.
                if status < 100 || status = 101 then result <- webBadResponse
                elif status < 200 then
                    r.Interim <- r.Interim + 1
                    if r.Interim > 8 then result <- webBadResponse else go <- true
                else result <- accept g r status minor reason headers
        if result <> 0L && result <> webPending then fail g r result else result

/// Decode what was received. 0, or an error that applies once Body is empty.
let private decode (r: Request) (framing: BodyFraming) =
    let mutable result = 0L
    let mutable go = true
    while go && not r.BodyDone && r.Body.ReadableLength < maxBuffered do
        let ready = r.In.ReadableLength
        match framing with
        | FrameNoBody | FrameEmpty -> r.BodyDone <- true
        | FrameContentLength _ ->
            let count = if int64 ready < r.Left then ready else int r.Left
            r.Body.WriteBytes(r.In.RawBuffer, r.In.ReadOffset, count)
            r.In.Consume count
            r.Left <- r.Left - int64 count
            if r.Left = 0L then r.BodyDone <- true
            go <- false
        | FrameCloseDelimited ->
            r.Body.WriteBytes(r.In.RawBuffer, r.In.ReadOffset, ready)
            r.In.Consume ready
            if r.End = 1L then r.BodyDone <- true
            go <- false
        | FrameChunked ->
            match r.Chunks.Step(r.In.ReadableSpan) with
            | ChunkData(at, count, consumed) ->
                r.Body.WriteBytes(r.In.RawBuffer, r.In.ReadOffset + at, count)
                r.In.Consume consumed
            | EndOfBody consumed ->
                r.In.Consume consumed
                r.BodyDone <- true
            | NeedMoreBytes consumed ->
                r.In.Consume consumed
                go <- false
            | ChunkError _ ->
                result <- webBadResponse
                go <- false
    result

/// Bytes of the body ready in Body, 0 at its end, pending, or an error.
let private available (g: Grant) (r: Request) (response: Response) =
    let mutable result = 0L
    if not r.BodyDone && r.Body.ReadableLength = 0 then
        flush g r // A key update may need an answer.
        receive g r
        // Decode before reporting how the connection ended.
        result <- decode r response.Framing
    if r.BodyDone then disconnect g r
    if r.Body.ReadableLength > 0 then int64 r.Body.ReadableLength
    elif r.BodyDone then 0L
    elif result <> 0L then fail g r result
    elif r.End <> 0L then fail g r webBroken
    else webPending

let private read (g: Grant) (r: Request) (response: Response) (page: byte[]) (length: int) =
    let limit = if length < 8 then -1 else number page 4
    if limit < 1 || limit > length then webInvalid
    else
        let ready = available g r response
        if ready <= 0L then ready
        else
            let count = if ready < int64 limit then int ready else limit
            let data = r.Body.RawBuffer
            let start = r.Body.ReadOffset
            for i = 0 to count - 1 do page.[i] <- data.[start + i]
            r.Body.Consume count
            int64 count

/// The header names of the WINHTTP_QUERY_ attributes, by number. A function, because a module
/// array may be unset in the spawned process that serves the launch.
let private attributeNames () =
    [| "MIME-Version"; "Content-Type"; "Content-Transfer-Encoding"; "Content-ID"; "Content-Description"
       "Content-Length"; "Content-Language"; "Allow"; "Public"; "Date"; "Expires"; "Last-Modified"; "Message-ID"; "URI"
       "Derived-From"; "Cost"; "Link"; "Pragma"; ""; ""; ""; ""; ""; "Connection"; "Accept"; "Accept-Charset"
       "Accept-Encoding"; "Accept-Language"; "Authorization"; "Content-Encoding"; "Forwarded"; "From"
       "If-Modified-Since"; "Location"; "Orig-URI"; "Referer"; "Retry-After"; "Server"; "Title"; "User-Agent"
       "WWW-Authenticate"; "Proxy-Authenticate"; "Accept-Ranges"; "Set-Cookie"; "Cookie"; ""; "Refresh"
       "Content-Disposition"; "Age"; "Cache-Control"; "Content-Base"; "Content-Location"; "Content-MD5"
       "Content-Range"; "ETag"; "Host"; "If-Match"; "If-None-Match"; "If-Range"; "If-Unmodified-Since"; "Max-Forwards"
       "Proxy-Authorization"; "Range"; "Transfer-Encoding"; "Upgrade"; "Vary"; "Via"; "Warning"; "Expect"
       "Proxy-Connection"; "Unless-Modified-Since" |]

let private queryVersion = 18
let private queryStatus = 19
let private queryStatusText = 20
let private queryRaw = 21               // each line ends with NUL
let private queryRawCrlf = 22           // each line ends with CRLF, and so does the whole
let private queryMethod = 45
let private queryCustom = 65535

let private rawHead (response: Response) (lineEnd: byte[]) (finish: byte[]) =
    let text = new SlabBuffer(1024)
    let add (bytes: byte[]) = text.WriteBytes(bytes, 0, bytes.Length)
    add (latin1 ("HTTP/1." + decimal (int64 response.Minor) + " " + decimal (int64 response.Status) + " "))
    add response.Reason
    add lineEnd
    for i = 0 to response.Fields.Length - 1 do
        let name, value = response.Fields.[i]
        add (latin1 (name + ": "))
        add value
        add lineEnd
    add finish
    Array.sub text.RawBuffer text.ReadOffset text.ReadableLength

let private attribute (r: Request) (response: Response) kind index (custom: string) : byte[] option =
    let crlf = [| 13uy; 10uy |]
    if kind = queryVersion then Some(latin1 ("HTTP/1." + decimal (int64 response.Minor)))
    elif kind = queryStatus then Some(latin1 (decimal (int64 response.Status)))
    elif kind = queryStatusText then Some response.Reason
    elif kind = queryRaw then Some(rawHead response [| 0uy |] (Array.zeroCreate<byte> 0))
    elif kind = queryRawCrlf then Some(rawHead response crlf crlf)
    elif kind = queryMethod then Some(latin1 r.Method)
    else
        let name =
            if kind = queryCustom then custom
            else
                let names = attributeNames ()
                if kind < names.Length then names.[kind] else ""
        let found = if name = "" then -1 else fieldOf response name index
        if found < 0 then None else Some(snd response.Fields.[found])

let private query (r: Request) (response: Response) (page: byte[]) (length: int) =
    if length < 20 then webInvalid
    else
        let kind, index, offset, nameSize = number page 4, number page 8, number page 12, number page 16
        if kind < 0 || index < 0 || offset < 0 || nameSize < 0 || nameSize > length - 20 then webInvalid
        else
            match attribute r response kind index (textOf page 20 nameSize) with
            | None -> webNoHeader
            | Some value when offset > value.Length -> webInvalid
            | Some value ->
                let left = value.Length - offset
                let count = if left < length - 4 then left else length - 4
                putNumber page 0 value.Length
                for i = 0 to count - 1 do page.[4 + i] <- value.[offset + i]
                int64 (4 + count)

// ---------------------------------------------------------------- interface
/// None unless the origin is usable: https needs live trust. The grant takes over tcp either way,
/// but trust stays the caller's, who may share it and revoke it at any time.
let createOn (crypto: Crypto.CryptoProvider) (tcp: TcpGrant.Grant) (origin: Origin) (trust: NtTrust.Grant option) : Grant option =
    let trusted = match trust with Some t -> NtTrust.isLive t | None -> false
    let mutable named = origin.Host.Length > 0 && origin.Host.Length <= 253
    for i = 0 to origin.Host.Length - 1 do
        let c = lower origin.Host.[i]
        if not ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c = '-' || c = '.') then named <- false
    if not named || origin.Ip = 0u || origin.Port < 1 || origin.Port > 65535 || (origin.Secure && not trusted) then
        TcpGrant.revoke tcp
        None
    else
        Some { Origin = origin; Tcp = tcp; Trust = (if origin.Secure then trust else None); Crypto = crypto
               Requests = Array.zeroCreate maxRequests; Packet = Array.zeroCreate<byte> TcpGrant.maxTransfer
               NextId = 1; Closed = false
               ZeroCopyFlushes = 0L; ZeroCopyReceives = 0L; StagingCopies = 0L }

let zeroCopyStats (g: Grant) : int64 * int64 * int64 =
    (g.ZeroCopyFlushes, g.ZeroCopyReceives, g.StagingCopies)

/// Idempotent. Every request is gone and every connection closed when this returns.
let revoke (g: Grant) : unit =
    if not g.Closed then
        g.Closed <- true
        for i = 0 to maxRequests - 1 do g.Requests.[i] <- None
        TcpGrant.revoke g.Tcp

let private isLive (g: Grant) =
    if g.Closed then false
    else
        match g.Trust with
        | Some trust when not (NtTrust.isLive trust) ->
            // Data authenticated by withdrawn trust is not delivered either.
            revoke g
            false
        | _ -> true

let private respond (r: Request) (answer: Response -> int64) =
    match r.Phase, r.Response with
    | WebResponded, Some response -> answer response
    | WebFailed error, _ -> error
    | _ -> webBadState

let private whileSending (r: Request) (answer: unit -> int64) =
    match r.Phase with
    | WebSending -> answer ()
    | WebFailed error -> error
    | _ -> webBadState

/// One request of the client. Page holds length bytes of input, and room for a reply of as many.
let call (g: Grant) (op: int64) (page: byte[]) (length: int64) : int64 =
    if not (isLive g) then webDenied
    elif length < 4L || length > int64 pageSize || length > int64 page.Length then webInvalid
    else
        let size = int length
        let result =
            if op = opOpen then openRequest g page size
            else
                let id = number page 0
                let mutable slot = -1
                for i = 0 to maxRequests - 1 do
                    match g.Requests.[i] with
                    | Some r when r.Id = id -> slot <- i
                    | _ -> ()
                match (if slot < 0 then None else g.Requests.[slot]) with
                | None -> webNoRequest
                | Some r ->
                    if op = opHeader then header r page size
                    elif op = opSend then send g r page size
                    elif op = opStep then whileSending r (fun () -> step g r)
                    elif op = opWrite then whileSending r (fun () -> write g r page size)
                    elif op = opReceive then whileSending r (fun () -> receiveHead g r)
                    elif op = opQuery then
                        // The head stays readable if the body fails.
                        match r.Response with
                        | Some response -> query r response page size
                        | None -> respond r (fun _ -> webBadState)
                    elif op = opRead then respond r (fun response -> read g r response page size)
                    elif op = opAvailable then
                        respond r (fun response ->
                            let ready = available g r response
                            if ready < 0L then ready
                            else
                                putNumber page 0 (int ready)
                                4L)
                    elif op = opClose then
                        disconnect g r
                        g.Requests.[slot] <- None
                        0L
                    else webInvalid
        // Verifying a certificate can end the trust it relies on.
        if isLive g then result else webDenied

// ---------------------------------------------------------------- Ring-3 SPSC rbt_ring
// Shared-memory SPSC ring + shared 4 KiB payload pages enabling doorbell-only (0x10B0)
// WinHTTP requests directly over Ring-3 <-> Ring-3 shared memory without RbtResourceCall
// pager staging bounces.
let webRingDepth = 16
let webRingMask = webRingDepth - 1

[<Struct>]
type WebRingEntry =
    { mutable Op: int
      mutable SlotIdx: int
      mutable Length: int
      mutable Result: int64 }

type WebRing =
    { Sq: WebRingEntry[]
      Cq: WebRingEntry[]
      Pages: byte[][]                   // webRingDepth shared 4 KiB payload pages
      mutable SqHead: uint32
      mutable SqTail: uint32
      mutable SqWaiting: int
      mutable CqHead: uint32
      mutable CqTail: uint32
      mutable CqWaiting: int
      Doorbell: unit -> unit
      mutable Doorbells: int64
      mutable RingOps: int64 }

let createWebRing (doorbell: unit -> unit) : WebRing =
    { Sq = Array.zeroCreate webRingDepth
      Cq = Array.zeroCreate webRingDepth
      Pages = Array.init webRingDepth (fun _ -> Array.zeroCreate<byte> pageSize)
      SqHead = 0u; SqTail = 0u; SqWaiting = 0
      CqHead = 0u; CqTail = 0u; CqWaiting = 0
      Doorbell = doorbell
      Doorbells = 0L; RingOps = 0L }

/// Producer acquires the next shared payload page in-place (0 copies!) and submits the SQE.
let webRingSubmit (ring: WebRing) (op: int64) (length: int) (fill: byte[] -> unit) : int =
    if ring.SqHead - ring.SqTail >= uint32 webRingDepth || length < 4 || length > pageSize then -1
    else
        let slotIdx = int (ring.SqHead &&& uint32 webRingMask)
        fill ring.Pages.[slotIdx]
        ring.Sq.[slotIdx] <- { Op = int op; SlotIdx = slotIdx; Length = length; Result = 0L }
        ring.SqHead <- ring.SqHead + 1u
        if ring.SqWaiting <> 0 then
            ring.Doorbells <- ring.Doorbells + 1L
            ring.Doorbell ()
        slotIdx

/// Consumer (WebGrant) serves all pending SQEs in-place on the shared payload page
/// (0 page-staging copies) and rings the 0x10B0 doorbell only when producer is parked.
let serveWebRing (ring: WebRing) (g: Grant) : int =
    let mutable processed = 0
    while ring.SqTail <> ring.SqHead && (ring.CqHead - ring.CqTail) < uint32 webRingDepth do
        let sqIdx = int (ring.SqTail &&& uint32 webRingMask)
        let sqe = ring.Sq.[sqIdx]
        let page = ring.Pages.[sqe.SlotIdx &&& webRingMask]
        let res = call g (int64 sqe.Op) page (int64 sqe.Length)
        let cqIdx = int (ring.CqHead &&& uint32 webRingMask)
        ring.Cq.[cqIdx] <- { Op = sqe.Op; SlotIdx = sqe.SlotIdx; Length = (if res > 0L then int res else 0); Result = res }
        ring.CqHead <- ring.CqHead + 1u
        ring.SqTail <- ring.SqTail + 1u
        ring.RingOps <- ring.RingOps + 1L
        processed <- processed + 1
    if processed > 0 && ring.CqWaiting <> 0 then
        ring.Doorbells <- ring.Doorbells + 1L
        ring.Doorbell ()
    processed

let webRingDequeue (ring: WebRing) : (WebRingEntry * byte[]) option =
    if ring.CqTail = ring.CqHead then None
    else
        let cqIdx = int (ring.CqTail &&& uint32 webRingMask)
        let cqe = ring.Cq.[cqIdx]
        ring.CqTail <- ring.CqTail + 1u
        Some (cqe, ring.Pages.[cqe.SlotIdx &&& webRingMask])

#if RBT && !HOST_TEST

/// The Web provider of one launch (NtResources service 5). Endpoint: this process's own, fresh
/// from netWebDelegate, and owned by the provider from here on, even if the result is None.
/// Ip is a big-endian word: 127.0.0.1 = 0x7F000001u.
let create (endpoint: NetEndpoint) (secure: bool) (host: string) (ip: uint32) (port: int)
           (trust: NtTrust.Grant option) : NtResources.Provider option =
    let tcp = TcpGrant.create endpoint ip port
    match createOn (WebCrypto.makeProvider ()) tcp { Secure = secure; Host = host; Ip = ip; Port = port } trust with
    | None -> None
    | Some grant ->
        let page = Array.zeroCreate<byte> pageSize
        let serve op (shared: KPtr) (length: int64) =
            if length < 0L || length > int64 pageSize then webInvalid
            else
                // Only copy the exact request bytes (never unused trailing page space).
                let inBytes = int length
                for i = 0 to inBytes - 1 do page.[i] <- byte (kRd8 shared (i * 1<bytes>))
                let result = call grant op page length
                if result > 0L then
                    for i = 0 to int result - 1 do kWr8 shared (i * 1<bytes>) (int page.[i])
                result
        Some { Call = serve; Close = fun () -> revoke grant }

#endif
