module EditorApp

open AppCanvas
open Editor
open Editor.Rope
open Editor.Editing
open Rbt.Stdlib

let private sample = "module Scratch\n\n// Try changing the list or the greeting.\nlet greet name =\n    printfn \"Hello, %s!\" name\n\nlet names = [ \"Ada\"; \"Grace\"; \"Linus\" ]\nfor name in names do\n    greet name\n\nlet squares =\n    [ 1 .. 10 ] |> List.map (fun x -> x * x)\n"

let private textX = 48
let private textY = 32
let private rowHeight = 18
let private statusHeight = 24
// A document grant is 64 KiB including the eight-byte AppState header.
let private maxLength = 65536 - 8

type private Prompt = Closed | Find | FindForReplace | Replacement | LineNumber

type private State =
    { mutable Doc: Rope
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
      mutable FirstCol: int
      mutable Rows: int
      Glyphs: string[] }

// Stream ASCII leaves straight into the outgoing grant. The history
// ring continues to share branches even while autosave is enabled.
let rec private write (dest: Writer) offset doc =
    match doc with
    | Rope.Leaf(text, _, _) -> dest.Text offset text
    | Rope.Node(left, right, _, _, _) ->
        write dest offset left
        write dest (offset + Rope.length left) right

let private save state =
    match state.Document with
    | None -> ()
    | Some document ->
        let ok = document.Save (Rope.length state.Doc) (fun dest -> write dest 0 state.Doc)
        state.Status <- if ok then "Saved" else "Unsaved"
    true

let private attach state document =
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
        state.Sel <- edit.SelAfter
        save state

let private restore state redo =
    let item = if redo then History.tryForward state.History else History.tryBack state.History
    match item with
    | None -> false
    | Some edit ->
        state.Doc <- if redo then edit.DocAfter else edit.DocBefore
        state.Sel <- if redo then edit.SelAfter else edit.SelBefore
        save state

let private insert state content = commit state (replaceSelection state.Doc state.Sel content)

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

let private pointer state x y down =
    if not down then state.Dragging <- false; false
    elif not state.Dragging && (y < textY || y >= textY + state.Rows * rowHeight) then false
    else
        let row = if y < textY then -1 else (y - textY) / rowHeight
        let col = if x < textX then -1 else (x - textX + 4) / 8
        let pos = clampCursor state.Doc { Line = state.FirstLine + row; Col = state.FirstCol + col }
        let anchor = if state.Dragging then state.Sel.Anchor else pos
        state.Prompt <- Closed
        state.Dragging <- true
        state.Sel <- { Anchor = anchor; Focus = pos }
        true

// The console font and the editor keymap share the printable ASCII range.
// Scan from the left edge of the line, even when horizontally scrolled, so
// that quotes and comments opened off-screen retain their colour.
let private keywords =
    [| "let"; "in"; "rec"; "and"; "if"; "then"; "else"; "elif"; "match"; "with"; "when"
       "for"; "do"; "while"; "to"; "fun"; "function"; "open"; "module"; "namespace"; "type"
       "of"; "member"; "mutable"; "true"; "false"; "yield"; "return"; "try"; "finally" |]

let private identifier c =
    (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c = '_' || c = '\'' || (c >= '0' && c <= '9')

let private keyword doc pos count =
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

let private paintLine (canvas: Canvas) state y start length cols =
    let doc = state.Doc
    let limit = min length (state.FirstCol + cols)
    let mutable col = 0
    while col < limit do
        let first = col
        let c = Rope.charAt (start + first) doc
        col <- col + 1
        let mutable color = 0xD2D6E0
        if c = '/' && col < length && Rope.charAt (start + col) doc = '/' then
            color <- 0x6A9955
            col <- limit
        elif c = '"' then
            color <- 0xCE9178
            let mutable quoted = true
            while col < limit && quoted do
                let ch = Rope.charAt (start + col) doc
                if ch = '"' then quoted <- false
                elif ch = '\\' then col <- col + 1
                col <- col + 1
        elif identifier c then
            while col < length && identifier (Rope.charAt (start + col) doc) do col <- col + 1
            if c >= '0' && c <= '9' then color <- 0xB5CEA8
            elif keyword doc (start + first) (col - first) then color <- 0x569CD6
            else color <- 0x9CDCFE
        for i = max first state.FirstCol to min col limit - 1 do
            let ch = int (Rope.charAt (start + i) doc)
            if ch > 32 && ch < 127 then
                canvas.Text (textX + (i - state.FirstCol) * 8) y color state.Glyphs.[ch - 32]

let private reveal first count pos = max 0 (max (pos - count + 1) (min first pos))

let private paint state (canvas: Canvas) =
    let w = canvas.Width
    let h = canvas.Height
    let footer = h - statusHeight
    let cols = max 1 ((w - textX - 4) / 8)
    let rows = max 1 ((footer - textY) / rowHeight)
    let focus = state.Sel.Focus
    let total = Rope.totalLines state.Doc
    state.Rows <- rows
    state.FirstLine <- min (max 0 (total - rows)) (reveal state.FirstLine rows focus.Line)
    state.FirstCol <- reveal state.FirstCol cols focus.Col
    canvas.Fill 0 0 w h 0x1E2128
    canvas.Fill 0 0 w 26 0x1A1D24
    if state.Prompt = Closed then
        canvas.Text 12 5 0xC8CEDC "Scratch.fsx"
        canvas.Fill 0 24 112 2 0x7AACFA
        if w >= 416 then canvas.Text (w - 296) 5 0x9098AA "Ctrl+F Find   +H Replace   +G Line"
    else
        let field x width (label: string) (value: string) active =
            let length = min value.Length (max 0 (width / 8 - label.Length - 2))
            canvas.Text x 5 0x9CDCFE label
            canvas.Text (x + label.Length * 8) 5 0xFFFFFF (value.Substring(value.Length - length, length))
            if active then canvas.Fill (x + (label.Length + length) * 8) 5 2 16 0x7AACFA
        match state.Prompt with
        | LineNumber -> field 8 (w - 8) "Line: " state.Number true
        | Find -> field 8 (w - 8) "Find: " state.Query true
        | _ ->
            field 8 (w / 2 - 8) "Find: " state.Query (state.Prompt = FindForReplace)
            field (w / 2) (w / 2) "To: " state.ReplacementText (state.Prompt = Replacement)
    canvas.Fill 0 26 39 (max 0 (footer - 26)) 0x1A1D24
    canvas.Fill 39 26 1 (max 0 (footer - 26)) 0x383C48
    let lo, hi = selOrdered state.Sel
    for line = state.FirstLine to min total (state.FirstLine + rows) - 1 do
        let y = textY + (line - state.FirstLine) * rowHeight
        let current = line = focus.Line
        if current then canvas.Fill 40 (y - 1) (max 0 (w - 40)) rowHeight 0x282C37
        let number = string (line + 1)
        canvas.Text (33 - number.Length * 8) y (if current then 0xC8CEDC else 0x686E7E) number
        let start = Rope.lineStartOffset line state.Doc
        let length = Rope.lineEndOffset line state.Doc - start
        if line >= lo.Line && line <= hi.Line then
            let a = if line = lo.Line then lo.Col else 0
            let b = if line = hi.Line then hi.Col else length + 1
            let left = max 0 (a - state.FirstCol)
            let right = min cols (b - state.FirstCol)
            if right > left then canvas.Fill (textX + left * 8) (y - 1) ((right - left) * 8) rowHeight 0x344C75
        paintLine canvas state y start length cols
        if current then canvas.Fill (textX + (focus.Col - state.FirstCol) * 8) y 2 16 0x7AACFA
    canvas.Fill 0 footer w statusHeight 0x28394F
    if state.Prompt <> Closed then
        let hint =
            if state.Info.Length > 0 then state.Info
            elif state.Prompt = LineNumber then "Enter go   Esc cancel"
            elif state.Prompt = Replacement then "Enter replace   Ctrl+Enter all   Tab find"
            else "Enter next   Shift+Enter prev   Tab replace"
        let room = max 0 ((w - (if w >= 304 then 96 else 12)) / 8)
        canvas.Text 10 (footer + 4) 0x9CDCFE (if hint.Length <= room then hint else hint.Substring(0, room))
    else
        canvas.Text 10 (footer + 4) 0x9CDCFE "F#"
        canvas.Text 48 (footer + 4) 0xD2D6E0 "Ln"
        canvas.Text 72 (footer + 4) 0xD2D6E0 (string (focus.Line + 1))
        canvas.Text 120 (footer + 4) 0xD2D6E0 "Col"
        canvas.Text 152 (footer + 4) 0xD2D6E0 (string (focus.Col + 1))
    if w >= 304 then canvas.Text (w - 84) (footer + 4) 0xC8CEDC state.Status

let create () : App =
    let state =
        { Doc = Rope.ofString sample; Sel = collapsedCursor 0 0; Clipboard = Rope.empty
          Document = None; Status = "In memory"
          Prompt = Closed; Query = ""; Pattern = None; ReplacementText = ""; Number = ""; Info = ""
          History = History.create 200
          Dragging = false; FirstLine = 0; FirstCol = 0; Rows = 1
          Glyphs = Array.init 95 (fun i -> string (char (32 + i))) }
    { Attach = attach state; Paint = paint state; Key = key state; Pointer = pointer state }
