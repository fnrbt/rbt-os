module EditorApp

open AppCanvas
open Editor
open Editor.Rope
open Editor.Editing
open Rbt.Stdlib

let private sample = "module Scratch\n\n// Try changing the list or the greeting.\nlet greet name =\n    printfn \"Hello, %s!\" name\n\nlet names = [ \"Ada\"; \"Grace\"; \"Linus\" ]\nfor name in names do\n    greet name\n\nlet squares =\n    [ 1 .. 10 ] |> List.map (fun x -> x * x)\n"

// The host supplies the ink and its metrics. Layout, scrolling and hit testing
// below are shared by the standalone pixel console and Development's shaped
// text. Every Code glyph occupies one cell; Body and Strong are proportional.
type Face = Code | Body | Strong

type Metrics =
    { Cell: int
      Row: int
      Baseline: int // from the top of a row
      Measure: Face -> string -> int }

// Ink takes the left edge and the baseline. Colors are XRGB.
type Painter =
    { W: int
      H: int
      Box: int -> int -> int -> int -> int -> unit
      Round: int -> int -> int -> int -> int -> int -> unit
      Ink: Face -> int -> int -> int -> string -> unit }

// As AppCanvas.App, plus Scroll by a number of lines. Revision changes with
// every attach, edit, undo and redo, but not with the caret, selection or search.
// CopySelection and PasteTarget serve the host's explicit clipboard, never the
// private one. A target applies only to the revision and selection it was
// requested for, and returns false without any change otherwise.
type View =
    { Draw: Painter -> unit
      Revision: unit -> int
      Key: int -> int -> bool
      Pointer: int -> int -> bool -> bool
      Scroll: int -> bool
      CopySelection: unit -> byte[] option
      PasteTarget: unit -> (byte[] -> bool) option }

let console: Metrics =
    { Cell = 8; Row = 18; Baseline = 14; Measure = (fun _ (s: string) -> s.Length * 8) }

// The console font is eight by sixteen, and is placed by its top edge.
let private consolePainter (canvas: Canvas) : Painter =
    { W = canvas.Width
      H = canvas.Height
      Box = canvas.Fill
      Round = (fun x y w h _ color -> canvas.Fill x y w h color)
      Ink = (fun _ x y color s -> canvas.Text x (y - 13) color s) }

// Smoky ink surfaces, cool text and a single aqua accent.
let private smoke = 0x0D1520
let private ground = 0x121C28
let private raised = 0x203044
let private lifted = 0x2B4059
let private border = 0x2A3B4E
let private currentRow = 0x192636
let private selected = 0x24506A
let private bright = 0xDCE6EF
let private muted = 0x8DA2B5
let private aqua = 0x74D3D4
let private coral = 0xF3A69C
let private amber = 0xE0C193

let private bar = 28
let private barBase = 19
let private textY = bar + 4
let private tabCells = 4
let private maxLength = documentBytes - stateHeaderBytes
let private maxTransfer = 65536

type private Prompt = Closed | Find | FindForReplace | Replacement | LineNumber

type private State =
    { Name: string
      Language: string
      Keywords: string[]
      mutable Doc: Rope
      mutable Revision: int
      mutable Document: Store option
      mutable Status: string
      mutable Prompt: Prompt
      mutable Query: string
      mutable Pattern: Text.Literal option
      mutable ReplacementText: string
      mutable Number: string
      mutable Info: string
      mutable Sel: Selection
      mutable Clipboard: Rope
      History: History.History<UndoEntry>
      mutable Dragging: bool
      mutable FirstLine: int
      mutable FirstCell: int
      mutable Rows: int
      mutable Cols: int
      mutable TextX: int
      // Scrolling leaves the caret behind until the next key or click.
      mutable Reveal: bool
      // One visible line, reused while painting.
      mutable Chars: char[]
      mutable Colors: int[]
      Metrics: Metrics }

// Stream ASCII leaves straight into the outgoing grant. The history
// ring continues to share branches even while autosave is enabled.
let rec private write dest offset doc =
    match doc with
    | Rope.Leaf(text, _, _) -> dest offset text
    | Rope.Node(left, right, _, _, _) ->
        write dest offset left
        write dest (offset + Rope.length left) right

let private flatten doc =
    let bytes = Array.zeroCreate<byte> (Rope.length doc)
    let copy offset (leaf: string) =
        for i = 0 to leaf.Length - 1 do bytes.[offset + i] <- byte leaf.[i]
    write copy 0 doc
    bytes

let private save state =
    match state.Document with
    | None -> ()
    | Some document ->
        let ok = document.Save (Rope.length state.Doc) (fun dest -> write dest.Text 0 state.Doc)
        state.Status <- if ok then "Saved" else "Unsaved"
    true

let private attach state document =
    // Before loading, so that no earlier paste target outlives the old document.
    state.Revision <- state.Revision + 1
    state.Document <- Some document
    let loaded =
        document.Load (fun source ->
            match source.Text () with
            | Some text -> state.Doc <- Rope.ofString text; true
            | None -> false)
    state.Status <- if loaded then "Restored" else "New"

// The history ring retains shared rope branches, never flattened copies of
// the document. An edit after undo drops the abandoned redo branch.
let private commit state edit =
    if Rope.length edit.DocAfter > maxLength then state.Status <- "Too large"; true
    else
        History.push state.History edit
        state.Doc <- edit.DocAfter
        state.Revision <- state.Revision + 1
        state.Sel <- edit.SelAfter
        save state

let private restore state redo =
    let item = if redo then History.tryForward state.History else History.tryBack state.History
    match item with
    | None -> false
    | Some edit ->
        state.Doc <- if redo then edit.DocAfter else edit.DocBefore
        state.Revision <- state.Revision + 1
        state.Sel <- if redo then edit.SelAfter else edit.SelBefore
        save state

let private insert state content = commit state (replaceSelection state.Doc state.Sel content)

let private transferable c = c = '\t' || c = '\n' || c = '\r' || (c >= ' ' && c <= '~')

let private busy state = state.Prompt <> Closed || state.Dragging

let private copySelection state =
    if busy state || selIsEmpty state.Sel then None
    else
        let doc = selectedRope state.Doc state.Sel
        let n = Rope.length doc
        if n < 1 || n > maxTransfer then None
        else
            let mutable i = 0
            while i < n && transferable (Rope.charAt i doc) do i <- i + 1
            if i = n then Some (flatten doc) else None

// Equal revisions mean equal text, so equal cursors select the same range.
let private paste state revision (target: Selection) (data: byte[]) =
    let sel = state.Sel
    let n = data.Length
    if busy state || state.Revision <> revision || n < 1 || n > maxTransfer then false
    elif sel.Anchor.Line <> target.Anchor.Line || sel.Anchor.Col <> target.Anchor.Col then false
    elif sel.Focus.Line <> target.Focus.Line || sel.Focus.Col <> target.Focus.Col then false
    else
        let lo, hi = selOrdered sel
        let replaced = cursorToOffset state.Doc hi - cursorToOffset state.Doc lo
        if Rope.length state.Doc - replaced + n > maxLength then false
        else
            let chars = Array.zeroCreate<char> n
            let mutable valid = true
            for i = 0 to n - 1 do
                let c = char (int data.[i])
                if not (transferable c) then valid <- false
                chars.[i] <- c
            if not valid then false
            else
                state.Reveal <- true
                insert state (Rope.ofString (System.String(chars)))

let private pasteTarget state =
    if busy state then None
    else
        let revision = state.Revision
        let target = state.Sel
        Some (fun data -> paste state revision target data)

let private beginPrompt state prompt =
    state.Prompt <- prompt
    state.Info <- ""
    state.Dragging <- false
    if prompt = LineNumber then state.Number <- ""
    elif prompt = Find || prompt = FindForReplace then
        state.Query <- ""
        state.Pattern <- None
        state.ReplacementText <- ""
    true

let private literal state =
    match state.Pattern with
    | Some pattern -> pattern
    | None ->
        let pattern = Text.literal state.Query
        state.Pattern <- Some pattern
        pattern

// Search the rope in place. On wrap, include matches which straddle the
// original cursor. A repeated search skips the currently selected match.
let private search state backward =
    if state.Query.Length = 0 then state.Info <- "Enter text"
    else
        let doc = state.Doc
        let pattern = literal state
        let read i = Rope.charAt i doc
        let lo, hi = selOrdered state.Sel
        let n = Rope.length doc
        let found =
            if backward then Text.lastIndexOf pattern read 0 (cursorToOffset doc lo)
            else Text.indexOf pattern read (cursorToOffset doc hi) n
        let pos =
            if found >= 0 then found
            elif backward then Text.lastIndexOf pattern read 0 n
            else Text.indexOf pattern read 0 n
        if pos < 0 then state.Info <- "Not found"
        else
            state.Info <- if found < 0 then "Wrapped" else ""
            state.Sel <- { Anchor = offsetToCursor doc pos; Focus = offsetToCursor doc (pos + state.Query.Length) }
    true

let private isMatch state =
    let lo, hi = selOrdered state.Sel
    let start = cursorToOffset state.Doc lo
    let stop = cursorToOffset state.Doc hi
    let read i = Rope.charAt i state.Doc
    stop > start && stop - start = state.Query.Length &&
    Text.indexOf (literal state) read start stop = start

let private replaceOne state =
    if not (isMatch state) then search state false
    elif Rope.length state.Doc - state.Query.Length + state.ReplacementText.Length > maxLength then
        state.Info <- "Result too large"
        true
    else
        insert state (Rope.ofString state.ReplacementText) |> ignore
        search state false

// Work on the original text only, sharing both untouched spans and the
// replacement. Commit a single undo entry and a single document write.
let private replaceAll state =
    let size = state.Query.Length
    if size = 0 then state.Info <- "Enter text"
    else
        let doc = state.Doc
        let n = Rope.length doc
        let pattern = literal state
        let read i = Rope.charAt i doc
        let replacement = Rope.ofString state.ReplacementText
        let mutable result = Rope.empty
        let mutable count = 0
        let mutable first = 0
        let mutable pos = Text.indexOf pattern read 0 n
        while pos >= 0 && Rope.length result <= maxLength do
            if pos > first then result <- Rope.concat result (Rope.slice first (pos - first) doc)
            result <- Rope.concat result replacement
            count <- count + 1
            first <- pos + size
            pos <- Text.indexOf pattern read first n
        if count = 0 then state.Info <- "Not found"
        elif Rope.length result + n - first > maxLength then state.Info <- "Result too large"
        else
            let endPos = offsetToCursor result (Rope.length result)
            if first < n then result <- Rope.concat result (Rope.slice first (n - first) doc)
            commit state { DocBefore = doc; SelBefore = state.Sel; DocAfter = result
                           SelAfter = { Anchor = endPos; Focus = endPos } } |> ignore
            state.Info <- string count + " replaced"
    true

let private promptKey state (k: string) ctrl shift =
    match k with
    | "Escape" -> beginPrompt state Closed
    | "Tab" when state.Prompt <> LineNumber ->
        state.Prompt <- if state.Prompt = Replacement then FindForReplace else Replacement
        state.Info <- ""
        if state.Prompt = Replacement && not (isMatch state) then search state false else true
    | "Enter" ->
        match state.Prompt with
        | LineNumber ->
            match Text.tryDecimal state.Number with
            | Some line when line >= 1 && line <= Rope.totalLines state.Doc ->
                state.Sel <- collapsedCursor (line - 1) 0
                beginPrompt state Closed
            | _ -> state.Info <- "Invalid line"; true
        | Replacement -> if ctrl then replaceAll state else replaceOne state
        | FindForReplace ->
            if state.Query.Length > 0 then state.Prompt <- Replacement
            search state shift
        | _ -> search state shift
    | _ when not ctrl && (k = "Backspace" || k.Length = 1) ->
        let edit (text: string) =
            if k = "Backspace" then text.Substring(0, max 0 (text.Length - 1))
            elif text.Length < 128 then text + k
            else text
        state.Info <- ""
        match state.Prompt with
        | LineNumber -> state.Number <- edit state.Number
        | Replacement -> state.ReplacementText <- edit state.ReplacementText
        | _ -> state.Query <- edit state.Query; state.Pattern <- None
        true
    | _ -> false

let private key state code mods =
    state.Reveal <- true
    let ctrl = (mods &&& 0x11) <> 0
    let shift = (mods &&& 0x22) <> 0
    // X11 keycodes are evdev codes plus eight. Keep shortcut letters lower
    // case when Shift is held (notably Ctrl+Shift+Z).
    if (mods &&& 0xCC) <> 0 then false
    elif code = 61 && state.Query.Length > 0 && state.Prompt <> LineNumber then search state shift
    else
        match KeyMap.translate (code + 8) (shift && not ctrl) with
        | None -> false
        | Some k ->
            match k with
            | "f" when ctrl -> beginPrompt state Find
            | "h" when ctrl -> beginPrompt state FindForReplace
            | "g" when ctrl -> beginPrompt state LineNumber
            | "s" when ctrl -> save state
            | _ when state.Prompt <> Closed -> promptKey state k ctrl shift
            | "z" when ctrl -> restore state shift
            | "y" when ctrl -> restore state true
            | "a" when ctrl -> state.Sel <- selectAll state.Doc; true
            | "c" | "x" when ctrl ->
                if selIsEmpty state.Sel then false
                else
                    state.Clipboard <- selectedRope state.Doc state.Sel
                    k = "x" && insert state Rope.empty
            | "v" when ctrl -> Rope.length state.Clipboard > 0 && insert state state.Clipboard
            | "Backspace" | "Delete" ->
                match erase state.Doc state.Sel (k = "Backspace") ctrl with
                | Some edit -> commit state edit
                | None -> false
            | "Enter" -> insert state (Rope.ofString "\n")
            | "Tab" -> insert state (Rope.ofString "    ")
            | _ when k.Length = 1 && not ctrl -> insert state (Rope.ofString k)
            | _ ->
                match navigate state.Doc state.Sel k shift ctrl (max 1 (state.Rows - 1)) with
                | Some next -> state.Sel <- next; true
                | None -> false

// Columns count characters. Cells also count the blanks up to a tab stop.
let private advance cell c = if c = '\t' then tabCells - cell % tabCells else 1

let private cellAt doc start col =
    let mutable cell = 0
    for i = start to start + col - 1 do cell <- cell + advance cell (Rope.charAt i doc)
    cell

// The nearest boundary between characters to a pixel offset within the line.
let private columnAt state line x =
    let start = Rope.lineStartOffset line state.Doc
    let length = Rope.lineEndOffset line state.Doc - start
    let mutable col = 0
    let mutable cell = 0
    let mutable moving = true
    while moving && col < length do
        let next = cell + advance cell (Rope.charAt (start + col) state.Doc)
        if 2 * x >= (cell + next) * state.Metrics.Cell then
            cell <- next
            col <- col + 1
        else moving <- false
    col

let private pointer state x y down =
    if not down then state.Dragging <- false; false
    elif not state.Dragging && (y < textY || y >= textY + state.Rows * state.Metrics.Row) then false
    else
        // Dragging beyond an edge reveals one more line or column at a time.
        let row = if y < textY then -1 else min state.Rows ((y - textY) / state.Metrics.Row)
        let line = max 0 (min (Rope.totalLines state.Doc - 1) (state.FirstLine + row))
        let left = if x < state.TextX then -state.Metrics.Cell else x - state.TextX
        let col = columnAt state line (state.FirstCell * state.Metrics.Cell + left)
        let pos = clampCursor state.Doc { Line = line; Col = col }
        let anchor = if state.Dragging then state.Sel.Anchor else pos
        state.Prompt <- Closed
        state.Dragging <- true
        state.Reveal <- true
        state.Sel <- { Anchor = anchor; Focus = pos }
        true

let private scroll state lines =
    let last = max 0 (Rope.totalLines state.Doc - state.Rows)
    let first = max 0 (min last (state.FirstLine + lines))
    if first = state.FirstLine then false
    else
        state.FirstLine <- first
        state.Reveal <- false
        true

// The document and the editor keymap share the printable ASCII range.
// Scan from the left edge of the line, even when horizontally scrolled, so
// that quotes and comments opened off-screen retain their colour.
let private fsharpKeywords =
    [| "let"; "in"; "rec"; "and"; "if"; "then"; "else"; "elif"; "match"; "with"; "when"
       "for"; "do"; "while"; "to"; "fun"; "function"; "open"; "module"; "namespace"; "type"
       "of"; "member"; "mutable"; "true"; "false"; "yield"; "return"; "try"; "finally" |]

let private cKeywords =
    [| "auto"; "break"; "case"; "char"; "const"; "continue"; "default"; "do"; "double"
       "else"; "enum"; "extern"; "float"; "for"; "goto"; "if"; "inline"; "int"; "long"
       "register"; "restrict"; "return"; "short"; "signed"; "sizeof"; "static"; "struct"
       "switch"; "typedef"; "union"; "unsigned"; "void"; "volatile"; "while"; "_Bool" |]

let private identifier c =
    (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c = '_' || c = '\'' || (c >= '0' && c <= '9')

let private keyword (keywords: string[]) doc pos count =
    let mutable found = false
    let mutable i = 0
    while i < keywords.Length && not found do
        let word = keywords.[i]
        if word.Length = count then
            let mutable j = 0
            while j < count && Rope.charAt (pos + j) doc = word.[j] do j <- j + 1
            found <- j = count
        i <- i + 1
    found

// Lex into cells first, then draw each stretch of one color as a single run.
let private paintLine (p: Painter) state y start length cols =
    let doc = state.Doc
    let chars = state.Chars
    let colors = state.Colors
    let limit = state.FirstCell + cols
    for i = 0 to cols - 1 do chars.[i] <- ' '
    let mutable col = 0
    let mutable cell = 0
    while col < length && cell < limit do
        let first = col
        // A character fills at least one cell, so none past stop is visible.
        let stop = min length (first + limit - cell)
        let c = Rope.charAt (start + first) doc
        col <- col + 1
        let mutable color = 0xA6B8C8
        if c = '/' && col < length && Rope.charAt (start + col) doc = '/' then
            color <- 0x7D95A8
            col <- stop
        elif c = '"' then
            color <- 0xA5D9BC
            let mutable quoted = true
            while col < stop && quoted do
                let ch = Rope.charAt (start + col) doc
                if ch = '"' then quoted <- false
                elif ch = '\\' then col <- col + 1
                col <- col + 1
        elif identifier c then
            while col < length && identifier (Rope.charAt (start + col) doc) do col <- col + 1
            if c >= '0' && c <= '9' then color <- amber
            elif keyword state.Keywords doc (start + first) (col - first) then color <- 0x86BDF7
            else color <- bright
        for i = first to min col stop - 1 do
            let ch = Rope.charAt (start + i) doc
            if cell >= state.FirstCell && cell < limit && ch > ' ' && ch <= '~' then
                chars.[cell - state.FirstCell] <- ch
                colors.[cell - state.FirstCell] <- color
            cell <- cell + advance cell ch
    let baseline = y + state.Metrics.Baseline
    let mutable i = 0
    while i < cols do
        if chars.[i] = ' ' then i <- i + 1
        else
            // Join words across one blank; longer gaps start another run.
            let first = i
            let color = colors.[first]
            let mutable last = i
            let mutable joined = true
            while joined && i < cols do
                if chars.[i] = ' ' then joined <- i - last < 2
                elif colors.[i] = color then last <- i
                else joined <- false
                if joined then i <- i + 1
            let run = System.String(Array.sub chars first (last - first + 1))
            p.Ink Code (state.TextX + first * state.Metrics.Cell) baseline color run

let private reveal first count pos = max 0 (max (pos - count + 1) (min first pos))

// The longest prefix that fits, with an ellipsis if there is room for one.
let private fit (m: Metrics) face width (s: string) =
    if width <= 0 then ""
    elif m.Measure face s <= width then s
    else
        let dots = m.Measure face "..."
        let mark = if width >= 3 * dots then "..." else ""
        let room = if mark.Length > 0 then width - dots else width
        let mutable a = 0
        let mutable b = s.Length
        while a < b do
            let mid = (a + b + 1) / 2
            if m.Measure face (s.Substring(0, mid)) <= room then a <- mid else b <- mid - 1
        s.Substring(0, a) + mark

// A prompt shows the end of its value, where the caret is.
let private fitEnd (m: Metrics) face width (s: string) =
    let mutable a = 0
    let mutable b = s.Length
    while a < b do
        let mid = (a + b) / 2
        if m.Measure face (s.Substring(mid, s.Length - mid)) <= width then b <- mid else a <- mid + 1
    s.Substring(a, s.Length - a)

let private thumb (p: Painter) y height first rows total =
    if total > rows && height > 24 then
        let size = max 20 (height * rows / total)
        p.Round (p.W - 8) (y + (height - size) * first / (total - rows)) 4 size 2 lifted

let private paint state (p: Painter) =
    let m = state.Metrics
    let w = p.W
    let footer = p.H - bar
    let focus = state.Sel.Focus
    let total = Rope.totalLines state.Doc
    let widest = string total
    let digits = max 3 widest.Length
    let textX = 28 + digits * m.Cell
    let cols = max 1 ((w - textX - 14) / m.Cell)
    let rows = max 1 ((footer - textY) / m.Row)
    let caret = cellAt state.Doc (Rope.lineStartOffset focus.Line state.Doc) focus.Col
    state.TextX <- textX
    state.Rows <- rows
    if state.Chars.Length < cols then
        state.Chars <- Array.zeroCreate<char> cols
        state.Colors <- Array.zeroCreate<int> cols
    // Added width uncovers text to the left; the right edge stays put.
    if cols > state.Cols then state.FirstCell <- max 0 (state.FirstCell - (cols - state.Cols))
    state.Cols <- cols
    if state.Reveal then
        state.FirstLine <- reveal state.FirstLine rows focus.Line
        state.FirstCell <- reveal state.FirstCell cols caret
    state.FirstLine <- min (max 0 (total - rows)) state.FirstLine
    p.Box 0 0 w p.H ground
    p.Box 0 0 w bar smoke
    p.Box 0 (bar - 1) w 1 border
    if state.Prompt = Closed then
        let name = fit m Strong (w - 32) state.Name
        let width = m.Measure Strong name
        p.Box 0 0 (width + 32) bar ground
        p.Box 0 0 (width + 32) 2 aqua
        p.Ink Strong 16 barBase bright name
        let hint x = w - 16 - m.Measure Body x
        let full = "Ctrl+F Find     Ctrl+H Replace     Ctrl+G Line"
        let brief = "Ctrl+F Find   Ctrl+H Replace"
        let shown = if hint full >= width + 56 then full else brief
        if hint shown >= width + 56 then p.Ink Body (hint shown) barBase muted shown
    else
        let field x right (label: string) (value: string) focused =
            p.Ink Body x barBase (if focused then aqua else muted) label
            let left = x + m.Measure Body label + 8
            if right - left >= 24 then
                p.Round left 3 (right - left) (bar - 6) 4 (if focused then lifted else raised)
                let shown = fitEnd m Body (right - left - 18) value
                p.Ink Body (left + 8) barBase bright shown
                if focused then p.Box (left + 9 + m.Measure Body shown) 7 2 14 aqua
        match state.Prompt with
        | LineNumber -> field 16 (min (w - 16) 220) "Line" state.Number true
        | Find -> field 16 (w - 16) "Find" state.Query true
        | _ ->
            field 16 (w / 2 - 8) "Find" state.Query (state.Prompt = FindForReplace)
            field (w / 2 + 8) (w - 16) "To" state.ReplacementText (state.Prompt = Replacement)
    let lo, hi = selOrdered state.Sel
    for line = state.FirstLine to min total (state.FirstLine + rows) - 1 do
        let y = textY + (line - state.FirstLine) * m.Row
        let current = line = focus.Line
        if current then p.Box 0 y w m.Row currentRow
        let number = string (line + 1)
        p.Ink Code (12 + (digits - number.Length) * m.Cell) (y + m.Baseline) (if current then aqua else 0x74899C) number
        let start = Rope.lineStartOffset line state.Doc
        let length = Rope.lineEndOffset line state.Doc - start
        if line >= lo.Line && line <= hi.Line then
            let a = if line = lo.Line then cellAt state.Doc start lo.Col else 0
            // A selected line break shows as one more cell.
            let b = if line = hi.Line then cellAt state.Doc start hi.Col else 1 + cellAt state.Doc start length
            let left = max 0 (a - state.FirstCell)
            let right = min cols (b - state.FirstCell)
            if right > left then p.Box (textX + left * m.Cell) y ((right - left) * m.Cell) m.Row selected
        paintLine p state y start length cols
        let x = caret - state.FirstCell
        if current && x >= 0 && x <= cols then p.Box (textX + x * m.Cell) (y + 1) 2 (m.Row - 2) aqua
    thumb p textY (footer - textY) state.FirstLine rows total
    p.Box 0 footer w bar smoke
    p.Box 0 footer w 1 border
    let baseline = footer + barBase
    let status = fit m Body (w / 3) state.Status
    let right = w - 16 - m.Measure Body status
    p.Ink Body right baseline muted status
    if state.Prompt <> Closed then
        let hint =
            if state.Info.Length > 0 then state.Info
            elif state.Prompt = LineNumber then "Enter go   Esc cancel"
            elif state.Prompt = Replacement then "Enter replace   Ctrl+Enter all   Tab find"
            else "Enter next   Shift+Enter previous   Tab replace"
        p.Ink Body 16 baseline (if state.Info.Length > 0 then bright else muted) (fit m Body (right - 32) hint)
    else
        p.Ink Strong 16 baseline aqua state.Language
        let x = 32 + m.Measure Strong state.Language
        let place = "Line " + string (focus.Line + 1) + ", column " + string (focus.Col + 1)
        p.Ink Body x baseline bright (fit m Body (right - x - 16) place)

let private init (metrics: Metrics) (name: string) source =
    let n = name.Length
    let isC = n >= 2 && name.[n - 2] = '.' && (name.[n - 1] = 'c' || name.[n - 1] = 'h')
    let state =
        { Name = name; Doc = Rope.ofString source; Revision = 0; Sel = collapsedCursor 0 0; Clipboard = Rope.empty
          Language = if isC then "C" else "F#"
          Keywords = if isC then cKeywords else fsharpKeywords
          Document = None; Status = "In memory"
          Prompt = Closed; Query = ""; Pattern = None; ReplacementText = ""; Number = ""; Info = ""
          History = History.create 200
          Dragging = false; FirstLine = 0; FirstCell = 0; Rows = 1; Cols = 1; TextX = 28 + 3 * metrics.Cell
          Reveal = true; Chars = [||]; Colors = [||]; Metrics = metrics }
    state

let private createState () = init console "Scratch.fsx" sample

let private createApp state : App =
    let draw canvas = paint state (consolePainter canvas)
    { Attach = attach state; Paint = draw; Key = key state; Pointer = pointer state }

let private createView state : View =
    { Draw = paint state; Revision = (fun () -> state.Revision)
      Key = key state; Pointer = pointer state; Scroll = scroll state
      CopySelection = (fun () -> copySelection state)
      PasteTarget = (fun () -> pasteTarget state) }

let create () : App = createApp (createState ())

// Both share one document, for hosts which also offer an explicit clipboard.
let createWithView () : struct (App * View) =
    let state = createState ()
    struct (createApp state, createView state)

// Build from an immutable snapshot only when explicitly requested, not on
// every keystroke. Keep the normal editor's history, selection and search.
let workspace metrics name source =
    let state = init metrics name source
    state.Status <- ""
    let snapshot () = flatten state.Doc
    struct (createView state, snapshot)

// The Development window around a workspace: command buttons, the editor and
// compiler output. The caller runs the commands and owns the pixels. Without
// a compiler only Save remains, and its result is shown beside the button.
module Workbench =
    let toolbarArea = 1
    let codeArea = 2
    let outputArea = 4
    let all = 7

    type Board =
        { View: View
          Metrics: Metrics
          Place: string
          Commands: int // 3, or 1 for an editor without build, run and output
          mutable Width: int
          mutable Height: int
          mutable Split: int
          mutable Dirty: int
          ButtonX: int[]
          ButtonW: int[]
          mutable Compact: bool
          mutable Hover: int
          mutable Held: bool
          mutable Message: string
          mutable Failed: bool
          mutable Working: bool
          mutable Lines: string[]
          mutable Top: int }

    let private toolbar = 40
    let private margin = 16
    let private gap = 8
    let private outputHead = 30

    // Commands are indices: 0 Save, 1 Build, 2 Run.
    let private labels = [| "Save"; "Build"; "Run" |]
    let private shortcuts = [| "Ctrl+S"; "F6"; "F5" |]

    let private mark (b: Board) mask = b.Dirty <- b.Dirty ||| mask

    let hasOutput (b: Board) = b.Commands > 1

    // Prefer to break after a blank. No line is ever wider than the columns.
    let wrap columns (source: string) =
        let lines = ResizeArray<string>()
        let line = Array.create columns ' '
        let mutable n = 0
        let mutable space = 0 // cells up to and including the last blank
        for i = 0 to source.Length - 1 do
            let c = source.[i]
            if c = '\n' then
                lines.Add(System.String(Array.sub line 0 n))
                n <- 0
                space <- 0
            elif c <> '\r' then
                let ch = if c = '\t' then ' ' else c
                let width = advance n c
                for k = 1 to width do
                    let full = n = columns
                    if full then
                        let used = if ch = ' ' || space = 0 then n else space
                        lines.Add(System.String(Array.sub line 0 used))
                        for j = used to n - 1 do line.[j - used] <- line.[j]
                        n <- n - used
                        space <- 0
                    // The blank at a break is not carried to the next line.
                    if not (full && ch = ' ') then
                        line.[n] <- ch
                        n <- n + 1
                        if ch = ' ' then space <- n
        if n > 0 then lines.Add(System.String(Array.sub line 0 n))
        lines.ToArray()

    let private outputRows (b: Board) = max 0 ((b.Height - b.Split - outputHead - 6) / b.Metrics.Row)
    let private lastTop (b: Board) = max 0 (b.Lines.Length - outputRows b)

    let private flow (b: Board) =
        if hasOutput b then
            b.Lines <- wrap (max 1 ((b.Width - 2 * margin) / b.Metrics.Cell)) b.Message
            b.Top <- max 0 (min (lastTop b) b.Top)

    // Painting and hit testing share these rectangles. When narrow, drop the
    // shortcuts, and finally divide the width rather than leave the window.
    let resize (b: Board) width height =
        b.Width <- width
        b.Height <- height
        b.Split <- max toolbar (if hasOutput b then height - min 160 (height / 3) else height)
        let m = b.Metrics
        let last = b.Commands - 1
        let room = max 0 (width - 2 * margin - last * gap)
        // Give up the shortcut before the message beside it.
        let mutable wide = if hasOutput b then 0 else margin + 14 + m.Measure Body "Not saved: ..."
        let mutable narrow = 0
        for i = 0 to last do
            let label = m.Measure Strong labels.[i] + 24
            b.ButtonW.[i] <- label
            narrow <- narrow + label
            wide <- wide + label + 8 + m.Measure Body shortcuts.[i]
        b.Compact <- wide > room
        let mutable x = margin
        for i = 0 to last do
            if not b.Compact then b.ButtonW.[i] <- b.ButtonW.[i] + 8 + m.Measure Body shortcuts.[i]
            elif narrow > room then b.ButtonW.[i] <- room / b.Commands
            b.ButtonX.[i] <- x
            x <- x + b.ButtonW.[i] + gap
        b.Hover <- -1
        flow b
        mark b all

    let report (b: Board) failed message =
        b.Failed <- failed
        b.Working <- false
        b.Message <- message
        b.Top <- 0
        flow b
        mark b (if hasOutput b then outputArea else toolbarArea)

    let working (b: Board) message =
        report b false message
        b.Working <- true

    let private init metrics place commands view : Board =
        { View = view; Metrics = metrics; Place = place; Commands = commands
          Width = 0; Height = 0; Split = toolbar; Dirty = 0
          ButtonX = Array.zeroCreate<int> 3; ButtonW = Array.zeroCreate<int> 3; Compact = false
          Hover = -1; Held = false; Message = ""; Failed = false; Working = false
          Lines = [||]; Top = 0 }

    let create metrics place view = init metrics place 3 view

    // For hosts which can neither build nor run.
    let createEditor metrics view = init metrics "" 1 view

    let private buttonAt (b: Board) x y =
        let mutable hit = -1
        if y >= 6 && y < toolbar - 6 then
            for i = 0 to b.Commands - 1 do
                if x >= b.ButtonX.[i] && x < b.ButtonX.[i] + b.ButtonW.[i] then hit <- i
        hit

    // The command to run, or -1.
    let press (b: Board) x y =
        if y >= toolbar && y < b.Split then
            b.Held <- b.View.Pointer x (y - toolbar) true
            if b.Held then mark b codeArea
        buttonAt b x y

    let motion (b: Board) x y =
        if b.Held then
            if b.View.Pointer x (y - toolbar) true then mark b codeArea
        else
            let hover = buttonAt b x y
            if hover <> b.Hover then
                b.Hover <- hover
                mark b toolbarArea

    let release (b: Board) x y =
        if b.Held && b.View.Pointer x (y - toolbar) false then mark b codeArea
        b.Held <- false

    let scrollOutput (b: Board) lines =
        let top = max 0 (min (lastTop b) (b.Top + lines))
        if top <> b.Top then
            b.Top <- top
            mark b outputArea

    let wheel (b: Board) y lines =
        if y >= b.Split then scrollOutput b lines
        elif y >= toolbar && b.View.Scroll lines then mark b codeArea

    let key (b: Board) code mods = if b.View.Key code mods then mark b codeArea

    // Window rows covering the given areas, for damage and buffer repair.
    let band (b: Board) mask =
        let first =
            if mask &&& toolbarArea <> 0 then 0
            elif mask &&& codeArea <> 0 then toolbar
            else b.Split
        let stop =
            if mask &&& outputArea <> 0 then b.Height
            elif mask &&& codeArea <> 0 then b.Split
            else toolbar
        struct (min b.Height first, min b.Height stop)

    // Areas repaint separately, so nothing may spill into a neighbour. Text
    // which does not fit vertically is omitted rather than cut.
    let private region (p: Painter) top height : Painter =
        let limit = max 0 (min height (p.H - top))
        let box x y w h color =
            let left = max 0 x
            let right = min p.W (x + w)
            let first = max 0 y
            let stop = min limit (y + h)
            if right > left && stop > first then p.Box left (top + first) (right - left) (stop - first) color
        let round x y w h radius color =
            if x >= 0 && y >= 0 && w > 0 && h > 0 && x + w <= p.W && y + h <= limit then
                p.Round x (top + y) w h radius color
        let ink face x y color (s: string) =
            if s.Length > 0 && x < p.W && y >= 13 && y + 5 <= limit then p.Ink face x (top + y) color s
        { W = p.W; H = limit; Box = box; Round = round; Ink = ink }

    let private tone (b: Board) = if b.Failed then coral elif b.Working then amber else aqua

    // The dot keeps the state visible where the text no longer fits.
    let private paintMessage (b: Board) (p: Painter) =
        let left = b.ButtonX.[0] + b.ButtonW.[0] + margin
        let room = p.W - margin - left
        if b.Message.Length > 0 && room >= 6 then
            p.Round left 17 6 6 3 (tone b)
            if room >= 14 + 24 then
                p.Ink Body (left + 14) 25 (if b.Failed then coral else muted) (fit b.Metrics Body (room - 14) b.Message)

    let private paintToolbar (b: Board) (p: Painter) =
        let m = b.Metrics
        p.Box 0 0 p.W toolbar smoke
        p.Box 0 (toolbar - 1) p.W 1 border
        for i = 0 to b.Commands - 1 do
            let x = b.ButtonX.[i]
            let w = b.ButtonW.[i]
            let run = i = 2
            let hover = i = b.Hover
            let back =
                if run then (if hover then 0x93E3E2 else aqua)
                elif hover then lifted
                else raised
            p.Round x 6 w (toolbar - 12) 6 back
            let label = fit m Strong (w - 8) labels.[i]
            let width = m.Measure Strong label
            let left = if b.Compact then x + (w - width) / 2 else x + 12
            p.Ink Strong left 25 (if run then smoke else bright) label
            if not b.Compact then
                p.Ink Body (left + width + 8) 25 (if run then 0x24505A else 0xA3B7C8) shortcuts.[i]
        if hasOutput b then
            let x = p.W - margin - m.Measure Body b.Place
            if x >= b.ButtonX.[2] + b.ButtonW.[2] + 24 then p.Ink Body x 25 muted b.Place
        else paintMessage b p

    let private paintOutput (b: Board) (p: Painter) =
        let m = b.Metrics
        p.Box 0 0 p.W p.H smoke
        p.Box 0 0 p.W 1 border
        p.Ink Strong margin 20 bright "Output"
        let tone = tone b
        let word = if b.Failed then "Failed" elif b.Working then "Working" else "Ready"
        let x = margin + m.Measure Strong "Output" + 16
        let stop = x + 14 + m.Measure Body word
        if stop <= p.W - margin then
            p.Round x 12 6 6 3 tone
            p.Ink Body (x + 14) 20 tone word
        let rows = outputRows b
        let total = b.Lines.Length
        if rows > 0 && total > rows then
            let range = string (b.Top + 1) + "-" + string (min total (b.Top + rows)) + " of " + string total
            let hint = "PgUp / PgDn     " + range
            let left = p.W - margin - m.Measure Body hint
            if left >= stop + 24 then p.Ink Body left 20 muted hint
            thumb p outputHead (p.H - outputHead - 6) b.Top rows total
        let color = if b.Failed then coral else bright
        for i = 0 to min rows (total - b.Top) - 1 do
            p.Ink Code margin (outputHead + i * m.Row + m.Baseline) color b.Lines.[b.Top + i]

    let paint (b: Board) (p: Painter) mask =
        if mask &&& toolbarArea <> 0 then paintToolbar b (region p 0 toolbar)
        if mask &&& codeArea <> 0 then b.View.Draw (region p toolbar (b.Split - toolbar))
        if mask &&& outputArea <> 0 && hasOutput b then paintOutput b (region p b.Split (b.Height - b.Split))
