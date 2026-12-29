/// Classic Tk control primitives for the Machines window. Rasters are local
/// to one control; the caller owns layout, focus, hit testing and damage.
module MachinesWidgets

open Wisp.Tk86Raster

[<Literal>]
let Face = 0xd9d9d9
[<Literal>]
let Paper = 0xffffff
[<Literal>]
let Ink = 0x000000
[<Literal>]
let Selection = 0x4a6984
[<Literal>]
let SelectionInk = 0xffffff

[<Literal>]
let private HoverFace = 0xececec
[<Literal>]
let private DisabledInk = 0xa3a3a3
[<Literal>]
let private DangerInk = 0x9b1c1c
[<Literal>]
let private Trough = 0xb3b3b3
[<Literal>]
let private Ellipsis = "\u2026"
[<Literal>]
let private ButtonPad = 6 // focus ring, bevel and four pixels of air
[<Literal>]
let private MinThumb = 16

let measure (s: string) : int =
    let mutable width = 0
    let mutable i = 0
    while i < s.Length do
        width <- width + glyphWidth (Wisp.TextInput.scalar s i)
        i <- Wisp.TextInput.next s i
    width

/// One line with its top at y. Text wider than width ends in an ellipsis;
/// nothing is drawn when even the ellipsis does not fit.
let label (r: Raster) (x: int) (y: int) (width: int) (rgb: int) (s: string) : unit =
    let room = width - glyphWidth 0x2026
    let mutable i = 0
    let mutable used = 0
    let mutable keep = 0
    let mutable keepWidth = 0
    while i < s.Length && used <= width do
        used <- used + glyphWidth (Wisp.TextInput.scalar s i)
        i <- Wisp.TextInput.next s i
        if used <= room then
            keep <- i
            keepWidth <- used
    if used <= width then r.Text(x, y + ascent, s, 0, s.Length, rgb)
    elif room >= 0 then
        r.Text(x, y + ascent, s, 0, keep, rgb)
        r.Text(x + keepWidth, y + ascent, Ellipsis, 0, 1, rgb)

let private blank (c: char) : bool = c = ' ' || c = '\t'

// End of the visual line at start: a newline, the last space that fits, or
// a scalar boundary inside an overlong word. Always advances past one scalar.
let private lineStop (s: string) (start: int) (width: int) : int =
    let mutable i = start
    let mutable x = 0
    let mutable gap = -1
    let mutable word = false
    let mutable stop = -1
    while stop < 0 do
        if i >= s.Length || s.[i] = '\n' then stop <- i
        else
            let space = blank s.[i]
            if space then
                if word then gap <- i
            else word <- true
            x <- x + glyphWidth (Wisp.TextInput.scalar s i)
            if x > width && i > start then
                stop <- if gap >= 0 then gap else i
            else i <- Wisp.TextInput.next s i
    stop

// A soft break swallows its spaces, and a newline directly behind them.
let private lineNext (s: string) (stop: int) : int =
    let mutable i = stop
    while i < s.Length && blank s.[i] do i <- i + 1
    if i < s.Length && s.[i] = '\n' then i + 1 else i

/// Lines no wider than width, except that each holds at least one scalar.
/// Newlines are hard breaks. Allocates: wrap on text or width changes, not
/// in paint. Empty text has no lines.
let wrap (s: string) (width: int) : string[] =
    let text = Wisp.TextInput.normalizeNewlines s
    let mutable count = 0
    let mutable start = 0
    while start < text.Length do
        start <- lineNext text (lineStop text start width)
        count <- count + 1
    let lines = Array.zeroCreate<string> count
    let mutable n = 0
    start <- 0
    while n < count do
        let stop = lineStop text start width
        lines.[n] <- text.Substring(start, stop - start)
        start <- lineNext text stop
        n <- n + 1
    lines

/// A raster whose origin and clip are the given canvas rectangle.
let surface (canvas: Window.Canvas.T) (bounds: Window.Rect) : Raster =
    let width = max 0 bounds.Width
    let height = max 0 bounds.Height
    let local = Window.Canvas.translate canvas bounds.X bounds.Y
    Raster(width, height, Some (Window.Canvas.clip local (Window.rect 0 0 width height)))

/// Fills the raster. The label is centred, and ellipsized when too wide.
let button (r: Raster) (s: string) (hover: bool) (pressed: bool) (focused: bool)
           (disabled: bool) (selected: bool) (danger: bool) : unit =
    let background =
        if disabled then Face
        elif selected then (if danger then DangerInk else Selection)
        elif hover then HoverFace
        else Face
    let ink =
        if disabled then DisabledInk
        elif selected then SelectionInk
        elif danger then DangerInk
        else Ink
    let down = pressed && not disabled
    r.Rect(0, 0, r.Width, r.Height, background)
    let room = r.Width - 2 * ButtonPad
    let width = min room (measure s)
    // Tk moves a pressed label by one pixel, plus one for an odd extent.
    let dx = if down then 1 + r.Width % 2 else 0
    let dy = if down then 1 + r.Height % 2 else 0
    label r ((r.Width - width) / 2 + dx) ((r.Height - linespace) / 2 + dy) room ink s
    Wisp.Tk86Button.bevel r 1 1 (r.Width - 2) (r.Height - 2) background (down || selected)
    Wisp.Tk86Button.focusRing r focused

/// A filled well with a one-pixel sunken border at the raster's edge.
let pane (r: Raster) (bg: int) : unit =
    r.Rect(0, 0, r.Width, r.Height, bg)
    Wisp.Tk86Button.bevel r 0 0 r.Width r.Height bg true

/// Vertical, without arrows. total, offset and visible share any one unit
/// (rows or pixels); the thumb fills the trough when everything is visible.
let scrollbar (r: Raster) (total: int) (offset: int) (visible: int) : unit =
    pane r Trough
    let track = r.Height - 2
    if track > 0 && r.Width > 2 then
        let shown = max 0 visible
        let hidden = if total > shown then total - shown else 0
        let height =
            if hidden = 0 then track
            else min track (max MinThumb (int (int64 track * int64 shown / int64 total)))
        let top =
            if hidden = 0 then 0
            else int (int64 (track - height) * int64 (max 0 (min offset hidden)) / int64 hidden)
        r.Rect(1, 1 + top, r.Width - 2, height, Face)
        Wisp.Tk86Button.bevel r 1 (1 + top) (r.Width - 2) height Face false

/// A writable field, initially 32 columns by one row. Set Element.Width and
/// Element.Height for layout, then Paint it on a surface of the same size.
let editor (initialText: string) : Wisp.Reactive.Signal<string> * Wisp.Tk86Editors.TextEditor =
    let value = Wisp.Reactive.signal initialText
    value, Wisp.Tk86Editors.textEditor 32 1 value (fun () -> false)

let private navigation (code: int) : uint32 =
    match code with
    | 14 -> 0xff08u  // Backspace
    | 102 -> 0xff50u // Home
    | 105 -> 0xff51u // Left
    | 103 -> 0xff52u // Up
    | 106 -> 0xff53u // Right
    | 108 -> 0xff54u // Down
    | 104 -> 0xff55u // Page Up
    | 109 -> 0xff56u // Page Down
    | 107 -> 0xff57u // End
    | 111 -> 0xffffu // Delete
    | _ -> 0u

// KeyMap takes X11 keycodes (evdev + 8) and names nonprinting keys with longer
// strings, so Enter, Tab, Escape and the like yield "".
let private printable (code: int) (shift: bool) : string =
    match KeyMap.translate (code + 8) shift with
    | Some s when s.Length = 1 -> s
    | _ -> ""

/// Send Window.Key presses and repeats (value > 0) for the focused editor.
/// Control reaches only navigation and the A, C, X and V editing commands;
/// Alt and Meta chords are left to the window.
let editorKey (element: Wisp.Tk86Controls.Element) (evdev: int) (mods: int) : unit =
    if mods &&& 0xcc = 0 then
        let shift = mods &&& 0x22 <> 0
        let ctrl = mods &&& 0x11 <> 0
        let command =
            if not ctrl then 0u
            else
                match evdev with
                | 30 -> 0x61u // A
                | 45 -> 0x78u // X
                | 46 -> 0x63u // C
                | 47 -> 0x76u // V
                | _ -> 0u
        let sym = if command <> 0u then command else navigation evdev
        let text = if ctrl || sym <> 0u then "" else printable evdev shift
        if sym <> 0u || text.Length > 0 then
            element.Scope.Batch(fun () ->
                element.Composition.Cancel()
                if sym <> 0u then element.KeyDown sym shift ctrl false |> ignore
                else element.TextInput text)
