module PackageTransport

// Bounded package transfers from one fixed IPv4 origin, plus detached
// Ed25519 verification. Nothing here is trusted: PackageRelease authenticates
// the manifest and Packages checks each object's digest.
//
// The connection lives in a short-lived worker process. IPC cannot introduce a
// delegated pair back to the process that owns the factory (epIntroduce rejects
// server = self), and WebNet accepts only one endpoint per process lifetime.
// The worker has no authority beyond the caller's factory, and requests name a
// fixed kind of file, never a path or an origin.

[<Literal>]
let private SourceBytes = 6
[<Literal>]
let private DigestChars = 64
[<Literal>]
let private ObjectPathChars = 72 // "objects/" + digest

[<Literal>]
let private FileManifest = 1
[<Literal>]
let private FileSignature = 2
[<Literal>]
let private FileObject = 3
[<Literal>]
let private FileBootManifest = 4
[<Literal>]
let private FileBootSignature = 5
[<Literal>]
let private FileBootChunk = 6

[<Literal>]
let private MaxBootChunk = 255

// Request record: u32 kind, u32 byte cap, then 32 bytes that hold the digest
// (objects), a u32 index (boot chunks) or zeros.
[<Literal>]
let private RecordBytes = 40
[<Literal>]
let private ReplyReady = 1
[<Literal>]
let private ReplyFailed = 2
[<Literal>]
let private ReplyBody = 3

[<Literal>]
let private MaxRequestBytes = 256
[<Literal>]
let private MaxHeadBytes = 8192
[<Literal>]
let private ChunkBytes = 16384
[<Literal>]
let private MaxMessageBytes = 262144
[<Literal>]
let private HeapReserveBytes = 262144L

let private startLimit = 5000L<ms>   // covers WebNet.init's own 3 s limit
let private headLimit = 15000L<ms>   // connect, request and response head
let private fetchLimit = 120000L<ms> // the whole transfer, from connect to last byte
let private replyLimit = 125000L<ms> // fetchLimit plus bounded worker cleanup
let private stopLimit = 2000L<ms>

type private Job =
    { Requests: RecvEndpoint
      Replies: SendEndpoint
      Net: NetEndpoint
      Ip: int
      Port: int }

type private Lane =
    { Send: SendEndpoint
      Receive: RecvEndpoint
      mutable Open: bool }

let private hexValue (c: int) =
    if c >= 48 && c <= 57 then c - 48
    elif c >= 97 && c <= 102 then c - 87
    else -1

// ---- HTTP request -----------------------------------------------------------

let private putText (buf: byte[]) at (s: string) =
    for i = 0 to s.Length - 1 do buf.[at + i] <- byte (int s.[i])
    at + s.Length

let private putDecimal (buf: byte[]) at value =
    let mutable unit = 1
    while value / unit >= 10 do unit <- unit * 10
    let mutable pos = at
    while unit > 0 do
        buf.[pos] <- byte (48 + value / unit % 10)
        pos <- pos + 1
        unit <- unit / 10
    pos

let private putHexDigit (buf: byte[]) at n =
    buf.[at] <- byte (if n < 10 then 48 + n else 87 + n)

/// Build the request for one record; 0 for an unknown kind or boot chunk.
let private buildRequest (job: Job) (record: KPtr) (buf: byte[]) =
    let kind = kRd32 record 0<bytes>
    let index = if kind = FileBootChunk then kRd32 record 8<bytes> else 0
    if kind < FileManifest || kind > FileBootChunk || index < 0 || index > MaxBootChunk then 0
    else
        let mutable at = putText buf 0 "GET /"
        if kind = FileManifest then at <- putText buf at "manifest"
        elif kind = FileSignature then at <- putText buf at "manifest.sig"
        elif kind = FileBootManifest then at <- putText buf at "boot.manifest"
        elif kind = FileBootSignature then at <- putText buf at "boot.sig"
        elif kind = FileBootChunk then
            at <- putText buf at "boot/"
            at <- putDecimal buf at index
        else
            at <- putText buf at "objects/"
            for i = 0 to DigestChars / 2 - 1 do
                let v = kRd8 record ((8 + i) * 1<bytes>)
                putHexDigit buf (at + 2 * i) (v >>> 4)
                putHexDigit buf (at + 2 * i + 1) (v &&& 15)
            at <- at + DigestChars
        at <- putText buf at " HTTP/1.0\r\nHost: "
        for i = 0 to 3 do
            if i > 0 then at <- putText buf at "."
            at <- putDecimal buf at ((job.Ip >>> (24 - 8 * i)) &&& 255)
        at <- putText buf at ":"
        at <- putDecimal buf at job.Port
        putText buf at "\r\nConnection: close\r\n\r\n"

let private sendAll sock (buf: byte[]) length deadline =
    let mutable sent = 0
    let mutable ok = true
    while ok && sent < length do
        let n = if deadlinePassed deadline then -1 else WebNet.send sock buf sent (length - sent)
        if n <= 0 then ok <- false else sent <- sent + n
    ok

// ---- HTTP response head -----------------------------------------------------

/// Read up to and including the blank line. Returns the end of the head (-1 on
/// failure) and the bytes read, which can include the start of the body.
let private readHead sock (head: byte[]) deadline =
    let mutable total = 0
    let mutable stop = -1
    let mutable go = true
    while go do
        let n =
            if total = head.Length || deadlinePassed deadline then -1
            else WebNet.recvUntil sock head total (head.Length - total) deadline
        if n <= 0 then go <- false
        else
            let mutable i = max 3 total
            total <- total + n
            while stop < 0 && i < total do
                if head.[i - 3] = 13uy && head.[i - 2] = 10uy && head.[i - 1] = 13uy && head.[i] = 10uy then
                    stop <- i + 1
                i <- i + 1
            if stop >= 0 then go <- false
    struct (stop, total)

/// Index of the CRLF ending the line, or -1 for any control character or a
/// bare CR or LF.
let private lineEnd (head: byte[]) from stop =
    let mutable i = from
    while i < stop && (head.[i] = 9uy || (head.[i] >= 32uy && head.[i] <> 127uy)) do i <- i + 1
    if i + 1 < stop && head.[i] = 13uy && head.[i + 1] = 10uy then i else -1

let private isToken (b: byte) =
    let c = int b
    (c >= 48 && c <= 57) || (c >= 65 && c <= 90) || (c >= 94 && c <= 122) ||
    c = 33 || (c >= 35 && c <= 39) || c = 42 || c = 43 || c = 45 || c = 46 || c = 124 || c = 126

/// Exact match of [from, until) with a lowercase name, ignoring ASCII case.
let private nameIs (head: byte[]) from until (name: string) =
    let mutable same = until - from = name.Length
    let mutable i = 0
    while same && i < name.Length do
        let c = int head.[from + i]
        let lower = if c >= 65 && c <= 90 then c + 32 else c
        if lower <> int name.[i] then same <- false
        i <- i + 1
    same

/// One unsigned decimal, optionally surrounded by blanks; -1 if malformed or
/// above cap. A list such as "5, 5" is malformed.
let private boundedDecimal (head: byte[]) from until cap =
    let mutable first = from
    let mutable last = until
    while first < last && (head.[first] = 32uy || head.[first] = 9uy) do first <- first + 1
    while last > first && (head.[last - 1] = 32uy || head.[last - 1] = 9uy) do last <- last - 1
    let mutable value = 0L
    let mutable ok = first < last
    while ok && first < last do
        let c = int head.[first]
        if c < 48 || c > 57 then ok <- false
        else
            value <- value * 10L + int64 (c - 48)
            if value > int64 cap then ok <- false
        first <- first + 1
    if ok then int value else -1

let private statusOk (head: byte[]) stop =
    let expected = "HTTP/1.x 200"
    let mutable ok = stop >= expected.Length + 4
    let mutable i = 0
    while ok && i < expected.Length do
        let c = int head.[i]
        ok <- if i = 7 then c = 48 || c = 49 else c = int expected.[i]
        i <- i + 1
    ok && (head.[expected.Length] = 32uy || head.[expected.Length] = 13uy)

/// Content-Length of an acceptable response, or -1.
let private bodyLength (head: byte[]) stop cap =
    let first = lineEnd head 0 stop
    let mutable ok = first >= 0 && statusOk head stop
    let mutable length = -1
    let mutable at = first + 2
    while ok && at < stop - 2 do
        let finish = lineEnd head at stop
        let mutable colon = at
        while colon < finish && isToken head.[colon] do colon <- colon + 1
        // This also rejects folded lines and blanks before the colon.
        if finish < 0 || colon = at || colon >= finish || head.[colon] <> 58uy then ok <- false
        elif nameIs head at colon "transfer-encoding" then ok <- false
        elif nameIs head at colon "content-length" then
            let value = boundedDecimal head (colon + 1) finish cap
            if length >= 0 || value < 0 then ok <- false else length <- value
        at <- finish + 2
    if ok then length else -1

// ---- HTTP response body -----------------------------------------------------

/// Copy into a buffer, which can be scattered when it is large.
let private store h off (src: byte[]) from count =
    let mutable copied = 0
    let mutable ok = true
    while ok && copied < count do
        let n = min (count - copied) (bufSpan h (off + copied))
        let dst = if n > 0 then bufAtPtr h (off + copied) n else kptrNull
        if kIsNull dst then ok <- false
        else
            for i = 0 to n - 1 do kWr8 dst (i * 1<bytes>) (int src.[from + copied + i])
            copied <- copied + n
    ok

/// Allocation waits until the length has been checked. The body stays outside
/// the worker's heap; only one chunk at a time passes through it.
let private readBody sock (head: byte[]) stop total length (chunk: byte[]) deadline =
    let early = total - stop
    let h = if early > length then 0 else bufAllocPrivate ((max 1 length) * 1<bytes>)
    if h = 0 then noFrozenBuf
    else
        let mutable got = early
        let mutable ok = store h 0 head stop early
        while ok && got < length do
            let n =
                if deadlinePassed deadline then -1
                else WebNet.recvUntil sock chunk 0 (min chunk.Length (length - got)) deadline
            if n <= 0 || not (store h got chunk 0 n) then ok <- false
            else got <- got + n
        let body =
            if ok then
                bufSetLen h length
                bufFreeze h
            else noFrozenBuf
        if body = noFrozenBuf then bufRelease h
        body

// ---- Worker -----------------------------------------------------------------

/// Every response is complete or abandoned by now. Reset the connection: an
/// orderly close would hold one of the 16 system-wide TCP slots in TIME-WAIT
/// for 2 s, and a release can fetch many small objects in that time.
let private disconnect (job: Job) sock =
    let h = netMsgAllocWithReq nmTcpAbort 0L
    if h > 0 then
        let mutable m = netMsgOf h
        m.sock <- int64 sock
        if netSendUntil job.Net h (deadlineInMs 1000L<ms>) <> 1 then bufRelease h
    // Drops WebNet's stream and any packets still queued on it.
    WebNet.close sock

let private transfer (job: Job) record (request: byte[]) (head: byte[]) chunk =
    let cap = kRd32 record 4<bytes>
    let size = if cap < 0 then 0 else buildRequest job record request
    if size = 0 then noFrozenBuf
    else
        let headDeadline = deadlineInMs headLimit
        let deadline = deadlineInMs fetchLimit
        let sock = WebNet.connectExplicit job.Ip job.Port
        if sock <= 0 then noFrozenBuf
        else
            let body =
                if not (sendAll sock request size headDeadline) then noFrozenBuf
                else
                    let struct (stop, total) = readHead sock head headDeadline
                    let length = if stop < 0 then -1 else bodyLength head stop cap
                    if length < 0 then noFrozenBuf
                    else readBody sock head stop total length chunk deadline
            disconnect job sock
            body

let private serve (job: Job) =
    let m = msgAlloc RecordBytes
    if m > 0 then
        let record = msgPayloadK m
        let request = Array.zeroCreate<byte> MaxRequestBytes
        let head = Array.zeroCreate<byte> MaxHeadBytes
        let chunk = Array.zeroCreate<byte> ChunkBytes
        let mutable running = not (kIsNull record) && endpointTrySend job.Replies ReplyReady = 1
        while running do
            let size = syncUntil (endpointRecvEvent job.Requests) deadlineNever
            if size <> RecordBytes || endpointReadRecord job.Requests record (RecordBytes * 1<bytes>) <> 1 then
                running <- false
            else
                let body = transfer job record request head chunk
                if body = noFrozenBuf then running <- endpointTrySend job.Replies ReplyFailed = 1
                else
                    running <- bufFrozenSend4 job.Replies ReplyBody 0 body 0
                    bufFrozenRelease body
        msgRelease m

let private worker (job: Job) =
    bufCapStrict ()
    // A failed init has already closed the endpoint.
    if WebNet.init job.Net then
        serve job
        netCloseEndpoint job.Net
    endpointCloseRecv job.Requests |> ignore
    endpointCloseSend job.Replies |> ignore

// ---- Caller -----------------------------------------------------------------

/// Index of "boot/0" to "boot/255" in canonical decimal; -1 for any other path.
let private bootChunkIndex (path: string) =
    let prefix = "boot/"
    let digits = path.Length - prefix.Length
    if digits < 1 || digits > 3 then -1
    else
        // No leading zeros.
        let mutable ok = digits = 1 || int path.[prefix.Length] <> 48
        let mutable value = 0
        let mutable i = 0
        while ok && i < path.Length do
            if i < prefix.Length then ok <- path.[i] = prefix.[i]
            else
                let c = int path.[i]
                if c < 48 || c > 57 then ok <- false
                else value <- value * 10 + c - 48
            i <- i + 1
        if ok && value <= MaxBootChunk then value else -1

/// Only the names in the package and boot release layouts are representable.
let private fileKind (path: string) =
    if isNull path then 0
    elif path = "manifest" then FileManifest
    elif path = "manifest.sig" then FileSignature
    elif path = "boot.manifest" then FileBootManifest
    elif path = "boot.sig" then FileBootSignature
    elif bootChunkIndex path >= 0 then FileBootChunk
    elif path.Length <> ObjectPathChars then 0
    else
        let prefix = "objects/"
        let mutable ok = true
        let mutable i = 0
        while ok && i < ObjectPathChars do
            ok <- if i < prefix.Length then path.[i] = prefix.[i] else hexValue (int path.[i]) >= 0
            i <- i + 1
        if ok then FileObject else 0

let private sendRequest (lane: Lane) kind (path: string) cap =
    let receiver = endpointReceiverForSend lane.Send
    let m = if receiver > 0 then msgAlloc RecordBytes else 0
    if m <= 0 then false
    else
        let p = msgPayloadK m
        let sent =
            if kIsNull p then false
            else
                kZero p (RecordBytes * 1<bytes>)
                kWr32 p 0<bytes> kind
                kWr32 p 4<bytes> cap
                if kind = FileBootChunk then kWr32 p 8<bytes> (bootChunkIndex path)
                elif kind = FileObject then
                    for i = 0 to DigestChars / 2 - 1 do
                        let at = ObjectPathChars - DigestChars + 2 * i
                        kWr8 p ((8 + i) * 1<bytes>) ((hexValue (int path.[at]) <<< 4) ||| hexValue (int path.[at + 1]))
                endpointTrySendRecordTo lane.Send receiver p (RecordBytes * 1<bytes>) = 1
        msgRelease m
        sent

/// Fail a transfer rather than exhaust the caller's fixed-size heap.
let private heapFits length =
    let room () = int64 (gcSemispaceBytes ()) - int64 (gcUsedBytes ()) - HeapReserveBytes
    if int64 length <= room () then true
    else
        gcCollect ()
        int64 length <= room ()

let private receiveBody (lane: Lane) cap =
    let struct (ok, _, handle, _) = endpointTryRead3 lane.Receive
    let body = if ok = 1 then bufFrozenReceive lane.Receive handle else noFrozenBuf
    if body = noFrozenBuf then
        lane.Open <- false
        None
    else
        let length = bufFrozenLength body
        let data = if length >= 0 && length <= cap && heapFits length then CapRpc.frozenToBytes body else None
        bufFrozenRelease body
        data

let private fetch (lane: Lane) (path: string) (maxBytes: int) : byte[] option =
    let kind = fileKind path
    if not lane.Open || kind = 0 || maxBytes < 0 then None
    else
        // Never download what this heap could not hold.
        let cap = int (min (int64 maxBytes) (min (int64 bufMaxBytes) (int64 (gcSemispaceBytes ()))))
        if not (sendRequest lane kind path cap) then
            lane.Open <- false
            None
        else
            let reply = syncUntil (endpointRecvEvent lane.Receive) (deadlineInMs replyLimit)
            if reply = ReplyBody then receiveBody lane cap
            else
                // After a timeout, a late reply must not answer the next fetch.
                if reply <> ReplyFailed then lane.Open <- false
                None

/// Run `run` with a fetch function bound to one origin. `source` is exactly six
/// bytes: an IPv4 address in network order, then a big-endian TCP port.
///
/// `fetch path maxBytes` accepts "manifest", "manifest.sig",
/// "objects/<64 lowercase hex digits>", "boot.manifest", "boot.sig" or
/// "boot/<0..255>" and returns the complete body or None.
/// It blocks the caller, and always returns None once `run` has returned.
///
/// True iff `run` was called; false for an invalid source or when no network
/// session could be opened. The session is revoked before this returns.
let withSource (factory: WebFactory) (source: byte[]) (run: (string -> int -> byte[] option) -> unit) : bool =
    if isNull source || source.Length <> SourceBytes || not (netWebFactoryValid factory) then false
    else
        let ip = (int source.[0] <<< 24) ||| (int source.[1] <<< 16) ||| (int source.[2] <<< 8) ||| int source.[3]
        let port = (int source.[4] <<< 8) ||| int source.[5]
        if ip = 0 || port = 0 then false
        else
            let struct (requestCtl, requestTx, requestRx) = endpointCreate 16
            let struct (replyCtl, replyTx, replyRx) = endpointCreate 8
            let id =
                if int64 requestTx = 0L || int64 replyTx = 0L then 0L<procidentity>
                else
                    spawnWithEndpointWiring "package-fetch" 0 (heapSize 1048576L<bytes>) 0L<bytes> (fun child ->
                        let requests = endpointMoveRecv requestRx child false
                        let replies = endpointMoveSend replyTx child false
                        if int64 requests = 0L || int64 replies = 0L then None
                        else
                            let net = netWebDelegate factory child
                            if not (netEndpointValid net) then None
                            else Some { Requests = requests; Replies = replies; Net = net; Ip = ip; Port = port }) worker
            let lane = { Send = requestTx; Receive = replyRx; Open = false }
            let mutable ran = false
            try
                if int64 id <> 0L &&
                   syncUntil (endpointRecvEvent replyRx) (deadlineInMs startLimit) = ReplyReady then
                    lane.Open <- true
                    ran <- true
                    run (fetch lane)
            finally
                lane.Open <- false
                // Revocation also reclaims an unread body. The worker sees its
                // request lane close, closes its network endpoint and exits.
                endpointRevoke requestCtl |> ignore
                endpointRevoke replyCtl |> ignore
                if int64 id <> 0L then waitRetired id (deadlineInMs stopLimit) |> ignore
            ran

// ---- Signatures -------------------------------------------------------------

/// Ed25519 (RFC 8032) with a raw 32-byte key and a raw 64-byte signature.
/// False for any other size, a message above 256 KiB, or when out of memory.
let verify (pubkey: byte[]) (message: byte[]) (signature: byte[]) : bool =
    if isNull pubkey || isNull message || isNull signature then false
    elif pubkey.Length <> 32 || signature.Length <> 64 || message.Length > MaxMessageBytes then false
    else
        // signature at 0, key at 64, message at 96
        let h = cryptoCtxNew (96 + max 1 message.Length)
        if bufRaw h = 0 then false
        else
            // Null if the buffer is not contiguous.
            let p = bufAddrK h
            let ok =
                if kIsNull p then false
                else
                    let key = kAdd p 64<bytes>
                    let text = kAdd p 96<bytes>
                    bytesCopyIn signature p
                    bytesCopyIn pubkey key
                    bytesCopyIn message text
                    cryptoEd25519VerifyK p key text message.Length (cryptoFeatures ()) = 1
            cryptoCtxFree h
            ok
