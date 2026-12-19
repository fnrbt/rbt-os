module WasmApp

open AppCanvas

// Each instance gives Wasm a private page. View is the last moves:board
// reply for painting; inputs never send the board or move count back.
type private State =
    { Memory: byte[]
      mutable View: int64
      mutable Cursor: int
      mutable Level: int
      mutable Down: bool
      mutable Left: int
      mutable Top: int
      mutable Scale: int
      mutable Side: int
      mutable MenuTop: int }

let private board s = s.View &&& 0xffffffffL

let private lights input = Some (WasmLights.run input)

let private step s action =
    match WasmHistory.run s.Memory lights (int64 action) with
    | None -> false
    | Some view ->
        s.View <- view
        true

let private start s level =
    if step s (25 + level) then
        s.Level <- level
        s.Cursor <- 12
        true
    else false

let private move s action =
    let before = s.View
    step s action && s.View <> before

let private press s tile =
    if move s tile then
        s.Cursor <- tile
        true
    else false

let private key s code _mods =
    match code with
    | 2 | 3 | 4 -> start s (code - 2)
    | 19 -> start s s.Level
    | 44 -> move s 28 // Z: undo, including the winning move
    | 57 | 28 -> press s s.Cursor
    | _ ->
        let i = s.Cursor
        let target =
            if code = 103 && i >= 5 then i - 5
            elif code = 108 && i < 20 then i + 5
            elif code = 105 && i % 5 > 0 then i - 1
            elif code = 106 && i % 5 < 4 then i + 1
            else i
        s.Cursor <- target
        target <> i && board s <> 0L

let private pointer s x y down =
    let clicked = down && not s.Down
    s.Down <- down
    if not clicked then false
    else
        let dx = x - s.Left
        let dy = y - s.Top
        let size = s.Scale * 10
        if dx >= 0 && dx < size * 5 && dy >= 0 && dy < size * 5 then
            press s (5 * (dy / size) + dx / size)
        elif s.Side > 0 && x >= s.Side && x < s.Side + 152 then
            let row = y - s.MenuTop
            if row >= 28 && row < 54 && (x - s.Side) % 52 < 48 then start s ((x - s.Side) / 52)
            elif row >= 190 && row < 216 then start s s.Level
            else false
        else false

let private drawBoard s (canvas: Canvas) =
    let size = 50 * s.Scale
    canvas.Fill (s.Left - 4) (s.Top - 4) (size + 8) (size + 8) 0x101927
    let scene = board s ||| (int64 s.Cursor <<< 40)
    for tile = 0 to 24 do
        let sprite = scene ||| (int64 tile <<< 32)
        let left = s.Left + (tile % 5) * 10 * s.Scale
        let top = s.Top + (tile / 5) * 10 * s.Scale
        for y = 0 to 9 do
            let row = sprite ||| (int64 y <<< 56)
            let mutable first = 0
            let mutable color = int (WasmLamp.run row)
            // Coalesce equal pixels before crossing the Canvas boundary.
            for x = 1 to 10 do
                let next = if x = 10 then -1 else int (WasmLamp.run (row ||| (int64 x <<< 48)))
                if color <> next then
                    canvas.Fill (left + first * s.Scale) (top + y * s.Scale) ((x - first) * s.Scale) s.Scale color
                    first <- x
                    color <- next

let private paint s (canvas: Canvas) =
    let w = canvas.Width
    let h = canvas.Height
    let wide = w >= 392 && h >= 232
    let width = if wide then w - 190 else w
    let height = if wide || h < 112 then h else h - 56
    s.Scale <- max 1 (min ((width - 16) / 50) ((height - 16) / 50))
    s.Left <- (width - 50 * s.Scale) / 2
    s.Top <- (h - 50 * s.Scale) / 2
    s.Side <- if wide then w - 174 else 0
    s.MenuTop <- (h - 216) / 2
    canvas.Fill 0 0 w h 0x182336
    drawBoard s canvas
    let won = board s = 0L
    let accent = 0x63EAD0
    if wide then
        let x = s.Side
        let y = s.MenuTop
        canvas.Fill width 0 190 h 0x101927
        canvas.Text x y 0xFFD166 "WASM LIGHTS"
        for i = 0 to 2 do
            let left = x + i * 52
            let selected = s.Level = i
            canvas.Fill left (y + 28) 48 26 (if selected then accent else 0x25344A)
            canvas.Text (left + 20) (y + 33) (if selected then 0x101927 else 0xDEEAFF) (string (i + 1))
        canvas.Text x (y + 66) 0xDEEAFF "Moves"
        canvas.Text (x + 56) (y + 66) 0xDEEAFF (string (int (s.View >>> 32)))
        canvas.Text x (y + 96) accent (if won then "All dark! Solved." else "Turn all lights off")
        canvas.Text x (y + 120) 0xA2B5D0 "Tap to flip a cross"
        canvas.Text x (y + 140) 0xA2B5D0 "Arrows + Space"
        canvas.Text x (y + 160) 0xA2B5D0 "1-3  Pick puzzle"
        canvas.Fill x (y + 190) 152 26 0x25344A
        canvas.Text (x + 40) (y + 195) 0xDEEAFF "R  Reset"
    elif h >= 112 then
        canvas.Text 8 6 accent (if won then "Solved!" else "Turn all lights off")
        canvas.Text 8 (h - 22) 0xDEEAFF "R Reset  1-3 Puzzle"

let create () : App =
    let s =
        { Memory = Array.zeroCreate<byte> 65536; View = 0L; Cursor = 12; Level = 0; Down = false
          Left = 0; Top = 0; Scale = 0; Side = 0; MenuTop = 0 }
    start s 0 |> ignore
    { Paint = paint s; Key = key s; Pointer = pointer s }
