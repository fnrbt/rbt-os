/// "Open with": hand one document an app already holds to an application the user
/// picks. The requesting app proposes a document, an intent and a media type. It
/// never learns which handlers exist. Only the trusted desktop installs handlers,
/// sees prompts and approves.
///
/// Custody of a request:
///   request   a private pin freezes the offered revision at the requested rights
///   choose    records the handler incarnation and the approved rights
///   poll      rechecks both and that the caller's document is still open,
///             derives the receiver's document, and launches
///   issued    the receiver owns its document; closing it releases the pin
/// Every other ending closes the pin. The caller's own document is never closed.
///
/// Everything runs on one serialized event loop. Foreign code may re-enter, so
/// each transition is recorded before any is called.
module OpenWith

open VfsScope

module Reply = Powerbox.Reply

type Intent =
    | View
    | Edit

type Choice = { Application: string; Profile: string; CanEdit: bool }

[<Literal>]
let private maxLabel = 20

[<Literal>]
let private maxMediaType = 48

[<Literal>]
let private maxMediaTypes = 32

[<Literal>]
let private maxHandlers = 128

[<Literal>]
let private maxRequests = 64

/// Open documents per handler.
[<Literal>]
let private maxIssued = 64

// A document given to a receiver, tracked until it is closed.
type private Issue = {
    mutable Open: bool
    mutable Receiver: Document option
}

// One installation. Launch is None once uninstalled, so a captured choice goes
// stale and never reaches a replacement with the same labels.
type private Incarnation = {
    Label: Choice
    MediaTypes: string[]
    mutable Launch: (Document -> ScopeResult<unit>) option
    Issued: ResizeArray<Issue>
}

type private Offer = { Shown: Choice; Target: Incarnation }

type private Peer = {
    Name: string
    mutable Connected: bool
    mutable Waiting: bool
}

// Lets the desktop find a ticket's request without the ticket holding it.
type private Token = { mutable Marked: bool }

type private Request = {
    Owner: Peer
    Wanted: Intent
    Media: string
    Token: Token
    Responder: Reply.Responder<unit>
    mutable Offers: Offer[]
    mutable Chosen: Incarnation option
    // The caller's document, borrowed to check that it is open at delivery.
    mutable Source: Document option
    mutable Pin: Document option
    mutable Delivered: Document option
    mutable Settled: bool
}

type Desktop = private {
    Handlers: ResizeArray<Incarnation>
    Requests: ResizeArray<Request>
    mutable NextHolder: int64
    mutable Running: bool
}

type Handler = private { Home: Desktop; Installed: Incarnation }

type Client = private { Service: Desktop; Peer: Peer }

type Ticket = private {
    PollFn: unit -> Reply.Outcome<unit>
    CancelFn: unit -> unit
    Mark: Token
}

type Prompt = private { Screen: Desktop; Asked: Request }

// ---------------------------------------------------------------------------
// Validation and small helpers
// ---------------------------------------------------------------------------

let private isAlphanumeric (c: int) : bool =
    (c >= 48 && c <= 57) || (c >= 65 && c <= 90) || (c >= 97 && c <= 122)

/// Letters, digits, '#', '.', '_', '-' and inner spaces.
let private validLabel (text: string) : bool =
    let n = text.Length
    let mutable ok =
        n > 0 && n <= maxLabel && int text.[0] <> 32 && int text.[n - 1] <> 32
    let mutable i = 0
    while ok && i < n do
        let c = int text.[i]
        ok <- isAlphanumeric c || c = 32 || c = 35 || c = 45 || c = 46 || c = 95
        i <- i + 1
    ok

/// One '/' between two tokens of letters, digits, '+', '-', '.' and '_', each
/// starting with a letter or digit.
let private validMediaType (text: string) : bool =
    let n = text.Length
    let mutable ok = n > 0 && n <= maxMediaType
    let mutable slashes = 0
    let mutable atStart = true
    let mutable i = 0
    while ok && i < n do
        let c = int text.[i]
        if c = 47 then
            ok <- not atStart && slashes = 0
            slashes <- slashes + 1
            atStart <- true
        else
            ok <- isAlphanumeric c || (not atStart && (c = 43 || c = 45 || c = 46 || c = 95))
            atStart <- false
        i <- i + 1
    ok && slashes = 1 && not atStart

let private validMediaTypes (types: string[]) : bool =
    let mutable ok = types.Length > 0 && types.Length <= maxMediaTypes
    let mutable i = 0
    while ok && i < types.Length do
        ok <- validMediaType types.[i]
        i <- i + 1
    ok

/// Remove the first item that its owner has marked as finished.
let private dropFirst (items: ResizeArray<'T>) (finished: 'T -> bool) : unit =
    let mutable i = 0
    while i < items.Count do
        if finished items.[i] then
            items.RemoveAt i
            i <- items.Count
        else
            i <- i + 1

/// Desktop-local metadata, never authority.
let private freshHolder (desktop: Desktop) : int64 =
    let holder = desktop.NextHolder
    desktop.NextHolder <- holder + 1L
    holder

// ---------------------------------------------------------------------------
// Documents with their own close action
// ---------------------------------------------------------------------------

type private Staged = { Work: Draft; mutable Held: bool }

type private Gate = { mutable Usable: bool; Drafts: ResizeArray<Staged> }

let private guardDraft (gate: Gate) (inner: Draft) : Draft =
    let staged : Staged = { Work = inner; Held = true }
    gate.Drafts.Add staged
    let forget () : unit =
        if staged.Held then
            staged.Held <- false
            dropFirst gate.Drafts (fun (d: Staged) -> not d.Held)
    let size () : ScopeResult<int64> =
        if gate.Usable then draftSize inner else Err Closed
    let read (offset: int64) (count: int) : ScopeResult<byte[]> =
        if gate.Usable then readDraft inner offset count else Err Closed
    let write (offset: int64) (bytes: byte[]) : ScopeResult<unit> =
        if gate.Usable then writeDraft inner offset bytes else Err Closed
    let truncate (length: int64) : ScopeResult<unit> =
        if gate.Usable then truncateDraft inner length else Err Closed
    let abort () : unit =
        // Closing the document has already aborted its drafts.
        if gate.Usable then
            forget ()
            abortDraft inner
    let commit () : ScopeResult<unit> =
        if not gate.Usable then Err Closed
        else
            let result = commitDraft inner
            match result with
            | Ok () | Err Uncertain -> forget ()
            | Err _ -> ()
            result
    proxyDraft size read write truncate abort commit

/// Wrap `inner` so that closing the wrapper disables it, aborts the drafts it
/// issued, and then runs `onClose` once. The wrapper does not close `inner`.
let private guardDocument
    (inner: Document)
    (delegateInner: int64 -> Rights -> ScopeResult<Document>)
    (onClose: unit -> unit) : Document =
    let gate : Gate = { Usable = true; Drafts = ResizeArray<Staged>() }
    let size () : ScopeResult<int64> =
        if gate.Usable then documentSize inner else Err Closed
    let read (offset: int64) (count: int) : ScopeResult<byte[]> =
        if gate.Usable then readDocument inner offset count else Err Closed
    let beginEdit () : ScopeResult<Draft> =
        if not gate.Usable then Err Closed
        else
            match beginDraft inner with
            | Err e -> Err e
            | Ok draft ->
                if gate.Usable then Ok (guardDraft gate draft)
                else
                    abortDraft draft
                    Err Closed
    let delegateTo (holder: int64) (rights: Rights) : ScopeResult<Document> =
        if not gate.Usable then Err Closed
        else
            match delegateInner holder rights with
            | Err e -> Err e
            | Ok child ->
                if gate.Usable then Ok child
                else
                    closeDocument child
                    Err Closed
    let close () : unit =
        if gate.Usable then
            gate.Usable <- false
            let drafts = gate.Drafts.ToArray()
            gate.Drafts.Clear()
            for draft in drafts do abortDraft draft.Work
            onClose ()
    proxyDocument (documentHolder inner) (documentRights inner) size read beginEdit delegateTo close

type private Custody = {
    Root: Document
    mutable SenderOpen: bool
    mutable Delegates: int
}

/// Trusted host only, before the source app receives a chosen document. Takes
/// ownership of `root` and returns an equivalent document for the app. Closing a
/// document normally revokes its delegates. Here the root stays open until the
/// sender and the last direct delegate have closed, so a delivered handoff
/// survives the sender closing its document. Revoking the root itself still ends
/// them all.
let share (root: Document) : Document =
    let custody : Custody = { Root = root; SenderOpen = true; Delegates = 0 }
    let releaseRoot () : unit =
        if not custody.SenderOpen && custody.Delegates = 0 then closeDocument custody.Root
    let dropDelegate () : unit =
        custody.Delegates <- custody.Delegates - 1
        releaseRoot ()
    let delegateRoot (holder: int64) (rights: Rights) : ScopeResult<Document> =
        // Counted first, so the root outlives a sender that closes meanwhile.
        custody.Delegates <- custody.Delegates + 1
        match delegateDocument custody.Root holder rights with
        | Err e ->
            dropDelegate ()
            Err e
        | Ok child ->
            let delegateChild (h: int64) (r: Rights) : ScopeResult<Document> = delegateDocument child h r
            let closeChild () : unit =
                closeDocument child
                dropDelegate ()
            Ok (guardDocument child delegateChild closeChild)
    let closeSender () : unit =
        custody.SenderOpen <- false
        releaseRoot ()
    guardDocument root delegateRoot closeSender

// ---------------------------------------------------------------------------
// Request lifecycle
// ---------------------------------------------------------------------------

/// Delegate across the broker boundary. The source may be a remote proxy, so a
/// result for another holder or with other rights than asked is closed and denied.
let private delegateExact (source: Document) (holder: int64) (rights: Rights) : ScopeResult<Document> =
    match delegateDocument source holder rights with
    | Err e -> Err e
    | Ok child ->
        if documentHolder child = holder && documentRights child = rights then Ok child
        else
            closeDocument child
            Err Denied

/// Forget an ended request and close what it still owns. A granted document has
/// been moved out of Delivered by then.
let private settle (desktop: Desktop) (request: Request) : unit =
    if not request.Settled then
        request.Settled <- true
        request.Owner.Waiting <- false
        dropFirst desktop.Requests (fun (r: Request) -> r.Settled)
        let pin = request.Pin
        let delivered = request.Delivered
        request.Source <- None
        request.Pin <- None
        request.Delivered <- None
        request.Offers <- [||]
        request.Chosen <- None
        match delivered with
        | Some document -> closeDocument document
        | None -> ()
        match pin with
        | Some document -> closeDocument document
        | None -> ()

/// Give the receiver `child`, which now owns `pin` as well.
let private issueTo (handler: Incarnation) (pin: Document) (child: Document) : Document =
    let issue : Issue = { Open = true; Receiver = None }
    let delegateChild (holder: int64) (rights: Rights) : ScopeResult<Document> =
        delegateDocument child holder rights
    let closeIssue () : unit =
        issue.Open <- false
        issue.Receiver <- None
        dropFirst handler.Issued (fun (i: Issue) -> not i.Open)
        closeDocument child
        closeDocument pin
    let receiver = guardDocument child delegateChild closeIssue
    issue.Receiver <- Some receiver
    handler.Issued.Add issue
    receiver

/// Runs once, when the requester polls an approved request. On failure the reply
/// calls settle, which closes whatever was made here.
let private deliver (desktop: Desktop) (request: Request) (handler: Incarnation) (rights: Rights) : ScopeResult<unit> =
    match handler.Launch, request.Pin, request.Source with
    | Some launch, Some pin, Some source ->
        if handler.Issued.Count >= maxIssued then Err QuotaExceeded
        else
            match documentSize pin with
            | Err e -> Err e
            | Ok _ ->
                match delegateExact pin (freshHolder desktop) rights with
                | Err e -> Err e
                | Ok child ->
                    // A shared root outlives its sender, so the pin cannot show
                    // that the sender has closed.
                    let sourceOpen = documentSize source
                    // The source may have re-entered and ended this request.
                    if not (Reply.live request.Responder) then
                        closeDocument child
                        Err Closed
                    else
                        match sourceOpen with
                        | Err e ->
                            closeDocument child
                            Err e
                        | Ok _ ->
                            let receiver = issueTo handler pin child
                            request.Pin <- None
                            request.Delivered <- Some receiver
                            launch receiver
    | _ -> Err Revoked

let private pollRequest (desktop: Desktop) (request: Request) (reply: Reply.Ticket<unit>) : Reply.Outcome<unit> =
    let outcome = Reply.poll reply
    match outcome with
    | Reply.Pending -> ()
    | Reply.Granted () ->
        // The receiver owns its document from here.
        request.Delivered <- None
        settle desktop request
    | Reply.Cancelled | Reply.Failed _ ->
        // A nested poll during delivery fails without ending the request.
        if not (Reply.live request.Responder) then settle desktop request
    outcome

/// Uninstall one incarnation and close every document it still holds.
let private retire (handler: Incarnation) : unit =
    handler.Launch <- None
    let issued = handler.Issued.ToArray()
    handler.Issued.Clear()
    for issue in issued do
        match issue.Receiver with
        | Some document -> closeDocument document
        | None -> ()

// ---------------------------------------------------------------------------
// Trusted host: handlers
// ---------------------------------------------------------------------------

let create () : Desktop =
    { Handlers = ResizeArray<Incarnation>()
      Requests = ResizeArray<Request>()
      NextHolder = 1L
      Running = true }

/// Register a handler for exact media types. `launch` runs once per approved
/// request with a document of its own, and on Err that document is closed.
let install
    (desktop: Desktop)
    (choice: Choice)
    (mediaTypes: string[])
    (launch: Document -> ScopeResult<unit>) : ScopeResult<Handler> =
    let types = Array.copy mediaTypes
    if not desktop.Running then Err Closed
    elif not (validLabel choice.Application && validLabel choice.Profile && validMediaTypes types) then
        Err InvalidPath
    else
        let mutable taken = false
        for h in desktop.Handlers do
            if h.Label.Application = choice.Application && h.Label.Profile = choice.Profile then
                taken <- true
        if taken then Err AlreadyExists
        elif desktop.Handlers.Count >= maxHandlers then Err QuotaExceeded
        else
            let installed : Incarnation =
                { Label = choice
                  MediaTypes = types
                  Launch = Some launch
                  Issued = ResizeArray<Issue>() }
            desktop.Handlers.Add installed
            let handler : Handler = { Home = desktop; Installed = installed }
            Ok handler

/// Fails requests approved for this handler and closes its documents. Prompts
/// that offered it stay open, but it can no longer be chosen.
let uninstall (handler: Handler) : unit =
    let desktop = handler.Home
    if handler.Installed.Launch.IsSome then
        handler.Installed.Launch <- None
        dropFirst desktop.Handlers (fun (h: Incarnation) -> h.Launch.IsNone)
        for request in desktop.Requests.ToArray() do
            match request.Chosen with
            | Some chosen when chosen.Launch.IsNone ->
                Reply.fail request.Responder Revoked
                settle desktop request
            | _ -> ()
        retire handler.Installed

/// End every request, handler and issued document.
let shutdown (desktop: Desktop) : unit =
    if desktop.Running then
        desktop.Running <- false
        let requests = desktop.Requests.ToArray()
        let handlers = desktop.Handlers.ToArray()
        desktop.Requests.Clear()
        desktop.Handlers.Clear()
        for handler in handlers do handler.Launch <- None
        for request in requests do
            Reply.revoke request.Responder
            settle desktop request
        for handler in handlers do retire handler

// ---------------------------------------------------------------------------
// Requesting app
// ---------------------------------------------------------------------------

/// `requester` is the host-authenticated name shown to the user. A client with
/// an invalid name is returned, but every request it makes is denied.
let connect (desktop: Desktop) (requester: string) : Client =
    let peer : Peer = { Name = requester; Connected = true; Waiting = false }
    { Service = desktop; Peer = peer }

/// Disconnect. Ends an undelivered request; issued documents are unaffected.
let close (client: Client) : unit =
    if client.Peer.Connected then
        client.Peer.Connected <- false
        for request in client.Service.Requests.ToArray() do
            if not request.Owner.Connected then
                Reply.revoke request.Responder
                settle client.Service request

let private admit (client: Client) : ScopeResult<unit> =
    if not client.Service.Running || not client.Peer.Connected then Err Closed
    elif client.Peer.Waiting || client.Service.Requests.Count >= maxRequests then Err QuotaExceeded
    else Ok ()

/// Handlers for a media type, in install order, frozen as they are now.
let private offersFor (desktop: Desktop) (wanted: Intent) (media: string) : Offer[] =
    let offers = ResizeArray<Offer>()
    for handler in desktop.Handlers do
        let mutable matches = false
        for hint in handler.MediaTypes do
            if hint = media then matches <- true
        if matches then
            let shown : Choice =
                { Application = handler.Label.Application
                  Profile = handler.Label.Profile
                  CanEdit = (wanted = Edit && handler.Label.CanEdit) }
            let offer : Offer = { Shown = shown; Target = handler }
            offers.Add offer
    offers.ToArray()

/// Ask the user to open a held document elsewhere. Edit needs a writable
/// document. The request is accepted even if nothing handles the media type, so
/// the result says nothing about installed applications.
let request (client: Client) (document: Document) (intent: Intent) (mediaType: string) : ScopeResult<Ticket> =
    let desktop = client.Service
    match admit client with
    | Err e -> Err e
    | Ok () ->
        if not (validLabel client.Peer.Name) then Err Denied
        elif not (validMediaType mediaType) then Err InvalidPath
        elif intent = Edit && documentRights document <> ReadWrite then Err Denied
        else
            let ceiling = if intent = Edit then ReadWrite else ReadOnly
            match delegateExact document (freshHolder desktop) ceiling with
            | Err e -> Err e
            | Ok pin ->
                // The source may have re-entered while it was delegating.
                match admit client with
                | Err e ->
                    closeDocument pin
                    Err e
                | Ok () ->
                    let (reply: Reply.Ticket<unit>), (responder: Reply.Responder<unit>) = Reply.pair ()
                    let token : Token = { Marked = false }
                    let asked : Request =
                        { Owner = client.Peer
                          Wanted = intent
                          Media = mediaType
                          Token = token
                          Responder = responder
                          Offers = offersFor desktop intent mediaType
                          Chosen = None
                          Source = Some document
                          Pin = Some pin
                          Delivered = None
                          Settled = false }
                    client.Peer.Waiting <- true
                    desktop.Requests.Add asked
                    let cancelRequest () : unit =
                        Reply.cancel reply
                        // Pending replies have no release callback of their own.
                        if not (Reply.live responder) then settle desktop asked
                    let ticket : Ticket =
                        { PollFn = (fun () -> pollRequest desktop asked reply)
                          CancelFn = cancelRequest
                          Mark = token }
                    Ok ticket

/// Pending may be retried. Any other outcome is delivered once. Polling an
/// approved request is what launches the handler.
let poll (ticket: Ticket) : Reply.Outcome<unit> = ticket.PollFn ()

let cancel (ticket: Ticket) : unit = ticket.CancelFn ()

// ---------------------------------------------------------------------------
// Trusted UI
// ---------------------------------------------------------------------------

let private findPrompt (desktop: Desktop) (wanted: Request -> bool) : Prompt option =
    let mutable found : Prompt option = None
    let mutable i = 0
    while found.IsNone && i < desktop.Requests.Count do
        let asked = desktop.Requests.[i]
        if Reply.pending asked.Responder && wanted asked then
            found <- Some { Screen = desktop; Asked = asked }
        i <- i + 1
    found

/// The oldest request still waiting for an answer.
let next (desktop: Desktop) : Prompt option = findPrompt desktop (fun (_: Request) -> true)

/// The prompt for one ticket, if it is waiting on this desktop. The mark is set
/// only during the scan, which calls no foreign code.
let promptFor (desktop: Desktop) (ticket: Ticket) : Prompt option =
    ticket.Mark.Marked <- true
    let found = findPrompt desktop (fun (r: Request) -> r.Token.Marked)
    ticket.Mark.Marked <- false
    found

let requester (prompt: Prompt) : string = prompt.Asked.Owner.Name

let intent (prompt: Prompt) : Intent = prompt.Asked.Wanted

let mediaType (prompt: Prompt) : string = prompt.Asked.Media

/// Labels to display, in the order `choose` indexes. Empty once the request ends.
let choices (prompt: Prompt) : Choice[] =
    prompt.Asked.Offers |> Array.map (fun (offer: Offer) -> offer.Shown)

/// Approve one offered handler. Choosing View on an Edit request attenuates it.
/// On Err the prompt is unchanged, and another choice may be made if it is still
/// waiting.
let choose (prompt: Prompt) (index: int) (approved: Intent) : ScopeResult<unit> =
    let desktop = prompt.Screen
    let asked = prompt.Asked
    if not (Reply.pending asked.Responder) then Err Closed
    elif index < 0 || index >= asked.Offers.Length then Err InvalidRange
    else
        let offer = asked.Offers.[index]
        // CanEdit is only ever offered for an Edit request on a writable source.
        if offer.Target.Launch.IsNone then Err Revoked
        elif approved = Edit && not offer.Shown.CanEdit then Err Denied
        else
            let rights = if approved = Edit then ReadWrite else ReadOnly
            let check () : ScopeResult<unit> = deliver desktop asked offer.Target rights
            let release () : unit = settle desktop asked
            if Reply.respond asked.Responder check release then
                asked.Chosen <- Some offer.Target
                Ok ()
            else Err Closed

/// Decline. Does nothing once the request has been answered.
let dismiss (prompt: Prompt) : unit =
    if Reply.pending prompt.Asked.Responder then
        Reply.dismiss prompt.Asked.Responder
        settle prompt.Screen prompt.Asked
