/// Guest side of Environment.Bootstrap. Holds initial grants until Ready, then
/// binds them to adapters. Any protocol error tears down the whole State.
module GuestInit

// Bind receives the granted channel itself. Some teardown takes ownership of
// it. None reports failure and leaves it unowned: GuestInit discards it, so the
// adapter must not close it as well.
//
// Bind, teardown and discard must not throw. The native runtime has no
// catch-all handler, so nothing here contains an exception.
type Binding = { Need: Launch.Need; Bind: Wire.Channel<unit> -> (unit -> unit) option }

// The tickets identify a live grant, pending or bound; both are 0 when vacant.
type Slot = private {
    Binding: Binding
    mutable Send: int64
    mutable Receive: int64
    mutable Pending: Wire.Channel<unit> option
    mutable Teardown: (unit -> unit) option
}

[<Literal>]
let private Collecting = 0
[<Literal>]
let private Attaching = 1
[<Literal>]
let private Running = 2
[<Literal>]
let private Closed = 3

// Single owner; calls are not synchronized. Bound.[0 .. Count - 1] holds slot
// indices in the order they were bound, including runtime additions.
type State = private {
    Slots: Slot[]
    Bound: int[]
    Discard: Wire.Frame -> unit
    mutable Count: int
    mutable Phase: int
}

let private vacate (slot: Slot) =
    slot.Send <- 0L
    slot.Receive <- 0L

// Discard takes a frame, so an unbound channel needs one only when released.
let private discardChannel (state: State) (channel: Wire.Channel<unit>) =
    let frame = Wire.create 0L 0 0
    Wire.attachChannel frame channel
    state.Discard frame

// Slots are vacated only after the release, so that a callback which re-enters
// accept still sees the grant as live and cannot have it released twice.
let private dropPending (state: State) (slot: Slot) =
    match slot.Pending with
    | None -> ()
    | Some channel ->
        slot.Pending <- None
        discardChannel state channel
        vacate slot

let private unbind (slot: Slot) =
    match slot.Teardown with
    | None -> ()
    | Some teardown ->
        slot.Teardown <- None
        teardown ()
        vacate slot

/// Idempotent. Discards unbound grants, then unbinds in reverse bind order.
let close (state: State) : unit =
    if state.Phase <> Closed then
        state.Phase <- Closed
        for i = state.Slots.Length - 1 downto 0 do
            dropPending state state.Slots.[i]
        while state.Count > 0 do
            state.Count <- state.Count - 1
            unbind state.Slots.[state.Bound.[state.Count]]

// Sharing either half with a live grant is enough to be an alias.
let private aliased (state: State) (send: int64) (receive: int64) =
    let mutable found = false
    let mutable i = 0
    while not found && i < state.Slots.Length do
        let slot = state.Slots.[i]
        found <- slot.Send = send || slot.Receive = receive
        i <- i + 1
    found

// An aliased attachment belongs to the live grant, whose own cleanup closes
// it. Discarding it here too would close the same tickets twice. The caller's
// frame always ends up empty, even if the supplied discard does not detach.
let private fail (state: State) (frame: Wire.Frame) =
    match Wire.attachment frame with
    | Wire.Empty -> ()
    | Wire.Moved (send, receive) when aliased state send receive ->
        Wire.detach frame |> ignore
    | _ ->
        state.Discard frame
        Wire.detach frame |> ignore
    close state
    false

// Rights and version match exactly; a mismatch is the same as an unknown role.
// Role IDs are unique here, so the first match on ID decides.
let private find (state: State) (role: Environment.Role) =
    let mutable i = 0
    while i < state.Slots.Length && state.Slots.[i].Binding.Need.Role.Id <> role.Id do
        i <- i + 1
    if i = state.Slots.Length then -1
    else
        let need = state.Slots.[i].Binding.Need.Role
        if need.Version = role.Version && need.Rights = role.Rights then i else -1

// Leaves the phase at Attaching on success; the caller decides what follows.
let private attach (state: State) (index: int) =
    let slot = state.Slots.[index]
    match slot.Pending with
    | None -> false
    | Some channel ->
        slot.Pending <- None
        state.Phase <- Attaching
        let bound = slot.Binding.Bind channel
        match bound with
        | None ->
            discardChannel state channel
            vacate slot
            false
        | Some teardown ->
            if state.Phase <> Attaching then
                // The adapter closed this State from inside Bind.
                teardown ()
                vacate slot
                false
            else
                slot.Teardown <- bound
                state.Bound.[state.Count] <- index
                state.Count <- state.Count + 1
                true

let private start (state: State) =
    let mutable ok = true
    for i = 0 to state.Slots.Length - 1 do
        let slot = state.Slots.[i]
        if slot.Pending.IsNone && not slot.Binding.Need.Optional then ok <- false
    let mutable i = 0
    while ok && i < state.Slots.Length do
        if state.Slots.[i].Pending.IsSome then ok <- attach state i
        i <- i + 1
    if ok then state.Phase <- Running
    else close state
    ok

let private withdraw (state: State) (index: int) =
    let slot = state.Slots.[index]
    if slot.Send = 0L || not slot.Binding.Need.Optional then
        // A required role was withdrawn, or this role was never granted.
        close state
        false
    else
        dropPending state slot
        // Leave the bind order before the teardown runs, in case it closes.
        let mutable kept = 0
        for i = 0 to state.Count - 1 do
            if state.Bound.[i] <> index then
                state.Bound.[kept] <- state.Bound.[i]
                kept <- kept + 1
        state.Count <- kept
        unbind slot
        state.Phase <> Closed

/// None if two bindings name the same role ID, or an ID, version or rights
/// value is not positive. discard releases a frame's attachment
/// (WireIpc.discard natively).
let create (bindings: Binding[]) (discard: Wire.Frame -> unit) : State option =
    // The slots are a private copy; later writes to the input have no effect.
    let slots =
        Array.map (fun (binding: Binding) ->
            { Binding = binding; Send = 0L; Receive = 0L; Pending = None; Teardown = None }) bindings
    let mutable valid = true
    for i = 0 to slots.Length - 1 do
        let role = slots.[i].Binding.Need.Role
        if role.Id <= 0 || role.Version <= 0 || role.Rights <= 0 then valid <- false
        for j = 0 to i - 1 do
            if slots.[j].Binding.Need.Role.Id = role.Id then valid <- false
    if not valid then None
    else
        Some { Slots = slots; Bound = Array.zeroCreate slots.Length
               Discard = discard; Count = 0; Phase = Collecting }

/// Consumes the frame and its attachment in every case. After false the State
/// is already closed, and the caller must close the bootstrap connection.
let accept (state: State) (frame: Wire.Frame) : bool =
    if state.Phase <> Collecting && state.Phase <> Running then fail state frame
    else
        match Environment.BootstrapCodec.tryDecode frame with
        | Some (Environment.Grant (role, port)) ->
            let index = find state role
            let struct (send, receive) = Wire.tickets port
            if index < 0 || state.Slots.[index].Send <> 0L || aliased state send receive then
                fail state frame
            else
                // The slot owns the pair now. Empty the caller's frame, so that
                // it no longer decodes as a Grant and cannot be replayed.
                Wire.detach frame |> ignore
                let slot = state.Slots.[index]
                slot.Send <- send
                slot.Receive <- receive
                slot.Pending <- Some port
                if state.Phase = Collecting then true
                elif attach state index then
                    state.Phase <- Running
                    true
                else
                    close state
                    false
        | Some Environment.Ready ->
            if state.Phase = Collecting then start state
            else fail state frame
        | Some (Environment.Withdraw role) ->
            let index = find state role
            if index < 0 then fail state frame
            else withdraw state index
        | None -> fail state frame

/// True from a successful Ready until the State closes.
let ready (state: State) : bool = state.Phase = Running
