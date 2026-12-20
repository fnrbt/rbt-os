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
let private read port (buffer: byte[]) count =
    let limit = deadlineInMs 15000L<ms>
    let mutable i = 0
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
let private frame port scene buffer profile present request =
    ioWr8 port uartThr request
    if not (read port buffer 4) then false
    else
        let size = Rbt.Stdlib.BitConverter.ToInt32(buffer, 0) &&& 0xFFFFFF
        let tag = int buffer.[3]
        let valid =
            match profile with
            | None -> tag = 0
            | Some _ -> if request >= 128 then tag = request else tag = 128 || tag = 129
        if not valid || size < 4 || size > buffer.Length || not (read port buffer size) then false
        else
            let persist () = match profile with None -> true | Some p -> saveProfile p (tag - 128)
            BrowserPaint.update scene buffer size persist present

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

let private inputLoop surface initial send =
    let mutable ok = initial
    if ok then putS "[WEB] ready\n"
    let mutable running = true
    while running && ok do
        let input = RawSurface.poll surface
        match input.Scalar with
        | -1 | 0x06000000 | 0x01010001 -> running <- false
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

let private display surface profile (image: byte[]) =
    let scene = BrowserPaint.create ()
    if image.Length = 0 then
        let serial = ioPortOf 0x2F8
        uartInitOn serial
        let buffer = Array.zeroCreate<byte> 4096
        let greeting = match profile with None -> 63 | Some p -> 128 + p.Side
        let send request = frame serial scene buffer profile (present surface) request
        inputLoop surface (send greeting) (fun c _ -> send c)
    else
        let initial = match profile with None -> 0 | Some p -> p.Side
        match GuestJs.load image initial with
        | None ->
            putS "[WEB] guest JS load rejected, image bytes="; putd image.Length; nl ()
            false
        | Some page ->
            let persist () = match profile with None -> true | Some p -> saveProfile p (GuestJs.side page)
            let paint () = BrowserPaint.draw scene (GuestJs.draw page) persist (present surface)
            let ok = paint ()
            putS (if ok then "[WEB] guest JS ready\n" else "[WEB] guest JS initial present failed\n")
            inputLoop surface ok (fun c shift -> GuestJs.input page c shift && paint ())

let private run (port, env, image) =
    bufCapStrict ()
    match RawSurface.openClient port BrowserPaint.width BrowserPaint.height with
    | None -> putS "[WEB] FAIL window\n"
    | Some surface ->
        let ok =
            match env with
            | None -> display surface None image
            | Some root ->
                let store = CapRpc.byName root "resolve" (CapRpc.Text "storage")
                let result =
                    match loadProfile store with
                    | Some profile -> display surface (Some profile) image
                    | None -> false
                CapRpc.release store |> ignore
                result
        RawSurface.retire surface
        putS (if ok then "[WEB] closed\n" else "[WEB] FAIL profile or frame\n")
    Option.iter (fun root -> CapRpc.release root |> ignore) env

// Only the boot composer reads fw_cfg. No firmware, file or serial capability
// is needed to launch another instance of a packaged document from Home.
let readGuest () =
    let file = hvFwcfgFile "opt/fsc/browser-js"
    let size = file >>> 16
    if file = 0L then [||]
    elif size < 1L || size > int64 GuestJs.maxImage then failwith "browser image size"
    else
        fwcfgSel (int (file &&& 65535L))
        Array.init (int size) (fun _ -> byte (fwcfgByte ()))

let private launch port provider image =
    let id =
        spawnWithEndpointWiring "browser" 0 (heapSize 1048576L<bytes>) 65536L<bytes>
            (fun child ->
                let bound = gpuBindPort port child
                if not (gpuPortAvailable bound) then None
                else
                    match provider with
                    | None -> Some (bound, None, image)
                    | Some root ->
                        match CapRpc.bindRoot root child with
                        | Some env -> Some (bound, Some env, image)
                        | None -> None) run
    if int64 id = 0L then
        gpuClosePort port
        Option.iter (fun root -> CapRpc.release root |> ignore) provider
        putS "[WEB] FAIL wiring\n"
    id

let startGuest port provider (image: byte[]) =
    if image.Length = 0 then
        gpuClosePort port
        Option.iter (fun root -> CapRpc.release root |> ignore) provider
        0L<procidentity>
    else launch port provider image

let startWithProfile port provider image = launch port (Option.map CapRpc.remote provider) image |> ignore

let start port = startWithProfile port None (readGuest ())
