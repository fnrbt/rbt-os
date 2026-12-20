module ImageTests

open AppCanvas

let private limits () =
    let check size input result first count =
        let page = Array.zeroCreate<byte> size
        let expected = Array.zeroCreate<byte> size
        System.Array.Fill(expected, 1uy, first, count)
        if result = Some 0L then expected.[0] <- 2uy
        if WasmCountdown.run page input <> result || page <> expected then
            failwithf "Loop effects: %d-byte page, input %d" size input
    check 65536 1L (Some 0L) 0 1
    check 65536 8192L (Some 0L) 0 8192
    check 65536 8193L None 1 8192 // fuel runs out; prior writes stand
    check 65536 65537L None 0 0 // first store traps
    check 65535 1L None 0 0
    check 65537 1L None 0 0
    for width, height, size in [0, 2, 0; 1, 0, 0; -1, -1, 1; 8193, 1, 8193; 3, 4, 11; 1, 1, 2; 8192, 524288, 0] do
        if WasmMono.convert width height (Array.zeroCreate size) <> None then
            failwithf "Accepted %dx%d with %d pixels" width height size

let private images path =
    use data = new System.IO.BinaryReader(System.IO.File.OpenRead path)
    while data.BaseStream.Position < data.BaseStream.Length do
        let w = data.ReadInt32()
        let h = data.ReadInt32()
        let stride = (w + 7) / 8
        let pixels = Array.init (w * h) (fun _ -> data.ReadInt32())
        let expected = data.ReadBytes(stride * h)
        let page = Array.zeroCreate<byte> 65536
        System.Array.Fill(page, 128uy, 32768, w + 1)
        for y = 0 to h - 1 do
            System.Buffer.BlockCopy(pixels, 4 * y * w, page, 0, 4 * w)
            if WasmTestDither.run page (int64 w) <> Some (int64 stride) then failwith "Scanline failed"
            for i = 0 to stride - 1 do
                if page.[40961 + i] <> expected.[y * stride + i] then
                    failwithf "Fresh lowering: %dx%d, row %d byte %d" w h y i
        if WasmMono.convert w h pixels <> Some expected then failwithf "OS conversion: %dx%d" w h

// Capture only the document, excluding the surrounding toolbars.
let private frame (app: App) zoom =
    let w, h = 400 * zoom, 240 * zoom
    let surface = Array.create ((w + 80) * (h + 80)) -1
    let fill x y width height color =
        for row = y to y + height - 1 do
            System.Array.Fill(surface, color, row * (w + 80) + x, width)
    app.Paint { Width = w + 80; Height = h + 80; Fill = fill; Text = fun _ _ _ _ -> () }
    Array.init (w * h) (fun i -> surface.[(40 + i / w) * (w + 80) + 40 + i % w])

let private editor () =
    let mutable saved = [||]
    let store =
        { Load = fun consume ->
            saved.Length > 0 &&
            consume { Size = saved.Length * 4
                      Word = fun i -> saved.[i / 4]
                      Text = fun () -> failwith "Unexpected text read" }
          Save = fun size produce ->
            saved <- Array.zeroCreate (size / 4)
            produce { Word = fun i v -> saved.[i / 4] <- v
                      Text = fun _ _ -> failwith "Unexpected text write" }
            true }
    let app = ImageApp.create ()
    app.Attach store
    let key code = if not (app.Key code 0) then failwithf "Ignored command %d" code
    let original = frame app 1
    app.Pointer 120 100 true |> ignore
    app.Pointer 200 140 false |> ignore
    let color = frame app 1
    if color = original then failwith "Missing drawing"
    let packed = (WasmMono.convert 400 240 color).Value
    let mono = Array.init color.Length (fun i -> if int packed.[i / 8] &&& (128 >>> (i % 8)) = 0 then 0xffffff else 0)
    key 50
    if frame app 1 <> mono then failwith "Mono did not use the edited document"
    key 44
    if frame app 1 <> color then failwith "Undo lost color layers"
    key 21
    let zoomed = frame app 2
    for i = 0 to zoomed.Length - 1 do
        if zoomed.[i] <> mono.[(i / 1600) * 400 + (i % 800) / 2] then failwithf "Redo at 2x, pixel %d" i
    let other = ImageApp.create ()
    if frame other 1 <> original then failwith "Filter leaked to another instance"
    other.Attach store
    if frame other 1 <> mono then failwith "Restore lost filter"
    if not (other.Pointer 440 300 true) || other.Pointer 440 300 false then failwith "Mono button"
    if frame other 1 <> color then failwith "Filter baked into layers"
    if not (other.Key 111 0) || frame other 1 <> original then failwith "Delete after restore"
    if frame app 1 <> mono then failwith "Another editor changed the current document"

let run path =
    limits ()
    images path
    editor ()
