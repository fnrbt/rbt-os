[<AutoOpen>]
module WindowTransport

open Presentation

let GPU_SURF_CREATE  = 12
let GPU_SURF_PRESENT = 13
let GPU_SURF_MOVE    = 14
let GPU_SURF_DESTROY = 15
let GPU_SURF_PRESENT_ZC = 21
let GPU_DEMO_REAPED = 18
let GPU_DEMO_REPORT = 19

// Graphics lanes are provisioned by the composer, not opened by handle
// lookup. The client gets one transmit ticket and only its own receive
// tickets, never the controller or the provider side of any lane.
[<Struct>]
type GpuPort = private {
    Send: SendEndpoint
    Reply: RecvEndpoint
    Events: RecvEndpoint
    // App half of a clipboard lane, or zeros. Only gpuGrantPaste sets it.
    PasteSend: SendEndpoint
    PasteReply: RecvEndpoint }

let gpuNoPort : GpuPort =
    { Send = 0L<sendendpoint>; Reply = 0L<recvendpoint>; Events = 0L<recvendpoint>
      PasteSend = 0L<sendendpoint>; PasteReply = 0L<recvendpoint> }
let gpuPortAvailable (port: GpuPort) = int64 port.Send <> 0L && int64 port.Reply <> 0L

let private gpuClosePasteLane (tx: SendEndpoint) (rx: RecvEndpoint) =
    if int64 tx <> 0L then endpointCloseSend tx |> ignore
    if int64 rx <> 0L then endpointCloseRecv rx |> ignore

let gpuClosePort (port: GpuPort) =
    gpuClosePasteLane port.PasteSend port.PasteReply
    if int64 port.Send <> 0L then endpointCloseSend port.Send |> ignore
    if int64 port.Reply <> 0L then endpointCloseRecv port.Reply |> ignore
    if int64 port.Events <> 0L then endpointCloseRecv port.Events |> ignore

let private gpuGraphicsOnly (port: GpuPort) : GpuPort =
    { port with PasteSend = 0L<sendendpoint>; PasteReply = 0L<recvendpoint> }

/// Close the clipboard lane, if any, and keep the graphics lanes. Only the result may be
/// used afterwards.
let gpuWithoutPaste (port: GpuPort) : GpuPort =
    gpuClosePasteLane port.PasteSend port.PasteReply
    gpuGraphicsOnly port

/// Take the clipboard lane, if any, out of a port before the port moves. The caller owns
/// both results. The graphics lanes are unaffected.
let gpuSplitPaste (port: GpuPort) : struct (GpuPort * Wire.Channel<unit> option) =
    if int64 port.PasteSend <> 0L && int64 port.PasteReply <> 0L then
        struct (gpuGraphicsOnly port, Some (WireIpc.pair<unit> port.PasteSend port.PasteReply))
    else struct (gpuWithoutPaste port, None)

let private gpuTransferPort (port: GpuPort) (identity: ProcIdentity) keepTransfer =
    if not (gpuPortAvailable port) then gpuNoPort
    else
        let moved =
            { Send = endpointMoveSend port.Send identity keepTransfer
              Reply = endpointMoveRecv port.Reply identity keepTransfer
              Events = if int64 port.Events = 0L then port.Events else endpointMoveRecv port.Events identity keepTransfer
              PasteSend =
                  if int64 port.PasteSend = 0L then port.PasteSend
                  else endpointMoveSend port.PasteSend identity keepTransfer
              PasteReply =
                  if int64 port.PasteReply = 0L then port.PasteReply
                  else endpointMoveRecv port.PasteReply identity keepTransfer }
        if gpuPortAvailable moved && (int64 port.Events = 0L || int64 moved.Events <> 0L) &&
           (int64 port.PasteSend = 0L || int64 moved.PasteSend <> 0L) &&
           (int64 port.PasteReply = 0L || int64 moved.PasteReply <> 0L) then moved
        else
            gpuClosePort port
            gpuNoPort

// A composer may delegate onward; the actual client gets no transfer right.
let gpuMovePort port identity = gpuTransferPort port identity true
let gpuBindPort port identity = gpuTransferPort port identity false

// A framebuffer gets neither input nor the clipboard.
let gpuBindFramebufferPort (port: GpuPort) identity =
    if int64 port.Events <> 0L then endpointCloseRecv port.Events |> ignore
    gpuBindPort { gpuWithoutPaste port with Events = 0L<recvendpoint> } identity

/// Delegated Render/1 sessions over an ordinary shared-memory channel, between an
/// app and its desktop and between that desktop and the compositor with the render
/// workers. An envelope passes through unchanged. What comes back is a lease key,
/// never pixels, a buffer or a device resource. Nothing here needs a window.
///
/// One request is in flight per channel, and every wait has a deadline. A malformed
/// record, another peer, a timeout or a closed lane ends the session.
module RenderGuest =
    /// The Render contract. Knowing it conveys no authority.
    let role : Environment.Role = { Id = 21; Version = 1; Rights = 1 }

    // Draw: serial, width and height, with the envelope attached. End: no words.
    // Reply: the negated operation, then the serial (0 for End) and a result.
    let private abi = 0x5252454E44455231L
    let private drawId = 1
    let private endId = 2

    // Results other than a positive key.
    let internal ended = -1    // the session is over
    let internal notReady = 0  // nothing was drawn; the same serial may be sent again
    let internal finished = 1  // answer to End
    let private broken = -2    // the channel is unusable; never sent

    // An app waits longer than its desktop, which waits longer than the host's
    // own bound on one frame.
    let private appLimit = 12000
    let private relayLimit = 10000

    type internal Request =
        | Draw of serial: int * width: int * height: int * envelope: int
        | End

    // The caller still owns the frame and its envelope.
    let internal decode (frame: Wire.Frame) : Request option =
        if Wire.abi frame <> abi then None
        elif Wire.id frame = drawId && Wire.count frame = 3 && Wire.kind frame = 1 then
            Some (Draw (Wire.word frame 0, Wire.word frame 1, Wire.word frame 2, WireIpc.handle (Wire.buffer frame)))
        elif Wire.id frame = endId && Wire.count frame = 0 && Wire.kind frame = 0 then Some End
        else None

    let internal reply (request: Request) (result: int) : Wire.Frame =
        let struct (id, serial) =
            match request with
            | Draw (serial, _, _, _) -> struct (drawId, serial)
            | End -> struct (endId, 0)
        let frame = Wire.create abi -id 2
        Wire.put frame 0 serial
        Wire.put frame 1 result
        frame

    /// May this be the next draw of a session? The contents stay opaque.
    let internal admits expected serial width height envelope =
        let length = bufLen envelope
        not (vgpuIsImage envelope) && Render.validEnvelopeLength length &&
        renderAdmits expected serial (renderGpu1TargetBytes width height) length

    // One request and its reply. The frame keeps the caller's reference.
    let private exchange (link: Wire.Transport) (frame: Wire.Frame) serial : int =
        match link.Request frame with
        | None -> broken
        | Some answer ->
            let valid =
                Wire.abi answer = abi && Wire.id answer = -(Wire.id frame) && Wire.kind answer = 0 &&
                Wire.count answer = 2 && Wire.word answer 0 = serial && Wire.word answer 1 >= ended
            let result = if valid then Wire.word answer 1 else broken
            WireIpc.discard answer
            result

    let private closePair (tx: SendEndpoint) (rx: RecvEndpoint) =
        endpointCloseSend tx |> ignore
        endpointCloseRecv rx |> ignore

    // The process at the other end of both lanes, or 0.
    let private peerOf (tx: SendEndpoint) (rx: RecvEndpoint) =
        let peer = endpointReceiverForSend tx
        if peer > 0 && endpointSenderForRecv rx = peer then peer else 0

    // ---- the app ----------------------------------------------------------------

    type Client = private { Link: Wire.Transport; Tx: SendEndpoint; Rx: RecvEndpoint; mutable Serial: int }

    /// Close the channel, which ends the session and drops its images.
    let close (c: Client) : unit =
        c.Serial <- 0
        closePair c.Tx c.Rx

    /// Takes over the channel, whose ends this process must already hold.
    let connect (channel: Wire.Channel<unit>) : Client =
        let struct (tx, rx) = WireIpc.endpoints channel
        let c = { Link = WireIpc.transport tx rx appLimit; Tx = tx; Rx = rx; Serial = 1 }
        if peerOf tx rx = 0 then close c
        c

    /// Serial of the next draw, from 1. 0 = the session is over.
    let next (c: Client) : int = c.Serial

    // The rest of the last page is shared too, and may be recycled memory.
    let private fill envelope (source: KPtr) length =
        let mutable offset = 0
        let mutable ok = true
        while ok && offset < length do
            let count = min (length - offset) (bufSpan envelope offset)
            let target = if count > 0 then bufAtPtr envelope offset count else kptrNull
            ok <- not (kIsNull target)
            if ok then
                kCopy target (kAdd source (offset * 1<bytes>)) (count * 1<bytes>)
                offset <- offset + count
        bufFill envelope length (bufCap envelope - length) 0
        ok

    /// Draw the Render/1 envelope of length bytes at frame, encoded for serial
    /// next c. Returns the lease key of a finished GPU image of this size, or 0.
    /// After 0, next tells whether the same serial may be tried again. A session
    /// keeps its last three images, or fewer above 96 MiB.
    let draw (c: Client) (width: int) (height: int) (frame: KPtr) (length: int) : int =
        if c.Serial <= 0 || kIsNull frame || not (Render.validEnvelopeLength length) ||
           not (renderAdmits c.Serial c.Serial (renderGpu1TargetBytes width height) length) then 0
        else
            let envelope = bufAllocTry length
            if envelope = 0 then 0
            else
                let serial = c.Serial
                let result =
                    if not (fill envelope frame length) then notReady
                    else
                        let request = Wire.create abi drawId 3
                        Wire.put request 0 serial
                        Wire.put request 1 width
                        Wire.put request 2 height
                        Wire.attachBuffer request (WireIpc.share envelope)
                        exchange c.Link request serial
                bufRelease envelope
                if result > 0 then
                    c.Serial <- serial + 1
                    result
                else
                    if result <> notReady then close c
                    0

    // ---- marker of a window that shows a lease ------------------------------------

    let private markerMagic = 0x4B4D3352 // "R3MK"
    let private markerVersion = 1
    let private markerBytes = 20

    /// Fill a tightly packed, contiguous window frame of width * height * 4 bytes
    /// with a reference to a lease: magic, version, key, width, height, then zeros.
    /// Only a desktop which delegated the lease to this window's owner honors it.
    let paint (frame: KPtr) (width: int) (height: int) (key: int) : unit =
        let bytes = renderGpu1TargetBytes width height
        if not (kIsNull frame) && bytes > 0 then
            kZero frame (bytes * 1<bytes>)
            if key > 0 && bytes >= markerBytes then
                kWr32 frame 4<bytes> markerVersion
                kWr32 frame 8<bytes> key
                kWr32 frame 12<bytes> width
                kWr32 frame 16<bytes> height
                kWr32 frame 0<bytes> markerMagic

    /// The key in a frame of this size, 0 if it holds ordinary pixels, or -1 for a
    /// malformed marker. This only reads a claim: see holds.
    let internal marker buf stride width height : int =
        if bufRd32 buf 0 <> markerMagic then 0
        else
            let version = bufRd32 buf 4
            let key = bufRd32 buf 8
            if version = markerVersion && key > 0 && stride = width * 4 &&
               renderGpu1TargetBytes width height >= markerBytes &&
               bufRd32 buf 12 = width && bufRd32 buf 16 = height then key
            else -1

    // ---- the desktop between them ---------------------------------------------------

    [<NoEquality; NoComparison>]
    type Delegation = private {
        RootSend: SendEndpoint
        RootReceive: RecvEndpoint
        RootLink: Wire.Transport
        App: Wire.Channel<unit>
        Requests: RecvEndpoint
        Replies: SendEndpoint
        RequestCtl: EndpointCtl
        ReplyCtl: EndpointCtl
        mutable Peer: int            // app serial, fixed by its first request
        mutable Expected: int
        mutable Leases: RenderLease[] // same policy as the issuer; no images
        mutable Begun: bool          // the root may hold a session
        mutable Closed: bool }

    // Each root serves one delegation at a time. Tickets are unique, so an entry
    // copied into a child process matches nothing there.
    let mutable private active : Delegation list = []

    /// Idempotent. Closes the app's lane, even one that was never handed over, and
    /// has the root end the session and drop its images. The root channel stays
    /// open for the next delegation, unless the root does not answer.
    let retire (d: Delegation) : unit =
        if not d.Closed then
            d.Closed <- true
            d.Leases <- [||]
            // Once the app's pair has moved, only these halves are still ours.
            if not (endpointRevoke d.RequestCtl) then endpointCloseRecv d.Requests |> ignore
            if not (endpointRevoke d.ReplyCtl) then endpointCloseSend d.Replies |> ignore
            if d.Begun then
                d.Begun <- false
                if exchange d.RootLink (Wire.create abi endId 0) 0 <> finished then closePair d.RootSend d.RootReceive
            active <- List.filter (fun (other: Delegation) -> not other.Closed) active

    /// Open a private lane for one app on this desktop's root channel, or None if
    /// the root is closed or already delegated. Its session starts at serial 1.
    let delegatePort (parent: Wire.Channel<unit>) : Delegation option =
        let struct (tx, rx) = WireIpc.endpoints parent
        let mutable busy = false
        for d in active do
            if d.RootSend = tx || d.RootReceive = rx then busy <- true
        if busy || peerOf tx rx = 0 then None
        else
            let struct (requestCtl, request, requests) = endpointCreate 32
            let struct (replyCtl, replies, answer) = endpointCreate 32
            if int64 requestCtl = 0L || int64 replyCtl = 0L then
                endpointRevoke requestCtl |> ignore
                endpointRevoke replyCtl |> ignore
                None
            else
                let d =
                    { RootSend = tx; RootReceive = rx; RootLink = WireIpc.transport tx rx relayLimit
                      App = WireIpc.pair<unit> request answer
                      Requests = requests; Replies = replies; RequestCtl = requestCtl; ReplyCtl = replyCtl
                      Peer = 0; Expected = 1; Leases = [||]; Begun = false; Closed = false }
                active <- d :: active
                Some d

    /// The app's channel, to move to it once, before first use.
    let port (d: Delegation) : Wire.Channel<unit> = d.App

    /// Did this delegation obtain this lease, at this size, and still keep it?
    let internal holds (d: Delegation) key width height =
        not d.Closed && (renderLeaseFind d.Leases key width height).IsSome

    // The root's answer to a draw already checked here. The same buffer goes on.
    let private relay (d: Delegation) (frame: Wire.Frame) serial width height =
        d.Begun <- true
        let result = exchange d.RootLink frame serial
        if result = broken then
            // There is nobody left to tell about the end.
            d.Begun <- false
            closePair d.RootSend d.RootReceive
        elif result > 0 then
            let lease = { LeaseKey = result; LeaseSerial = serial; LeaseW = width; LeaseH = height
                          LeaseImage = 0; LeaseShown = false }
            let struct (kept, _) = renderLeaseAdd d.Leases lease
            d.Leases <- kept
            d.Expected <- serial + 1
        result

    let private onRequest (d: Delegation) length =
        let peer = endpointSenderForRecv d.Requests
        // Both lanes must belong to the same process, and stay with it.
        if length <= 0 || peer <= 0 || endpointReceiverForSend d.Replies <> peer ||
           (d.Peer <> 0 && d.Peer <> peer) then retire d
        else
            d.Peer <- peer
            match WireIpc.receive d.Requests length with
            | None -> retire d
            | Some frame ->
                let answered =
                    match decode frame with
                    | Some (Draw (serial, width, height, envelope) as request)
                        when admits d.Expected serial width height envelope ->
                        let result = relay d frame serial width height
                        result >= notReady && WireIpc.trySend d.Replies peer (reply request result)
                    // An app ends its session by closing its lane.
                    | _ -> false
                WireIpc.discard frame
                if not answered then retire d

    /// Offer this delegation's events. Each does its own work, which may wait for
    /// the root within its deadline, and yields 1 once the delegation has ended:
    /// the owner must then collect again.
    let addRequests (d: Delegation) (events: ResizeArray<Event>) : unit =
        let add source (handler: int -> unit) =
            events.Add(Wrap(source, fun value ->
                if not d.Closed then handler value
                if d.Closed then 1 else 0))
        if not d.Closed then
            add (endpointRecvEvent d.Requests) (onRequest d)
            add (ReceiverClosed d.Replies) (fun _ -> retire d)
            add (ReceiverClosed d.RootSend) (fun _ -> retire d)

/// OS bindings of PasteProtocol: one app's clipboard over a lane of its own. The lane
/// names no window, and holding it conveys no graphics rights.
module PasteWire =
    // The compositor may itself have to ask the clipboard's owner. A timeout ends the lane.
    let private replyLimit = 12000

    // At most Paste.maxBytes, so an ordinary allocation is contiguous.
    let private pack (data: byte[]) : Wire.SharedBuffer option =
        let length = data.Length
        let buffer = if length >= 1 && length <= Paste.maxBytes then bufAllocTry length else 0
        if buffer = 0 then None
        else
            let target = bufAtPtr buffer 0 length
            if kIsNull target then
                bufRelease buffer
                None
            else
                kCopyArrayBytes target data 0 length
                // The rest of the last page is shared too, and may be recycled memory.
                bufFill buffer length (bufCap buffer - length) 0
                Some (WireIpc.share buffer)

    // The sender can still write to the buffer, so only the copy may be validated.
    let private unpack (shared: Wire.SharedBuffer) : byte[] option =
        let buffer = WireIpc.handle shared
        let length = bufLen buffer
        if vgpuIsImage buffer || length < 1 || length > Paste.maxBytes || bufSpan buffer 0 < length then None
        else
            let source = bufAtPtr buffer 0 length
            if kIsNull source then None else Some (Rt.bytesCopyOut source (length * 1<bytes>))

    /// Takes over the channel, whose ends this process must already hold and whose other
    /// ends must already be with the server. Paste.close closes it.
    let connect (channel: Wire.Channel<unit>) : Paste.Client =
        let struct (tx, rx) = WireIpc.endpoints channel
        PasteProtocol.connect (WireIpc.transport tx rx replyLimit) pack unpack (fun () ->
            endpointCloseSend tx |> ignore
            endpointCloseRecv rx |> ignore)

    /// Owns both of its lane halves and the pending ticket, but not the resolved client.
    [<NoEquality; NoComparison>]
    type Server = private {
        Requests: RecvEndpoint
        Replies: SendEndpoint
        Protocol: PasteProtocol.Server
        mutable Peer: int            // spawn serial of the app, fixed by its first request
        mutable Closed: bool }

    let internal create (requests: RecvEndpoint) (replies: SendEndpoint) (resolve: unit -> Paste.Client option) : Server =
        { Requests = requests; Replies = replies; Protocol = PasteProtocol.createServer resolve pack unpack
          Peer = 0; Closed = false }

    /// Call on every change of focus. Cancels the pending ticket and voids any prepared
    /// offer or request. The lane stays open.
    let invalidate (s: Server) : unit = PasteProtocol.invalidate s.Protocol

    /// Idempotent. Cancels the pending ticket and closes the lane, with any queued record.
    let close (s: Server) : unit =
        if not s.Closed then
            s.Closed <- true
            PasteProtocol.closeServer s.Protocol
            endpointCloseRecv s.Requests |> ignore
            endpointCloseSend s.Replies |> ignore

    /// Has the lane ended, by close, a violation or the loss of the app?
    let closed (s: Server) : bool = s.Closed

    let private onRequest (s: Server) length =
        let peer = endpointSenderForRecv s.Requests
        // Both halves must belong to the same process, and stay with it. That need not be
        // the process which draws the window.
        if length <= 0 || peer <= 0 || endpointReceiverForSend s.Replies <> peer ||
           (s.Peer <> 0 && s.Peer <> peer) then close s
        else
            s.Peer <- peer
            match WireIpc.receive s.Requests length with
            | None -> close s
            | Some frame ->
                let reply = PasteProtocol.serve s.Protocol frame
                WireIpc.discard frame
                let answered =
                    match reply with
                    | None -> false
                    | Some answer ->
                        let sent = not s.Closed && WireIpc.trySend s.Replies peer answer
                        WireIpc.discard answer
                        sent
                if not answered then close s

    /// Offer this lane's events. Each does its own work and yields 1 once the lane has
    /// closed: the owner must then collect again.
    let addRequests (s: Server) (events: ResizeArray<Event>) : unit =
        let add source (handler: int -> unit) =
            events.Add(Wrap(source, fun value ->
                if not s.Closed then handler value
                if s.Closed then 1 else 0))
        if not s.Closed then
            add (endpointRecvEvent s.Requests) (onRequest s)
            add (ReceiverClosed s.Replies) (fun _ -> close s)

[<Struct>]
type GpuServerPort = {
    Request: RecvEndpoint
    Response: SendEndpoint
    Output: SendEndpoint
    // Host half of a render channel, or zeros. Independent of the window lanes: its
    // peer may be another process, such as a VM bridge.
    RenderRequests: RecvEndpoint
    RenderReplies: SendEndpoint
    // Server half of a clipboard lane, or zeros. Only gpuGrantPaste sets it.
    PasteRequests: RecvEndpoint
    PasteReplies: SendEndpoint
    // A guest desktop's own delegation to this window's owner. Never moves.
    RenderApp: RenderGuest.Delegation option
    Grant: Grant
    // The client is a trusted NativeInput adapter: it gets input sessions and may
    // present candidates. Only the composer sets this, never a client.
    CanPresentCandidates: bool
    AppTitle: string
    Marking: struct (string * uint32) option
    X: int
    Y: int
}

let private gpuNoServerPort =
    { Request = 0L<recvendpoint>; Response = 0L<sendendpoint>; Output = 0L<sendendpoint>
      RenderRequests = 0L<recvendpoint>; RenderReplies = 0L<sendendpoint>
      PasteRequests = 0L<recvendpoint>; PasteReplies = 0L<sendendpoint>; RenderApp = None
      Grant = Grant.Window; CanPresentCandidates = false; AppTitle = ""; Marking = None; X = 0; Y = 0 }

let wireGraphics grant title x y enabled =
    if not enabled then struct (gpuNoPort, gpuNoServerPort)
    else
        // A 64-byte record also needs a length word and an empty ring slot.
        let struct (reqCtl, req, serverReq) = endpointCreate 32
        let struct (respCtl, serverResp, resp) = endpointCreate 16
        let struct (evCtl, serverEv, ev) =
            if hasEvents grant then endpointCreate 512 else struct (0L<endpointctl>, 0L<sendendpoint>, 0L<recvendpoint>)
        if int64 req = 0L || int64 resp = 0L || (hasEvents grant && int64 ev = 0L) then
            if int64 reqCtl <> 0L then endpointRevoke reqCtl |> ignore
            if int64 respCtl <> 0L then endpointRevoke respCtl |> ignore
            if int64 evCtl <> 0L then endpointRevoke evCtl |> ignore
            struct (gpuNoPort, gpuNoServerPort)
        else
            struct ({ gpuNoPort with Send = req; Reply = resp; Events = ev },
                    { gpuNoServerPort with
                        Request = serverReq; Response = serverResp; Output = serverEv
                        Grant = grant; AppTitle = title; X = x; Y = y })

// The marking belongs to the host endpoint, never to a client surface request.
let gpuMarkLinuxPort (port: GpuServerPort) label accent =
    { port with Marking = Some (struct (label, 0xff000000u ||| accent)) }

let wireWindow title x y enabled = wireGraphics Grant.Window title x y enabled
let wireWindowFactory title x y enabled = wireGraphics Grant.WindowFactory title x y enabled

/// Let this window's app use the clipboard. Only for the trusted composer, on a freshly
/// wired pair, before either port moves. Both ports come back unchanged if the pair is
/// unusable or already granted, or if there are no endpoints left.
let gpuGrantPaste (port: GpuPort) (server: GpuServerPort) : struct (GpuPort * GpuServerPort) =
    if not (gpuPortAvailable port) || int64 server.Request = 0L ||
       int64 port.PasteSend <> 0L || int64 port.PasteReply <> 0L ||
       int64 server.PasteRequests <> 0L || int64 server.PasteReplies <> 0L then struct (port, server)
    else
        let struct (requestCtl, send, requests) = endpointCreate 32
        let struct (replyCtl, replies, reply) = endpointCreate 32
        if int64 requestCtl = 0L || int64 replyCtl = 0L then
            if int64 requestCtl <> 0L then endpointRevoke requestCtl |> ignore
            if int64 replyCtl <> 0L then endpointRevoke replyCtl |> ignore
            struct (port, server)
        else
            struct ({ port with PasteSend = send; PasteReply = reply },
                    { server with PasteRequests = requests; PasteReplies = replies })

let private gpuTransferServerPort (port: GpuServerPort) identity keepTransfer =
    if int64 port.Request = 0L then port
    else
        { Request = endpointMoveRecv port.Request identity keepTransfer
          Response = endpointMoveSend port.Response identity keepTransfer
          Output = if int64 port.Output = 0L then port.Output else endpointMoveSend port.Output identity keepTransfer
          RenderRequests =
              if int64 port.RenderRequests = 0L then port.RenderRequests
              else endpointMoveRecv port.RenderRequests identity keepTransfer
          RenderReplies =
              if int64 port.RenderReplies = 0L then port.RenderReplies
              else endpointMoveSend port.RenderReplies identity keepTransfer
          PasteRequests =
              if int64 port.PasteRequests = 0L then port.PasteRequests
              else endpointMoveRecv port.PasteRequests identity keepTransfer
          PasteReplies =
              if int64 port.PasteReplies = 0L then port.PasteReplies
              else endpointMoveSend port.PasteReplies identity keepTransfer
          RenderApp = None
          Grant = port.Grant; CanPresentCandidates = port.CanPresentCandidates; AppTitle = port.AppTitle
          Marking = port.Marking; X = port.X; Y = port.Y }

let gpuMoveServerPort (port: GpuServerPort) identity = gpuTransferServerPort port identity false
let gpuDelegateServerPort (port: GpuServerPort) identity = gpuTransferServerPort port identity true

// The graphics lanes only: take a clipboard lane out with gpuSplitPaste first.
let gpuPortTokens (port: GpuPort) : struct (int64 * int64 * int64) =
    struct (int64 port.Send, int64 port.Reply, int64 port.Events)

let gpuPortFromTokens (sendTok: int64) (replyTok: int64) (evTok: int64) : GpuPort =
    { gpuNoPort with
        Send = sendTok * 1L<sendendpoint>; Reply = replyTok * 1L<recvendpoint>; Events = evTok * 1L<recvendpoint> }

let gpuServerPortMoved (old: GpuServerPort) (port: GpuServerPort) =
    int64 old.Request = 0L ||
    (int64 port.Request <> 0L && int64 port.Response <> 0L &&
     (int64 old.Output = 0L || int64 port.Output <> 0L) &&
     (int64 old.RenderRequests = 0L || int64 port.RenderRequests <> 0L) &&
     (int64 old.RenderReplies = 0L || int64 port.RenderReplies <> 0L) &&
     (int64 old.PasteRequests = 0L || int64 port.PasteRequests <> 0L) &&
     (int64 old.PasteReplies = 0L || int64 port.PasteReplies <> 0L))

let gpuCloseRenderPort (port: GpuServerPort) =
    if int64 port.RenderRequests <> 0L then endpointCloseRecv port.RenderRequests |> ignore
    if int64 port.RenderReplies <> 0L then endpointCloseSend port.RenderReplies |> ignore

// A delegation ends with the window it was granted beside.
let gpuCloseServerPort (port: GpuServerPort) =
    gpuCloseRenderPort port
    gpuClosePasteLane port.PasteReplies port.PasteRequests
    Option.iter RenderGuest.retire port.RenderApp
    if int64 port.Request <> 0L then endpointCloseRecv port.Request |> ignore
    if int64 port.Response <> 0L then endpointCloseSend port.Response |> ignore
    if int64 port.Output <> 0L then endpointCloseSend port.Output |> ignore

let gpuCloseServerPorts (ports: GpuServerPort[]) =
    for port in ports do gpuCloseServerPort port

let gpuEmptyServerPort : GpuServerPort = gpuNoServerPort
let gpuServerReq (port: GpuServerPort) = port.Request
let gpuServerResp (port: GpuServerPort) = port.Response
let gpuServerOutput (port: GpuServerPort) = port.Output

/// Serve the clipboard lane of a granted port in the process which now holds it. None if
/// the port has no lane. Call at most once per port, and PasteWire.close before the port is
/// closed, so that a pending ticket is cancelled at once.
let gpuPasteServer (port: GpuServerPort) (resolve: unit -> Paste.Client option) : PasteWire.Server option =
    if int64 port.PasteRequests = 0L || int64 port.PasteReplies = 0L then None
    else Some (PasteWire.create port.PasteRequests port.PasteReplies resolve)

// Control RPCs and asynchronous frames share an ordered reply lane. The clipboard has its
// own, which belongs to Clipboard once the connection is open.
type GpuClient = private { mutable Port: GpuPort; Frames: GpuFrames.Queue; mutable Clipboard: Paste.Client option }

/// The clipboard, if this window's composer granted it. gpuClose closes it.
let gpuPaste (client: GpuClient) : Paste.Client option = client.Clipboard

let gpuClientAvailable (client: GpuClient) = gpuPortAvailable client.Port
let gpuClientEvents (client: GpuClient) = endpointRecvEvent client.Port.Events

let gpuClose (client: GpuClient) =
    GpuFrames.discard client.Frames
    Option.iter Paste.close client.Clipboard
    client.Clipboard <- None
    gpuClosePort client.Port
    client.Port <- gpuNoPort

let private gpuFrameResult client ok =
    if not ok then gpuClose client
    ok

let gpuServiceFrames client =
    gpuClientAvailable client && gpuFrameResult client (GpuFrames.pump client.Frames)

let gpuFinishFrames (client: GpuClient) deadline =
    gpuClientAvailable client && gpuFrameResult client (GpuFrames.finish client.Frames deadline)

let gpuFramePending (client: GpuClient) = GpuFrames.pending client.Frames
let gpuFrameAccepted (client: GpuClient) = GpuFrames.accepted client.Frames
let gpuFrameReplyReady (client: GpuClient) = EndpointReadable client.Port.Reply

// Out of band: neither an event record length nor an endpoint status.
let GPU_FRAME_RELEASED = -3
let GPU_FRAME_FAILED = -4
let gpuFrameEvents (client: GpuClient) =
    // A parent retiring its subtree closes both lanes. Either can wake us
    // first; only an invalid acknowledgement is a protocol failure.
    let ack = Wrap (GpuFrames.replies client.Frames, fun reply ->
        if reply = ENDPOINT_CLOSED then
            gpuClose client
            ENDPOINT_CLOSED
        elif gpuFrameResult client (GpuFrames.complete client.Frames reply) then GPU_FRAME_RELEASED
        else GPU_FRAME_FAILED)
    Choose (ack, gpuClientEvents client)

let gpuQueueFrame (client: GpuClient) sid serial buf stride x y w h =
    buf > 0 && gpuFrameResult client (GpuFrames.submit client.Frames (GpuFrames.frame sid serial buf stride x y w h))

let gpuQueueLegacyPresent (client: GpuClient) sid buf stride =
    if gpuFramePending client then false
    else
        let m = msgAlloc 32
        if m <= 0 then false
        else
            msgWriteI32 m 0 GPU_SURF_PRESENT
            msgWriteI32 m 4 sid
            msgWriteI32 m 8 buf
            msgWriteI32 m 12 stride
            msgWriteI32 m 16 0
            gpuFrameResult client (GpuFrames.submitLegacy client.Frames m buf)

let gpuOpen (port: GpuPort) =
    let connection = { Port = port; Frames = GpuFrames.create port.Send port.Reply; Clipboard = None }
    if gpuPortAvailable port then
        if endpointTrySend port.Send 0 <> 1 || syncUntil (endpointRecvEvent port.Reply) (deadlineInMs 12000L<ms>) <> 3 then
            gpuClose connection
        else
            // The server has answered, so its half of the clipboard lane is in place too.
            let struct (graphics, lane) = gpuSplitPaste port
            connection.Port <- graphics
            connection.Clipboard <- Option.map PasteWire.connect lane
    connection

let private gpuEnqueue (client: GpuClient) msg buf =
    let port = client.Port
    let receiver = endpointReceiverForSend port.Send
    if receiver <= 0 then
        gpuClose client
        msgRelease msg
        false
    else
        let sent = endpointTrySendRecordBufTo port.Send receiver (msgPayloadK msg) (msgSize msg * 1<bytes>) buf
        if sent = ENDPOINT_CLOSED then gpuClose client
        msgRelease msg
        sent = 1

// Materialize only in the receiver's own message pool; an allocation miss
// discards the inline bytes without leaving the endpoint between records.
let gpuClientReadEvent (client: GpuClient) length =
    if length < 4 || length > 64 || length &&& 3 <> 0 then 0
    else
        let msg = msgAlloc length
        let target = if msg > 0 then msgPayloadK msg else kptrNull
        if endpointReadRecord client.Port.Events target (length * 1<bytes>) = 1 then msg
        else
            if msg > 0 then msgRelease msg
            0

let private gpuCallWithin budget (client: GpuClient) msg buf =
    let deadline = deadlineInMs budget
    if not (gpuFinishFrames client deadline) then
        msgRelease msg
        -1
    elif not (gpuEnqueue client msg buf) then -1
    else
        let reply = syncUntil (GpuFrames.replies client.Frames) deadline
        if reply < 0 then
            if reply = NOT_READY then putS "[GPU-C] call timeout\n"
            gpuClose client
            -1
        else reply - 2

let gpuCall client msg buf = gpuCallWithin 12000L<ms> client msg buf

// All controls share a reply lane with frame credits. Drain before sending,
// and retire the connection rather than reusing it after a late reply.
let private request client command =
    let deadline = deadlineInMs 12000L<ms>
    if not (gpuFinishFrames client deadline) then -1
    else
        let tx = client.Port.Send
        if not (WireIpc.trySend tx (endpointReceiverForSend tx) command) then -1
        else
            let reply = syncUntil (GpuFrames.replies client.Frames) deadline
            if reply >= 0 then reply - 2
            else
                gpuClose client
                -1

let private control client command = request client (Graphics.RequestCodec.encode command)

let private spec width height flags x y placement : Graphics.OpenWindow =
    { W = width; H = height; Flags = flags; X = x; Y = y; Placement = placement }

let createWindow client width height flags x y absolute =
    control client (Graphics.Open (spec width height flags x y (if absolute then -1 else 0)))

type private Factory(client: GpuClient) =
    interface GraphicsCaps.IWindowFactory with
        member _.Create(width, height, flags, x, y) =
            control client (Graphics.Create (spec width height flags x y -1))
        member _.Popup(owner, width, height, flags, x, y) =
            if owner < 0 || owner = 0x7fffffff then -1
            else control client (Graphics.Create (spec width height (flags ||| COMP_F_NO_FOCUS) x y (owner + 1)))

// This local proxy cannot upgrade the endpoint: the server checks the grant.
let windowFactory client = Factory(client) :> GraphicsCaps.IWindowFactory

let gpuDestroyWindow client sid = control client (Graphics.Destroy sid) = 1
let moveWindow client sid x y = control client (Graphics.Move (sid, x, y)) = 1
let resizeWindow client sid w h = control client (Graphics.Resize (sid, w, h)) = 1

// Operation 1 acquires (1, or 0 if denied or unsupported), 2 polls and 0
// releases (1 or 0). A poll returns 0 once capture is lost, otherwise
// 0x10000000 ||| (dx &&& 0x3fff) ||| ((dy &&& 0x3fff) <<< 14), with signed
// 14-bit deltas. Capture lapses unless polled at least once a second.
// -1 means the connection itself failed.
let gpuRelativePointer (client: GpuClient) (sid: int) (serial: int) (operation: int) : int =
    control client (Graphics.RelativePointer (sid, serial, operation))

let titleWindow client sid length readByte =
    let pack offset =
        let mutable word = 0L
        for i = offset to min (offset + 7) (length - 1) do
            word <- word ||| (int64 (readByte i &&& 255) <<< ((i - offset) * 8))
        word
    let title: Graphics.Title = { Length = length; A = pack 0; B = pack 8; C = pack 16; D = pack 24; E = pack 32 }
    control client (Graphics.SetTitle (sid, title)) = 1

let gpuSetCandidate client sid serial lease caret width height buffer =
    if buffer = 0 then control client (Graphics.DismissCandidate sid)
    else
        let frame: Graphics.CandidateFrame =
            { Sid = sid; Serial = serial; Lease = lease; Caret = caret
              Width = width; Height = height; Image = WireIpc.share buffer }
        control client (Graphics.Candidate frame)

let displayBrightness client percent = control client (Graphics.Brightness percent)
// Protocol probes need the actual rejection code, unlike app producers.
let gpuPresentFrame client sid serial buf stride grant =
    let frame = Graphics.RequestCodec.encode (Graphics.Present (GpuFrames.frame sid serial buf stride 0 0 0 0))
    if not grant then Wire.detach frame |> ignore
    request client frame

let gpuQueueDemoPresent client sid buf = gpuQueueLegacyPresent client sid buf 0

let gpuReq (client: GpuClient) op a b cc d =
    if not (gpuClientAvailable client) || (op = GPU_SURF_PRESENT && b = 0) then -1
    else
        let msg = msgAlloc 32
        if msg <= 0 then -1
        else
            msgWriteI32 msg 0 op
            msgWriteI32 msg 4 a
            msgWriteI32 msg 8 b
            msgWriteI32 msg 12 cc
            msgWriteI32 msg 16 d
            gpuCall client msg (if op = GPU_SURF_PRESENT then b else 0)

// Convenience client of one native render lane (user/render.fs). The composer
// moved the lane here, so this process is its only owner. A completion arrives
// after rendering has finished: no hardware timeline crosses a process.
module NativeRender =
    // Images a context may hold at once, including the one being rendered.
    let private maxImages = 2
    let private replyLimit = 4000L<ms>

    type Context = private { Lane: Render.Port; mutable Busy: bool; mutable Images: int }
    // Readback: the envelope copies its target to a buffer instead of presenting it.
    type Fence = private { Context: Context; Serial: int; FrameW: int; FrameH: int; Readback: bool; mutable Pending: bool }
    type Image = private { Owner: Context; Width: int; Height: int; Gpu: bool; mutable Grant: int }

    // Dropping the last reference to a GPU image also frees its host resource.
    let private drop handle =
        let gpu = vgpuIsImage handle
        bufRelease handle
        if gpu then vgpuReapImages ()

    let private copyPrefix buf (prefix: byte[]) =
        let mutable offset = 0
        let mutable ok = true
        while ok && offset < prefix.Length do
            let count = min (prefix.Length - offset) (bufSpan buf offset)
            let dst = if count > 0 then bufAtPtr buf offset count else kptrNull
            ok <- not (kIsNull dst)
            if ok then
                kCopyArrayBytes dst prefix offset count
                offset <- offset + count
        ok

    // Freeze exactly length bytes for the caller to own, or noFrozenBuf. They start
    // with prefix, and fill must write all the rest.
    let private freeze (prefix: byte[]) length (fill: int -> bool) : FrozenBuf =
        let buf = bufAllocTry length
        if buf = 0 then noFrozenBuf
        else
            let frozen = if copyPrefix buf prefix && fill buf then bufFreeze buf else noFrozenBuf
            if frozen = noFrozenBuf then bufRelease buf
            frozen

    // An envelope is encoded for one serial, so it cannot be sent under any other.
    let private admits (lane: Render.Port) serial length =
        not lane.Closed && serial = lane.Next && Render.validEnvelopeLength length

    // Queue an admitted envelope. The caller keeps its reference: a queued envelope
    // has its own. Returns the serial, or 0.
    let private send (lane: Render.Port) (commands: FrozenBuf) : int =
        let queued = Render.submit lane commands
        if queued = 0 && endpointReceiverForSend lane.Submit <= 0 then Render.close lane
        queued

    // An explicit buffer readback of exactly this many pixels. It never carries the
    // extent of a presented frame, and it is never a GPU token.
    let private bufferFits handle width height =
        not (vgpuIsImage handle) && bufMetaGet handle 0 = 0 && bufMetaGet handle 1 = 0 &&
        int64 (bufLen handle) = int64 width * int64 height * 4L

    // Collect a frame of exactly this size: struct (kind, owned buffer). The kind
    // is Render.image, Render.readback, or Render.failed without a buffer. Nobody
    // would collect a late result, so a timeout closes the lane and drops it. A
    // failed completion closes it too: the worker never gives that lane another
    // session, so every later frame would be copied only to be refused.
    let private collect (lane: Render.Port) serial width height explicitReadback : struct (int * int) =
        let deadline = deadlineInMs replyLimit
        let struct (firstKind, firstResult) = Render.tryWait lane serial
        let mutable kind = firstKind
        let mutable result = firstResult
        while kind = Render.pending && not (deadlinePassed deadline) do
            syncUntil (Render.ready lane) deadline |> ignore
            let struct (nextKind, nextResult) = Render.tryWait lane serial
            kind <- nextKind
            result <- nextResult
        if kind = Render.pending || kind = Render.failed then
            if kind = Render.pending then putS "[GPU-C] render timeout\n"
            Render.close lane
            struct (Render.failed, 0)
        else
            let fits =
                if explicitReadback then kind = Render.readback && bufferFits result width height
                else
                    (kind = Render.readback && Render.readbackFits result width height) ||
                    (kind = Render.image && vgpuImageFits result width height)
            if fits then struct (kind, result)
            else
                if result > 0 then drop result
                struct (Render.failed, 0)

    // A presented frame, for callers that submit their own envelopes.
    let internal collectFrame (lane: Render.Port) serial width height : struct (int * int) =
        collect lane serial width height false

    // Copy the aw * ah packed BGRA pixels at byte offset source of buf once, into a
    // frozen buffer, and have the worker draw that same buffer into a GPU image.
    // encode receives the serial and size, and returns what precedes the pixels.
    // Returns struct (backing, byte offset of its pixels, image). The caller owns the
    // backing, which outlives the frame, the worker and the image, and the image
    // unless it is 0: there is no ready worker, or it made no GPU image. A failed
    // import returns struct (noFrozenBuf, 0, 0).
    let internal uploadPixels (encode: int -> int -> int -> byte[]) (lane: Render.Port option) buf source aw ah : struct (FrozenBuf * int * int) =
        let bytes = renderGpu1TargetBytes aw ah
        // Even a revoked token has a length, but no pixels.
        if bytes = 0 || vgpuIsImage buf || source < 0 || source > bufLen buf - bytes then struct (noFrozenBuf, 0, 0)
        else
            // Encode nothing for a worker which is still starting, nor for pixels
            // which no envelope can hold.
            let struct (serial, prefix) =
                match lane with
                | Some port when bytes < Render.maxEnvelope && Render.readyForDraw port ->
                    let serial = port.Next
                    let prefix = encode serial aw ah
                    if prefix.Length > 0 && admits port serial (prefix.Length + bytes) then struct (serial, prefix)
                    else struct (0, [||])
                | _ -> struct (0, [||])
            let offset = prefix.Length
            let backing = freeze prefix (offset + bytes) (fun target -> bufCopy target offset buf source bytes = bytes)
            if backing = noFrozenBuf then struct (noFrozenBuf, 0, 0)
            else
                let struct (kind, result) =
                    match lane with
                    | Some port when serial > 0 && send port backing = serial -> collectFrame port serial aw ah
                    | _ -> struct (Render.failed, 0)
                if kind = Render.image then struct (backing, offset, result)
                else
                    // A software readback saves nothing over the pixels already here.
                    if result > 0 then drop result
                    struct (backing, offset, 0)

    let connect (port: Render.Port) : Context = { Lane = port; Busy = false; Images = 0 }
    let available (context: Context) = not context.Lane.Closed
    let close (context: Context) = Render.close context.Lane

    let private submitMode explicitReadback (context: Context) width height (encode: int -> byte[]) : Fence option =
        // The worker draws through Gpu/1, not under the smaller desktop limits.
        if context.Busy || not (available context) || context.Images >= maxImages ||
           renderGpu1TargetBytes width height = 0 then None
        else
            let serial = context.Lane.Next
            let envelope = encode serial
            let commands =
                if admits context.Lane serial envelope.Length then freeze envelope envelope.Length (fun _ -> true)
                else noFrozenBuf
            if commands = noFrozenBuf then None
            else
                let queued = send context.Lane commands
                bufFrozenRelease commands
                if queued <> serial then None
                else
                    context.Busy <- true
                    Some { Context = context; Serial = serial; FrameW = width; FrameH = height
                           Readback = explicitReadback; Pending = true }

    // One outstanding submission per context. encode receives the serial and
    // returns a whole Render/1 envelope, or an empty array if it cannot.
    let submit (context: Context) width height (encode: int -> byte[]) : Fence option =
        submitMode false context width height encode

    // As submit, for a probe whose envelope ends in a buffer readback of
    // width * height * 4 bytes and presents nothing. A presented frame is refused.
    let submitReadback (context: Context) width height (encode: int -> byte[]) : Fence option =
        submitMode true context width height encode

    // A fence yields its image once. Waiting on it again always fails.
    let wait (fence: Fence) : Image option =
        if not fence.Pending then None
        else
            fence.Pending <- false
            let context = fence.Context
            let struct (kind, result) = collect context.Lane fence.Serial fence.FrameW fence.FrameH fence.Readback
            context.Busy <- false
            if kind = Render.failed then None
            else
                context.Images <- context.Images + 1
                Some { Owner = context; Width = fence.FrameW; Height = fence.FrameH
                       Gpu = (kind = Render.image); Grant = result }

    let draw context width height encode =
        match submit context width height encode with
        | Some fence -> wait fence
        | None -> None

    let drawReadback context width height encode =
        match submitReadback context width height encode with
        | Some fence -> wait fence
        | None -> None

    let internal buffer (image: Image) = image.Grant

    // True if the image stayed on the GPU: its buffer is a token, not pixels.
    let isImage (image: Image) : bool = image.Gpu

    // Publishing takes a separate reference; closing a context does not
    // invalidate an accepted frame, even several compositor hops away.
    let present client sid serial (image: Image) =
        image.Grant <> 0 && gpuQueueFrame client sid serial image.Grant (image.Width * 4) 0 0 image.Width image.Height

    // Only the first release returns the image's credit to its context.
    let release (image: Image) =
        if image.Grant <> 0 then
            let handle = image.Grant
            image.Grant <- 0
            image.Owner.Images <- image.Owner.Images - 1
            drop handle

// The size belonging to a native event header, or 0 for an unknown header.
let internal windowEventSize (header: int64) : int =
    if header = COMP_EV_CONFIGURE_HDR then COMP_EV_CONFIGURE_SIZE
    elif header = COMP_EV_CLOSE_HDR then COMP_EV_CLOSE_SIZE
    elif header = COMP_EV_FOCUS_HDR then COMP_EV_FOCUS_SIZE
    elif header = COMP_EV_KEY_HDR then COMP_EV_KEY_SIZE
    elif header = COMP_EV_POINTER_HDR then COMP_EV_POINTER_SIZE
    elif header = COMP_EV_BUTTON_HDR then COMP_EV_BUTTON_SIZE
    elif header = COMP_EV_AXIS_HDR then COMP_EV_AXIS_SIZE
    elif header = COMP_EV_FRAME_DONE_HDR then COMP_EV_FRAME_DONE_SIZE
    elif header = COMP_EV_TOUCH_HDR then COMP_EV_TOUCH_SIZE
    else 0

// The hosted presenter uses its own nonblocking queue. No ordinary client
// can select a different sender or reply lane through this operation.
let windowEvents (port: GpuPort) = port.Events
let windowReplies (port: GpuPort) = port.Reply
// Spawn serial of the parent compositor, for grants accompanying a frame.
let windowPeer (client: GpuClient) = endpointReceiverForSend client.Port.Send
let trySubmitImage (client: GpuClient) payload size buf =
    let tx = client.Port.Send
    let rc = endpointTrySendRecordBufTo tx (endpointReceiverForSend tx) payload size buf
    if rc = 1 then None
    elif rc = ENDPOINT_CLOSED then Some (Always ENDPOINT_CLOSED)
    else Some (EndpointWritable(tx, 31))
