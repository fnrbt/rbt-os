/// "Paste/1": one application's Paste.Client carried over CapRpc.
///   1 drop            (Empty -> Empty)
///   2 offer           (Bytes -> Word)   1 accepted, 0 refused
///   3 offerSensitive  (Bytes -> Word)
///   4 request         (Empty -> Word)   positive ticket, or Error denied
///   5 poll            (Word  -> Bytes)  approved text, Error pending, or Error denied
///   6 cancel          (Word  -> Empty)  or Error denied
/// Tickets mean something only to the endpoint that issued them. There is deliberately no
/// method for history, chooser state, approval, source or focus.
module PasteRpc

let private opDrop = 1
let private opOffer = 2
let private opOfferSensitive = 3
let private opRequest = 4
let private opPoll = 5
let private opCancel = 6

// The first four match CapRpc's codes, which HOST_TEST without CAPRPC_HOST does not compile.
let private errUnknown = 2
let private errBadType = 3
let private errExhausted = 4
let private errDenied = 5
let private errPending = 6

let private lastTicket = 0x7FFFFFFFFFFFFFFFL

let private validSize (length: int) : bool = length >= 1 && length <= Paste.maxBytes

// ---------------------------------------------------------------- provider side
type private EndpointState = {
    Served: Paste.Client
    mutable Active: Paste.Ticket option
    mutable Issued: int64                // the active ticket's number; never reused
}

let private activeTicket (state: EndpointState) (number: int64) : Paste.Ticket option =
    if number > 0L && number = state.Issued then state.Active else None

let private endpointDrop (state: EndpointState) : CapRpc.RVal =
    let outstanding = state.Active
    state.Active <- None
    match outstanding with
    | Some ticket -> Paste.cancel ticket
    | None -> ()
    Paste.close state.Served
    CapRpc.REmpty

let private endpointOffer (state: EndpointState) (sensitive: bool) (data: byte[]) : CapRpc.RVal =
    if isNull data then CapRpc.RError errBadType
    elif not (validSize data.Length) then CapRpc.RError errBadType
    elif Paste.offer state.Served sensitive data then CapRpc.RWord 1L
    else CapRpc.RWord 0L

// Paste.request refuses while an earlier request is pending or approved but unpolled, so
// success means the previous ticket, if any, is already obsolete.
let private endpointRequest (state: EndpointState) : CapRpc.RVal =
    if state.Issued = lastTicket then CapRpc.RError errExhausted
    else
        match Paste.request state.Served with
        | None -> CapRpc.RError errDenied
        | Some ticket ->
            let previous = state.Active
            state.Issued <- state.Issued + 1L
            state.Active <- Some ticket
            match previous with
            | Some stale -> Paste.cancel stale
            | None -> ()
            CapRpc.RWord state.Issued

let private endpointPoll (state: EndpointState) (number: int64) : CapRpc.RVal =
    match activeTicket state number with
    | None -> CapRpc.RError errDenied
    | Some ticket ->
        match Paste.poll ticket with
        | Paste.Pending -> CapRpc.RError errPending
        | Paste.Cancelled ->
            state.Active <- None
            CapRpc.RError errDenied
        | Paste.Delivered data ->
            state.Active <- None
            if Paste.validText data then CapRpc.RBytes data else CapRpc.RError errDenied

let private endpointCancel (state: EndpointState) (number: int64) : CapRpc.RVal =
    match activeTicket state number with
    | None -> CapRpc.RError errDenied
    | Some ticket ->
        state.Active <- None
        Paste.cancel ticket
        CapRpc.REmpty

let private endpointCall (state: EndpointState) (op: int) (arg: CapRpc.RVal) : CapRpc.RVal =
    if op < opDrop || op > opCancel then CapRpc.RError errUnknown
    else
        match arg with
        | CapRpc.REmpty when op = opDrop -> endpointDrop state
        | CapRpc.REmpty when op = opRequest -> endpointRequest state
        | CapRpc.RBytes data when op = opOffer -> endpointOffer state false data
        | CapRpc.RBytes data when op = opOfferSensitive -> endpointOffer state true data
        | CapRpc.RWord number when op = opPoll -> endpointPoll state number
        | CapRpc.RWord number when op = opCancel -> endpointCancel state number
        | _ -> CapRpc.RError errBadType

/// Serve one host-issued client. Calls must be serialized. Payload arrays are passed
/// through uncopied: an offer is borrowed for the call, a delivered array is the caller's.
let endpoint (client: Paste.Client) : (int -> CapRpc.RVal -> CapRpc.RVal) =
    let state : EndpointState = { Served = client; Active = None; Issued = 0L }
    fun op arg -> endpointCall state op arg

// ---------------------------------------------------------------- application side
type private ProxyState = {
    Call: int -> CapRpc.RVal -> CapRpc.RVal
    mutable RouteOpen: bool
    mutable Current: int64               // outstanding ticket, or 0
    mutable Newest: int64                // highest ticket number accepted so far
}

let private proxyLive (state: ProxyState) (number: int64) : bool =
    state.RouteOpen && state.Current = number

let private proxyCancel (state: ProxyState) (number: int64) : unit =
    if proxyLive state number then
        state.Current <- 0L
        state.Call opCancel (CapRpc.RWord number) |> ignore

let private proxyPoll (state: ProxyState) (number: int64) : Paste.Outcome =
    if not (proxyLive state number) then Paste.Cancelled
    else
        match state.Call opPoll (CapRpc.RWord number) with
        | CapRpc.RError code when code = errPending -> Paste.Pending
        | CapRpc.RError code when code = errDenied ->
            state.Current <- 0L
            Paste.Cancelled
        | CapRpc.RBytes data when Paste.validText data ->
            state.Current <- 0L
            Paste.Delivered data
        | _ ->
            // The provider may still hold the ticket, which would block later requests.
            proxyCancel state number
            Paste.Cancelled

let private proxyRequest (state: ProxyState) : Paste.Ticket option =
    if not state.RouteOpen then None
    else
        match state.Call opRequest CapRpc.REmpty with
        | CapRpc.RWord number when number > state.Newest ->
            state.Newest <- number
            state.Current <- number
            Some (Paste.makeTicket (fun () -> proxyPoll state number) (fun () -> proxyCancel state number))
        | _ -> None

let private proxyOffer (state: ProxyState) (sensitive: bool) (data: byte[]) : bool =
    if not state.RouteOpen then false
    else
        match state.Call (if sensitive then opOfferSensitive else opOffer) (CapRpc.RBytes data) with
        | CapRpc.RWord 1L -> true
        | _ -> false

// The provider's drop cancels its outstanding ticket. Tickets held here go dead first.
let private proxyClose (state: ProxyState) : unit =
    if state.RouteOpen then
        state.RouteOpen <- false
        state.Current <- 0L
        state.Call opDrop CapRpc.REmpty |> ignore

/// A client over a route dedicated to it. Any reply outside the protocol is a refusal.
let proxy (call: int -> CapRpc.RVal -> CapRpc.RVal) : Paste.Client =
    let state : ProxyState = { Call = call; RouteOpen = true; Current = 0L; Newest = 0L }
    Paste.makeClient
        (fun sensitive data -> proxyOffer state sensitive data)
        (fun () -> proxyRequest state)
        (fun () -> proxyClose state)

#if !HOST_TEST || CAPRPC_HOST

// ---------------------------------------------------------------- CapRpc.Value
let private interfaceName = "Paste/1"

let private wipe (data: byte[]) : unit =
    for i = 0 to data.Length - 1 do data.[i] <- 0uy

// Borrows the buffer. The length is checked before anything is allocated.
let private thaw frozen : byte[] option =
    if validSize (CapRpc.byteLength frozen) then CapRpc.frozenToBytes frozen else None

// The server loop releases the argument, so the service only borrows it.
let private serve (call: int -> CapRpc.RVal -> CapRpc.RVal) (op: int) (arg: CapRpc.Value) : CapRpc.RVal =
    match arg with
    | CapRpc.Empty -> call op CapRpc.REmpty
    | CapRpc.Word number -> call op (CapRpc.RWord number)
    | CapRpc.Bytes frozen ->
        match thaw frozen with
        | None -> CapRpc.RError errBadType
        | Some data ->
            let reply = call op (CapRpc.RBytes data)
            wipe data
            reply
    | _ -> CapRpc.RError errBadType

// Delivered bytes belong to this adapter: freeze a private copy, then clear them.
let private toReply (reply: CapRpc.RVal) : CapRpc.Value =
    match reply with
    | CapRpc.REmpty -> CapRpc.Empty
    | CapRpc.RWord number -> CapRpc.Word number
    | CapRpc.RError code -> CapRpc.Error code
    | CapRpc.RBytes data ->
        let frozen = CapRpc.freezeBytes data
        wipe data
        if CapRpc.byteLength frozen < 0 then CapRpc.Error errExhausted else CapRpc.Bytes frozen
    | _ -> CapRpc.Error errBadType

/// Export one host-issued client. Dropping the capability, or losing its route, closes it.
let service (client: Paste.Client) : CapRpc.Value =
    let call = endpoint client
    let methodOf (op: int) (name: string) (input: int) (output: int) =
        CapRpc.methodOf op name input output (fun arg -> toReply (serve call op arg))
    CapRpc.serviceWithDrop interfaceName (fun () -> call opDrop CapRpc.REmpty |> ignore) [|
        methodOf opOffer "offer" CapRpc.bytesKind CapRpc.wordKind
        methodOf opOfferSensitive "offerSensitive" CapRpc.bytesKind CapRpc.wordKind
        methodOf opRequest "request" CapRpc.emptyKind CapRpc.wordKind
        methodOf opPoll "poll" CapRpc.wordKind CapRpc.bytesKind
        methodOf opCancel "cancel" CapRpc.wordKind CapRpc.emptyKind
    |]

// Release whatever an off-protocol reply carried. A Capability is left to its route: a
// remoteChan peer can name target 0, and dropping that alias would close our route twice.
let rec private discard (value: CapRpc.Value) : unit =
    match value with
    | CapRpc.Bytes frozen -> CapRpc.releaseBytes frozen
#if !HOST_TEST
    | CapRpc.Image image -> boxRelease image
    | CapRpc.TrustedCode code -> rboRelease code
    | CapRpc.Remote _ -> CapRpc.release value |> ignore
    | CapRpc.Handoff channel -> CapRpc.release (CapRpc.root channel) |> ignore
#endif
    | CapRpc.Tuple items | CapRpc.List items ->
        for i = 0 to items.Length - 1 do discard items.[i]
    | CapRpc.Record fields ->
        for i = 0 to fields.Length - 1 do
            let (_, item) = fields.[i]
            discard item
    | _ -> ()

let private ofReply (reply: CapRpc.Value) : CapRpc.RVal =
    match reply with
    | CapRpc.Empty -> CapRpc.REmpty
    | CapRpc.Word number -> CapRpc.RWord number
    | CapRpc.Error code -> CapRpc.RError code
    | CapRpc.Bytes frozen ->
        let data = thaw frozen
        CapRpc.releaseBytes frozen
        match data with
        | Some bytes -> CapRpc.RBytes bytes
        | None -> CapRpc.RError errBadType
    | _ ->
        discard reply
        CapRpc.RError errBadType

let private invokeRemote (target: CapRpc.Value) (op: int) (arg: CapRpc.RVal) : CapRpc.RVal =
    match arg with
    | CapRpc.REmpty -> ofReply (CapRpc.invoke target op CapRpc.Empty)
    | CapRpc.RWord number -> ofReply (CapRpc.invoke target op (CapRpc.Word number))
    | CapRpc.RBytes data ->
        if not (validSize data.Length) then CapRpc.RError errBadType
        else
            let frozen = CapRpc.freezeBytes data
            if CapRpc.byteLength frozen < 0 then CapRpc.RError errExhausted
            else
                let reply = CapRpc.invoke target op (CapRpc.Bytes frozen)
                CapRpc.releaseBytes frozen
                ofReply reply
    | _ -> CapRpc.RError errBadType

/// Use a "Paste/1" capability, local or remote. Always consumes `target`: closing the client
/// drops it, and on None it has already been dropped.
let client (target: CapRpc.Value) : Paste.Client option =
    match CapRpc.invoke target 0 (CapRpc.Word -1L) with
    | CapRpc.Text name when name = interfaceName -> Some (proxy (fun op arg -> invokeRemote target op arg))
    | other ->
        discard other
        match target with
        | CapRpc.Capability _ -> CapRpc.release target |> ignore
        | _ -> discard target
        None

#endif
