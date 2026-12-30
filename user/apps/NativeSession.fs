/// Trusted host of one native editor window. It alone sees the powerbox host and
/// the chooser: the editor gets a client, and no input while a modal is open.
/// Without a powerbox this is the plain editor, unchanged.
module NativeSession

type private Body =
    | Plain of AppCanvas.App
    | Delegated of PowerboxService.Host * PowerboxEditor.State

type private Modal =
    | Off
    | Asking // the editor asks whether to discard edits; no clipboard until answered
    | Waiting // requested, but no prompt yet
    | Choosing of PowerboxChooser.State
    | Sending of OpenWithView.State

type State =
    private
        { Body: Body
          Paste: PasteView.Host option
          mutable OpenWith: OpenWithView.State option // created on first use
          mutable Modal: Modal
          mutable Focused: bool
          // The newest frame is on screen.
          mutable Current: bool
          // The present target, or chooser page, has been on screen, if not its
          // newest frame.
          mutable Seen: bool
          mutable X: int
          mutable Y: int
          mutable Down: bool
          // The button was pressed for an earlier target, so this one sees it up.
          mutable Stale: bool
          mutable LastKey: int
          // Pressed for an earlier target: its repeats are dropped. -1 for none.
          mutable Muted: int
          mutable Ended: bool }

let create (host: PowerboxService.Host option) (paste: Paste.Client option) : State =
    let (body, view) =
        match host with
        | Some host ->
            let editor = PowerboxEditor.create host.Client (Option.isSome paste)
            (Delegated (host, editor), (fun () -> PowerboxEditor.currentView editor))
        | None ->
            let struct (app, view) = EditorApp.createWithView ()
            (Plain app, (fun () -> view))
    { Body = body
      Paste = Option.map (fun client -> PasteView.create client view) paste
      OpenWith = None; Modal = Off; Focused = false; Current = false; Seen = false
      X = 0; Y = 0; Down = false; Stale = false; LastKey = -1; Muted = -1; Ended = false }

/// The plain editor, for AppState.attach.
let legacy (s: State) : AppCanvas.App option =
    match s.Body with
    | Plain app -> Some app
    | Delegated _ -> None

// ---- Transitions ------------------------------------------------------------

let private blurPaste (s: State) =
    match s.Paste with
    | Some paste -> PasteView.blur paste
    | None -> ()

let private focusPaste (s: State) =
    match s.Paste with
    | Some paste when s.Focused -> PasteView.focus paste
    | _ -> ()

// Input already under way stays behind: neither a held button nor a repeating
// key may act on the new target.
let private enter (s: State) (editor: PowerboxEditor.State) (modal: Modal) =
    s.Modal <- modal
    s.Current <- false
    s.Seen <- false
    s.Stale <- s.Down
    s.Muted <- s.LastKey
    match modal with
    | Off -> focusPaste s
    | _ ->
        blurPaste s
        PowerboxEditor.pointer editor s.X s.Y false |> ignore

let private openWith (s: State) (editor: PowerboxEditor.State) (document: VfsScope.Document) =
    let view =
        match s.OpenWith with
        | Some view -> VfsScope.Ok view
        | None -> OpenWithView.native "F# editor" "Desktop"
    match view with
    | VfsScope.Err error -> PowerboxEditor.openWithFailed editor error
    | VfsScope.Ok view ->
        s.OpenWith <- Some view
        enter s editor (Sending view)
        match OpenWithView.start view document "text/plain" with
        | VfsScope.Ok () -> ()
        | VfsScope.Err error ->
            enter s editor Off
            PowerboxEditor.openWithFailed editor error

// Return to the editor once its request has ended, however it ended.
let private settle (s: State) (editor: PowerboxEditor.State) =
    if PowerboxEditor.poll editor || not (PowerboxEditor.pending editor) then
        match s.Modal with
        | Choosing chooser -> PowerboxChooser.dismiss chooser
        | _ -> ()
        enter s editor (if PowerboxEditor.asking editor then Asking else Off)
        true
    else false

// Follow the editor into and out of its modals. True if the target changed.
let rec private advance (s: State) (host: PowerboxService.Host) (editor: PowerboxEditor.State) : bool =
    match s.Modal with
    | Off ->
        if PowerboxEditor.pending editor then
            enter s editor Waiting
            advance s host editor |> ignore
            true
        else
            match PowerboxEditor.takeOpenWith editor with
            | Some document ->
                openWith s editor document
                advance s host editor |> ignore
                true
            | None -> false
    | Asking ->
        if PowerboxEditor.asking editor then false
        else
            // Kept or replaced, the text is a new target for the clipboard.
            enter s editor Off
            true
    | Sending view ->
        if OpenWithView.active view then false
        else
            if s.Focused then PowerboxEditor.recheck editor |> ignore
            enter s editor Off
            true
    | Choosing _ -> settle s editor
    | Waiting ->
        if settle s editor then true
        else
            match host.Next () with
            | Some prompt ->
                enter s editor (Choosing (PowerboxChooser.create prompt))
                true
            | None -> false

let private finish (s: State) host editor redraw =
    let moved = advance s host editor
    if redraw || moved then s.Current <- false
    redraw || moved

// ---- Presentation -----------------------------------------------------------

let paint (s: State) (canvas: AppCanvas.Canvas) : unit =
    s.Current <- false
    match s.Body with
    | Plain app -> app.Paint canvas
    | Delegated (_, editor) ->
        match s.Modal with
        | Choosing chooser -> PowerboxChooser.paint chooser canvas
        | Sending view -> OpenWithView.paint view canvas
        | _ -> PowerboxEditor.paint editor canvas

let resize (s: State) : unit =
    s.Current <- false
    match s.Modal with
    | Sending view -> OpenWithView.resize view
    // The editor's buttons may move, so a press waits until they are shown.
    | Off | Asking -> s.Seen <- false
    | _ -> ()

/// The last painted frame is on screen, and nothing has changed since.
let presented (s: State) : unit =
    s.Current <- true
    s.Seen <- true
    match s.Modal with
    | Sending view -> OpenWithView.presented view
    | _ -> ()

// ---- Input ------------------------------------------------------------------

let private pasteKey (s: State) code value mods =
    match s.Paste with
    | Some paste -> PasteView.key paste code value mods
    | None -> false

let private pastePointer (s: State) x y down =
    match s.Paste with
    | Some paste -> PasteView.pointer paste x y down
    | None -> false

// A click on Paste makes the same request as Ctrl+V, but only from the newest
// frame. Otherwise it is forgotten.
let private pasteClick (s: State) (editor: PowerboxEditor.State) =
    if PowerboxEditor.takePaste editor && s.Focused && s.Current then
        match s.Paste with
        | Some paste -> PasteView.request paste
        | None -> ()

// Typing may run ahead of the screen, but only within a page the user has seen.
// Enter can consent, so it needs the newest frame, and may open another page.
let private chooserKey (s: State) (chooser: PowerboxChooser.State) code value mods =
    let consent = code = 28 || code = 96
    if value <> 1 || not s.Focused || not s.Seen || (consent && not s.Current) then false
    else
        let redraw = PowerboxChooser.key chooser code mods
        if redraw && consent then s.Seen <- false
        redraw

// A finished request may leave the editor asking whether to discard its text, so
// whatever could answer yes waits for the first frame.
let private editorReady (s: State) = s.Focused && s.Seen

let private editorKey (s: State) (editor: PowerboxEditor.State) code value mods =
    let consent = value = 1 && (code = 28 || code = 96) && (mods &&& 0x11) <> 0
    // Without focus, Ctrl+V would fall through to the editor's private paste.
    if not s.Focused || (consent && not (editorReady s)) then false
    else PowerboxEditor.key editor code value mods

// Only fresh presses reach the chooser, and never releases, so report the button
// up before each one.
let private chooserPress (s: State) (chooser: PowerboxChooser.State) x y =
    if not s.Focused || not s.Current then false
    else
        PowerboxChooser.pointer chooser x y false |> ignore
        let redraw = PowerboxChooser.pointer chooser x y true
        if redraw then s.Seen <- false
        redraw

let key (s: State) (code: int) (value: int) (mods: int) : bool =
    match s.Body with
    | Plain app -> pasteKey s code value mods || (value <> 0 && app.Key code mods)
    | Delegated (host, editor) ->
        if value = 1 then s.LastKey <- code
        if value <> 2 && code = s.Muted then s.Muted <- -1
        if value = 2 && code = s.Muted then false
        else
            let redraw =
                match s.Modal with
                | Off -> pasteKey s code value mods || editorKey s editor code value mods
                | Asking -> editorKey s editor code value mods
                | Choosing chooser -> chooserKey s chooser code value mods
                | Sending view -> s.Focused && OpenWithView.key view code value mods
                | Waiting -> false
            finish s host editor redraw

let pointer (s: State) (x: int) (y: int) (down: bool) : bool =
    let fresh = down && not s.Down
    s.X <- x
    s.Y <- y
    s.Down <- down
    if not down then s.Stale <- false
    match s.Body with
    | Plain app -> pastePointer s x y down || app.Pointer x y down
    | Delegated (host, editor) ->
        match s.Modal with
        | Off | Asking when fresh && not (editorReady s) -> s.Stale <- true
        | _ -> ()
        let held = down && not s.Stale
        let redraw =
            match s.Modal with
            | Off | Asking ->
                // Blurred while asking, so the clipboard takes no press then.
                if pastePointer s x y held then true
                else
                    // The editor may still think the button is down after a modal.
                    if fresh then PowerboxEditor.pointer editor x y false |> ignore
                    let redraw = PowerboxEditor.pointer editor x y held
                    pasteClick s editor
                    redraw
            | Choosing chooser -> fresh && chooserPress s chooser x y
            | Sending view ->
                if s.Focused then
                    let released = fresh && OpenWithView.pointer view x y false
                    OpenWithView.pointer view x y held || released
                else
                    // A press before focus must not count once focus arrives.
                    s.Stale <- down
                    false
            | Waiting -> false
        finish s host editor redraw

let private lose (s: State) =
    blurPaste s
    match s.Body with
    | Plain app ->
        let held = s.Down
        s.Down <- false
        held && app.Pointer s.X s.Y false
    | Delegated (host, editor) ->
        // The release may go unreported, and must not cost the next press.
        s.Down <- false
        s.Stale <- false
        let redraw =
            match s.Modal with
            | Off | Asking -> PowerboxEditor.pointer editor s.X s.Y false
            | Choosing chooser ->
                PowerboxChooser.dismiss chooser
                true
            | Sending view ->
                OpenWithView.blur view
                true
            | Waiting ->
                // Withdraw it now, so that its prompt can never appear later.
                PowerboxEditor.cancel editor
                enter s editor Off
                true
        finish s host editor redraw

let focus (s: State) (gained: bool) : bool =
    if gained = s.Focused then false
    else
        s.Focused <- gained
        if not gained then lose s
        else
            match s.Modal with
            | Off ->
                focusPaste s
                match s.Body with
                | Delegated (_, editor) -> PowerboxEditor.recheck editor
                | Plain _ -> false
            | Asking ->
                // A pre-blur frame cannot authorize discarding the old buffer.
                s.Seen <- false
                true
            // Blur may have invalidated its frame, so have it presented again.
            | Sending _ -> true
            | _ -> false

// ---- Polling and shutdown ---------------------------------------------------

let polling (s: State) : bool =
    let pasting =
        match s.Paste with
        | Some paste -> PasteView.active paste
        | None -> false
    match s.Body with
    | Plain _ -> pasting
    | Delegated (_, editor) -> pasting || PowerboxEditor.pending editor

let tick (s: State) : bool =
    let pasted =
        match s.Paste with
        | Some paste -> PasteView.tick paste
        | None -> false
    match s.Body with
    | Plain _ -> pasted
    | Delegated (host, editor) -> finish s host editor pasted

/// Receivers go before the document they came from, and clients before the host.
let close (s: State) : unit =
    if not s.Ended then
        s.Ended <- true
        s.Focused <- false
        match s.Paste with
        | Some paste -> PasteView.close paste
        | None -> ()
        match s.Modal with
        | Choosing chooser -> PowerboxChooser.dismiss chooser
        | _ -> ()
        s.Modal <- Off
        match s.OpenWith with
        | Some view -> OpenWithView.close view
        | None -> ()
        s.OpenWith <- None
        match s.Body with
        | Plain _ -> ()
        | Delegated (host, editor) ->
            PowerboxEditor.close editor
            host.Close ()
