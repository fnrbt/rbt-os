module BrowserApp

// The tile's entire profile is one byte: left (0) or right (1). An absent
// object starts on the left; a failed read must not overwrite existing data.
type private Profile = { Store: CapRpc.Value; WriteId: int; mutable Side: int }

let private loadProfile store =
    match CapRpc.lookup store "read", CapRpc.lookup store "write" with
    | Some get, Some set when get.Input = CapRpc.wordKind && get.Output = CapRpc.bytesKind &&
                              set.Input = CapRpc.bytesKind && set.Output = CapRpc.wordKind ->
        let side =
            match CapRpc.invoke store get.Id (CapRpc.Word 0L) with
            | CapRpc.Error code when code = CapRpc.unknown -> 0
            | CapRpc.Bytes b ->
                let n = if bufFrozenLength b = 1 then bufFrozenRd8 b 0<bytes> else -1
                bufFrozenRelease b
                n
            | _ -> -1
        if side <> 0 && side <> 1 then None
        else
            putS (if side = 0 then "[WEB] profile left\n" else "[WEB] profile right\n")
            Some { Store = store; WriteId = set.Id; Side = side }
    | _ -> None

let private saveProfile profile side =
    if profile.Side = side then true
    else
        let h = bufAllocPrivate 1<bytes>
        if h = 0 then false
        else
            bufWr8 h 0 side
            let b = bufFreeze h
            if b = noFrozenBuf then
                bufRelease h
                false
            else
                let reply = CapRpc.invoke profile.Store profile.WriteId (CapRpc.Bytes b)
                bufFrozenRelease b
                match reply with
                | CapRpc.Word 1L ->
                    profile.Side <- side
                    putS (if side = 0 then "[WEB] saved left\n" else "[WEB] saved right\n")
                    true
                | _ -> false

// Legacy test transport: host-side engine VM over COM2.
let private read port (buffer: byte[]) start count =
    let limit = deadlineInMs 15000L<ms>
    let mutable i = start
    while i < count && not (deadlinePassed limit) do
        let status = ioRd8 port uartLsr
        if status &&& 0x1E <> 0 then i <- count + 1
        elif status &&& 1 = 0 then yield_ ()
        else
            buffer.[i] <- byte (ioRd8 port 0<regoff>)
            i <- i + 1
    i = count

// '?' retains the original protocol. Profiled greetings use 0x80 | side;
// the VM reports the JS tile state in the high byte of each frame length.
let private frame scene (buffer: byte[]) size profile present greeting =
    let tag = int buffer.[3]
    let valid =
        match profile with
        | None -> tag = 0
        | Some p -> if greeting then tag = 128 + p.Side else tag = 128 || tag = 129
    let mutable stage = if valid then "display list" else "profile tag"
    let persist () =
        match profile with
        | None -> true
        | Some p ->
            let saved = saveProfile p (tag - 128)
            if not saved then stage <- "profile write"
            saved
    let submit damage paint =
        stage <- "surface present"
        present damage paint
    let ok = valid && BrowserPaint.update scene buffer size persist submit
    if not ok then
        putS "[WEB] rejected "; putS stage; putS " bytes="; putd size; putS " tag="; putd tag; nl ()
    ok

let private present surface damage paint =
    RawSurface.presentDamageWith surface damage (fun slot handle _ ->
        let fb = bufAddrPtr handle
        if kIsNull fb then false
        else
            paint slot (fun x y w h color ->
                for row = y to y + h - 1 do
                    let dst = kAdd fb ((row * BrowserPaint.width + x) * 4<bytes>)
                    if color >>> 24 = 255u then gpuFillSpanK dst w (int color)
                    else
                        for col = 0 to w - 1 do
                            let off = col * 4<bytes>
                            let bg = uint32 (kRd32 dst off)
                            let rgb = Rbt.Renderer.PixelRaster.blend color bg
                            kWr32 dst off (int rgb &&& 0xFFFFFF)))

let private inputLoop surface initial due send =
    let mutable ok = initial
    if ok then putS "[WEB] ready\n"
    let mutable running = true
    while running && ok do
        let input = RawSurface.poll surface
        match input.Scalar with
        | -1 | 0x06000000 | 0x01010001 -> running <- false
        | 0 when deadlinePassed (due ()) -> ok <- send 0 false
        | key when key >>> 16 = 0x101 && input.Mods &&& 0xDD = 0 ->
            // Browser shell keycodes are evdev + 8. Both engines receive
            // printable ASCII key pairs, not arbitrary text or shortcuts.
            let shift = input.Mods &&& 0x22 <> 0
            match App.KeyMap.translate ((key &&& 65535) + 8) shift with
            | Some text when text.Length = 1 ->
                let c = strByteAt text 0
                if c >= 32 && c < 127 then ok <- send c shift
            | _ -> ()
        | _ -> ()
    ok

let private display surface profile image =
    let scene = BrowserPaint.create ()
    let buffer = Array.zeroCreate<byte> 4100
    let greeting = match profile with None -> 63 | Some p -> 128 + p.Side
    if image = noFrozenBuf then
        let serial = ioPortOf 0x2F8
        uartInitOn serial
        let send request =
            ioWr8 serial uartThr request
            if not (read serial buffer 0 4) then false
            else
                let size = BrowserPaint.frameSize buffer
                size >= 8 && size <= buffer.Length && read serial buffer 4 size &&
                frame scene buffer size profile (present surface) (request = greeting && greeting >= 128)
        inputLoop surface (send greeting) (fun () -> deadlineNever) (fun c _ -> send c)
    else
        let len = bufFrozenLength image
        if len <= 0 then
            putS "[WEB] engine image empty\n"
        else
            match bufFrozenBytes image len with
            | None -> putS "[WEB] engine image read failed\n"
            | Some bytes ->
                match BrowserVm.inspectImage bytes with
                | BrowserVm.SnapErr msg ->
                    putS "[WEB] engine image invalid: "
                    putS msg
                    nl ()
                | BrowserVm.SnapOk summary ->
                    putS "[WEB] engine image "
                    putS (BrowserVm.formatSummary summary)
                    putS "; ring-3 sandbox wiring pending\n"
        false

let private run (gate, epoch, port, env, image, live: WebHost.Ports option) =
    bufCapStrict ()
    if not (bufFrozenTake image) then failwith "browser engine grant"
    let decoder = match live with None -> noFrozenBuf | Some ports -> ports.Decoder
    let trustAnchors = match live with None -> noFrozenBuf | Some ports -> ports.TrustAnchors
    if not (bufFrozenTake decoder) then failwith "browser decoder grant"
    if not (bufFrozenTake trustAnchors) then failwith "browser trust anchor grant"
    let w, h = if live.IsSome then 800, 590 else BrowserPaint.width, BrowserPaint.height
    match RawSurface.openClient port w h with
    | None -> putS "[WEB] FAIL window\n"
    | Some surface ->
        let store = Option.map (fun root -> CapRpc.byName root "resolve" (CapRpc.Text "storage")) env
        let ok =
            match live, store with
            | Some ports, _ ->
                let download = Option.map (fun root -> CapRpc.byName root "resolve" (CapRpc.Text "download")) env
                let result = WebHost.run gate epoch ports surface store download (fun () -> None)
                Option.iter (fun value -> CapRpc.release value |> ignore) download
                result
            | None, None -> display surface None image
            | None, Some value ->
                match loadProfile value with
                | Some profile -> display surface (Some profile) image
                | None -> putS "[WEB] profile read failed\n"; false
        Option.iter (fun value -> CapRpc.release value |> ignore) store
        RawSurface.retire surface
        putS (if ok then "[WEB] closed\n" else "[WEB] FAIL profile or frame\n")
    bufFrozenRelease trustAnchors
    bufFrozenRelease decoder
    bufFrozenRelease image
    Option.iter (fun root -> CapRpc.release root |> ignore) env

// Only the boot composer reads fw_cfg. No firmware, file or serial capability
// is needed to launch another instance of a packaged document from Home.
let readGuest () =
    let struct (image, size) = fwBootPages "opt/fsc/browser-image" 32768<pages>
    if size <> 0<bytes> && image = noFrozenBuf then failwith "browser engine image"
    image

let readTrustAnchors () =
    fwBootObject "opt/fsc/browser-ca" (256 * 4096)

let private launch gate epoch port provider image (live: WebHost.Grants option) =
    let window = if live.IsSome then 134217728L<bytes> else 1048576L<bytes>
    let abort child =
        endpointAbort child
        bufFrozenReclaim image child
        Option.iter (fun (grants: WebHost.Grants) ->
            bufFrozenReclaim grants.Decoder child
            bufFrozenReclaim grants.TrustAnchors child) live
    let id =
        spawnWithWiring "browser" 0 (heapSize window) 524288L<bytes>
            (fun child ->
                let bound = gpuBindPort port child
                if not (gpuPortAvailable bound) || not (bufFrozenShare image child) then None
                else
                    let ports = Option.bind (fun grants -> WebHost.bind grants child) live
                    let route = Option.bind (fun root -> CapRpc.bindRoot root child) provider
                    if (live.IsSome && ports.IsNone) || (provider.IsSome && route.IsNone) then None
                    else Some (gate, epoch, bound, route, image, ports)) run abort
    if int64 id = 0L then
        gpuClosePort port
        Option.iter (fun root -> CapRpc.release root |> ignore) provider
        putS "[WEB] FAIL wiring\n"
    id

let startGuest gate epoch port provider image live =
    if image = noFrozenBuf then
        gpuClosePort port
        Option.iter (fun root -> CapRpc.release root |> ignore) provider
        0L<procidentity>
    else launch gate epoch port provider image live

let startWithProfile gate epoch port provider image =
    launch gate epoch port (Option.map CapRpc.remote provider) image None |> ignore

