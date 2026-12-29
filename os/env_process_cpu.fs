module EnvProcessCpu

// Provider of role 23, delegated child processes: a scheduling domain whose client
// speaks Environment.Work. It is separate from role 2, the metered Cpu protocol
// of CpuDomain, which gives its client no conversation with what it starts.
//
// A client holds one ordinary endpoint pair speaking Environment.Work:
//   Run v    starts a new worker process and forwards v to it. The answer is the
//            worker's Done, or Stopped if it was refused or the worker failed.
//   Quiesce  forwards Quiesce to every worker, waits for each to stop and exit,
//            then answers Stopped. Later Runs are refused.
// A worker keeps its slot after Done, until Quiesce. Answers to concurrent Runs
// come in completion order.
//
// The only authority is what start is given: the gate, an approved image and a
// Root. Workers are derived from that root, so its budget is the only admission
// control and revoking it, or any ancestor, ends them all. Closing the client's
// pair does the same.
//
// The owner calls step from one process on the BSP. That process must have been
// spawned: WireIpc does not deliver to the boot context, whose serial is 0.

let workRole : Environment.Role = { Id = 1; Version = 1; Rights = 1 }
let childRole : Environment.Role = { Id = 23; Version = 1; Rights = 1 }

// ---- endpoint pairs ---------------------------------------------------------

/// One side of a connection whose two sides both belong to this process.
type Lane = { Send: SendEndpoint; Receive: RecvEndpoint }

type Connection = { Near: Lane; Far: Lane }

[<RequireQualifiedAccess>]
type Received =
    | Nothing
    | Message of Environment.Work
    | Closed // also after a malformed record

let private laneWords = 64

/// Idempotent, and harmless on a pair that has moved: old tickets are rejected.
let closeLane (lane: Lane) : unit =
    endpointCloseSend lane.Send |> ignore
    endpointCloseRecv lane.Receive |> ignore

let connect () : Connection option =
    let struct (outward, nearSend, farReceive) = endpointCreate laneWords
    let struct (inward, farSend, nearReceive) = endpointCreate laneWords
    if outward = 0L<endpointctl> || inward = 0L<endpointctl> then
        endpointRevoke outward |> ignore
        endpointRevoke inward |> ignore
        None
    else
        Some { Near = { Send = nearSend; Receive = nearReceive }
               Far = { Send = farSend; Receive = farReceive } }

/// A port that conveys lane. Withdrawing it closes that side only, never the
/// pair by endpointRevoke: that would discard a last reply, such as the Stopped
/// of a guest that has just exited, before the other side has read it.
let portOf (role: Environment.Role) (lane: Lane) : Launch.Port =
    { Role = role
      Channel = WireIpc.pair<unit> lane.Send lane.Receive
      Withdraw = (fun () -> closeLane lane) }

/// The lane conveyed by a port that has not been sent.
let laneOf (port: Launch.Port) : Lane =
    let struct (send, receive) = WireIpc.endpoints port.Channel
    { Send = send; Receive = receive }

let send (lane: Lane) (message: Environment.Work) : bool =
    WireIpc.trySend lane.Send (endpointReceiverForSend lane.Send) (Environment.WorkCodec.encode message)

let receive (lane: Lane) : Received =
    let length = endpointTryRecv lane.Receive
    if length = NOT_READY then Received.Nothing
    elif length < 0 then Received.Closed
    else
        match WireIpc.receive lane.Receive length with
        | None -> Received.Closed
        | Some frame ->
            match Environment.WorkCodec.tryDecode frame with
            | Some message -> Received.Message message
            | None ->
                WireIpc.discard frame
                Received.Closed

// ---- service ----------------------------------------------------------------

/// Upper bound on concurrent workers, whatever the budget allows.
let maxWorkers = 8

// Every answer is one record: a length word, three header words and one value.
// A step sends at most one per worker, one refusal and the final Stopped. It does
// nothing until all of them fit, so a client that does not read stalls only its
// own domain and no answer is ever dropped. This fits an empty lane.
let private answerWords = 5
let private stepWords = answerWords * (maxWorkers + 2)

// Slices a worker may take to answer, and again to stop.
let private patience = 64

[<RequireQualifiedAccess>]
type private Phase =
    | Working  // Run sent, Done not seen
    | Resting  // Done forwarded; not scheduled, as it could only poll
    | Stopping // Quiesce sent, Stopped not seen
    | Leaving  // Stopped seen, exit not seen

type private Worker =
    { Process: EnvProcess.Child
      Link: Connection
      mutable Phase: Phase
      mutable Slices: int }

type Service = private {
    Gate: Ring3Gate
    Root: Launch.Root
    Image: byte[]
    Share: Launch.Budget
    Client: Lane
    Workers: Worker option[]
    mutable Quiescing: bool
    mutable Reported: bool
    mutable Open: bool
    mutable Completed: int
    mutable Refused: int
    mutable Failed: int
}

let private closeConnection (link: Connection) =
    closeLane link.Near
    closeLane link.Far

/// Workers that still hold a slot.
let running (service: Service) : int =
    let mutable count = 0
    for i = 0 to service.Workers.Length - 1 do
        if service.Workers.[i].IsSome then count <- count + 1
    count

/// Workers that answered, stopped and exited cleanly.
let completed (service: Service) : int = service.Completed

/// Runs that started no worker.
let refused (service: Service) : int = service.Refused

/// Workers that faulted, broke the protocol or ran out of patience.
let failed (service: Service) : int = service.Failed

let budget (service: Service) : Launch.Budget = Launch.budget service.Root

/// Serve a new connection from root, which is consumed, also on failure. share
/// is the budget of each worker, which also costs root one child slot. The caller
/// grants the returned port, or withdraws it and stops the service.
let start (gate: Ring3Gate) (root: Launch.Root) (share: Launch.Budget) (approved: byte[])
    : (Service * Launch.Port) option =
    let slots = min maxWorkers (Launch.budget root).Threads
    let valid = Launch.active root && slots > 0 && share.Threads = 1 && share.Pages > 0
    match (if valid then connect () else None) with
    | None ->
        Launch.revoke root
        None
    | Some link ->
        let service =
            { Gate = gate; Root = root; Image = approved; Share = share
              Client = link.Near; Workers = Array.create slots None
              Quiescing = false; Reported = false; Open = true
              Completed = 0; Refused = 0; Failed = 0 }
        Some (service, portOf childRole link.Far)

// The process goes first: it owns the far side of the link.
let private release (service: Service) index (worker: Worker) =
    service.Workers.[index] <- None
    EnvProcess.cancel worker.Process
    closeConnection worker.Link

/// Cancel every worker, disconnect the client and revoke the root. Idempotent.
let stop (service: Service) : unit =
    if service.Open then
        service.Open <- false
        for i = 0 to service.Workers.Length - 1 do
            match service.Workers.[i] with
            | Some worker -> release service i worker
            | None -> ()
        closeLane service.Client
        Launch.revoke service.Root

let private answer (service: Service) (message: Environment.Work) =
    if not (send service.Client message) then stop service

let private abandon (service: Service) index (worker: Worker) =
    let unanswered = worker.Phase = Phase.Working
    service.Failed <- service.Failed + 1
    release service index worker
    if unanswered then answer service Environment.Work.Stopped

let private freeSlot (service: Service) =
    let mutable found = -1
    for i = 0 to service.Workers.Length - 1 do
        if found < 0 && service.Workers.[i].IsNone then found <- i
    found

// The worker gets a fresh Work pair and nothing else. False leaves no trace.
let private launch (service: Service) (message: Environment.Work) : bool =
    let index = freeSlot service
    let scope = if index < 0 then None else Launch.derive service.Root service.Share [||]
    match scope with
    | None -> false
    | Some root ->
        match connect () with
        | None ->
            Launch.revoke root
            false
        | Some link ->
            if not (Launch.grant root (portOf workRole link.Far)) || not (send link.Near message) then
                Launch.revoke root
                closeConnection link
                false
            else
                // Consumes root whatever happens.
                match EnvProcess.startImage service.Gate root service.Image [| workRole |] noFrozenBuf with
                | None ->
                    closeConnection link
                    false
                | Some child ->
                    service.Workers.[index] <-
                        Some { Process = child; Link = link; Phase = Phase.Working; Slices = 0 }
                    true

// A clean exit is one syscall with status 0, and nothing before it trapped.
let private exitedCleanly (child: EnvProcess.Child) =
    EnvProcess.status child = 0 && EnvProcess.traps child = 1 && EnvProcess.fault child = 0

let private stepWorker (service: Service) index (worker: Worker) =
    if worker.Phase = Phase.Resting then
        if service.Quiescing then
            if send worker.Link.Near Environment.Work.Quiesce then
                worker.Phase <- Phase.Stopping
                worker.Slices <- 0
            else abandon service index worker
    else
        let live = EnvProcess.step worker.Process
        worker.Slices <- worker.Slices + 1
        // The last messages of a worker that has just exited are still queued.
        let mutable ok = true
        if worker.Phase <> Phase.Leaving then
            match receive worker.Link.Near with
            | Received.Nothing -> ()
            | Received.Message (Environment.Work.Done value) when worker.Phase = Phase.Working && live ->
                worker.Phase <- Phase.Resting
                answer service (Environment.Work.Done value)
            | Received.Message Environment.Work.Stopped when worker.Phase = Phase.Stopping ->
                worker.Phase <- Phase.Leaving
            | _ -> ok <- false
        // Answering can stop the service, which has then released this worker.
        if service.Open then
            if not ok then abandon service index worker
            elif not live then
                if worker.Phase = Phase.Leaving && exitedCleanly worker.Process then
                    service.Completed <- service.Completed + 1
                    release service index worker
                else abandon service index worker
            elif worker.Phase <> Phase.Resting && worker.Slices >= patience then
                abandon service index worker

let private accept (service: Service) =
    match receive service.Client with
    | Received.Nothing -> ()
    | Received.Message (Environment.Work.Run value) ->
        if service.Quiescing || not (launch service (Environment.Work.Run value)) then
            service.Refused <- service.Refused + 1
            answer service Environment.Work.Stopped
    | Received.Message Environment.Work.Quiesce ->
        service.Quiescing <- true
        service.Reported <- false
    | _ -> stop service // disconnected, or a reply where a request belongs

/// Give each busy worker at most one time slice, then take one request. Never
/// waits or yields. False once the service has stopped, by itself when its root
/// was revoked or its client disconnected.
let step (service: Service) : bool =
    if service.Open then
        let room = endpointSendRoom service.Client.Send
        if room < 0 || not (Launch.active service.Root) then stop service
        elif room >= stepWords then
            for i = 0 to service.Workers.Length - 1 do
                if service.Open then
                    match service.Workers.[i] with
                    | Some worker -> stepWorker service i worker
                    | None -> ()
            if service.Open then accept service
            if service.Open && service.Quiescing && not service.Reported && running service = 0 then
                service.Reported <- true
                answer service Environment.Work.Stopped
    service.Open

// ---- whole environment ------------------------------------------------------

let private maxRounds = 256

// The smallest root EnvProcess accepts has 32 pages for tables, 36 for each link
// (bootstrap and one per role), the code, and one page each for the ABI table,
// the grant and the stack: 107 and the code with one role, 143 with two. These
// leave at least 21 for the code; runImage adds the length of a larger image.
let private workerPages = 128
let private launcherPages = 192

let private stepBoth (child: EnvProcess.Child) (service: Service) : bool =
    let live = EnvProcess.step child
    step service |> ignore
    yield_ ()
    live

let private awaitMessage (child: EnvProcess.Child) (service: Service) (lane: Lane) : Received =
    let mutable rounds = 0
    let mutable live = true
    let mutable reply = Received.Nothing
    let mutable waiting = true
    while waiting && live && rounds < maxRounds do
        live <- stepBoth child service
        rounds <- rounds + 1
        // Also after the last step: a process can answer and exit in one slice.
        reply <- receive lane
        waiting <- (match reply with Received.Nothing -> true | _ -> false)
    reply

let private serves (child: EnvProcess.Child) (service: Service) (lane: Lane) : bool =
    let answered =
        send lane (Environment.Work.Run 41)
        && (match awaitMessage child service lane with
            | Received.Message (Environment.Work.Done value) -> value = 42
            | _ -> false)
    let stopped =
        answered && completed service = 1
        && send lane Environment.Work.Quiesce
        && (match awaitMessage child service lane with
            | Received.Message Environment.Work.Stopped -> true
            | _ -> false)
    let mutable rounds = 0
    let mutable live = stopped
    while live && rounds < maxRounds do
        live <- stepBoth child service
        rounds <- rounds + 1
    stopped && not live && exitedCleanly child

/// Run an approved RBU1 image as a complete environment: it gets a Work port and
/// this service, whose workers run the same image. True if it delegated a Run,
/// served one itself, stopped when asked and exited cleanly. Bounded, and
/// everything is released either way. Needs its own spawned process on the BSP.
let runImage (gate: Ring3Gate) (approved: byte[]) : bool =
    match connect () with
    | None -> false
    | Some link ->
        let codePages = approved.Length / 4096
        let share : Launch.Budget = { Pages = workerPages + codePages; Threads = 1; Children = 0 }
        let domain : Launch.Budget = { Pages = share.Pages; Threads = 1; Children = 1 }
        // The launcher itself, and the domain with its child slot.
        let whole : Launch.Budget =
            { Pages = launcherPages + codePages + domain.Pages; Threads = 2; Children = 2 }
        match Launch.root whole [| portOf workRole link.Far |] with
        | None ->
            closeConnection link
            false
        | Some user ->
            let provider =
                match Launch.derive user domain [||] with
                | None -> None
                | Some root -> start gate root share approved
            let ok =
                match provider with
                | None -> false
                | Some (service, port) ->
                    let child =
                        if Launch.grant user port then
                            EnvProcess.startImage gate user approved [| workRole; childRole |] noFrozenBuf
                        else
                            port.Withdraw ()
                            None
                    let served =
                        match child with
                        | None -> false
                        | Some environment -> serves environment service link.Near
                    Option.iter EnvProcess.cancel child
                    stop service
                    served
            Launch.revoke user
            closeLane link.Near
            ok
