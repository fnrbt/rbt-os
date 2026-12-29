module PowerboxChooser

// The trusted half of a powerbox request. The host paints this and routes
// input to it; the requesting app sees neither. Consent is accepted only for
// what the last painted frame showed in full: Shown says the frame is current,
// Ready that it held the whole requester, source and path.
//
// The host presents each painted frame before routing more input, forwards key
// presses but not repeats, and withholds presses already held at creation.

open AppCanvas

type private Focus = Files | NameBox | Action | Cancel | Back | Replace

type private Hit = { X: int; Y: int; W: int; H: int; Do: unit -> unit }

type State = private {
    Prompt: PowerboxService.Prompt
    Request: Powerbox.Kind
    Requester: string
    Sources: string[]
    mutable Source: int
    mutable Dir: string
    mutable Loaded: bool
    mutable Entries: VfsScope.DirEntry[]
    mutable Selected: int // or -1
    mutable First: int
    mutable Rows: int
    mutable FileName: string // Save As only
    mutable Focus: Focus
    // The path in Source whose revision is pinned, while the separate
    // replacement page is open. Neither source nor name can change there.
    mutable Replacing: string option
    mutable Note: string
    mutable Finished: bool
    mutable Shown: bool
    mutable Ready: bool
    mutable Down: bool
    mutable Hits: ResizeArray<Hit>
}

// EditorApp's colors.
let private smoke = 0x0D1520
let private ground = 0x121C28
let private raised = 0x203044
let private border = 0x2A3B4E
let private selected = 0x24506A
let private bright = 0xDCE6EF
let private muted = 0x8DA2B5
let private aqua = 0x74D3D4
let private coral = 0xF3A69C

let private margin = 12
let private rowHeight = 18
let private buttonHeight = 26

// ---- Text -------------------------------------------------------------------

let private nameChar (c: char) =
    let n = int c
    n >= 32 && n < 127 && n <> 47 && n <> 92

// One real path component which the service accepts.
let private validName (name: string) =
    let mutable ok = name.Length > 0 && name.Length <= VfsScope.maxSegmentLen && name <> "." && name <> ".."
    for i = 0 to name.Length - 1 do
        if not (nameChar name.[i]) then ok <- false
    ok

// Different identifiers never look the same: a backslash is \\ and anything else
// outside printable ASCII \uXXXX. A single space between printable characters is
// plain. Any other is \s, since it could vanish or be miscounted. In a path each
// component counts as a text of its own.
let private escape isPath (text: string) =
    let visible i =
        i >= 0 && i < text.Length && int text.[i] > 32 && int text.[i] < 127 && not (isPath && text.[i] = '/')
    let chars = ResizeArray<char>()
    for i = 0 to text.Length - 1 do
        let n = int text.[i]
        if n > 32 && n < 127 && n <> 92 then chars.Add text.[i]
        elif n = 32 && visible (i - 1) && visible (i + 1) then chars.Add ' '
        else
            chars.Add '\\'
            if n = 32 then chars.Add 's'
            elif n = 92 then chars.Add '\\'
            else
                chars.Add 'u'
                for digit = 0 to 3 do
                    chars.Add ("0123456789ABCDEF".[(n >>> (12 - 4 * digit)) &&& 15])
    if chars.Count = 0 then "" else System.String(chars.ToArray())

let private exact (text: string) = escape false text

let private exactPath (path: string) = "/" + escape true path

let private clip cols (text: string) =
    if text.Length <= cols then text
    elif cols < 5 then text.Substring(0, max 0 cols)
    else text.Substring(0, cols - 3) + "..."

// For browsing only; consent needs the whole path. Names often differ only at
// the end, so keep both ends. No escaped name contains the mark between them.
let private clipMiddle cols (text: string) =
    if text.Length <= cols || cols < 6 then clip cols text
    else
        let tail = (cols - 4) / 2
        text.Substring(0, cols - 4 - tail) + "\\..." + text.Substring(text.Length - tail, tail)

// A space at a line break would vanish, so it starts the next line as \s.
let private wrap cols (text: string) =
    let lines = ResizeArray<string>()
    let mutable rest = text
    while rest.Length > 0 do
        let mutable n = min cols rest.Length
        if n > 1 && n < rest.Length && rest.[n - 1] = ' ' then n <- n - 1
        lines.Add(rest.Substring(0, n))
        rest <- rest.Substring n
        if rest.Length > 0 && rest.[0] = ' ' then rest <- "\\s" + rest.Substring 1
    lines.ToArray()

let private sizeText (size: int64) =
    if size < 1024L then string size + " B"
    elif size < 1048576L then string (size / 1024L) + " KB"
    elif size < 1073741824L then string (size / 1048576L) + " MB"
    else string (size / 1073741824L) + " GB"

let private reason error =
    match error with
    | VfsScope.Revoked -> "Access to this location has ended."
    | VfsScope.InvalidPath -> "This path is unsupported or too deep."
    | VfsScope.Denied -> "Access to this location was denied."
    | VfsScope.QuotaExceeded -> "This location is out of space."
    | VfsScope.EntryLimitExceeded -> "This location cannot hold more files."
    | VfsScope.NotFound -> "This item no longer exists."
    | VfsScope.AlreadyExists -> "An item with this name already exists."
    | VfsScope.IsDirectory -> "This item is a folder."
    | VfsScope.NotDirectory -> "This item is not a folder."
    | VfsScope.NotEmpty -> "This folder is not empty."
    | VfsScope.BackendError | VfsScope.InvalidRange -> "The storage operation failed."
    | VfsScope.Unsupported -> "This location does not support this."
    | VfsScope.Changed -> "This item changed. Try again."
    | VfsScope.Conflict -> "This location is busy. Try again."
    | VfsScope.Uncertain -> "The result is unknown. Check the file."
    | VfsScope.Closed -> "This request has ended."

let private title kind =
    match kind with
    | Powerbox.OpenFile -> "Open file"
    | Powerbox.Import -> "Import file"
    | Powerbox.OpenDocument -> "Open document"
    | Powerbox.EditDocument -> "Edit document"
    | Powerbox.SaveAs -> "Save as"
    | Powerbox.OpenFolder -> "Open folder"

let private actionLabel kind =
    match kind with
    | Powerbox.OpenFile | Powerbox.OpenDocument -> "Open"
    | Powerbox.Import -> "Import"
    | Powerbox.EditDocument -> "Allow editing"
    | Powerbox.SaveAs -> "Save"
    | Powerbox.OpenFolder -> "Open this folder"

// ---- Model ------------------------------------------------------------------

let private changed (s: State) =
    s.Shown <- false
    s.Ready <- false

let private join (dir: string) (name: string) = if dir.Length = 0 then name else dir + "/" + name

let private saving (s: State) = s.Request = Powerbox.SaveAs

let private foldersFirst (entries: VfsScope.DirEntry[]) =
    let sorted = ResizeArray<VfsScope.DirEntry>()
    for i = 0 to entries.Length - 1 do
        if entries.[i].Kind = VfsScope.Dir then sorted.Add entries.[i]
    for i = 0 to entries.Length - 1 do
        if entries.[i].Kind <> VfsScope.Dir then sorted.Add entries.[i]
    sorted.ToArray()

// A folder which cannot be opened leaves the current one in place. A failed
// source or refresh shows no entries rather than those of somewhere else.
let private visit (s: State) source dir =
    if s.Sources.Length > 0 then
        let show loaded entries =
            s.Source <- source
            s.Dir <- dir
            s.Loaded <- loaded
            s.Entries <- entries
            s.Selected <- -1
            s.First <- 0
        match PowerboxService.list s.Prompt source dir with
        | VfsScope.Ok entries ->
            show true (foldersFirst entries)
            s.Note <- ""
        | VfsScope.Err error ->
            if not s.Loaded || source <> s.Source || dir = s.Dir then show false [||]
            s.Note <- reason error
    changed s

let private parent (s: State) =
    if s.Dir.Length > 0 then
        let mutable cut = s.Dir.Length - 1
        while cut > 0 && s.Dir.[cut] <> '/' do cut <- cut - 1
        visit s s.Source (s.Dir.Substring(0, cut))

let private nextSource (s: State) delta =
    let n = s.Sources.Length
    if n > 1 then visit s ((s.Source + n + delta) % n) ""

// The path the action would submit. A folder request means the open folder,
// whichever row is highlighted.
let private target (s: State) =
    let inside name =
        if not (validName name) then None
        else
            let path = join s.Dir name
            match VfsScope.validatePath false path with
            | VfsScope.Ok _ -> Some path
            | VfsScope.Err _ -> None
    if not s.Loaded then None
    elif s.Request = Powerbox.OpenFolder then Some s.Dir
    elif saving s then inside s.FileName
    elif s.Selected < 0 || s.Entries.[s.Selected].Kind = VfsScope.Dir then None
    else inside s.Entries.[s.Selected].Name

let private submit (s: State) path replace =
    if not s.Finished then
        s.Finished <- true
        s.Note <-
            match PowerboxService.choose s.Prompt s.Source path replace with
            | VfsScope.Ok () -> "Done."
            | VfsScope.Err (VfsScope.Changed | VfsScope.Conflict) when replace ->
                "Not replaced: the file changed after you reviewed it."
            | VfsScope.Err error -> reason error
        changed s

let dismiss (s: State) =
    if not s.Finished then
        s.Finished <- true
        s.Note <- "Cancelled."
        PowerboxService.dismiss s.Prompt
        changed s

// What the source cannot do for this request, or "".
let private missing kind replace (caps: VfsScope.DocumentCapabilities) =
    match kind with
    | Powerbox.OpenFile when not caps.OpenFile -> "Opening is not available here. Choose another location."
    | Powerbox.OpenDocument when not caps.ReadDocument -> "Opening is not available here. Choose another location."
    | Powerbox.Import when not caps.ImportBlob -> "Importing is not available here. Choose another location."
    | Powerbox.EditDocument when not caps.EditDocument -> "Editing is not available here. Choose another location."
    | Powerbox.SaveAs when replace && not caps.ReplaceTarget -> "Replacing is not available here. Enter another name."
    | Powerbox.SaveAs when not replace && not caps.CreateTarget -> "Saving is not available here. Choose another location."
    | _ -> ""

// A failed choice ends the request, so ask first and leave the user free to pick
// something else. This may be a remote call: make it only when the user acts.
// The owner still enforces the answer. Capabilities do not describe folders.
let private supported (s: State) path replace =
    if s.Request = Powerbox.OpenFolder then true
    else
        s.Note <-
            match PowerboxService.capabilities s.Prompt s.Source path with
            | VfsScope.Ok caps -> missing s.Request replace caps
            | VfsScope.Err error -> reason error
        s.Note.Length = 0

// Saving checks a fresh listing. If a file appears after that, the create-only
// choice fails instead of overwriting it. An existing file is pinned before the
// replacement page opens, and without a pin the page does not open.
let private save (s: State) path =
    visit s s.Source s.Dir
    if s.Loaded then
        let mutable found = -1
        for i = 0 to s.Entries.Length - 1 do
            if s.Entries.[i].Name = s.FileName then found <- i
        if found >= 0 && s.Entries.[found].Kind = VfsScope.Dir then
            s.Note <- "A folder has this name. Enter another name."
        elif not (supported s path (found >= 0)) then ()
        elif found < 0 then submit s path false
        else
            match PowerboxService.previewReplacement s.Prompt s.Source path with
            | VfsScope.Ok () ->
                s.Replacing <- Some path
                s.Focus <- Back
            | VfsScope.Err error -> s.Note <- reason error

let private act (s: State) =
    if s.Shown && s.Ready && s.Replacing.IsNone then
        match target s with
        | Some path ->
            if saving s then save s path
            elif supported s path false then submit s path false
        | None -> ()

let private replace (s: State) =
    match s.Replacing with
    | Some path when s.Shown && s.Ready -> submit s path true
    | _ -> ()

let private back (s: State) =
    s.Replacing <- None
    s.Focus <- NameBox

let private useName (s: State) (entry: VfsScope.DirEntry) =
    if validName entry.Name then
        s.FileName <- entry.Name
        s.Focus <- NameBox

let private openFolder (s: State) (entry: VfsScope.DirEntry) =
    if validName entry.Name then visit s s.Source (join s.Dir entry.Name)

let private clickRow (s: State) i =
    let entry = s.Entries.[i]
    let again = s.Selected = i
    s.Selected <- i
    s.Focus <- Files
    if entry.Kind = VfsScope.Dir then
        if again then openFolder s entry
    elif saving s then useName s entry

// Paging by pointer drops the selection, so a selected row is never hidden.
let private page (s: State) delta =
    s.First <- max 0 (min (s.Entries.Length - s.Rows) (s.First + delta * s.Rows))
    s.Selected <- -1

// ---- Painting ---------------------------------------------------------------

let private hit (s: State) x y w h action = s.Hits.Add { X = x; Y = y; W = w; H = h; Do = action }

let private buttonWidth (label: string) = label.Length * 8 + 20

let private button (s: State) (canvas: Canvas) x y (label: string) back ink enabled focused action =
    let w = buttonWidth label
    canvas.Fill x y w buttonHeight (if focused then bright else border)
    canvas.Fill (x + 2) (y + 2) (w - 4) (buttonHeight - 4) (if enabled then back else ground)
    canvas.Text (x + 10) (y + 5) (if enabled then ink else muted) label
    if enabled then hit s x y w buttonHeight action

let private footerTop (canvas: Canvas) = canvas.Height - buttonHeight - 8

let private paintStatus (s: State) (canvas: Canvas) hint =
    let text = if s.Note.Length > 0 then s.Note else hint
    canvas.Text margin (footerTop canvas - 20) (if s.Note.Length > 0 then coral else muted)
        (clip ((canvas.Width - 2 * margin) / 8) text)

// Cancel beside one other button, at the right.
let private paintFooter (s: State) (canvas: Canvas) label back ink enabled focused action =
    let y = footerTop canvas
    let x = canvas.Width - margin - buttonWidth label
    button s canvas x y label back ink enabled focused action
    button s canvas (x - 8 - buttonWidth "Cancel") y "Cancel" raised bright true (s.Focus = Cancel) (fun () -> dismiss s)

let private sourceText (s: State) =
    if s.Sources.Length = 0 then "No source"
    else
        "Source " + string (s.Source + 1) + " of " + string s.Sources.Length + ": " + exact s.Sources.[s.Source]

let private paintTarget (canvas: Canvas) top (source: string[]) (path: string[]) =
    for i = 0 to source.Length - 1 do canvas.Text margin (top + i * 16) muted source.[i]
    for i = 0 to path.Length - 1 do canvas.Text margin (top + (source.Length + i) * 16) bright path.[i]

let private enlarge = "Enlarge window to show full path."

let private paintReplace (s: State) (canvas: Canvas) top (path: string) =
    let cols = (canvas.Width - 2 * margin) / 8
    let source = wrap cols (sourceText s)
    let lines = wrap cols (exactPath path)
    let y = top + 44 + (source.Length + lines.Length) * 16
    canvas.Text margin top coral "Replace the existing file?"
    if y + buttonHeight <= footerTop canvas - 24 then
        canvas.Text margin (top + 18) bright (clip cols "Its contents will be lost.")
        paintTarget canvas (top + 38) source lines
        s.Ready <- true
        // Clear of the Save button, for the second half of a double click.
        button s canvas margin y "Replace file" coral smoke true (s.Focus = Replace) (fun () -> replace s)
    else canvas.Text margin (top + 18) coral (clip cols enlarge)
    paintStatus s canvas "Tab selects a button, Enter activates it."
    paintFooter s canvas "Go back" raised bright true (s.Focus = Back) (fun () -> back s)

let private paintRow (s: State) (canvas: Canvas) y i =
    let w = canvas.Width
    let cols = (w - 2 * margin) / 8
    let entry = s.Entries.[i]
    let folder = entry.Kind = VfsScope.Dir
    if i = s.Selected then
        canvas.Fill 0 y w rowHeight selected
        if s.Focus = Files then canvas.Fill 0 y 3 rowHeight aqua
    let color =
        if not (validName entry.Name) then coral
        elif folder then aqua
        elif s.Request = Powerbox.OpenFolder then muted
        else bright
    canvas.Text margin (y + 1) color (clipMiddle (cols - 18) (exact entry.Name))
    if not folder then
        let size = clip 9 (sizeText entry.Size)
        canvas.Text (w - margin - (7 + size.Length) * 8) (y + 1) muted size
    canvas.Text (w - margin - 48) (y + 1) muted (if folder then "Folder" else "File")
    hit s 0 y w rowHeight (fun () -> clickRow s i)

// Which source and folder, and the pointer's way around them.
let private paintPlace (s: State) (canvas: Canvas) top rows =
    let w = canvas.Width
    let mutable x = margin
    if s.Sources.Length > 1 then
        button s canvas x top "<" raised bright true false (fun () -> nextSource s -1)
        button s canvas (x + 32) top ">" raised bright true false (fun () -> nextSource s 1)
        x <- x + 68
    canvas.Text x (top + 5) bright (clipMiddle ((w - margin - x) / 8) (sourceText s))
    let y = top + buttonHeight + 2
    button s canvas margin y "Up" raised bright (s.Dir.Length > 0) false (fun () -> parent s)
    let mutable right = w - margin
    let total = s.Entries.Length
    if total > rows then
        let step = buttonWidth "PgDn" + 4
        button s canvas (right - step + 4) y "PgDn" raised bright (s.First + rows < total) false (fun () -> page s 1)
        button s canvas (right - 2 * step + 4) y "PgUp" raised bright (s.First > 0) false (fun () -> page s -1)
        right <- right - 2 * step
        if w >= 400 then
            let range = string (s.First + 1) + "-" + string (min total (s.First + rows)) + " of " + string total
            right <- right - range.Length * 8 - 4
            canvas.Text right (y + 5) muted range
            right <- right - 8
    let left = margin + buttonWidth "Up" + 8
    canvas.Text left (y + 5) bright (clipMiddle ((right - left) / 8) (exactPath s.Dir))

let private paintName (s: State) (canvas: Canvas) y =
    let focused = s.Focus = NameBox
    let left = margin + 40
    let w = canvas.Width - margin - left
    canvas.Text margin (y + 4) (if focused then aqua else muted) "Name"
    canvas.Fill left y w 24 (if focused then selected else raised)
    // The end, where typing happens. The whole name is in the path below.
    let name = exact s.FileName
    let count = min name.Length ((w - 16) / 8)
    canvas.Text (left + 6) (y + 4) bright (name.Substring(name.Length - count, count))
    if focused then canvas.Fill (left + 7 + count * 8) (y + 4) 2 16 aqua
    hit s left y w 24 (fun () -> s.Focus <- NameBox)

let private browseHint (s: State) (path: string option) =
    match s.Focus with
    | NameBox ->
        if s.FileName.Length = 0 then "Type a file name."
        elif path.IsNone then "This name cannot be used here. Enter another."
        else "Enter saves. Tab selects other controls."
    | Files ->
        if s.Selected >= 0 && not (validName s.Entries.[s.Selected].Name) then "This item's name is not supported."
        elif s.Sources.Length > 1 then "Up/Down row, Left/Right source, Enter open, Backspace up"
        else "Up/Down row, Enter open, Backspace up, F5 refresh"
    | _ -> "Tab selects a control, Enter activates it."

let private paintBrowse (s: State) (canvas: Canvas) top =
    let cols = (canvas.Width - 2 * margin) / 8
    let listTop = top + 2 * buttonHeight + 6
    let nameHeight = if saving s then 28 else 0
    let bottom = footerTop canvas - 24
    // The path takes what it needs, down to two rows of the list.
    let room = (bottom - 4 - nameHeight - listTop - 2 * rowHeight) / 16
    let path = target s
    if room < 1 then canvas.Text margin top coral (clip cols "Enlarge window to continue.")
    else
        let mutable source: string[] = [||]
        let mutable lines: string[] = [||]
        match path with
        | Some path ->
            source <- wrap cols (sourceText s)
            lines <- wrap cols (exactPath path)
        | None -> ()
        let fits = source.Length + lines.Length <= room
        let height = if path.IsNone || not fits then 16 else (source.Length + lines.Length) * 16
        let pathTop = bottom - height
        let rows = (pathTop - nameHeight - 4 - listTop) / rowHeight
        let total = s.Entries.Length
        s.Rows <- rows
        if s.Selected >= 0 then s.First <- max (s.Selected - rows + 1) (min s.First s.Selected)
        s.First <- max 0 (min (total - rows) s.First)
        paintPlace s canvas top rows
        canvas.Fill 0 (listTop - 2) canvas.Width 1 border
        for i = s.First to min total (s.First + rows) - 1 do
            paintRow s canvas (listTop + (i - s.First) * rowHeight) i
        if total = 0 then
            let empty =
                if s.Sources.Length = 0 then "No locations were offered. Cancel to return."
                elif s.Loaded then "This folder is empty."
                else "Location unavailable. F5 retries."
            canvas.Text margin (listTop + 1) muted (clip cols empty)
        if saving s then paintName s canvas (pathTop - nameHeight)
        if path.IsNone then
            canvas.Text margin pathTop muted (if saving s then "No destination yet" else "Nothing selected")
        elif fits then
            paintTarget canvas pathTop source lines
            s.Ready <- true
        else canvas.Text margin pathTop coral (clip cols enlarge)
        paintStatus s canvas (browseHint s path)
    paintFooter s canvas (actionLabel s.Request) aqua smoke s.Ready (s.Focus = Action) (fun () -> act s)

let paint (s: State) (canvas: Canvas) =
    let w = canvas.Width
    let h = canvas.Height
    s.Hits <- ResizeArray<Hit>()
    s.Ready <- false
    canvas.Fill 0 0 w h ground
    if s.Finished then canvas.Text margin margin bright s.Note
    elif w < 272 || h < 140 then
        canvas.Text 4 4 coral "Enlarge window"
        canvas.Text 4 22 muted "Esc cancels"
    else
        canvas.Fill 0 0 w 26 smoke
        canvas.Fill 0 25 w 1 border
        canvas.Text margin 5 aqua (title s.Request)
        canvas.Text (w - margin - 88) 5 muted "Esc cancels"
        let requester = wrap ((w - 2 * margin) / 8) ("Requested by " + s.Requester)
        let top = 34 + requester.Length * 16
        // An overlong requester leaves no room below, which blocks consent.
        if top + 44 > footerTop canvas - 24 then
            canvas.Text margin 30 coral "Enlarge window to continue."
            paintFooter s canvas (actionLabel s.Request) aqua smoke false false (fun () -> ())
        else
            for i = 0 to requester.Length - 1 do canvas.Text margin (30 + i * 16) bright requester.[i]
            match s.Replacing with
            | Some path -> paintReplace s canvas top path
            | None -> paintBrowse s canvas top
    s.Shown <- true

// ---- Input ------------------------------------------------------------------

let private moveFocus (s: State) delta =
    let order =
        if s.Replacing.IsSome then [| Back; Replace; Cancel |]
        elif saving s then [| Files; NameBox; Action; Cancel |]
        else [| Files; Action; Cancel |]
    let mutable at = 0
    for i = 0 to order.Length - 1 do
        if order.[i] = s.Focus then at <- i
    s.Focus <- order.[(at + order.Length + delta) % order.Length]

let private pick (s: State) i =
    let last = s.Entries.Length - 1
    if last < 0 then false
    else
        s.Selected <- max 0 (min last i)
        true

let private step (s: State) delta = pick s (if s.Selected < 0 then s.First else s.Selected + delta)

let private filesKey (s: State) code =
    match code with
    | 103 -> step s -1
    | 108 -> step s 1
    | 104 -> step s (0 - max 1 s.Rows)
    | 109 -> step s (max 1 s.Rows)
    | 102 -> pick s 0
    | 107 -> pick s (s.Entries.Length - 1)
    | 105 -> nextSource s -1; true
    | 106 -> nextSource s 1; true
    | 14 -> parent s; true
    | _ -> false

let private nameKey (s: State) code shift =
    if code = 14 then
        s.FileName <- s.FileName.Substring(0, max 0 (s.FileName.Length - 1))
        true
    else
        match KeyMap.translate (code + 8) shift with
        | Some k when k.Length = 1 ->
            if not (nameChar k.[0]) then s.Note <- "Names cannot contain / or \\."
            elif s.FileName.Length >= VfsScope.maxSegmentLen then s.Note <- "This name is at its maximum length."
            else s.FileName <- s.FileName + k
            true
        | _ -> false

let private activate (s: State) =
    match s.Focus with
    | Files ->
        if s.Selected >= 0 then
            let entry = s.Entries.[s.Selected]
            if entry.Kind = VfsScope.Dir then openFolder s entry
            elif saving s then useName s entry
            elif s.Request <> Powerbox.OpenFolder then act s
    | NameBox | Action -> act s
    | Cancel -> dismiss s
    | Back -> back s
    | Replace -> replace s

let key (s: State) code mods =
    let plain = (mods &&& 0xDD) = 0
    let shift = (mods &&& 0x22) <> 0
    if s.Finished then false
    elif code = 1 then
        dismiss s
        true
    elif code = 28 || code = 96 then
        if plain && s.Shown then
            s.Note <- ""
            activate s
            changed s
            true
        else false
    else
        let noted = s.Note.Length > 0
        s.Note <- ""
        let acted =
            if not plain then false
            elif code = 15 then
                moveFocus s (if shift then -1 else 1)
                true
            elif s.Replacing.IsSome then false
            elif code = 63 then
                visit s s.Source s.Dir
                true
            elif s.Focus = Files then filesKey s code
            elif s.Focus = NameBox then nameKey s code shift
            else false
        if acted || noted then changed s
        acted || noted

// Act on the press, never on a release: the host also reports a release when
// focus is lost. A press counts only against the regions now on screen.
let pointer (s: State) x y down =
    let pressed = down && not s.Down
    s.Down <- down
    if not pressed || s.Finished || not s.Shown then false
    else
        let mutable found = -1
        for i = 0 to s.Hits.Count - 1 do
            let r = s.Hits.[i]
            if x >= r.X && x < r.X + r.W && y >= r.Y && y < r.Y + r.H then found <- i
        if found < 0 then false
        else
            s.Note <- ""
            s.Hits.[found].Do ()
            changed s
            true

let finished (s: State) = s.Finished

let create (prompt: PowerboxService.Prompt) : State =
    let request = PowerboxService.kind prompt
    let s =
        { Prompt = prompt
          Request = request
          Requester = exact (PowerboxService.requester prompt)
          Sources = PowerboxService.sources prompt
          Source = 0; Dir = ""; Loaded = false; Entries = [||]; Selected = -1; First = 0; Rows = 1
          FileName = ""; Focus = (if request = Powerbox.SaveAs then NameBox else Files)
          Replacing = None; Note = ""; Finished = false
          Shown = false; Ready = false; Down = false; Hits = ResizeArray<Hit>() }
    visit s 0 ""
    s
