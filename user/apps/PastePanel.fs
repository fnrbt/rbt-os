module PastePanel

// The trusted clipboard chooser of one seat. It shows one item at a time, and
// approves only the exact row and destination which the user has been shown.
//
// The host passes every key event and every left press and release of the seat,
// also while the panel is inactive, so that presses begun before it opened are
// told apart from new ones. Pointer motion is not needed, and must not be passed
// while the button is down. Only `refresh` opens the panel; events passed while it
// is inactive do not query the service. Pixels outside the panel are left alone.

// The palette of EditorApp.
let private smoke = 0x0D1520
let private ground = 0x121C28
let private raised = 0x203044
let private border = 0x2A3B4E
let private bright = 0xDCE6EF
let private muted = 0x8DA2B5
let private aqua = 0x74D3D4
let private amber = 0xE0C193
let private quoted = 0xA5D9BC

let private cell = 8
let private line = 18
let private margin = 16
let private header = 28
let private labelCells = 8

// Pointer targets. Nothing is armed on an inert one.
let private inert = 0
let private pasteButton = 1
let private cancelButton = 2
let private historyButton = 3
let private newerButton = 4
let private olderButton = 5
let private outside = 6

// Who received a press, and so must receive its release.
let private up = 0
let private foreign = 1
let private captured = 2

type State = private {
      Seat: PasteService.Seat
      mutable Prompt: PasteService.Prompt option
      mutable Rows: PasteService.Row[] // as shown, never queried again to approve
      mutable Index: int
      mutable History: bool
      mutable Dirty: bool
      mutable Painted: bool // the current contents have been drawn
      mutable Ready: bool // and those pixels have reached the screen
      mutable Width: int // of the last canvas, 0 until painted
      mutable Height: int
      Keys: int[]
      mutable Left: int
      mutable Seen: bool // the panel has been on screen since opening
      mutable Armed: int }

type private Layout =
    { X: int
      Y: int
      W: int
      H: int
      CardY: int
      Preview: int // lines
      Fits: bool }

let create (seat: PasteService.Seat) : State =
    { Seat = seat; Prompt = None; Rows = [||]; Index = 0; History = false
      Dirty = false; Painted = false; Ready = false; Width = 0; Height = 0
      Keys = Array.zeroCreate<int> 768; Left = up; Seen = false; Armed = inert }

let active (s: State) =
    match s.Prompt with
    | Some _ -> true
    | None -> false

let private invalidate (s: State) =
    s.Painted <- false
    s.Ready <- false
    s.Armed <- inert
    s.Dirty <- true

// Key and button ownership survives, to swallow the releases still to come.
let private reset (s: State) prompt rows =
    s.Prompt <- prompt
    s.Rows <- rows
    s.Index <- 0
    s.History <- false
    s.Width <- 0
    s.Height <- 0
    s.Seen <- false
    invalidate s

let private sync (s: State) =
    match PasteService.next s.Seat with
    | None -> if active s then reset s None [||]
    | Some next ->
        let same =
            match s.Prompt with
            | Some current -> PasteService.samePrompt current next
            | None -> false
        if not same then reset s (Some next) (PasteService.rows next false)
        // The items are gone for good. The request stays open with an empty chooser,
        // which has no rows to check, so this happens once per prompt.
        elif s.Rows.Length > 0 && not (PasteService.hasRows next) then reset s s.Prompt [||]

let refresh (s: State) =
    sync s
    let redraw = s.Dirty
    s.Dirty <- false
    redraw

let cancel (s: State) =
    match s.Prompt with
    | None -> ()
    | Some prompt ->
        reset s None [||]
        PasteService.dismiss prompt

let resize (s: State) =
    if active s then
        s.Width <- 0
        s.Height <- 0
        invalidate s

let presented (s: State) =
    if active s && s.Painted then
        s.Ready <- true
        s.Seen <- true

let private lineCount columns (text: string) = max 1 ((text.Length + columns - 1) / columns)

// Painting and hit testing share this geometry. The destination takes as many
// lines as it needs; only the preview gives way.
let private layout (s: State) (prompt: PasteService.Prompt) : Layout =
    let w = min 640 (s.Width - margin)
    let columns = max 1 ((w - 2 * margin) / cell - labelCells)
    let names =
        lineCount columns (PasteService.requester prompt) + lineCount columns (PasteService.target prompt)
    let fixedHeight = 170 + names * line
    let preview = min 8 ((s.Height - margin - fixedHeight) / line)
    let h = fixedHeight + preview * line
    let y = (s.Height - h) / 2
    { X = (s.Width - w) / 2; Y = y; W = w; H = h
      CardY = y + header + 16 + names * line
      Preview = preview
      Fits = w >= 360 && preview >= 2 }

let private label (s: State) button =
    if button = pasteButton then "Enter Paste"
    elif button = cancelButton then "Esc Cancel"
    elif button = historyButton then (if s.History then "H Latest" else "H History")
    elif button = newerButton then "Up Newer"
    else "Down Older"

let private visible (s: State) button =
    if button = pasteButton then s.Rows.Length > 0
    elif button = newerButton || button = olderButton then s.History && s.Rows.Length > 1
    else true

let private bounds (s: State) (l: Layout) button =
    let right = l.X + l.W - margin
    let footer = l.Y + l.H - 38
    if button = pasteButton then struct (right - 112, footer, 112, 28)
    elif button = cancelButton then struct (right - 224, footer, 104, 28)
    elif button = historyButton then struct (l.X + margin, footer, 96, 28)
    elif button = newerButton then struct (right - 192, l.CardY + 6, 80, 22)
    else struct (right - 104, l.CardY + 6, 96, 22)

let private hit (s: State) x y =
    match s.Prompt with
    | Some prompt when s.Width > 0 ->
        let l = layout s prompt
        if not l.Fits then cancelButton
        elif x < l.X || x >= l.X + l.W || y < l.Y || y >= l.Y + l.H then outside
        else
            let mutable found = inert
            for button = pasteButton to olderButton do
                let struct (bx, by, bw, bh) = bounds s l button
                if visible s button && x >= bx && x < bx + bw && y >= by && y < by + bh then found <- button
            found
    | _ -> inert

let private usable (s: State) =
    match s.Prompt with
    | Some prompt -> s.Width > 0 && (layout s prompt).Fits
    | None -> false

// Forget everything before the one-shot choice. If it is refused and the
// request still stands, it opens afresh and has to be presented again.
let private approve (s: State) =
    match s.Prompt with
    | Some prompt when s.Ready && s.Index < s.Rows.Length && usable s ->
        let row = s.Rows.[s.Index]
        reset s None [||]
        if not (PasteService.choose prompt row) then sync s
    | _ -> ()

let private toggleHistory (s: State) =
    match s.Prompt with
    | Some prompt ->
        s.History <- not s.History
        s.Rows <- PasteService.rows prompt s.History
        s.Index <- 0
        invalidate s
    | None -> ()

let private move (s: State) delta =
    let next = max 0 (min (s.Rows.Length - 1) (s.Index + delta))
    if s.History && next <> s.Index then
        s.Index <- next
        invalidate s

let private press (s: State) code mods =
    let plain = (mods &&& 0xFF) = 0
    if code = 1 then cancel s
    // Queued keys are not consent to reveal history. Only Escape works
    // before the user has seen this particular destination.
    elif s.Seen && usable s then
        if (code = 28 || code = 96) && plain then approve s
        elif code = 35 && (mods &&& 0xDD) = 0 then toggleHistory s
        elif (code = 103 || code = 105) && plain then move s (-1)
        elif (code = 108 || code = 106) && plain then move s 1

let key (s: State) code value mods =
    // The event that discovers a timeout still belongs to the visible
    // chooser, never to the application underneath it.
    let modal = active s
    if modal then sync s
    let known = code >= 0 && code < s.Keys.Length
    let owner = if known then s.Keys.[code] else up
    if value = 0 then
        if known then s.Keys.[code] <- up
        owner = captured
    elif not modal then
        // A new press belongs to the application, a repeat to its press.
        if value = 1 && known then s.Keys.[code] <- foreign
        value <> 1 && owner = captured
    else
        if value = 1 && owner = up then
            if known then s.Keys.[code] <- captured
            press s code mods
        elif owner = captured && (code = 103 || code = 105 || code = 106 || code = 108) then
            press s code mods
        true

let private activate (s: State) button =
    if button = pasteButton then approve s
    elif button = cancelButton || button = outside then cancel s
    elif button = historyButton then toggleHistory s
    elif button = newerButton then move s (-1)
    elif button = olderButton then move s 1

let pointer (s: State) x y leftDown =
    let modal = active s
    if modal then sync s
    let owner = s.Left
    if leftDown then
        if modal then
            if owner = up then
                s.Left <- captured
                // A press before the panel was on screen was not meant for it.
                let button = if s.Seen then hit s x y else inert
                s.Armed <- if button = pasteButton && not s.Ready then inert else button
            // A second press without a release makes the whole gesture void.
            else s.Armed <- inert
            true
        else
            if owner = up then s.Left <- foreign
            owner = captured
    else
        s.Left <- up
        if active s then
            let armed = s.Armed
            s.Armed <- inert
            if owner = captured && armed <> inert && hit s x y = armed then activate s armed
            owner <> foreign
        else owner = captured

// Hard wrapping hides nothing and cannot be steered by blanks in the text.
let private paintLines (c: AppCanvas.Canvas) x y columns count color (text: string) =
    for i = 0 to min count (lineCount columns text) - 1 do
        let first = i * columns
        c.Text x (y + i * line + 1) color (text.Substring(first, min columns (text.Length - first)))

let private shorten columns (text: string) =
    if text.Length <= columns then text else text.Substring(0, max 0 (columns - 3)) + "..."

let private paintButton (s: State) (l: Layout) (c: AppCanvas.Canvas) button =
    if visible s button then
        let struct (x, y, w, h) = bounds s l button
        let primary = button = pasteButton
        let ended =
            (button = newerButton && s.Index = 0) || (button = olderButton && s.Index = s.Rows.Length - 1)
        let text = label s button
        c.Fill x y w h (if primary then aqua else raised)
        c.Text (x + (w - text.Length * cell) / 2) (y + (h - 16) / 2)
            (if primary then smoke elif ended then muted else bright) text

let private paintItem (s: State) (l: Layout) (c: AppCanvas.Canvas) =
    let x = l.X + margin + 8
    let columns = (l.W - 2 * margin - 16) / cell
    let top = l.CardY + 8
    let previewY = top + 24 + 2 * line + 4
    if s.Rows.Length = 0 then
        c.Text x (top + 1) bright "Nothing to paste"
        c.Text x (top + 25) muted "The clipboard has no text."
    else
        let row = s.Rows.[s.Index]
        let concealed = PasteService.sensitive row
        let title =
            if not s.History then "Latest item"
            else
                (if s.Index = 0 then "Latest, " else "Item ")
                + string (s.Index + 1) + " of " + string s.Rows.Length
        c.Text x (top + 1) (if s.Index = 0 then aqua else amber) title
        let field y name value =
            c.Text x (y + 1) muted name
            c.Text (x + labelCells * cell) (y + 1) bright (shorten (columns - labelCells) value)
        field (top + 24) "Source" (PasteService.source row)
        let kind = PasteService.representation row
        let format = if kind = "text/plain;charset=utf-8" then "Plain text (UTF-8)" else kind
        let size = if concealed then "size hidden" else string (PasteService.byteCount row) + " bytes"
        field (top + 24 + line) "Format" (format + ", " + size)
        if concealed then
            c.Text x (previewY + 1) amber "Concealed: marked as sensitive"
            c.Text x (previewY + line + 1) bright "Single use. Not kept in history."
        else
            let text = "\"" + PasteService.preview row + "\""
            if lineCount columns text <= l.Preview then paintLines c x previewY columns l.Preview quoted text
            else
                paintLines c x previewY columns (l.Preview - 1) quoted text
                c.Text x (previewY + (l.Preview - 1) * line + 1) amber "... more text not shown here"

let private paintPanel (s: State) (l: Layout) (c: AppCanvas.Canvas) prompt =
    c.Fill (l.X - 1) (l.Y - 1) (l.W + 2) (l.H + 2) border
    c.Fill l.X l.Y l.W l.H ground
    c.Fill l.X l.Y l.W header smoke
    c.Fill l.X l.Y l.W 2 aqua
    let x = l.X + margin
    let badge = "System prompt"
    c.Text x (l.Y + 7) bright "Paste from clipboard"
    c.Text (l.X + l.W - margin - badge.Length * cell) (l.Y + 7) aqua badge
    let columns = (l.W - 2 * margin) / cell - labelCells
    let name y title (value: string) =
        let count = lineCount columns value
        c.Text x (y + 1) muted title
        paintLines c (x + labelCells * cell) y columns count bright value
        y + count * line
    let next = name (l.Y + header + 8) "To app" (PasteService.requester prompt)
    name next "Target" (PasteService.target prompt) |> ignore
    c.Fill x l.CardY (l.W - 2 * margin) (80 + l.Preview * line) smoke
    paintItem s l c
    for button = pasteButton to olderButton do paintButton s l c button

let paint (s: State) (c: AppCanvas.Canvas) =
    match s.Prompt with
    | None -> ()
    | Some prompt ->
        if c.Width <> s.Width || c.Height <> s.Height then
            s.Width <- c.Width
            s.Height <- c.Height
            s.Ready <- false
            s.Armed <- inert
        let l = layout s prompt
        if l.Fits then paintPanel s l c prompt
        else
            c.Fill 0 0 c.Width c.Height ground
            c.Fill 0 0 c.Width 2 aqua
            let columns = max 1 ((c.Width - 16) / cell)
            let hint = "Too small to show the paste destination. Enlarge to continue."
            let first = "Esc Cancel"
            let count = lineCount columns first
            paintLines c 8 8 columns count bright first
            paintLines c 8 (12 + count * line) columns (lineCount columns hint) muted hint
        s.Painted <- true
