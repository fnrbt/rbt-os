module BrowserApp

open UmSection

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

// BLV4 reserves large, sparse regions. Never allocate the whole virtual
// footprint. Only immutable, complete file pages are lent to the user root;
// partial pages and every writable page belong to the individual document.
type private Worker =
    { Root: KPtr; State: KPtr; File: FrozenBuf; Image: EngineElf.Image
      mutable Pages: int; mutable Reading: bool; mutable Due: Deadline }

let private fault worker addr error =
    let va = addr &&& -4096L
    let index = EngineElf.find worker.Image va
    let stack = va >= EngineElf.stackBase && va < EngineElf.stackTop
    if worker.Pages >= 32768 || (not stack && index < 0) ||
       (error <> 4L && error <> 6L && error <> 20L) then false
    else
        let mutable access = 6
        let mutable offset = 0<bytes>
        let mutable count = 0<bytes>
        if index >= 0 then
            let load = worker.Image.Loads.[index]
            let delta = va - load.Start
            access <- load.Flags
            if delta < int64 load.Size then
                offset <- (load.Offset + int delta) * 1<bytes>
                count <- min pageBytes ((load.Size - int delta) * 1<bytes>)
        if (error = 6L && access <> 6) || (error = 20L && access <> 5) then false
        else
            let flags = if access = 5 then 5L elif access = 6 then umNx ||| 7L else umNx ||| 5L
            let mapped =
                if access <> 6 && count = pageBytes then
                    let frame = bufFrozenFrame worker.File offset
                    int64 frame <> 0L && umTryMapUserPage worker.Root (va * 1L<userva>) frame (flags ||| umLoan)
                else
                    let p = umTryNewPage ()
                    if kIsNull p then false
                    elif (count = 0<bytes> || bufFrozenCopyOut worker.File offset p count) &&
                         umTryMapUserPage worker.Root (va * 1L<userva>) (paddrOfKva p) flags then true
                    else
                        pageFreeK p
                        false
            if mapped then worker.Pages <- worker.Pages + 1
            mapped

// Every syscall is serviced while this address space is stopped. Resolve
// one page at a time, including a first touch by read() or clock_gettime().
let private address worker va writing =
    if va < 0L || va >= 0x800000000000L then kptrNull
    else
        let entry () =
            let slot = umLeafSlot worker.Root (va * 1L<userva>)
            if kIsNull slot then 0L else kRd64 slot 0<bytes>
        let mutable pte = entry ()
        if pte = 0L && fault worker va (if writing then 6L else 4L) then pte <- entry ()
        let required = if writing then 7L else 5L
        if pte &&& required <> required then kptrNull
        else kAdd (kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))) (int (va &&& 4095L) * 1<bytes>)

let private setClock worker epoch kind va =
    if (kind <> 0L && kind <> 1L) || va &&& 7L <> 0L then false
    else
        let seconds = address worker va true
        let nanos = address worker (va + 8L) true
        if kIsNull seconds || kIsNull nanos then false
        else
            let micros = int64 (nowUs ()) + (if kind = 0L then epoch * 1000L else 0L)
            kWr64 seconds 0<bytes> (micros / 1000000L)
            kWr64 nanos 0<bytes> (micros % 1000000L * 1000L)
            true

// Run to the next input boundary, not just the first stdout write: an
// exception, truncated frame, or extra bytes must not commit a profile.
let private exchange gate epoch worker (output: byte[]) request =
    let state = worker.State
    let limit = deadlineInMs 15000L<ms>
    let mutable sent = false
    let mutable size = 0
    let mutable running = true
    let mutable result = -1
    while running && not (deadlinePassed limit) do
        let reason = if worker.Reading then 1 else umResumeSlice gate worker.Root state 0L<userva>
        if reason = 2 then yield_ ()
        elif reason = 3 then
            match umPageFault state with
            | Some (struct (va, error)) when fault worker va error -> ()
            | _ ->
                putS "[WEB] native engine fault pc="; putxL (kRd64 state 128<bytes>); nl ()
                running <- false
        elif reason <> 1 then running <- false
        else
            let nr = kRd64 state 0<bytes>
            let a = kRd64 state 40<bytes>
            let b = kRd64 state 32<bytes>
            let c = kRd64 state 24<bytes>
            if nr = 7L && b = 1L && c >= 0L && c <= 2147483647L && a &&& 7L = 0L then
                // poll(stdin, deadline): park without blocking the rest of
                // the desktop. A key, close, or scheduled turn resumes it.
                if sent then
                    worker.Reading <- true
                    worker.Due <- deadlineInMs (c * 1L<ms>)
                    running <- false
                    if request >= 0 then result <- size
                else
                    let events = address worker (a + 6L) true
                    if kIsNull events then running <- false
                    else
                        worker.Reading <- false
                        worker.Due <- deadlineNever
                        sent <- request = 0
                        kWr16 events 0<bytes> (if sent then 0 elif request < 0 then 16 else 1)
                        kWr64 state 0<bytes> (if sent then 0L else 1L)
            elif nr = 0L && a = 0L && c = 1L then
                if sent then
                    worker.Reading <- true
                    running <- false
                    if request >= 0 then result <- size
                else
                    sent <- true
                    worker.Reading <- false
                    if request < 0 then kWr64 state 0<bytes> 0L
                    else
                        let p = address worker b true
                        if kIsNull p then running <- false
                        else
                            kWr8 p 0<bytes> request
                            kWr64 state 0<bytes> 1L
            elif nr = 1L && (a = 1L || a = 2L) && c > 0L then
                let p = address worker b false
                let n = int (min c (4096L - (b &&& 4095L)))
                if kIsNull p || (a = 1L && n > output.Length - size) then running <- false
                else
                    for i = 0 to n - 1 do
                        let value = kRd8 p (i * 1<bytes>)
                        if a = 1L then output.[size+i] <- byte value else putcSerial value
                    if a = 1L then size <- size + n
                    kWr64 state 0<bytes> (int64 n)
            elif nr = 228L && setClock worker epoch a b then kWr64 state 0<bytes> 0L
            else
                if nr = 60L && a = 0L && sent && request < 0 && size = 0 then result <- 0
                running <- false
    if result < 0 then
        putS (if running then "[WEB] engine timeout" else "[WEB] engine stopped")
        putS " pc="; putxL (kRd64 state 128<bytes>); putS " rax="; putxL (kRd64 state 0<bytes>)
        putS " bytes="; putd size; nl ()
    result

let private display gate epoch surface profile image =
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
        let parsed =
            match bufFrozenBytes image EngineElf.headerSize with
            | Some bytes -> EngineElf.parse bytes (bufFrozenLength image)
            | None -> None
        match parsed with
        | None -> putS "[WEB] rejected native engine image\n"; false
        | Some layout ->
            let root = umCreateAddressSpace ()
            let state = umNewTable ()
            umInitState state (paddrOfKva root) (layout.Entry * 1L<userva>) EngineElf.stackTop 0L
            let worker = { Root = root; State = state; File = image; Image = layout; Pages = 0; Reading = false; Due = deadlineNever }
            let run = exchange gate epoch worker buffer
            let send first request =
                let size = run request
                size >= 0 && frame scene buffer size profile (present surface) first
            let initial = send true greeting
            if initial then putS "[WEB] native engine ready\n"
            let ok =
                inputLoop surface initial (fun () -> worker.Due) (fun c shift -> send false (if shift then c ||| 128 else c)) &&
                run -1 = 0
            pageFreeK state
            umFreeUserTable root 4
            ok

let private startDocument gate epoch image layout () : WebHost.Machine option =
    let root = umTryCreateAddressSpace ()
    if kIsNull root then None
    else
        let state = umTryNewPage ()
        if kIsNull state then umFreeUserTable root 4; None
        else
            let worker = { Root = root; State = state; File = image; Image = layout; Pages = 0; Reading = false; Due = deadlineNever }
            umInitState state (paddrOfKva root) (layout.Entry * 1L<userva>) EngineElf.stackTop 0L
            let resume () =
                let reason = umResumeSlice gate root state 0L<userva>
                if reason <> 3 then reason
                else
                    match umPageFault state with
                    | Some (struct (va, error)) when fault worker va error -> 2
                    | _ -> reason
            let dispose () =
                pageFreeK state
                let freed = releaseUserPages root 4
                // Mapped includes loans. Returned includes private page tables,
                // but not the immutable engine frames still held by Home.
                putS "[WEB] retired document mapped="; putd worker.Pages
                putS " returned="; putd (freed + 1); nl ()
            Some { State = state; Address = address worker; Clock = setClock worker epoch
                   Resume = resume; Dispose = dispose }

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
                let layout = bufFrozenBytes image EngineElf.headerSize |> Option.bind (fun bytes -> EngineElf.parse bytes (bufFrozenLength image))
                match layout with
                | Some plan ->
                    let download = Option.map (fun root -> CapRpc.byName root "resolve" (CapRpc.Text "download")) env
                    let result = WebHost.run gate epoch ports surface store download (startDocument gate epoch image plan)
                    Option.iter (fun value -> CapRpc.release value |> ignore) download
                    result
                | None -> putS "[WEB] rejected native engine image\n"; false
            | None, None -> display gate epoch surface None image
            | None, Some value ->
                match loadProfile value with
                | Some profile -> display gate epoch surface (Some profile) image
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

