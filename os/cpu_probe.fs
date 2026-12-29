/// Drives CpuDomain as a client would: over an inherited port, with children
/// that burn real ring-3 time. Run it alone, in its own process on the BSP.
module CpuProbe

let private role : Environment.Role = { Id = 2; Version = 1; Rights = 1 }
let private whole : Launch.Budget = { Pages = 2048; Threads = 2; Children = 5 }
let private share : Launch.Budget = { Pages = 1024; Threads = 2; Children = 4 }

// The provider keeps two pages of every grant for its endpoint pair, so 1022 of
// the 1024 can be carved: exactly two siblings.
let private siblingPages = 511
let private totalUs = 1000000L
let private siblingUs = 400000L
let private spareUs = totalUs - 2L * siblingUs
let private shortUs = 500L
let private maxSteps = 64

type private Channel = Wire.Channel<unit>

/// RBU1 image: magic, version, code length, entry; then PAUSE and a jump back.
let spinImage () : byte[] =
    [| 0x52uy; 0x42uy; 0x55uy; 0x31uy
       1uy; 0uy; 0uy; 0uy
       4uy; 0uy; 0uy; 0uy
       0uy; 0uy; 0uy; 0uy
       0xF3uy; 0x90uy; 0xEBuy; 0xFCuy |]

let private fail (why: string) : bool =
    putS "[CPU-DOMAIN] FAIL "; putS why; nl ()
    false

// ---- client -----------------------------------------------------------------

// The first failed check clears Ok. From then on no request is sent and no
// step is taken, so the remaining checks fall through silently to cleanup.
type private Session =
    { Provider: CpuDomain.Provider
      mutable Ok: bool
      mutable Granted: Channel list }

type private Reading = { Running: int; Cycles: int64; Remaining: int64; Slots: int; Vcpus: int }

let private require (s: Session) (what: string) (ok: bool) : unit =
    if s.Ok && not ok then s.Ok <- fail what

let private ask (s: Session) (channel: Channel option) (request: Cpu.Request) : Cpu.Response option =
    match channel with
    | Some client when s.Ok ->
        match CpuDomain.resolve s.Provider client (Cpu.RequestCodec.encode request) with
        | None -> None
        | Some frame ->
            let response = Cpu.ResponseCodec.tryDecode frame
            match response with
            | Some (Cpu.Response.Granted port) -> s.Granted <- port :: s.Granted
            | Some _ -> ()
            | None -> WireIpc.discard frame
            response
    | _ -> None

let private inspect (s: Session) (what: string) (channel: Channel option) : Reading =
    match ask s channel Cpu.Request.Inspect with
    | Some (Cpu.Response.Status (running, cycles, remaining, slots, vcpus)) ->
        { Running = running; Cycles = cycles; Remaining = remaining; Slots = slots; Vcpus = vcpus }
    | _ ->
        require s what false
        { Running = -1; Cycles = -1L; Remaining = -1L; Slots = -1; Vcpus = -1 }

let private carve (s: Session) (what: string) (parent: Channel option) (request: Cpu.Request) : Channel option =
    match ask s parent request with
    | Some (Cpu.Response.Granted port) -> Some port
    | _ ->
        require s what false
        None

let private start (s: Session) (what: string) (channel: Channel option) : unit =
    match ask s channel Cpu.Request.Start with
    | Some Cpu.Response.Started -> ()
    | _ -> require s what false

let private denied (s: Session) (what: string) (channel: Channel option) (request: Cpu.Request) : unit =
    match ask s channel request with
    | Some Cpu.Response.Denied -> ()
    | _ -> require s what false

// Nothing runs between steps, so the final charge is the one last inspected.
let private quiesce (s: Session) (what: string) (channel: Channel option) (cycles: int64) : unit =
    match ask s channel Cpu.Request.Quiesce with
    | Some (Cpu.Response.Retired charged) -> require s what (charged = cycles)
    | _ -> require s what false

// An unroutable channel gets no reply, or Denied; never any other answer.
let private refused (s: Session) (what: string) (channel: Channel option) : unit =
    let refuse (request: Cpu.Request) : unit =
        match ask s channel request with
        | None | Some Cpu.Response.Denied -> ()
        | Some _ -> require s what false
    refuse Cpu.Request.Inspect
    refuse Cpu.Request.Start
    refuse (Cpu.Request.Carve (1, 0, 0, 1L))
    refuse Cpu.Request.Quiesce

// The send lane of one channel with the receive lane of another.
let private mixed (a: Channel option) (b: Channel option) : Channel option =
    match a, b with
    | Some first, Some second ->
        let struct (tx, _) = WireIpc.endpoints first
        let struct (_, rx) = WireIpc.endpoints second
        Some (WireIpc.pair<unit> tx rx)
    | _ -> None

let private stepUntil (s: Session) (what: string) (reached: unit -> bool) : unit =
    let mutable steps = 0
    let mutable waiting = s.Ok
    while waiting && steps < maxSteps do
        CpuDomain.step s.Provider
        steps <- steps + 1
        if reached () || not s.Ok then waiting <- false
    require s what (not waiting)

let private ranSince (before: Reading) (now: Reading) : bool =
    now.Running = 1 && now.Vcpus = 1 && now.Cycles > before.Cycles && now.Remaining < before.Remaining

// ---- checks -----------------------------------------------------------------

let private exercise (s: Session) (parent: Channel option) : unit =
    let sibling = Cpu.Request.Carve (siblingPages, 1, 1, siblingUs)
    let a = carve s "first carve" parent sibling
    // Pages, slots and children would still fit here; only the time does not.
    denied s "excess time carved" parent (Cpu.Request.Carve (siblingPages, 1, 1, totalUs - siblingUs + 1L))
    let b = carve s "second carve" parent sibling
    denied s "third carve" parent (Cpu.Request.Carve (siblingPages, 1, 1, shortUs))

    let a0 = inspect s "first idle status" a
    let b0 = inspect s "second idle status" b
    start s "first start" a
    denied s "second start of one slot" a Cpu.Request.Start
    start s "sibling start" b
    let p0 = inspect s "parent status" parent
    require s "parent totals with two running"
        (p0.Running = 2 && p0.Slots = 0 && p0.Vcpus = 1 && p0.Cycles = 0L && p0.Remaining = spareUs)
    refused s "mixed sibling lanes" (mixed a b)
    refused s "mixed sibling lanes, reversed" (mixed b a)

    stepUntil s "both siblings dispatched" (fun () ->
        ranSince a0 (inspect s "first running status" a) && ranSince b0 (inspect s "second running status" b))

    // Cancel one spinning child. Its unused time and its slot go back.
    let a1 = inspect s "status before cancel" a
    let b1 = inspect s "sibling before cancel" b
    quiesce s "forced cancel" a a1.Cycles
    refused s "retired channel" a
    let p1 = inspect s "parent after cancel" parent
    require s "parent totals after cancel"
        (p1.Running = 1 && p1.Slots = 1 && p1.Cycles = a1.Cycles + b1.Cycles
         && p1.Remaining > spareUs && p1.Remaining <= spareUs + a1.Remaining)
    stepUntil s "sibling dispatched after cancel" (fun () -> ranSince b1 (inspect s "sibling after cancel" b))

    // Reuse the slot with a child that runs out of time.
    let r = carve s "replacement carve" parent (Cpu.Request.Carve (siblingPages, 1, 1, shortUs))
    start s "replacement start" r
    refused s "retired channel after reuse" a
    refused s "retired and replacement lanes" (mixed a r)
    refused s "replacement and sibling lanes" (mixed r b)
    refused s "sibling and replacement lanes" (mixed b r)
    let p2 = inspect s "parent after reuse" parent
    require s "parent totals after reuse"
        (p2.Running = 2 && p2.Slots = 0 && p2.Remaining = p1.Remaining - shortUs)
    stepUntil s "replacement exhausted" (fun () -> (inspect s "replacement status" r).Running = 0)
    let r1 = inspect s "exhausted status" r
    require s "exhausted totals" (r1.Running = 0 && r1.Cycles > 0L && r1.Remaining = 0L)
    denied s "restart without time" r Cpu.Request.Start
    quiesce s "replacement release" r r1.Cycles
    let p3 = inspect s "parent after release" parent
    require s "no time from an exhausted child"
        (p3.Running = 1 && p3.Slots = 1 && p3.Remaining <= p2.Remaining)

    let b2 = inspect s "sibling before release" b
    require s "sibling still live" (b2.Running = 1)
    quiesce s "sibling release" b b2.Cycles
    let p4 = inspect s "parent after all" parent
    // Two rounded-down remainders may add up to one more microsecond.
    require s "parent totals after all"
        (p4.Running = 0 && p4.Slots = 2 && p4.Vcpus = 1
         && p4.Cycles = a1.Cycles + r1.Cycles + b2.Cycles
         && p4.Remaining > p3.Remaining && p4.Remaining <= p3.Remaining + b2.Remaining + 1L
         && p4.Remaining < totalUs)

    // One child can take both siblings' pages and every slot, child and microsecond.
    let all =
        carve s "quota not returned" parent
            (Cpu.Request.Carve (2 * siblingPages, share.Threads, share.Children - 1, p4.Remaining))
    quiesce s "full carve release" all 0L

// ---- inheritance ------------------------------------------------------------

type private Owner = { Holder: Launch.Root; Client: Channel }

/// Pass the port through a parent and a derived root to an in-process program,
/// which gets it only from the bootstrap. None means the port is withdrawn, or
/// still the caller's; closing the provider covers both.
let private adopt (port: Launch.Port) : Owner option =
    let received : Channel option[] = [| None |]
    let ready = [| false |]
    let stopped = [| false |]
    let accept (frame: Wire.Frame) : bool =
        match Environment.BootstrapCodec.tryDecode frame with
        | Some (Environment.Bootstrap.Grant (granted, channel)) ->
            if ready.[0] || received.[0].IsSome || granted.Id <> role.Id
               || granted.Version <> role.Version || granted.Rights <> role.Rights then false
            else
                received.[0] <- Some channel
                Wire.detach frame |> ignore
                true
        | Some Environment.Bootstrap.Ready when received.[0].IsSome && not ready.[0] ->
            ready.[0] <- true
            true
        | _ -> false
    let launcher : Launch.Launcher<int> =
        { Isolation = 0
          Start = fun _ scope ->
            if Launch.bootstrap scope accept then
                let instance : Launch.Instance =
                    { Cancel = (fun () -> stopped.[0] <- true); Retired = (fun () -> stopped.[0]) }
                Some instance
            else None }
    let need : Launch.Need = { Role = role; Optional = false }
    let program : Launch.Program<int> = { Image = 0; Needs = [| need |]; MinimumIsolation = 0 }
    let outer : Launch.Budget = { Pages = 0; Threads = 0; Children = 1 }
    let inner : Launch.Budget = { Pages = 0; Threads = 0; Children = 0 }
    match Launch.root outer [| port |] with
    | None -> None
    | Some holder ->
        let launched =
            match Launch.derive holder inner [| role |] with
            | None -> false
            | Some scope -> (Launch.launch launcher program scope).IsSome
        match received.[0] with
        | Some channel when launched && ready.[0] -> Some { Holder = holder; Client = channel }
        | _ ->
            Launch.revoke holder
            None

let private hasBudget (root: Launch.Root) (pages: int) (threads: int) (children: int) : bool =
    let free = Launch.available root
    free.Pages = pages && free.Threads = threads && free.Children = children

// Revoke the port's owner while a child is still live and has run.
let private revokeOwner (s: Session) (outer: Launch.Root) (owner: Owner) : unit =
    let parent = Some owner.Client
    let live = carve s "last carve" parent (Cpu.Request.Carve (siblingPages, 1, 1, siblingUs))
    let idle = inspect s "last idle status" live
    start s "last start" live
    stepUntil s "last child dispatched" (fun () -> ranSince idle (inspect s "last running status" live))
    require s "budget free while the provider is live"
        (hasBudget outer (whole.Pages - share.Pages) (whole.Threads - share.Threads) (whole.Children - 1 - share.Children))
    Launch.revoke owner.Holder
    require s "budget not restored" (hasBudget outer whole.Pages whole.Threads whole.Children)
    refused s "revoked parent channel" parent
    refused s "revoked child channel" live
    // Neither a second withdrawal nor a late step may change anything.
    CpuDomain.step s.Provider
    CpuDomain.close s.Provider
    Launch.revoke owner.Holder
    require s "budget restored twice" (hasBudget outer whole.Pages whole.Threads whole.Children)

// Tickets are never reissued, so closing one that is already dead is harmless.
let private closeChannel (channel: Channel) : unit =
    let struct (tx, rx) = WireIpc.endpoints channel
    endpointCloseSend tx |> ignore
    endpointCloseRecv rx |> ignore

let private probe (outer: Launch.Root) (provider: CpuDomain.Provider) : bool =
    let port = CpuDomain.port provider
    let s : Session = { Provider = provider; Ok = true; Granted = [ port.Channel ] }
    if port.Role.Id <> role.Id || port.Role.Version <> role.Version || port.Role.Rights <> role.Rights then
        require s "port role" false
    else
        match adopt port with
        | None -> require s "port inheritance" false
        | Some owner ->
            exercise s (Some owner.Client)
            revokeOwner s outer owner
            Launch.revoke owner.Holder
    CpuDomain.close provider
    for channel in s.Granted do closeChannel channel
    s.Ok

/// True when every check passed. All resources are released either way.
let run (gate: Ring3Gate) : bool =
    if cpuIndex () <> 0 then fail "not on the BSP"
    else
        match Launch.root whole [||] with
        | None -> fail "outer root"
        | Some outer ->
            let passed =
                match Launch.derive outer share [||] with
                | None -> fail "provider root"
                | Some root ->
                    match CpuDomain.offer gate root totalUs (spinImage ()) with
                    | None -> fail "offer"
                    | Some provider -> probe outer provider
            Launch.revoke outer
            if passed then putS "[CPU-DOMAIN] metered ring-3 carve cancel exhaust revoke PASS\n"
            passed
