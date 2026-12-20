module ImageApp

open AppCanvas
open ImageEditCore

type private Layer = Drawing<int, int>

type private Editor =
    { mutable Versions: History<Layer list>
      mutable Store: Store option
      Palette: int[]
      mutable Color: int
      mutable Tool: int
      mutable Width: int
      mutable Height: int
      mutable Down: bool
      mutable Dragging: bool
      mutable StartX: int
      mutable StartY: int
      mutable Preview: Layer option
      mutable DisplayId: int
      mutable Display: Layer[]
      mutable Count: int }

// 400 x 240 document. Keep the composition in editable layers, including
// the starting image, so Delete and history work on it just like user art.
let private sunset () =
    let layer x y w h shape = { X = x; Y = y; Width = w; Height = h; Shape = shape }
    [ layer 268 197 32 3 (Rectangle 0xffaa82)
      layer 251 181 52 3 (Rectangle 0xffaa82)
      layer 242 166 79 4 (Rectangle 0xffcc80)
      layer 231 153 94 4 (Rectangle 0xffdd90)
      layer 0 144 400 96 (Gradient(0x4264ad, 0x1b2350, false))
      layer 0 133 132 30 (Ellipse 0x232755)
      layer 33 117 160 54 (Ellipse 0x383e76)
      layer 227 50 106 106 (Ellipse 0xffdd90)
      layer 0 0 400 144 (Gradient(0x4a65bd, 0xffaa82, false)) ]

// Keep the current editable layers, not a screenshot or the history tree.
// Store oldest first so the newest-first list can be rebuilt in one pass.
let private layerSize = 28

let private save (s: Editor) =
    match s.Store with
    | None -> ()
    | Some store ->
        let layers = (current s.Versions).Doc
        let size = 8 + List.length layers * layerSize
        store.Save size (fun dest ->
            dest.Word 0 s.Tool
            dest.Word 4 s.Color
            let mutable at = size
            for layer in layers do
                at <- at - layerSize
                dest.Word at layer.X
                dest.Word (at + 4) layer.Y
                dest.Word (at + 8) layer.Width
                dest.Word (at + 12) layer.Height
                let struct (kind, first, last) =
                    match layer.Shape with
                    | Rectangle rgb -> struct (0, rgb, 0)
                    | Ellipse rgb -> struct (1, rgb, 0)
                    | Gradient(a, b, horizontal) -> struct ((if horizontal then 2 else 3), a, b)
                dest.Word (at + 16) kind
                dest.Word (at + 20) first
                dest.Word (at + 24) last) |> ignore

let private load (s: Editor) (source: Reader) =
    if source.Size < 8 || (source.Size - 8) % layerSize <> 0 then false
    else
        let tool = source.Word 0
        let color = source.Word 4
        let mutable ok = tool >= 0 && tool <= 2 && color >= 0 && color < s.Palette.Length
        let mutable layers = []
        let mutable at = 8
        while ok && at < source.Size do
            let x = source.Word at
            let y = source.Word (at + 4)
            let width = source.Word (at + 8)
            let height = source.Word (at + 12)
            let kind = source.Word (at + 16)
            let first = source.Word (at + 20)
            let last = source.Word (at + 24)
            ok <- x >= 0 && width > 0 && width <= 400 - x &&
                  y >= 0 && height > 0 && height <= 240 - y &&
                  kind >= 0 && kind <= 3 && first >= 0 && first <= 0xffffff &&
                  last >= 0 && last <= 0xffffff
            if ok then
                let shape =
                    if kind = 0 then Rectangle first
                    elif kind = 1 then Ellipse first
                    else Gradient(first, last, kind = 2)
                layers <- { X = x; Y = y; Width = width; Height = height; Shape = shape } :: layers
            at <- at + layerSize
        if ok then
            s.Tool <- tool
            s.Color <- color
            s.Versions <- history layers
        ok

let private attach (s: Editor) (store: Store) =
    s.Store <- Some store
    store.Load (load s) |> ignore

let private select (s: Editor) tool color =
    if s.Tool = tool && s.Color = color then false
    else
        s.Tool <- tool
        s.Color <- color
        save s
        true

let private mix a b n steps =
    let channel shift =
        let first = (a >>> shift) &&& 255
        let last = (b >>> shift) &&& 255
        (first * (steps - n) + last * n) / steps
    (channel 16 <<< 16) ||| (channel 8 <<< 8) ||| channel 0

// Test pixel centers against the ellipse, walking each half-span outwards
// from the previous row. The lower half is a mirror of the upper one.
let private ellipse (canvas: Canvas) x y w h rgb =
    let ww = int64 w * int64 w
    let hh = int64 h * int64 h
    let mutable inset = w / 2
    for row = 0 to (h - 1) / 2 do
        let dy = int64 (h - 1 - 2 * row)
        let span = ww * (hh - dy * dy)
        let mutable dx = int64 (w + 1 - 2 * inset)
        while inset > 0 && dx * dx * hh <= span do
            inset <- inset - 1
            dx <- dx + 2L
        let length = w - 2 * inset
        if length > 0 then
            canvas.Fill (x + inset) (y + row) length 1 rgb
            if row <> h - 1 - row then canvas.Fill (x + inset) (y + h - 1 - row) length 1 rgb

let private render (canvas: Canvas) left top scale (layer: Layer) =
    let x = layer.X * scale / 80
    let y = layer.Y * scale / 80
    let w = (layer.X + layer.Width) * scale / 80 - x
    let h = (layer.Y + layer.Height) * scale / 80 - y
    let px = left + x
    let py = top + y
    if w > 0 && h > 0 then
        match layer.Shape with
        | Rectangle color -> canvas.Fill px py w h color
        | Ellipse color -> ellipse canvas px py w h color
        | Gradient(first, last, horizontal) ->
            if horizontal then
                for i = 0 to w - 1 do
                    canvas.Fill (px + i) py 1 h (mix first last i (max 1 (w - 1)))
            else
                for i = 0 to h - 1 do
                    canvas.Fill px (py + i) w 1 (mix first last i (max 1 (h - 1)))

// Snapshots share the tail of a newest-first list. Cache the active order
// for forward painting without a recursive call per layer on the OS stack.
let private display (s: Editor) =
    if s.DisplayId <> s.Versions.CurrentId then
        let layers = (current s.Versions).Doc
        s.Count <- List.length layers
        if s.Count > s.Display.Length then s.Display <- Array.zeroCreate<Layer> (2 * s.Count)
        let mutable i = s.Count
        for layer in layers do
            i <- i - 1
            s.Display.[i] <- layer
        s.DisplayId <- s.Versions.CurrentId

let private zoom w h = max 0 (min ((w - 16) / 5) ((h - 80) / 3))
let private swatchWidth w = min 30 (w / 8)

let private caption index wide =
    match index with
    | 0 -> if wide then "R Rect" else "Rect"
    | 1 -> if wide then "E Oval" else "Oval"
    | 2 -> if wide then "G Grad" else "Grad"
    | 3 -> if wide then "Z Undo" else "Undo"
    | 4 -> if wide then "Y Redo" else "Redo"
    | _ -> if wide then "C Clear" else "Clear"

let private paint (s: Editor) (canvas: Canvas) =
    let w = canvas.Width
    let h = canvas.Height
    if s.Width <> w || s.Height <> h then
        s.Dragging <- false
        s.Preview <- None
        s.Width <- w
        s.Height <- h
    canvas.Fill 0 0 w h 0x141b29
    let scale = zoom w h
    display s
    if scale > 0 then
        let left = (w - 5 * scale) / 2
        let top = (h - 3 * scale) / 2
        canvas.Fill left top (5 * scale) (3 * scale) 0xffffff
        for i = 0 to s.Count - 1 do render canvas left top scale s.Display.[i]
        match s.Preview with
        | Some layer -> render canvas left top scale layer
        | None -> ()
    for i = 0 to 5 do
        let x = i * w / 6
        let size = (i + 1) * w / 6 - x
        let disabled =
            (i = 3 && s.Versions.CurrentId = 0) || (i = 4 && redoTarget s.Versions < 0) || (i = 5 && s.Count = 0)
        let wide = size >= 64
        let offset = (size - (if wide then 48 else 32) - (if i = 5 then 8 else 0)) / 2
        canvas.Fill (x + 2) 4 (size - 4) 28 (if i = s.Tool then 0x3267ba else 0x25334b)
        canvas.Text (x + offset) 10 (if disabled then 0x8593ab else 0xffffff) (caption i wide)
    let step = swatchWidth w
    for i = 0 to s.Palette.Length - 1 do
        let x = step * i
        if s.Color = i then canvas.Fill (x + 1) (h - 32) (step - 2) 28 0xffffff
        if step > 8 then canvas.Fill (x + 4) (h - 29) (step - 8) 22 s.Palette.[i]
    if w >= 468 then canvas.Text 252 (h - 26) 0xcbd6ef "Drag to add  Del: top layer"
    elif w >= 344 then canvas.Text 248 (h - 26) 0xcbd6ef "Drag to add"

let private command (s: Editor) index =
    match index with
    | 0 | 1 | 2 -> select s index s.Color
    | 3 | 4 ->
        let changed = if index = 3 then undo s.Versions else redo s.Versions
        if changed then save s
        changed
    | 5 | 6 ->
        match (current s.Versions).Doc with
        | [] -> false
        | _ :: rest ->
            if index = 5 then push s.Versions [] "clear"
            else push s.Versions rest "remove layer"
            save s
            true
    | _ -> false

let private key (s: Editor) code _mods =
    if s.Dragging then
        if code = 1 then s.Dragging <- false; s.Preview <- None; true
        else false
    else
        match code with
        | 19 -> command s 0
        | 18 -> command s 1
        | 34 -> command s 2
        | 44 -> command s 3
        | 21 -> command s 4
        | 46 -> command s 5
        | 111 -> command s 6
        | _ when code >= 2 && code <= 9 -> select s s.Tool (code - 2)
        | _ -> false

let private pointer (s: Editor) x y down =
    let pressed = down && not s.Down
    s.Down <- down
    let w = s.Width
    let h = s.Height
    let scale = zoom w h
    let left = (w - 5 * scale) / 2
    let top = (h - 3 * scale) / 2
    if s.Dragging then
        let color = s.Palette.[s.Color]
        let shape =
            match s.Tool with
            | 1 -> Ellipse color
            | 2 -> Gradient(color, 0xf4f6fc, true)
            | _ -> Rectangle color
        let dx = min 400 (max 0 ((x - left) * 80 / scale))
        let dy = min 240 (max 0 ((y - top) * 80 / scale))
        let layer = dragLayer 3 shape s.StartX s.StartY dx dy
        if down then s.Preview <- layer
        else
            s.Dragging <- false
            s.Preview <- None
            match layer with
            | Some drawing ->
                push s.Versions (drawing :: (current s.Versions).Doc) (name shape)
                save s
            | None -> ()
        true
    elif not pressed then false
    elif x < 0 || x >= w then false
    elif y >= 4 && y < 32 then command s (((x + 1) * 6 - 1) / w)
    elif y >= h - 32 && y < h - 4 && x < swatchWidth w * s.Palette.Length then
        select s s.Tool (x / swatchWidth w)
    elif x >= left && x < left + 5 * scale && y >= top && y < top + 3 * scale then
        s.StartX <- (x - left) * 80 / scale
        s.StartY <- (y - top) * 80 / scale
        s.Dragging <- true
        false
    else false

let create () : App =
    let state =
        { Versions = history (sunset ())
          Store = None
          Palette = [| 0xe85858; 0xffcc33; 0x8aff9e; 0x5fd0ff; 0x4a84e0; 0xbd86ff; 0x11142a; 0xffffff |]
          Color = 0; Tool = 0; Width = 0; Height = 0; Down = false; Dragging = false
          StartX = 0; StartY = 0; Preview = None; DisplayId = -1; Display = [||]; Count = 0 }
    { Attach = attach state; Paint = paint state; Key = key state; Pointer = pointer state }
