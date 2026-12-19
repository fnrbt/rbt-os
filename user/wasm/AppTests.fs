module AppTests

open AppCanvas

let play (scenes: int64[]) (frames: byte[]) =
    let app = WasmApp.create ()
    let paint frame w h left top scale =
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
    let wide frame = paint frame 480 320 20 35 5
    let key code = if not (app.Key code 0) then failwithf "Ignored key %d" code
    let tap x y =
        if not (app.Pointer x y true) then failwithf "Ignored tap %d,%d" x y
        if app.Pointer (x + 20) y true || app.Pointer x y false then failwith "Duplicate press during drag or release"
    wide 0
    tap 145 160
    wide 1
    key 19
    wide 0
    key 106
    wide 2
    key 57
    wide 3
    tap 374 92
    wide 4
    key 4
    wide 5
    key 2
    paint 0 256 256 53 53 3
    tap 128 128
    wide 1
    tap 380 254
    for x, y in [95, 110; 195, 110; 95, 210; 195, 210] do tap x y
    wide 6
    if app.Key 57 0 then failwith "Solved board unlocked without restart"
