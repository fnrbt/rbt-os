// Powerbox conformance: what an app, a chooser and a source owner may rely on,
// in process and over real CapRpc connections.
// Run: dotnet fsi -d:HOST_TEST -d:CAPRPC_HOST --exec scripts/test_powerbox.fsx
#load "../lib/storage/VfsScope.fs"
#load "../lib/protocols/Powerbox.fs"
#load "../services/storage/PowerboxService.fs"
#load "../os/cap_rpc.fs"
#load "CapRpcPair.fs"
#load "../services/storage/PowerboxRpc.fs"

// Ok/Err below are ScopeResult. CapRpc and Powerbox stay qualified.
open VfsScope

let check label cond = if not cond then failwithf "FAIL [%s]" label
let unexpected label value = failwithf "FAIL [%s]: unexpected %A" label value

let ok label result =
    match result with
    | Ok value -> value
    | Err error -> failwithf "FAIL [%s]: %A" label error

let refused label result =
    match result with
    | Err _ -> ()
    | Ok _ -> failwithf "FAIL [%s]: was allowed" label

/// Only for errors the contract names.
let refusedWith label (expected: ScopeError) result =
    match result with
    | Err error when error = expected -> ()
    | Err error -> failwithf "FAIL [%s]: %A instead of %A" label error expected
    | Ok _ -> failwithf "FAIL [%s]: was allowed" label

let bytes (s: string) = System.Text.Encoding.ASCII.GetBytes s
let text (b: byte[]) = System.Text.Encoding.ASCII.GetString b

// ---------------------------------------------------------------- source owner

let quota = 1048576L
let entries = 64

let ownerOf provider = ok "owner grant" (issueRootGrant provider 1L "" ReadWrite quota entries)
let put owner path body = ok "owner write" (write owner path (bytes body))
let get owner path = text (ok "owner read" (read owner path))

let scopeWith files =
    let owner = ownerOf (createMemProvider ())
    for path, body in files do put owner path body
    owner

/// The grant a desktop receives. Revoking it leaves the owner's alone.
let share owner rights = ok "share" (narrow owner 2L "" rights quota entries)

// --------------------------------------------------------------- user and apps

/// One full round: the app asks, the user acts on the prompt, the app collects.
let ask client (next: unit -> PowerboxService.Prompt option) kind (act: PowerboxService.Prompt -> unit) =
    let ticket = ok "request" (Powerbox.request client kind)
    match Powerbox.poll ticket with
    | Powerbox.Pending -> ()
    | other -> unexpected "before a decision" other
    match next () with
    | None -> failwithf "FAIL [%A]: no prompt" kind
    | Some prompt ->
        check "prompt kind" (PowerboxService.kind prompt = kind)
        act prompt
    Powerbox.poll ticket

let pick path prompt = ok "choose" (PowerboxService.choose prompt 0 path false)

let pickReplacement path prompt =
    ok "preview" (PowerboxService.previewReplacement prompt 0 path)
    ok "approve replacement" (PowerboxService.choose prompt 0 path true)

/// A choice that must fail, whether or not it also ends the prompt.
let cannotPick label path replace prompt =
    refused label (PowerboxService.choose prompt 0 path replace)
    PowerboxService.dismiss prompt

let notGranted label outcome =
    match outcome with
    | Powerbox.Failed _ | Powerbox.Cancelled -> ()
    | other -> unexpected label other

let asFile = function Powerbox.Granted (Powerbox.SelectedFile f) -> f | o -> unexpected "file" o
let asBlob = function Powerbox.Granted (Powerbox.Imported b) -> b | o -> unexpected "blob" o
let asDocument = function Powerbox.Granted (Powerbox.SelectedDocument d) -> d | o -> unexpected "document" o
let asTarget = function Powerbox.Granted (Powerbox.SelectedTarget t) -> t | o -> unexpected "target" o
let asFolder = function Powerbox.Granted (Powerbox.SelectedFolder g) -> g | o -> unexpected "folder" o

let documentText doc =
    let size = ok "document size" (documentSize doc)
    text (ok "document read" (readDocument doc 0L (int size)))

let draftWith body draft =
    ok "draft write" (writeDraft draft 0L (bytes body))
    draft

/// A desktop over one source, with one connected app.
type Session = {
    Source: Grant
    Desktop: PowerboxService.Desktop
    App: Powerbox.Client
}

let sessionOn source : Session =
    let desktop = PowerboxService.create [| "Disk", source |]
    { Source = source; Desktop = desktop; App = PowerboxService.connect desktop "editor" }

let nextIn (s: Session) () = PowerboxService.next s.Desktop
let askIn (s: Session) kind act = ask s.App (nextIn s) kind act

/// Connect over CapRpc for the duration of `body`, which may hang up early.
let overWire service (body: CapRpc.Value -> (unit -> unit) -> unit) =
    let root, stop = CapRpcPair.openPair service
    try body root stop
    finally stop ()

let checkInterface name root =
    match CapRpc.describe root (-1) with
    | CapRpc.Text actual when actual = name -> ()
    | other -> unexpected ("interface " + name) other

// ----------------------------------------------- one app, two chooser hosts

/// Knows its client and how to yield. It cannot tell where the chooser runs.
module NotesApp =
    let private await turn ticket =
        match Powerbox.poll ticket with
        | Powerbox.Pending ->
            turn ()
            Powerbox.poll ticket
        | early -> early

    let private want client turn kind = ok "app request" (Powerbox.request client kind) |> await turn

    /// Edit the chosen note in place, then export the original text.
    let run (client: Powerbox.Client) (turn: unit -> unit) =
        let doc = asDocument (want client turn Powerbox.EditDocument)
        let original = documentText doc
        ok "app edit" (beginDraft doc) |> draftWith ("edited " + original) |> commitDraft |> ok "app commit"
        check "app sees its edit" (documentText doc = "edited " + original)
        closeDocument doc
        let target = asTarget (want client turn Powerbox.SaveAs)
        ok "app save" (beginSave target) |> draftWith original |> commitDraft |> ok "app export"

let notesUser label (host: PowerboxService.Host) () =
    match host.Next () with
    | None -> failwithf "FAIL [%s]: no prompt" label
    | Some prompt ->
        check "requester" (PowerboxService.requester prompt = "notes")
        check "sources" (PowerboxService.sources prompt = [| label |])
        match PowerboxService.kind prompt with
        | Powerbox.EditDocument ->
            let listed = ok "chooser list" (PowerboxService.list prompt 0 "")
            check "chooser listing" (listed |> Array.map (fun e -> e.Name) = [| "notes.txt" |])
            let caps = ok "capabilities" (PowerboxService.capabilities prompt 0 "notes.txt")
            check "editing offered" caps.EditDocument
            pick "notes.txt" prompt
        | Powerbox.SaveAs -> pick "copy.txt" prompt
        | other -> unexpected "app request kind" other

/// `client` is what the app holds: the host's own, or a relay of it.
let runNotes label (host: PowerboxService.Host) client =
    NotesApp.run client (notesUser label host)
    host.Close ()
    refused "request after host close" (Powerbox.request client Powerbox.OpenFile)

let sameAppAnyHost () =
    let near = scopeWith [ "notes.txt", "near" ]
    let far = scopeWith [ "notes.txt", "far" ]
    let runOn label (host: PowerboxService.Host) = runNotes label host host.Client

    let local = PowerboxService.create [| "Near", share near ReadWrite |]
    runOn "Near" (PowerboxService.localHost local "notes")
    check "local edit" (get near "notes.txt" = "edited near" && get near "copy.txt" = "near")
    check "other scope untouched" (get far "notes.txt" = "far")
    refusedWith "no stray export" NotFound (stat far "copy.txt")

    overWire (PowerboxRpc.hostService [| "Far", share far ReadWrite |] "notes") (fun root _ ->
        checkInterface "PowerboxHost/1" root
        runOn "Far" (ok "remote host" (PowerboxRpc.host root)))
    check "remote edit" (get far "notes.txt" = "edited far" && get far "copy.txt" = "far")
    check "first scope untouched" (get near "notes.txt" = "edited near" && get near "copy.txt" = "near")

// ------------------------------------------------------------ untrusted route

let appCannotApprove () =
    let s = sessionOn (share (scopeWith [ "notes.txt", "private" ]) ReadWrite)
    overWire (PowerboxRpc.service s.App) (fun root _ ->
        checkInterface "Powerbox/1" root
        let client = ok "wire client" (PowerboxRpc.client root)
        let ticket = ok "wire request" (Powerbox.request client Powerbox.OpenDocument)

        // Speak the protocol directly, naming a path, a role and an approval.
        let forgeries = [|
            CapRpc.Text "notes.txt"
            CapRpc.Tuple [| CapRpc.Word 0L; CapRpc.Text "notes.txt"; CapRpc.Bool true |]
            CapRpc.Record [|
                "role", CapRpc.Text "desktop"
                "requester", CapRpc.Text "desktop"
                "path", CapRpc.Text "notes.txt"
                "approve", CapRpc.Bool true
            |]
        |]
        for id in 2 .. 32 do // 0 and 1 are CapRpc's own describe and drop
            for forged in forgeries do
                match CapRpc.invoke root id forged with
                | CapRpc.Error _ -> ()
                | other -> unexpected (sprintf "forged call %d" id) other
        match Powerbox.poll ticket with
        | Powerbox.Pending -> ()
        | other -> unexpected "forgery settled a request" other

        // An app connection does not work as a chooser either.
        overWire (PowerboxRpc.service (PowerboxService.connect s.Desktop "impostor")) (fun appRoot _ ->
            match PowerboxRpc.host appRoot with
            | Err _ -> ()
            | Ok host -> check "impostor sees no prompt" (host.Next ()).IsNone)

        // Only the desktop's own prompt decides, under the desktop's label.
        match nextIn s () with
        | None -> failwith "FAIL [trusted prompt]: missing"
        | Some prompt ->
            check "label comes from the desktop" (PowerboxService.requester prompt = "editor")
            pick "notes.txt" prompt
        check "trusted approval" (documentText (asDocument (Powerbox.poll ticket)) = "private"))
    PowerboxService.shutdown s.Desktop

/// Two real connections: the desktop serves a trusted worker, which holds the Host
/// and serves only its Client to the untrusted app.
let relayedApp () =
    let relay source (body: PowerboxService.Host -> CapRpc.Value -> unit) =
        overWire (PowerboxRpc.hostService [| "Far", source |] "notes") (fun hostRoot _ ->
            let host = ok "worker host" (PowerboxRpc.host hostRoot)
            overWire (PowerboxRpc.service host.Client) (fun appRoot _ -> body host appRoot))
    let request client = ok "relayed request" (Powerbox.request client Powerbox.OpenDocument)
    let promptOf (host: PowerboxService.Host) =
        match host.Next () with
        | Some prompt -> prompt
        | None -> failwith "FAIL [relayed prompt]: missing"

    let owner = scopeWith [ "notes.txt", "far" ]
    relay (share owner ReadWrite) (fun host appRoot ->
        checkInterface "Powerbox/1" appRoot
        runNotes "Far" host (ok "app client" (PowerboxRpc.client appRoot)))
    check "relayed edit" (get owner "notes.txt" = "edited far" && get owner "copy.txt" = "far")

    // The attempt gives up its connection, so it gets one of its own.
    relay (share owner ReadWrite) (fun _ appRoot ->
        refusedWith "app route is no chooser" Unsupported (PowerboxRpc.host appRoot))

    relay (share owner ReadWrite) (fun host appRoot ->
        let client = ok "app client" (PowerboxRpc.client appRoot)
        for approved in [ false; true ] do
            // Asking for the next prompt retires the old one on the worker's side.
            // Without that, the desktop itself has to refuse it.
            for noticed in [ true; false ] do
                let withdrawn = request client
                let oldPrompt = promptOf host
                if approved then pick "notes.txt" oldPrompt
                Powerbox.cancel withdrawn
                if noticed then check "nothing to show after cancel" (host.Next ()).IsNone

                let ticket = request client
                refusedWith "replay across the relay" Closed (PowerboxService.choose oldPrompt 0 "notes.txt" false)
                match Powerbox.poll ticket with
                | Powerbox.Pending -> ()
                | other -> unexpected "old approval reached a later request" other
                pick "notes.txt" (promptOf host)
                check "later request served" (documentText (asDocument (Powerbox.poll ticket)) = "edited far"))

    let source = share owner ReadWrite
    relay source (fun host appRoot ->
        let ticket = request (ok "app client" (PowerboxRpc.client appRoot))
        pick "notes.txt" (promptOf host)
        revoke source
        match Powerbox.poll ticket with
        | Powerbox.Failed Revoked -> ()
        | other -> unexpected "relayed approval revoked before delivery" other)

// ----------------------------------------------------------- request lifetime

let staleRequests () =
    let s = sessionOn (share (scopeWith [ "notes.txt", "text" ]) ReadWrite)
    let requestPrompt () =
        let ticket = ok "request" (Powerbox.request s.App Powerbox.OpenDocument)
        match nextIn s () with
        | Some prompt -> (ticket, prompt)
        | None -> failwith "FAIL [prompt]: missing"

    let ticket, prompt = requestPrompt ()
    refused "second request while one is open" (Powerbox.request s.App Powerbox.OpenFile)
    Powerbox.cancel ticket
    refused "choose after cancel" (PowerboxService.choose prompt 0 "notes.txt" false)
    match Powerbox.poll ticket with
    | Powerbox.Cancelled -> ()
    | other -> unexpected "cancelled request" other

    // Cancelling after approval still withholds the selection.
    let ticket, prompt = requestPrompt ()
    pick "notes.txt" prompt
    Powerbox.cancel ticket
    notGranted "cancel after approval" (Powerbox.poll ticket)

    let ticket, oldPrompt = requestPrompt ()
    pick "notes.txt" oldPrompt
    asDocument (Powerbox.poll ticket) |> ignore
    notGranted "second delivery" (Powerbox.poll ticket)

    // A used prompt cannot answer the next request.
    let ticket, prompt = requestPrompt ()
    refused "replayed prompt" (PowerboxService.choose oldPrompt 0 "notes.txt" false)
    match Powerbox.poll ticket with
    | Powerbox.Pending -> ()
    | other -> unexpected "replay reached a new request" other
    PowerboxService.dismiss prompt
    match Powerbox.poll ticket with
    | Powerbox.Cancelled -> ()
    | other -> unexpected "dismissed request" other

    // The source may go away between approval and delivery.
    let ticket, prompt = requestPrompt ()
    pick "notes.txt" prompt
    revoke s.Source
    match Powerbox.poll ticket with
    | Powerbox.Failed _ -> ()
    | other -> unexpected "revoked before delivery" other
    PowerboxService.shutdown s.Desktop

let sameLabelClients () =
    let s = sessionOn (share (scopeWith [ "a.txt", "for a"; "b.txt", "for b" ]) ReadWrite)
    let a, b = s.App, PowerboxService.connect s.Desktop "editor"
    check "distinct connections" (Powerbox.holder a <> Powerbox.holder b)
    let request client = ok "request" (Powerbox.request client Powerbox.OpenDocument)
    let nextPrompt () =
        match nextIn s () with
        | Some prompt -> prompt
        | None -> failwith "FAIL [prompt]: missing"

    // The desktop offers the oldest request until it is answered.
    let ticketA = request a
    let ticketB = request b
    let stillPending label =
        match Powerbox.poll ticketB with
        | Powerbox.Pending -> ()
        | other -> unexpected label other
    let promptA = nextPrompt ()
    pick "a.txt" promptA
    stillPending "answer crossed clients"
    // The label matches the waiting request, but the prompt is spent.
    refusedWith "replay under the same label" Closed (PowerboxService.choose promptA 0 "b.txt" false)
    stillPending "replay crossed clients"
    let docA = asDocument (Powerbox.poll ticketA)
    pick "b.txt" (nextPrompt ())
    let docB = asDocument (Powerbox.poll ticketB)
    check "own documents" (documentText docA = "for a" && documentText docB = "for b")

    request a |> ignore
    let openPrompt = nextPrompt ()
    Powerbox.close a
    refused "closed client's document" (readDocument docA 0L 1)
    refused "closed client's prompt" (PowerboxService.choose openPrompt 0 "a.txt" false)
    refused "closed client's request" (Powerbox.request a Powerbox.OpenFile)
    check "same-label client unaffected" (documentText docB = "for b")
    PowerboxService.shutdown s.Desktop
    refused "document after shutdown" (readDocument docB 0L 1)

/// Closing the client and losing the connection must clean up alike.
let wireDisconnect () =
    let owner = scopeWith [ "notes.txt", "text" ]
    let disconnect label (hangUp: Powerbox.Client -> (unit -> unit) -> unit) =
        let s = sessionOn (share owner ReadWrite)
        overWire (PowerboxRpc.service s.App) (fun root stop ->
            let client = ok "wire client" (PowerboxRpc.client root)
            let doc = asDocument (ask client (nextIn s) Powerbox.OpenDocument (pick "notes.txt"))
            check "wire read" (documentText doc = "text")
            ok "open request" (Powerbox.request client Powerbox.OpenDocument) |> ignore
            let prompt = nextIn s ()
            check "open prompt" prompt.IsSome
            hangUp client stop
            refused (label + ": document") (readDocument doc 0L 1)
            refused (label + ": prompt") (PowerboxService.choose prompt.Value 0 "notes.txt" false)
            refused (label + ": served client") (Powerbox.request s.App Powerbox.OpenFile))
        PowerboxService.shutdown s.Desktop
    disconnect "close" (fun client _ -> Powerbox.close client)
    disconnect "lost connection" (fun _ stop -> stop ())
    check "owner unaffected" (get owner "notes.txt" = "text")

let replyLifecycle () =
    let releases = ref 0
    let release () = releases.Value <- releases.Value + 1
    let releasedOnce label =
        check label (releases.Value = 1)
        releases.Value <- 0

    let ticket, responder = Powerbox.Reply.pair ()
    check "starts pending" (Powerbox.Reply.pending responder && Powerbox.Reply.live responder)
    match Powerbox.Reply.poll ticket with
    | Powerbox.Reply.Pending -> ()
    | other -> unexpected "unanswered reply" other
    check "first answer" (Powerbox.Reply.respond responder (fun () -> Ok 7) release)
    check "answered but undelivered" (not (Powerbox.Reply.pending responder) && Powerbox.Reply.live responder)
    check "second answer is stale" (not (Powerbox.Reply.respond responder (fun () -> Ok 8) release))
    match Powerbox.Reply.poll ticket with
    | Powerbox.Reply.Granted 7 -> ()
    | other -> unexpected "delivery" other
    check "delivered reply is over" (not (Powerbox.Reply.live responder))
    match Powerbox.Reply.poll ticket with
    | Powerbox.Reply.Failed _ -> ()
    | other -> unexpected "second delivery" other
    Powerbox.Reply.cancel ticket
    check "a delivered value is not released" (releases.Value = 0)

    let approved check =
        let ticket, responder = Powerbox.Reply.pair ()
        if not (Powerbox.Reply.respond responder (check ticket) release) then failwith "FAIL [approve]"
        (ticket, responder)
    let grant _ () = Ok 1

    let ticket, responder = approved grant
    Powerbox.Reply.cancel ticket
    Powerbox.Reply.cancel ticket
    releasedOnce "cancel releases"
    match Powerbox.Reply.poll ticket with
    | Powerbox.Reply.Cancelled -> ()
    | other -> unexpected "cancelled reply" other
    check "cancelled reply is stale" (not (Powerbox.Reply.respond responder (fun () -> Ok 2) release))
    check "a rejected answer stays with its caller" (releases.Value = 0)

    let ticket, responder = approved grant
    Powerbox.Reply.revoke responder
    releasedOnce "revoke releases"
    match Powerbox.Reply.poll ticket with
    | Powerbox.Reply.Failed _ -> ()
    | other -> unexpected "revoked reply" other

    let ticket, _ = approved (fun _ () -> Err Revoked)
    match Powerbox.Reply.poll ticket with
    | Powerbox.Reply.Failed Revoked -> ()
    | other -> unexpected "failed delivery check" other
    releasedOnce "failed delivery releases"

    // The delivery check itself may withdraw the request.
    let ticket, _ = approved (fun ticket () -> Powerbox.Reply.cancel ticket; Ok 1)
    match Powerbox.Reply.poll ticket with
    | Powerbox.Reply.Cancelled -> ()
    | other -> unexpected "cancelled during delivery" other
    releasedOnce "interrupted delivery releases"

    let ticket, responder = Powerbox.Reply.pair ()
    Powerbox.Reply.fail responder NotFound
    match (Powerbox.Reply.poll ticket : Powerbox.Reply.Outcome<int>) with
    | Powerbox.Reply.Failed NotFound -> ()
    | other -> unexpected "failed reply" other

// -------------------------------------------------------------- source policy

let noFallbacks () =
    // Plain reads and writes work here, but no document operation is offered.
    let owner = ownerOf (withDocumentHooks noDocumentHooks (createMemProvider ()))
    put owner "notes.txt" "text"
    let s = sessionOn (share owner ReadWrite)
    let unsupported kind path =
        let outcome =
            askIn s kind (fun prompt ->
                let caps = ok "capabilities" (PowerboxService.capabilities prompt 0 "notes.txt")
                check "nothing offered" (caps = noDocumentCapabilities)
                refusedWith (sprintf "%A" kind) Unsupported (PowerboxService.choose prompt 0 path false))
        match outcome with
        | Powerbox.Failed Unsupported -> ()
        | other -> unexpected (sprintf "%A without support" kind) other
    for kind in [ Powerbox.OpenFile; Powerbox.Import; Powerbox.OpenDocument; Powerbox.EditDocument ] do
        unsupported kind "notes.txt"
    unsupported Powerbox.SaveAs "new.txt"
    refusedWith "nothing created" NotFound (stat owner "new.txt")
    PowerboxService.shutdown s.Desktop

    // A read-only source refuses edits instead of handing over a reader.
    let owner = scopeWith [ "notes.txt", "text" ]
    let s = sessionOn (share owner ReadOnly)
    askIn s Powerbox.EditDocument (cannotPick "edit read-only source" "notes.txt" false) |> notGranted "read-only edit"
    askIn s Powerbox.SaveAs (cannotPick "save to read-only source" "new.txt" false) |> notGranted "read-only save"
    PowerboxService.shutdown s.Desktop

    let owner = ownerOf (withFolderPolicy (fun _ -> false) (createMemProvider ()))
    ok "mkdir" (mkdir owner "project")
    let s = sessionOn (share owner ReadWrite)
    askIn s Powerbox.OpenFolder (cannotPick "folder against policy" "project" false) |> notGranted "folder policy"
    PowerboxService.shutdown s.Desktop

// -------------------------------------------------------------------- save as

let saveAsCreates () =
    let owner = scopeWith [ "report.txt", "old" ]
    let s = sessionOn (share owner ReadWrite)
    askIn s Powerbox.SaveAs (cannotPick "create over a file" "report.txt" false) |> notGranted "create over a file"
    check "existing file kept" (get owner "report.txt" = "old")

    let target = asTarget (askIn s Powerbox.SaveAs (pick "new.txt"))
    let draft = ok "begin save" (beginSave target) |> draftWith "mine"
    refusedWith "nothing visible before commit" NotFound (stat owner "new.txt")
    put owner "new.txt" "theirs"
    refusedWith "surprise file" Conflict (commitDraft draft)
    check "surprise file kept" (get owner "new.txt" = "theirs")
    refused "target is once only" (beginSave target)
    PowerboxService.shutdown s.Desktop

let saveAsReplaces () =
    let owner = scopeWith [ "report.txt", "old"; "other.txt", "other" ]
    let s = sessionOn (share owner ReadWrite)
    let saveAs act = askIn s Powerbox.SaveAs act

    saveAs (cannotPick "replace without preview" "report.txt" true) |> notGranted "replace without preview"
    saveAs (fun prompt ->
        ok "preview" (PowerboxService.previewReplacement prompt 0 "report.txt")
        cannotPick "preview of another file" "other.txt" true prompt)
    |> notGranted "preview of another file"

    // Approval covers the revision that was previewed; the commit enforces it.
    let target =
        asTarget (saveAs (fun prompt ->
            ok "preview" (PowerboxService.previewReplacement prompt 0 "report.txt")
            put owner "report.txt" "new" // same size
            ok "approve pinned target" (PowerboxService.choose prompt 0 "report.txt" true)))
    let draft = ok "begin save" (beginSave target) |> draftWith "lost"
    refusedWith "changed since preview" Conflict (commitDraft draft)
    check "refusals wrote nothing" (get owner "report.txt" = "new" && get owner "other.txt" = "other")

    // Permission to replace discloses nothing about what is replaced.
    let target = asTarget (saveAs (pickReplacement "report.txt"))
    let draft = ok "begin save" (beginSave target)
    check "draft starts empty" (ok "draft size" (draftSize draft) = 0L)
    match readDraft draft 0L 16 with
    | Err _ -> ()
    | Ok leaked -> check "draft hides the destination" (leaked.Length = 0)
    draft |> draftWith "mine" |> ignore
    check "staged only" (get owner "report.txt" = "new")
    ok "replace" (commitDraft draft)
    check "replaced" (get owner "report.txt" = "mine")

    let target = asTarget (saveAs (pickReplacement "report.txt"))
    let draft = ok "begin save" (beginSave target) |> draftWith "lost"
    put owner "report.txt" "kept"
    refusedWith "changed since approval" Conflict (commitDraft draft)
    check "newer content kept" (get owner "report.txt" = "kept")

    let target = asTarget (saveAs (pickReplacement "report.txt"))
    let draft = ok "begin save" (beginSave target) |> draftWith "lost"
    revoke s.Source
    refused "commit after revocation" (commitDraft draft)
    check "revoked save wrote nothing" (get owner "report.txt" = "kept")
    PowerboxService.shutdown s.Desktop

// ------------------------------------------------------------ issued objects

let folderIsNarrow () =
    let owner = scopeWith [ "secret.txt", "secret" ]
    ok "mkdir" (mkdir owner "project")
    put owner "project/a.txt" "inside"
    let s = sessionOn (share owner ReadWrite)
    let folder = asFolder (askIn s Powerbox.OpenFolder (pick "project"))
    check "read-only" (grantRights folder = ReadOnly)
    check "only its own entries" (ok "list" (list folder "") |> Array.map (fun e -> e.Name) = [| "a.txt" |])
    check "folder read" (text (ok "folder read" (read folder "a.txt")) = "inside")
    refused "folder write" (write folder "a.txt" (bytes "changed"))
    refused "folder create" (write folder "b.txt" (bytes "new"))
    refusedWith "folder escape" InvalidPath (read folder "../secret.txt")
    refusedWith "folder escalation" Denied (narrow folder 9L "" ReadWrite 0L 0)
    Powerbox.close s.App
    check "folder ends with its client" (not (isLive folder))
    PowerboxService.shutdown s.Desktop

let liveFileAndImport () =
    let owner = scopeWith [ "notes.txt", "first draft" ]
    let s = sessionOn (share owner ReadWrite)
    let file = asFile (askIn s Powerbox.OpenFile (pick "notes.txt"))
    let blob = asBlob (askIn s Powerbox.Import (pick "notes.txt"))
    let live () = text (ok "live read" (readOpenFile file 0L (int (ok "live size" (openFileSize file)))))
    let imported () = text (ok "blob read" (readBlob blob 0L (int (ok "blob size" (blobSize blob)))))
    check "same start" (live () = "first draft" && imported () = "first draft")
    check "in-place edit" (ok "edit" (writeRange owner "notes.txt" 0L (bytes "final")) = 5)
    check "file is live" (live () = "final draft")
    check "import is fixed" (imported () = "first draft")
    closeOpenFile file
    refused "closed file" (readOpenFile file 0L 1)
    check "import is independent" (imported () = "first draft")
    closeBlob blob
    refused "closed import" (readBlob blob 0L 1)
    PowerboxService.shutdown s.Desktop

/// A folder, an import and a live file over the wire, with reads that need several chunks.
let transferredObjects () =
    let chunk = 65536 // PowerboxRpc's limit per call
    // The period does not divide a chunk, so a repeated or misplaced chunk shows.
    let original = Array.init (2 * chunk + 123) (fun i -> byte (i % 251))
    let path = "projects/chosen/data.bin"
    let owner = scopeWith []
    for dir in [ "projects"; "projects/chosen"; "projects/chosen-too" ] do ok "mkdir" (mkdir owner dir)
    ok "owner write" (write owner path original)
    put owner "projects/secret.txt" "secret"
    put owner "projects/chosen-too/other.txt" "other"
    let source = share owner ReadWrite
    overWire (PowerboxRpc.hostService [| "Far", source |] "editor") (fun root _ ->
        let host = ok "remote host" (PowerboxRpc.host root)
        let choose kind path = ask host.Client host.Next kind (pick path)
        let folder = asFolder (choose Powerbox.OpenFolder "projects/chosen")
        let blob = asBlob (choose Powerbox.Import path)
        let file = asFile (choose Powerbox.OpenFile path)
        let readers = [
            "folder", readRange folder "data.bin"
            "import", readBlob blob
            "live file", readOpenFile file
        ]
        let sees label (expected: byte[]) readAt =
            // Whole, across a boundary from an odd offset, and past the end.
            for offset, length in [ 0, expected.Length; chunk - 7, chunk + 14; chunk + 1, 4 * chunk ] do
                let window = Array.sub expected offset (min length (expected.Length - offset))
                check (sprintf "%s at %d" label offset) (ok label (readAt (int64 offset) length) = window)
        for label, readAt in readers do sees label original readAt

        // Changed in place on both sides of the first boundary.
        let patch = Array.create 12 255uy
        check "in-place change" (ok "change" (writeRange owner path (int64 (chunk - 6)) patch) = patch.Length)
        let changed = Array.copy original
        Array.blit patch 0 changed (chunk - 6) patch.Length
        for label, readAt in readers do
            sees (label + " after change") (if label = "import" then original else changed) readAt

        check "remote folder rights" (grantRights folder = ReadOnly)
        check "remote folder listing" (ok "list" (list folder "") |> Array.map (fun e -> e.Name) = [| "data.bin" |])
        // Well-formed names, so it is the service that has to resolve them in the folder.
        for sibling in [ "secret.txt"; "projects/secret.txt"; "chosen-too/other.txt"; path ] do
            refusedWith ("sibling " + sibling) NotFound (read folder sibling)
        refusedWith "remote folder escape" InvalidPath (read folder "../secret.txt")
        refusedWith "remote folder write" Denied (write folder "data.bin" patch)
        refusedWith "remote folder create" Denied (write folder "new.txt" patch)

        revoke source
        for label, readAt in readers do refusedWith (label + " after revocation") Revoked (readAt 0L 1)
        refusedWith "live size after revocation" Revoked (openFileSize file)
        refusedWith "import size after revocation" Revoked (blobSize blob)
        refusedWith "list after revocation" Revoked (list folder "")
        check "owner keeps the file" (ok "owner read" (read owner path) = changed))

let failedPreviewClears () =
    let owner = scopeWith [ "report.txt", "old" ]
    let desktop = PowerboxService.create [| "Disk", share owner ReadWrite |]
    // Local, because the wire client refuses a negative index before the service sees it.
    let host = PowerboxService.localHost desktop "editor"
    let outcome =
        ask host.Client host.Next Powerbox.SaveAs (fun prompt ->
            ok "preview" (PowerboxService.previewReplacement prompt 0 "report.txt")
            refusedWith "preview of no source" NotFound (PowerboxService.previewReplacement prompt (-1) "report.txt")
            refusedWith "approve a cleared preview" Denied (PowerboxService.choose prompt 0 "report.txt" true))
    match outcome with
    | Powerbox.Failed Denied -> ()
    | other -> unexpected "cleared preview" other
    check "file unchanged" (get owner "report.txt" = "old")
    PowerboxService.shutdown desktop

let documentRevisions () =
    let owner = scopeWith [ "notes.txt", "version 1" ]
    let s = sessionOn (share owner ReadWrite)
    let reader = asDocument (askIn s Powerbox.OpenDocument (pick "notes.txt"))
    check "OpenDocument only reads" (documentRights reader = ReadOnly)
    refused "reader edit" (beginDraft reader)

    let doc = asDocument (askIn s Powerbox.EditDocument (pick "notes.txt"))
    let frozen = ok "delegate" (delegateDocument doc 7L ReadOnly)
    let first = ok "first draft" (beginDraft doc)
    let second = ok "second draft" (beginDraft doc) |> draftWith "version X"
    check "draft starts from the document" (text (ok "draft read" (readDraft first 0L 9)) = "version 1")
    first |> draftWith "version 2" |> ignore
    check "draft is private" (get owner "notes.txt" = "version 1")
    ok "commit" (commitDraft first)
    check "commit published" (get owner "notes.txt" = "version 2")
    check "committing document advances" (documentText doc = "version 2")
    refusedWith "other document" Changed (readDocument reader 0L 9)
    refusedWith "earlier delegate" Changed (readDocument frozen 0L 9)
    refusedWith "earlier draft" Conflict (commitDraft second)

    let late = ok "late draft" (beginDraft doc) |> draftWith "version Y"
    put owner "notes.txt" "version 3" // same size
    refusedWith "document after outside edit" Changed (readDocument doc 0L 9)
    refusedWith "draft after outside edit" Conflict (commitDraft late)
    check "outside edit kept" (get owner "notes.txt" = "version 3")
    PowerboxService.shutdown s.Desktop

/// Delegates only lose rights, for in-process documents and wire proxies alike.
let delegateRights () =
    let exercise client next =
        let doc = asDocument (ask client next Powerbox.EditDocument (pick "notes.txt"))
        check "editor rights" (documentRights doc = ReadWrite)
        let reader = ok "delegate reader" (delegateDocument doc 77L ReadOnly)
        check "delegate identity" (documentHolder reader = 77L && documentRights reader = ReadOnly)
        check "delegate reads" (documentText reader = "text")
        refused "delegate edit" (beginDraft reader)
        refused "delegate escalation" (delegateDocument reader 78L ReadWrite)
        closeDocument reader
        refused "closed delegate" (readDocument reader 0L 1)
        ok "editor still edits" (beginDraft doc) |> draftWith "done" |> commitDraft |> ok "editor commit"

    let owner = scopeWith [ "notes.txt", "text" ]
    let s = sessionOn (share owner ReadWrite)
    exercise s.App (nextIn s)
    check "local commit" (get owner "notes.txt" = "done")
    PowerboxService.shutdown s.Desktop

    let owner = scopeWith [ "notes.txt", "text" ]
    let s = sessionOn (share owner ReadWrite)
    overWire (PowerboxRpc.service s.App) (fun root _ ->
        exercise (ok "wire client" (PowerboxRpc.client root)) (nextIn s))
    check "wire commit" (get owner "notes.txt" = "done")
    PowerboxService.shutdown s.Desktop

/// Successive delegates of one remote document are separate capabilities.
let successiveDelegates () =
    let owner = scopeWith [ "notes.txt", "text" ]
    let s = sessionOn (share owner ReadWrite)
    overWire (PowerboxRpc.service s.App) (fun root _ ->
        let client = ok "wire client" (PowerboxRpc.client root)
        let doc = asDocument (ask client (nextIn s) Powerbox.EditDocument (pick "notes.txt"))
        let reader = ok "first delegate" (delegateDocument doc 77L ReadOnly)
        let writer = ok "second delegate" (delegateDocument doc 88L ReadWrite)
        let identity d = (documentHolder d, documentRights d)
        check "reader identity" (identity reader = (77L, ReadOnly))
        check "writer identity" (identity writer = (88L, ReadWrite))
        check "original identity" (identity doc = (Powerbox.holder client, ReadWrite))
        refused "reader edit beside a writer" (beginDraft reader)
        refused "reader escalation beside a writer" (delegateDocument reader 88L ReadWrite)
        closeDocument reader
        refused "closed reader" (readDocument reader 0L 1)
        ok "writer draft" (beginDraft writer) |> draftWith "done" |> commitDraft |> ok "writer commit"
        check "writer commit published" (get owner "notes.txt" = "done")
        closeDocument doc
        refused "delegate outlives its origin" (readDocument writer 0L 1))
    PowerboxService.shutdown s.Desktop

// -------------------------------------------------------------- trusted worker

/// pickerLoop over a real host. A request and a window event are always both
/// ready, so only the loop's stated preference decides which is taken.
type Chooser = {
    Ready: unit -> bool
    Finish: unit -> unit
    Shown: PowerboxService.Prompt option ref
    History: ResizeArray<string>
    /// Since the last Ready.
    Waits: int ref
    /// Over the whole run.
    Inputs: int ref
    /// What the window does with an event; false means it failed.
    Act: (PowerboxService.Prompt -> bool) ref
    /// What the app's side of the connection reports.
    Peer: PowerboxService.Input ref
}

let idle (_: PowerboxService.Prompt) = true
let picking path prompt =
    pick path prompt
    true

let chooserOn (host: PowerboxService.Host) : Chooser =
    let shown : PowerboxService.Prompt option ref = ref None
    let history = ResizeArray<string>()
    let waits, inputs = ref 0, ref 0
    let act = ref idle
    let peer = ref PowerboxService.RpcReady
    let show prompt =
        check "one prompt on screen" shown.Value.IsNone
        shown.Value <- Some prompt
        history.Add "show"
    let hide () =
        check "hide only what is shown" shown.Value.IsSome
        shown.Value <- None
        history.Add "hide"
    let handle code =
        check "window event unchanged" (code = 42)
        inputs.Value <- inputs.Value + 1
        match shown.Value with
        | Some prompt -> act.Value prompt
        | None -> failwith "FAIL [window event]: nothing on screen"
    let wait preferRpc =
        waits.Value <- waits.Value + 1
        check "bounded waits per request" (waits.Value <= 2)
        if preferRpc then peer.Value else PowerboxService.UserInput 42
    let beforeReceive, finish = PowerboxService.pickerLoop host show hide handle wait
    let ready () =
        waits.Value <- 0
        beforeReceive ()
    { Ready = ready; Finish = finish; Shown = shown; History = history
      Waits = waits; Inputs = inputs; Act = act; Peer = peer }

/// Serve one app request, as the worker's receive loop does.
let dispatch chooser (work: unit -> 'T) : 'T =
    check "still serving" (chooser.Ready ())
    work ()

let onScreen chooser =
    match chooser.Shown.Value with
    | Some prompt -> prompt
    | None -> failwith "FAIL [chooser]: nothing on screen"

let history chooser = String.concat " " chooser.History

let fairChooser () =
    let s = sessionOn (share (scopeWith [ "notes.txt", "text" ]) ReadWrite)
    let host = PowerboxService.localHost s.Desktop "notes"
    let c = chooserOn host
    let request () = ok "request" (Powerbox.request host.Client Powerbox.OpenDocument)
    let stale label prompt = refused label (PowerboxService.choose prompt 0 "notes.txt" false)

    let ticket = dispatch c request
    check "no prompt, no wait" (c.Waits.Value = 0 && c.History.Count = 0)
    for turn in 1 .. 5 do
        match dispatch c (fun () -> Powerbox.poll ticket) with
        | Powerbox.Pending -> ()
        | other -> unexpected "poll under input flood" other
        check "polling leaves the window its turn" (c.Inputs.Value = turn)
    check "shown once" (history c = "show")

    let withdrawn = onScreen c
    dispatch c (fun () -> Powerbox.cancel ticket)
    check "serving after cancel" (c.Ready ())
    check "withdrawal hides without an event" (c.Waits.Value = 0 && history c = "show hide")
    stale "withdrawn prompt" withdrawn

    // Replaced between two receives: the old prompt must not stay on screen.
    let ticket = dispatch c request
    let ticket = dispatch c (fun () -> Powerbox.cancel ticket; request ())
    let replaced = onScreen c
    let answer prompt =
        stale "replaced prompt" replaced
        picking "notes.txt" prompt
    c.Act.Value <- answer
    let outcome =
        dispatch c (fun () ->
            check "answer hides before the next request" (history c = "show hide show hide show hide")
            check "answer ends the wait" (c.Waits.Value = 1)
            Powerbox.poll ticket)
    check "approved document" (documentText (asDocument outcome) = "text")
    c.Finish ()
    PowerboxService.shutdown s.Desktop

/// However serving ends, the window goes and nothing issued or approved survives.
let chooserEndings () =
    let ending label (stop: Chooser -> unit) =
        let s = sessionOn (share (scopeWith [ "notes.txt", "text" ]) ReadWrite)
        let host = PowerboxService.localHost s.Desktop "notes"
        let c = chooserOn host
        let request () = ok "request" (Powerbox.request host.Client Powerbox.OpenDocument)
        let ticket = dispatch c request
        c.Act.Value <- picking "notes.txt"
        let doc = asDocument (dispatch c (fun () -> Powerbox.poll ticket))
        check (label + ": delivered") (documentText doc = "text")

        c.Act.Value <- idle
        let ticket = dispatch c request
        dispatch c (fun () -> Powerbox.poll ticket) |> ignore
        let prompt = onScreen c
        stop c
        let hiddenOnce () = history c = "show hide show hide"
        check (label + ": hidden") (hiddenOnce ())
        c.Finish ()
        check (label + ": finish repeats safely") (hiddenOnce ())
        check (label + ": stopped") (not (c.Ready ()) && c.Waits.Value = 0)
        refused (label + ": prompt") (PowerboxService.choose prompt 0 "notes.txt" false)
        notGranted (label + ": open request") (Powerbox.poll ticket)
        refused (label + ": delivered document") (readDocument doc 0L 1)
        refused (label + ": new request") (Powerbox.request host.Client Powerbox.OpenFile)
        let other = asDocument (askIn s Powerbox.OpenDocument (pick "notes.txt"))
        check (label + ": other connection") (documentText other = "text")
        PowerboxService.shutdown s.Desktop

    let stops label c = check label (not (c.Ready ()))
    ending "finish" (fun c -> c.Finish ())
    ending "peer closed under input flood" (fun c ->
        c.Peer.Value <- PowerboxService.PeerClosed
        stops "peer close noticed" c)
    ending "window failed while approving" (fun c ->
        c.Act.Value <- (fun prompt -> not (picking "notes.txt" prompt))
        stops "window failure noticed" c)
    ending "approved but never collected" (fun c ->
        c.Act.Value <- picking "notes.txt"
        check "approval keeps serving" (c.Ready ())
        c.Finish ())

let siblingHosts () =
    let source = share (scopeWith [ "a.txt", "for a"; "b.txt", "for b" ]) ReadWrite
    let desktop = PowerboxService.create [| "Disk", source |]
    let a = PowerboxService.localHost desktop "editor"
    let b = PowerboxService.localHost desktop "editor"
    let promptOf label (host: PowerboxService.Host) kind =
        match host.Next () with
        | Some prompt ->
            check label (PowerboxService.kind prompt = kind)
            prompt
        | None -> failwithf "FAIL [%s]: no prompt" label

    // The older request is the sibling's, so taking the desktop's next would cross.
    let ticketB = ok "request b" (Powerbox.request b.Client Powerbox.Import)
    check "sibling's prompt is not offered" (a.Next ()).IsNone
    let chooserA = chooserOn a
    check "sibling's prompt is not shown" (chooserA.Ready () && chooserA.History.Count = 0)
    let ticketA = ok "request a" (Powerbox.request a.Client Powerbox.OpenDocument)
    pick "a.txt" (promptOf "own prompt a" a Powerbox.OpenDocument)
    match Powerbox.poll ticketB with
    | Powerbox.Pending -> ()
    | other -> unexpected "answer crossed hosts" other
    let docA = asDocument (Powerbox.poll ticketA)
    check "own document" (documentText docA = "for a")

    ok "open request a" (Powerbox.request a.Client Powerbox.OpenFile) |> ignore
    a.Close ()
    check "closed host has no prompt" (a.Next ()).IsNone
    refused "closed host's document" (readDocument docA 0L 1)
    pick "b.txt" (promptOf "own prompt b" b Powerbox.Import)
    let blob = asBlob (Powerbox.poll ticketB)
    check "sibling still served" (text (ok "blob read" (readBlob blob 0L 5)) = "for b")
    PowerboxService.shutdown desktop

let liveFileQuota () =
    let s = sessionOn (share (scopeWith [ "notes.txt", "text" ]) ReadOnly)
    let openOne client = asFile (ask client (nextIn s) Powerbox.OpenFile (pick "notes.txt"))
    let full label =
        match askIn s Powerbox.OpenFile (cannotPick label "notes.txt" false) with
        | Powerbox.Failed QuotaExceeded -> ()
        | other -> unexpected label other
    let files = Array.init 64 (fun _ -> openOne s.App)
    full "65th live file"
    openOne (PowerboxService.connect s.Desktop "editor") |> ignore // counted per connection

    closeOpenFile files.[0]
    closeOpenFile files.[0]
    openOne s.App |> ignore
    full "a repeated close frees one place"

    // An approved file that is never collected gives its place back.
    closeOpenFile files.[1]
    let ticket = ok "request" (Powerbox.request s.App Powerbox.OpenFile)
    match nextIn s () with
    | Some prompt -> pick "notes.txt" prompt
    | None -> failwith "FAIL [quota prompt]: missing"
    Powerbox.cancel ticket
    openOne s.App |> ignore
    full "cancelled approval frees one place"
    check "other files stay open" (text (ok "live read" (readOpenFile files.[63] 0L 4)) = "text")
    PowerboxService.shutdown s.Desktop

let run name test =
    test ()
    printfn "ok  %s" name

run "reply lifecycle" replyLifecycle
run "same app, local and remote chooser" sameAppAnyHost
run "app cannot approve" appCannotApprove
run "app behind a trusted worker" relayedApp
run "stale requests" staleRequests
run "same-label clients" sameLabelClients
run "wire disconnect" wireDisconnect
run "no fallbacks" noFallbacks
run "save as: create" saveAsCreates
run "save as: replace" saveAsReplaces
run "folder" folderIsNarrow
run "live file and import" liveFileAndImport
run "transferred folder, import and live file" transferredObjects
run "failed preview clears the last" failedPreviewClears
run "document revisions" documentRevisions
run "delegate rights" delegateRights
run "successive remote delegates" successiveDelegates
run "fair chooser" fairChooser
run "chooser endings" chooserEndings
run "sibling hosts" siblingHosts
run "live file quota" liveFileQuota
printfn "Powerbox: PASS"
