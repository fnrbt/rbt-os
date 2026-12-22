module WasmApp

open AppCanvas

// Each instance gives Wasm a private page. View is the last moves:board
// reply for painting; inputs never send the board or move count back.
type private State =
    { Memory: byte[]
      mutable Store: Store option
      mutable Share: WasmProgram.Result option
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

// WasmHistory's page starts with move count, undo depth and a ring of
// 8192 little-endian boards. Persist only the live range, oldest first;
// never publish stale slots, unused linear memory or managed addresses.
let private slot move = 8 + 4 * (move &&& 8191)

let private readWord (memory: byte[]) at =
    int memory.[at] ||| (int memory.[at + 1] <<< 8) |||
    (int memory.[at + 2] <<< 16) ||| (int memory.[at + 3] <<< 24)

let private writeWord (memory: byte[]) at n =
    for i = 0 to 3 do memory.[at + i] <- byte (n >>> (8 * i))

let private save s =
    match s.Store with
    | None -> ()
    | Some store ->
        let moves = int (s.View >>> 32)
        let depth = readWord s.Memory 4
        store.Save (20 + 4 * depth) (fun dest ->
            dest.Word 0 s.Level
            dest.Word 4 s.Cursor
            dest.Word 8 moves
            dest.Word 12 depth
            for i = 0 to depth do
                dest.Word (16 + 4 * i) (readWord s.Memory (slot (moves - depth + i)))) |> ignore

let private load s (source: Reader) =
    if source.Size < 20 then false
    else
        let level = source.Word 0
        let cursor = source.Word 4
        let moves = source.Word 8
        let depth = source.Word 12
        let mutable ok =
            level >= 0 && level < 3 && cursor >= 0 && cursor < 25 &&
            depth >= 0 && depth <= 8191 && depth <= moves && source.Size = 20 + 4 * depth
        // Until the ring has wrapped, the first board must be this puzzle.
        if ok && depth = moves then
            ok <- source.Word 16 = int (WasmLights.run (int64 (25 + level) <<< 32))
        let mutable i = 0
        while ok && i <= depth do
            let bits = source.Word (16 + 4 * i)
            ok <- bits >= 0 && bits <= 0x1ffffff && (bits <> 0 || i = depth)
            i <- i + 1
        if not ok then false
        else
            s.Level <- level
            s.Cursor <- cursor
            writeWord s.Memory 0 moves
            writeWord s.Memory 4 depth
            for j = 0 to depth do
                writeWord s.Memory (slot (moves - depth + j)) (source.Word (16 + 4 * j))
            // An unbound action queries the restored module without a move.
            step s 29

let private attach s (store: Store) =
    s.Store <- Some store
    store.Load (load s) |> ignore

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

// Give the encoder a read capability for a snapshot, not the undo ring,
// the app's store, or a window. '#' is lit, '.' dark, in screen order.
let private share s =
    let bits = board s
    let header = "Wasm Lights " + string (s.Level + 1) + "\nMoves: " + string (int (s.View >>> 32)) + "\n"
    let length = header.Length + 30
    let read i =
        if i < 0 || i >= length then None
        elif i < header.Length then Some (byte header.[i])
        else
            let cell = i - header.Length
            if cell % 6 = 5 then Some 10uy
            elif bits &&& (1L <<< (cell - cell / 6)) <> 0L then Some 35uy
            else Some 46uy
    match WasmQr.run read length with
    | Some qr when qr.Value > 0 && qr.Value < qr.Size ->
        let n = int qr.Memory.[qr.Value]
        if n >= 21 && n <= 57 && n % 4 = 1 && qr.Size - qr.Value > (n * n + 7) / 8 then
            s.Share <- Some qr
            true
        else false
    | _ -> false

let private drawShare (qr: WasmProgram.Result) (canvas: Canvas) =
    let n = int qr.Memory.[qr.Value]
    let w = canvas.Width
    let h = if canvas.Height >= n + 40 then canvas.Height - 32 else canvas.Height
    let scale = min w h / (n + 8) // four white modules on every edge
    canvas.Fill 0 0 w canvas.Height 0xffffff
    if scale > 0 then
        let left = (w - n * scale) / 2
        let top = (h - n * scale) / 2
        for y = 0 to n - 1 do
            for x = 0 to n - 1 do
                let i = y * n + x
                if int qr.Memory.[qr.Value + 1 + i / 8] &&& (1 <<< (i % 8)) <> 0 then
                    canvas.Fill (left + x * scale) (top + y * scale) scale scale 0
    else canvas.Text 0 0 0 "Enlarge for QR"
    if h < canvas.Height then canvas.Text (max 0 ((w - 144) / 2)) (h + 8) 0x182336 "Q / Esc  Back"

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
        canvas.Text x (y + 160) accent "Q  Share puzzle"
        canvas.Fill x (y + 190) 152 26 0x25344A
        canvas.Text (x + 40) (y + 195) 0xDEEAFF "R  Reset"
    elif h >= 112 then
        canvas.Text 8 6 accent (if won then "Solved!" else "Turn all lights off")
        canvas.Text 8 (h - 22) 0xDEEAFF "R Reset  1-3 Puzzle"

let create () : App =
    let s =
        { Memory = Array.zeroCreate<byte> 65536; Store = None; Share = None; View = 0L; Cursor = 12; Level = 0; Down = false
          Left = 0; Top = 0; Scale = 0; Side = 0; MenuTop = 0 }
    start s 0 |> ignore
    let changed redraw =
        if redraw then save s
        redraw
    let closeShare () =
        s.Share <- None
        true
    let onKey code mods =
        match s.Share with
        | Some _ -> (code = 16 || code = 1) && closeShare ()
        | None -> if code = 16 then share s else changed (key s code mods)
    let onPointer x y down =
        let clicked = down && not s.Down
        match s.Share with
        | Some _ ->
            s.Down <- down
            clicked && closeShare ()
        | None when clicked && s.Side > 0 && x >= s.Side && x < s.Side + 152 &&
                    y >= s.MenuTop + 156 && y < s.MenuTop + 180 ->
            s.Down <- true
            share s
        | None -> changed (pointer s x y down)
    { Attach = attach s
      Paint = fun canvas -> match s.Share with Some qr -> drawShare qr canvas | None -> paint s canvas
      Key = onKey
      Pointer = onPointer }
