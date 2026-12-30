module PowerboxEditor

// The desktop editor for documents chosen through a powerbox. It holds only
// what the user selected: at most one document, and a save target only while
// writing to it. It never learns a name, path or directory.

let private maxLength = AppCanvas.documentBytes - AppCanvas.stateHeaderBytes
let private chunk = 65536

let private smoke = 0x0D1520
let private raised = 0x203044
let private border = 0x2A3B4E
let private bright = 0xDCE6EF
let private muted = 0x8DA2B5
let private aqua = 0x74D3D4
let private coral = 0xF3A69C
let private amber = 0xE0C193

// One row of commands and one of status above the workspace.
let private header = 40
let private statusX = 100

// All five fit in 480 pixels at eight per character. The status hints name the
// two longer shortcuts, Ctrl+Shift+S and Ctrl+Shift+O.
let private commands = [| "Open"; "Edit"; "Save"; "Save as"; "Open with" |]
let private commandKeys = [| "Ctrl+O"; "Ctrl+E"; "Ctrl+S"; ""; "" |]
// With a clipboard there are six. The short hints fit them in 480 pixels.
let private pasteCommands = [| "Open"; "Edit"; "Save"; "Save as"; "Open with"; "Paste" |]
let private pasteKeys = [| "Ctrl+O"; "Ctrl+E"; "Ctrl+S"; ""; ""; "Ctrl+V" |]
let private pasteShortKeys = [| "^O"; "^E"; "^S"; ""; ""; "^V" |]
let private choices = [| "Discard edits"; "Keep editing" |]
let private choiceKeys = [| "Ctrl+Enter"; "Esc" |]

// A completely read document and whether Save may write back to it.
type private Candidate =
    { Source: VfsScope.Document
      Text: string
      Writable: bool }

type State =
    private
        { Client: Powerbox.Client
          // The host has a clipboard to ask. The editor never sees it.
          CanPaste: bool
          mutable View: EditorApp.View
          mutable Snapshot: unit -> byte[]
          mutable Document: VfsScope.Document option
          mutable Writable: bool
          // The revision last loaded or saved.
          mutable Clean: int
          // Why the document can no longer be saved to, or empty.
          mutable Blocked: string
          mutable Ticket: Powerbox.Ticket option
          mutable Want: Powerbox.Kind
          // Waits for the user to give up unsaved edits.
          mutable Offer: Candidate option
          // The question has been painted, so an answer can be meant for it.
          mutable Asked: bool
          // Open with was requested and the host has not taken it yet.
          mutable Handoff: bool
          // Paste was clicked and the host has not taken it yet.
          mutable PasteClicked: bool
          mutable Message: string
          mutable Tone: int
          // The revision Message is about. After any edit it no longer applies.
          mutable Noted: int
          // Of the last painted canvas, 0 until painted.
          mutable Width: int
          mutable Down: bool
          // The current press began in the workspace.
          mutable Held: bool
          mutable Ended: bool }

/// `canPaste` only shows the Paste command. The host carries it out: see takePaste.
let create (client: Powerbox.Client) (canPaste: bool) : State =
    let struct (view, snapshot) = EditorApp.workspace EditorApp.console "Untitled" ""
    { Client = client; CanPaste = canPaste; View = view; Snapshot = snapshot
      Document = None; Writable = false; Clean = view.Revision (); Blocked = ""
      Ticket = None; Want = Powerbox.OpenDocument; Offer = None
      Asked = false; Handoff = false; PasteClicked = false
      Message = ""; Tone = muted; Noted = view.Revision (); Width = 0
      Down = false; Held = false; Ended = false }

let currentView (state: State) : EditorApp.View = state.View

let pending (state: State) : bool = state.Ticket.IsSome

/// Whether to discard edits is still unanswered. Until then nothing else, the
/// clipboard included, may reach the text.
let asking (state: State) : bool = state.Offer.IsSome

let private dirty (state: State) = state.View.Revision () <> state.Clean

let private say (state: State) tone message =
    state.Noted <- state.View.Revision ()
    state.Tone <- tone
    state.Message <- message

let private openError (e: VfsScope.ScopeError) =
    match e with
    | VfsScope.Conflict | VfsScope.Changed -> "Not opened: file changed. Open it again"
    | VfsScope.Revoked | VfsScope.Closed -> "Not opened: access ended"
    | VfsScope.Denied -> "Not opened: not permitted"
    | VfsScope.Unsupported -> "Not opened: not supported here"
    | VfsScope.InvalidRange -> "Not opened: over 256 KB or not ASCII text"
    | _ -> "Not opened: storage error"

let private openWithError (e: VfsScope.ScopeError) =
    match e with
    | VfsScope.Conflict | VfsScope.Changed -> "Open with failed: file changed. Reopen it"
    | VfsScope.Revoked | VfsScope.Closed -> "Open with failed: access ended. Reopen file"
    | VfsScope.Denied -> "Open with failed: not permitted"
    | VfsScope.Unsupported -> "Open with failed: not supported here"
    | VfsScope.NotFound -> "Open with failed: app or file not found"
    | VfsScope.QuotaExceeded | VfsScope.EntryLimitExceeded -> "Open with failed: too much is already open"
    | VfsScope.InvalidRange -> "Open with failed: over 256 KB or not ASCII"
    | VfsScope.Uncertain -> "App may not have opened. Check before retry"
    | _ -> "Open with failed: app or storage error"

// Messages fit beside the mode in 480 pixels: 46 characters.
let private saveError (e: VfsScope.ScopeError) =
    match e with
    | VfsScope.Conflict | VfsScope.Changed -> "Not saved: file changed. Reopen or Save as"
    | VfsScope.Revoked | VfsScope.Closed -> "Not saved: access ended. Reopen or Save as"
    | VfsScope.Uncertain -> "May not be saved. Reopen to check, or Save as"
    | VfsScope.Denied -> "Not saved: not permitted. Try Save as"
    | VfsScope.QuotaExceeded -> "Not saved: storage is full. Text kept"
    | VfsScope.EntryLimitExceeded -> "Not saved: too many files there. Text kept"
    | VfsScope.Unsupported -> "Not saved: not supported here. Try Save as"
    | _ -> "Not saved: storage error. Text kept"

let private saveAsError (e: VfsScope.ScopeError) =
    match e with
    | VfsScope.Conflict | VfsScope.Changed -> "Not saved: destination changed. Save as again"
    | VfsScope.Revoked | VfsScope.Closed -> "Not saved: access ended. Save as again"
    | VfsScope.Uncertain -> "May not be saved. Check the file before retry"
    | VfsScope.AlreadyExists -> "Not saved: name already exists. Choose another"
    | _ -> saveError e

let private isText c = c = 9 || c = 10 || c = 13 || (c >= 32 && c <= 126)

// Read a whole document, which stays open and owned by the caller. A short read
// continues; an empty one, or a size which moved, is Changed. InvalidRange means
// too large or not plain ASCII text.
let loadText (document: VfsScope.Document) : VfsScope.ScopeResult<string> =
    match VfsScope.documentSize document with
    | VfsScope.Err e -> VfsScope.Err e
    | VfsScope.Ok size when size < 0L -> VfsScope.Err VfsScope.BackendError
    | VfsScope.Ok size when size > int64 maxLength -> VfsScope.Err VfsScope.InvalidRange
    | VfsScope.Ok size ->
        let total = int size
        let chars = Array.zeroCreate<char> total
        let mutable offset = 0
        let mutable error: VfsScope.ScopeError option = None
        while error.IsNone && offset < total do
            let want = min chunk (total - offset)
            match VfsScope.readDocument document (int64 offset) want with
            | VfsScope.Err e -> error <- Some e
            | VfsScope.Ok data ->
                if data.Length = 0 then error <- Some VfsScope.Changed
                elif data.Length > want then error <- Some VfsScope.BackendError
                else
                    for i = 0 to data.Length - 1 do
                        let c = int data.[i]
                        if isText c then chars.[offset + i] <- char c
                        else error <- Some VfsScope.InvalidRange
                    offset <- offset + data.Length
        match error with
        | Some e -> VfsScope.Err e
        | None ->
            match VfsScope.documentSize document with
            | VfsScope.Err e -> VfsScope.Err e
            | VfsScope.Ok after when after <> size -> VfsScope.Err VfsScope.Changed
            | VfsScope.Ok _ -> VfsScope.Ok (if total = 0 then "" else System.String(chars))

let private endDrag (state: State) =
    if state.Held then state.View.Pointer 0 0 false |> ignore
    state.Held <- false

let private detach (state: State) =
    match state.Document with
    | Some document -> VfsScope.closeDocument document
    | None -> ()
    state.Document <- None
    state.Writable <- false
    state.Blocked <- ""
    state.Handoff <- false

let private accept (state: State) (candidate: Candidate) =
    let struct (view, snapshot) = EditorApp.workspace EditorApp.console "Document" candidate.Text
    endDrag state
    detach state
    state.View <- view
    state.Snapshot <- snapshot
    state.Document <- Some candidate.Source
    state.Writable <- candidate.Writable
    state.Clean <- view.Revision ()
    say state muted ""

let private dropOffer (state: State) =
    match state.Offer with
    | Some candidate -> VfsScope.closeDocument candidate.Source
    | None -> ()
    state.Offer <- None

let private cancelTicket (state: State) =
    match state.Ticket with
    | Some ticket -> Powerbox.cancel ticket
    | None -> ()
    state.Ticket <- None

let private take (state: State) mayWrite (document: VfsScope.Document) =
    match loadText document with
    | VfsScope.Err e ->
        VfsScope.closeDocument document
        say state coral (openError e)
    | VfsScope.Ok text ->
        let writable =
            match VfsScope.documentRights document with
            | VfsScope.ReadWrite -> mayWrite
            | VfsScope.ReadOnly -> false
        let candidate: Candidate = { Source = document; Text = text; Writable = writable }
        // A Save as still in progress was for the text about to be replaced.
        cancelTicket state
        dropOffer state
        if dirty state then
            endDrag state
            // A press already under way must not land on Discard.
            state.Down <- true
            state.Asked <- false
            state.Offer <- Some candidate
        else accept state candidate

// Publish exactly these bytes or nothing. An existing document's draft starts
// with its old contents, so it is also cut to length; a save target's is empty.
let private publish (draft: VfsScope.Draft) (bytes: byte[]) existing : VfsScope.ScopeResult<unit> =
    let mutable offset = 0
    let mutable error: VfsScope.ScopeError option = None
    while error.IsNone && offset < bytes.Length do
        let count = min chunk (bytes.Length - offset)
        match VfsScope.writeDraft draft (int64 offset) (Array.sub bytes offset count) with
        | VfsScope.Ok () -> offset <- offset + count
        | VfsScope.Err e -> error <- Some e
    if error.IsNone && existing then
        match VfsScope.truncateDraft draft (int64 bytes.Length) with
        | VfsScope.Ok () -> ()
        | VfsScope.Err e -> error <- Some e
    match error with
    | Some e ->
        VfsScope.abortDraft draft
        VfsScope.Err e
    | None ->
        match VfsScope.commitDraft draft with
        | VfsScope.Ok () -> VfsScope.Ok ()
        // The commit may have happened, so there is nothing safe to abort.
        | VfsScope.Err VfsScope.Uncertain -> VfsScope.Err VfsScope.Uncertain
        | VfsScope.Err e ->
            VfsScope.abortDraft draft
            VfsScope.Err e

// The text is only copied out once saving can begin.
let private replaceText (document: VfsScope.Document) (snapshot: unit -> byte[]) : VfsScope.ScopeResult<unit> =
    match VfsScope.beginDraft document with
    | VfsScope.Err e -> VfsScope.Err e
    | VfsScope.Ok draft -> publish draft (snapshot ()) true

// Replace a document's contents, under the same limits as loadText. The document
// stays open and owned by the caller. After Uncertain the save may have happened.
let saveText (document: VfsScope.Document) (bytes: byte[]) : VfsScope.ScopeResult<unit> =
    let mutable valid = bytes.Length <= maxLength
    let mutable i = 0
    while valid && i < bytes.Length do
        valid <- isText (int bytes.[i])
        i <- i + 1
    if valid then replaceText document (fun () -> bytes) else VfsScope.Err VfsScope.InvalidRange

let private saveDocument (state: State) (document: VfsScope.Document) =
    let revision = state.View.Revision ()
    match replaceText document state.Snapshot with
    | VfsScope.Ok () ->
        state.Clean <- revision
        say state aqua "Saved"
    | VfsScope.Err e ->
        let message = saveError e
        say state coral message
        match e with
        | VfsScope.Conflict | VfsScope.Changed | VfsScope.Revoked | VfsScope.Closed | VfsScope.Uncertain ->
            // Trying again could only fail, or overwrite an unknown result.
            state.Blocked <- message
        | _ -> ()

let private saveTarget (state: State) (target: VfsScope.SaveTarget) =
    let revision = state.View.Revision ()
    let result =
        match VfsScope.beginSave target with
        | VfsScope.Err e -> VfsScope.Err e
        | VfsScope.Ok draft -> publish draft (state.Snapshot ()) false
    VfsScope.closeSaveTarget target
    match result with
    | VfsScope.Ok () ->
        // The text now belongs to the new file. A later Save must not reach
        // the original, and the target cannot be used again.
        detach state
        state.Clean <- revision
        say state aqua "Saved. Use Edit to open the new file"
    | VfsScope.Err e -> say state coral (saveAsError e)

let private request (state: State) (kind: Powerbox.Kind) =
    endDrag state
    match Powerbox.request state.Client kind with
    | VfsScope.Ok ticket ->
        state.Want <- kind
        state.Ticket <- Some ticket
        say state amber "Choose a file in the system window"
    | VfsScope.Err VfsScope.Denied -> say state coral "Choosing files is not permitted"
    | VfsScope.Err _ -> say state coral "The file chooser is not available"

let private save (state: State) =
    match state.Document with
    | None -> request state Powerbox.SaveAs
    | Some _ when state.Blocked.Length > 0 -> say state coral state.Blocked
    | Some _ when not state.Writable -> say state amber "File is read-only. Use Save as to keep a copy"
    | Some _ when not (dirty state) -> say state muted "No changes to save"
    | Some document -> saveDocument state document

// Returning from another app does not transfer its revision. Probe the pinned
// document, never a name, and retain the local text for an explicit Save as.
let recheck (state: State) =
    match state.Document with
    | Some document when state.Blocked.Length = 0 ->
        let block message =
            state.Blocked <- message
            say state coral message
            true
        match VfsScope.documentSize document with
        | VfsScope.Err (VfsScope.Changed | VfsScope.Conflict) ->
            block "File changed. Reopen or Save as a copy"
        | VfsScope.Err (VfsScope.Revoked | VfsScope.Closed) ->
            block "Access ended. Reopen or Save as a copy"
        | _ -> false
    | _ -> false

// Why the open document cannot be handed to another app, or empty.
let private handoffProblem (state: State) =
    match state.Document with
    | None -> "Open a file first, or save and reopen this one"
    | Some _ when state.Blocked.Length > 0 -> state.Blocked
    | Some _ when dirty state ->
        if state.Writable then "Save your changes first, then use Open with"
        else "Edits are not in the file. Reopen it first"
    | Some _ -> ""

// The document, if what is shown is still what the file holds.
let private shareable (state: State) : VfsScope.Document option =
    let problem = handoffProblem state
    match state.Document with
    | Some document when problem.Length = 0 ->
        // An empty read still checks access and the revision.
        match VfsScope.readDocument document 0L 0 with
        | VfsScope.Ok _ -> Some document
        | VfsScope.Err e ->
            say state coral (openWithError e)
            None
    | _ ->
        say state amber problem
        None

let private requestOpenWith (state: State) =
    endDrag state
    if (shareable state).IsSome then
        state.Handoff <- true
        say state muted ""

// For the trusted host: the document to open with another app, once per
// request. It is borrowed; the editor keeps it open and still owns it.
let takeOpenWith (state: State) : VfsScope.Document option =
    if not state.Handoff then None
    else
        state.Handoff <- false
        shareable state

let openWithFailed (state: State) (e: VfsScope.ScopeError) : unit = say state coral (openWithError e)

/// For the trusted host: whether Paste was clicked, once per click. Take it right
/// after passing the press on, so that no click can take effect later.
let takePaste (state: State) : bool =
    let clicked = state.PasteClicked
    state.PasteClicked <- false
    clicked

// Give up the edits only for a file which still is what was read. The empty read
// checks access and the revision.
let private discard (state: State) (candidate: Candidate) =
    match VfsScope.readDocument candidate.Source 0L 0 with
    | VfsScope.Ok _ ->
        state.Offer <- None
        accept state candidate
    | VfsScope.Err e ->
        dropOffer state
        say state coral (openError e)

// Indices into commands, or into choices while an offer waits.
let private run (state: State) command =
    state.Handoff <- false
    state.PasteClicked <- false
    match state.Offer with
    | Some candidate ->
        if command = 0 then
            // Input sent before the question was visible cannot answer it.
            if state.Asked then discard state candidate
        else
            dropOffer state
            say state muted "Kept your text. The other file was not opened"
    | None ->
        match command with
        | 0 -> request state Powerbox.OpenDocument
        | 1 -> request state Powerbox.EditDocument
        | 2 -> save state
        | 3 -> request state Powerbox.SaveAs
        | 4 -> requestOpenWith state
        | _ ->
            endDrag state
            state.PasteClicked <- true

let private finish (state: State) (selection: Powerbox.Selection) =
    let saving =
        match state.Want with
        | Powerbox.SaveAs -> true
        | _ -> false
    match selection with
    | Powerbox.SelectedDocument document when not saving ->
        // Open stays read-only even if the grant would allow more.
        let mayWrite =
            match state.Want with
            | Powerbox.EditDocument -> true
            | _ -> false
        // Sharing takes the document over; only the returned one is used.
        take state mayWrite (OpenWith.share document)
    | Powerbox.SelectedTarget target when saving -> saveTarget state target
    | _ ->
        match selection with
        | Powerbox.SelectedDocument document -> VfsScope.closeDocument document
        | Powerbox.SelectedTarget target -> VfsScope.closeSaveTarget target
        | Powerbox.SelectedFile file -> VfsScope.closeOpenFile file
        | Powerbox.Imported blob -> VfsScope.closeBlob blob
        | Powerbox.SelectedFolder grant -> VfsScope.revoke grant
        say state coral "The chooser returned the wrong kind of file"

let poll (state: State) : bool =
    match state.Ticket with
    | None -> false
    | Some ticket ->
        match Powerbox.poll ticket with
        | Powerbox.Pending -> false
        | outcome ->
            state.Ticket <- None
            // The button may still be down from the chooser.
            state.Down <- true
            match outcome with
            | Powerbox.Granted selection -> finish state selection
            | Powerbox.Failed e ->
                match state.Want with
                | Powerbox.SaveAs -> say state coral (saveAsError e)
                | _ -> say state coral (openError e)
            | _ -> say state muted "Cancelled. Nothing was changed"
            true

// The host calls this when the window loses focus. The text, an unanswered
// question and any error stay.
let cancel (state: State) : unit =
    endDrag state
    state.Handoff <- false
    if state.Ticket.IsSome then
        cancelTicket state
        // The button may still be down from the chooser.
        state.Down <- true
        say state muted "Cancelled. Nothing was changed"

let close (state: State) : unit =
    if not state.Ended then
        state.Ended <- true
        endDrag state
        cancelTicket state
        dropOffer state
        detach state
        Powerbox.close state.Client

// Command for a key, -1 for none.
let private shortcut (state: State) code mods =
    let ctrl = (mods &&& 0x11) <> 0
    let shift = (mods &&& 0x22) <> 0
    if (mods &&& 0xCC) <> 0 then -1
    elif state.Offer.IsSome then
        if ctrl && not shift && (code = 28 || code = 96) then 0
        elif code = 1 && not ctrl && not shift then 1
        else -1
    elif not ctrl then -1
    elif code = 31 then (if shift then 3 else 2)
    elif code = 24 then (if shift then 4 else 0)
    elif code = 18 && not shift then 1
    else -1

let key (state: State) (code: int) (value: int) (mods: int) : bool =
    if state.Ended || state.Ticket.IsSome || (value <> 1 && value <> 2) then false
    else
        let command = shortcut state code mods
        if command >= 0 then
            if value = 1 then run state command
            value = 1
        elif state.Offer.IsSome then false
        else state.View.Key code mods

// Painting and hit testing share this layout.
let private buttonWidth (label: string) (shortcut: string) = (label.Length + shortcut.Length + 1) * 8 + 8

let private rowWidth (labels: string[]) (keys: string[]) =
    let mutable width = 4
    for i = 0 to labels.Length - 1 do width <- width + buttonWidth labels.[i] keys.[i] + 4
    width

// The labels and shortcut hints for the painted width.
let private buttons (state: State) : struct (string[] * string[]) =
    if state.Offer.IsSome then struct (choices, choiceKeys)
    elif not state.CanPaste then struct (commands, commandKeys)
    elif rowWidth pasteCommands pasteKeys <= state.Width then struct (pasteCommands, pasteKeys)
    else struct (pasteCommands, pasteShortKeys)

let private buttonAt (state: State) x y =
    let struct (labels, keys) = buttons state
    let mutable hit = -1
    let mutable left = 4
    for i = 0 to labels.Length - 1 do
        let width = buttonWidth labels.[i] keys.[i]
        if y >= 2 && y < 20 && x >= left && x < min state.Width (left + width) then hit <- i
        left <- left + width + 4
    hit

let pointer (state: State) (x: int) (y: int) (down: bool) : bool =
    let pressed = down && not state.Down
    state.Down <- down
    if state.Ended || state.Ticket.IsSome then false
    elif pressed && y < header then
        let command = buttonAt state x y
        if command >= 0 then run state command
        command >= 0
    elif state.Offer.IsSome then false
    elif pressed then
        state.Held <- state.View.Pointer x (y - header) true
        state.Held
    elif state.Held then
        state.Held <- down
        state.View.Pointer x (y - header) down
    else false

let private mode (state: State) =
    let name =
        match state.Document with
        | None -> "No file"
        | Some _ when state.Blocked.Length > 0 -> "Blocked"
        | Some _ when not state.Writable -> "Read-only"
        | Some _ -> "Editing"
    if dirty state then name + "*" else name

let private hint (state: State) =
    let changed = dirty state
    match state.Document with
    | None ->
        if changed then "Not saved yet. Use Save as (Ctrl+Shift+S)"
        else "Open a file, or type and use Save as"
    | Some _ when not state.Writable ->
        if changed then "Not in the file. Use Save as (Ctrl+Shift+S)"
        else "View only. Open with is Ctrl+Shift+O"
    | Some _ -> if changed then "Unsaved changes. Use Save" else "No changes. Open with is Ctrl+Shift+O"

let private paintHeader (state: State) (canvas: AppCanvas.Canvas) =
    canvas.Fill 0 0 canvas.Width header smoke
    canvas.Fill 0 (header - 1) canvas.Width 1 border
    let asking = state.Offer.IsSome
    state.Asked <- asking
    state.Width <- canvas.Width
    let struct (labels, keys) = buttons state
    let mutable left = 4
    for i = 0 to labels.Length - 1 do
        let width = buttonWidth labels.[i] keys.[i]
        let color =
            if state.Ticket.IsSome then muted
            elif asking && i = 0 then coral
            elif i = 4 && (handoffProblem state).Length > 0 then muted
            // For example while the find bar is open.
            elif i = 5 && (state.View.PasteTarget ()).IsNone then muted
            else bright
        canvas.Fill left 2 width 18 raised
        canvas.Text (left + 4) 3 color labels.[i]
        canvas.Text (left + 4 + (labels.[i].Length + 1) * 8) 3 muted keys.[i]
        left <- left + width + 4
    let modeColor =
        if state.Blocked.Length > 0 then coral
        elif state.Document.IsSome && not state.Writable then amber
        else aqua
    canvas.Text 8 22 modeColor (mode state)
    if asking then canvas.Text statusX 22 amber "Opening another file discards your edits"
    elif state.Message.Length > 0 && state.Noted = state.View.Revision () then
        canvas.Text statusX 22 state.Tone state.Message
    elif state.Blocked.Length > 0 then canvas.Text statusX 22 coral state.Blocked
    else canvas.Text statusX 22 muted (hint state)

let paint (state: State) (canvas: AppCanvas.Canvas) : unit =
    // The workspace sees only the area below the header. The canvas clips the
    // other edges.
    let box x y w h color =
        let top = max 0 y
        let height = y + h - top
        if height > 0 then canvas.Fill x (header + top) w height color
    let painter: EditorApp.Painter =
        { W = canvas.Width
          H = max 0 (canvas.Height - header)
          Box = box
          Round = (fun x y w h _ color -> box x y w h color)
          Ink = (fun _ x y color s -> if y >= 13 then canvas.Text x (header + y - 13) color s) }
    state.View.Draw painter
    paintHeader state canvas
