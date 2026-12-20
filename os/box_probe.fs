module BoxProbe

open CapRpc

let private check ok reason = if not ok then failwith reason

let private expectText value expected =
    match value with Text s -> check (s = expected) "unexpected service name" | _ -> failwith "expected text"

let private expectError value expected =
    match value with Error e -> check (e = expected) "wrong RPC error" | _ -> failwith "expected RPC error"

let private makeData () =
    let h = bufAllocPrivate 8193<bytes>
    check (h <> 0) "bulk allocation"
    bufWr8 h 0 17
    bufWr8 h 8192 29
    bufFreeze h

let private storage () =
    service "Storage/1" [|
        methodOf 7 "read" emptyKind bytesKind (fun _ -> Bytes (makeData ()))
        methodOf 11 "sum" bytesKind wordKind (fun arg ->
            match arg with
            | Bytes b when bufFrozenLength b = 8193 ->
                Word (int64 (bufFrozenRd8 b 0<bytes> + bufFrozenRd8 b 8192<bytes>))
            | _ -> Error badType)
    |]

let private takeImages image wasm =
    check (boxTake image) "box renderer grant"
    match wasm with
    | Some sample -> check (boxTake sample) "box Wasm grant"
    | None -> ()

let private shareImages image wasm child =
    boxShare image child && (match wasm with Some sample -> boxShare sample child | None -> true)

let private reclaimImages image wasm child =
    boxReclaim image child
    match wasm with Some sample -> boxReclaim sample child | None -> ()

let private rendererLibrary image : Box.Library =
    { Name = "rbt.renderer"; Image = image; Interface = "Renderer/1"; Method = "blend" }

let private renderHost (channel, image) =
    check (boxTake image) "renderer grant"
    let modules = Box.registry [| Box.Scalar (rendererLibrary image) |]
    serve channel (environment [| "modules" |] (fun name ->
        if name = "modules" then modules else Error denied))

let private host (channel, (image, wasm, restricted)) =
    takeImages image wasm
    let renderer = rendererLibrary image
    let libraries =
        match wasm with
        | None -> [| Box.Scalar renderer |]
        | Some sample ->
            [| Box.Scalar renderer; Box.Scalar { Name = "wasm.fold"; Image = sample; Interface = "Fold/1"; Method = "fold" } |]
    let modules = Box.registry libraries
    let store = storage ()
    let parent = environment [| "modules"; "storage" |] (fun name ->
        if name = "modules" then modules
        elif name = "storage" then store
        else Error unknown)
    // Export just the operation, never the image or a direct route.
    let preview = service "Preview/1" [|
        methodOf 9 "sample" objectKind wordKind (fun target ->
            gcCollect ()
            byName target "blend" (Word 0x80004080FFFF0000L))
    |]
    let wrapped = service "Modules/1" [|
        methodOf 3 "open" textKind objectKind (fun arg ->
            match arg with
            | Text name when name = renderer.Name -> Box.instance renderer
            | _ -> Error denied)
    |]
    let sandbox = environment [| "modules"; "preview" |] (fun name ->
        if name = "modules" then wrapped
        elif name = "preview" then preview
        else Error denied)
    serve channel (if restricted then sandbox else parent)

let private start image wasm restricted =
    match spawn "box" 0 (heapSize 524288L<bytes>) 65536L<bytes>
              (fun child -> if shareImages image wasm child then Some (image, wasm, restricted) else None)
              (reclaimImages image wasm) host with
    | None -> failwith "box spawn"
    | Some worker -> worker

let private stop worker =
    let id = CapRpc.stop worker
    let limit = deadlineInMs 2000L<ms>
    while not (rtProcRetired id) && not (deadlinePassed limit) do yield_ ()
    check (rtProcRetired id) "box retirement"

let private bind renderer =
    expectText (describe renderer -1) "Renderer/1"
    match Box.bind renderer "blend" with
    | Some port -> port
    | None -> failwith "renderer signature"

let private checkGrantChannel () =
    let struct (_, tx, rx) = endpointCreate 8
    let struct (_, otherTx, otherRx) = endpointCreate 8
    let data = makeData ()
    check (bufFrozenSend4 tx 1 0 data 0) "RPC grant enqueue"
    check (not (bufFrozenSend4 tx 1 0 data 0) && bufFrozenRefs data = 2) "RPC full ring rollback"
    check (sync (endpointRecvEvent rx) 0 = 1) "RPC grant header"
    let struct (status, _, handle, _) = endpointTryRead3 rx
    check (status = 1 && bufFrozenReceive otherRx handle = noFrozenBuf &&
           not (bufFrozenTake data)) "RPC wrong channel"
    let received = bufFrozenReceive rx handle
    check (received = data && bufFrozenReceive rx handle = noFrozenBuf) "RPC grant replay"
    bufFrozenRelease received
    check (bufFrozenSend4 tx moduleKind 0 data 0) "RPC data grant"
    check (sync (endpointRecvEvent rx) 0 = moduleKind) "RPC data tag"
    let struct (_, _, token, _) = endpointTryRead3 rx
    check (boxReceive rx token = None) "RPC data treated as executable"
    bufFrozenRelease data
    check (bufFrozenRefs data = 0) "RPC grant rollback leak"
    endpointCloseSend tx |> ignore
    endpointCloseRecv rx |> ignore
    endpointCloseSend otherTx |> ignore
    endpointCloseRecv otherRx |> ignore

let private exercise env restricted =
    expectText (describe env -1) "Environment/1"
    expectText (byName env "service" (Word 1L)) "storage"
    expectText (byName restricted "service" (Word 1L)) "preview"
    expectError (byName restricted "service" (Word 2L)) unknown
    expectError (byName restricted "resolve" (Text "storage")) denied
    let store = byName env "resolve" (Text "storage")
    expectText (describe store -1) "Storage/1"
    expectError (invoke store 99 Empty) unknown
    expectError (byName store "read" (Word 0L)) badType
    match byName store "read" Empty with
    | Bytes b ->
        check (bufFrozenLength b = 8193) "RPC payload length"
        match byName store "sum" (Bytes b) with
        | Word 46L -> ()
        | _ -> failwith "RPC shared payload"
        check (bufFrozenRefs b = 1) "RPC borrowed input leaked"
        bufFrozenRelease b
        check (bufFrozenRefs b = 0) "RPC payload leak"
    | _ -> failwith "RPC read"
    release store |> ignore
    let replacement = byName env "resolve" (Text "modules")
    expectError (describe store -1) unknown
    expectText (describe replacement -1) "Modules/1"
    release replacement |> ignore
    putS "[CAP] PASS discovery, delegation, denial, signatures, stale exports, 8193-byte grants\n"

let private exerciseWasm modules limited sample =
    let name = Text "wasm.fold"
    expectError (byName limited "open" name) denied
    match byName modules "load" name with
    | Image loaded ->
        check (boxCall loaded 0x10000002AL = Some 0x700000138L) "Wasm local fold"
        boxRelease loaded
    | _ -> failwith "Wasm load"
    let target = byName modules "open" name
    expectText (describe target -1) "Fold/1"
    match byName target "fold" (Word 42L) with
    | Word 305L -> ()
    | _ -> failwith "Wasm remote fold"
    match byName target "fold" (Word 0x10000002AL) with
    | Word 0x700000138L -> ()
    | _ -> failwith "Wasm remote high word"
    release target |> ignore
    let limit = deadlineInMs 2000L<ms>
    while boxRefs sample <> 1 && not (deadlinePassed limit) do yield_ ()
    check (boxRefs sample = 1) "Wasm instance release"
    putS "[WASM] PASS local and direct fold, restricted environment denied\n"

let private exerciseLifetime env modules sandbox image =
    // Hold distinct imports to the same object, filling the connection's
    // export slots. Releasing one must not invalidate the others.
    let resolve =
        match lookup env "resolve" with
        | Some s -> s.Id
        | None -> failwith "missing resolver"
    let imports = Array.create 128 Empty
    let mutable count = 0
    let mutable full = false
    while count < imports.Length && not full do
        match invoke env resolve (Text "modules") with
        | Error code when code = exhausted -> full <- true
        | Remote _ as cap ->
            imports.[count] <- cap
            count <- count + 1
        | _ -> failwith "unexpected import"
    check (full && count > 1) "export quota"
    gcCollect ()
    release imports.[0] |> ignore
    let next = invoke env resolve (Text "modules")
    expectText (describe next -1) "Modules/1"
    expectError (describe imports.[0] -1) unknown
    expectText (describe imports.[1] -1) "Modules/1"
    for i = 1 to count - 1 do release imports.[i] |> ignore
    release next |> ignore
    // A direct route can be passed again; the old holder loses it atomically.
    // The recipient collects while its method and the borrowed route are live.
    let preview = byName sandbox "resolve" (Text "preview")
    expectError (move preview) denied
    let route = byName modules "open" (Text "rbt.renderer")
    let old = bind route
    match byName preview "sample" (move route) with
    | Word 0xFF7F4080L -> ()
    | _ -> failwith "RPC third-party call"
    check (old 0L = None) "RPC moved route retained"
    release preview |> ignore
    let limit = deadlineInMs 2000L<ms>
    while boxRefs image <> 2 && not (deadlinePassed limit) do yield_ ()
    check (boxRefs image = 2) "borrowed route leaked"
    putS "[CAP] PASS moving GC, export quota, independent releases and third-party call\n"

let private exerciseCancellation sandbox modules image =
    let p = newPipeline ()
    let ticket value =
        match value with Word n when n < 0L -> n | _ -> failwith "expected RPC ticket"
    let cancel key =
        match cancelAnswer p key with
        | Empty -> check (not (pending p)) "cancel left pending answers"
        | _ -> failwith "cancel acknowledgement"
    let name = Text "rbt.renderer"
    let resolve () = ticket (enqueue p sandbox 0L 3 (Text "modules"))
    let openRenderer key = ticket (enqueue p Empty key 3 name)
    let blend key = enqueue p Empty key 2 (Word 0x80004080FFFF0000L)
    let first = resolve ()
    let renderer = openRenderer first
    let mutable last = 0L
    for i = 1 to 5 do last <- ticket (blend renderer)
    expectError (blend renderer) exhausted
    cancel renderer
    expectError (cancelAnswer p renderer) closed
    expectError (awaitAnswer p last) closed
    expectText (describe sandbox -1) "Environment/1"
    let next = resolve ()
    expectError (cancelAnswer p first) closed
    expectError (awaitAnswer p first) closed
    expectError (blend first) closed
    check (pending p) "expired ticket retired live group"
    let selected = ticket (blend (openRenderer next))
    match awaitAnswer p selected with
    | Word 0xFF7F4080L -> ()
    | _ -> failwith "RPC after cancel"
    // A direct handoff cannot become a promised receiver. Its unused
    // worker must retire, but a registry's borrowed image must survive.
    cancel (ticket (enqueue p modules 0L 3 name))
    cancel (ticket (enqueue p modules 0L 2 name))
    let limit = deadlineInMs 2000L<ms>
    while boxRefs image <> 2 && not (deadlinePassed limit) do yield_ ()
    check (boxRefs image = 2) "cancelled route leaked or image released"
    expectText (describe modules -1) "Modules/1"
    putS "[CAP] PASS pipeline cancellation, stale tickets, route reuse and handoff cleanup\n"

let private exerciseMemory local wrapped =
    let memory = Array.zeroCreate<byte> 65536
    let mutable calls = 0
    let imported word =
        calls <- calls + 1
        wrapped word
    for offset in [| 1; 65524 |] do
        for i = 0 to 7 do memory.[offset + i] <- byte (0xFFFF000080004080UL >>> (8 * i))
        let port = if offset = 1 then local else imported
        check (WasmMemory.run memory port (int64 offset) = Some 0xFF7F4080L) "Wasm pixel"
        check (memory.[offset + 8] = 128uy && memory.[offset + 9] = 64uy &&
               memory.[offset + 10] = 127uy && memory.[offset + 11] = 255uy) "Wasm store"
    check (WasmMemory.run memory imported 65525L = None && calls = 2) "Wasm store trap"
    check (WasmMemory.run memory imported 65529L = None && calls = 2) "Wasm load trap"
    putS "[WASM] PASS linear memory, local and wrapped imports, ordered traps\n"

let private run (image, wasm) =
    takeImages image wasm
    checkGrantChannel ()
    let a = start image wasm false
    let b = start image None true
    match wasm with Some sample -> boxRelease sample | None -> ()
    let env = remote a
    let sandbox = remote b
    exercise env sandbox
    boxRelease image
    check (boxRefs image = 2 && boxCall image 0L = None) "box initial grant dropped"
    let modules = byName env "resolve" (Text "modules")
    let limited = byName sandbox "resolve" (Text "modules")
    exerciseLifetime env modules sandbox image
    exerciseCancellation sandbox modules image
    match wasm with Some sample -> exerciseWasm modules limited sample | None -> ()
    let request = Text "rbt.renderer"
    expectError (byName modules "load" (Text "missing")) unknown
    expectError (byName limited "load" request) unknown
    expectError (invoke limited 2 request) unknown
    let loaded =
        match byName modules "load" request with
        | Image grant -> grant
        | _ -> failwith "registry image grant"
    let local = Box.local loaded
    let wrapped = bind (byName limited "open" request)
    check (boxRefs image = 3) "registry shared image"
    let tint pixel = Some (0x8000408000000000L ||| pixel)
    check (Box.connect tint local 0xFFFF0000L = Some 0xFF7F4080L) "box local blend"
    check (Box.connect tint wrapped 0xFF00FF00L = Some 0xFF00BF80L) "box wrapped blend"
    exerciseMemory local wrapped
    boxRelease loaded
    check (local 0L = None && boxRefs image = 2) "box stale local port"
    let direct = byName modules "open" request
    let blend = bind direct
    check (blend 0x00000000FF123456L = Some 0xFF123456L && boxRefs image = 3) "direct blend"
    stop a
    match wasm with Some sample -> check (boxRefs sample = 0) "Wasm registry release" | None -> ()
    check (boxRefs image = 2 && blend 0xFF123456FFFFFFFFL = Some 0xFF123456L) "introducer retirement"
    stop b
    check (boxRefs image = 1 && wrapped 0L = None && blend 0L = Some 0L) "wrapper lifetime"
    release direct |> ignore
    let limit = deadlineInMs 2000L<ms>
    while boxRefs image <> 0 && not (deadlinePassed limit) do yield_ ()
    check (boxRefs image = 0 && blend 0L = None) "box final release"
    putS "[BOX] PASS local + IPC blend; scoped loader, direct handoff, wrapper and final release\n"

// fw_cfg is the test composer's trusted source, not part of the module ABI.
let private readImage file =
    let size = int (file >>> 16)
    check (size > 0 && size <= 2097152) "box size"
    let h = bufAllocPrivate (size * 1<bytes>)
    check (h <> 0) "box storage"
    let p = bufAtPtr h 0 size
    fwcfgSel (int (file &&& 0xFFFFL))
    for i = 0 to size - 1 do kWr8 p (i * 1<bytes>) (fwcfgByte ())
    match boxSeal h with
    | None ->
        bufRelease h
        failwith "invalid box image"
    | Some image -> image

let renderEnvironment () =
    let file = hvFwcfgFile "opt/fsc/render-box"
    if file = 0L then None
    else
        let image = readImage file
        let worker =
            spawn "render-env" 0 (heapSize 524288L<bytes>) 65536L<bytes>
                (fun child -> if boxShare image child then Some image else None)
                (boxReclaim image) renderHost
        boxRelease image
        match worker with Some _ -> worker | None -> failwith "render environment spawn"

let boot () =
    let image = readImage (hvFwcfgFile "opt/fsc/box")
    let file = hvFwcfgFile "opt/fsc/box-wasm"
    let wasm = if file = 0L then None else Some (readImage file)
    let id = spawnWithWiring "box-probe" 0 (heapSize 524288L<bytes>) 65536L<bytes>
                (fun child -> if shareImages image wasm child then Some (image, wasm) else None)
                run (reclaimImages image wasm)
    boxRelease image
    match wasm with Some sample -> boxRelease sample | None -> ()
    check (id <> 0L<procidentity>) "box supervisor spawn"
