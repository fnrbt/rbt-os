/// Bootstrap supervisor of a native guest: a direct VMM boot whose only authority
/// is the HvLink aperture. One proc owns the link and is the only one to pump it.
/// A client that blocks runs in its own proc, on channels moved into it.
///
/// Slot 1 carries Environment.Bootstrap both ways. The host sends grants, Ready
/// and later changes. The guest sends one Work grant back, then Ready once every
/// granted role has been exercised. A failure is logged and never sends Ready.
/// Both outcomes end in CLI+HLT, which the VMM sees as a power-off. Only success
/// writes the completion marker just before it.
///
/// With a window, one desktop service takes the window, generation, block and
/// render roles together and runs until its user closes it. Without one, generation
/// and block are each checked by a short service of their own, and render, which
/// means nothing alone, is refused.
///
/// To add a role: a Job case, its line in runJob and an entry in createPorts.
module NativeGuest

[<RequireQualifiedAccess>]
type private Job =
    | Work       // runs on the supervisor
    | Cpu        // no channel; part of Work
    | Generation
    | Device
    | Block
    | Window     // the desktop
    | Render     // Render/1 for the desktop; never a service of its own

// A role this guest understands. Channel is set while the host grants it.
// Epoch counts teardowns, so that a client can tell it lost its grant.
type private Port =
    { Name: string
      Role: Environment.Role
      Job: Job
      mutable Channel: Wire.Channel<unit> option
      mutable Served: bool
      mutable Epoch: int }

type private Supervisor =
    { Gate: Ring3Gate
      Link: HvLinkGuest.Link
      Ports: Port[]
      Init: GuestInit.State
      mutable Fault: string } // first link or bootstrap failure; sticky

// The channels given to one service. Only the desktop has more than Main.
type private Grants =
    { Main: Wire.Channel<unit> option
      Storage: Wire.Channel<unit> option
      Generation: Wire.Channel<unit> option
      Render: Wire.Channel<unit> option }

// A channel that a service holds. Both are 0 if it was not granted.
type private Lane =
    { Send: SendEndpoint
      Receive: RecvEndpoint }

// Copied into the service's heap: scalars and endpoints it holds itself.
type private ServiceRoot =
    { Job: Job
      Gate: Ring3Gate
      Role: Environment.Role
      MainLane: Lane
      StorageLane: Lane
      GenerationLane: Lane
      RenderLane: Lane
      Notify: SendEndpoint }

[<Literal>]
let private BootstrapSlot = 1
[<Literal>]
let private LaneCount = 16
[<Literal>]
let private RequestTimeoutMs = 10000

// QEMU's isa-debug-exit port. The VMM accepts the marker only if HLT with
// interrupts off is the guest's next voluntary exit.
[<Literal>]
let private CompletionPort = 0xF4
[<Literal>]
let private CompletionMarker = 0x2A

// waitFor and endpointTryRecv: nothing yet. Anything lower means closed.
[<Literal>]
let private Pending = -1
[<Literal>]
let private Lost = -2

// Completion words of a service.
[<Literal>]
let private Succeeded = 1
[<Literal>]
let private Failed = 2

let private log (text: string) =
    putS ("[RBT-NATIVE] " + text + "\n")

let private pause () = syncUntil Never (deadlineInMs 1L<ms>) |> ignore

// Safe to repeat, and after a move: a stale ticket is rejected.
let private closePair (channel: Wire.Channel<unit>) =
    let struct (tx, rx) = WireIpc.endpoints channel
    endpointCloseSend tx |> ignore
    endpointCloseRecv rx |> ignore

// ---- pumping ----------------------------------------------------------------

let private setFault (s: Supervisor) (why: string) =
    if s.Fault.Length = 0 then s.Fault <- why

// Move link traffic and apply grants and withdrawals, then sleep for 1 ms.
// False once the link or the bootstrap conversation has failed.
let private tick (s: Supervisor) : bool =
    if s.Fault.Length = 0 && not (HvLinkGuest.pump s.Link) then setFault s "link closed"
    let mutable budget = 64
    while budget > 0 && s.Fault.Length = 0 do
        match HvLinkGuest.tryRecv s.Link BootstrapSlot with
        | None -> budget <- 0
        | Some frame ->
            budget <- budget - 1
            // accept consumes the frame and its attachment in every case.
            if not (GuestInit.accept s.Init frame) then setFault s "bootstrap message rejected"
    if s.Fault.Length <> 0 then false
    else
        pause ()
        true

// Pump until poll returns something other than Pending. Pending means that the
// time ran out or that the supervisor has failed.
let private waitFor (s: Supervisor) (limit: int64<ms>) (poll: unit -> int) : int =
    let deadline = deadlineInMs limit
    let mutable result = poll ()
    let mutable waiting = true
    while result = Pending && waiting do
        waiting <- tick s && not (deadlinePassed deadline)
        result <- poll ()
    result

let private requestLimit = int64 RequestTimeoutMs * 1L<ms>

let private send (s: Supervisor) (tx: SendEndpoint) (frame: Wire.Frame) : bool =
    let sent =
        waitFor s requestLimit (fun () ->
            if WireIpc.trySend tx (endpointReceiverForSend tx) frame then 1
            elif endpointSendRoom tx < 0 then Lost
            else Pending)
    sent = 1

let private receive (s: Supervisor) (rx: RecvEndpoint) : Wire.Frame option =
    let length = waitFor s requestLimit (fun () -> endpointTryRecv rx)
    if length < 0 then None else WireIpc.receive rx length

// A failed send leaves an attachment with the caller, so retrying is safe.
let private sendBootstrap (s: Supervisor) (message: Environment.Bootstrap) : bool =
    let frame = Environment.BootstrapCodec.encode message
    let sent =
        waitFor s requestLimit (fun () ->
            if HvLinkGuest.trySend s.Link BootstrapSlot frame then 1 else Pending)
    sent = 1

// ---- Work -------------------------------------------------------------------

let private receiveWork (s: Supervisor) (rx: RecvEndpoint) : Environment.Work option =
    match receive s rx with
    | None -> None
    | Some frame ->
        let message = Environment.WorkCodec.tryDecode frame
        WireIpc.discard frame
        message

let private callWork (s: Supervisor) (channel: Wire.Channel<unit>) (message: Environment.Work) =
    let struct (tx, rx) = WireIpc.endpoints channel
    if send s tx (Environment.WorkCodec.encode message) then receiveWork s rx else None

// The functions below return what went wrong, or "".
let private workClient (s: Supervisor) (channel: Wire.Channel<unit>) : string =
    match callWork s channel (Environment.Work.Run 41) with
    | Some (Environment.Work.Done 42) ->
        match callWork s channel Environment.Work.Quiesce with
        | Some Environment.Work.Stopped -> ""
        | _ -> "no Stopped answer"
    | _ -> "no Done 42 answer"

let private answerWork (s: Supervisor) (tx: SendEndpoint) (request: Environment.Work) : bool =
    match Launch.work request with
    | Some reply -> send s tx (Environment.WorkCodec.encode reply)
    | None -> false

// Revoking the endpoints drops unread replies. Wait until the link has taken
// them, then give the host a moment to close its side first.
let private flushReplies (s: Supervisor) (tx: SendEndpoint) (rx: RecvEndpoint) (emptyRoom: int) : string =
    let drained =
        waitFor s requestLimit (fun () ->
            let room = endpointSendRoom tx
            if room < 0 then Lost elif room = emptyRoom then 1 else Pending)
    if drained = Pending then "return replies not delivered"
    else
        let extra = waitFor s 250L<ms> (fun () -> endpointTryRecv rx)
        if extra >= 0 then "return client sent more after Quiesce" else ""

let private answerReturn (s: Supervisor) (tx: SendEndpoint) (rx: RecvEndpoint) (emptyRoom: int) : string =
    match receiveWork s rx with
    | Some (Environment.Work.Run 41 as run) when answerWork s tx run ->
        match receiveWork s rx with
        | Some (Environment.Work.Quiesce as quiesce) when answerWork s tx quiesce ->
            flushReplies s tx rx emptyRoom
        | _ -> "return Quiesce failed"
    | _ -> "return Run 41 failed"

// Offer the host the same Work contract, with this guest as the provider.
let private serveReturn (s: Supervisor) (role: Environment.Role) : string =
    let struct (requestCtl, requestTx, requestRx) = endpointCreate 64
    let struct (replyCtl, replyTx, replyRx) = endpointCreate 64
    let fault =
        if int64 requestCtl = 0L || int64 replyCtl = 0L then "no return endpoints"
        else
            let emptyRoom = endpointSendRoom replyTx
            let port = WireIpc.pair<unit> requestTx replyRx
            if not (sendBootstrap s (Environment.Bootstrap.Grant (role, port))) then "return grant not sent"
            else answerReturn s replyTx requestRx emptyRoom
    // The owner's revocation covers all four halves, delegated or not.
    endpointRevoke requestCtl |> ignore
    endpointRevoke replyCtl |> ignore
    fault

// ---- services ---------------------------------------------------------------

let private laneOpen (lane: Lane) = int64 lane.Send <> 0L && int64 lane.Receive <> 0L

let private laneTransport (lane: Lane) : Wire.Transport =
    WireIpc.transport lane.Send lane.Receive RequestTimeoutMs

let private lanePort (lane: Lane) : Wire.Channel<unit> = WireIpc.pair<unit> lane.Send lane.Receive

let private closeLane (lane: Lane) =
    endpointCloseSend lane.Send |> ignore
    endpointCloseRecv lane.Receive |> ignore

// One transport serves both the signed init and the desktop: a second one on
// the same lanes could not tell whose reply it reads.
let private runDesktop (root: ServiceRoot) : bool =
    let generation = if laneOpen root.GenerationLane then Some (laneTransport root.GenerationLane) else None
    let storage = if laneOpen root.StorageLane then Some (lanePort root.StorageLane) else None
    let render = if laneOpen root.RenderLane then Some (lanePort root.RenderLane) else None
    let initialized =
        match generation with
        | None -> true
        | Some transport -> BootExt.nativeGeneration root.Gate transport
    initialized && BootExt.nativeDesktop root.Gate (lanePort root.MainLane) storage generation render

let private runJob (root: ServiceRoot) : bool =
    match root.Job with
    | Job.Cpu -> BootExt.nativeCpu root.Gate
    | Job.Generation -> BootExt.nativeGeneration root.Gate (laneTransport root.MainLane)
    | Job.Device -> BootExt.nativeDevice (laneTransport root.MainLane).Request
    | Job.Block -> BootExt.nativeBlock root.Role (lanePort root.MainLane)
    | Job.Window -> runDesktop root
    | Job.Work | Job.Render -> false

let private serviceMain (root: ServiceRoot) : unit =
    let ok = runJob root
    closeLane root.MainLane
    closeLane root.StorageLane
    closeLane root.GenerationLane
    closeLane root.RenderLane
    endpointTrySend root.Notify (if ok then Succeeded else Failed) |> ignore

let private isDesktop (job: Job) =
    match job with
    | Job.Window -> true
    | _ -> false

// None if a granted channel could not be moved; an absent one gives a zero lane.
let private moveLane (channel: Wire.Channel<unit> option) (child: ProcIdentity) (keepTransfer: bool) : Lane option =
    match channel with
    | None -> Some { Send = 0L<sendendpoint>; Receive = 0L<recvendpoint> }
    | Some port ->
        let struct (tx, rx) = WireIpc.endpoints port
        let lane : Lane =
            { Send = endpointMoveSend tx child keepTransfer
              Receive = endpointMoveRecv rx child keepTransfer }
        if laneOpen lane then Some lane else None

// Called by the spawn, which revokes whatever has moved if this returns None.
let private wireService (s: Supervisor) (job: Job) (role: Environment.Role) (grants: Grants)
                        (notify: SendEndpoint) (child: ProcIdentity) : ServiceRoot option =
    let signal = endpointMoveSend notify child false
    // The desktop moves its window on into the adapter's proc.
    let main = moveLane grants.Main child (isDesktop job)
    let storage = moveLane grants.Storage child false
    let generation = moveLane grants.Generation child false
    // Movable too: the desktop decides which of its procs holds this end.
    let render = moveLane grants.Render child true
    match main, storage, generation, render with
    | Some mainLane, Some storageLane, Some generationLane, Some renderLane when int64 signal <> 0L ->
        let root : ServiceRoot =
            { Job = job; Gate = s.Gate; Role = role
              MainLane = mainLane; StorageLane = storageLane; GenerationLane = generationLane
              RenderLane = renderLane
              Notify = signal }
        Some root
    | _ -> None

let private closeGrant (channel: Wire.Channel<unit> option) =
    match channel with
    | Some port -> closePair port
    | None -> ()

// How to wait for a service's completion word.
let private awaitCheck (s: Supervisor) (result: RecvEndpoint) : int =
    waitFor s 120000L<ms> (fun () -> endpointTryRecv result)

// A desktop has no time limit. Once its window is withdrawn it sees that lane
// close, and then gets a bounded time to finish.
let private awaitDesktop (s: Supervisor) (withdrawn: unit -> bool) (result: RecvEndpoint) : int =
    let mutable outcome = endpointTryRecv result
    let mutable active = true
    while outcome = Pending && active do
        active <- tick s && not (withdrawn ())
        outcome <- endpointTryRecv result
    if outcome = Pending then waitFor s requestLimit (fun () -> endpointTryRecv result) else outcome

// Run a job in its own proc and heap while this one keeps pumping, and return
// after that proc has retired. Takes ownership of the channels.
let private runService (s: Supervisor) (job: Job) (role: Environment.Role) (grants: Grants)
                       (awaitResult: RecvEndpoint -> int) : string =
    let struct (ctl, notify, result) = endpointCreate 4
    let struct (heap, stack) =
        if isDesktop job then struct (BootExt.nativeDesktopHeap (), 524288L<bytes>)
        else struct (heapSize 33554432L<bytes>, 0L<bytes>)
    let id =
        if int64 ctl = 0L then 0L<procidentity>
        else
            spawnWithEndpointWiring (if isDesktop job then "native-desktop" else "native-service") 0 heap stack
                (fun child -> wireService s job role grants notify child) serviceMain
    let fault =
        if int64 id = 0L then "service not started"
        else
            let outcome = awaitResult result
            if outcome = Pending then "service did not finish"
            else
                let retired = waitFor s requestLimit (fun () -> if rtProcRetired id then 1 else Pending)
                if retired <> 1 then "service did not retire"
                else
                    // Return its stack and heap now, not at a later spawn.
                    procReapDead ()
                    if outcome = Succeeded then ""
                    elif outcome = Failed then "service failed"
                    else "service ended without a result"
    endpointRevoke ctl |> ignore
    // Covers a channel that was never moved; otherwise this does nothing.
    closeGrant grants.Main
    closeGrant grants.Storage
    closeGrant grants.Generation
    closeGrant grants.Render
    fault

// ---- roles ------------------------------------------------------------------

// Built on the supervisor's heap. Every role is optional, in order of use.
let private createPorts () : Port[] =
    let port name job id rights : Port =
        { Name = name; Job = job; Channel = None; Served = false; Epoch = 0
          Role = { Id = id; Version = 1; Rights = rights } }
    [| port "work" Job.Work 1 1
       port "generation" Job.Generation 16 1
       port "device" Job.Device 19 1
       port "block" Job.Block 18 7
       port "window" Job.Window 20 1
       port "render" Job.Render 21 1 |]

// Binding only records the channel; the main loop starts its client. That also
// covers a role that is granted, or granted again, after Ready.
let private binding (port: Port) : GuestInit.Binding =
    { Need = { Role = port.Role; Optional = true }
      Bind = fun channel ->
        port.Channel <- Some channel
        port.Served <- false
        Some (fun () ->
            port.Channel <- None
            port.Epoch <- port.Epoch + 1
            closePair channel) }

let private waiting (port: Port) = port.Channel.IsSome && not port.Served

// Roles that the desktop takes along with its window.
let private desktopRole (port: Port) =
    match port.Job with
    | Job.Generation | Job.Block | Job.Render -> true
    | _ -> false

let private onlyMain (channel: Wire.Channel<unit> option) : Grants =
    { Main = channel; Storage = None; Generation = None; Render = None }

// The desktop's grants: its window, and what its companions hold.
let private desktopGrants (channel: Wire.Channel<unit>) (companions: Port[]) : Grants =
    let mutable storage = None
    let mutable generation = None
    let mutable render = None
    for port in companions do
        match port.Job with
        | Job.Block -> storage <- port.Channel
        | Job.Generation -> generation <- port.Channel
        | Job.Render -> render <- port.Channel
        | _ -> ()
    { Main = Some channel; Storage = storage; Generation = generation; Render = render }

let private runClient (s: Supervisor) (port: Port) (channel: Wire.Channel<unit>) (companions: Port[]) : string =
    match port.Job with
    | Job.Work ->
        let fault = workClient s channel
        closePair channel
        fault
    | Job.Window ->
        let epoch = port.Epoch
        // While this proc still holds the channel, which runService moves.
        HvLinkGuest.bindWindow s.Link channel
        runService s Job.Window port.Role (desktopGrants channel companions)
            (awaitDesktop s (fun () -> port.Epoch <> epoch))
    | Job.Render ->
        // nextPort offers this only when no window is waiting to take it along.
        closePair channel
        "granted without a window"
    | job -> runService s job port.Role (onlyMain (Some channel)) (awaitCheck s)

// Work also covers this guest's own CPU use and the offer back to the host.
let private afterClient (s: Supervisor) (port: Port) : string =
    match port.Job with
    | Job.Work ->
        let cpu = runService s Job.Cpu port.Role (onlyMain None) (awaitCheck s)
        if cpu.Length <> 0 then "cpu: " + cpu
        else serveReturn s port.Role
    | _ -> ""

// The first of these ports to be withdrawn since its epoch was taken, or "".
let private withdrawnPort (ports: Port[]) (epochs: int[]) : string =
    let mutable name = ""
    for i = 0 to ports.Length - 1 do
        if name.Length = 0 && ports.[i].Epoch <> epochs.[i] then name <- ports.[i].Name
    name

let private servePort (s: Supervisor) (port: Port) (channel: Wire.Channel<unit>) : string =
    let companions =
        if isDesktop port.Job then Array.filter (fun other -> desktopRole other && waiting other) s.Ports
        else [||]
    let used = Array.append [| port |] companions
    let epochs = Array.map (fun (other: Port) -> other.Epoch) used
    for other in used do other.Served <- true
    let client = runClient s port channel companions
    let withdrawn = withdrawnPort used epochs
    let fault =
        // A link failure or a withdrawal explains whatever the client saw.
        if s.Fault.Length <> 0 then s.Fault
        elif withdrawn.Length <> 0 then withdrawn + " withdrawn while in use"
        elif client.Length <> 0 then client
        else
            let after = afterClient s port
            if s.Fault.Length <> 0 then s.Fault else after
    if fault.Length = 0 then
        for other in used do log (other.Name + " OK")
        ""
    else port.Name + ": " + fault

// While a window waits, its desktop's roles wait for it too.
let private nextPort (s: Supervisor) : Port option =
    let desktop = Array.exists (fun (port: Port) -> isDesktop port.Job && waiting port) s.Ports
    let mutable found = None
    for port in s.Ports do
        if found.IsNone && waiting port && not (desktop && desktopRole port) then found <- Some port
    found

let private serveAll (s: Supervisor) : string =
    let mutable fault = ""
    let mutable served = 0
    let mutable more = true
    while more do
        match nextPort s with
        | None -> more <- false
        | Some port ->
            match port.Channel with
            | None -> ()
            | Some channel ->
                fault <- servePort s port channel
                served <- served + 1
                // Closing the desktop ends the guest.
                more <- fault.Length = 0 && not (isDesktop port.Job)
    if fault.Length <> 0 then fault
    elif served = 0 then "no role was granted"
    else ""

// ---- lifecycle --------------------------------------------------------------

let private supervise (s: Supervisor) : string =
    let ready = waitFor s 30000L<ms> (fun () -> if GuestInit.ready s.Init then 1 else Pending)
    if ready <> 1 then
        if s.Fault.Length <> 0 then s.Fault else "no bootstrap Ready"
    else
        let fault = serveAll s
        if fault.Length <> 0 then fault
        elif sendBootstrap s Environment.Bootstrap.Ready then ""
        elif s.Fault.Length <> 0 then s.Fault
        else "completion not sent"

let private runLink (gate: Ring3Gate) (link: HvLinkGuest.Link) : string =
    let ports = createPorts ()
    match GuestInit.create (Array.map binding ports) WireIpc.discard with
    | None -> "bad role table"
    | Some init ->
        let s : Supervisor = { Gate = gate; Link = link; Ports = ports; Init = init; Fault = "" }
        let fault = supervise s
        // On success Ready is already published on the link, ahead of the
        // closures that follow.
        GuestInit.close init
        fault

// Let the last messages and closures out. The host may already have closed the
// link, which is no longer an error.
let private drainLink (link: HvLinkGuest.Link) : unit =
    let mutable turns = 20
    while turns > 0 && HvLinkGuest.pump link do
        pause ()
        turns <- turns - 1

let private boot (gate: Ring3Gate) : string =
    if bootCpuCount () <> 1 then "requires one vCPU"
    elif not (EnvMemory.nativeCheck ()) then "memory check failed"
    else
        match HvLinkGuest.openLink (bootNativeLink ()) LaneCount with
        | None -> "link not available"
        | Some link ->
            let fault = runLink gate link
            drainLink link
            // Release drops frames that pump still holds, so it follows the
            // drain. Published records, Ready included, stay readable by the
            // host after it. Nothing may use the link from here on.
            HvLinkGuest.release link
            fault

// With one vCPU, HLT with interrupts off never returns. Any I/O after the marker
// would cancel it, so the console is flushed first, and no other proc may run
// in between.
let private halt (completed: bool) : unit =
    irqSaveDisable () |> ignore
    serialFlushTerminal ()
    if completed then ioWr8 (ioPortOf CompletionPort) 0<regoff> CompletionMarker
    while true do
        irqSaveDisable () |> ignore
        ArchHw.cpuHalt ()

let private supervisorMain (gate: Ring3Gate) : unit =
    let fault = boot gate
    if fault.Length <> 0 then log ("FAILED: " + fault)
    halt (fault.Length = 0)

/// Call once on the BSP, after procInit and with interrupts enabled. The
/// supervisor first runs when the caller enters procSchedule, and the caller logs
/// that dispatch.
let start (gate: Ring3Gate) : unit =
    let pid = spawnWith "native-guest" 0 (heapSize 16777216L<bytes>) 0L<bytes> gate supervisorMain
    if pid = 0<pid> then kernelPanic "[RBT-NATIVE] supervisor spawn failed"
