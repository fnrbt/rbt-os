/// Lends one compositor window to an environment. The guest sends the ordinary
/// Graphics requests and receives EnvWindow responses, replies and events in one
/// ordered lane. This is the parent half; WindowGuest is the guest half.
///
/// Nothing here waits: the desktop at the far end of the window may be blocked
/// on this same process. Every step runs from an event of addRequests, with at
/// most one request in flight and one undelivered response. The compositor
/// remains the judge of geometry, damage and serials; this side bounds sizes,
/// hides surface tokens and refuses everything that is not a plain window.
module WindowProvider

[<Literal>]
let private MaxWidth = 1920
[<Literal>]
let private MaxHeight = 1080
[<Literal>]
let private MaxImageBytes = 8388608
// Largest image that HvLink can send through a lane's own window. That window
// holds one snapshot at a time. Only the large lane lets the receiver retain
// two images, as double buffering in the compositor needs: one shown and one
// pending. A complete image of an accepted window is larger than this limit,
// so every frame takes the large lane.
[<Literal>]
let private SmallImageBytes = 61440

[<Literal>]
let private CommandWords = 32
// As deep as the compositor's own event lane.
[<Literal>]
let private ResponseWords = 512
// Room of an empty compositor request lane. A record with a buffer needs that.
[<Literal>]
let private EmptyRequestRoom = 31

// What the next compositor reply answers.
[<Literal>]
let private Idle = 0
[<Literal>]
let private Handshake = 1
[<Literal>]
let private Opening = 2
[<Literal>]
let private Presenting = 3
[<Literal>]
let private Destroying = 4

// Not COMP_F_RESIZABLE: a negotiated size could exceed the limits above.
let private allowedFlags =
    COMP_F_OPAQUE ||| COMP_F_DECORATED ||| COMP_F_HIDE_POINTER ||| COMP_F_NO_FOCUS ||| COMP_F_NESTED_SEAT

type Server = private {
    Gpu: GpuPort
    GpuSend: SendEndpoint
    GpuReplies: RecvEndpoint
    GpuEvents: RecvEndpoint
    GpuPeer: int                          // compositor serial, fixed at open
    Client: Wire.Channel<unit>
    Commands: RecvEndpoint
    Responses: SendEndpoint
    CommandCtl: EndpointCtl
    ResponseCtl: EndpointCtl
    mutable Peer: int                     // client serial, fixed by its first request
    mutable Connected: bool
    mutable Waiting: int
    mutable Surface: int                  // compositor token, or -1; the guest sees 0
    mutable Opened: bool                  // the one window was granted; never reset
    mutable Width: int                    // of the last forwarded Open, in pixels
    mutable Height: int
    mutable Forward: Wire.Frame option    // for the compositor; owns its buffer
    mutable ForwardKind: int
    mutable Outbound: Wire.Frame option   // for the guest; never has an attachment
    mutable Closed: bool
}

let closed (s: Server) : bool = s.Closed

/// Idempotent. Closes the window and both lanes, including a client pair that
/// was never sent, and drops the frame not yet forwarded. Tickets are unique, so
/// one that has already moved or closed is only refused.
let close (s: Server) : unit =
    if not s.Closed then
        s.Closed <- true
        s.Outbound <- None
        match s.Forward with
        | Some frame ->
            s.Forward <- None
            WireIpc.discard frame
        | None -> ()
        // Once the client pair has moved, only this side's halves are ours.
        if not (endpointRevoke s.CommandCtl) then endpointCloseRecv s.Commands |> ignore
        if not (endpointRevoke s.ResponseCtl) then endpointCloseSend s.Responses |> ignore
        gpuClosePort s.Gpu

/// Takes over the window's client port on Some. On None the caller keeps it.
/// The compositor is first contacted by the guest's first valid Open.
let openPort (gpu: GpuPort) : Server option =
    let struct (sendToken, replyToken, eventToken) = gpuPortTokens gpu
    let send = sendToken * 1L<sendendpoint>
    let replies = replyToken * 1L<recvendpoint>
    let events = eventToken * 1L<recvendpoint>
    let peer = if gpuPortAvailable gpu && eventToken <> 0L then endpointReceiverForSend send else 0
    if peer <= 0 || endpointSenderForRecv replies <> peer || endpointSenderForRecv events <> peer then None
    else
        let struct (commandCtl, request, commands) = endpointCreate CommandWords
        let struct (responseCtl, responses, response) = endpointCreate ResponseWords
        if commandCtl = 0L<endpointctl> || responseCtl = 0L<endpointctl> then
            endpointRevoke commandCtl |> ignore
            endpointRevoke responseCtl |> ignore
            None
        else
            Some { Gpu = gpu; GpuSend = send; GpuReplies = replies; GpuEvents = events; GpuPeer = peer
                   Client = WireIpc.pair<unit> request response
                   Commands = commands; Responses = responses
                   CommandCtl = commandCtl; ResponseCtl = responseCtl
                   Peer = 0; Connected = false; Waiting = Idle; Surface = -1
                   Opened = false; Width = 0; Height = 0
                   Forward = None; ForwardKind = Idle; Outbound = None; Closed = false }

let port (s: Server) : Launch.Port =
    { Role = WindowGuest.role; Channel = s.Client; Withdraw = fun () -> close s }

// ---- to the guest -----------------------------------------------------------

// The length word, the 12-byte frame header and the frame's own words.
let private roomFor (frame: Wire.Frame) = 4 + Wire.count frame

let private flushOutbound (s: Server) =
    match s.Outbound with
    | None -> ()
    | Some frame ->
        let room = endpointSendRoom s.Responses
        if room < 0 then close s
        elif room >= roomFor frame then
            if WireIpc.trySend s.Responses s.Peer frame then s.Outbound <- None
            else close s

// Only called while nothing is outbound: see addRequests.
let private respond (s: Server) (response: EnvWindow.Response) =
    s.Outbound <- Some (EnvWindow.ResponseCodec.encode response)
    flushOutbound s

let private reply (s: Server) (value: int) = respond s (EnvWindow.Reply value)

// ---- to the compositor ------------------------------------------------------

let private flushForward (s: Server) =
    match s.Forward with
    | Some frame when s.Waiting = Idle ->
        let room = endpointSendRoom s.GpuSend
        if room < 0 then close s
        elif room >= EmptyRequestRoom then
            if WireIpc.trySend s.GpuSend s.GpuPeer frame then
                s.Forward <- None
                s.Waiting <- s.ForwardKind
                // The lane holds its own reference. This drops ours.
                WireIpc.discard frame
            else close s
    | _ -> ()

let private forward (s: Server) kind (request: Graphics.Request) =
    s.Forward <- Some (Graphics.RequestCodec.encode request)
    s.ForwardKind <- kind
    if s.Connected then flushForward s
    // gpuOpen's greeting, without its wait. The request follows the answer.
    elif endpointTrySendTo s.GpuSend s.GpuPeer 0 = 1 then s.Waiting <- Handshake
    else close s

// ---- requests ---------------------------------------------------------------

let private validOpen (q: Graphics.OpenWindow) =
    // Bounded extents first, so the product below cannot overflow.
    q.W >= 1 && q.W <= MaxWidth && q.H >= 1 && q.H <= MaxHeight
    && q.W * q.H <= MaxImageBytes / 4
    && q.W * q.H * 4 > SmallImageBytes
    && (q.Placement = 0 || q.Placement = -1)

// Ordinary pixels only: a GPU image token names a host resource. The compositor
// checks the page-rounded bufCap, so an image cut short in its last page could
// show that page's padding. Require the whole image within bufLen here. The
// window is not resizable, so its image always has the size given to Open.
let private validImage (s: Server) (image: Wire.SharedBuffer) stride =
    let h = WireIpc.handle image
    let bytes = bufLen h
    bytes <= MaxImageBytes && not (vgpuIsImage h) && Presentation.fits bytes stride s.Width s.Height

let private validFrame (s: Server) sid image stride = sid = 0 && s.Surface >= 0 && validImage s image stride

let private refuse (s: Server) (frame: Wire.Frame) value =
    WireIpc.discard frame
    reply s value

// The three region requests differ only in what lies behind the base, which the
// compositor alone checks. q is the payload of request, whose case is kept.
let private handleRegions (s: Server) (frame: Wire.Frame) (request: Graphics.Request) (q: Graphics.Regions) =
    // Regions carry no stride: the compositor reads tightly packed rows.
    if not (validFrame s q.Sid q.Image (s.Width * 4)) then refuse s frame 0
    else
        Wire.detach frame |> ignore
        let native: Graphics.Regions = { q with Sid = s.Surface }
        match request with
        | Graphics.ReplaceRegions _ -> forward s Presenting (Graphics.ReplaceRegions native)
        | Graphics.PlaceRegions _ -> forward s Presenting (Graphics.PlaceRegions native)
        | _ -> forward s Presenting (Graphics.PresentRegions native)

// Owns the frame. A forwarded buffer reference moves into the new frame.
let private handle (s: Server) (frame: Wire.Frame) (request: Graphics.Request) =
    match request with
    | Graphics.Open q ->
        // One window per connection, even after Destroy: a request replayed from
        // the old window would otherwise be mapped to the new one, as the guest
        // calls both surface 0. An Open that was refused may be retried.
        if s.Opened || not (validOpen q) then refuse s frame -1
        else
            s.Width <- q.W
            s.Height <- q.H
            // Whoever wired the port chose the position. The guest cannot.
            let spec: Graphics.OpenWindow =
                { q with Flags = q.Flags &&& allowedFlags; X = 0; Y = 0; Placement = 0 }
            forward s Opening (Graphics.Open spec)
    | Graphics.Present q ->
        if not (validFrame s q.Sid q.Image q.Stride) then refuse s frame 0
        else
            Wire.detach frame |> ignore
            let native: Graphics.Frame = { q with Sid = s.Surface }
            forward s Presenting (Graphics.Present native)
    | Graphics.PresentRegions q -> handleRegions s frame request q
    | Graphics.ReplaceRegions q -> handleRegions s frame request q
    | Graphics.PlaceRegions q -> handleRegions s frame request q
    | Graphics.Destroy sid ->
        if sid <> 0 || s.Surface < 0 then refuse s frame 0
        else forward s Destroying (Graphics.Destroy s.Surface)
    // The values with which the compositor itself refuses these.
    | Graphics.Create _ | Graphics.Brightness _ -> refuse s frame -1
    | _ -> refuse s frame 0

let private onCommand (s: Server) length =
    let peer = endpointSenderForRecv s.Commands
    // Both lanes must belong to the same process, and stay with it.
    if length <= 0 || peer <= 0 || endpointReceiverForSend s.Responses <> peer
       || (s.Peer <> 0 && s.Peer <> peer) then close s
    else
        s.Peer <- peer
        match WireIpc.receive s.Commands length with
        | None -> close s
        | Some frame ->
            match Graphics.RequestCodec.tryDecode frame with
            | Some request -> handle s frame request
            | None ->
                WireIpc.discard frame
                close s

// ---- compositor replies and events ------------------------------------------

let private onReply (s: Server) value =
    let waiting = s.Waiting
    s.Waiting <- Idle
    if value < 0 then close s
    else
        let result = value - 2
        match waiting with
        | Handshake when result = 1 ->
            s.Connected <- true
            flushForward s
        | Opening ->
            if result >= 0 then
                s.Surface <- result
                s.Opened <- true
                reply s 0
            else reply s result
        | Presenting -> reply s result
        | Destroying ->
            if result = 1 then s.Surface <- -1
            reply s result
        | _ -> close s // refused greeting, or an answer to nothing

// A field of an event record, or zero padding past its end.
let private eventWord (p: KPtr) length (offset: int) =
    if offset < length then kRd32 p (offset * 1<bytes>) else 0

// Every event starts with its header (words 0 and 1) and its surface token
// (word 2), which the guest sees as 0. The configure serial is word 7 and passes
// through unchanged, as the guest must present with it.
let private onEvent (s: Server) length =
    let msg = if length < 12 || length > 40 || length &&& 3 <> 0 then 0 else msgAllocScoped length
    if msg = 0 then close s
    else
        let p = msgPayloadK msg
        if endpointReadRecord s.GpuEvents p (length * 1<bytes>) <> 1 then close s
        // Only events of the guest's own window pass.
        elif windowEventSize (kRd64 p 0<bytes>) = length && kRd32 p 8<bytes> = s.Surface then
            respond s (EnvWindow.Event (length, kRd32 p 0<bytes>, kRd32 p 4<bytes>, 0,
                                        eventWord p length 12, eventWord p length 16,
                                        eventWord p length 20, eventWord p length 24,
                                        eventWord p length 28, eventWord p length 32,
                                        eventWord p length 36))
        msgRelease msg

// ---- event loop -------------------------------------------------------------

// Everything that decides which sources addRequests offers.
let private shape (s: Server) =
    if s.Closed then -1
    else
        s.Waiting
        ||| (if s.Forward.IsSome then 8 else 0)
        ||| (if s.Outbound.IsSome then 16 else 0)
        ||| (if s.Surface >= 0 then 32 else 0)

/// Offer the sources of the current state. An event yields 1 when that state,
/// and so the set of sources, has changed: the owner must then collect again.
let addRequests (s: Server) (events: ResizeArray<Event>) : unit =
    let add source (handler: Server -> int -> unit) =
        events.Add(Wrap(source, fun value ->
            let before = shape s
            if not s.Closed then handler s value
            if s.Closed || shape s <> before then 1 else 0))
    if not s.Closed then
        // Either side can vanish while the other lane has nothing to deliver.
        add (ReceiverClosed s.GpuSend) (fun server _ -> close server)
        if s.Forward.IsSome && s.Waiting = Idle then
            add (EndpointWritable(s.GpuSend, EmptyRequestRoom)) (fun server _ -> flushForward server)
        match s.Outbound with
        | Some frame ->
            // Leave replies and events in the compositor's lanes until this fits.
            add (EndpointWritable(s.Responses, roomFor frame)) (fun server _ -> flushOutbound server)
        | None ->
            add (ReceiverClosed s.Responses) (fun server _ -> close server)
            add (endpointRecvEvent s.GpuReplies) onReply
            if s.Surface >= 0 then add (endpointRecvEvent s.GpuEvents) onEvent
            if s.Waiting = Idle && s.Forward.IsNone then add (endpointRecvEvent s.Commands) onCommand
