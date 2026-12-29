/// Serves one DeviceGrant lease on one Launch port.
/// A binding belongs to the proc that owns the broker and never leaves its
/// heap. The client gets only the port's channel. The launcher holds the
/// client endpoints in this same proc and bridges them into the environment,
/// so the pinned peer is this proc's own serial.
module DevicePort

/// Exclusive use of the assigned device: one contract version, one right.
let role : Environment.Role = { Id = 19; Version = 1; Rights = 1 }

// Both lanes hold one maximum-size record. An empty lane has cap - 1 words free.
let private laneWords = 32

type private State =
    { Lease: DeviceGrant.Lease
      Peer: int
      RequestCtl: EndpointCtl
      ReplyCtl: EndpointCtl
      Requests: RecvEndpoint
      Replies: SendEndpoint
      mutable Open: bool     // admission; cleared once, by cut
      mutable Drained: bool  // the one hardware drain has begun
      mutable Retired: bool  // that drain succeeded
      mutable Count: int }

type Binding = private { State: State; Port: Launch.Port }

[<RequireQualifiedAccess>]
type Pump =
    | Idle     // no request, or the client has not read the last reply
    | Served   // one reply sent, possibly a denial
    | Closed   // disconnected or already withdrawn; drained, but see retired
    | Faulted  // protocol, identity or send failure; drained, but see retired

// Launch's Withdraw callback, which must not block: no hardware access here.
// Nothing is dispatched once Open is false. The pump may already have cut the
// port. If an endpoint can no longer be revoked, this side is closed.
let private cut (state: State) : unit =
    if state.Open then
        state.Open <- false
        if not (endpointRevoke state.RequestCtl) then endpointCloseRecv state.Requests |> ignore
        if not (endpointRevoke state.ReplyCtl) then endpointCloseSend state.Replies |> ignore

// May sleep while the device settles and is scrubbed, so never call this from a
// Launch callback. Until it succeeds the broker still counts the lease as
// outstanding and refuses to acquire. A failed drain quarantines the device
// and is not retried.
let private drain (state: State) : unit =
    cut state
    if not state.Drained then
        state.Drained <- true
        state.Retired <- DeviceGrant.revoke state.Lease

/// Acquire the device and create its port. None, with nothing left allocated,
/// if endpoints are unavailable or the device is already leased. Must run on
/// the broker's owner, a spawned proc: pid 0 has no serial to pin.
let bind (broker: DeviceGrant.Broker) : Binding option =
    let struct (requestCtl, requestSend, requestRecv) = endpointCreate laneWords
    let struct (replyCtl, replySend, replyRecv) = endpointCreate laneWords
    let discard () : unit =
        if requestCtl <> 0L<endpointctl> then endpointRevoke requestCtl |> ignore
        if replyCtl <> 0L<endpointctl> then endpointRevoke replyCtl |> ignore
    let peer : int =
        if requestCtl = 0L<endpointctl> || replyCtl = 0L<endpointctl> then 0
        else endpointSenderForRecv requestRecv
    if peer <= 0 || endpointReceiverForSend replySend <> peer then
        discard ()
        None
    else
        match DeviceGrant.acquire broker with
        | None ->
            discard ()
            None
        | Some (lease: DeviceGrant.Lease) ->
            let state : State =
                { Lease = lease; Peer = peer
                  RequestCtl = requestCtl; ReplyCtl = replyCtl
                  Requests = requestRecv; Replies = replySend
                  Open = true; Drained = false; Retired = false; Count = 0 }
            let port : Launch.Port =
                { Role = role
                  Channel = WireIpc.pair<unit> requestSend replyRecv
                  Withdraw = fun () -> cut state }
            Some { State = state; Port = port }

let port (binding: Binding) : Launch.Port = binding.Port

/// Trusted callers only: lets the owner check that a retired lease is refused.
/// The lease itself stays live between Launch's withdrawal and the drain.
let lease (binding: Binding) : DeviceGrant.Lease = binding.State.Lease

/// Replies accepted by the reply endpoint, including denied operations.
let replies (binding: Binding) : int = binding.State.Count

/// True while requests are admitted. False does not mean the hardware is quiet.
let active (binding: Binding) : bool = binding.State.Open

/// True once the hardware drain has succeeded. Still false after Launch's
/// withdrawal alone, and for good if the device was quarantined.
let retired (binding: Binding) : bool = binding.State.Retired

/// Stop admission, revoke both endpoints and drain the hardware, then check
/// retired. Launch's withdrawal does only the first two, so the owner must
/// still call this or pump. May sleep: not for use in a Launch callback.
/// Idempotent.
let withdraw (binding: Binding) : unit = drain binding.State

let private finish (state: State) (result: Pump) : Pump =
    drain state
    result

let private answer (state: State) (request: Device.Message) : Pump =
    match DeviceGrant.dispatch state.Lease request with
    | Device.Message.Result (status, value) ->
        let reply : Wire.Frame = Device.MessageCodec.encode (Device.Message.Result (status, value))
        if WireIpc.trySend state.Replies state.Peer reply then
            state.Count <- state.Count + 1
            Pump.Served
        else finish state Pump.Faulted
    | _ -> finish state Pump.Faulted

let private serve (state: State) (length: int) : Pump =
    match WireIpc.receive state.Requests length with
    | None -> finish state Pump.Faulted
    | Some (frame: Wire.Frame) ->
        match Device.MessageCodec.tryDecode frame with
        | None | Some (Device.Message.Result _) ->
            // Discard releases whatever a malformed record had attached.
            WireIpc.discard frame
            finish state Pump.Faulted
        | Some (request: Device.Message) -> answer state request

/// Serve at most one request, without waiting for one. The next request stays
/// queued until the client has read the previous reply. A transfer, or the
/// drain of a closed port, may sleep.
let pump (binding: Binding) : Pump =
    let state : State = binding.State
    if not state.Open then finish state Pump.Closed
    else
        // Zero means the lane is gone; any other serial is not our client.
        let sender : int = endpointSenderForRecv state.Requests
        let receiver : int = endpointReceiverForSend state.Replies
        if sender = 0 || receiver = 0 then finish state Pump.Closed
        elif sender <> state.Peer || receiver <> state.Peer then finish state Pump.Faulted
        else
            let room : int = endpointSendRoom state.Replies
            if room < 0 then finish state Pump.Closed
            elif room < laneWords - 1 then Pump.Idle
            else
                let length : int = endpointTryRecv state.Requests
                if length = ENDPOINT_CLOSED then finish state Pump.Closed
                elif length = -1 then Pump.Idle
                else serve state length
