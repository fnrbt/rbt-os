/// Layout, painting and input for the Machines window. One Scene serves both
/// painting and hit testing. It is rebuilt when the model or size changes, not
/// for pointer motion, focus or scrolling.
module MachinesView

open MachinesModel

[<Literal>]
let private LineHeight = 22
[<Literal>]
let private RowHeight = 24
[<Literal>]
let private ControlHeight = 28
[<Literal>]
let private Gap = 6
[<Literal>]
let private BarWidth = 14
[<Literal>]
let private MaxText = 760 // a readable measure on wide windows

[<Literal>]
let private MutedInk = 0x555555
[<Literal>]
let private AlertInk = 0x9b1c1c

// ---- Scene ------------------------------------------------------------------

// The viewport a line or control is placed in, and scrolls with.
[<Literal>]
let private Chrome = 0
[<Literal>]
let private InList = 1
[<Literal>]
let private InDetail = 2

type private Look =
    | Push
    | MachineRow of source: string
    | Field of int

type private Line =
    { Place: int
      X: int
      Y: int
      Width: int
      Color: int
      Text: string }

/// Bounds are relative to the place's viewport, before scrolling.
type private Control =
    { Place: int
      Look: Look
      Bounds: Window.Rect
      Text: string
      Note: string
      Command: Command
      Selected: bool
      Danger: bool
      Stop: int } // index into the model's Stops, or -1

/// A sunken box with a scrollbar down its right edge.
type private Pane =
    { Box: Window.Rect
      View: Window.Rect
      Bar: Window.Rect
      Total: int }

type private Scene =
    { Width: int
      Height: int
      List: Pane
      Detail: Pane
      Status: Window.Rect
      Lines: Line[]
      LineCount: int
      Controls: Control[]
      ControlCount: int }

type private Editor =
    { Value: Wisp.Reactive.Signal<string>
      Widget: Wisp.Tk86Editors.TextEditor }

let private box (x: int) (y: int) (width: int) (height: int) : Window.Rect =
    Window.rect x y (max 0 width) (max 0 height)

let private inside (r: Window.Rect) (x: int) (y: int) : bool =
    x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height

let private pane (bounds: Window.Rect) (total: int) : Pane =
    { Box = bounds
      View = box (bounds.X + 1) (bounds.Y + 1) (bounds.Width - 2 - BarWidth) (bounds.Height - 2)
      Bar = box (bounds.X + bounds.Width - 1 - BarWidth) (bounds.Y + 1) (min BarWidth bounds.Width) (bounds.Height - 2)
      Total = total }

let private emptyScene () : Scene =
    let none = pane (box 0 0 0 0) 0
    { Width = 0; Height = 0; List = none; Detail = none; Status = box 0 0 0 0
      Lines = Array.zeroCreate<Line> 0; LineCount = 0
      Controls = Array.zeroCreate<Control> 0; ControlCount = 0 }

// ---- Layout -----------------------------------------------------------------

type private Sheet =
    { mutable Lines: Line[]
      mutable LineCount: int
      mutable Controls: Control[]
      mutable ControlCount: int }

let private addLine (sheet: Sheet) (line: Line) : unit =
    if sheet.LineCount = sheet.Lines.Length then
        let more = Array.zeroCreate<Line> (sheet.LineCount * 2)
        Array.blit sheet.Lines 0 more 0 sheet.LineCount
        sheet.Lines <- more
    sheet.Lines.[sheet.LineCount] <- line
    sheet.LineCount <- sheet.LineCount + 1

let private addControl (sheet: Sheet) (control: Control) : unit =
    if sheet.ControlCount = sheet.Controls.Length then
        let more = Array.zeroCreate<Control> (sheet.ControlCount * 2)
        Array.blit sheet.Controls 0 more 0 sheet.ControlCount
        sheet.Controls <- more
    sheet.Controls.[sheet.ControlCount] <- control
    sheet.ControlCount <- sheet.ControlCount + 1

let private toneInk (tone: Tone) : int =
    match tone with
    | Normal -> MachinesWidgets.Ink
    | Muted -> MutedInk
    | Alert -> AlertInk

/// Each layout function returns the y just below what it placed. Bind that
/// result before passing it to max or min: rbtc expands integer max and min
/// inline and repeats their operands, which would place the content again.
let private paragraph (sheet: Sheet) (place: int) (x: int) (y: int) (width: int) (color: int) (text: string) : int =
    let lines = MachinesWidgets.wrap text (max 1 width)
    for i = 0 to lines.Length - 1 do
        addLine sheet { Place = place; X = x; Y = y + i * LineHeight; Width = width; Color = color; Text = lines.[i] }
    y + lines.Length * LineHeight

let private buttonWidth (button: Button) : int = max 64 (MachinesWidgets.measure button.Text + 24)

let private rowWidth (buttons: Button[]) : int =
    let mutable width = 0
    for i = 0 to buttons.Length - 1 do
        width <- width + buttonWidth buttons.[i] + (if i > 0 then Gap else 0)
    width

let private push (place: int) (bounds: Window.Rect) (button: Button) (stop: int) : Control =
    { Place = place; Look = Push; Bounds = bounds; Text = button.Text; Note = ""; Command = button.Command
      Selected = button.Selected; Danger = button.Danger; Stop = stop }

/// Buttons left to right, wrapping. One too long for a whole row has its full
/// text written above it. firstStop is -1 for buttons outside the focus order.
let private flow (sheet: Sheet) (place: int) (x: int) (y: int) (width: int) (buttons: Button[]) (firstStop: int) : int =
    let mutable left = x
    let mutable top = y
    for i = 0 to buttons.Length - 1 do
        let natural = buttonWidth buttons.[i]
        if left > x && left + natural > x + width then
            left <- x
            top <- top + ControlHeight + Gap
        if natural > width then
            top <- paragraph sheet place x top width MachinesWidgets.Ink buttons.[i].Text
        let size = min natural width
        let stop = if firstStop < 0 then -1 else firstStop + i
        addControl sheet (push place (box left top size ControlHeight) buttons.[i] stop)
        left <- left + size + Gap
    if buttons.Length = 0 then y else top + ControlHeight

let private layoutBlock (sheet: Sheet) (editors: Editor option[]) (x: int) (y: int) (width: int)
                        (actionColumn: int) (entryColumn: int) (block: Block) (stop: int) : int =
    let ink = MachinesWidgets.Ink
    match block with
    | Heading text -> paragraph sheet InDetail x y width ink text + 4
    | Paragraph(tone, text) -> paragraph sheet InDetail x y width (toneInk tone) text + 8
    | Fact(name, value) ->
        let column = min 120 (width / 3)
        let nameBottom = paragraph sheet InDetail x y (column - Gap) MutedInk name
        let valueBottom = paragraph sheet InDetail (x + column) y (width - column) ink value
        max nameBottom valueBottom + 2
    | Action(button, detail) ->
        if actionColumn > 0 then
            addControl sheet (push InDetail (box x y actionColumn ControlHeight) button stop)
            let left = actionColumn + 12
            let detailBottom = paragraph sheet InDetail (x + left) (y + 3) (width - left) MutedInk detail
            max (y + ControlHeight) detailBottom + 8
        else
            let below = flow sheet InDetail x y width [| button |] stop
            paragraph sheet InDetail x (below + 2) width MutedInk detail + 10
    | Entry(title, detail, buttons) ->
        let beside = entryColumn > 0
        let room = if beside then width - entryColumn - 12 else width
        let named = paragraph sheet InDetail x (y + 3) room ink title
        let below = paragraph sheet InDetail x named room MutedInk detail
        if beside then
            let buttonsBottom = flow sheet InDetail (x + width - entryColumn) y entryColumn buttons stop
            max below buttonsBottom + 8
        else flow sheet InDetail x (below + 2) width buttons stop + 10
    | Choices(label, buttons) ->
        let below = if label.Length > 0 then paragraph sheet InDetail x y width ink label + 2 else y + 4
        flow sheet InDetail x below width buttons stop + 10
    | Input(label, field) ->
        let top = paragraph sheet InDetail x y width ink label + 2
        let size = min 420 width
        match editors.[field] with
        | Some editor ->
            let element = editor.Widget.Control.Element
            element.Width <- size
            element.Height <- ControlHeight
        | None -> ()
        addControl sheet
            { Place = InDetail; Look = Field field; Bounds = box x top size ControlHeight; Text = ""; Note = ""
              Command = Edit field; Selected = false; Danger = false; Stop = stop }
        top + ControlHeight + 10

/// Width of the button column when every action fits beside its detail, or 0.
let private actionColumn (content: Block[]) (width: int) : int =
    let mutable widest = 0
    for i = 0 to content.Length - 1 do
        match content.[i] with
        | Action(button, _) -> widest <- max widest (buttonWidth button)
        | _ -> ()
    if widest <= width * 2 / 5 then widest else 0

/// Width of the widest entry's buttons when they fit beside its text, or 0.
/// Every entry's buttons start at this column's left edge, so they line up.
let private entryColumn (content: Block[]) (width: int) : int =
    let mutable widest = 0
    for i = 0 to content.Length - 1 do
        match content.[i] with
        | Entry(_, _, buttons) -> widest <- max widest (rowWidth buttons)
        | _ -> ()
    if widest + 180 <= width then widest else 0

let private layoutList (sheet: Sheet) (s: State) (width: int) : int =
    let mutable y = 0
    let mutable group = -1
    for i = 0 to s.Rows.Length - 1 do
        let row = s.Rows.[i]
        if row.Group <> group then
            group <- row.Group
            addLine sheet { Place = InList; X = 6; Y = y + 3; Width = width - 12; Color = MutedInk; Text = groupLabel group }
            y <- y + RowHeight + 2
        addControl sheet
            { Place = InList; Look = MachineRow row.Source.Label; Bounds = box 0 y width (RowHeight + LineHeight)
              Text = row.Machine.Label; Note = row.Machine.State; Command = SelectMachine i
              Selected = (i = s.Current && not s.Creating); Danger = false; Stop = -1 }
        y <- y + RowHeight + LineHeight
    if s.Rows.Length > 0 then y
    else paragraph sheet InList 6 3 (width - 12) MutedInk (if s.Loaded then "No machines" else "") + 3

let private tabButtons (s: State) : Button[] =
    let tab (i: int) : Button =
        { Text = s.Tabs.[i]; Command = SelectTab i; Selected = (s.Tabs.[i] = s.Tab); Danger = false }
    Array.init s.Tabs.Length tab

let private firstLine (text: string) (width: int) : string =
    let lines = MachinesWidgets.wrap text (max 1 width)
    if lines.Length = 0 then "" elif lines.Length = 1 then lines.[0] else lines.[0] + "\u2026"

let private layout (s: State) (editors: Editor option[]) (width: int) (height: int) : Scene =
    let sheet: Sheet =
        { Lines = Array.zeroCreate<Line> 64; LineCount = 0
          Controls = Array.zeroCreate<Control> 32; ControlCount = 0 }
    let narrow = width < 600
    let low = height < 360
    let pad = if narrow || low then 4 else 8
    let full = max 0 (width - 2 * pad)
    let modal = s.Draft.IsSome

    let toolbar: Button[] =
        [| { Text = "New machine"; Command = NewMachine; Selected = s.Creating; Danger = false }
           { Text = "Refresh"; Command = Refresh; Selected = false; Danger = false } |]
    let top = flow sheet Chrome pad pad full toolbar (-1) + pad
    let status = box pad (height - pad - RowHeight) full RowHeight
    let bottom = status.Y - pad
    let failed = s.StatusFailed || (s.Status.Length = 0 && not s.Busy && s.Failure.Length > 0)
    addLine sheet
        { Place = Chrome; X = status.X + 6; Y = status.Y + 1; Width = status.Width - 12
          Color = (if failed then AlertInk else MachinesWidgets.Ink)
          Text = firstLine (statusLine s) (status.Width - 12) }

    // The list sits beside the detail, or above it in a narrow window. There a
    // draft takes the whole body.
    let listed = not (narrow && modal)
    let listWidth = if narrow then full else max 200 (min 300 (width * 3 / 10))
    let listTotal = if listed then layoutList sheet s (max 0 (listWidth - 2 - BarWidth)) else 0
    let listHeight =
        if not listed then 0
        elif narrow then min (listTotal + 2) (max 50 ((bottom - top) * 3 / 10))
        else bottom - top
    let list = pane (if listed then box pad top listWidth listHeight else box 0 0 0 0) listTotal
    let x = if narrow then pad else pad + listWidth + pad
    let body = if narrow && listed then top + listHeight + pad else top
    let room = max 0 (width - pad - x)

    // Tabs scroll with the detail when fixed ones would crowd it out.
    let tabbed = not modal && not s.Creating && s.Current >= 0
    let tabs = if tabbed then tabButtons s else Array.zeroCreate<Button> 0
    let tabRows = rowWidth tabs / (max 1 room) + 1
    let fixedTabs = tabbed && not low && tabRows * (ControlHeight + Gap) <= (bottom - body) / 3
    let mutable detailTop = body
    if fixedTabs then
        let machine = s.Rows.[s.Current].Machine
        let note = if isBlank machine.Mark then machine.State else machine.State + " \u00b7 " + machine.Mark
        let noteWidth = min (MachinesWidgets.measure note) (room / 2)
        addLine sheet { Place = Chrome; X = x; Y = body; Width = room - noteWidth - 12
                        Color = MachinesWidgets.Ink; Text = machine.Label }
        addLine sheet { Place = Chrome; X = x + room - noteWidth; Y = body; Width = noteWidth
                        Color = MutedInk; Text = note }
        detailTop <- flow sheet Chrome x (body + LineHeight + 4) room tabs (-1) + Gap

    let bounds = box x detailTop room (bottom - detailTop)
    let margin = if narrow then 6 else 10
    let textWidth = max 1 (min MaxText (bounds.Width - 2 - BarWidth - 2 * margin))
    let mutable y = margin
    if tabbed && not fixedTabs then y <- flow sheet InDetail margin y textWidth tabs (-1) + 8
    let actions = actionColumn s.Content textWidth
    let entries = entryColumn s.Content textWidth
    let mutable stop = 0
    for i = 0 to s.Content.Length - 1 do
        y <- layoutBlock sheet editors margin y textWidth actions entries s.Content.[i] stop
        stop <- stop + stopCount s.Content.[i]
    { Width = width; Height = height; List = list; Detail = pane bounds y; Status = status
      Lines = sheet.Lines; LineCount = sheet.LineCount
      Controls = sheet.Controls; ControlCount = sheet.ControlCount }

// ---- Window -----------------------------------------------------------------

type private Capture =
    | Nothing
    | Press of control: int
    | Drag of field: int * control: int
    | ListBar
    | DetailBar

type private Session(client: MachineProtocol.Client) =
    let state = MachinesModel.create client
    let mutable scene = emptyScene ()
    let mutable editors = Array.zeroCreate<Editor option> 0
    let mutable width = 0
    let mutable height = 0
    let mutable revision = -1
    let mutable screen = -1
    let mutable shownFocus = -1
    let mutable listScroll = 0
    let mutable detailScroll = 0
    let mutable focused = false
    let mutable mx = -1
    let mutable my = -1
    let mutable hover = -1
    let mutable capture = Nothing
    /// The Enter or Space that last activated something, until it is released.
    /// It neither repeats nor types into whatever it opened.
    let mutable held = 0

    let viewport (place: int) : Window.Rect =
        match place with
        | Chrome -> box 0 0 scene.Width scene.Height
        | InList -> scene.List.View
        | _ -> scene.Detail.View
    let scrolled (place: int) : int =
        match place with
        | Chrome -> 0
        | InList -> listScroll
        | _ -> detailScroll
    let onScreen (control: Control) : Window.Rect =
        let view = viewport control.Place
        let b = control.Bounds
        box (view.X + b.X) (view.Y + b.Y - scrolled control.Place) b.Width b.Height
    let controlArea (index: int) : Window.Rect =
        if index < 0 then Window.unchanged () else onScreen scene.Controls.[index]

    /// The usable control at a window position, or -1.
    let hit (x: int) (y: int) : int =
        let mutable found = -1
        for i = 0 to scene.ControlCount - 1 do
            let control = scene.Controls.[i]
            if inside (viewport control.Place) x y && inside (onScreen control) x y
               && MachinesModel.allowed state control.Command then found <- i
        found

    let clampTo (p: Pane) (offset: int) : int = max 0 (min offset (p.Total - p.View.Height))
    let scrollList (offset: int) : unit =
        listScroll <- clampTo scene.List offset
        hover <- hit mx my
    let scrollDetail (offset: int) : unit =
        detailScroll <- clampTo scene.Detail offset
        hover <- hit mx my

    /// The least scrolling that shows a control, preferring its top edge.
    let revealed (p: Pane) (offset: int) (b: Window.Rect) (margin: int) : int =
        let bottom = b.Y + b.Height + margin - p.View.Height
        min (b.Y - margin) (max offset bottom)
    let revealMachine () : unit =
        for i = 0 to scene.ControlCount - 1 do
            let control = scene.Controls.[i]
            if control.Place = InList && control.Selected then
                // Keep the first machine's group heading in sight, if both fit.
                let b = control.Bounds
                let first = b.Y <= RowHeight + 2 && b.Y + b.Height <= scene.List.View.Height
                scrollList (revealed scene.List listScroll b (if first then b.Y else 0))
    let revealFocus () : unit =
        for i = 0 to scene.ControlCount - 1 do
            let control = scene.Controls.[i]
            if control.Stop >= 0 && control.Stop = state.Focus then
                scrollDetail (revealed scene.Detail detailScroll control.Bounds 8)

    let makeEditors () : Editor option[] =
        match state.Draft with
        | Some draft when not draft.Confirming ->
            Array.init draft.Values.Length (fun i ->
                let kind = draft.Offer.Fields.[i].Kind
                if kind = MachineProtocol.Toggle || kind = MachineProtocol.Choice then None
                else
                    let value, widget = MachinesWidgets.editor draft.Values.[i]
                    Some { Value = value; Widget = widget })
        | _ -> Array.zeroCreate<Editor option> 0

    /// Bring the scene up to date with the model. Every event that can change
    /// the model ends here.
    let sync () : unit =
        if width > 0 && height > 0 then
            if revision <> state.Revision || scene.Width <> width || scene.Height <> height then
                let changed = screen <> state.Screen
                let resized = scene.Width <> width || scene.Height <> height
                if changed then
                    editors <- makeEditors ()
                    detailScroll <- 0
                    shownFocus <- -1
                    screen <- state.Screen
                scene <- layout state editors width height
                revision <- state.Revision
                capture <- Nothing
                scrollList listScroll
                scrollDetail detailScroll
                if changed || resized then revealMachine ()
                if resized then revealFocus ()
            if shownFocus <> state.Focus then
                shownFocus <- state.Focus
                revealFocus ()
                let field = MachinesModel.editing state
                if field >= 0 then
                    match editors.[field] with
                    | Some editor -> editor.Widget.Select 0 (editor.Value.Peek().Length)
                    | None -> ()

    let dragBar (p: Pane) (y: int) : int =
        (y - p.Bar.Y) * p.Total / (max 1 p.Bar.Height) - p.View.Height / 2

    let pointEditor (field: int) (control: int) (down: bool) : unit =
        match editors.[field] with
        | Some editor ->
            let area = controlArea control
            editor.Widget.Control.Element.Pointer down (mx - area.X) (my - area.Y)
        | None -> ()

    let pointerDown () : unit =
        hover <- hit mx my
        if hover >= 0 then
            let control = scene.Controls.[hover]
            match control.Look with
            | Field field ->
                capture <- Drag(field, hover)
                MachinesModel.perform state control.Command
                shownFocus <- state.Focus // the click places the caret itself
                pointEditor field hover true
            | Push | MachineRow _ -> capture <- Press hover
        elif inside scene.List.Bar mx my then
            capture <- ListBar
            scrollList (dragBar scene.List my)
        elif inside scene.Detail.Bar mx my then
            capture <- DetailBar
            scrollDetail (dragBar scene.Detail my)

    let pointerUp () : unit =
        let was = capture
        capture <- Nothing
        hover <- hit mx my
        match was with
        | Press control when control = hover -> MachinesModel.perform state scene.Controls.[control].Command
        | _ -> ()

    let editKey (field: int) (code: int) (mods: int) : unit =
        match editors.[field] with
        | Some editor ->
            MachinesWidgets.editorKey editor.Widget.Control.Element code mods
            MachinesModel.setValue state field (editor.Value.Peek())
        | None -> ()

    let selectTab (delta: int) : unit =
        let mutable current = 0
        for i = 0 to state.Tabs.Length - 1 do
            if state.Tabs.[i] = state.Tab then current <- i
        MachinesModel.perform state (SelectTab(current + delta))

    let selectMachine (row: int) : unit =
        MachinesModel.perform state (SelectMachine(max 0 (min row (state.Rows.Length - 1))))

    /// first is false for auto-repeat, which may navigate and type but never act.
    let keyDown (code: int) (first: bool) (mods: int) : unit =
        let plain = mods &&& 0xdd = 0 // no Control, Alt or Meta
        let modal = state.Draft.IsSome
        let field = MachinesModel.editing state
        let page = max LineHeight (scene.Detail.View.Height - LineHeight)
        match code with
        | 15 -> // Tab
            if plain then MachinesModel.cycle state (if mods &&& 0x22 <> 0 then -1 else 1)
        | 1 -> if first then MachinesModel.perform state Cancel // Escape
        | 63 -> if first then MachinesModel.perform state Refresh // F5
        | 28 | 96 -> // Enter, keypad Enter
            if first && plain then
                held <- code
                MachinesModel.activate state
        | 57 when field < 0 -> // Space
            if first && plain then
                held <- code
                MachinesModel.activate state
        | 104 -> scrollDetail (detailScroll - page) // Page Up
        | 109 -> scrollDetail (detailScroll + page) // Page Down
        | _ when field >= 0 -> editKey field code mods
        | 103 -> if modal then scrollDetail (detailScroll - LineHeight) else selectMachine (state.Current - 1)
        | 108 -> if modal then scrollDetail (detailScroll + LineHeight) else selectMachine (state.Current + 1)
        | 102 -> if modal then scrollDetail 0 else selectMachine 0
        | 107 -> if modal then scrollDetail scene.Detail.Total else selectMachine (state.Rows.Length - 1)
        | _ when not first || not plain -> ()
        | 105 -> selectTab (-1)
        | 106 -> selectTab 1
        | 49 -> MachinesModel.perform state NewMachine // N
        | _ -> if code >= 2 && code <= 10 then MachinesModel.perform state (SelectTab(code - 2)) // 1 to 9

    /// The machine's name, then its source on the left and state on the right.
    let paintRow (r: Wisp.Tk86Raster.Raster) (control: Control) (source: string) (over: bool) : unit =
        let background =
            if control.Selected then MachinesWidgets.Selection
            elif over then 0xececec
            else MachinesWidgets.Paper
        let ink = if control.Selected then MachinesWidgets.SelectionInk else MachinesWidgets.Ink
        let muted = if control.Selected then MachinesWidgets.SelectionInk else MutedInk
        r.Rect(0, 0, r.Width, r.Height, background)
        let note = min (MachinesWidgets.measure control.Note) (r.Width / 2)
        let y = (RowHeight - LineHeight) / 2
        MachinesWidgets.label r 12 y (max 0 (r.Width - 18)) ink control.Text
        MachinesWidgets.label r 12 (y + LineHeight) (max 0 (r.Width - note - 30)) muted source
        MachinesWidgets.label r (r.Width - note - 6) (y + LineHeight) note muted control.Note

    let paintControl (canvas: Window.Canvas.T) (index: int) : unit =
        let control = scene.Controls.[index]
        let r = MachinesWidgets.surface canvas control.Bounds
        let enabled = MachinesModel.allowed state control.Command
        let pressed =
            match capture with
            | Press target -> target = index && hover = index
            | _ -> false
        let over =
            enabled && hover = index &&
            (match capture with
             | Nothing -> true
             | _ -> pressed)
        let ring = focused && control.Stop >= 0 && control.Stop = state.Focus
        match control.Look with
        | Push -> MachinesWidgets.button r control.Text over pressed ring (not enabled) control.Selected control.Danger
        | MachineRow source -> paintRow r control source over
        | Field field ->
            match editors.[field] with
            | Some editor ->
                let element = editor.Widget.Control.Element
                element.Focused <- ring
                element.Paint r
            | None -> ()

    let paintPlace (canvas: Window.Canvas.T) (place: int) : unit =
        let view = viewport place
        let offset = scrolled place
        let clipped = Window.Canvas.clip canvas view
        let content = Window.Canvas.translate clipped view.X (view.Y - offset)
        let text = MachinesWidgets.surface content (box 0 0 view.Width (offset + view.Height))
        let shown (y: int) (size: int) : bool = y < offset + view.Height && y + size > offset
        for i = 0 to scene.LineCount - 1 do
            let line = scene.Lines.[i]
            if line.Place = place && shown line.Y LineHeight then
                MachinesWidgets.label text line.X line.Y line.Width line.Color line.Text
        for i = 0 to scene.ControlCount - 1 do
            let control = scene.Controls.[i]
            if control.Place = place && shown control.Bounds.Y control.Bounds.Height then paintControl content i

    let paintPane (canvas: Window.Canvas.T) (p: Pane) (offset: int) : unit =
        if p.Box.Width > 0 && p.Box.Height > 0 then
            MachinesWidgets.pane (MachinesWidgets.surface canvas p.Box) MachinesWidgets.Paper
            MachinesWidgets.scrollbar (MachinesWidgets.surface canvas p.Bar) p.Total offset p.View.Height

    member _.Receive(reply: MachineProtocol.Reply) : unit =
        MachinesModel.receive state reply
        sync ()

    member _.Paint (config: Window.Configuration) (canvas: Window.Canvas.T) : unit =
        Window.Canvas.fill canvas config.Bounds MachinesWidgets.Face
        paintPane canvas scene.List listScroll
        paintPane canvas scene.Detail detailScroll
        MachinesWidgets.pane (MachinesWidgets.surface canvas scene.Status) MachinesWidgets.Face
        paintPlace canvas Chrome
        paintPlace canvas InList
        paintPlace canvas InDetail

    member _.Handle (config: Window.Configuration) (event: Window.Event) : Window.Rect =
        match event with
        | Window.Configure ->
            width <- config.Bounds.Width
            height <- config.Bounds.Height
            sync ()
            config.Bounds
        | Window.Focus entered ->
            focused <- entered
            if not entered then
                capture <- Nothing
                held <- 0
            config.Bounds
        | Window.Key(code, value, mods) ->
            if value = 0 then
                if code = held then held <- 0
                Window.unchanged ()
            elif code = held then Window.unchanged ()
            else
                keyDown code (value = 1) mods
                sync ()
                config.Bounds
        | Window.Pointer(x, y, _) ->
            mx <- x
            my <- y
            match capture with
            | Drag(field, control) ->
                pointEditor field control false
                controlArea control
            | ListBar ->
                scrollList (dragBar scene.List y)
                config.Bounds
            | DetailBar ->
                scrollDetail (dragBar scene.Detail y)
                config.Bounds
            | Nothing | Press _ ->
                let before = hover
                hover <- hit x y
                if hover = before then Window.unchanged ()
                else Window.union (controlArea before) (controlArea hover)
        | Window.Button(0x110, value) ->
            if value = 1 then pointerDown () else pointerUp ()
            sync ()
            config.Bounds
        | Window.Scroll(wheel, _) when wheel <> 0 ->
            let delta = -3 * LineHeight * wheel
            if inside scene.List.Box mx my then scrollList (listScroll + delta)
            else scrollDetail (detailScroll + delta)
            config.Bounds
        | _ -> Window.unchanged ()

/// Build the window and request the first catalog. The caller delivers each
/// reply to the returned function, then invalidates the window.
let start (client: MachineProtocol.Client) : Window.Application * (MachineProtocol.Reply -> unit) =
    let session = Session(client)
    let app: Window.Application =
        { Handle = (fun config event -> session.Handle config event)
          Paint = (fun config canvas -> session.Paint config canvas) }
    app, (fun reply -> session.Receive reply)
