/// Launch.Launcher support for trusted managed code: a separate heap, not an
/// isolation boundary, so only ever Isolation 0.
///
/// The entry must be a top-level function named directly at the call:
///   Launch.schedule scope (fun () -> ManagedLaunch.start watch name heap stack image scope entry)
/// Never store it in a record or capture it from a parameter: the compiler takes
/// the child's module slots from that call site.
module ManagedLaunch

/// All that crosses to the child's heap. The image must be plain immutable data.
type Boot<'image> = { Image: 'image; Requests: RecvEndpoint }

/// The identity of the process a launcher started, for an event-driven wait.
type Watch = private { mutable Id: ProcIdentity }
let watch () : Watch = { Id = 0L<procidentity> }

/// True once start has created a process, even if it has since retired.
let spawned (watch: Watch) : bool = watch.Id <> 0L<procidentity>

let private laneSlots = 64

let private closePort (port: Wire.Channel<unit>) =
    let struct (tx, rx) = WireIpc.endpoints port
    endpointCloseSend tx |> ignore
    endpointCloseRecv rx |> ignore

// An attachment needs an empty lane, so a second Grant waits for the child to
// read the first. Bounded, and a child that exits closes the lane. On false the
// frame still owns its channel, as Launch requires.
let private send (tx: SendEndpoint) (peer: int) (frame: Wire.Frame) : bool =
    let room = if Wire.kind frame = 0 then Wire.count frame + 4 else laneSlots - 1
    syncUntil (EndpointWritable (tx, room)) (deadlineInMs 2000L<ms>) = 1
    && WireIpc.trySend tx peer frame

// True once the process has stopped and its stack and heap are free. A dead
// process can keep both until something reaps it.
let private reclaimed (id: ProcIdentity) : bool =
    if not (rtProcRetired id) then false
    else
        if rtProcWindowPages id <> 0 then procReapDead ()
        rtProcWindowPages id = 0

/// Charge the scope for a process of these sizes, spawn entry and move the
/// scope's grants to it. The charge is released if the spawn fails, or once the
/// process has retired and its pages are free. None means that nothing is left
/// running; when the budget is too small, nothing was spawned at all.
let start (watch: Watch) (name: string) (heap: HeapSize) (stack: int64<bytes>) (image: 'image) (scope: Launch.Root)
          ([<HeapEntry>] entry: Boot<'image> -> unit) : Launch.Instance option =
    match EnvManagedMemory.reserve scope heap stack with
    | None -> None
    | Some release ->
        let struct (_, tx, rx) = endpointCreate laneSlots
        if tx = 0L<sendendpoint> then
            release ()
            None
        else
            let id =
                spawnWithEndpointWiring name 0 heap stack
                    (fun child ->
                        let requests = endpointMoveRecv rx child false
                        if requests = 0L<recvendpoint> then None
                        else Some { Image = image; Requests = requests }) entry
            if id = 0L<procidentity> then
                endpointCloseSend tx |> ignore
                endpointCloseRecv rx |> ignore
                release ()
                None
            else
                watch.Id <- id
                let retired () =
                    if reclaimed id then
                        release ()
                        true
                    else false
                let peer = endpointReceiverForSend tx
                if Launch.bootstrap scope (send tx peer) then
                    // Processes are cooperative: this and the withdrawn ports ask
                    // the child to stop. Only the scheduler says that it did.
                    Some { Launch.Instance.Cancel = (fun () -> endpointCloseSend tx |> ignore)
                           Launch.Instance.Retired = retired }
                else
                    // The child sees EOF before Ready, or its ports withdrawn.
                    endpointCloseSend tx |> ignore
                    waitRetired id deadlineNever |> ignore
                    retired () |> ignore
                    None

/// Block until the process has retired. False if other work in its root has not.
let awaitRetired (watch: Watch) (instance: Launch.Instance) : bool =
    waitRetired watch.Id deadlineNever |> ignore
    instance.Retired ()

/// The grants a child has accepted. It owns them until finish.
type Grants = private { Init: GuestInit.State; Granted: Wire.Channel<unit> option[] }

let private binding (granted: Wire.Channel<unit> option[]) (index: int) (need: Launch.Need) : GuestInit.Binding =
    { Need = need
      Bind = fun channel ->
        granted.[index] <- Some channel
        Some (fun () ->
            granted.[index] <- None
            closePort channel) }

/// Child side: feed the bootstrap connection to GuestInit until Ready. None
/// means refused or cancelled; everything received has then been closed.
let accept (boot: Boot<'image>) (needs: Launch.Need[]) : Grants option =
    let granted : Wire.Channel<unit> option[] = Array.create needs.Length None
    let bindings = Array.init needs.Length (fun i -> binding granted i needs.[i])
    match GuestInit.create bindings WireIpc.discard with
    | None ->
        endpointCloseRecv boot.Requests |> ignore
        None
    | Some init ->
        let mutable ok = true
        while ok && not (GuestInit.ready init) do
            let length = syncUntil (endpointRecvEvent boot.Requests) deadlineNever
            let received = if length < 0 then None else WireIpc.receive boot.Requests length
            match received with
            | None -> ok <- false
            // This consumes the frame and its attachment in every case.
            | Some frame -> ok <- GuestInit.accept init frame
        if ok then Some { Init = init; Granted = granted }
        else
            GuestInit.close init
            endpointCloseRecv boot.Requests |> ignore
            None

/// The port granted for needs.[index]; None for an absent optional role.
let port (grants: Grants) (index: int) : Wire.Channel<unit> option = grants.Granted.[index]

/// Close every granted port, then the bootstrap connection.
let finish (boot: Boot<'image>) (grants: Grants) : unit =
    GuestInit.close grants.Init
    endpointCloseRecv boot.Requests |> ignore

/// A received port that speaks CapRpc, as its root capability.
let remote (port: Wire.Channel<unit>) : CapRpc.Value =
    let struct (tx, rx) = WireIpc.endpoints port
    let route : CapRpc.Channel = { Send = tx; Receive = rx }
    CapRpc.root route
