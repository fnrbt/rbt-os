module Home

open CapRpc

// A launch receives only explicitly wired resources. Nested desktops have
// their own catalog and do not inherit boot media or host exchange grants.
type Resources =
    { Gate: Ring3Gate
      Linux: HvCompose.Linux option
      Nt: FrozenBuf
      Browser: FrozenBuf
      Web: WebHost.Grants option
      Widget: byte[] * byte[] * byte[]
      Pages: PdfPages.Page[]
      Document: byte[] option
      Clipboard: byte[] option }
type private Compositor =
    | FromProvider
    | BootObject of FrozenBuf
    | Linked of CompositImage.Image
type private Session =
    { Display: GpuPort
      Width: int
      Height: int
      Depth: int
      ChildLimit: int
      Clock: int64
      PoolPages: int
      Vault: Value option
      Resources: Resources option
      Program: BoxImage option
      Compositor: Compositor }

let private save target (bindings: byte[]) =
    let h = bufAllocPrivate (bindings.Length * 1<bytes>)
    if h = 0 then false
    else
        Rt.bytesCopyIn bindings (bufAddrPtr h)
        let data = bufFreeze h
        if data = noFrozenBuf then bufRelease h; false
        else
            let reply = byName target "write" (Bytes data)
            bufFrozenRelease data
            match reply with Word n -> n = int64 bindings.Length | _ -> false

// Schema, editor/document, Lights/store, image/store, private editor clone.
// Bindings cannot be retargeted to another installation's store.
let private catalog vault =
    match vault with
    | None -> Some (Empty, [| 1uy; 0uy; 0uy; 0uy; 0uy |])
    | Some source ->
        let target = byName source "catalog" (Word 0L)
        let data =
            match byName target "read" (Word 0L) with
            | Error e when e = unknown ->
                let initial = [| 1uy; 1uy; 1uy; 1uy; 0uy |]
                if save target initial then Some initial else None
            | Bytes b ->
                let bytes = if bufFrozenLength b = 5 then bufFrozenBytes b 5 else None
                bufFrozenRelease b
                match bytes with
                | Some data when data.[0] = 1uy && data.[1] <= 1uy && data.[2] <= 1uy && data.[3] <= 1uy && data.[4] <= 1uy ->
                    putS "[HOME] restored catalog\n"
                    Some data
                | _ -> None
            | _ -> None
        match data with
        | Some values -> Some (target, values)
        | None -> release target |> ignore; None

let private launchApp port kind pages vault index start =
    match vault with
    | None -> start port kind pages None
    | Some provider ->
        match byName provider "open" (Word (int64 index)) with
        | Remote _ as route -> start port kind pages (Some route)
        | _ -> gpuClosePort port; 0L<procidentity>

let private spawnDesktop ([<HeapEntry>] entry: Session -> unit) port width height depth childLimit vault resources program compositor clock poolPages =
    let wire child =
        // A failed policy load delegates this lane once to the recovery app.
        let display = gpuMovePort port child
        let session env =
            let bound =
                match resources with
                | None -> None
                | Some r ->
                    let web = Option.map (fun w -> WebHost.move w child) r.Web
                    Some { r with Linux = HvCompose.bindLinux r.Linux child; Web = web }
            let nt = match resources with Some r -> r.Nt | _ -> noFrozenBuf
            let browser = match resources with Some r -> r.Browser | _ -> noFrozenBuf
            let shared =
                match compositor with
                | FromProvider -> true
                | BootObject bytes -> bufFrozenShare bytes child
                | Linked code -> CompositImage.share code child
            let decoder = match bound with Some { Web = Some w } -> w.Decoder | _ -> noFrozenBuf
            let trust = match bound with Some { Web = Some w } -> w.TrustAnchors | _ -> noFrozenBuf
            if not (shared && bufFrozenShare nt child && bufFrozenShare browser child && bufFrozenShare decoder child && bufFrozenShare trust child) then None
            elif (match program with Some code -> not (boxShare code child) | _ -> false) then None
            else
                Some { Display = display; Width = width; Height = height; Depth = depth; ChildLimit = childLimit; Vault = env
                       Resources = bound; Program = program; Compositor = compositor; Clock = clock; PoolPages = poolPages }
        if not (gpuPortAvailable display) then None
        else
            match vault with
            | None -> session None
            | Some route -> Option.bind (fun bound -> session (Some bound)) (bindRoot route child)
    let abort child =
        match compositor with
        | FromProvider -> ()
        | BootObject bytes -> bufFrozenReclaim bytes child
        | Linked code -> CompositImage.reclaim code child
        Option.iter (fun code -> boxReclaim code child) program
        Option.iter (fun r ->
            bufFrozenReclaim r.Nt child
            bufFrozenReclaim r.Browser child
            Option.iter (fun (w: WebHost.Grants) ->
                bufFrozenReclaim w.Decoder child
                bufFrozenReclaim w.TrustAnchors child) r.Web) resources
        endpointAbort child
    // Wisp and its framebuffer live in the package's separate moving heap.
    // The adapter needs one package during linking, then only cached chrome.
    let window = 2 * (CompositImage.maxBytes + 2 * 1024 * 1024)
    spawnWithWiring "desktop" 0 (heapSize (int64 window * 1L<bytes>)) 524288L<bytes> wire entry abort

let private resolve vault =
    match vault with
    | Some source ->
        match byName source "load" (Text "desktop") with
        | Image image -> Some image
        | _ -> None
    | None -> None

let private version image =
    match boxCall image 255L with
    | Some 0x484F4D01L -> 0
    | Some 0x484F4D02L -> 1
    | _ -> -1

let private direct (client, vault) =
    let id = launchApp client 2 [||] vault 0 AppHost.launch
    if int64 id = 0L then kernelPanic "direct launch failed"
    while not (rtProcRetired id) do syncUntil Never (deadlineInMs 10L<ms>) |> ignore
    Option.iter (fun route -> release route |> ignore) vault

let rec private run (session: Session) =
    bufCapStrict ()
    match session.Resources with
    | Some r ->
        if not (bufFrozenTake r.Nt) then failwith "NT media"
        if not (bufFrozenTake r.Browser) then failwith "browser media"
        Option.iter (fun (w: WebHost.Grants) ->
            if not (bufFrozenTake w.Decoder) then failwith "decoder media"
            if not (bufFrozenTake w.TrustAnchors) then failwith "browser trust anchors") r.Web
        HvCompose.takeLinux r.Linux
    | None -> ()
    let code =
        match session.Program with
        | Some image when boxTake image -> Some image
        | _ -> resolve session.Vault
    let installation =
        match code with
        | Some image when version image >= 0 -> catalog session.Vault
        | _ -> None
    let compositor =
        match session.Compositor with
        | Linked code -> if CompositImage.take code then Some code else None
        | BootObject bytes ->
            if bytes = noFrozenBuf || not (bufFrozenTake bytes) then None
            elif installation.IsNone then bufFrozenRelease bytes; None
            else CompositImage.loadFrozen bytes
        | FromProvider ->
            match session.Vault with
            | Some provider when installation.IsSome ->
                match byName provider "compositor" (Word 0L) with
                | Bytes package -> CompositImage.loadFrozen package
                | _ -> None
            | _ -> None
    let server =
        if installation.IsSome then Option.bind CompositImage.start compositor
        else
            Option.iter CompositImage.release compositor
            None
    match code, installation, server with
    | Some image, Some (target, bindings), Some instance ->
        putS "[HOME] loaded compositor\n"
        desktop session instance image target bindings
    | _ ->
        // Recovery never inherits a damaged installation's document grant.
        if installation.IsSome then
            putS "[BOOT] compositor rejected\n"
            Option.iter (fun (target, _) -> release target |> ignore) installation
        putS "[BOOT] desktop unavailable; opening isolated editor\n"
        direct (session.Display, None)
        Option.iter (fun route -> release route |> ignore) session.Vault
        Option.iter boxRelease code
        Option.iter (fun r -> HvCompose.closeLinux r.Linux) session.Resources
    Option.iter (fun r ->
        bufFrozenRelease r.Nt
        bufFrozenRelease r.Browser
        Option.iter (fun (w: WebHost.Grants) ->
            bufFrozenRelease w.Decoder
            bufFrozenRelease w.TrustAnchors) r.Web) session.Resources

and private desktop (session: Session) instance initial target (bindings: byte[]) =
    let mutable image = initial
    let mutable revision = version image
    let labels = [| ""; "F# editor"; "Wasm Lights"; "Image editor"; "Home"; "F# editor (private)";
                    "NT desktop"; "Linux"; "Browser"; "Dinah"; "PDF viewer"; "Private Browser" |]
    let children = Array.create labels.Length 0L<procidentity>
    let live i = int64 children.[i] <> 0L && not (rtProcRetired children.[i])
    let mutable exchange : Worker option = None
    let mutable pickCopy = false
    let mutable monitor = false
    let mutable documents = 0
    let request name n =
        match session.Vault with
        | Some provider -> byName provider name (Word n)
        | None -> Error denied
    let flags =
        let mutable bits = if session.Depth > 0 then 16 else 0
        if session.Vault.IsSome then bits <- bits ||| 32
        match session.Resources with
        | Some r ->
            let elf, _, _ = r.Widget
            if r.Nt <> noFrozenBuf then bits <- bits ||| 64
            if r.Linux.IsSome then bits <- bits ||| 128
            if r.Browser <> noFrozenBuf then bits <- bits ||| 256
            if elf.Length > 0 then bits <- bits ||| 512
            if r.Pages.Length > 0 then bits <- bits ||| 1024
            if r.Web.IsSome then bits <- bits ||| 4096
        | _ -> ()
        bits
    let mutable commands : int64[] = [||]
    let caption op =
        if op > 0 && op < labels.Length then labels.[op]
        elif op = 32 then "Home (depth limit)"
        elif op = 33 then "Clone editor (fresh)"
        elif op = 34 then "Remove private editor"
        elif op = 35 then "Bindings (new launches)"
        elif op >= 36 && op <= 38 then
            let slot = op - 35
            let mode =
                if bindings.[slot] = 0uy then "scratch"
                elif slot <> 1 then "store"
                elif pickCopy then "copy"
                elif documents &&& 1 = 0 then "denied"
                else "document"
            labels.[slot] + " -> " + mode
        elif op = 39 then "Monitor children"
        elif op = 40 then (if revision = 0 then "Replace with Studio" else "Rollback to Home")
        elif op = 41 then (if documents &&& 2 = 0 then "Copy saved document" else "Open document copy")
        elif op = 42 then "Use original document"
        elif op = 43 then "Revoke document"
        else ""
    let model () =
        documents <- match request "documents" 0L with Word n -> int n | _ -> 0
        let mutable bits = if documents > 0 then flags ||| 2048 else flags
        for i = 1 to 4 do bits <- bits ||| (int bindings.[i] <<< (i - 1))
        let items = Array.zeroCreate<int64> 20
        let mutable count = 0
        for row = 0 to items.Length - 1 do
            match boxCall image (int64 ((bits <<< 8) ||| row)) with
            | Some v when v > 0L ->
                let op = int (v &&& 255L)
                if (op <> 42 && op <> 43 || documents &&& 1 <> 0) && caption op <> "" then
                    items.[count] <- v
                    count <- count + 1
            | _ -> ()
        commands <- items
        Array.init count (fun i -> caption (int (items.[i] &&& 255L)))
    let mutable panel = model ()
    let update index value =
        let old = bindings.[index]
        bindings.[index] <- value
        if session.Vault.IsSome && not (save target bindings) then
            bindings.[index] <- old
            putS "[HOME] FAIL saving catalog\n"
        else
            putS "[HOME] binding "; putd index; putc 32; putd (int value); nl ()
    let childDesktop client =
        let startChild vault =
            spawnDesktop run client (min 720 (session.Width - 40)) (min 512 (session.Height - 80))
                (session.Depth - 1) (min 2 session.ChildLimit) vault None (if vault.IsNone then Some image else None)
                (if vault.IsSome then FromProvider else Linked (Option.get (CompositImage.image instance)))
                session.Clock session.PoolPages
        match session.Vault with
        | None -> startChild None
        | Some parent ->
            match byName parent "child" Empty with
            | Remote _ as route ->
                let child = startChild (Some route)
                if int64 child = 0L then release route |> ignore
                child
            | _ -> 0L<procidentity>
    let start slot client =
        let app kind pages index vault = launchApp client kind pages vault index AppHost.launch
        let vault = if slot <= 3 && bindings.[slot] = 1uy then session.Vault else None
        match slot, session.Resources with
        | 1, _ -> app 2 [||] (if pickCopy then 3 else 0) vault
        | 2, _ -> app 3 [||] 1 vault
        | 3, _ -> app 0 [||] 2 vault
        | 4, _ when session.Depth > 0 -> childDesktop client
        | 5, _ -> app 2 [||] 0 None
        | 6, Some r -> umLaunchDesktop r.Gate r.Nt client 11 None
        | 7, Some r ->
            exchange <- if r.Document.IsSome || r.Clipboard.IsSome then RootEnv.exchange r.Document r.Clipboard else None
            HvCompose.launchLinux r.Linux client (Option.map remote exchange)
        | 8, Some r ->
            let index = if r.Web.IsSome then 6 else 4
            launchApp client 0 [||] session.Vault index (fun port _ _ env -> BrowserApp.startGuest r.Gate session.Clock port env r.Browser r.Web)
        | 11, Some r when r.Web.IsSome ->
            BrowserApp.startGuest r.Gate session.Clock client None r.Browser r.Web
        | 9, Some r -> ForeignApp.launchWidget r.Gate client r.Widget
        | 10, Some r -> app 1 r.Pages 5 session.Vault
        | _ -> 0L<procidentity>
    let launch slot x y =
        let title = labels.[slot]
        let struct (client, server) = gpuWirePort true false false title x y true
        let id = if gpuPortAvailable client then start slot client else 0L<procidentity>
        if int64 id = 0L then
            gpuClosePort client
            gpuCloseServerPorts [| server |]
            if slot = 7 then Option.iter (fun w -> stop w |> ignore) exchange
            putS "[HOME] unavailable "; putS title; nl ()
            None
        else
            children.[slot] <- id
            putS "[HOME] launch "; putS title; nl ()
            Some server
    let showMonitor () =
        let rows = Array.create children.Length ""
        rows.[0] <- "Back to Apps"
        for i = 1 to children.Length - 1 do
            let pages = rtProcWindowPages children.[i]
            if pages > 0 then
                let stats = rtProcScopedStats children.[i]
                rows.[i] <- labels.[i] + " " + string pages + "p " + string (int stats.Dispatches) + " runs"
                putS "[HOME] child "; putd i; putS " pages "; putd pages; nl ()
            else rows.[i] <- labels.[i] + " - stopped"
        monitor <- true
        panel <- rows
    let report () =
        putS "[HOME] implementation "; putd revision; nl ()
    let select row =
        if monitor then
            monitor <- false
            panel <- model ()
            None
        else
            let cmd = commands.[row]
            let op = int (cmd &&& 255L)
            if op > 0 && op < children.Length then
                let mutable active = 0
                for i = 1 to children.Length - 1 do
                    if live i then active <- active + 1
                if live op then None
                elif active >= session.ChildLimit then
                    putS "[HOME] child limit "; putd session.ChildLimit; nl ()
                    None
                else launch op (int (cmd >>> 8) &&& 65535) (int (cmd >>> 24) &&& 65535)
            else
                if op = 32 then putS "[HOME] depth limit\n"
                elif op = 33 then update 4 1uy
                elif op = 34 && not (live 5) then update 4 0uy
                elif op >= 36 && op <= 38 && session.Vault.IsSome then
                    let i = op - 35
                    update i (1uy - bindings.[i])
                elif op = 39 then showMonitor ()
                elif op = 40 then
                    match request "replace" (int64 (1 - revision)) with
                    | Word n ->
                        match resolve session.Vault with
                        | Some next when version next = int n ->
                            boxRelease image
                            image <- next
                            revision <- int n
                            report ()
                        | other -> Option.iter boxRelease other
                    | _ -> putS "[HOME] replacement unavailable\n"
                elif op = 41 then
                    if documents &&& 2 <> 0 || (match request "documents" 1L with Word 1L -> true | _ -> false) then
                        pickCopy <- true
                        update 1 1uy
                        putS "[HOME] selected copy\n"
                elif op = 42 then pickCopy <- false; update 1 1uy
                elif op = 43 then
                    match request "documents" 2L with
                    | Word 2L -> putS "[HOME] document revoked\n"
                    | _ -> ()
                if not monitor then panel <- model ()
                None
    report ()
    gpuDesktopProc session.Display session.Width session.Height
        { Server = instance; Launch = select; Current = (fun () -> panel)
          Clock = session.Clock; PoolPages = session.PoolPages; Reopen = (fun () -> monitor); Pending = -1 }
    CompositImage.close instance
    Option.iter (fun r -> HvCompose.closeLinux r.Linux) session.Resources
    for i = 1 to children.Length - 1 do
        while live i do syncUntil Never (deadlineInMs 1L<ms>) |> ignore
    Option.iter awaitRetirement exchange
    boxRelease image
    if session.Vault.IsSome then release target |> ignore
    Option.iter (fun route -> release route |> ignore) session.Vault
    putS "[HOME] subtree retired\n"

let private seed name =
    let file = hvFwcfgFile name
    let length = file >>> 16
    if length <= 0L || length > 65536L then None
    else
        fwcfgSel (int (file &&& 65535L))
        Some (Array.init (int length) (fun _ -> byte (fwcfgByte ())))

let start client directEditor vault gate linux browser web clock poolPages =
    let id =
        if directEditor then
            spawnWithEndpointWiring "launcher" 0 (heapSize 1048576L<bytes>) 131072L<bytes>
                (fun child -> Some (gpuMovePort client child, Option.map (fun v -> remote (wireClient v child false)) vault)) direct
        else
            let struct (nt, _) = fwBootPages "opt/fsc/home-nt" 16392<pages>
            let pdf = hvFwcfgFile "opt/fsc/home-pdf"
            let resources =
                { Gate = gate; Linux = linux; Nt = nt; Browser = browser; Web = web
                  Widget = ForeignApp.widgetFiles (); Pages = if pdf = 0L then [||] else AppHost.readPages pdf
                  Document = seed "opt/fsc/home-document"; Clipboard = seed "opt/fsc/home-clipboard" }
            let image = if vault.IsSome then None else seed "opt/fsc/home" |> Option.bind Rbo.load
            let package = if vault.IsSome then noFrozenBuf else fwBootObject "opt/fsc/compositor" CompositImage.maxBytes
            let compositor = if vault.IsSome then FromProvider else BootObject package
            let child = spawnDesktop run client 1024 768 2 8 (Option.map remote vault) (Some resources) image compositor clock poolPages
            bufFrozenRelease package
            Option.iter boxRelease image
            bufFrozenRelease nt
            HvCompose.closeLinux linux
            child
    if int64 id = 0L then kernelPanic "initial app unavailable"
