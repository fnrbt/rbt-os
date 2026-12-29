/// Trusted half of the powerbox: queues app requests for the desktop's chooser and
/// turns the user's choice into one object capability.
///
/// Only the host holds a Desktop or a Prompt. Apps get the Powerbox.Client from
/// `connect` and learn neither sources nor paths. Every object is issued through a
/// grant narrowed for that one connection and source, so closing the connection
/// also invalidates objects already delivered. Live files are released then too,
/// even if the app never closed them.
///
/// The host runs all of this on one serialized event loop. Provider callbacks may
/// re-enter, so state is checked again after each of them.
module PowerboxService

open VfsScope

/// Imports are copied into memory; nothing else is read here.
[<Literal>]
let maxImportBytes = 16777216

/// Requests waiting for the user, over all connections.
[<Literal>]
let maxPending = 64

/// Live files one connection may hold, counting those not yet delivered.
[<Literal>]
let private maxOpenFiles = 64

type private Source = { Label: string; Origin: Grant }

/// A live file the service must release, since the provider may hold a host
/// resource for it. Handle is None while opening and again once released.
type private HeldFile = { Serial: int64; mutable Handle: OpenFile option }

type private Session = {
    Requester: string
    Id: int64
    Sources: Source[]
    /// Narrowed on first use, and never again: a dead grant stays dead.
    Issuers: Grant option[]
    /// At most maxOpenFiles. Serials are never reused.
    mutable Files: HeldFile[]
    mutable NextSerial: int64
    mutable Open: bool
}

/// The destination pinned when the user was shown what would be replaced.
type private Preview = { SourceIndex: int; Path: string; Target: SaveTarget }

/// A request held by a desktop in this process.
type private LocalPrompt = {
    Session: Session
    Wanted: Powerbox.Kind
    Responder: Powerbox.Reply.Responder<Powerbox.Selection>
    mutable Preview: Preview option
    mutable Busy: bool
}

/// A request held elsewhere. The callbacks are all it can do.
type private ProxyPrompt = {
    AskedBy: string
    AskedFor: Powerbox.Kind
    Labels: string[]
    ListFn: int -> string -> ScopeResult<DirEntry[]>
    CapabilitiesFn: int -> string -> ScopeResult<DocumentCapabilities>
    PreviewFn: int -> string -> ScopeResult<unit>
    ChooseFn: int -> string -> bool -> ScopeResult<unit>
    DismissFn: unit -> unit
}

/// One request on screen. It works only until it is answered or withdrawn.
type Prompt =
    private
    | Local of LocalPrompt
    | Proxy of ProxyPrompt

type private Connection = { Peer: Session; mutable Active: LocalPrompt option }

type Desktop = private {
    Delegated: Source[]
    mutable NextHolder: int64
    mutable Connections: Connection[]
    /// Oldest first, at most one per connection.
    mutable Queue: Prompt[]
    mutable Running: bool
}

/// What a trusted host needs to serve one app connection and show the chooser.
/// Only Client may be passed on to the app.
type Host = {
    Client: Powerbox.Client
    /// This connection's own waiting request, never another's.
    Next: unit -> Prompt option
    /// Close this connection. The desktop and its other connections stay open.
    Close: unit -> unit
}

type private HostState = { mutable Attached: bool }

/// What a chooser's wait returned.
type Input =
    /// A request can be read without blocking.
    | RpcReady
    /// A window event, passed unchanged to the chooser.
    | UserInput of int
    | PeerClosed

type private PickerState = {
    mutable Active: bool
    mutable Shown: Prompt option
}

/// A selection not yet handed to the app.
type private Offer = {
    Value: Powerbox.Selection
    Check: unit -> ScopeResult<Powerbox.Selection>
    Release: unit -> unit
}

let private isPending (prompt: LocalPrompt) : bool = Powerbox.Reply.pending prompt.Responder

/// Whether a prompt of this process still waits for its answer. Always false for a
/// proxy, whose state only the far side knows.
let awaitingLocal (prompt: Prompt) : bool =
    match prompt with
    | Local request -> isPending request
    | Proxy _ -> false

let private dropPreview (prompt: LocalPrompt) : unit =
    match prompt.Preview with
    | None -> ()
    | Some preview ->
        prompt.Preview <- None
        VfsScope.closeSaveTarget preview.Target

/// Forget answered and withdrawn prompts. Allocates only if there are any.
let private prune (desktop: Desktop) : unit =
    let queue = desktop.Queue
    let mutable live = 0
    let mutable i = 0
    while i < queue.Length do
        if awaitingLocal queue.[i] then live <- live + 1
        i <- i + 1
    if live < queue.Length then
        let kept = Array.zeroCreate<Prompt> live
        let mutable count = 0
        let mutable j = 0
        while j < queue.Length do
            if awaitingLocal queue.[j] then
                kept.[count] <- queue.[j]
                count <- count + 1
            j <- j + 1
        desktop.Queue <- kept

/// The waiting request of one connection. Holders are unique within a desktop,
/// while requester labels need not be.
let private pendingFor (desktop: Desktop) (holder: int64) : Prompt option =
    let queue = desktop.Queue
    let mutable found : Prompt option = None
    let mutable i = 0
    while i < queue.Length do
        match queue.[i] with
        | Local request when request.Session.Id = holder ->
            // A connection has at most one entry, so the search ends here.
            if isPending request then found <- Some queue.[i] else prune desktop
            i <- queue.Length
        | _ -> i <- i + 1
    found

/// The connection's own grant on one source, with the source's rights and quotas.
let private issuer (session: Session) (source: int) : ScopeResult<Grant> =
    if not session.Open then Err Closed
    elif source < 0 || source >= session.Sources.Length then Err NotFound
    else
        match session.Issuers.[source] with
        | Some grant -> if VfsScope.isLive grant then Ok grant else Err Revoked
        | None ->
            let origin = session.Sources.[source].Origin
            match VfsScope.narrow origin session.Id "" (VfsScope.grantRights origin)
                      (VfsScope.grantByteQuota origin) (VfsScope.grantEntryQuota origin) with
            | Err e -> Err e
            | Ok grant ->
                // The provider ran: the client may have left, or asked again.
                if not session.Open then
                    VfsScope.revoke grant
                    Err Closed
                else
                    match session.Issuers.[source] with
                    | Some existing ->
                        VfsScope.revoke grant
                        if VfsScope.isLive existing then Ok existing else Err Revoked
                    | None ->
                        session.Issuers.[source] <- Some grant
                        Ok grant

/// Run a chooser query that leaves the prompt open.
let private query (prompt: LocalPrompt) (source: int) (work: Grant -> ScopeResult<'T>) : ScopeResult<'T> =
    if not (isPending prompt) then Err Closed
    elif prompt.Busy then Err Conflict
    else
        prompt.Busy <- true
        let result =
            match issuer prompt.Session source with
            | Err e -> Err e
            | Ok grant -> work grant
        prompt.Busy <- false
        if isPending prompt then result else Err Closed

let private offer (grant: Grant) (value: Powerbox.Selection) (release: unit -> unit) : Offer =
    { Value = value
      Check = (fun () -> if VfsScope.isLive grant then Ok value else Err Revoked)
      Release = release }

let private forgetFile (session: Session) (serial: int64) : unit =
    let files = session.Files
    let kept = Array.zeroCreate<HeldFile> files.Length
    let mutable count = 0
    let mutable i = 0
    while i < files.Length do
        if files.[i].Serial <> serial then
            kept.[count] <- files.[i]
            count <- count + 1
        i <- i + 1
    if count < files.Length then session.Files <- Array.sub kept 0 count

// Forgotten before the provider runs, so repeated and nested calls do nothing.
let private releaseFile (session: Session) (held: HeldFile) : unit =
    match held.Handle with
    | None -> ()
    | Some file ->
        held.Handle <- None
        forgetFile session held.Serial
        VfsScope.closeOpenFile file

/// Use a held file. Revocation takes precedence over an earlier close, and both
/// are checked again afterwards because the provider may re-enter.
let private useFile (grant: Grant) (held: HeldFile) (work: OpenFile -> ScopeResult<'T>) : ScopeResult<'T> =
    if not (VfsScope.isLive grant) then Err Revoked
    else
        match held.Handle with
        | None -> Err Closed
        | Some file ->
            let result = work file
            if not (VfsScope.isLive grant) then Err Revoked
            else
                match held.Handle with
                | None -> Err Closed
                | Some _ -> result

/// Open a live file that is released by its own close, by an undelivered reply or
/// by the end of the connection, whichever comes first.
let private offerFile (session: Session) (grant: Grant) (path: string) : ScopeResult<Offer> =
    if not session.Open then Err Closed
    elif session.Files.Length >= maxOpenFiles then Err QuotaExceeded
    else
        // Take the place first: the provider may re-enter while it opens the file.
        let held : HeldFile = { Serial = session.NextSerial; Handle = None }
        session.NextSerial <- held.Serial + 1L
        session.Files <- Array.append session.Files [| held |]
        match VfsScope.openFile grant session.Id path with
        | Err e ->
            forgetFile session held.Serial
            Err e
        | Ok file when not session.Open ->
            // Disconnected meanwhile, so nothing else would release this.
            VfsScope.closeOpenFile file
            Err Closed
        | Ok file ->
            held.Handle <- Some file
            let release () = releaseFile session held
            let proxy =
                VfsScope.proxyOpenFile
                    session.Id
                    (fun () -> useFile grant held VfsScope.openFileSize)
                    (fun offset len -> useFile grant held (fun live -> VfsScope.readOpenFile live offset len))
                    release
            Ok (offer grant (Powerbox.SelectedFile proxy) release)

let private offerDocument (grant: Grant) (holder: int64) (path: string) (rights: Rights) : ScopeResult<Offer> =
    match VfsScope.openDocument grant holder path rights with
    | Err e -> Err e
    | Ok document ->
        Ok (offer grant (Powerbox.SelectedDocument document) (fun () -> VfsScope.closeDocument document))

let private offerTarget (grant: Grant) (target: SaveTarget) : Offer =
    offer grant (Powerbox.SelectedTarget target) (fun () -> VfsScope.closeSaveTarget target)

let private offerFolder (grant: Grant) (holder: int64) (path: string) : ScopeResult<Offer> =
    match VfsScope.narrowFolder grant holder path with
    | Err e -> Err e
    | Ok folder ->
        let value = Powerbox.SelectedFolder folder
        Ok { Value = value
             Check = (fun () ->
                if not (VfsScope.isLive folder) then Err Revoked
                elif not (VfsScope.canGrantFolder grant path) then Err Denied
                else Ok value)
             Release = (fun () -> VfsScope.revoke folder) }

/// Take the target the user approved. Anything but the previewed one is refused.
let private offerPreviewed (prompt: LocalPrompt) (grant: Grant) (source: int) (path: string) : ScopeResult<Offer> =
    match prompt.Preview with
    | Some preview when preview.SourceIndex = source && preview.Path = path ->
        prompt.Preview <- None
        Ok (offerTarget grant preview.Target)
    | _ -> Err Denied

let private select (prompt: LocalPrompt) (source: int) (path: string) (replace: bool) : ScopeResult<Offer> =
    match issuer prompt.Session source with
    | Err e -> Err e
    | Ok grant ->
        let holder = prompt.Session.Id
        match prompt.Wanted with
        | Powerbox.SaveAs ->
            if replace then offerPreviewed prompt grant source path
            else
                match VfsScope.openSaveTarget grant holder path CreateOnly with
                | Err e -> Err e
                | Ok target -> Ok (offerTarget grant target)
        | _ when replace -> Err Denied
        | Powerbox.OpenFile -> offerFile prompt.Session grant path
        | Powerbox.Import ->
            match VfsScope.importBlob grant holder path maxImportBytes with
            | Err e -> Err e
            | Ok blob ->
                Ok (offer grant (Powerbox.Imported blob) (fun () -> VfsScope.closeBlob blob))
        | Powerbox.OpenDocument -> offerDocument grant holder path ReadOnly
        | Powerbox.EditDocument -> offerDocument grant holder path ReadWrite
        | Powerbox.OpenFolder -> offerFolder grant holder path

// Authority ends first, so nothing released below can still be used.
let private disconnect (connection: Connection) : unit =
    let session = connection.Peer
    if session.Open then
        session.Open <- false
        let mutable i = 0
        while i < session.Issuers.Length do
            match session.Issuers.[i] with
            | Some grant ->
                session.Issuers.[i] <- None
                VfsScope.revoke grant
            | None -> ()
            i <- i + 1
        match connection.Active with
        | Some prompt ->
            connection.Active <- None
            Powerbox.Reply.revoke prompt.Responder
            dropPreview prompt
        | None -> ()
        // Whatever the app, or an undelivered reply, has not released already.
        let files = session.Files
        session.Files <- [||]
        let mutable j = 0
        while j < files.Length do
            releaseFile session files.[j]
            j <- j + 1

let private removeConnection (desktop: Desktop) (holder: int64) : unit =
    let connections = desktop.Connections
    let kept = Array.zeroCreate<Connection> connections.Length
    let mutable count = 0
    let mutable i = 0
    while i < connections.Length do
        if connections.[i].Peer.Id <> holder then
            kept.[count] <- connections.[i]
            count <- count + 1
        i <- i + 1
    if count < connections.Length then desktop.Connections <- Array.sub kept 0 count

let private deliver (ticket: Powerbox.Reply.Ticket<Powerbox.Selection>) : Powerbox.Outcome =
    match Powerbox.Reply.poll ticket with
    | Powerbox.Reply.Pending -> Powerbox.Pending
    | Powerbox.Reply.Cancelled -> Powerbox.Cancelled
    | Powerbox.Reply.Failed e -> Powerbox.Failed e
    | Powerbox.Reply.Granted value -> Powerbox.Granted value

let private submit (desktop: Desktop) (connection: Connection) (wanted: Powerbox.Kind) : ScopeResult<Powerbox.Ticket> =
    let outstanding =
        match connection.Active with
        | Some prompt -> Powerbox.Reply.live prompt.Responder
        | None -> false
    prune desktop
    if not connection.Peer.Open then Err Closed
    elif outstanding || desktop.Queue.Length >= maxPending then Err QuotaExceeded
    else
        let (ticket, responder) = Powerbox.Reply.pair ()
        let prompt : LocalPrompt =
            { Session = connection.Peer
              Wanted = wanted
              Responder = responder
              Preview = None
              Busy = false }
        connection.Active <- Some prompt
        desktop.Queue <- Array.append desktop.Queue [| Local prompt |]
        let cancel () =
            Powerbox.Reply.cancel ticket
            dropPreview prompt
            prune desktop
        Ok (Powerbox.makeTicket (fun () -> deliver ticket) cancel)

/// A desktop offering exactly these grants. Labels are shown only by the chooser.
let create (sources: (string * Grant)[]) : Desktop =
    let delegated =
        Array.map (fun (source: string * Grant) ->
            let (label, grant) = source
            { Label = label; Origin = grant }) sources
    { Delegated = delegated
      NextHolder = 1L
      Connections = [||]
      Queue = [||]
      Running = true }

/// Connect one app instance under a label the host has authenticated. Each call is
/// a new connection with its own holder; the host closes it when the app exits.
let connect (desktop: Desktop) (requester: string) : Powerbox.Client =
    let holder = desktop.NextHolder
    desktop.NextHolder <- holder + 1L
    let session : Session =
        { Requester = requester
          Id = holder
          Sources = desktop.Delegated
          Issuers = Array.create desktop.Delegated.Length None
          Files = [||]
          NextSerial = 1L
          Open = desktop.Running }
    let connection : Connection = { Peer = session; Active = None }
    if session.Open then
        desktop.Connections <- Array.append desktop.Connections [| connection |]
    let close () =
        disconnect connection
        removeConnection desktop holder
        prune desktop
    Powerbox.makeClient holder (fun wanted -> submit desktop connection wanted) close

/// For the trusted desktop only: the oldest waiting request over all connections.
/// The same prompt returns until it is finished.
let next (desktop: Desktop) : Prompt option =
    prune desktop
    if desktop.Queue.Length = 0 then None else Some desktop.Queue.[0]

let private previewLocal (prompt: LocalPrompt) (source: int) (path: string) : ScopeResult<unit> =
    if prompt.Wanted <> Powerbox.SaveAs then Err Denied
    elif not (isPending prompt) then Err Closed
    elif prompt.Busy then Err Conflict
    else
        // Before the source is resolved, so a failure there also ends the old preview.
        dropPreview prompt
        query prompt source (fun grant ->
            match VfsScope.openSaveTarget grant prompt.Session.Id path ReplaceExisting with
            | Err e -> Err e
            | Ok target ->
                if isPending prompt then
                    prompt.Preview <- Some { SourceIndex = source; Path = path; Target = target }
                    Ok ()
                else
                    VfsScope.closeSaveTarget target
                    Err Closed)

let private chooseLocal (prompt: LocalPrompt) (source: int) (path: string) (replace: bool) : ScopeResult<unit> =
    if not (isPending prompt) then Err Closed
    elif prompt.Busy then Err Conflict
    else
        prompt.Busy <- true
        let result = select prompt source path replace
        prompt.Busy <- false
        dropPreview prompt
        match result with
        | Err e ->
            if isPending prompt then
                Powerbox.Reply.fail prompt.Responder e
                Err e
            else Err Closed
        | Ok selected ->
            if Powerbox.Reply.respond prompt.Responder selected.Check selected.Release then Ok ()
            else
                // Withdrawn while the provider ran.
                selected.Release ()
                Err Closed

let private dismissLocal (prompt: LocalPrompt) : unit =
    if isPending prompt then
        Powerbox.Reply.dismiss prompt.Responder
        dropPreview prompt

let requester (prompt: Prompt) : string =
    match prompt with
    | Local request -> request.Session.Requester
    | Proxy remote -> remote.AskedBy

let kind (prompt: Prompt) : Powerbox.Kind =
    match prompt with
    | Local request -> request.Wanted
    | Proxy remote -> remote.AskedFor

/// The source labels, as a new array on each call.
let sources (prompt: Prompt) : string[] =
    match prompt with
    | Local request -> Array.map (fun (source: Source) -> source.Label) request.Session.Sources
    | Proxy remote -> Array.copy remote.Labels

/// List a directory of one source; "" is its root.
let list (prompt: Prompt) (source: int) (path: string) : ScopeResult<DirEntry[]> =
    match prompt with
    | Local request -> query request source (fun grant -> VfsScope.list grant path)
    | Proxy remote -> remote.ListFn source path

let capabilities (prompt: Prompt) (source: int) (path: string) : ScopeResult<DocumentCapabilities> =
    match prompt with
    | Local request -> query request source (fun grant -> VfsScope.documentCapabilities grant path)
    | Proxy remote -> remote.CapabilitiesFn source path

/// Pin the existing file before asking the user to confirm its replacement.
/// Replaces any earlier preview. An error leaves the prompt open.
let previewReplacement (prompt: Prompt) (source: int) (path: string) : ScopeResult<unit> =
    match prompt with
    | Local request -> previewLocal request source path
    | Proxy remote -> remote.PreviewFn source path

/// Answer the prompt. `replace` approves the previewed target with this same source
/// and path; without it a save only creates. An error also ends the request.
let choose (prompt: Prompt) (source: int) (path: string) (replace: bool) : ScopeResult<unit> =
    match prompt with
    | Local request -> chooseLocal request source path replace
    | Proxy remote -> remote.ChooseFn source path replace

/// Decline the prompt. An answer already given stands.
let dismiss (prompt: Prompt) : unit =
    match prompt with
    | Local request -> dismissLocal request
    | Proxy remote -> remote.DismissFn ()

/// Rebuild a prompt on the host's side of a wire. It joins no desktop's queue and
/// has only the authority of its callbacks; the far side enforces the prompt rules.
let proxyPrompt
    (requester: string)
    (kind: Powerbox.Kind)
    (sources: string[])
    (list: int -> string -> ScopeResult<DirEntry[]>)
    (capabilities: int -> string -> ScopeResult<DocumentCapabilities>)
    (previewReplacement: int -> string -> ScopeResult<unit>)
    (choose: int -> string -> bool -> ScopeResult<unit>)
    (dismiss: unit -> unit) : Prompt =
    let remote : ProxyPrompt =
        { AskedBy = requester
          AskedFor = kind
          Labels = Array.copy sources
          ListFn = list
          CapabilitiesFn = capabilities
          PreviewFn = previewReplacement
          ChooseFn = choose
          DismissFn = dismiss }
    Proxy remote

/// Open a new connection for `requester`, paired with that connection's prompts.
/// Hosts may share a desktop: Next never returns a sibling's prompt, even one
/// with the same label. After Close, Next is always None.
let localHost (desktop: Desktop) (requester: string) : Host =
    let client = connect desktop requester
    let holder = Powerbox.holder client
    let state : HostState = { Attached = true }
    let nextPrompt () : Prompt option =
        if state.Attached then pendingFor desktop holder else None
    let close () : unit =
        if state.Attached then
            state.Attached <- false
            Powerbox.close client
    { Client = client; Next = nextPrompt; Close = close }

/// Arbitrate between one host's requests and its chooser window. Returns
/// (beforeReceive, finish).
///
/// Serves one connection on one serialized loop. Call beforeReceive before each
/// receive: true means dispatch exactly one request, false means stop serving.
/// Call finish on every exit; it takes ownership of closing the host.
///
/// `wait preferRpc` blocks until a request or a window event is ready, and when
/// both are, returns the preferred one. It is called only while a prompt is shown.
/// `handle` returns false when the window has failed.
let pickerLoop
    (host: Host)
    (show: Prompt -> unit)
    (hide: unit -> unit)
    (handle: int -> bool)
    (wait: bool -> Input) : (unit -> bool) * (unit -> unit) =
    let state : PickerState = { Active = true; Shown = None }
    // Recorded before the callback runs, so nested calls do nothing.
    let conceal () : unit =
        if state.Shown.IsSome then
            state.Shown <- None
            hide ()
    let finish () : unit =
        if state.Active then
            state.Active <- false
            conceal ()
            host.Close ()
    let refresh () : unit =
        if state.Active then
            let waiting = host.Next ()
            // A connection has one request at a time, so if the shown one is still
            // pending then it is the one waiting.
            let current =
                match state.Shown with
                | Some (Local request) -> waiting.IsSome && isPending request
                | Some (Proxy _) -> waiting.IsSome
                | None -> false
            if not current then
                conceal ()
                match waiting with
                | Some prompt when state.Active ->
                    state.Shown <- waiting
                    show prompt
                    // Showing it may have dismissed it.
                    if state.Active && (host.Next ()).IsNone then conceal ()
                | _ -> ()
    let beforeReceive () : bool =
        // A request was just served, so the window goes first. After one window
        // event requests go first, so neither side can starve the other.
        let mutable preferRpc = false
        let mutable waiting = true
        refresh ()
        while waiting && state.Shown.IsSome do
            match wait preferRpc with
            | RpcReady -> waiting <- false
            | PeerClosed -> finish ()
            | UserInput code ->
                preferRpc <- true
                if handle code then refresh () else finish ()
        state.Active
    (beforeReceive, finish)

/// Close every connection and accept no more.
let shutdown (desktop: Desktop) : unit =
    desktop.Running <- false
    let connections = desktop.Connections
    desktop.Connections <- [||]
    let mutable i = 0
    while i < connections.Length do
        disconnect connections.[i]
        i <- i + 1
    desktop.Queue <- [||]
