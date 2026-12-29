module EnvProcessProbe

// The first program of an environment runs in ring 3 with a Work port, an
// optional child-process port and an immutable grant; nothing else is wired. If
// it holds the child port it first runs a second process through it (Run 41,
// Done 42, Quiesce, Stopped), then serves Work with value + grant.

open EnvProcessCpu

// Rounds, not time: a polling guest uses a whole slice in each.
let private maxRounds = 256

// Exit status of init.c when a link it is waiting on is disconnected.
let private exitClosed = 4

let private check name what ok =
    if not ok then
        putS "[ENV-PROCESS] "; putS name; putS ": "; putS what; putS "\n"
    ok

// ---- budgets ----------------------------------------------------------------

// EnvProcess needs 32 pages for tables, 36 for each link (bootstrap and one per
// role), the code, and one page each for the ABI table, the stack and a grant.
// With 8 pages of code that is 115 for one role and 151 for two.
let private workerShare : Launch.Budget = { Pages = 128; Threads = 1; Children = 0 }
let private launcherPages = 192

// One page short of a start with one role and no grant.
let private tooFewPages (image: byte[]) =
    let codePages = (image.Length - 16 + 4095) / 4096 // without the RBU1 header
    32 + 2 * 36 + codePages + 1

let private cpuBudget workers : Launch.Budget =
    { Pages = workers * workerShare.Pages
      Threads = workers
      Children = workers * (1 + workerShare.Children) }

// The user process itself, with the domain that is carved out of it.
let private userBudget workers : Launch.Budget =
    if workers = 0 then workerShare
    else
        let cpu = cpuBudget workers
        { Pages = launcherPages + cpu.Pages; Threads = 1 + cpu.Threads; Children = 1 + cpu.Children }

// Room for exactly one derived root with this budget.
let private around (inner: Launch.Budget) : Launch.Budget =
    { Pages = inner.Pages; Threads = inner.Threads; Children = 1 + inner.Children }

let private sameBudget (a: Launch.Budget) (b: Launch.Budget) =
    a.Pages = b.Pages && a.Threads = b.Threads && a.Children = b.Children

// Everything derived from root has retired and given its budget back.
let private reclaimed name (root: Launch.Root) =
    let free = Launch.available root
    let ok = check name "budget not reclaimed" (sameBudget free (Launch.budget root))
    if not ok then
        putS "[ENV-PROCESS]   free pages="; putd free.Pages
        putS " threads="; putd free.Threads
        putS " children="; putd free.Children; putS "\n"
    ok

// ---- a user process and its parent --------------------------------------------

let private makeSeed value : FrozenBuf =
    let h = bufAllocPrivate 4<bytes>
    if h = 0 then noFrozenBuf
    else
        bufSetLen h 4
        let p = bufAtPtr h 0 4
        if p <> kptrNull then kWr32 p 0<bytes> value
        let grant = if p = kptrNull then noFrozenBuf else bufFreeze h
        if grant = noFrozenBuf then bufRelease h
        grant

// The program holds the grant from here on; ours is gone before it first runs.
let private startInit gate user roles seed : EnvProcess.Child option =
    let grant = makeSeed seed
    if grant = noFrozenBuf then
        Launch.revoke user
        None
    else
        let child = EnvProcess.startImage gate user EnvInitImage.bytes roles grant
        bufFrozenRelease grant
        if bufFrozenLength grant <> -1 then
            Option.iter EnvProcess.cancel child
            None
        else child

type private Rig =
    { Root: Launch.Root
      User: Launch.Root
      Child: EnvProcess.Child
      Parent: Lane
      Services: Service[] } // empty, or the one CPU provider

// None if any step failed; every service made here has then been stopped.
let private carveCpu gate (user: Launch.Root) workers : Service[] option =
    if workers = 0 then Some [||]
    else
        match Launch.derive user (cpuBudget workers) [||] with
        | None -> None
        | Some domain ->
            match EnvProcessCpu.start gate domain workerShare EnvInitImage.bytes with
            | None -> None
            | Some (service, port) ->
                if Launch.grant user port then Some [| service |]
                else
                    port.Withdraw ()
                    EnvProcessCpu.stop service
                    None

let private stopServices (services: Service[]) =
    for service in services do EnvProcessCpu.stop service

let private launchIn gate (root: Launch.Root) (parent: Lane) workers seed : Rig option =
    match Launch.derive root (userBudget workers) [| workRole |] with
    | None -> None
    | Some user ->
        match carveCpu gate user workers with
        | None -> None
        | Some services ->
            let roles = if workers = 0 then [| workRole |] else [| workRole; childRole |]
            match startInit gate user roles seed with
            | None ->
                stopServices services
                None
            | Some child ->
                Some { Root = root; User = user; Child = child; Parent = parent; Services = services }

let private launch gate workers seed : Rig option =
    match connect () with
    | None -> None
    | Some link ->
        let port = portOf workRole link.Far
        match Launch.root (around (userBudget workers)) [| port |] with
        | None ->
            closeLane link.Near
            closeLane link.Far
            None
        | Some root ->
            let rig = launchIn gate root link.Near workers seed
            if rig.IsNone then
                Launch.revoke root
                closeLane link.Near
            rig

let private round (rig: Rig) : bool =
    let live = EnvProcess.step rig.Child
    for service in rig.Services do EnvProcessCpu.step service |> ignore
    yield_ ()
    live

// Bounded: false if the condition never held, or not before the process ended.
let private runUntil (rig: Rig) (reached: unit -> bool) : bool =
    let mutable rounds = 0
    let mutable live = true
    let mutable found = reached ()
    while not found && live && rounds < maxRounds do
        live <- round rig
        rounds <- rounds + 1
        found <- reached ()
    found

let private awaitReply (rig: Rig) : Received =
    let mutable rounds = 0
    let mutable live = true
    let mutable reply = receive rig.Parent
    let mutable waiting = (match reply with Received.Nothing -> true | _ -> false)
    while waiting && live && rounds < maxRounds do
        live <- round rig
        rounds <- rounds + 1
        // Also after the last round: a process can answer and exit in one slice.
        reply <- receive rig.Parent
        waiting <- (match reply with Received.Nothing -> true | _ -> false)
    reply

let private isDone value (reply: Received) =
    match reply with
    | Received.Message (Environment.Work.Done got) -> got = value
    | _ -> false

let private isStopped (reply: Received) =
    match reply with
    | Received.Message Environment.Work.Stopped -> true
    | _ -> false

let private isClosed (reply: Received) =
    match reply with
    | Received.Closed -> true
    | _ -> false

// Run until the process has ended by itself.
let private ends (rig: Rig) : bool =
    let mutable rounds = 0
    let mutable live = true
    while live && rounds < maxRounds do
        live <- round rig
        rounds <- rounds + 1
    not live

// The process still runs and has not trapped once.
let private silent (child: EnvProcess.Child) =
    EnvProcess.status child = -1 && EnvProcess.traps child = 0 && EnvProcess.fault child = 0

let private exited (child: EnvProcess.Child) status =
    EnvProcess.status child = status && EnvProcess.traps child = 1 && EnvProcess.fault child = 0

let private describe (rig: Rig) =
    putS "[ENV-PROCESS]   init status="; putd (EnvProcess.status rig.Child)
    putS " traps="; putd (EnvProcess.traps rig.Child)
    putS " fault="; putd (EnvProcess.fault rig.Child); putS "\n"
    for service in rig.Services do
        putS "[ENV-PROCESS]   cpu running="; putd (EnvProcessCpu.running service)
        putS " completed="; putd (EnvProcessCpu.completed service)
        putS " refused="; putd (EnvProcessCpu.refused service)
        putS " failed="; putd (EnvProcessCpu.failed service); putS "\n"

// Every case ends here, whether it passed or not. The first two checks come
// before any cleanup, so that cleanup cannot hide a leak.
let private finish name (rig: Rig) passed : bool =
    let mutable ok = passed
    if ok then
        for service in rig.Services do
            ok <- check name "CPU provider outlived its client" (not (EnvProcessCpu.step service)) && ok
        ok <- reclaimed name rig.Root && ok
    if not ok then describe rig
    EnvProcess.cancel rig.Child
    stopServices rig.Services
    Launch.revoke rig.Root
    closeLane rig.Parent
    ok

let private withRig name gate workers seed (body: Rig -> bool) : bool =
    match launch gate workers seed with
    | None -> check name "launch failed" false
    | Some rig -> finish name rig (body rig)

// ---- cases --------------------------------------------------------------------

// The complete conversation. The seed is what init adds to each value.
let private converse gate name workers seed : bool =
    withRig name gate workers seed (fun rig ->
        let fresh = check name "init ran before its first step" (silent rig.Child)
        let answered =
            fresh
            && check name "Run not sent" (send rig.Parent (Environment.Work.Run 41))
            && check name "wrong answer to Run" (isDone (41 + seed) (awaitReply rig))
            && check name "init trapped while serving" (silent rig.Child)
        let mutable delegated = answered
        if answered then
            for service in rig.Services do
                delegated <-
                    check name "delegated worker did not finish cleanly"
                        (EnvProcessCpu.completed service = 1 && EnvProcessCpu.running service = 0
                         && EnvProcessCpu.refused service = 0 && EnvProcessCpu.failed service = 0)
        delegated
        && check name "Quiesce not sent" (send rig.Parent Environment.Work.Quiesce)
        && check name "no Stopped" (isStopped (awaitReply rig))
        && check name "init did not exit" (ends rig)
        && check name "unclean exit" (exited rig.Child 0)
        && check name "ended process kept its root" (not (Launch.active rig.User))
        && check name "Work port left open" (isClosed (receive rig.Parent)))

// A start that must fail consumes its root and closes the port it was given.
let private refuses gate name (rbu: byte[]) (held: Environment.Role) pages : bool =
    let limit : Launch.Budget = { workerShare with Pages = pages }
    match connect () with
    | None -> check name "no connection" false
    | Some link ->
        let ok =
            match Launch.root (around limit) [| portOf held link.Far |] with
            | None -> check name "no root" false
            | Some root ->
                let passed =
                    match Launch.derive root limit [| held |] with
                    | None -> check name "no derived root" false
                    | Some scope ->
                        let child = EnvProcess.startImage gate scope rbu [| workRole |] noFrozenBuf
                        Option.iter EnvProcess.cancel child
                        let denied = check name "was started" child.IsNone
                        let consumed = check name "root not consumed" (not (Launch.active scope))
                        let closed = check name "port not closed" (isClosed (receive link.Near))
                        reclaimed name root && denied && consumed && closed
                Launch.revoke root
                passed
        closeLane link.Near
        closeLane link.Far
        ok

let private refusals gate : bool =
    let image = EnvInitImage.bytes
    let version = Array.sub image 0 image.Length
    version.[4] <- version.[4] + 1uy
    let entry = Array.sub image 0 image.Length
    entry.[15] <- 0x7Fuy
    let truncated = Array.sub image 0 (image.Length - 1)
    let otherRights : Environment.Role = { workRole with Rights = 2 }
    let pages = workerShare.Pages
    let a = refuses gate "incompatible version" version workRole pages
    let b = refuses gate "entry outside the code" entry workRole pages
    let c = refuses gate "truncated image" truncated workRole pages
    let d = refuses gate "insufficient rights" image otherRights pages
    let e = refuses gate "wrong role" image childRole pages
    let f = refuses gate "too few pages" image workRole (tooFewPages image)
    a && b && c && d && e && f

type private Tally = { mutable Sum: int; mutable Answers: int; mutable Stops: int }

// Drive the provider until its client has had this many replies in all.
let private collect (tally: Tally) (service: Service) (client: Lane) wanted : bool =
    let mutable rounds = 0
    let mutable ok = true
    while ok && tally.Answers + tally.Stops < wanted && rounds < maxRounds do
        EnvProcessCpu.step service |> ignore
        match receive client with
        | Received.Nothing -> ()
        | Received.Message (Environment.Work.Done value) ->
            tally.Sum <- tally.Sum + value
            tally.Answers <- tally.Answers + 1
        | Received.Message Environment.Work.Stopped -> tally.Stops <- tally.Stops + 1
        | _ -> ok <- false
        yield_ ()
        rounds <- rounds + 1
    ok && tally.Answers + tally.Stops = wanted

// The host is the client here. Two workers run at once in a domain for two; the
// third Run is refused without disturbing them.
let private overcommitWith name (root: Launch.Root) (service: Service) (client: Lane) : bool =
    let tally = { Sum = 0; Answers = 0; Stops = 0 }
    let sent =
        send client (Environment.Work.Run 41)
        && send client (Environment.Work.Run 50)
        && send client (Environment.Work.Run 60)
    let ok =
        check name "Runs not sent" sent
        && check name "a Run was not answered" (collect tally service client 3)
        // Workers without a grant add 1.
        && check name "wrong answers" (tally.Answers = 2 && tally.Stops = 1 && tally.Sum = 42 + 51)
        && check name "third worker was admitted"
               (EnvProcessCpu.running service = 2 && EnvProcessCpu.refused service = 1)
        && check name "domain has free slots" ((Launch.derive root workerShare [||]).IsNone)
        && check name "Quiesce not sent" (send client Environment.Work.Quiesce)
        && check name "no Stopped" (collect tally service client 4 && tally.Stops = 2)
        && check name "workers did not finish cleanly"
               (EnvProcessCpu.completed service = 2 && EnvProcessCpu.running service = 0
                && EnvProcessCpu.failed service = 0)
    if not ok then
        putS "[ENV-PROCESS]   answers="; putd tally.Answers
        putS " stops="; putd tally.Stops
        putS " sum="; putd tally.Sum
        putS " completed="; putd (EnvProcessCpu.completed service)
        putS " failed="; putd (EnvProcessCpu.failed service); putS "\n"
    ok

let private overcommit gate : bool =
    let name = "CPU overcommit"
    let limit = cpuBudget 2
    match Launch.root (around limit) [||] with
    | None -> check name "no root" false
    | Some root ->
        let tooBig : Launch.Budget = { limit with Pages = limit.Pages + 1 }
        let bounded = check name "budget exceeded its parent" ((Launch.derive root tooBig [||]).IsNone)
        let ok =
            match Launch.derive root limit [||] with
            | None -> check name "no CPU root" false
            | Some domain ->
                match EnvProcessCpu.start gate domain workerShare EnvInitImage.bytes with
                | None -> check name "no provider" false
                | Some (service, port) ->
                    let client = laneOf port
                    let passed = overcommitWith name domain service client
                    // Disconnecting is enough to end the domain.
                    closeLane client
                    let ended = check name "provider outlived its client" (not (EnvProcessCpu.step service))
                    EnvProcessCpu.stop service
                    reclaimed name root && passed && ended
        Launch.revoke root
        ok && bounded

// Until the delegated worker has been in ring 3 while init waits for its answer.
let private untilDelegated name (rig: Rig) : bool =
    let service = rig.Services.[0]
    check name "no delegated worker" (runUntil rig (fun () -> EnvProcessCpu.running service = 1))
    && check name "delegated worker did not stay up"
           (EnvProcessCpu.step service && EnvProcessCpu.running service = 1)
    && check name "init ended early" (silent rig.Child)

// One revocation above both processes ends them without another step.
let private cancelSubtree gate : bool =
    let name = "subtree cancel"
    withRig name gate 1 1 (fun rig ->
        let ready = untilDelegated name rig
        Launch.revoke rig.User
        // Before anything else runs: the budget must not depend on a later step.
        let freed = reclaimed name rig.Root
        let ended = check name "init outlived its root" (not (EnvProcess.step rig.Child))
        let quiet = check name "init ran after cancellation" (EnvProcess.traps rig.Child = 0)
        let closed = check name "Work port left open" (isClosed (receive rig.Parent))
        ready && freed && ended && quiet && closed)

// The parent takes back only the child role. The delegated worker ends, and init
// sees its link disconnect; its own root stays until it exits.
let private withdrawCpu gate : bool =
    let name = "parent withdrawal"
    withRig name gate 1 1 (fun rig ->
        let service = rig.Services.[0]
        let ready = untilDelegated name rig
        // The result only says whether init was told over the bootstrap link. The
        // provider is invalidated either way, and init watches the link itself.
        Launch.withdraw rig.User childRole |> ignore
        let ended =
            check name "provider still serving"
                (not (EnvProcessCpu.step service) && EnvProcessCpu.running service = 0)
        let kept = check name "init lost its own root" (Launch.active rig.User)
        ready && ended && kept
        && check name "init did not notice" (ends rig)
        && check name "unexpected exit" (exited rig.Child exitClosed))

// ---- entry --------------------------------------------------------------------

let private host (gate: Ring3Gate) =
    // All cases run, so one boot reports every failure.
    let plain = converse gate "work with grant 2" 0 2
    let delegated = converse gate "work with CPU" 1 1
    let refused = refusals gate
    let bounded = overcommit gate
    let cancelled = cancelSubtree gate
    let withdrawn = withdrawCpu gate
    if plain && delegated && refused && bounded && cancelled && withdrawn then putS "ENV-PROCESS PASS\n"
    else putS "ENV-PROCESS FAIL\n"

/// Call from a spawned process on the BSP: the boot context has no serial, so it
/// cannot be the peer of a WireIpc connection.
let run (gate: Ring3Gate) : unit =
    let ready =
        check "setup" "needs a spawned process on the BSP"
            (cpuIndex () = 0 && currentProcIdentity () <> 0L<procidentity>)
    if ready then host gate else putS "ENV-PROCESS FAIL\n"
