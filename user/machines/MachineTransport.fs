module MachineTransport

// Kernel IPC lane for the machine manager. Kernel only: compiled after
// MachineProtocol.fs and before MachineServer.fs.
//
// Each direction carries one four-word frame [tag, byte length, grant, 0] and
// a frozen UTF-8 buffer granted to that channel alone. Payloads are opaque.
// A lane has one outstanding request. Any malformed frame, failed send or
// timeout closes it, so a late reply can never answer a different request.

open Units
open Base
open Ipc
open Proc

[<Literal>]
let private RequestFrame = 1
[<Literal>]
let private ReplyFrame = 2

[<Literal>]
let private MaxRequestBytes = 65536
[<Literal>]
let private MaxReplyBytes = 2097152

// Three frames fit; an honest client never has more than one in flight.
[<Literal>]
let private LaneWords = 16

// Actions run synchronously in the provider, and starting a machine is slow.
[<Literal>]
let private ReplyTimeoutMs = 30000L

type Client =
    { Req: SendEndpoint
      Resp: RecvEndpoint }

/// Stays in the process that called `wire`: only that process can revoke.
type Port =
    private
        { ReqCtl: EndpointCtl
          RespCtl: EndpointCtl
          Requests: RecvEndpoint
          Replies: SendEndpoint
          mutable Closed: bool }

/// Decode strict UTF-8 into at most maxChars UTF-16 units.
let private decodeUtf8 (raw: byte[]) (maxChars: int) : string option =
    let n: int = raw.Length
    let limit: int = if n < maxChars then n else maxChars
    let chars: char[] = Array.zeroCreate<char> limit
    let mutable count: int = 0
    let mutable i: int = 0
    let mutable ok: bool = true
    while ok && i < n do
        let first: int = int raw.[i]
        let mutable extra: int = 0
        let mutable scalar: int = first
        let mutable least: int = 0
        if first >= 0x80 then
            if first >= 0xC2 && first <= 0xDF then
                extra <- 1
                scalar <- first &&& 0x1F
                least <- 0x80
            elif first >= 0xE0 && first <= 0xEF then
                extra <- 2
                scalar <- first &&& 0x0F
                least <- 0x800
            elif first >= 0xF0 && first <= 0xF4 then
                extra <- 3
                scalar <- first &&& 0x07
                least <- 0x10000
            else ok <- false
        if ok && extra > n - i - 1 then ok <- false
        let mutable j: int = 1
        while ok && j <= extra do
            let next: int = int raw.[i + j]
            if (next &&& 0xC0) <> 0x80 then ok <- false
            else scalar <- (scalar <<< 6) ||| (next &&& 0x3F)
            j <- j + 1
        if ok && (scalar < least || scalar > 0x10FFFF || (scalar >= 0xD800 && scalar <= 0xDFFF)) then
            ok <- false
        if ok then
            let units: int = if scalar >= 0x10000 then 2 else 1
            if units > limit - count then ok <- false
            else
                if units = 1 then chars.[count] <- char scalar
                else
                    let high: int = scalar - 0x10000
                    chars.[count] <- char (0xD800 + (high >>> 10))
                    chars.[count + 1] <- char (0xDC00 + (high &&& 0x3FF))
                count <- count + units
                i <- i + extra + 1
    if not ok then None
    elif count = 0 then Some ""
    elif count = limit then Some (System.String(chars))
    else Some (System.String(Array.sub chars 0 count))

/// Send one frame without blocking. Empty text needs no buffer.
let private sendText (tx: SendEndpoint) (tag: int) (text: string) (maxChars: int) (maxBytes: int) : bool =
    if text.Length > maxChars then false
    elif text.Length = 0 then endpointTrySend4 tx tag 0 0 0 = 1
    else
        let size: int<bytes> = strByteLen text
        if size <= 0<bytes> || int size > maxBytes then false
        else
            let h: int = bufAllocPrivate size
            if h = 0 then false
            else
                // Buffers up to 2 MiB are contiguous; a scattered one has no base.
                let p: KPtr = bufAddrPtr h
                if kIsNull p || strCopyBytes text p size <> size then
                    bufRelease h
                    false
                else
                    let grant: FrozenBuf = bufFreeze h
                    if grant = noFrozenBuf then
                        bufRelease h
                        false
                    else
                        let sent: bool = bufFrozenSend4 tx tag (int size) grant 0
                        // The channel holds its own reference now.
                        bufFrozenRelease grant
                        sent

/// Take the text of a frame already read from rx. The claimed length and the
/// buffer's real length are both checked before anything is copied.
let private takeText (rx: RecvEndpoint) (size: int) (h: int) (maxChars: int) (maxBytes: int) : string option =
    if size = 0 && h = 0 then Some ""
    elif size <= 0 || size > maxBytes then None
    else
        let grant: FrozenBuf = bufFrozenReceive rx h
        if grant = noFrozenBuf then None
        else
            let raw: byte[] option =
                if bufFrozenLength grant <> size then None
                else bufFrozenBytes grant size
            bufFrozenRelease grant
            match raw with
            | Some data -> decodeUtf8 data maxChars
            | None -> None

let emptyClient : Client =
    { Req = 0L<sendendpoint>
      Resp = 0L<recvendpoint> }

/// True if the client names a lane. The lane may since have closed, in which
/// case requests on it fail. A parent can ask this of a client it has moved.
let clientAvailable (client: Client) : bool =
    int64 client.Req <> 0L && int64 client.Resp <> 0L

let closeClient (client: Client) : unit =
    if int64 client.Req <> 0L then endpointCloseSend client.Req |> ignore
    if int64 client.Resp <> 0L then endpointCloseRecv client.Resp |> ignore

/// Move both ends to dest, which cannot move them again. If this returns
/// emptyClient the caller must close the port: one end may already have moved,
/// and only the port's revoke controls can still reach it.
let moveClient (client: Client) (dest: ProcIdentity) : Client =
    if not (clientAvailable client) then
        closeClient client
        emptyClient
    else
        let req: SendEndpoint = endpointMoveSend client.Req dest false
        let resp: RecvEndpoint =
            if int64 req = 0L then 0L<recvendpoint>
            else endpointMoveRecv client.Resp dest false
        if int64 req <> 0L && int64 resp <> 0L then { Req = req; Resp = resp }
        else
            // Closes whichever ends are still ours; a moved ticket is inert here.
            closeClient client
            emptyClient

/// Send one request and wait for its reply. "" means failure. Except for text
/// that is refused before sending, every failure closes the client.
let private request (client: Client) (text: string) : string =
    if not (clientAvailable client) || text.Length = 0 || text.Length > MachineProtocol.MaxRequestChars then ""
    elif not (sendText client.Req RequestFrame text MachineProtocol.MaxRequestChars MaxRequestBytes) then
        closeClient client
        ""
    else
        let deadline: Deadline = deadlineInMs (ReplyTimeoutMs * 1L<ms>)
        let reply: string option =
            if syncUntil (EndpointReadable client.Resp) deadline <> 1 then None
            else
                let struct (tag, size, h, extra) = endpointTryRecv4 client.Resp
                if tag <> ReplyFrame || extra <> 0 then None
                else takeText client.Resp size h MachineProtocol.MaxFrameChars MaxReplyBytes
        match reply with
        | Some answer -> answer
        | None ->
            closeClient client
            ""

let closed (port: Port) : bool = port.Closed

/// Close the lane wherever the client's ends now are, waking a waiting client.
let close (port: Port) : unit =
    if not port.Closed then
        port.Closed <- true
        if int64 port.ReqCtl <> 0L then endpointRevoke port.ReqCtl |> ignore
        if int64 port.RespCtl <> 0L then endpointRevoke port.RespCtl |> ignore
        // Normally already gone. These are harmless on a revoked channel.
        if int64 port.Replies <> 0L then endpointCloseSend port.Replies |> ignore
        if int64 port.Requests <> 0L then endpointCloseRecv port.Requests |> ignore

/// Create a lane. On failure the client is empty and the port is closed.
let wire () : struct (Client * Port) =
    let struct (reqCtl, reqTx, reqRx) = endpointCreate LaneWords
    let struct (respCtl, respTx, respRx) = endpointCreate LaneWords
    let port: Port =
        { ReqCtl = reqCtl
          RespCtl = respCtl
          Requests = reqRx
          Replies = respTx
          Closed = false }
    if int64 reqTx = 0L || int64 respTx = 0L then
        close port
        struct (emptyClient, port)
    else struct ({ Req = reqTx; Resp = respRx }, port)

/// Serve at most one request without waiting. Returns true if the handler ran.
/// A reply over the limit is sent as "", which the client sees as a failure.
let poll (port: Port) (handler: string -> string) : bool =
    if port.Closed then false
    elif endpointReceiverForSend port.Replies <= 0 then
        close port
        false
    else
        let struct (tag0, size0, h0, extra0) = endpointTryRecv4 port.Requests
        // Frames are published whole. If words are waiting but a second read
        // still finds no frame, the client wrote a fragment: it would keep the
        // endpoint readable forever.
        let fragment: bool = tag0 = NOT_READY && trySync (EndpointReadable port.Requests) = 1
        let struct (tag, size, h, extra) =
            if fragment then endpointTryRecv4 port.Requests
            else struct (tag0, size0, h0, extra0)
        if tag = NOT_READY && not fragment then false
        elif tag <> RequestFrame || extra <> 0 then
            close port
            false
        else
            match takeText port.Requests size h MachineProtocol.MaxRequestChars MaxRequestBytes with
            | None ->
                close port
                false
            | Some text ->
                if text.Length = 0 then
                    close port
                    false
                else
                    let answer: string = handler text
                    // The handler may itself have closed this port.
                    if not port.Closed then
                        let reply: string = if answer.Length > MachineProtocol.MaxFrameChars then "" else answer
                        if not (sendText port.Replies ReplyFrame reply MachineProtocol.MaxFrameChars MaxReplyBytes) then
                            close port
                    true

/// Add this port to an event loop. The event yields 1 if a request was
/// dispatched (its handler may add or remove services) or the port has closed,
/// so the loop refreshes its event membership; otherwise 0. A closed port adds
/// nothing.
let addRequest (port: Port) (handler: string -> string) (events: ResizeArray<Event>) : unit =
    if not port.Closed then
        // ReceiverClosed covers a client that lost only its reply end.
        let ready: Event = Choose(EndpointReadable port.Requests, ReceiverClosed port.Replies)
        events.Add(Wrap(ready, fun _ ->
            if poll port handler || port.Closed then 1 else 0))

/// Pump the actor's requests over this lane, blocking for each reply. An actor
/// without a client is never sent these words.
let pump (client: Client) (send: int64 -> int64) (status: int64) : int64 =
    if clientAvailable client then MachineProtocol.pump (request client) send status
    else status
