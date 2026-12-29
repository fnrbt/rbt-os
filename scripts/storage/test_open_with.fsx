#load "../../lib/storage/VfsScope.fs"
#load "../../lib/protocols/Powerbox.fs"
#load "../../services/storage/PowerboxService.fs"
#load "../../user/packages/OpenWith.fs"
open System
open System.Text
open VfsScope

// Open With over real powerbox selections and the real memory provider. Receivers
// only keep the documents they are given; every check then uses those documents.
let mutable checks = 0
let mutable failures = 0
let equal what (want: 'a) (got: 'a) =
    checks <- checks + 1
    if got <> want then failwithf "%s: expected %A, got %A" what want got
let ok what (result: ScopeResult<'a>) : 'a =
    match result with
    | Ok value -> value
    | Err e -> failwithf "%s: unexpected %A" what e
/// The call must fail; which error it reports is not part of the contract.
let refused what (result: ScopeResult<'a>) =
    checks <- checks + 1
    match result with
    | Err _ -> ()
    | Ok _ -> failwithf "%s: expected a refusal" what
let test name (body: unit -> unit) =
    try body ()
    with e ->
        failures <- failures + 1
        eprintfn "FAIL: %s: %s" name e.Message

// Files and documents
let bytes (s: string) = Encoding.ASCII.GetBytes s
let text (data: byte[]) = Encoding.ASCII.GetString data
let rootOn provider holder =
    ok "root grant" (issueRootGrant provider holder "" ReadWrite (1L <<< 40) 100)
let put files path s = ok ("write " + path) (write files path (bytes s))
let filesWith path s =
    let files = rootOn (createMemProvider ()) 1L
    put files path s
    files
let same what want files path = equal what want (text (ok what (read files path)))
let reads what want doc = equal what want (text (ok what (readDocument doc 0L 100)))
let dead what doc = refused what (readDocument doc 0L 100)
let stage doc s =
    let draft = ok "begin draft" (beginDraft doc)
    ok "write draft" (writeDraft draft 0L (bytes s))
    draft

/// Pick a file in the production powerbox, then share it as the desktop host does.
let pick files kind path : Powerbox.Client * Document =
    let desktop = PowerboxService.create [| ("Files", files) |]
    let client = PowerboxService.connect desktop "Mail"
    let ticket = ok "powerbox request" (Powerbox.request client kind)
    match PowerboxService.next desktop with
    | None -> failwith "powerbox has no prompt"
    | Some prompt -> ok "powerbox choose" (PowerboxService.choose prompt 0 path false)
    match Powerbox.poll ticket with
    | Powerbox.Granted (Powerbox.SelectedDocument doc) -> (client, OpenWith.share doc)
    | _ -> failwith "powerbox did not deliver a document"

// Receivers and requests
let choice app canEdit : OpenWith.Choice =
    { Application = app; Profile = "work"; CanEdit = canEdit }
let keepIn (got: ResizeArray<Document>) (doc: Document) : ScopeResult<unit> =
    got.Add doc
    Ok ()
let install desktop app canEdit got =
    ok ("install " + app) (OpenWith.install desktop (choice app canEdit) [| "text/plain" |] (keepIn got))
/// A desktop with one editor, and what that editor has received.
let withNotes () =
    let desktop = OpenWith.create ()
    let got = ResizeArray<Document>()
    let handler = install desktop "Notes" true got
    (desktop, handler, got)
let only what (got: ResizeArray<Document>) : Document =
    equal (what + ": deliveries") 1 got.Count
    got.[0]

let start client doc intent = ok "request" (OpenWith.request client doc intent "text/plain")
let promptOf desktop ticket =
    match OpenWith.promptFor desktop ticket with
    | Some prompt -> prompt
    | None -> failwith "request has no prompt"
let indexOf prompt app =
    OpenWith.choices prompt |> Array.findIndex (fun (c: OpenWith.Choice) -> c.Application = app)
let approve desktop ticket app intent =
    let prompt = promptOf desktop ticket
    ok "choose" (OpenWith.choose prompt (indexOf prompt app) intent)
let granted what ticket =
    checks <- checks + 1
    match OpenWith.poll ticket with
    | Powerbox.Reply.Granted () -> ()
    | Powerbox.Reply.Failed e -> failwithf "%s: failed with %A" what e
    | Powerbox.Reply.Pending -> failwithf "%s: still pending" what
    | Powerbox.Reply.Cancelled -> failwithf "%s: cancelled" what
let notGranted what ticket =
    checks <- checks + 1
    match OpenWith.poll ticket with
    | Powerbox.Reply.Granted () -> failwithf "%s: was granted" what
    | _ -> ()
let undelivered what ticket (got: ResizeArray<Document>) =
    notGranted what ticket
    equal (what + ": deliveries") 0 got.Count
let send desktop client doc app intent =
    let ticket = start client doc intent
    approve desktop ticket app intent
    granted ("open in " + app) ticket

test "separate desktops with the same labels" (fun () ->
    let outer, _, outerGot = withNotes ()
    let inner, _, innerGot = withNotes ()
    let siblingGot = ResizeArray<Document>()
    install inner "Sketch" true siblingGot |> ignore
    let _, outerDoc = pick (filesWith "f" "outer") Powerbox.OpenDocument "f"
    let _, innerDoc = pick (filesWith "f" "inner") Powerbox.OpenDocument "f"
    let innerTicket = start (OpenWith.connect inner "Mail") innerDoc OpenWith.View
    equal "outer sees no inner request" true (Option.isNone (OpenWith.next outer))
    let outerTicket = start (OpenWith.connect outer "Mail") outerDoc OpenWith.View
    equal "outer cannot look up inner ticket" true (Option.isNone (OpenWith.promptFor outer innerTicket))
    equal "inner cannot look up outer ticket" true (Option.isNone (OpenWith.promptFor inner outerTicket))
    equal "requester shown" "Mail" (OpenWith.requester (promptOf inner innerTicket))
    approve inner innerTicket "Notes" OpenWith.View
    granted "inner" innerTicket
    reads "inner receiver" "inner" (only "inner" innerGot)
    equal "outer app got nothing" 0 outerGot.Count
    approve outer outerTicket "Notes" OpenWith.View
    granted "outer" outerTicket
    reads "outer receiver" "outer" (only "outer" outerGot)
    equal "inner app got nothing more" 1 innerGot.Count
    equal "unselected sibling got nothing" 0 siblingGot.Count)

test "view follows the object and stays read-only" (fun () ->
    let files = filesWith "report" "object"
    let _, source = pick files Powerbox.EditDocument "report"
    let desktop, _, got = withNotes ()
    send desktop (OpenWith.connect desktop "Mail") source "Notes" OpenWith.View
    let doc = only "view" got
    ok "rename" (rename files "report" "moved")
    put files "report" "decoy"
    reads "same object after rename" "object" doc
    equal "attenuated rights" ReadOnly (documentRights doc)
    refused "edit through a view" (beginDraft doc)
    refused "regain edit by delegation" (delegateDocument doc 9L ReadWrite)
    reads "source still editable" "object" source
    abortDraft (ok "source draft" (beginDraft source)))

test "edit commits to the same object" (fun () ->
    let files = filesWith "report" "object"
    put files "sibling" "sibling"
    let _, source = pick files Powerbox.EditDocument "report"
    let desktop, _, got = withNotes ()
    send desktop (OpenWith.connect desktop "Mail") source "Notes" OpenWith.Edit
    let draft = stage (only "edit" got) "EDITED"
    ok "rename" (rename files "report" "moved")
    put files "report" "decoy"
    ok "commit" (commitDraft draft)
    same "object edited" "EDITED" files "moved"
    same "decoy untouched" "decoy" files "report"
    same "sibling untouched" "sibling" files "sibling")

test "edit needs source, request, handler and user" (fun () ->
    for what, kind, canEdit, wanted in
        [ "read-only source", Powerbox.OpenDocument, true, OpenWith.Edit
          "view request", Powerbox.EditDocument, true, OpenWith.View
          "view-only handler", Powerbox.EditDocument, false, OpenWith.Edit ] do
        let _, source = pick (filesWith "f" "keep") kind "f"
        let desktop = OpenWith.create ()
        let got = ResizeArray<Document>()
        install desktop "Viewer" canEdit got |> ignore
        // The broker may refuse the request, hide the handler, or refuse the choice.
        match OpenWith.request (OpenWith.connect desktop "Mail") source wanted "text/plain" with
        | Err _ -> equal what 0 got.Count
        | Ok ticket ->
            let prompt = promptOf desktop ticket
            for i in 0 .. (OpenWith.choices prompt).Length - 1 do
                refused what (OpenWith.choose prompt i OpenWith.Edit)
            undelivered what ticket got
    // The user may grant less than was asked for.
    let _, source = pick (filesWith "f" "keep") Powerbox.EditDocument "f"
    let desktop, _, got = withNotes ()
    let ticket = start (OpenWith.connect desktop "Mail") source OpenWith.Edit
    approve desktop ticket "Notes" OpenWith.View
    granted "downgraded" ticket
    refused "downgraded to view" (beginDraft (only "downgraded" got)))

test "source cannot widen an approved view" (fun () ->
    let files = filesWith "f" "data"
    let _, original = pick files Powerbox.EditDocument "f"
    let wide = ResizeArray<Document>()
    let forward (doc: Document) (delegateTo: int64 -> Rights -> ScopeResult<Document>) : Document =
        proxyDocument (documentHolder doc) (documentRights doc) (fun () -> documentSize doc)
            (readDocument doc) (fun () -> beginDraft doc) delegateTo (fun () -> closeDocument doc)
    // Derived from the original, so closing the pin alone would not end it.
    let widen (holder: int64) (_: Rights) : ScopeResult<Document> =
        let doc = ok "wide delegate" (delegateDocument original holder ReadWrite)
        wide.Add doc
        Ok doc
    // The pin is honest; only the pin's own delegation ignores the rights asked for.
    let source =
        forward original (fun holder rights ->
            Ok (forward (ok "pin" (delegateDocument original holder rights)) widen))
    let desktop, _, got = withNotes ()
    let ticket = start (OpenWith.connect desktop "Mail") source OpenWith.Edit
    approve desktop ticket "Notes" OpenWith.View
    undelivered "widened view" ticket got
    equal "second delegation reached" 1 wide.Count
    equal "delegate really was wide" ReadWrite (documentRights wide.[0])
    dead "retained wide delegate" wide.[0]
    refused "edit through wide delegate" (beginDraft wide.[0])
    reads "source still readable" "data" source
    ok "source still editable" (commitDraft (stage source "mine"))
    same "source commit published" "mine" files "f")

test "receiver outlives the sender but not its authority" (fun () ->
    for what, endAuthority in
        [ "powerbox close", (fun (_: Grant) powerbox -> Powerbox.close powerbox)
          "parent revoke", (fun files (_: Powerbox.Client) -> revoke files) ] do
        let provider = createMemProvider ()
        let files, otherRoot = rootOn provider 1L, rootOn provider 2L
        put files "f" "first"
        put files "g" "other"
        let powerbox, source = pick files Powerbox.EditDocument "f"
        let _, otherSource = pick otherRoot Powerbox.OpenDocument "g"
        let desktop, _, got = withNotes ()
        let otherGot = ResizeArray<Document>()
        install desktop "Sketch" false otherGot |> ignore
        let client = OpenWith.connect desktop "Mail"
        send desktop client source "Notes" OpenWith.Edit
        send desktop client otherSource "Sketch" OpenWith.View
        let doc, other = only what got, only what otherGot

        let sourceDraft = stage source "SENDER"
        OpenWith.close client
        closeDocument source
        dead "closed source" source
        refused "draft kept by closed source" (commitDraft sourceDraft)
        same "closed source published nothing" "first" otherRoot "f"
        reads "receiver after sender" "first" doc
        ok "receiver commit after sender" (commitDraft (stage doc "again"))
        same "receiver commit published" "again" otherRoot "f"

        let draft = stage doc "LATE!"
        endAuthority files powerbox
        dead what doc
        refused (what + ": retained draft") (commitDraft draft)
        same (what + ": nothing published") "again" otherRoot "f"
        reads (what + ": sibling on another root") "other" other)

test "withdrawn before or after approval" (fun () ->
    for what, withdraw in
        [ "cancel", (fun _ ticket (_: Document) (_: Powerbox.Client) -> OpenWith.cancel ticket)
          "disconnect", (fun client _ _ _ -> OpenWith.close client)
          // The powerbox client stays connected, so only the sender's close counts.
          "source closed", (fun _ _ source _ -> closeDocument source)
          "source revoked", (fun _ _ _ powerbox -> Powerbox.close powerbox) ] do
        for approved in [ false; true ] do
            let what = sprintf "%s, approved %b" what approved
            let powerbox, source = pick (filesWith "f" "data") Powerbox.OpenDocument "f"
            let desktop, _, got = withNotes ()
            let client = OpenWith.connect desktop "Mail"
            let ticket = start client source OpenWith.View
            let prompt = promptOf desktop ticket
            let index = indexOf prompt "Notes"
            if approved then ok what (OpenWith.choose prompt index OpenWith.View)
            withdraw client ticket source powerbox
            // A chooser still on screen must not bring the request back.
            OpenWith.choose prompt index OpenWith.View |> ignore
            undelivered what ticket got
    let _, source = pick (filesWith "f" "data") Powerbox.OpenDocument "f"
    let desktop, _, got = withNotes ()
    let client = OpenWith.connect desktop "Mail"
    OpenWith.cancel (start client source OpenWith.View)
    send desktop client source "Notes" OpenWith.View
    reads "usable after cancel" "data" (only "after cancel" got)
    OpenWith.close client
    refused "request after close" (OpenWith.request client source OpenWith.View "text/plain"))

test "replaced handler" (fun () ->
    for approved in [ false; true ] do
        let what = sprintf "replaced, approved %b" approved
        let _, source = pick (filesWith "f" "data") Powerbox.OpenDocument "f"
        let desktop, handler, oldGot = withNotes ()
        let newGot = ResizeArray<Document>()
        let client = OpenWith.connect desktop "Mail"
        let ticket = start client source OpenWith.View
        let prompt = promptOf desktop ticket
        let index = indexOf prompt "Notes"
        if approved then ok what (OpenWith.choose prompt index OpenWith.View)
        OpenWith.uninstall handler
        install desktop "Notes" true newGot |> ignore
        if not approved then OpenWith.choose prompt index OpenWith.View |> ignore
        undelivered what ticket oldGot
        equal "replacement not launched" 0 newGot.Count
        OpenWith.cancel ticket
        send desktop client source "Notes" OpenWith.View
        reads "new request reaches replacement" "data" (only "replacement" newGot)
        equal "old handler stays out" 0 oldGot.Count)

test "document changed while offered" (fun () ->
    for what, change in
        [ "file written", (fun files (_: Draft) -> put files "f" "newer")
          "source commit", (fun _ draft -> ok "source commit" (commitDraft draft)) ] do
        for approved in [ false; true ] do
            let what = sprintf "%s, approved %b" what approved
            let files = filesWith "f" "older"
            let _, source = pick files Powerbox.EditDocument "f"
            let desktop, _, got = withNotes ()
            let draft = stage source "newer"
            let ticket = start (OpenWith.connect desktop "Mail") source OpenWith.View
            let prompt = promptOf desktop ticket
            let index = indexOf prompt "Notes"
            if approved then ok what (OpenWith.choose prompt index OpenWith.View)
            change files draft
            if not approved then OpenWith.choose prompt index OpenWith.View |> ignore
            undelivered what ticket got
            same "change kept" "newer" files "f")

test "one launch per request" (fun () ->
    let _, source = pick (filesWith "f" "data") Powerbox.OpenDocument "f"
    let desktop, _, got = withNotes ()
    let client = OpenWith.connect desktop "Mail"
    let ticket = start client source OpenWith.View
    refused "second pending request" (OpenWith.request client source OpenWith.View "text/plain")
    let prompt = promptOf desktop ticket
    let index = indexOf prompt "Notes"
    ok "choose" (OpenWith.choose prompt index OpenWith.View)
    equal "no launch before poll" 0 got.Count
    granted "first poll" ticket
    notGranted "second poll" ticket
    refused "choose again" (OpenWith.choose prompt index OpenWith.View)
    notGranted "poll after replayed choice" ticket
    OpenWith.cancel ticket
    reads "cancel after delivery changes nothing" "data" (only "replays" got))

test "uninstall and shutdown close issued documents" (fun () ->
    let files = filesWith "f" "data"
    let _, source = pick files Powerbox.EditDocument "f"
    let desktop, handler, got = withNotes ()
    let otherGot = ResizeArray<Document>()
    install desktop "Sketch" false otherGot |> ignore
    let client = OpenWith.connect desktop "Mail"
    send desktop client source "Notes" OpenWith.Edit
    send desktop client source "Sketch" OpenWith.View
    let doc, other = only "Notes" got, only "Sketch" otherGot
    let draft = stage doc "LATE"
    OpenWith.uninstall handler
    dead "uninstalled receiver" doc
    refused "uninstalled receiver's draft" (commitDraft draft)
    same "nothing published" "data" files "f"
    reads "other receiver survives uninstall" "data" other
    let ticket = start client source OpenWith.View
    approve desktop ticket "Sketch" OpenWith.View
    OpenWith.shutdown desktop
    notGranted "approved before shutdown" ticket
    dead "receiver after shutdown" (only "shutdown" otherGot)
    reads "source is not the broker's to close" "data" source)

test "failed launch leaves nothing usable" (fun () ->
    let files = filesWith "f" "data"
    let _, source = pick files Powerbox.EditDocument "f"
    let desktop = OpenWith.create ()
    let kept = ResizeArray<Document>()
    let drafts = ResizeArray<Draft>()
    let failing (doc: Document) : ScopeResult<unit> =
        kept.Add doc
        kept.Add (ok "delegate in handler" (delegateDocument doc 9L ReadOnly))
        drafts.Add (stage doc "LATE")
        Err Denied
    ok "install" (OpenWith.install desktop (choice "Broken" true) [| "text/plain" |] failing) |> ignore
    let ticket = start (OpenWith.connect desktop "Mail") source OpenWith.Edit
    approve desktop ticket "Broken" OpenWith.Edit
    notGranted "failed launch" ticket
    notGranted "failed launch is not retried" ticket
    equal "handler ran once" (2, 1) (kept.Count, drafts.Count)
    dead "retained document" kept.[0]
    dead "retained delegate" kept.[1]
    refused "retained draft" (commitDraft drafts.[0])
    same "nothing published" "data" files "f"
    reads "source unaffected" "data" source)

test "launch re-enters and ends its own request" (fun () ->
    for what, finish in
        [ "cancel", (fun (_: OpenWith.Desktop) (_: OpenWith.Handler) ticket -> OpenWith.cancel ticket)
          "uninstall", (fun _ handler _ -> OpenWith.uninstall handler)
          "shutdown", (fun desktop _ _ -> OpenWith.shutdown desktop) ] do
        let _, source = pick (filesWith "f" "data") Powerbox.OpenDocument "f"
        let desktop = OpenWith.create ()
        let kept = ResizeArray<Document>()
        let reenter : (unit -> unit) ref = ref ignore
        let launch (doc: Document) : ScopeResult<unit> =
            kept.Add doc
            kept.Add (ok "delegate in handler" (delegateDocument doc 9L ReadOnly))
            reenter.Value ()
            Ok ()
        let handler = ok "install" (OpenWith.install desktop (choice "Notes" true) [| "text/plain" |] launch)
        let ticket = start (OpenWith.connect desktop "Mail") source OpenWith.View
        approve desktop ticket "Notes" OpenWith.View
        reenter.Value <- (fun () ->
            reenter.Value <- ignore
            notGranted (what + ": nested poll") ticket
            reads (what + ": usable until ended") "data" kept.[0]
            finish desktop handler ticket)
        notGranted (what + ": launch returned Ok") ticket
        notGranted (what + ": later poll") ticket
        equal (what + ": one launch") 2 kept.Count
        dead (what + ": receiver") kept.[0]
        dead (what + ": delegate") kept.[1]
        reads (what + ": source unaffected") "data" source)

test "no matching handler" (fun () ->
    let _, source = pick (filesWith "f" "data") Powerbox.OpenDocument "f"
    let desktop = OpenWith.create ()
    let got = ResizeArray<Document>()
    ok "install" (OpenWith.install desktop (choice "Table" true) [| "text/csv" |] (keepIn got)) |> ignore
    let client = OpenWith.connect desktop "Mail"
    // The sender sees an ordinary pending request; only the chooser knows.
    let ticket = start client source OpenWith.View
    checks <- checks + 1
    match OpenWith.poll ticket with
    | Powerbox.Reply.Pending -> ()
    | _ -> failwith "sender can tell that nothing matched"
    let prompt = promptOf desktop ticket
    equal "media type shown" "text/plain" (OpenWith.mediaType prompt)
    equal "no choices" 0 (OpenWith.choices prompt).Length
    refused "choose from nothing" (OpenWith.choose prompt 0 OpenWith.View)
    OpenWith.dismiss prompt
    undelivered "no match" ticket got
    let csv = ok "csv request" (OpenWith.request client source OpenWith.View "text/csv")
    approve desktop csv "Table" OpenWith.View
    granted "csv" csv
    reads "matching type delivered" "data" (only "csv" got))

test "labels cannot disguise an application" (fun () ->
    let desktop = OpenWith.create ()
    let got = ResizeArray<Document>()
    for label in [ ""; String('a', 21); " Notes"; "Notes "; "No\ntes"; "N\u00f6tes" ] do
        refused (sprintf "label %A" label)
            (OpenWith.install desktop (choice label true) [| "text/plain" |] (keepIn got))
    for label in [ String('a', 20); "My App_2.0-b #1" ] do
        install desktop label true got |> ignore)

printfn "open with: %d checks, %d failed tests" checks failures
if failures > 0 then exit 1
