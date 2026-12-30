/// Trusted Open With chooser, and the frame around the application it launches.
///
/// The user approves one application, profile and mode, and only while exactly
/// that choice is on screen. The document goes straight into the request; it is
/// never kept, named or described here.
module OpenWithView

open AppCanvas

// The palette of EditorApp. Text is ASCII in 8x16 cells.
let private smoke = 0x0D1520
let private ground = 0x121C28
let private raised = 0x203044
let private lifted = 0x2B4059
let private border = 0x2A3B4E
let private selected = 0x24506A
let private bright = 0xDCE6EF
let private muted = 0x8DA2B5
let private aqua = 0x74D3D4
let private coral = 0xF3A69C
let private amber = 0xE0C193

let private bar = 28
let private listTop = 72
let private rowHeight = 24
let private band = 40 // the mode band and the footer, each
let private profileX = 192
let private accessX = 368

// Below this size some identifying text would be cut, so nothing can be
// approved and the receiver is neither shown nor given input.
let private minWidth = 468
let private minHeight = listTop + rowHeight + 2 * band

type private Box = { X: int; Y: int; W: int; H: int }

type private Target =
    | Nowhere
    | Dismiss
    | Row of int
    | ViewMode
    | EditMode
    | Approve
    | Discard
    | Content

type private Chooser =
    { Ticket: OpenWith.Ticket
      Prompt: OpenWith.Prompt
      Requester: string
      Choices: OpenWith.Choice[]
      Writable: bool }

type private Phase =
    | Idle
    | Choosing of Chooser
    | Opening
    | Receiving of OpenWith.Choice * bool // granted Edit
    | Leaving of OpenWith.Choice * bool // asking before unsaved edits are lost
    | Refused of string

type State =
    private
        { Desktop: OpenWith.Desktop
          Client: OpenWith.Client
          Host: OpenWithNative.Host
          mutable Phase: Phase
          mutable Closed: bool
          mutable Selected: int
          mutable Editing: bool
          mutable First: int
          // The size last painted, which is also the one hit testing uses.
          mutable Width: int
          mutable Height: int
          // The current choice has been painted, and that frame is on screen.
          mutable Painted: bool
          mutable Shown: bool
          mutable Down: bool
          mutable Pressed: Target
          mutable PointerX: int
          mutable PointerY: int
          // The key whose press went to the receiver, or 0.
          mutable HeldKey: int }

let private fits (state: State) = state.Width >= minWidth && state.Height >= minHeight

// Painting and hit testing share these rectangles.
let private inside box x y = x >= box.X && x < box.X + box.W && y >= box.Y && y < box.Y + box.H
let private backBox = { X = 8; Y = 3; W = 72; H = 21 }
let private cancelBox height = { X = 16; Y = height - 33; W = 96; H = 26 }
let private keepBox height = { X = 16; Y = height - 33; W = 144; H = 26 }
let private openBox width height = { X = width - 112; Y = height - 33; W = 96; H = 26 }
let private viewBox height = { X = 16; Y = height - 73; W = 72; H = 26 }
let private editBox height = { X = 96; Y = height - 73; W = 72; H = 26 }
let private rowBox width slot = { X = 8; Y = listTop + slot * rowHeight; W = width - 20; H = rowHeight }
let private visibleRows height = max 1 ((height - 2 * band - listTop) / rowHeight)

// Whatever is on screen is out of date: disarm approval and any click begun.
let private changed (state: State) =
    state.Painted <- false
    state.Shown <- false
    state.Pressed <- Nowhere
    true

let private enter (state: State) phase =
    state.Phase <- phase
    state.HeldKey <- 0
    changed state

let private forward (state: State) x y down =
    state.PointerX <- x
    state.PointerY <- y
    match OpenWithNative.app state.Host with
    | Some app -> app.Pointer x (y - bar) down
    | None -> false

// End a drag in the receiver where it was last seen.
let private releasePointer (state: State) =
    if state.Pressed = Content then
        state.Pressed <- Nowhere
        forward state state.PointerX state.PointerY false |> ignore

let private withdraw (chooser: Chooser) =
    OpenWith.dismiss chooser.Prompt
    OpenWith.cancel chooser.Ticket

let private dismiss (state: State) =
    releasePointer state
    let phase = state.Phase
    enter state Idle |> ignore
    match phase with
    | Choosing chooser -> withdraw chooser
    | Receiving _ | Leaving _ -> OpenWithNative.leave state.Host
    | Idle | Opening | Refused _ -> ()
    true

// Escape and its button: unsaved edits are asked about, and asking again keeps them.
let private back (state: State) =
    // Ending a drag may itself edit, so do it before looking.
    releasePointer state
    match state.Phase with
    | Leaving (choice, editing) -> enter state (Receiving (choice, editing))
    | Receiving (choice, editing) when OpenWithNative.dirty state.Host ->
        enter state (Leaving (choice, editing))
    | _ -> dismiss state

let private discard (state: State) = state.Shown && fits state && dismiss state

let private select (state: State) (chooser: Chooser) index =
    let next = max 0 (min (chooser.Choices.Length - 1) index)
    if next = state.Selected then false
    else
        state.Selected <- next
        state.Editing <- false
        changed state

let private setMode (state: State) (chooser: Chooser) editing =
    if editing = state.Editing || (editing && not chooser.Choices.[state.Selected].CanEdit) then false
    else
        state.Editing <- editing
        changed state

let private explain error =
    match error with
    | VfsScope.Denied -> "This access to the document is not allowed."
    | VfsScope.Closed | VfsScope.Revoked -> "The document or application is no longer available."
    | VfsScope.Unsupported -> "The application cannot open this document."
    | VfsScope.Changed | VfsScope.Conflict -> "The document or application changed. Open it again."
    | _ -> "The application could not be opened."

// Polling launches the application, which may re-enter and close this session.
let private approve (state: State) (chooser: Chooser) =
    if not (state.Shown && fits state) then false
    else
        let index = state.Selected
        let editing = state.Editing
        let intent = if editing then OpenWith.Edit else OpenWith.View
        enter state Opening |> ignore
        let outcome =
            match OpenWith.choose chooser.Prompt index intent with
            | VfsScope.Ok () -> OpenWith.poll chooser.Ticket
            | VfsScope.Err e -> Powerbox.Reply.Failed e
        let refuse message =
            withdraw chooser
            OpenWithNative.leave state.Host
            if state.Closed then true else enter state (Refused message)
        match outcome with
        | _ when state.Closed -> refuse ""
        | Powerbox.Reply.Granted () ->
            match OpenWithNative.app state.Host with
            | Some _ -> enter state (Receiving (chooser.Choices.[index], editing))
            | None -> refuse "The application did not open."
        | Powerbox.Reply.Failed e -> refuse (explain e)
        | Powerbox.Reply.Cancelled -> refuse "The request was cancelled."
        | Powerbox.Reply.Pending -> refuse "The application did not respond."

// Only a frame on screen can be clicked.
let private hit (state: State) x y =
    let w = state.Width
    let h = state.Height
    if not state.Shown then Nowhere
    else
        match state.Phase with
        | Idle | Opening -> Nowhere
        | Refused _ -> if inside (cancelBox h) x y then Dismiss else Nowhere
        | Receiving _ ->
            if inside backBox x y then Dismiss
            elif fits state && inside { X = 0; Y = bar; W = w; H = h - bar } x y then Content
            else Nowhere
        | Leaving _ ->
            if inside (keepBox h) x y then Dismiss
            elif fits state && inside (openBox w h) x y then Discard
            else Nowhere
        | Choosing chooser ->
            if inside (cancelBox h) x y then Dismiss
            elif not (fits state) then Nowhere
            elif inside (openBox w h) x y then Approve
            elif inside (viewBox h) x y then ViewMode
            elif inside (editBox h) x y then EditMode
            else
                let count = min (visibleRows h) (chooser.Choices.Length - state.First)
                let slot = if y < listTop then -1 else (y - listTop) / rowHeight
                if slot >= 0 && slot < count && inside (rowBox w slot) x y then Row (state.First + slot)
                else Nowhere

let private activate (state: State) target =
    match state.Phase, target with
    | _, Dismiss -> back state
    | Leaving _, Discard -> discard state
    | Choosing chooser, Row index -> select state chooser index
    | Choosing chooser, ViewMode -> setMode state chooser false
    | Choosing chooser, EditMode -> setMode state chooser true
    | Choosing chooser, Approve -> approve state chooser
    | _ -> false

let private centred (canvas: Canvas) box color (label: string) =
    canvas.Text (box.X + (box.W - label.Length * 8) / 2) (box.Y + (box.H - 16) / 2) color label

let private button (canvas: Canvas) box back color label =
    canvas.Fill box.X box.Y box.W box.H back
    centred canvas box color label

let private paintBar (canvas: Canvas) =
    canvas.Fill 0 0 canvas.Width bar smoke
    canvas.Fill 0 (bar - 1) canvas.Width 1 border

let private paintFooter (canvas: Canvas) label =
    let top = canvas.Height - band
    canvas.Fill 0 top canvas.Width band smoke
    canvas.Fill 0 top canvas.Width 1 border
    button canvas (cancelBox canvas.Height) raised bright label

let private paintMessage (canvas: Canvas) color message label =
    canvas.Fill 0 0 canvas.Width canvas.Height ground
    paintBar canvas
    canvas.Text 16 6 bright "Open with"
    canvas.Text 16 (bar + 16) color message
    paintFooter canvas label

let private paintLeaving (state: State) (canvas: Canvas) =
    let roomy = fits state
    paintMessage canvas amber (if roomy then "Discard unsaved changes and leave?" else "Enlarge this window.") ""
    button canvas (keepBox canvas.Height) raised bright "Esc Keep editing"
    if roomy then button canvas (openBox canvas.Width canvas.Height) coral smoke "D Discard"

let private paintMode (canvas: Canvas) box label allowed chosen accent =
    button canvas box (if chosen then selected elif allowed then raised else ground)
        (if chosen then bright elif allowed then muted else lifted) label
    if chosen then canvas.Fill box.X (box.Y + box.H - 2) box.W 2 accent

let private paintChooser (state: State) (canvas: Canvas) (chooser: Chooser) =
    let w = canvas.Width
    let h = canvas.Height
    let total = chooser.Choices.Length
    let rows = visibleRows h
    let first = max (state.Selected - rows + 1) (min state.First state.Selected)
    state.First <- max 0 (min first (total - rows))
    canvas.Fill 0 0 w h ground
    paintBar canvas
    canvas.Text 16 6 bright "Open with"
    canvas.Text 104 6 muted "requested by"
    canvas.Text 208 6 aqua chooser.Requester
    canvas.Text 16 33 bright
        (if chooser.Writable then "Shares only this one document. Source: read and write"
         else "Shares only this one document. Source: read only")
    canvas.Text 16 53 muted "Application"
    canvas.Text profileX 53 muted "Profile"
    canvas.Text accessX 53 muted "Access"
    canvas.Fill 8 (listTop - 1) (w - 20) 1 border
    for slot = 0 to min rows (total - state.First) - 1 do
        let index = state.First + slot
        let choice = chooser.Choices.[index]
        let current = index = state.Selected
        let box = rowBox w slot
        if current then
            canvas.Fill box.X box.Y box.W box.H selected
            canvas.Fill box.X box.Y 3 box.H aqua
        canvas.Text 16 (box.Y + 4) bright choice.Application
        canvas.Text profileX (box.Y + 4) (if current then bright else muted) choice.Profile
        canvas.Text accessX (box.Y + 4) muted (if choice.CanEdit then "View/Edit" else "View only")
    if total > rows then
        let height = rows * rowHeight
        let size = max 12 (height * rows / total)
        canvas.Fill (w - 8) (listTop + (height - size) * state.First / (total - rows)) 4 size lifted
    canvas.Fill 0 (h - 2 * band) w 1 border
    paintMode canvas (viewBox h) "View" true (not state.Editing) aqua
    paintMode canvas (editBox h) "Edit" chooser.Choices.[state.Selected].CanEdit state.Editing amber
    canvas.Text 184 (h - 68) (if state.Editing then amber else aqua)
        (if state.Editing then "Can read and change this document" else "Can only read this document")
    paintFooter canvas "Esc Cancel"
    canvas.Text 120 (h - 28) muted "Up/Down app  Left/Right mode"
    button canvas (openBox w h) aqua smoke "Enter Open"

// The receiver draws first and below the bar; the trusted header goes on top.
let private paintReceiver (state: State) (canvas: Canvas) (choice: OpenWith.Choice) editing =
    let w = canvas.Width
    let height = canvas.Height - bar
    canvas.Fill 0 0 w canvas.Height ground
    let roomy = fits state
    if not roomy then canvas.Text 16 (bar + 16) amber "Enlarge this window."
    else
        match OpenWithNative.app state.Host with
        | None -> canvas.Text 16 (bar + 16) coral "The application has closed."
        | Some app ->
            let fill x y width rows color =
                let top = max 0 y
                let bottom = min height (y + rows)
                if bottom > top then canvas.Fill x (bar + top) width (bottom - top) color
            let text x y color content =
                if y > -16 && y < height then canvas.Text x (bar + y) color content
            let local: Canvas = { Width = w; Height = height; Fill = fill; Text = text }
            app.Paint local
    paintBar canvas
    button canvas backBox raised bright "Esc Back"
    if roomy then
        canvas.Text 92 6 bright choice.Application
        canvas.Text 264 6 muted choice.Profile
        canvas.Text 436 6 (if editing then amber else aqua) (if editing then "Edit" else "View")

/// Takes ownership of the whole session; close releases it.
let create (desktop: OpenWith.Desktop) (client: OpenWith.Client) (host: OpenWithNative.Host) : State =
    { Desktop = desktop; Client = client; Host = host
      Phase = Idle; Closed = false; Selected = 0; Editing = false; First = 0
      Width = 0; Height = 0; Painted = false; Shown = false
      Down = false; Pressed = Nowhere; PointerX = 0; PointerY = 0; HeldKey = 0 }

/// A private session offering the native handlers. Both labels are trusted.
let native (requester: string) (profile: string) : VfsScope.ScopeResult<State> =
    let desktop = OpenWith.create ()
    match OpenWithNative.create profile desktop with
    | VfsScope.Ok host -> VfsScope.Ok (create desktop (OpenWith.connect desktop requester) host)
    | VfsScope.Err e ->
        OpenWith.shutdown desktop
        VfsScope.Err e

/// Show the chooser. Nothing is launched, and on error nothing is shown.
let start (state: State) (document: VfsScope.Document) (mediaType: string) : VfsScope.ScopeResult<unit> =
    match state.Phase with
    | _ when state.Closed -> VfsScope.Err VfsScope.Closed
    | Idle ->
        let writable =
            match VfsScope.documentRights document with
            | VfsScope.ReadWrite -> true
            | VfsScope.ReadOnly -> false
        // Asking for Edit only offers it. The chooser still begins with View.
        let intent = if writable then OpenWith.Edit else OpenWith.View
        match OpenWith.request state.Client document intent mediaType with
        | VfsScope.Err e -> VfsScope.Err e
        | VfsScope.Ok ticket ->
            match OpenWith.promptFor state.Desktop ticket with
            | None ->
                OpenWith.cancel ticket
                VfsScope.Err VfsScope.Unsupported
            | Some prompt ->
                let chooser =
                    { Ticket = ticket; Prompt = prompt; Requester = OpenWith.requester prompt
                      Choices = OpenWith.choices prompt; Writable = writable }
                if chooser.Choices.Length = 0 then
                    withdraw chooser
                    VfsScope.Err VfsScope.Unsupported
                else
                    state.Selected <- 0
                    state.Editing <- false
                    state.First <- 0
                    // The click which asked for the chooser may still be held.
                    state.Down <- true
                    enter state (Choosing chooser) |> ignore
                    VfsScope.Ok ()
    | _ -> VfsScope.Err VfsScope.Conflict

let active (state: State) =
    match state.Phase with
    | Idle -> false
    | _ -> true

let paint (state: State) (canvas: Canvas) : unit =
    if state.Width <> canvas.Width || state.Height <> canvas.Height then
        state.Width <- canvas.Width
        state.Height <- canvas.Height
        state.Shown <- false
    match state.Phase with
    | Idle -> ()
    | Opening -> paintMessage canvas muted "Opening..." ""
    | Refused message -> paintMessage canvas coral message "Esc Close"
    | Receiving (choice, editing) -> paintReceiver state canvas choice editing
    | Leaving _ -> paintLeaving state canvas
    | Choosing chooser ->
        if fits state then paintChooser state canvas chooser
        else paintMessage canvas amber "Enlarge this window." "Esc Cancel"
    state.Painted <- active state

/// The frame last painted is now on screen.
let presented (state: State) : unit = state.Shown <- state.Painted

let resize (state: State) : unit =
    releasePointer state
    changed state |> ignore

/// Evdev code, 0 release, 1 press or 2 repeat, and modifiers.
let key (state: State) (code: int) (value: int) (mods: int) : bool =
    match state.Phase with
    | Idle | Opening -> false
    | _ when code = 1 -> value = 1 && back state
    | Refused _ -> false
    | Leaving _ ->
        if value <> 1 || (mods &&& 0xFF) <> 0 then false
        else
            match code with
            | 28 | 96 -> back state
            | 32 -> discard state
            | _ -> false
    | Receiving _ ->
        if value = 0 then
            if code = state.HeldKey then state.HeldKey <- 0
            false
        // The Enter which approved may still repeat; it is not the receiver's.
        elif not (fits state) || (value <> 1 && code <> state.HeldKey) then false
        else
            state.HeldKey <- code
            match OpenWithNative.app state.Host with
            | Some app -> app.Key code mods
            | None -> false
    | Choosing chooser ->
        if value = 0 || (mods &&& 0xFF) <> 0 then false
        else
            match code with
            | 103 -> select state chooser (state.Selected - 1)
            | 108 -> select state chooser (state.Selected + 1)
            | 105 -> setMode state chooser false
            | 106 -> setMode state chooser true
            | 28 | 96 -> value = 1 && approve state chooser
            | _ -> false

/// A control acts on release, when press and release both hit it.
let pointer (state: State) (x: int) (y: int) (down: bool) : bool =
    if down then
        if not state.Down then
            state.Down <- true
            state.Pressed <- hit state x y
        state.Pressed = Content && forward state x y true
    else
        let wasDown = state.Down
        let pressed = state.Pressed
        state.Down <- false
        state.Pressed <- Nowhere
        if pressed = Content then forward state x y false
        elif pressed <> Nowhere then hit state x y = pressed && activate state pressed
        else not wasDown && hit state x y = Content && forward state x y false

/// Focus loss withdraws an unanswered request but keeps a receiver's edits.
let blur (state: State) : unit =
    match state.Phase with
    | Choosing _ -> dismiss state |> ignore
    | _ ->
        releasePointer state
        state.HeldKey <- 0
        // A pre-blur frame, even if presented late, cannot authorize discard.
        changed state |> ignore

let close (state: State) : unit =
    if not state.Closed then
        state.Closed <- true
        dismiss state |> ignore
        OpenWith.close state.Client
        OpenWithNative.close state.Host
        OpenWith.shutdown state.Desktop
