module OpenWithNative

// Trusted in-process receivers for documents delegated by OpenWith. Each launch
// gets a fresh model and one Document, never a name, path or chooser. The host
// view owns the title, Back and Escape, and forwards pixels and input while the
// receiver is shown.

module Workbench = EditorApp.Workbench

type Receiver =
    { Paint: AppCanvas.Canvas -> unit
      Key: int -> int -> bool
      Pointer: int -> int -> bool -> bool }

type private Active =
    { Document: VfsScope.Document
      App: Receiver
      Unsaved: unit -> bool }

type Host =
    private
        { Handlers: ResizeArray<OpenWith.Handler>
          mutable Active: Active option
          mutable Ended: bool }

let private smoke = 0x0D1520
let private ground = 0x121C28
let private border = 0x2A3B4E
let private bright = 0xDCE6EF
let private muted = 0x8DA2B5
let private aqua = 0x74D3D4
let private amber = 0xE0C193

// The console font is eight by sixteen, and is placed by its top edge.
let private cellW = 8
let private rowH = 18
let private bar = 28
let private margin = 16

// For receivers which cannot change their document.
let private neverUnsaved () = false

let private hasCtrl mods = (mods &&& 0x11) <> 0
let private hasShift mods = (mods &&& 0x22) <> 0
let private hasOther mods = (mods &&& 0xCC) <> 0

// Evdev Home, Up, Page Up, Left, Right, End, Down and Page Down.
let private isNavigation code = code >= 102 && code <= 109

// ---- Text viewer ----

type private Viewer =
    { Text: string
      // Each line is [Starts, Stops), without its line break.
      Starts: int[]
      Stops: int[]
      Widest: int // in cells
      mutable Top: int
      mutable Left: int
      mutable Rows: int
      mutable Cols: int }

let private advance cell c = if c = '\t' then 4 - cell % 4 else 1

// CR, LF and CR LF each end a line, so no text can hide behind a bare CR.
let private createViewer (text: string) : Viewer =
    let starts = ResizeArray<int>()
    let stops = ResizeArray<int>()
    let mutable start = 0
    let mutable cell = 0
    let mutable widest = 0
    let mutable i = 0
    while i < text.Length do
        let c = text.[i]
        if c = '\n' || c = '\r' then
            starts.Add start
            stops.Add i
            widest <- max widest cell
            cell <- 0
            if c = '\r' && i + 1 < text.Length && text.[i + 1] = '\n' then i <- i + 1
            start <- i + 1
        else cell <- cell + advance cell c
        i <- i + 1
    starts.Add start
    stops.Add text.Length
    { Text = text; Starts = starts.ToArray(); Stops = stops.ToArray(); Widest = max widest cell
      Top = 0; Left = 0; Rows = 1; Cols = 1 }

let private moveTo (v: Viewer) top left =
    let nextTop = max 0 (min (v.Starts.Length - v.Rows) top)
    let nextLeft = max 0 (min (v.Widest - v.Cols) left)
    let moved = nextTop <> v.Top || nextLeft <> v.Left
    v.Top <- nextTop
    v.Left <- nextLeft
    moved

let private viewerKey (v: Viewer) code mods =
    let ctrl = hasCtrl mods
    let page = max 1 (v.Rows - 1)
    let side = if ctrl then max 1 (v.Cols - 1) else 8
    if hasOther mods then false
    else
        match code with
        | 103 -> moveTo v (v.Top - 1) v.Left
        | 108 -> moveTo v (v.Top + 1) v.Left
        | 104 -> moveTo v (v.Top - page) v.Left
        | 109 -> moveTo v (v.Top + page) v.Left
        | 105 -> moveTo v v.Top (v.Left - side)
        | 106 -> moveTo v v.Top (v.Left + side)
        | 102 -> if ctrl then moveTo v 0 0 else moveTo v v.Top 0
        | 107 -> if ctrl then moveTo v v.Starts.Length 0 else moveTo v v.Top v.Widest
        | _ -> false

// The visible cells of a line, up to its last visible mark.
let private visible (v: Viewer) line =
    let chars = Array.create v.Cols ' '
    let stop = v.Stops.[line]
    let limit = v.Left + v.Cols
    let mutable pos = v.Starts.[line]
    let mutable cell = 0
    let mutable used = 0
    while pos < stop && cell < limit do
        let c = v.Text.[pos]
        if c <> ' ' && c <> '\t' && cell >= v.Left then
            chars.[cell - v.Left] <- if c > ' ' && c <= '~' then c else '?'
            used <- cell - v.Left + 1
        cell <- cell + advance cell c
        pos <- pos + 1
    if used = 0 then "" else System.String(Array.sub chars 0 used)

let private range first count total =
    string (first + 1) + "-" + string (min total (first + count)) + " of " + string total

let private paintViewer (v: Viewer) (canvas: AppCanvas.Canvas) =
    let w = canvas.Width
    let h = canvas.Height
    // A very short window gives all of its rows to the text.
    let framed = h >= 2 * bar + 4 + rowH
    let top = if framed then bar + 4 else 0
    let bottom = if framed then h - bar else h
    v.Rows <- max 1 ((bottom - top) / rowH)
    v.Cols <- max 1 ((w - 2 * margin) / cellW)
    moveTo v v.Top v.Left |> ignore
    canvas.Fill 0 0 w h ground
    for line = v.Top to min v.Starts.Length (v.Top + v.Rows) - 1 do
        let text = visible v line
        if text.Length > 0 then canvas.Text margin (top + (line - v.Top) * rowH + 1) bright text
    if framed then
        canvas.Fill 0 0 w bar smoke
        canvas.Fill 0 (bar - 1) w 1 border
        canvas.Text margin 6 aqua "Plain text"
        let mode = "View only"
        let modeX = w - margin - mode.Length * cellW
        if modeX >= margin + 12 * cellW then canvas.Text modeX 6 muted mode
        canvas.Fill 0 bottom w bar smoke
        canvas.Fill 0 bottom w 1 border
        let lines = "Lines " + range v.Top v.Rows v.Starts.Length
        canvas.Text margin (bottom + 6) muted lines
        if v.Widest > v.Cols then
            let columns = "Columns " + range v.Left v.Cols v.Widest
            let x = w - margin - columns.Length * cellW
            if x >= margin + (lines.Length + 2) * cellW then canvas.Text x (bottom + 6) muted columns

let private viewer (document: VfsScope.Document) text : Active =
    let v = createViewer text
    let app: Receiver =
        { Paint = paintViewer v
          Key = viewerKey v
          Pointer = (fun _ _ _ -> false) }
    { Document = document; App = app; Unsaved = neverUnsaved }

// ---- F# editor ----

// The tab's label. The document's real name is never delegated.
let private title = "Document"

let private painter (canvas: AppCanvas.Canvas) : EditorApp.Painter =
    { W = canvas.Width
      H = canvas.Height
      Box = canvas.Fill
      Round = (fun x y w h _ color -> canvas.Fill x y w h color)
      Ink = (fun _ x y color s -> canvas.Text x (y - 13) color s) }

type private Reading =
    { View: EditorApp.View
      mutable Down: bool
      // The current press began in the text.
      mutable Held: bool }

// Only navigation and Select all reach the workspace, so its text cannot change
// and no prompt can open.
let private readingKey (r: Reading) code mods =
    let selectAll = code = 30 && hasCtrl mods && not (hasShift mods)
    (isNavigation code || selectAll) && r.View.Key code mods

let private readingPointer (r: Reading) x y down =
    let pressed = down && not r.Down
    r.Down <- down
    if pressed then
        r.Held <- r.View.Pointer x y true
        r.Held
    elif r.Held then
        r.Held <- down
        r.View.Pointer x y down
    else false

let private paintReading (r: Reading) (canvas: AppCanvas.Canvas) =
    r.View.Draw (painter canvas)
    // Replace the workspace's search and replace hints beside the tab.
    let left = title.Length * cellW + 2 * margin
    if canvas.Width > left then
        canvas.Fill left 0 (canvas.Width - left) (bar - 1) smoke
        canvas.Text (left + margin) 6 amber "Read-only"

// The contents last known to be in the document.
type private Baseline =
    | Loaded of string
    | Saved of byte[]

type private Editing =
    { Source: VfsScope.Document
      Board: Workbench.Board
      Snapshot: unit -> byte[]
      mutable Baseline: Baseline
      // The revision last loaded or saved, and the last one reported on.
      mutable Clean: int
      mutable Seen: int
      // Saving again could only fail, or overwrite an unknown result.
      mutable Blocked: bool
      mutable Down: bool }

let private savedMessage = "Saved"

let private saveError (e: VfsScope.ScopeError) =
    match e with
    | VfsScope.Conflict | VfsScope.Changed -> "Not saved: file changed elsewhere"
    | VfsScope.Revoked | VfsScope.Closed -> "Not saved: access ended"
    | VfsScope.Uncertain -> "May not be saved. Reopen to check"
    | VfsScope.Denied -> "Not saved: not permitted"
    | VfsScope.QuotaExceeded -> "Not saved: storage is full"
    | _ -> "Not saved: storage error"

let private isFinal (e: VfsScope.ScopeError) =
    match e with
    | VfsScope.Conflict | VfsScope.Changed | VfsScope.Revoked | VfsScope.Closed | VfsScope.Uncertain -> true
    | _ -> false

let private save (e: Editing) =
    let revision = e.Board.View.Revision ()
    // When blocked, the reason is still shown.
    if not e.Blocked then
        if revision = e.Clean then
            if e.Board.Message <> savedMessage then Workbench.report e.Board false "No changes to save"
        else
            let bytes = e.Snapshot ()
            match PowerboxEditor.saveText e.Source bytes with
            | VfsScope.Ok () ->
                e.Clean <- revision
                e.Baseline <- Saved bytes
                Workbench.report e.Board false savedMessage
            | VfsScope.Err error ->
                e.Blocked <- isFinal error
                Workbench.report e.Board true (saveError error)

let private matches (baseline: Baseline) (bytes: byte[]) =
    let mutable i = 0
    match baseline with
    | Loaded text ->
        if text.Length <> bytes.Length then false
        else
            while i < bytes.Length && int text.[i] = int bytes.[i] do i <- i + 1
            i = bytes.Length
    | Saved saved ->
        if saved.Length <> bytes.Length then false
        else
            while i < bytes.Length && saved.[i] = bytes.[i] do i <- i + 1
            i = bytes.Length

// Undo can restore the contents under a new revision, so a changed revision
// is settled by comparing them. Only asked when the user is leaving.
let private unsaved (e: Editing) () =
    e.Board.View.Revision () <> e.Clean && not (matches e.Baseline (e.Snapshot ()))

// Describe any edit just made. Returns whether to repaint.
let private settle (e: Editing) =
    let revision = e.Board.View.Revision ()
    if revision <> e.Seen then
        e.Seen <- revision
        if not e.Blocked then Workbench.working e.Board "Changed, not saved"
    e.Board.Dirty <> 0

let private editingKey (e: Editing) code mods =
    if code = 31 && hasCtrl mods && not (hasShift mods) && not (hasOther mods) then save e
    else Workbench.key e.Board code mods
    settle e

let private editingPointer (e: Editing) x y down =
    let pressed = down && not e.Down
    let released = e.Down && not down
    e.Down <- down
    if pressed then
        if Workbench.press e.Board x y = 0 then save e
    elif released then Workbench.release e.Board x y
    else Workbench.motion e.Board x y
    settle e

// The canvas keeps nothing between frames, so every area is drawn.
let private paintEditing (e: Editing) (canvas: AppCanvas.Canvas) =
    if canvas.Width <> e.Board.Width || canvas.Height <> e.Board.Height then
        Workbench.resize e.Board canvas.Width canvas.Height
    Workbench.paint e.Board (painter canvas) Workbench.all
    e.Board.Dirty <- 0

// The host view forwards only presses which began in the receiver, so the one
// which launched it is never seen here.
let private editor (document: VfsScope.Document) text : Active =
    let struct (view, snapshot) = EditorApp.workspace EditorApp.console title text
    match VfsScope.documentRights document with
    | VfsScope.ReadOnly ->
        let r: Reading = { View = view; Down = false; Held = false }
        let app: Receiver =
            { Paint = paintReading r
              Key = readingKey r
              Pointer = readingPointer r }
        { Document = document; App = app; Unsaved = neverUnsaved }
    | VfsScope.ReadWrite ->
        let revision = view.Revision ()
        let e: Editing =
            { Source = document; Board = Workbench.createEditor EditorApp.console view; Snapshot = snapshot
              Baseline = Loaded text; Clean = revision; Seen = revision; Blocked = false; Down = false }
        Workbench.report e.Board false "Opened"
        let app: Receiver =
            { Paint = paintEditing e
              Key = editingKey e
              Pointer = editingPointer e }
        { Document = document; App = app; Unsaved = unsaved e }

// ---- Host ----

let private refusal (host: Host) : VfsScope.ScopeError option =
    if host.Ended then Some VfsScope.Closed
    elif host.Active.IsSome then Some VfsScope.AlreadyExists
    else None

// On an error the broker closes the document. Reading may let other work run,
// so the host is checked again before the receiver becomes active.
let private launch (host: Host) (start: VfsScope.Document -> string -> Active) (document: VfsScope.Document) : VfsScope.ScopeResult<unit> =
    match refusal host with
    | Some e -> VfsScope.Err e
    | None ->
        match PowerboxEditor.loadText document with
        | VfsScope.Err e -> VfsScope.Err e
        | VfsScope.Ok text ->
            match refusal host with
            | Some e -> VfsScope.Err e
            | None ->
                host.Active <- Some (start document text)
                VfsScope.Ok ()

let app (host: Host) : Receiver option =
    match host.Active with
    | Some active -> Some active.App
    | None -> None

// Whether leaving now would discard edits. May compare the whole document, so
// ask only when the user is leaving, not on each frame or input.
let dirty (host: Host) : bool =
    match host.Active with
    | Some active -> active.Unsaved ()
    | None -> false

let leave (host: Host) : unit =
    match host.Active with
    | Some active ->
        host.Active <- None
        VfsScope.closeDocument active.Document
    | None -> ()

let close (host: Host) : unit =
    if not host.Ended then
        host.Ended <- true
        for i = 0 to host.Handlers.Count - 1 do OpenWith.uninstall host.Handlers.[i]
        host.Handlers.Clear()
        leave host

let create (profile: string) (desktop: OpenWith.Desktop) : VfsScope.ScopeResult<Host> =
    let host: Host = { Handlers = ResizeArray<OpenWith.Handler>(); Active = None; Ended = false }
    let install name canEdit start : VfsScope.ScopeError option =
        let choice: OpenWith.Choice = { Application = name; Profile = profile; CanEdit = canEdit }
        match OpenWith.install desktop choice [| "text/plain" |] (fun document -> launch host start document) with
        | VfsScope.Ok handler ->
            host.Handlers.Add handler
            None
        | VfsScope.Err e -> Some e
    let failed =
        match install "Text viewer" false viewer with
        | Some e -> Some e
        | None -> install "F# editor" true editor
    match failed with
    | Some e ->
        close host
        VfsScope.Err e
    | None -> VfsScope.Ok host
