/// Parent-side launch state: explicit ports, delegated budgets and retirement.
/// A Root belongs to one serialized owner and never crosses a heap. Only its
/// ports do, in Environment.Bootstrap records.
///
/// Channel ownership:
/// - root, derive and grant take ownership of a port only on Some/true. After
///   None/false the caller still owns it, and Withdraw has not been called.
/// - derivePort never takes its source. It owns the port its mint callback
///   returns, except one that aliases a port already held: see derivePort.
/// - A send callback returning true has moved the attached channel. On false it
///   must leave the attachment open: do not WireIpc.discard the frame.
/// - An accepted port's Withdraw is called exactly once, by withdraw or revoke.
///   It must invalidate the provider AND close the client pair if that was
///   never sent. This module has no transport, so an unsent pair leaks if
///   Withdraw ignores it. endpointCloseSend/endpointCloseRecv are safe to call
///   either way: they reject a ticket that has already moved.
///
/// Every callback (Withdraw, Cancel, Retired, Start, schedule's start, mint and
/// send) runs synchronously and must not throw or block. The native runtime has
/// no catch-all handler, so nothing here contains an exception: one would leave
/// ports, work and accounting half updated. Report failure with false or None.
module Launch

type Budget = { Pages: int; Threads: int; Children: int }
type Need = { Role: Environment.Role; Optional: bool }

/// MinimumIsolation is a nonnegative tag: 0 trusted code only, 1 user process,
/// 2 VM; launchers may define more. Tags are not an ordering: launch requires
/// the launcher's tag to be equal.
type Program<'image> = { Image: 'image; Needs: Need[]; MinimumIsolation: int }

type Port = { Role: Environment.Role; Channel: Wire.Channel<unit>; Withdraw: unit -> unit }

/// Cancel requests a stop. Retired is true only once nothing can still run or
/// touch the instance's resources; a timeout is not retirement.
type Instance = { Cancel: unit -> unit; Retired: unit -> bool }

// A task exists before its start callback runs. That reserves its slot and
// blocks retirement while starting. Busy means that its start, Cancel or
// Retired callback is on the stack; Retired is never polled from inside those.
type private Task =
    { mutable Instance: Instance option
      mutable Stopped: bool
      mutable Busy: bool
      mutable Finished: bool }

type private Reservation = { mutable Outstanding: bool }

[<NoEquality; NoComparison>]
type Root =
    private
        { Limit: Budget
          Parent: Root option
          mutable Open: bool // own flag; use active, which includes ancestors
          mutable Gone: bool
          mutable Ports: Held list
          mutable Scopes: Root list
          mutable Tasks: Task list // each holds one thread slot
          mutable Main: Task option // the launched program; set once
          mutable Plan: Need[]
          mutable Booted: bool
          mutable Sending: bool // a send or mint callback is running; blocks Gone
          mutable Send: (Wire.Frame -> bool) option
          mutable Reserved: int // pages in outstanding reservations
          mutable Source: Held option } // set by derivePort, cleared by revoke

// Sent: the channel has left this heap, so its tickets are meaningless here.
// Dependents: open roots made from this port by derivePort. derive moves this
// same record, so they follow the port. A root unlinks itself when revoked.
and private Held =
    { Port: Port
      mutable Sent: bool
      mutable Live: bool
      mutable Dependents: Root list }

/// Isolation must equal the program's MinimumIsolation. The number is only a
/// declared compatibility check and proves nothing about the image. Start must
/// enforce provenance through the typed 'image, for example a type that only
/// its verifier can construct, and return None for an image it cannot accept.
type Launcher<'image> = { Isolation: int; Start: 'image -> Root -> Instance option }

/// Server side of the Work conversation. None means the message is a reply,
/// not a request.
let work (message: Environment.Work) : Environment.Work option =
    match message with
    | Environment.Work.Run value -> Some (Environment.Work.Done (value + 1))
    | Environment.Work.Quiesce -> Some Environment.Work.Stopped
    | Environment.Work.Done _ -> None
    | Environment.Work.Stopped -> None

let private sameRole (a: Environment.Role) (b: Environment.Role) =
    a.Id = b.Id && a.Version = b.Version && a.Rights = b.Rights

let private validRole (role: Environment.Role) =
    role.Id > 0 && role.Version > 0 && role.Rights > 0

// The same contract with a nonzero strict subset of the rights.
let private narrows (role: Environment.Role) (source: Environment.Role) =
    validRole role && role.Id = source.Id && role.Version = source.Version
    && (role.Rights &&& source.Rights) = role.Rights && role.Rights <> source.Rights

let private validBudget (b: Budget) = b.Pages >= 0 && b.Threads >= 0 && b.Children >= 0

// A child root costs one child slot on top of its own budget.
let private fits (limit: Budget) (free: Budget) =
    validBudget limit
    && limit.Pages <= free.Pages && limit.Threads <= free.Threads && limit.Children < free.Children

let private validChannel (channel: Wire.Channel<unit>) =
    let struct (tx, rx) = Wire.tickets channel
    tx <> 0L && rx <> 0L

// Sharing either lane is an alias, even if the other lane differs.
let private aliases (a: Wire.Channel<unit>) (b: Wire.Channel<unit>) =
    let struct (atx, arx) = Wire.tickets a
    let struct (btx, brx) = Wire.tickets b
    atx = btx || arx = brx

let private sameChannel (a: Wire.Channel<unit>) (b: Wire.Channel<unit>) =
    let struct (atx, arx) = Wire.tickets a
    let struct (btx, brx) = Wire.tickets b
    atx = btx && arx = brx

let rec private findId id (ports: Held list) : Held option =
    match ports with
    | [] -> None
    | held :: rest -> if held.Port.Role.Id = id then Some held else findId id rest

let private findRole (role: Environment.Role) ports =
    match findId role.Id ports with
    | Some held when sameRole held.Port.Role role -> Some held
    | _ -> None

let private planned (plan: Need[]) (role: Environment.Role) =
    let mutable found = false
    for need in plan do
        if sameRole need.Role role then found <- true
    found

let private satisfied (plan: Need[]) ports =
    let mutable ok = true
    for need in plan do
        if not need.Optional && (findRole need.Role ports).IsNone then ok <- false
    ok

let private validPlan (plan: Need[]) =
    let mutable ok = true
    for i = 0 to plan.Length - 1 do
        if not (validRole plan.[i].Role) then ok <- false
        for j = 0 to i - 1 do
            if plan.[i].Role.Id = plan.[j].Role.Id then ok <- false
    ok

let rec private top (scope: Root) =
    match scope.Parent with
    | Some parent -> top parent
    | None -> scope

// Only unsent channels are comparable. A sent ticket may since be reused.
let rec private holds (channel: Wire.Channel<unit>) (scope: Root) : bool =
    let mutable found = false
    for held in scope.Ports do
        if not held.Sent && aliases held.Port.Channel channel then found <- true
    for child in scope.Scopes do
        if holds channel child then found <- true
    found

/// False as soon as this root or any ancestor is revoked.
let rec active (scope: Root) : bool =
    scope.Open &&
    (match scope.Parent with
     | Some parent -> active parent
     | None -> true)

let budget (scope: Root) : Budget = scope.Limit

let private stop (task: Task) =
    match task.Instance with
    | Some instance when not task.Stopped ->
        task.Stopped <- true
        if not task.Finished then
            // Retired may itself revoke the root, so restore rather than clear.
            let busy = task.Busy
            task.Busy <- true
            instance.Cancel ()
            task.Busy <- busy
    | _ -> ()

// Latched: Retired is never asked again after true, since the provider may
// recycle its slot. Busy stops a callback that queries this root from recursing.
let private poll (task: Task) =
    match task.Instance with
    | Some instance when not task.Finished && not task.Busy ->
        task.Busy <- true
        let retired = instance.Retired ()
        task.Busy <- false
        if retired then task.Finished <- true
    | _ -> ()

// Withdraw a port once, then revoke every root whose port was minted from it.
let rec private drop (held: Held) : unit =
    if held.Live then
        held.Live <- false
        let dependents = held.Dependents
        held.Dependents <- []
        held.Port.Withdraw ()
        for child in dependents do revoke child

/// Permanently close a root and everything derived from it. Idempotent. This
/// only requests the stop: poll quiesce or available until the work, including
/// the program of a failed launch, has retired. The parent's budget comes back
/// only then, and once every page reservation has been released.
and revoke (scope: Root) : unit =
    if scope.Open then
        scope.Open <- false
        scope.Send <- None
        match scope.Source with
        | Some source ->
            scope.Source <- None
            source.Dependents <- List.filter (fun (child: Root) -> child.Open) source.Dependents
        | None -> ()
        let ports = scope.Ports
        scope.Ports <- []
        for held in ports do drop held
        for child in scope.Scopes do revoke child
        for task in scope.Tasks do stop task
        match scope.Main with
        | Some task -> stop task
        | None -> ()

// Run every callback first, then unlink by latched flags alone. A callback may
// add work to this root, so never assign a list computed across a callback.
let rec private settleScope (scope: Root) : unit =
    for task in scope.Tasks do poll task
    for child in scope.Scopes do settle child
    scope.Tasks <- List.filter (fun (task: Task) -> not task.Finished) scope.Tasks
    scope.Scopes <- List.filter (fun (child: Root) -> not child.Gone) scope.Scopes

// A program that exits by itself loses its grants and scoped work too.
and private settle (scope: Root) : unit =
    if not scope.Gone then
        let ended =
            match scope.Main with
            | Some task ->
                poll task
                task.Finished
            | None -> true
        if ended && scope.Main.IsSome then revoke scope
        settleScope scope
        if ended && not scope.Open && not scope.Sending && scope.Reserved = 0
           && scope.Tasks.IsEmpty && scope.Scopes.IsEmpty then
            scope.Gone <- true

// A closed root also polls its own program: a failed launch returns no instance,
// and a root without a parent has nobody else to do it. While the root is open,
// the program belongs to the launched instance, whose retirement revokes it.
let private reclaim (scope: Root) : unit =
    if scope.Open then settleScope scope else settle scope

let private remaining (scope: Root) : Budget =
    let mutable pages = scope.Limit.Pages - scope.Reserved
    let mutable threads = scope.Limit.Threads
    let mutable children = scope.Limit.Children
    for child in scope.Scopes do
        pages <- pages - child.Limit.Pages
        threads <- threads - child.Limit.Threads
        children <- children - 1 - child.Limit.Children
    for _ in scope.Tasks do threads <- threads - 1
    { Pages = pages; Threads = threads; Children = children }

/// Unreserved budget, after reclaiming retired work. A child root costs its
/// whole budget plus one child slot until everything in it has retired and its
/// page reservations are released. On a revoked root this also polls the
/// root's own program.
let available (scope: Root) : Budget =
    reclaim scope
    remaining scope

/// Reserve pages from the available budget of an active root. Call the returned
/// release once those pages are really free; repeated calls do nothing. Release
/// still works, and is still required, after revoke or a failed launch: until
/// then the root does not retire and its parent cannot reclaim the budget.
let reservePages (scope: Root) (pages: int) : (unit -> unit) option =
    settleScope scope
    if pages <= 0 || not (active scope) || pages > (remaining scope).Pages then None
    else
        let reservation = { Outstanding = true }
        scope.Reserved <- scope.Reserved + pages
        Some (fun () ->
            if reservation.Outstanding then
                reservation.Outstanding <- false
                scope.Reserved <- scope.Reserved - pages)

let private create parent limit ports : Root =
    { Limit = limit; Parent = parent; Open = true; Gone = false
      Ports = ports; Scopes = []; Tasks = []; Main = None; Plan = [||]
      Booted = false; Sending = false; Send = None; Reserved = 0; Source = None }

let private hold (port: Port) sent : Held =
    { Port = port; Sent = sent; Live = true; Dependents = [] }

/// An independent root. All ports are accepted, or none.
let root (limit: Budget) (ports: Port[]) : Root option =
    let mutable ok = validBudget limit
    let mutable held : Held list = []
    for i = 0 to ports.Length - 1 do
        let port = ports.[i]
        if not (validRole port.Role) || not (validChannel port.Channel) then ok <- false
        for j = 0 to i - 1 do
            if ports.[j].Role.Id = port.Role.Id || aliases ports.[j].Channel port.Channel then ok <- false
        held <- held @ [ hold port false ]
    if ok then Some (create None limit held) else None

/// Reserve part of the budget and move the named ports into a new root. They do
/// not return: grant the parent a fresh endpoint to reuse a role. To narrow a
/// role, use derivePort. After launch a root's ports belong to its program, so
/// only an empty selection is allowed. Revoke a derived root that will not be
/// launched.
let derive (scope: Root) (limit: Budget) (roles: Environment.Role[]) : Root option =
    settleScope scope
    let free = remaining scope
    let mutable ok = active scope && fits limit free && (roles.Length = 0 || scope.Main.IsNone)
    let mutable moved : Held list = []
    if ok then
        for role in roles do
            match findRole role scope.Ports with
            | Some held when (findId role.Id moved).IsNone -> moved <- moved @ [ held ]
            | _ -> ok <- false
    if not ok then None
    else
        let selected = moved
        let child = create (Some scope) limit selected
        scope.Ports <-
            List.filter (fun (held: Held) -> (findId held.Port.Role.Id selected).IsNone) scope.Ports
        scope.Scopes <- child :: scope.Scopes
        Some child

/// Reserve part of the budget for a new root holding one port: a separate
/// provider endpoint with fewer rights than source. The scope must hold source
/// (same role and channel) and keeps it. A source already sent to a program is
/// refused, because its tickets no longer identify it.
///
/// mint is trusted to have the provider issue a new endpoint that enforces
/// exactly role; relabelling source does not narrow it. If mint returns None,
/// it must have cleaned up after itself. A port it returns is owned
/// here and withdrawn once if unusable, unless it shares a lane with source or
/// with an unsent port in this tree. That lane has another owner, so such a
/// port is refused without calling its Withdraw. No failure revokes source.
///
/// Withdrawing source, from whichever root then holds it, revokes the new root
/// and everything derived from it. Revoke a derived root that will not be
/// launched.
let derivePort (scope: Root) (limit: Budget) (source: Port) (role: Environment.Role)
               (mint: unit -> Port option) : Root option =
    settleScope scope
    match findRole source.Role scope.Ports with
    | Some held when active scope && not scope.Sending && not held.Sent
                     && sameChannel held.Port.Channel source.Channel
                     && narrows role source.Role && fits limit (remaining scope) ->
        // Linked before mint runs, so the budget is taken and a callback that
        // withdraws source or revokes the scope closes the child too. Sending
        // keeps the child from retiring until mint has returned.
        let child = create (Some scope) limit []
        child.Sending <- true
        child.Source <- Some held
        held.Dependents <- child :: held.Dependents
        scope.Scopes <- child :: scope.Scopes
        let minted = mint ()
        child.Sending <- false
        let accepted =
            match minted with
            | None -> false
            | Some port ->
                // Compare source directly: mint may have caused its withdrawal.
                if aliases port.Channel source.Channel || holds port.Channel (top scope) then false
                else
                    let fresh = hold port false
                    if active child && sameRole port.Role role && validChannel port.Channel then
                        child.Ports <- [ fresh ]
                        true
                    else
                        drop fresh
                        false
        if accepted then Some child
        else
            revoke child
            None
    | _ -> None

/// Before launch, add a port. After launch, only an exact planned role that is
/// not currently held is accepted. It goes out with the bootstrap, or at once
/// on the retained connection. True means ownership was taken, even if the
/// send callback revoked the root and the port was withdrawn again.
let grant (scope: Root) (port: Port) : bool =
    if not (active scope) || scope.Sending
       || not (validRole port.Role) || not (validChannel port.Channel)
       || (findId port.Role.Id scope.Ports).IsSome
       || (scope.Main.IsSome && not (planned scope.Plan port.Role))
       || holds port.Channel (top scope) then false
    elif not scope.Booted then
        scope.Ports <- scope.Ports @ [ hold port false ]
        true
    else
        match scope.Send with
        | None -> false
        | Some send ->
            let frame =
                Environment.BootstrapCodec.encode (Environment.Bootstrap.Grant (port.Role, port.Channel))
            scope.Sending <- true
            let sent = send frame
            scope.Sending <- false
            if sent then
                let held = hold port true
                if active scope then scope.Ports <- scope.Ports @ [ held ] else drop held
            sent

/// Invalidate the provider, then tell the program if it had received the port.
/// False means the role was not held, or the notice could not be sent. In the
/// second case the provider is still invalidated and the role is free again.
/// A role moved by derive is withdrawn through the root that now holds it.
/// Roots that derivePort made from the port are revoked, wherever they are.
let withdraw (scope: Root) (role: Environment.Role) : bool =
    match findRole role scope.Ports with
    | None -> false
    | Some held ->
        let id = role.Id
        scope.Ports <- List.filter (fun (other: Held) -> other.Port.Role.Id <> id) scope.Ports
        drop held
        if not held.Sent then true
        else
            match scope.Send with
            | Some send when not scope.Sending ->
                scope.Sending <- true
                let sent = send (Environment.BootstrapCodec.encode (Environment.Bootstrap.Withdraw role))
                scope.Sending <- false
                sent
            | _ -> false

/// Send every held port, then Ready, and keep the connection for later grants
/// and withdrawals. Call it once, from Start or after launch returns. Any
/// failed send or missing required port revokes the root. A repeated or
/// premature call returns false and changes nothing.
let bootstrap (scope: Root) (send: Wire.Frame -> bool) : bool =
    if not (active scope) || scope.Main.IsNone || scope.Booted || scope.Sending then false
    else
        scope.Booted <- true
        let mutable ok = satisfied scope.Plan scope.Ports
        if ok then
            scope.Send <- Some send
            scope.Sending <- true
            for held in scope.Ports do
                // A callback may have withdrawn a port or revoked the root.
                if ok && held.Live then
                    let frame =
                        Environment.BootstrapCodec.encode
                            (Environment.Bootstrap.Grant (held.Port.Role, held.Port.Channel))
                    if send frame then held.Sent <- true else ok <- false
                if not (active scope) then ok <- false
            if ok then
                ok <- satisfied scope.Plan scope.Ports
                      && send (Environment.BootstrapCodec.encode Environment.Bootstrap.Ready)
                      && active scope
            scope.Sending <- false
        if not ok then revoke scope
        ok

// Busy until adopt receives the result of the start callback.
let private newTask () : Task =
    { Instance = None; Stopped = false; Busy = true; Finished = false }

// None from a start callback means it left nothing running. An instance that
// arrives after revocation is cancelled, but stays tracked until it retires.
let private adopt (scope: Root) (task: Task) (started: Instance option) : bool =
    task.Busy <- false
    task.Instance <- started
    if started.IsNone then
        task.Finished <- true
        false
    elif active scope then true
    else
        stop task
        false

/// Start a program on exactly the ports it declares, with a launcher of exactly
/// the isolation it declares. The root is consumed: any failure, including an
/// isolation mismatch, revokes it, and there is no fallback to another
/// launcher. A second launch of the same root returns None without disturbing
/// the first. If the root is revoked while Start runs and Start still returns
/// an instance, that instance is cancelled and launch returns None: poll
/// quiesce on the root until it has retired.
///
/// Launching takes no thread slot by itself. A launcher enforces Launch.budget
/// and calls Launch.schedule for each vCPU or thread it runs. The returned
/// Cancel revokes the root; Retired also covers its scheduled work, children
/// and page reservations.
let launch (launcher: Launcher<'image>) (program: Program<'image>) (scope: Root) : Instance option =
    if scope.Main.IsSome then None
    else
        let plan = Array.zeroCreate<Need> program.Needs.Length
        for i = 0 to plan.Length - 1 do plan.[i] <- program.Needs.[i]
        let mutable ok =
            active scope && validPlan plan
            && program.MinimumIsolation >= 0
            && launcher.Isolation = program.MinimumIsolation
            && satisfied plan scope.Ports
        for held in scope.Ports do
            if not (planned plan held.Port.Role) then ok <- false
        if ok then
            let task = newTask ()
            scope.Plan <- plan
            scope.Main <- Some task
            ok <- adopt scope task (launcher.Start program.Image scope)
        if ok then
            Some { Cancel = (fun () -> revoke scope)
                   Retired = (fun () -> settle scope; scope.Gone) }
        else
            revoke scope
            None

/// Run one unit of work in a delegated thread slot. The slot is reserved before
/// start runs and returns when the work retires. None can also mean that the
/// root was revoked meanwhile: work that did start is cancelled and keeps its
/// slot until it retires.
let schedule (scope: Root) (start: unit -> Instance option) : Instance option =
    settleScope scope
    if not (active scope) || (remaining scope).Threads < 1 then None
    else
        let task = newTask ()
        scope.Tasks <- task :: scope.Tasks
        if adopt scope task (start ()) then
            Some { Cancel = (fun () -> stop task)
                   Retired = (fun () -> poll task; task.Finished) }
        else None

/// Cancel scheduled work and derived roots. True once they have all retired.
/// An open root stays open and its own program is not included. On a revoked
/// root the program must have retired too, also after a failed launch, except
/// while one of its own callbacks is running: a launcher may call this from that
/// program's Cancel and Retired. Pages reserved directly on this root are not
/// included: release them once the program has stopped. Use revoke, or the
/// launched instance's Cancel, to end the whole root.
let quiesce (scope: Root) : bool =
    for task in scope.Tasks do stop task
    for child in scope.Scopes do revoke child
    reclaim scope
    let program =
        match scope.Main with
        | Some task -> scope.Open || task.Finished || task.Busy
        | None -> true
    program && scope.Tasks.IsEmpty && scope.Scopes.IsEmpty
