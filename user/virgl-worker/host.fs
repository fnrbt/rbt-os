module VirglWorkerHost

open Rbt.Stdlib

// Client side of one VM's VirGL translator. The port is a pair of endpoints whose other
// ends belong to the broker in server.fs. It can be moved, but never shared.
//
// The client sees only VGW1 bytes, opaque lease numbers, and image buffers that arrive
// attached to a record. Nothing here names a GPU object, a grant or another client.

// ---- wire format, shared with the broker -------------------------------------
//   exchange: exchangeTag, byte length, frozen grant, serial
//   image:    imageTag, lease, 0, serial
//   reply:    12-byte record of serial, kind and value, with any buffer attached
// Serials are contiguous from 1, and one request is outstanding at a time.

let exchangeTag = 1
let imageTag = 2

// Room for one request of four words, or one reply of a length and three words.
let ringWords = 8
let recordBytes = 12<bytes>

/// value = byte length of the attached VGW1 reply.
let replyKind = 1
/// value = lease of the attached image.
let imageKind = 2
/// value = lease that names no published image.
let missingKind = 3

// The broker announces itself once with these words. They are not a record, because a
// record needs a receiver with a serial, and the boot context has none. The last word on
// the wire is servingWord3 ||| flags, where HvGpuVirgl.isValidWorkerProfile flags.
let servingWord0 = 0x31574756
let servingWord1 = 0x56524553
let servingWord2 = 0x494E4721
let servingWord3 = 0x56504700

// ---- VGW1 framing ------------------------------------------------------------

let magic = 0x31574756u
let headerBytes = 32
/// The header, then the status.
let replyHeaderBytes = 36
let maxRequest = 16 * 1024 * 1024
let maxReply = 8 * 1024 * 1024 + 36

let readWord (data: byte[]) (offset: int) : uint32 =
    uint32 data.[offset] ||| (uint32 data.[offset + 1] <<< 8) |||
    (uint32 data.[offset + 2] <<< 16) ||| (uint32 data.[offset + 3] <<< 24)

let writeWord (data: byte[]) (offset: int) (value: uint32) : unit =
    for i = 0 to 3 do data.[offset + i] <- byte ((value >>> (8 * i)) &&& 0xFFu)

let private requestFramed (request: byte[]) : bool =
    request.Length >= headerBytes && request.Length <= maxRequest && readWord request 0 = magic &&
    readWord request 28 = uint32 (request.Length - headerBytes)

// A reply repeats the first seven words of its request.
let private replyFramed (request: byte[]) (reply: byte[]) : bool =
    let mutable same = reply.Length >= replyHeaderBytes
    let mutable i = 0
    while same && i < 7 do
        same <- readWord reply (i * 4) = readWord request (i * 4)
        i <- i + 1
    same && readWord reply 28 = uint32 (reply.Length - headerBytes)

// ---- limits ------------------------------------------------------------------

/// How long a client waits for a new broker. The broker gives up a little earlier.
let startupLimit = 35000L<ms>
// Longer than the broker's own limit, so that its verdict normally arrives first.
let private exchangeLimit = 13000L<ms>
let private imageLimit = 2000L<ms>

// ---- port --------------------------------------------------------------------

type Port = private {
    Requests: SendEndpoint
    Replies: RecvEndpoint
    RequestCtl: EndpointCtl // these two work only in the process that made the port
    ReplyCtl: EndpointCtl
    mutable Serving: bool
    mutable Peer: int    // process serial of the broker that announced itself, or 0
    mutable Profile: int // the flags it announced, or -1
    mutable Busy: bool
    mutable Closed: bool
    mutable Serial: int }

/// Wrap the client halves of a broker's rings. For server.fs only.
let create (requests: SendEndpoint) (replies: RecvEndpoint) (requestCtl: EndpointCtl) (replyCtl: EndpointCtl) : Port =
    { Requests = requests; Replies = replies; RequestCtl = requestCtl; ReplyCtl = replyCtl
      Serving = false; Peer = 0; Profile = -1; Busy = false; Closed = false; Serial = 0 }

let private disconnect (port: Port) : unit =
    if not port.Closed then
        port.Closed <- true
        endpointCloseSend port.Requests |> ignore
        endpointCloseRecv port.Replies |> ignore

/// Give up the port, which ends the broker. Harmless on a port that has moved.
let close (port: Port) : unit = disconnect port

/// End the broker for good. In the process that made the port, this works even after
/// the port has moved. Anywhere else it is the same as close.
let revoke (port: Port) : unit =
    disconnect port
    endpointRevoke port.RequestCtl |> ignore
    endpointRevoke port.ReplyCtl |> ignore

// Collect the announcement, without blocking. Anything else in its place is fatal. The
// author comes from the reply ring, because move may already have given Requests away. It
// is read before the words: a ring that holds them cannot change hands.
let private collectServing (port: Port) : unit =
    if not port.Serving && not port.Closed then
        let peer = endpointSenderForRecv port.Replies
        let struct (a, b, c, d) = endpointTryRecv4 port.Replies
        let flags = d ^^^ servingWord3
        if a = servingWord0 && b = servingWord1 && c = servingWord2 &&
           HvGpuVirgl.isValidWorkerProfile flags && peer > 0 then
            port.Peer <- peer
            port.Profile <- flags
            port.Serving <- true
        elif a <> NOT_READY then disconnect port

// Both rings still end at the broker that announced itself. The kernel keeps the sender's
// identity after the sender closes, so the reply ring must also be silent: between two
// requests it is readable only at its end, or for a word that nobody asked for.
let private peerHolds (port: Port) : bool =
    port.Peer > 0 && endpointReceiverForSend port.Requests = port.Peer &&
    endpointSenderForRecv port.Replies = port.Peer &&
    (port.Busy || not (evtReady (EndpointReadable port.Replies)))

/// True if the broker has verified its render lane and its translator, and still runs.
/// Does not block.
let ready (port: Port) : bool =
    collectServing port
    if port.Serving && not port.Closed && not (peerHolds port) then disconnect port
    port.Serving && not port.Closed

/// The flags that the broker announced (see HvGpuVirgl.isValidWorkerProfile), or -1 unless the port is ready.
/// Does not block.
let acceleratedProfile (port: Port) : int = if ready port then port.Profile else -1

/// Block until ready, or until the broker ends or the deadline passes. Not for the
/// boot context, which cannot block.
let awaitServing (port: Port) (deadline: Deadline) : bool =
    if ready port then true
    elif port.Closed then false
    else
        // The announcement is queued whole, so one wake is enough to decide.
        syncUntil (EndpointReadable port.Replies) deadline |> ignore
        ready port

/// Block until the broker has announced that its render lane and its translator are both
/// ready, for at most startupLimit. Any word on cancel, or its end, cancels the wait and
/// is left there for its owner. Cancellation wins over a broker that is ready at the same
/// time. False is final: the port is closed. Not for the boot context, which cannot block.
let awaitServingOrCancel (port: Port) (cancel: RecvEndpoint) : bool =
    let cancelled () = evtReady (EndpointReadable cancel)
    if not (cancelled ()) && not (ready port) && not port.Closed then
        // As in awaitServing, one wake is enough to decide.
        let event = Choose (EndpointReadable cancel, EndpointReadable port.Replies)
        syncUntil event (deadlineInMs startupLimit) |> ignore
    let serving = ready port
    if serving && not (cancelled ()) then true
    else
        disconnect port
        false

/// Move an idle port to a child. With onward, the child may move it again. After None
/// the caller's port may be unusable: close it and do not start the child.
let move (child: ProcIdentity) (onward: bool) (port: Port) : Port option =
    if port.Closed || port.Busy then None
    else
        let tx = endpointMoveSend port.Requests child onward
        let first = endpointMoveRecv port.Replies child onward
        // As in Render.move: a ring that holds the announcement cannot move. It comes
        // only once, so collect it here and the second attempt is final.
        let rx =
            if int64 first <> 0L || port.Serving then first
            else
                collectServing port
                if port.Serving then endpointMoveRecv port.Replies child onward else first
        if int64 tx <> 0L && int64 rx <> 0L then
            let moved =
                { Requests = tx; Replies = rx; RequestCtl = port.RequestCtl; ReplyCtl = port.ReplyCtl
                  Serving = port.Serving; Peer = port.Peer; Profile = port.Profile
                  Busy = false; Closed = false; Serial = port.Serial }
            port.Closed <- true // Its rights are gone, so there is nothing left to close.
            Some moved
        else None

// ---- buffers -----------------------------------------------------------------

// An immutable copy for the caller to own, or noFrozenBuf. The caller bounds the length.
let internal freeze(data: byte[]) : FrozenBuf =
    let h = bufAllocTry data.Length
    if h <= 0 then noFrozenBuf
    else
        let mutable offset = 0
        let mutable ok = true
        while ok && offset < data.Length do
            let count = min (data.Length - offset) (bufSpan h offset)
            let target = if count > 0 then bufAtPtr h offset count else kptrNull
            if kIsNull target then ok <- false
            else
                kCopyArrayBytes target data offset count
                offset <- offset + count
        let frozen = if ok then bufFreeze h else noFrozenBuf
        if frozen = noFrozenBuf then bufRelease h
        frozen

// The first length bytes of a buffer held by this process.
let private copyOut (h: int) (length: int) : byte[] option =
    if bufSpan h 0 >= length then
        let source = bufAtPtr h 0 length
        if kIsNull source then None else Some (Rt.bytesCopyOut source (length * 1<bytes>))
    else
        let data = Array.zeroCreate<byte> length
        let mutable offset = 0
        let mutable ok = true
        while ok && offset < length do
            let count = min (length - offset) (bufSpan h offset)
            let source = if count > 0 then bufAtPtr h offset count else kptrNull
            if kIsNull source then ok <- false
            else
                Array.blit (Rt.bytesCopyOut source (count * 1<bytes>)) 0 data offset count
                offset <- offset + count
        if ok then Some data else None

// ---- requests ----------------------------------------------------------------

let private lost = 0

// Take the reply that is ready: struct (kind, value, buffer), where the caller owns the
// buffer. Kind lost means that there is no valid reply to this serial.
let private receive (port: Port) (serial: int) : struct (int * int * int) =
    if endpointTryRecv port.Replies <> int recordBytes then struct (lost, 0, 0)
    else
        // Without a message, a null body still consumes the record and its buffer.
        let m = msgAlloc (int recordBytes)
        let body = if m > 0 then msgPayloadK m else kptrNull
        let struct (status, handle) = endpointReadRecordBuf port.Replies body recordBytes
        let copied = status = 1 && m > 0
        let echoed = if copied then kRd32 body 0<bytes> else 0
        let kind = if copied then kRd32 body 4<bytes> else lost
        let value = if copied then kRd32 body 8<bytes> else 0
        if m > 0 then msgRelease m
        if copied && echoed = serial then struct (kind, value, handle)
        else
            if handle > 0 then bufRelease handle
            struct (lost, 0, 0)

// Send one request with the next serial, and wait for its reply. The caller closes the
// port after lost: a late reply must never answer a later request.
let private call (port: Port) (limit: int64<ms>) (send: int -> bool) : struct (int * int * int) =
    if port.Serial = 2147483647 then struct (lost, 0, 0)
    else
        let serial = port.Serial + 1
        port.Serial <- serial
        if not (send serial) then struct (lost, 0, 0)
        elif syncUntil (EndpointReadable port.Replies) (deadlineInMs limit) <> 1 then
            putS "[VGW1] client timeout\n"
            struct (lost, 0, 0)
        else receive port serial

let private exchangeFramed (port: Port) (request: byte[]) : byte[] option =
    let grant = freeze request
    if grant = noFrozenBuf then None
    else
        let struct (kind, length, handle) =
            call port exchangeLimit (fun serial ->
                bufFrozenSend4 port.Requests exchangeTag request.Length grant serial)
        // The queued grant had a reference of its own.
        bufFrozenRelease grant
        let reply =
            if kind = replyKind && handle > 0 && length >= replyHeaderBytes && length <= maxReply && bufLen handle = length
            then copyOut handle length
            else None
        if handle > 0 then bufRelease handle
        match reply with
        | Some bytes when replyFramed request bytes -> reply
        | _ -> None

/// Run one VGW1 request and return its reply, which repeats the request's header. Blocks,
/// for a bounded time. None is final: the port is closed, and the broker ends with it.
let exchange (port: Port) (request: byte[]) : byte[] option =
    if port.Busy || port.Closed then None
    elif not (requestFramed request) || not (awaitServing port (deadlineInMs startupLimit)) then
        disconnect port
        None
    else
        port.Busy <- true
        let reply = exchangeFramed port request
        port.Busy <- false
        if reply.IsNone then disconnect port
        reply

/// A new reference to the image that a successful PRESENT named, or 0 if the lease is not
/// live. The caller owns it, must check it with vgpuImageFits, and must release it. The
/// broker keeps the lease either way.
let image (port: Port) (lease: uint32) : int =
    if lease = 0u || lease > 0x7FFFFFFFu || port.Busy || not (ready port) then 0
    else
        port.Busy <- true
        let struct (kind, value, handle) =
            call port imageLimit (fun serial -> endpointTrySend4 port.Requests imageTag (int lease) 0 serial = 1)
        port.Busy <- false
        if kind = imageKind && value = int lease && handle > 0 then handle
        else
            if handle > 0 then bufRelease handle
            if kind <> missingKind || value <> int lease || handle > 0 then disconnect port
            0
