module AppHost

open AppCanvas

let private paint (app: App) buffer w h =
    let fb = bufAddrPtr buffer
    if kIsNull fb || bufRefs buffer <> 1 then false
    else
        let fill x y width height color =
            let struct (x, y, width, height) = Composit.ScenePolicy.clip 0 0 w h x y width height
            for row = y to y + height - 1 do
                gpuFillSpanK (kAdd fb ((row * w + x) * 4<bytes>)) width color
        let text x y color s = gpuDrawInk fb (w * 4) 0 0 w h x y w s color
        app.Paint { Width = w; Height = h; Fill = fill; Text = text }
        true

let private openWindow client =
    let m = msgAlloc COMP_SURF_CREATE_SIZE
    if m <= 0 then -1
    else
        let mutable q = kStruct<CompSurfCreate> (compMsgInit (msgPayloadK m) COMP_SURF_CREATE_HDR)
        q.W <- 480
        q.H <- 320
        q.Flags <- COMP_F_OPAQUE ||| COMP_F_DECORATED ||| COMP_F_RESIZABLE
        q.X <- 0
        q.Y <- 0
        q.Pad <- 0
        gpuCreateWindow client m

let private run (port, index, pages, environment) =
    bufCapStrict ()
    let client = gpuOpen port
    let sid = if gpuClientAvailable client then openWindow client else -1
    let app =
        if index = 0 then ImageApp.create ()
        elif index = 1 then PdfApp.create pages
        elif index = 2 then EditorApp.create ()
        else WasmApp.create ()
    let store =
        match environment with
        | Some env when sid >= 0 -> AppState.attach app index env
        | _ -> CapRpc.Empty
    let events = gpuFrameEvents client
    let mutable running = sid >= 0
    let mutable w = 0
    let mutable h = 0
    let mutable serial = -1
    let mutable spare = 0
    let mutable shown = 0
    let mutable down = false
    let mutable x = 0
    let mutable y = 0
    let mutable failed = not running
    let mutable dirty = false
    let mutable configured = false
    let mutable submitted = -1
    while running do
        let n = syncUntil events deadlineNever
        let m = if n > 0 then gpuClientReadEvent client n else 0
        if n = GPU_FRAME_RELEASED then
            // Superseded geometry releases the submission, not the front.
            if bufRefs spare <> 1 then
                let old = shown
                shown <- spare
                spare <- old
                if configured && submitted = serial then
                    putS "[APPS] ready "; putd index; putc 32; putd w; putc 32; putd h; nl ()
                    configured <- false
        elif m <= 0 then
            failed <- not (gpuClientAvailable client)
            running <- false
        else
            let p = msgPayloadK m
            let mutable redraw = false
            if n = COMP_EV_CONFIGURE_SIZE && compMsgOk p COMP_EV_CONFIGURE_HDR = 1 then
                let q = kStruct<CompEvConfigure> p
                if q.Sid = sid && q.Serial > serial then
                    w <- q.W
                    h <- q.H
                    serial <- q.Serial
                    configured <- true
                    redraw <- true
            elif n = COMP_EV_KEY_SIZE && compMsgOk p COMP_EV_KEY_HDR = 1 then
                let q = kStruct<CompEvKey> p
                if q.Sid = sid && q.Value <> 0 then redraw <- app.Key q.Code q.Mods
            elif n = COMP_EV_POINTER_SIZE && compMsgOk p COMP_EV_POINTER_HDR = 1 then
                let q = kStruct<CompEvPointer> p
                if q.Sid = sid then
                    x <- q.X >>> 8
                    y <- q.Y >>> 8
                    down <- q.Buttons &&& 1 <> 0
                    redraw <- app.Pointer x y down
            elif n = COMP_EV_FOCUS_SIZE && compMsgOk p COMP_EV_FOCUS_HDR = 1 then
                let q = kStruct<CompEvFocus> p
                if q.Sid = sid && q.In = 0 && down then
                    down <- false
                    redraw <- app.Pointer x y false
            elif n = COMP_EV_CLOSE_SIZE && compMsgOk p COMP_EV_CLOSE_HDR = 1 then
                if (kStruct<CompEvClose> p).Sid = sid then running <- false
            msgRelease m
            dirty <- dirty || redraw
        // Keep handling input while the compositor reads the submitted
        // buffer. Coalesce changes in the model and paint once on release.
        if running && dirty && serial >= 0 && not (gpuFramePending client) then
            let bytes = w * h * 4
            if spare <> 0 && bufLen spare <> bytes then
                bufRelease spare
                spare <- 0
            if spare = 0 then spare <- bufAlloc bytes
            if spare <> 0 && paint app spare w h &&
               gpuQueueFrame client sid serial spare (w * 4) 0 0 0 0 then
                submitted <- serial
                dirty <- false
            else
                failed <- true
                running <- false
    if sid >= 0 && gpuClientAvailable client then gpuDestroyWindow client sid |> ignore
    gpuClose client
    AppState.close store
    Option.iter (fun env -> CapRpc.release env |> ignore) environment
    if spare <> 0 then bufRelease spare
    if shown <> 0 then bufRelease shown
    putS (if failed then "[APPS] FAIL " else "[APPS] closed "); putd index; nl ()

let wire () =
    let struct (image, a) = gpuWirePort true false false "Image editor" 20 42 true
    let struct (pdf, b) = gpuWirePort true false false "PDF viewer" 524 42 true
    let struct (editor, c) = gpuWirePort true false false "F# editor" 20 400 true
    let struct (lights, d) = gpuWirePort true false false "Wasm Lights" 524 400 true
    struct ([| image; pdf; editor; lights |], [| a; b; c; d |])

// Only the boot composer touches fw_cfg. Only the viewer receives the pack.
let readPages file =
    if file >>> 16 <> int64 PdfPages.size then failwith "PDF boot document size"
    fwcfgSel (int (file &&& 65535L))
    PdfPages.pages (fun length -> Array.init length (fun _ -> byte (fwcfgByte ())))

let launch port index pages environment =
    let id =
        spawnWithEndpointWiring "native-app" 0 (heapSize 8388608L<bytes>) 131072L<bytes>
            (fun owner ->
                let moved = gpuBindPort port owner
                if not (gpuPortAvailable moved) then None
                else
                    match environment with
                    | None -> Some (moved, index, pages, None)
                    | Some env ->
                        match CapRpc.bindRoot env owner with
                        | Some bound -> Some (moved, index, pages, Some bound)
                        | None -> None) run
    if int64 id = 0L then
        gpuClosePort port
        Option.iter (fun env -> CapRpc.release env |> ignore) environment
        putS "[APPS] FAIL wiring\n"
    id

let start (clients: GpuPort[]) (pages: PdfPages.Page[]) (environments: CapRpc.Worker[]) =
    if environments.Length <> 0 && environments.Length <> clients.Length then failwith "app environments"
    for i = 0 to clients.Length - 1 do
        let env = if environments.Length = 0 then None else Some (CapRpc.remote environments.[i])
        launch clients.[i] i (if i = 1 then pages else [||]) env |> ignore
