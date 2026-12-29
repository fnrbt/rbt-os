/// Guest half of the Window role. An adapter proc sits between an ordinary local
/// window client (gpuHostedProc) and the provider's channel. It answers the
/// handshake, forwards the requests of one window, surface 0, and turns
/// EnvWindow responses back into native replies and events.
///
/// The client has one request in flight; later ones stay queued in its lane. At
/// most one event is held here. While it is, the provider's lane is not read, so
/// a slow client pushes back on the provider, which owns motion coalescing.
///
/// Any protocol error, closed lane or cancellation ends the adapter, which
/// closes both connections. No wait has a deadline: each one also watches the
/// cancel lane and both peers.
///
/// GPU slices (FrameLayers) cannot leave this machine and are not consumed. The
/// client takes their record back when it reuses the frame.
module WindowGuest

/// The Window contract, shared by both halves.
let role: Environment.Role = { Id = 20; Version = 1; Rights = 1 }

/// The size for a desktop on this compositor, which must not have started yet: the
/// given one if the compositor supports it, else the legacy size.
let negotiate (instance: CompositImage.Instance) (width: int) (height: int) : struct (int * int) =
    ShellWire.negotiateViewport (CompositImage.invoke instance) width height

// Wire IDs of the forwarded Graphics requests that are not presents.
[<Literal>]
let private OpenId = 1
[<Literal>]
let private DestroyId = 4

// The largest event, and a length word plus the largest record.
[<Literal>]
let private EventBytes = 40
[<Literal>]
let private RecordRoom = 17

// The native reply lane carries results plus 2.
let private nativeReply value = value + 2
let private handshakeReply = 3

// Copied into the adapter's heap: endpoints it holds itself.
type private Root =
    { Client: GpuServerPort
      Send: SendEndpoint
      Receive: RecvEndpoint
      Stop: RecvEndpoint }

type private Adapter =
    { Root: Root
      Provider: int                       // spawn serials
      EmptyRoom: int                      // of the idle request lane
      Scratch: KPtr                       // the held event
      mutable Peer: int                   // 0 before the handshake
      mutable Request: Wire.Frame option  // read, not yet forwarded
      mutable Expected: int               // request awaiting its reply, or 0
      mutable Reply: int                  // native word to deliver, or -1
      mutable EventLength: int            // 0 = none held
      mutable Opened: bool                // the window exists; events may arrive
      mutable Running: bool }

// ---- provider to client -------------------------------------------------------

let private deliverReply (a: Adapter) : bool =
    if a.Reply < 0 then false
    else
        let sent = endpointTrySendTo a.Root.Client.Response a.Peer a.Reply
        if sent = 1 then a.Reply <- -1
        elif sent = ENDPOINT_CLOSED then a.Running <- false
        sent = 1

let private deliverEvent (a: Adapter) : bool =
    if a.EventLength = 0 then false
    else
        let sent =
            endpointTrySendRecordTo a.Root.Client.Output a.Peer a.Scratch (a.EventLength * 1<bytes>)
        if sent = 1 then a.EventLength <- 0
        elif sent = ENDPOINT_CLOSED then a.Running <- false
        sent = 1

// Scratch holds all ten words. The header fixes the length, the surface is
// always 0, and everything past the length must be zero padding.
let private validEvent (scratch: KPtr) (length: int) : bool =
    let mutable ok =
        length > 0 && length <= EventBytes &&
        windowEventSize (kRd64 scratch 0<bytes>) = length &&
        kRd32 scratch 8<bytes> = 0
    if ok then
        for i = length / 4 to EventBytes / 4 - 1 do
            if kRd32 scratch (i * 4<bytes>) <> 0 then ok <- false
    ok

// The compositor answers an open with a surface, always 0 here, a destroy with 0
// or 1 and any present with 0 to 2. -1 is a failure of any of them. refusal
// forwards nothing else.
let private validReply (operation: int) (value: int) : bool =
    let last =
        match operation with
        | OpenId -> 0
        | DestroyId -> 1
        | _ -> 2
    value >= -1 && value <= last

let private acceptReply (a: Adapter) (value: int) =
    if a.Expected = 0 || not (validReply a.Expected value) then a.Running <- false
    else
        if a.Expected = OpenId then a.Opened <- value = 0
        elif a.Expected = DestroyId && value = 1 then a.Opened <- false
        a.Expected <- 0
        a.Reply <- nativeReply value

let private acceptResponse (a: Adapter) (response: EnvWindow.Response option) =
    match response with
    | Some (EnvWindow.Response.Reply value) -> acceptReply a value
    | Some (EnvWindow.Response.Event (length, w0, w1, w2, w3, w4, w5, w6, w7, w8, w9)) when a.Opened ->
        let p = a.Scratch
        kWr32 p 0<bytes> w0
        kWr32 p 4<bytes> w1
        kWr32 p 8<bytes> w2
        kWr32 p 12<bytes> w3
        kWr32 p 16<bytes> w4
        kWr32 p 20<bytes> w5
        kWr32 p 24<bytes> w6
        kWr32 p 28<bytes> w7
        kWr32 p 32<bytes> w8
        kWr32 p 36<bytes> w9
        if validEvent p length then a.EventLength <- length else a.Running <- false
    | _ -> a.Running <- false

// Both outputs are free, so whatever arrives has a place to go.
let private takesResponse (a: Adapter) = a.Reply < 0 && a.EventLength = 0

let private readResponse (a: Adapter) : bool =
    if not (takesResponse a) then false
    else
        let rx = a.Root.Receive
        let length = endpointTryRecv rx
        if length = NOT_READY then false
        else
            if length < 0 || endpointSenderForRecv rx <> a.Provider then a.Running <- false
            else
                match WireIpc.receive rx length with
                | None -> a.Running <- false
                | Some frame ->
                    let response = EnvWindow.ResponseCodec.tryDecode frame
                    // Nothing valid carries an attachment, but a bad record may.
                    WireIpc.discard frame
                    acceptResponse a response
            true

// ---- client to provider -------------------------------------------------------

// Every lane must lead to the proc that says hello, as in the compositor.
let private greet (a: Adapter) =
    let client = a.Root.Client
    let sender = endpointSenderForRecv client.Request
    if a.Peer = 0 && sender > 0 && endpointReceiverForSend client.Response = sender &&
       endpointReceiverForSend client.Output = sender then
        a.Peer <- sender
        a.Reply <- handshakeReply
    else a.Running <- false

// None forwards the request. Otherwise the compositor's own refusal is given
// here: -1 for an open or an unavailable display control, 0 for the rest.
let private refusal (a: Adapter) (request: Graphics.Request option) : int option =
    let owned sid = if a.Opened && sid = 0 then None else Some 0
    match request with
    | Some (Graphics.Open spec) ->
        if not a.Opened && (spec.Placement = 0 || spec.Placement = -1) then None else Some -1
    | Some (Graphics.Present frame) -> owned frame.Sid
    | Some (Graphics.PresentRegions regions) -> owned regions.Sid
    | Some (Graphics.ReplaceRegions regions) -> owned regions.Sid
    | Some (Graphics.PlaceRegions regions) -> owned regions.Sid
    | Some (Graphics.Destroy sid) -> owned sid
    | Some (Graphics.Create _) | Some (Graphics.Brightness _) -> Some -1
    | _ -> Some 0

// The frame keeps our reference to its image until it is forwarded or refused.
let private acceptRequest (a: Adapter) (frame: Wire.Frame) =
    match refusal a (Graphics.RequestCodec.tryDecode frame) with
    | None -> a.Request <- Some frame
    | Some value ->
        WireIpc.discard frame
        a.Reply <- nativeReply value

// One request at a time, from being read until its reply has been delivered.
let private takesRequest (a: Adapter) =
    a.Request.IsNone && a.Expected = 0 && a.Reply < 0

let private readRequest (a: Adapter) : bool =
    if not (takesRequest a) then false
    else
        let rx = a.Root.Client.Request
        let length = endpointTryRecv rx
        if length = NOT_READY then false
        else
            if length = 0 then greet a
            elif length < 0 || a.Peer = 0 || endpointSenderForRecv rx <> a.Peer then a.Running <- false
            else
                match WireIpc.receive rx length with
                | Some frame -> acceptRequest a frame
                | None -> a.Running <- false
            true

// A buffer can only be attached to a record on an otherwise empty lane.
let private requestRoom (a: Adapter) (frame: Wire.Frame) =
    if Wire.kind frame = 0 then Wire.count frame + 4 else a.EmptyRoom

let private forwardRequest (a: Adapter) : bool =
    match a.Request with
    | None -> false
    | Some frame ->
        if endpointSendRoom a.Root.Send < requestRoom a frame then false
        else
            // This is the lane's only sender, so with room a failure is final.
            // The lane takes its own reference; ours is dropped either way.
            let sent = WireIpc.trySend a.Root.Send a.Provider frame
            a.Request <- None
            WireIpc.discard frame
            if sent then a.Expected <- Wire.id frame
            else a.Running <- false
            true

// ---- the adapter proc ---------------------------------------------------------

let private stopped (a: Adapter) =
    // Nothing is ever sent on the cancel lane; only its end matters.
    endpointTryRecv a.Root.Stop <> NOT_READY ||
    endpointSendRoom a.Root.Send = ENDPOINT_CLOSED ||
    endpointSendRoom a.Root.Client.Response = ENDPOINT_CLOSED

// At most one record each way, without blocking. False means nothing moved.
let private pump (a: Adapter) : bool =
    if stopped a then
        a.Running <- false
        false
    else
        let mutable moved = false
        let step (action: Adapter -> bool) = a.Running && action a
        if step readResponse then moved <- true
        if step deliverReply then moved <- true
        if step deliverEvent then moved <- true
        if step readRequest then moved <- true
        if step forwardRequest then moved <- true
        // A refusal or the handshake, answered in the same turn.
        if step deliverReply then moved <- true
        moved

// Exactly what the next pump could act on. These only report readiness.
let private wakes (a: Adapter) : Event =
    let root = a.Root
    let ended =
        Choose(EndpointReadable root.Stop,
               Choose(ReceiverClosed root.Send, ReceiverClosed root.Client.Response))
    let input = if takesResponse a then EndpointReadable root.Receive else Never
    let request =
        match a.Request with
        | Some frame -> EndpointWritable(root.Send, requestRoom a frame)
        | None -> if takesRequest a then EndpointReadable root.Client.Request else Never
    let reply = if a.Reply >= 0 then EndpointWritable(root.Client.Response, 1) else Never
    let event =
        if a.EventLength > 0 then EndpointWritable(root.Client.Output, a.EventLength / 4 + 1) else Never
    Choose(ended, Choose(input, Choose(request, Choose(reply, event))))

let private run (a: Adapter) =
    while a.Running do
        if pump a then procCheckpoint () |> ignore
        elif a.Running then syncUntil (wakes a) deadlineNever |> ignore
    match a.Request with
    | Some frame ->
        a.Request <- None
        WireIpc.discard frame
    | None -> ()

let private adapterMain (root: Root) : unit =
    bufCapStrict ()
    let provider = endpointReceiverForSend root.Send
    // The lane was empty when it moved here, and only this proc fills it.
    let room = endpointSendRoom root.Send
    let scratch = msgAllocScoped EventBytes
    if scratch <> 0 then
        if provider > 0 && endpointSenderForRecv root.Receive = provider && room >= RecordRoom then
            run { Root = root; Provider = provider; EmptyRoom = room; Scratch = msgPayloadK scratch
                  Peer = 0; Request = None; Expected = 0; Reply = -1; EventLength = 0
                  Opened = false; Running = true }
        msgRelease scratch
    // Closing a receiving half also drops the grant of a record still in it.
    endpointCloseSend root.Send |> ignore
    endpointCloseRecv root.Receive |> ignore
    gpuCloseServerPort root.Client
    endpointCloseRecv root.Stop |> ignore

// ---- connecting ---------------------------------------------------------------

// Runs on the caller's heap. None retires everything already moved.
let private wire (server: GpuServerPort) (tx: SendEndpoint) (rx: RecvEndpoint) (stop: RecvEndpoint)
                 (child: ProcIdentity) : Root option =
    let client = gpuMoveServerPort server child
    let send = endpointMoveSend tx child false
    let receive = endpointMoveRecv rx child false
    let cancel = endpointMoveRecv stop child false
    if gpuServerPortMoved server client && int64 send <> 0L && int64 receive <> 0L && int64 cancel <> 0L then
        Some { Client = client; Send = send; Receive = receive; Stop = cancel }
    else None

let private start (tx: SendEndpoint) (rx: RecvEndpoint) : (GpuPort * int * int * Launch.Instance) option =
    let struct (width, height) = ShellWire.decodeViewport (bootNativeViewport ())
    let struct (display, server) = wireWindow "RBT-OS" 0 0 true
    let struct (control, signal, stop) = endpointCreate 4
    let id =
        if not (gpuPortAvailable display) || int64 control = 0L then 0L<procidentity>
        else
            spawnWithEndpointWiring "window-guest" 0 (heapSize 4194304L<bytes>) 0L<bytes>
                (wire server tx rx stop) adapterMain
    if id = 0L<procidentity> then
        gpuClosePort display
        gpuCloseServerPort server
        if int64 control <> 0L then endpointRevoke control |> ignore
        None
    else
        // This proc owns the cancel lane, so its exit cancels the adapter too.
        let instance : Launch.Instance =
            { Cancel = fun () ->
                  endpointCloseSend signal |> ignore
                  endpointRevoke control |> ignore
              Retired = fun () -> trySync (Retired id) = 1 }
        Some (display, width, height, instance)

/// Connect a granted Window port. Always consumes the port, also on None. The
/// caller must still hold the right to move both halves, which must be idle.
/// The display is an ordinary window port, to use here or move once to another
/// proc before its first use. Cancel and Retired belong to the calling proc.
let connect (granted: Environment.Role) (port: Wire.Channel<unit>) : (GpuPort * int * int * Launch.Instance) option =
    let struct (tx, rx) = WireIpc.endpoints port
    let result =
        if granted.Id = role.Id && granted.Version = role.Version && granted.Rights = role.Rights
           && int64 tx <> 0L && int64 rx <> 0L then
            start tx rx
        else None
    if result.IsNone then
        // Stale tickets are rejected, so this is safe after a partial move.
        endpointCloseSend tx |> ignore
        endpointCloseRecv rx |> ignore
    result
