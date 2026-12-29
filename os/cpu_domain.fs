module CpuDomain

// Provider of the Cpu protocol: a tree of CPU grants over one Ring3Gate.
//
// Each grant is a Domain with its own Launch.Root, endpoint pair and time
// balance. A request acts on the domain whose pair it arrived on, and on what is
// below it. The rings are never read: they are the unforgeable name by which the
// owner's router finds the domain.
//
// One spawned process on the BSP owns a Provider and makes every call to it.
// Everything here is synchronous, and step enters ring 3 at most once.
//
// Time is in whole microseconds. Carve moves balance from parent to child, and
// retiring the child moves the rest back, so time is never created. The last
// slice may overrun its timer. The overrun is charged to the ancestors' unreserved
// time; any part they cannot cover stays as a negative balance, which is a debt.

/// One CPU grant, as the client's environment sees it.
let role : Environment.Role = { Id = 2; Version = 1; Rights = 1 }

let private laneWords = 32
let private endpointPages = 2
let private maxDepth = 16
let private maxSliceUs = 1000L
let private vcpus = 1

[<NoEquality; NoComparison>]
type private Domain =
    { Root: Launch.Root
      Parent: Domain option
      Depth: int
      Client: Wire.Channel<unit>
      RequestCtl: EndpointCtl
      ReplyCtl: EndpointCtl
      ReleasePages: unit -> unit
      Children: ResizeArray<Domain>
      mutable BalanceUs: int64 // not reserved by a child; negative is a debt
      mutable Cycles: int64    // measured here and below, retired work included
      mutable Running: int     // own contexts only
      mutable Open: bool }

[<NoEquality; NoComparison>]
type private Context = { Owner: Domain; Process: EnvProcess.Child }

[<NoEquality; NoComparison>]
type Provider =
    private
        { Gate: Ring3Gate
          Image: byte[]
          Top: Domain
          Port: Launch.Port
          Contexts: ResizeArray<Context> // the whole tree, in round-robin order
          mutable Next: int
          mutable Stepping: bool }

let private onBsp () = cpuIndex () = 0

// ---- construction -----------------------------------------------------------

let private revokePair (requestCtl: EndpointCtl) (replyCtl: EndpointCtl) : unit =
    if requestCtl <> 0L<endpointctl> then endpointRevoke requestCtl |> ignore
    if replyCtl <> 0L<endpointctl> then endpointRevoke replyCtl |> ignore

// Consumes root, also on failure.
let private create (parent: Domain option) (depth: int) (root: Launch.Root) (budgetUs: int64) : Domain option =
    match Launch.reservePages root endpointPages with
    | None ->
        Launch.revoke root
        None
    | Some releasePages ->
        let struct (requestCtl, requestSend, requestRecv) = endpointCreate laneWords
        let struct (replyCtl, replySend, replyRecv) = endpointCreate laneWords
        // The boot context has serial 0, which no transport can pin.
        let valid =
            requestCtl <> 0L<endpointctl> && replyCtl <> 0L<endpointctl>
            && endpointSenderForRecv requestRecv > 0 && endpointReceiverForSend replySend > 0
        if not valid then
            revokePair requestCtl replyCtl
            releasePages ()
            Launch.revoke root
            None
        else
            Some { Root = root; Parent = parent; Depth = depth
                   Client = WireIpc.pair<unit> requestSend replyRecv
                   RequestCtl = requestCtl; ReplyCtl = replyCtl
                   ReleasePages = releasePages
                   Children = ResizeArray<Domain>()
                   BalanceUs = budgetUs; Cycles = 0L; Running = 0; Open = true }

// ---- retirement -------------------------------------------------------------

let private removeContext (provider: Provider) (index: int) : unit =
    let context = provider.Contexts.[index]
    provider.Contexts.RemoveAt index
    if index < provider.Next then provider.Next <- provider.Next - 1
    context.Owner.Running <- context.Owner.Running - 1
    EnvProcess.cancel context.Process

// Stop every context whose domain is closed, revoked or out of time.
let private sweep (provider: Provider) : unit =
    for i = provider.Contexts.Count - 1 downto 0 do
        let owner = provider.Contexts.[i].Owner
        if not owner.Open || owner.BalanceUs <= 0L || not (Launch.active owner.Root) then
            removeContext provider i

let private forgetClosed (domains: ResizeArray<Domain>) : unit =
    for i = domains.Count - 1 downto 0 do
        if not domains.[i].Open then domains.RemoveAt i

// Bottom up, so each balance passes through its parent exactly once. The Launch
// budget returns with the root: nothing in it is left running or reserved.
let rec private retire (provider: Provider) (domain: Domain) : unit =
    if domain.Open then
        domain.Open <- false
        revokePair domain.RequestCtl domain.ReplyCtl
        for i = domain.Children.Count - 1 downto 0 do
            retire provider domain.Children.[i]
        sweep provider
        domain.ReleasePages ()
        Launch.revoke domain.Root
        match domain.Parent with
        | Some parent ->
            parent.BalanceUs <- parent.BalanceUs + domain.BalanceUs
            forgetClosed parent.Children
        | None -> ()

// Both client tickets must still be valid in this process. A pair that was
// closed or moved away can no longer reach resolve.
let private connected (domain: Domain) : bool =
    let struct (tx, rx) = WireIpc.endpoints domain.Client
    endpointReceiverForSend tx > 0 && endpointSenderForRecv rx > 0

let rec private reclaim (provider: Provider) (domain: Domain) : unit =
    if not (Launch.active domain.Root) || not (connected domain) then retire provider domain
    else
        for i = domain.Children.Count - 1 downto 0 do
            reclaim provider domain.Children.[i]

// ---- time -------------------------------------------------------------------

// Round up, and charge a slice that never reached ring 3 as well.
let private chargedUs (cycles: int64) : int64 =
    let rate = int64 (usToCycles 1L<us>)
    let whole = cycles / rate
    max 1L (if cycles % rate = 0L then whole else whole + 1L)

let private charge (owner: Domain) (measured: int64) : unit =
    let cycles = max 0L measured
    owner.BalanceUs <- owner.BalanceUs - chargedUs cycles
    owner.Cycles <- owner.Cycles + cycles
    let mutable above = owner.Parent
    let mutable walking = true
    while walking do
        match above with
        | None -> walking <- false
        | Some ancestor ->
            ancestor.Cycles <- ancestor.Cycles + cycles
            if owner.BalanceUs < 0L && ancestor.BalanceUs > 0L then
                let covered = min ancestor.BalanceUs (0L - owner.BalanceUs)
                ancestor.BalanceUs <- ancestor.BalanceUs - covered
                owner.BalanceUs <- owner.BalanceUs + covered
            above <- ancestor.Parent

// After a sweep, every context left has time to run.
let private dispatch (provider: Provider) : unit =
    if provider.Contexts.Count > 0 then
        if provider.Next >= provider.Contexts.Count then provider.Next <- 0
        let index = provider.Next
        let context = provider.Contexts.[index]
        let quantum = min maxSliceUs context.Owner.BalanceUs
        let struct (live, cycles) = EnvProcess.stepMetered context.Process quantum
        charge context.Owner cycles
        provider.Next <- index + 1
        if not live then removeContext provider index
        sweep provider

// ---- requests ---------------------------------------------------------------

let rec private running (domain: Domain) : int =
    let mutable count = domain.Running
    for i = 0 to domain.Children.Count - 1 do
        count <- count + running domain.Children.[i]
    count

// A context gets an equal share of the domain's pages. Pages already carved away
// are not made up for: derive then refuses, as it does without a slot or child.
let private start (provider: Provider) (domain: Domain) : Cpu.Response =
    let limit = Launch.budget domain.Root
    let share : Launch.Budget =
        { Pages = (limit.Pages - endpointPages) / limit.Threads; Threads = 1; Children = 0 }
    if domain.BalanceUs <= 0L || share.Pages <= 0 then Cpu.Response.Denied
    else
        match Launch.derive domain.Root share [||] with
        | None -> Cpu.Response.Denied
        | Some root ->
            // Consumes root whatever happens.
            match EnvProcess.startImage provider.Gate root provider.Image [||] noFrozenBuf with
            | None -> Cpu.Response.Denied
            | Some child ->
                provider.Contexts.Add { Owner = domain; Process = child }
                domain.Running <- domain.Running + 1
                Cpu.Response.Started

let private validBudget (budget: Launch.Budget) (budgetUs: int64) : bool =
    budget.Pages > endpointPages && budget.Threads > 0 && budget.Children >= 1 && budgetUs > 0L

let private carve (domain: Domain) (budget: Launch.Budget) (budgetUs: int64) : Cpu.Response =
    if not (validBudget budget budgetUs) || budgetUs > domain.BalanceUs || domain.Depth >= maxDepth then
        Cpu.Response.Denied
    else
        match Launch.derive domain.Root budget [||] with
        | None -> Cpu.Response.Denied
        | Some root ->
            match create (Some domain) (domain.Depth + 1) root budgetUs with
            | None -> Cpu.Response.Denied
            | Some child ->
                domain.BalanceUs <- domain.BalanceUs - budgetUs
                domain.Children.Add child
                Cpu.Response.Granted child.Client

let private inspect (domain: Domain) : Cpu.Response =
    let slots = (Launch.available domain.Root).Threads
    Cpu.Response.Status (running domain, domain.Cycles, max 0L domain.BalanceUs, slots, vcpus)

let private serve (provider: Provider) (domain: Domain) (frame: Wire.Frame) : Cpu.Response =
    match Cpu.RequestCodec.tryDecode frame with
    | None ->
        // Releases whatever a malformed frame had attached.
        WireIpc.discard frame
        Cpu.Response.Denied
    | Some request ->
        if not (Launch.active domain.Root) then
            retire provider domain
            Cpu.Response.Denied
        else
            sweep provider
            match request with
            | Cpu.Request.Start -> start provider domain
            | Cpu.Request.Inspect -> inspect domain
            | Cpu.Request.Quiesce ->
                retire provider domain
                Cpu.Response.Retired domain.Cycles
            | Cpu.Request.Carve (pages, slots, children, budgetUs) ->
                carve domain { Pages = pages; Threads = slots; Children = children } budgetUs

let rec private find (tx: int64) (rx: int64) (domain: Domain) : Domain option =
    let struct (clientTx, clientRx) = Wire.tickets domain.Client
    if clientTx = tx && clientRx = rx then Some domain
    else
        let mutable found : Domain option = None
        let mutable i = 0
        while found.IsNone && i < domain.Children.Count do
            found <- find tx rx domain.Children.[i]
            i <- i + 1
        found

// ---- public interface -------------------------------------------------------

/// Retire the whole tree: contexts, endpoints and roots. Synchronous, idempotent.
let close (provider: Provider) : unit = retire provider provider.Top

/// Serve one grant of budgetUs from a dedicated derived root, which is consumed,
/// also on failure. Every context costs the root one thread and one child, and
/// runs approvedRbu, which the caller must never modify.
let offer (gate: Ring3Gate) (root: Launch.Root) (budgetUs: int64) (approvedRbu: byte[]) : Provider option =
    if not (onBsp ()) || approvedRbu.Length = 0 || not (validBudget (Launch.budget root) budgetUs) then
        Launch.revoke root
        None
    else
        match create None 0 root budgetUs with
        | None -> None
        | Some top ->
            // The port exists before the provider that its Withdraw closes.
            let owner : Provider option[] = [| None |]
            let withdraw () : unit =
                match owner.[0] with
                | Some provider -> close provider
                | None -> ()
            let provider =
                { Gate = gate; Image = approvedRbu; Top = top
                  Port = { Role = role; Channel = top.Client; Withdraw = withdraw }
                  Contexts = ResizeArray<Context>()
                  Next = 0; Stepping = false }
            owner.[0] <- Some provider
            Some provider

/// The port of the top grant, always the same one. Withdraw closes the provider.
let port (provider: Provider) : Launch.Port = provider.Port

/// Retire the grants whose client or root is gone, then run at most one slice of
/// one context. Never waits or yields.
let step (provider: Provider) : unit =
    if onBsp () && provider.Top.Open && not provider.Stepping then
        provider.Stepping <- true
        reclaim provider provider.Top
        sweep provider
        dispatch provider
        provider.Stepping <- false

/// Answer a request that arrived on client, the pair the router itself bound.
/// None only if that pair is not a live grant of this provider. The caller must
/// deliver the reply or discard it: Granted carries the new grant's only pair.
let resolve (provider: Provider) (client: Wire.Channel<unit>) (frame: Wire.Frame) : Wire.Frame option =
    let struct (tx, rx) = Wire.tickets client
    match (if provider.Top.Open then find tx rx provider.Top else None) with
    | None -> None
    | Some domain -> Some (Cpu.ResponseCodec.encode (serve provider domain frame))
