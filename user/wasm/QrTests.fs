module QrTests

open AppCanvas

let private check (run: (int -> byte option) -> int -> WasmProgram.Result option) (input: byte[]) (matrix: byte[]) =
    let mutable reads = 0
    let read i =
        if i <> reads || i >= input.Length then failwithf "Invalid read %d" i
        reads <- reads + 1
        Some input.[i]
    match run read input.Length with
    | Some result ->
        if result.Size <> 131072 || reads <> input.Length then failwith "Missing allocation or input"
        for i = 0 to matrix.Length - 1 do
            if result.Memory.[result.Value + i] <> matrix.[i] then
                failwithf "Wrong QR byte %d for length %d" i input.Length
    | None -> failwithf "Trap for length %d" input.Length

let private vectors path =
    use file = new System.IO.BinaryReader(System.IO.File.OpenRead path)
    while file.BaseStream.Position < file.BaseStream.Length do
        let input = file.ReadBytes(file.ReadInt32())
        let matrix = file.ReadBytes(file.ReadInt32())
        check WasmFreshQr.run input matrix
        check WasmQr.run input matrix
    for run in [WasmFreshQr.run; WasmQr.run] do
        for length in [-1; 214] do
            match run (fun _ -> failwith "Oversized request touched capability") length with
            | Some result when result.Value = 0 && result.Size = 65536 -> ()
            | _ -> failwith "Oversized request allocated or succeeded"
        let seen = ResizeArray<int>()
        let deny i =
            seen.Add i
            if i = 3 then None else Some (byte i)
        if run deny 20 <> None || seen.ToArray() <> [|0;1;2;3|] then failwith "Read continued past denial"

let private edges () =
    let unexpected _ = failwith "Capability reached after trap"
    let grow delta old size =
        match WasmGrow.run unexpected delta with
        | Some result when result.Size = size && result.Value = old -> ()
        | _ -> failwithf "memory.grow %d" delta
    grow 0 1 65536
    grow 1 1 131072
    grow 2 -1 65536
    grow -1 -1 65536
    for run in [WasmBounds.run; WasmWrap.run; WasmDivision.run; WasmRecursion.run; WasmInfinite.run] do
        if run unexpected 1 <> None then failwith "Expected trap"
    match WasmOverlap.run unexpected 0 with
    | Some result when result.Value = 0x03020101 -> ()
    | _ -> failwith "Overlapping memory.copy corrupted source"

let private application directory =
    let app = WasmApp.create ()
    let mutable writes = 0
    app.Attach { Load = fun _ -> false
                 Save = fun _ _ -> writes <- writes + 1; true }
    let key code = if not (app.Key code 0) then failwithf "Ignored key %d" code
    let frame name w h =
        let expected = System.IO.File.ReadAllBytes(directory + "/" + name + ".bin")
        if QrProbe.frame app w h <> expected then failwithf "Share matrix mismatch: %s" name
    let before = QrProbe.frame app 480 320
    if not (app.Pointer 320 218 true) || app.Pointer 320 218 false then failwith "Share button"
    frame "initial" 480 320
    if app.Key 57 0 || app.Key 44 0 then failwith "Changed board under share view"
    key 1
    if QrProbe.frame app 480 320 <> before || writes <> 0 then failwith "Share changed the game"
    key 57
    key 16
    frame "moved" 480 320
    frame "resized" 220 280
    if not (app.Pointer 100 100 true) || app.Pointer 100 100 false then failwith "Tap to close"
    key 44
    key 16
    frame "initial" 480 320
    key 16
    if writes <> 2 || QrProbe.frame app 480 320 <> before then failwith "Lost undo history"

let run directory =
    vectors (directory + "/qr.bin")
    edges ()
    application directory
