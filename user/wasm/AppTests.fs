module AppTests

open AppCanvas

let play (scenes: int64[]) (frames: byte[]) =
    let app = WasmApp.create ()
    let paint frame moves w h left top scale =
        let pixels = Array.create (w * h) -1
        let labels = ResizeArray<string>()
        let fill x y width height color =
            for row = y to y + height - 1 do
                System.Array.Fill(pixels, color, row * w + x, width)
        app.Paint { Width = w; Height = h; Fill = fill; Text = fun _ _ _ text -> labels.Add text }
        for y = 0 to 49 do
            for x = 0 to 49 do
                let tile = (y / 10) * 5 + x / 10
                let input = scenes.[frame] ||| (int64 tile <<< 32) ||| (int64 (x % 10) <<< 48) ||| (int64 (y % 10) <<< 56)
                let expected = System.BitConverter.ToInt32(frames, 4 * (frame * 2500 + y * 50 + x))
                if WasmTestLamp.run input <> int64 expected then failwithf "Shader mismatch at %016X" input
                for dy = 0 to scale - 1 do
                    for dx = 0 to scale - 1 do
                        let actual = pixels.[(top + y * scale + dy) * w + left + x * scale + dx]
                        if actual <> expected then failwithf "Frame %d at %d,%d: expected %06X, got %06X" frame x y expected actual
        if labels.Contains("All dark! Solved.") <> (scenes.[frame] &&& 0x1ffffffL = 0L) then failwith "Solved status"
        if w >= 392 then
            let index = labels.IndexOf("Moves")
            if index < 0 || labels.[index + 1] <> string moves then failwithf "Expected %d moves" moves
    let wide frame moves = paint frame moves 480 320 20 35 5
    let noUndo () = if app.Key 44 0 then failwith "Undo crossed the start of a puzzle"
    let key code = if not (app.Key code 0) then failwithf "Ignored key %d" code
    let tap x y =
        if not (app.Pointer x y true) then failwithf "Ignored tap %d,%d" x y
        if app.Pointer (x + 20) y true || app.Pointer x y false then failwith "Duplicate press during drag or release"
    wide 0 0
    noUndo ()
    tap 145 160
    wide 1 1
    let other = WasmApp.create ()
    if other.Key 44 0 then failwith "Undo leaked across instances"
    key 44
    wide 0 0
    noUndo ()
    key 28
    wide 1 1
    key 19
    noUndo ()
    wide 0 0
    key 106
    wide 2 0
    key 57
    wide 3 1
    key 44
    wide 2 0
    key 57
    tap 374 92
    noUndo ()
    wide 4 0
    key 57
    key 4
    noUndo ()
    wide 5 0
    key 2
    paint 0 0 256 256 53 53 3
    tap 128 128
    wide 1 1
    tap 380 254
    noUndo ()
    for x, y in [95, 110; 195, 110; 95, 210; 195, 210] do tap x y
    wide 6 4
    if app.Key 57 0 then failwith "Solved board unlocked without restart"
    key 44
    wide 7 3
    key 57
    wide 6 4
    for _ = 1 to 4 do key 44
    noUndo ()
    key 19
    wide 0 0
