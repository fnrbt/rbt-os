module PkgWriteApp

// Standalone Write package (RBP1), loaded like pkg_notes and with the same host
// protocol, plus Input. The document is Wisp's Write demo: its editor owns text,
// caret, selection, scrolling and clipboard. This file adds the page around it,
// undo history and storage.

open Managed.Api
open ShellWire
open Rbt.Renderer
open Rbt.Renderer.Types

[<Literal>]
let private opInit = 1
[<Literal>]
let private opPaint = 2
[<Literal>]
let private opStoreResult = 4
[<Literal>]
let private opFace = 5 // ShellWire.Face's page and replies, before Init only
// Page: RawSurface scalar, content x, y, modifiers, printable scalar or 0 (all i32).
[<Literal>]
let private opInput = 6

// The widget insets its text by 3px, so the first line starts at (32, 76).
[<Literal>]
let private Margin = 32
[<Literal>]
let private EditorX = 29
[<Literal>]
let private EditorY = 73
[<Literal>]
let private ToolbarHeight = 54
[<Literal>]
let private FooterHeight = 34

[<Literal>]
let private MaxChars = 32768 // UTF-16 units: two copies fit a 64-block profile
[<Literal>]
let private MaxUndo = 200
[<Literal>]
let private MaxUndoChars = 65536

[<Literal>]
let private Undo = 1
[<Literal>]
let private Redo = 2
[<Literal>]
let private Save = 3

/// One replacement, with the selection it replaced and the caret it left.
type private Edit = { At: int; Removed: string; Inserted: string; Anchor: int; Cursor: int; After: int }

type private State =
    { Note: Wisp.Reactive.Signal<string>
      Editor: Wisp.Tk86Editors.TextEditor
      Regular: Text.FontData list
      Bold: Text.FontData list
      Undone: ResizeArray<Edit>
      Done: ResizeArray<Edit>
      mutable DoneChars: int
      mutable Typing: bool // the next typed character may extend the last edit
      mutable Frame: Framebuffer
      mutable Blocks: int
      mutable Scratch: KPtr
      mutable Pending: ManagedBlocks.Event<bool * string> option
      mutable Ready: bool
      mutable Stored: bool
      mutable Saved: string
      mutable SaveFailed: bool
      mutable Full: bool
      // Derived from the text, once per change.
      mutable Modified: bool
      mutable Words: int
      mutable Title: string
      mutable Hover: int
      mutable Pressed: int
      mutable Selecting: bool }

type private Host = { Faces: GuestFaces.Receiver; mutable State: State option }

let private element st = st.Editor.Control.Element
let private document st : Wisp.TextInput.Document = (element st).Composition.Document
let private space c = Rbt.Stdlib.Text.isWhiteSpace c

// ---- document --------------------------------------------------------------

let private refresh st =
    let s = st.Note.Peek()
    st.Modified <- s <> st.Saved
    let mutable words = 0
    let mutable inside = false
    for i = 0 to s.Length - 1 do
        let blank = space s.[i]
        if inside && blank then inside <- false
        elif not inside && not blank then
            inside <- true
            words <- words + 1
    st.Words <- words
    // The title is the first line that has any text.
    let mutable first = 0
    while first < s.Length && space s.[first] do first <- first + 1
    let mutable last = first
    while last < s.Length && last < first + 48 && s.[last] <> '\n' do last <- last + 1
    last <- Wisp.TextInput.gap s last
    st.Title <- if last > first then s.Substring(first, last - first) else "Untitled"

let private setText st text anchor cursor =
    st.Note.Scope.Batch(fun () ->
        st.Note.Value <- text
        st.Editor.Select anchor cursor)
    st.Typing <- false
    st.Full <- false
    refresh st

let private weight edit = edit.Removed.Length + edit.Inserted.Length

let private pushDone st edit =
    st.Done.Add edit
    st.DoneChars <- st.DoneChars + weight edit
    while st.Done.Count > 1 && (st.Done.Count > MaxUndo || st.DoneChars > MaxUndoChars) do
        st.DoneChars <- st.DoneChars - weight st.Done.[0]
        st.Done.RemoveAt 0

let private popDone st =
    let edit = st.Done.[st.Done.Count - 1]
    st.Done.RemoveAt(st.Done.Count - 1)
    st.DoneChars <- st.DoneChars - weight edit
    edit

/// Run a widget action and record any edit. The widget leaves the caret right after
/// the inserted text, which bounds the replacement without comparing the documents.
let private change st typing (action: unit -> bool) =
    let before = document st
    if not (action ()) then 0L
    else
        let after = document st
        if after.Text = before.Text then st.Typing <- false
        elif after.Text.Length > MaxChars && after.Text.Length > before.Text.Length then
            setText st before.Text before.Anchor before.Cursor
            st.Full <- true
        else
            let at = min after.Cursor (min before.Anchor before.Cursor)
            let removed = before.Text.Length - (after.Text.Length - after.Cursor) - at
            let edit =
                { At = at; Removed = before.Text.Substring(at, removed)
                  Inserted = after.Text.Substring(at, after.Cursor - at)
                  Anchor = before.Anchor; Cursor = before.Cursor; After = after.Cursor }
            // Undo steps over whole words of uninterrupted typing.
            // A deletion can leave no character at `at`.
            let newWord () =
                at > 0 && at < after.Text.Length && space after.Text.[at - 1] && not (space after.Text.[at])
            let adjacent () =
                let last = st.Done.[st.Done.Count - 1]
                last.At + last.Inserted.Length = at
            if typing && st.Typing && removed = 0 && not (newWord ()) && st.Done.Count > 0 && adjacent () then
                let last = popDone st
                pushDone st { last with Inserted = last.Inserted + edit.Inserted; After = edit.After }
            else pushDone st edit
            st.Undone.Clear()
            st.Typing <- typing
            st.Full <- false
            refresh st
        1L

let private undo st =
    if st.Done.Count = 0 then 0L
    else
        let e = popDone st
        st.Undone.Add e
        setText st (Wisp.TextInput.splice (st.Note.Peek()) e.At (e.At + e.Inserted.Length) e.Removed) e.Anchor e.Cursor
        1L

let private redo st =
    if st.Undone.Count = 0 then 0L
    else
        let e = st.Undone.[st.Undone.Count - 1]
        st.Undone.RemoveAt(st.Undone.Count - 1)
        pushDone st e
        setText st (Wisp.TextInput.splice (st.Note.Peek()) e.At (e.At + e.Removed.Length) e.Inserted) e.After e.After
        1L

// ---- storage ---------------------------------------------------------------

let private advance st ev success =
    match ManagedBlocks.advance ev success with
    | ManagedBlocks.Request word -> word
    | ManagedBlocks.Complete (stored, text) ->
        st.Pending <- None
        st.Stored <- stored
        st.Saved <- text
        st.SaveFailed <- false
        if st.Ready then refresh st
        else
            st.Done.Clear()
            st.Undone.Clear()
            st.DoneChars <- 0
            setText st text 0 0
            st.Ready <- true
        1L
    | ManagedBlocks.Failed ->
        st.Pending <- None
        // An unreadable document never opens as a blank one that could replace it.
        if st.Ready then
            st.SaveFailed <- true
            1L
        else 0L

let private beginEvent st op =
    let run device =
        match ManagedDocument.run device op with
        | Ok (Some text) -> Ok (true, text)
        | Ok None -> Ok (false, "")
        | Error e -> Error e
    let ev = ManagedBlocks.start st.Scratch st.Blocks run
    st.Pending <- Some ev
    advance st ev true

let private save st =
    if st.Pending.IsSome then 0L
    else
        st.Typing <- false // undo can return to exactly what was saved
        beginEvent st (ManagedDocument.Save (st.Note.Peek()))

// ---- page ------------------------------------------------------------------

/// Lay the page out at w x h. Input hit-tests this geometry, painted or not.
let private resize st w h =
    if st.Frame.W <> w || st.Frame.H <> h then
        st.Frame <- Framebuffer.create 1 1 Color.white // never keep two frames alive
        st.Frame <- Framebuffer.create w h Color.white
    let e = element st
    let rows = max 1 ((h - EditorY - 6 - FooterHeight - 8) / UiTextMetrics.lineHeight)
    let width = max 40 (w - 2 * EditorX)
    let height = 6 + rows * UiTextMetrics.lineHeight // whole rows only
    if e.Width <> width || e.Height <> height then
        e.Width <- width
        e.Height <- height
        let d = document st
        st.Editor.Select d.Anchor d.Cursor // keep the caret in view

let private buttonWidth id = if id = Save then 64 else 54
let private buttonX w id =
    let right = w - Margin
    if id = Save then right - 64 elif id = Redo then right - 128 else right - 186

let private enabled st id =
    if id = Undo then st.Done.Count > 0 elif id = Redo then st.Undone.Count > 0 else true

let private hit st x y =
    let mutable found = 0
    if y >= 12 && y < 42 then
        for id = Undo to Save do
            let left = buttonX st.Frame.W id
            if x >= left && x < left + buttonWidth id && enabled st id then found <- id
    found

let private color rgb = Color.rgb (byte (rgb >>> 16)) (byte (rgb >>> 8)) (byte rgb)
let private measure fonts size text = Text.measureWidthWithFallback fonts size text
let private label fb fonts size x baseline rgb text =
    Raster.dispatch fb (DrawGlyphs(vec2 x baseline, Text.layoutWithFallback fonts size text, Solid (color rgb)))
let private rule fb y =
    Raster.dispatch fb (FillRect(rect (float Margin) (float y) (float (max 0 (fb.W - 2 * Margin))) 1.0, color 0xe8e1d3))

let private faint = 0xb9b1a3
let private muted = 0x857c6e

let private button st id text =
    let fb = st.Frame
    let x, width = buttonX fb.W id, buttonWidth id
    let live = enabled st id
    let primary = id = Save && st.Modified
    let held = st.Pressed = id && st.Hover = id
    let background =
        if primary then (if held then 0x14110e elif st.Hover = id then 0x453f36 else Window.Ink)
        elif not live then Window.Paper
        elif held then 0xe6ddcc
        elif st.Hover = id || id = Save then 0xf2ecdf
        else Window.Paper
    if background <> Window.Paper then
        Raster.dispatch fb (FillRoundedRect(rect (float x) 12.0 (float width) 30.0, 8.0<px>, color background))
    let ink = if primary then Window.Paper elif live then Window.Ink else faint
    let left = float x + floor ((float width - measure st.Bold 13.0 text) / 2.0)
    label fb st.Bold 13.0 left 31.5 ink text

let private draw st =
    let fb = st.Frame
    let w, h = fb.W, fb.H
    Framebuffer.fill fb 0 (w * h) (Window.opaque Window.Paper)
    // Clip away Tk's focus ring and bevel; the page itself is the frame.
    let e = element st
    let local = Window.Canvas.translate (Window.Canvas.create fb) EditorX EditorY
    let inner = Window.Canvas.clip local (Window.rect 2 2 (e.Width - 4) (e.Height - 4))
    e.Paint(Wisp.Tk86Raster.Raster(e.Width, e.Height, Some inner))

    rule fb ToolbarHeight
    let room = float (buttonX w Undo - 16 - Margin)
    if room >= 48.0 then
        let mutable title = st.Title
        let mutable count = title.Length
        while count > 0 && measure st.Bold 15.0 title > room do
            count <- Wisp.TextInput.prev st.Title count
            title <- st.Title.Substring(0, count) + "…"
        label fb st.Bold 15.0 (float Margin) 32.0 Window.Ink title
    button st Undo "Undo"
    button st Redo "Redo"
    button st Save "Save"

    rule fb (h - FooterHeight)
    let status, ink =
        if st.Full then "This document is full", 0xa8402c
        elif st.SaveFailed then "Couldn't save. Your text is still here.", 0xa8402c
        elif st.Modified then "Modified", 0x9a6a2f
        elif st.Stored then "Saved", muted
        else "Not saved yet", muted
    let baseline = float h - 12.5
    let words = if st.Words = 1 then "1 word" else string st.Words + " words"
    let left = float (w - Margin) - measure st.Regular 12.0 status
    if float Margin + measure st.Regular 12.0 words + 16.0 <= left then
        label fb st.Regular 12.0 (float Margin) baseline muted words
    label fb st.Regular 12.0 left baseline ink status

// ---- input -----------------------------------------------------------------

let private keysym code =
    match code with
    | 14 -> 0xff08u
    | 15 -> 0xff09u
    | 28 -> 0xff0du
    | 96 -> 0xff8du
    | 102 -> 0xff50u
    | 105 -> 0xff51u
    | 103 -> 0xff52u
    | 106 -> 0xff53u
    | 108 -> 0xff54u
    | 104 -> 0xff55u
    | 109 -> 0xff56u
    | 107 -> 0xff57u
    | 111 -> 0xffffu
    | _ -> 0u

// Accelerators the widget implements itself: A, C, X, V.
let private editKeysym code =
    match code with
    | 30 -> 0x61u
    | 46 -> 0x63u
    | 45 -> 0x78u
    | 47 -> 0x76u
    | _ -> keysym code

let private printable scalar =
    scalar >= 32 && scalar <= 0x10ffff && (scalar < 127 || scalar > 159) && (scalar < 0xd800 || scalar > 0xdfff)

let private textOf scalar =
    if scalar < 0x10000 then System.String([| char scalar |])
    else
        let n = scalar - 0x10000
        System.String([| char (0xd800 + (n >>> 10)); char (0xdc00 + (n &&& 0x3ff)) |])

let private key st code repeat mods scalar =
    let e = element st
    let ctrl, shift = mods &&& 0x11 <> 0, mods &&& 0x22 <> 0
    let send sym = if sym = 0u then 0L else change st false (fun () -> e.KeyDown sym shift ctrl false)
    // Leave Alt (0x44) and Meta (0x88) chords alone, though they carry a printable.
    // The host keymap is US, so right Alt is not AltGr.
    if mods &&& 0xcc <> 0 then 0L
    elif ctrl then
        match code with
        | 31 -> if repeat then 0L else save st
        | 44 -> if shift then redo st else undo st
        | 21 -> redo st
        | _ -> send (editKeysym code)
    elif keysym code <> 0u then send (keysym code)
    elif printable scalar then
        change st true (fun () -> e.TextInput (textOf scalar); true)
    else 0L

let private handleInput st (page: KPtr) =
    let word = kRd32 page 0<bytes>
    let x = kRd32 page 4<bytes>
    let y = kRd32 page 8<bytes>
    let e = element st
    let code = word &&& 0xffff
    let value = (word >>> 16) &&& 3
    let point down =
        st.Typing <- false
        e.Pointer down (x - EditorX) (y - EditorY)
        1L
    match word >>> 24 with
    | 1 when value <> 0 && e.Focused ->
        key st code (value = 2) (kRd32 page 12<bytes>) (kRd32 page 16<bytes>)
    | 2 ->
        if st.Selecting then point false
        else
            let over = hit st x y
            if over = st.Hover then 0L
            else
                st.Hover <- over
                1L
    | 3 when code = 0x110 && value = 1 ->
        st.Hover <- hit st x y
        st.Pressed <- st.Hover
        if y > ToolbarHeight && y < st.Frame.H - FooterHeight then
            st.Selecting <- true
            point true
        else 1L
    | 3 when code = 0x110 && value = 0 ->
        let pressed = st.Pressed
        st.Pressed <- 0
        st.Selecting <- false
        st.Hover <- hit st x y
        let result =
            if pressed = 0 || st.Hover <> pressed then 1L
            elif pressed = Undo then undo st
            elif pressed = Redo then redo st
            else save st
        // The button may have just disabled itself.
        st.Hover <- hit st x y
        if result = 0L then 1L else result
    | 4 ->
        let wheel = word <<< 20 >>> 20 // positive is away from the user
        if wheel = 0 then 0L
        else
            e.Scroll (-3 * wheel)
            1L
    | 5 ->
        if word &&& 1 <> 0 then st.Editor.Control.Focus()
        else
            e.Focused <- false
            st.Selecting <- false
            st.Pressed <- 0
            st.Hover <- 0
            st.Typing <- false
        1L
    | 7 -> 1L
    | _ -> 0L

// ---- host ------------------------------------------------------------------

let private validSize w h = w > 0 && h > 0 && w <= 1280 && h <= 960

let private createState host w h =
    let regular, bold =
        match GuestFaces.take host.Faces with
        | Some faces -> faces
        | None -> NotoSans.regular (), NotoSans.bold ()
    UiTextMetrics.install regular
    let note, editor = Write.document ()
    { Note = note; Editor = editor; Regular = [ regular; bold ]; Bold = [ bold; regular ]
      Undone = ResizeArray<Edit>(); Done = ResizeArray<Edit>(); DoneChars = 0; Typing = false
      Frame = Framebuffer.create w h Color.white
      Blocks = 0; Scratch = kptrOf 0L; Pending = None
      Ready = false; Stored = false; Saved = ""; SaveFailed = false; Full = false
      Modified = false; Words = 0; Title = "Untitled"
      Hover = 0; Pressed = 0; Selecting = false }

let private handleInit host (page: KPtr) =
    let w = kRd32 page 0<bytes>
    let h = kRd32 page 4<bytes>
    if not (validSize w h) then 0L
    else
        // Once per heap: a retried Init keeps its faces, but reads its store anew.
        let st =
            match host.State with
            | Some st -> st
            | None ->
                let st = createState host w h
                host.State <- Some st
                st
        st.Blocks <- kRd32 page 12<bytes>
        st.Scratch <- kRdPtr page 88<bytes>
        st.Ready <- false
        resize st w h
        if st.Scratch = kptrOf 0L then 0L else beginEvent st ManagedDocument.Load

let private handlePaint st (page: KPtr) =
    let target = kRd64 page 0<bytes>
    let stride = kRd32 page 8<bytes>
    let w = kRd32 page 12<bytes>
    let h = kRd32 page 16<bytes>
    if target = 0L || not (validSize w h) || stride < w * 4 then 0L
    else
        resize st w h
        draw st
        for y = 0 to h - 1 do
            kCopyPixels (kAdd (kptrOf target) (y * stride * 1<bytes>)) st.Frame.Px (y * w) w
        1L

let main (slot: int64) =
    let host = { Faces = GuestFaces.create (); State = None }
    let run (word: int64) =
        let op = int (uint64 word >>> 56)
        if word = CompositWire.request CompositWire.Collect 0 0 then collect ()
        elif op = opInit then handleInit host (kptrOf (payload word))
        else
            match host.State with
            | None -> if op = opFace then int64 (GuestFaces.receive host.Faces (kptrOf (payload word))) else 0L
            | Some st ->
                if op = opStoreResult then
                    match st.Pending with
                    | Some ev -> advance st ev (payload word = 1L)
                    | None -> 0L
                elif not st.Ready then 0L
                elif op = opPaint then handlePaint st (kptrOf (payload word))
                elif op = opInput then handleInput st (kptrOf (payload word))
                else 0L
    publish slot run
    collect ()
