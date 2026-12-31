module Home

open CapRpc

// A launch receives only explicitly wired resources. Nested desktops have
// their own catalog and do not inherit boot media or host exchange grants.
type Resources =
    { Gate: Ring3Gate
      Linux: HvCompose.Linux option
      Media: RunnerMenu.Media[]
      Browser: FrozenBuf
      Web: WebHost.Grants option
      Widget: byte[] * byte[] * byte[]
      Pages: PdfPages.Page[]
      Document: byte[] option }
type private Compositor =
    | FromProvider
    | BootObject of FrozenBuf
    | Linked of CompositImage.Image
type private Session =
    { Display: GpuPort
      ThemeName: string
      Width: int
      Height: int
      Depth: int
      ChildLimit: int
      Clock: int64
      PoolPages: int
      Vault: Value option
      Resources: Resources option
      Program: BoxImage option
      Compositor: Compositor
      FontPack: FrozenBuf
      Art: FrozenBuf[] }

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

let private spawnDesktop ([<HeapEntry>] entry: Session -> unit) port width height depth childLimit vault resources program compositor clock poolPages themeName fontPack art =
    let wire child =
        // A failed policy load delegates this lane once to the recovery app.
        let display = gpuMovePort port child
        let share env =
            let bound =
                Option.map (fun (r: Resources) ->
                    { r with Linux = HvCompose.bindLinux r.Linux child
                             Web = Option.map (fun w -> WebHost.move w child) r.Web }) resources
            let media = match resources with Some r -> r.Media | _ -> [||]
            let browser = match resources with Some r -> r.Browser | _ -> noFrozenBuf
            let shared =
                match compositor with
                | FromProvider -> true
                | BootObject bytes -> bufFrozenShare bytes child
                | Linked code -> CompositImage.share code child
            let decoder = match bound with Some { Web = Some w } -> w.Decoder | _ -> noFrozenBuf
            let trust = match bound with Some { Web = Some w } -> w.TrustAnchors | _ -> noFrozenBuf
            let sharedFonts = fontPack = noFrozenBuf || bufFrozenShare fontPack child
            let sharedArt = DesktopArt.share art child
            if not (shared && sharedFonts && RunnerMenu.share media child && bufFrozenShare browser child && bufFrozenShare decoder child && bufFrozenShare trust child) then None
            elif (match program with Some code -> not (boxShare code child) | _ -> false) then None
            else
                Some { Display = display; ThemeName = themeName; Width = width; Height = height; Depth = depth; ChildLimit = childLimit; Vault = env
                       Resources = bound; Program = program; Compositor = compositor; Clock = clock; PoolPages = poolPages
                       FontPack = fontPack; Art = sharedArt }
        if not (gpuPortAvailable display) then None
        else
            match vault with
            | None -> share None
            | Some route -> Option.bind (fun env -> share (Some env)) (bindRoot route child)
    let abort child =
        match compositor with
        | FromProvider -> ()
        | BootObject bytes -> bufFrozenReclaim bytes child
        | Linked code -> CompositImage.reclaim code child
        if fontPack <> noFrozenBuf then bufFrozenReclaim fontPack child
        DesktopArt.reclaim art child
        Option.iter (fun code -> boxReclaim code child) program
        Option.iter (fun r ->
            RunnerMenu.reclaim r.Media child
            bufFrozenReclaim r.Browser child
            Option.iter (fun (w: WebHost.Grants) ->
                bufFrozenReclaim w.Decoder child
                bufFrozenReclaim w.TrustAnchors child) r.Web) resources
        endpointAbort child
    // Wisp and its framebuffer live in the package's separate moving heap.
    // The adapter needs one package during linking, then only cached chrome.
    let window = 2 * (CompositImage.maxBytes + 2 * 1024 * 1024) + 32 * 1024 * 1024
    // The user may also choose a wallpaper here whatever the initial theme, so
    // reserve address space for it. Nothing is committed until one is painted.
    let heap = gpuLiveDesktopHeap (int64 window) width height
    let cpu = if rtOnlineCpus >= 5 then 4 else 0
    spawnWithWiring "desktop" cpu heap 524288L<bytes> wire entry abort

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
    Proc.waitRetired id deadlineNever |> ignore
    Option.iter (fun route -> release route |> ignore) vault

let private loadHomeTypography (pack: FrozenBuf) : struct (DesktopHost.UiFonts option * (byte[] * byte[]) option) =
    if pack = noFrozenBuf then struct (None, None)
    else
        let res =
            match Fonts.openCatalog pack with
            | None -> struct (None, None)
            | Some cat ->
                match Fonts.uiFaces (Fonts.grant cat (Fonts.filterByGenerics [Fonts.SansSerif])) with
                | None -> struct (None, None)
                | Some (regular, semibold) ->
                    try
                        let reg = WebFont.create ()
                        let face (bytes: byte[]) =
                            let h = WebFont.register reg bytes
                            if h < 3 then None else WebFont.scalableFace reg h
                        match face regular, face semibold with
                        | Some rf, Some sf ->
                            putS "[HOME] Inter fonts loaded\n"
                            struct (Some { DesktopHost.Regular = rf; DesktopHost.Bold = sf; DesktopHost.Wm2Title = None; DesktopHost.Menu = None }, Some (regular, semibold))
                        | _ -> struct (None, None)
                    with _ -> struct (None, None)
        bufFrozenRelease pack
        res

let rec private run (session: Session) =
    bufCapStrict ()
    DesktopArt.take session.Art
    let fontPack =
        if session.FontPack <> noFrozenBuf && bufFrozenTake session.FontPack then session.FontPack
        else noFrozenBuf
    let struct (uiFonts, uiFaces) = loadHomeTypography fontPack
    match session.Resources with
    | Some r ->
        if not (RunnerMenu.take r.Media) then failwith "runner media"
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
        desktop session uiFonts uiFaces instance image target bindings
    | _ ->
        // Recovery never inherits a damaged installation's document grant.
        if installation.IsSome then
            putS "[BOOT] compositor rejected\n"
            Option.iter (fun (target, _) -> release target |> ignore) installation
        putS "[BOOT] desktop unavailable; opening isolated editor\n"
        // The editor may run for long; do not keep an unused appliance alive behind it.
        Option.iter (fun r -> HvCompose.closeLinux r.Linux) session.Resources
        direct (session.Display, None)
        Option.iter (fun route -> release route |> ignore) session.Vault
        Option.iter boxRelease code
    DesktopArt.release ()
    Option.iter (fun r ->
        RunnerMenu.release r.Media
        bufFrozenRelease r.Browser
        Option.iter (fun (w: WebHost.Grants) ->
            bufFrozenRelease w.Decoder
            bufFrozenRelease w.TrustAnchors) r.Web) session.Resources

and private desktop (session: Session) (uiFonts: DesktopHost.UiFonts option) (uiFaces: (byte[] * byte[]) option) instance initial target (bindings: byte[]) =
    let mutable image = initial
    let mutable revision = version image
    // Slot 6 only marks where the program wants the runner entries.
    let builtin = [| ""; "F# editor"; "Wasm Lights"; "Image editor"; "Home"; "F# editor (private)";
                     ""; "System Linux"; "Browser"; "Dinah"; "PDF viewer"; "Private Browser"
                     "Component Linux"; "Ephemeral Linux" |]
    let linux = match session.Resources with Some r -> r.Linux | None -> None
    // Takes the place of Component Linux. Only a root Home has resources, and an
    // appliance installation offers no other Linux role.
    let appliance : ComponentApp.App<GpuPort, ProcIdentity> option =
        match HvCompose.homeAppliance linux with
        | None -> None
        | Some grant ->
            let installed : ComponentApp.Installation =
                { ComponentId = grant.ApplianceId; Accelerated = grant.Accelerated; HasDisk = grant.HasDisk }
            let startOnce (presentation: string) (client: GpuPort) =
                let id = grant.StartOnce presentation client
                if int64 id = 0L then None else Some id
            match ComponentApp.create installed startOnce (fun () -> HvCompose.stopLinux linux ComponentLinux) with
            | AppRunner.Ok app -> Some app
            | AppRunner.Err e ->
                putS "[HOME] appliance refused: "; putS e; nl ()
                None
    // An appliance not offered here never starts, so its worker must not wait for teardown.
    if appliance.IsNone then HvCompose.refuseAppliance linux
    let applianceSlot = 12
    Option.iter (fun app -> builtin.[applianceSlot] <- ComponentApp.label app) appliance
    // Boot configuration alone names the one component which may use the scoped
    // clipboard and document chooser. It takes the same slot, never both.
    let exchangeId = if appliance.IsSome then None else HvCompose.componentExchange linux
    Option.iter (fun id -> builtin.[applianceSlot] <- "Component: " + id) exchangeId
    // An exchange component always gets one window wired here, even without a GPU.
    let exchangeWayland = exchangeId.IsSome && not (HvCompose.linuxUsesGpu linux)
    // Media and its registry belong to this desktop alone. Nested desktops
    // have no resources, hence no runner entries. The durable pool is opened
    // only for runner media, and by the process which owns their providers.
    let poolOpt, closePool =
        match session.Resources with
        | Some r when r.Media.Length > 0 ->
            match AppStorage.openPersistentPool () with
            | Some (cat, close) -> Some cat, Some close
            | None -> None, None
        | _ -> None, None
    let menu =
        match session.Resources with
        | Some r ->
            let registry : AppRunner.Registry<GpuPort, ProcIdentity> = AppRunner.createRegistry ()
            Some (RunnerMenu.install r.Gate session.Clock r.Media registry poolOpt)
        | None -> None
    let runners = match menu with Some m -> m.Entries | None -> [||]
    // Launch slots share the command byte with control opcodes, from 32 up.
    let runnerCount = min runners.Length (32 - builtin.Length)
    let labels =
        Array.init (builtin.Length + runnerCount) (fun i ->
            if i < builtin.Length then builtin.[i] else runners.[i - builtin.Length].Info.Label)
    let linuxKind slot =
        match slot with
        | 7 -> Some SystemLinux
        | 12 -> Some ComponentLinux
        | 13 -> Some EphemeralLinux
        | _ -> None
    let children = Array.create labels.Length 0L<procidentity>
    let live i = int64 children.[i] <> 0L && not (rtProcRetired children.[i])
    let mutable exchange : Worker option = None
    // The last document chooser. Only its client route moves to the guest.
    let mutable chooser : Worker option = None
    // The chooser's window, until the compositor attaches it.
    let mutable pendingPicker : GpuServerPort option = None
    // An appliance with its own window, or with none, opens nothing through the bridge.
    let unbridged =
        match appliance with
        | Some app ->
            match ComponentApp.display app with
            | ComponentApp.Bridge -> false
            | _ -> true
        | None -> false
    // A nested Home has no VM grants and must not replace the root watcher.
    let bridge =
        match session.Resources with
        | Some r when r.Linux.IsSome && not unbridged -> ringCreate 8
        | _ -> 0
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
            if runnerCount > 0 then bits <- bits ||| 64
            if HvCompose.linuxAvailable r.Linux SystemLinux then bits <- bits ||| 128
            if appliance.IsSome || HvCompose.linuxAvailable r.Linux ComponentLinux then bits <- bits ||| 8192
            if HvCompose.linuxAvailable r.Linux EphemeralLinux then bits <- bits ||| 16384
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
        let rows = 22
        let items = Array.zeroCreate<int64> (rows + runnerCount)
        let mutable count = 0
        let mutable expanded = false
        for row = 0 to rows - 1 do
            match boxCall image (int64 ((bits <<< 8) ||| row)) with
            | Some v when v > 0L ->
                let op = int (v &&& 255L)
                if op = 6 then
                    // Every runner entry opens at the marker's coordinates.
                    if not expanded then
                        expanded <- true
                        for i = 0 to runnerCount - 1 do
                            items.[count] <- (v - int64 op) ||| int64 (builtin.Length + i)
                            count <- count + 1
                // The program cannot name a runner slot itself.
                elif (op < builtin.Length || op >= 32) && (op <> 42 && op <> 43 || documents &&& 1 <> 0) && caption op <> "" then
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
    // Launches run detached from this desktop's own theme state, so the current
    // appearance is kept here for nested desktops.
    let appearance = ref session.ThemeName
    let childDesktop client =
        let startChild vault =
            spawnDesktop run client (min 720 (session.Width - 40)) (min 512 (session.Height - 80))
                (session.Depth - 1) (min 2 session.ChildLimit) vault None (if vault.IsNone then Some image else None)
                (if vault.IsSome then FromProvider else Linked (Option.get (CompositImage.image instance)))
                session.Clock session.PoolPages appearance.Value noFrozenBuf [||]
        match session.Vault with
        | None -> startChild None
        | Some parent ->
            match byName parent "child" Empty with
            | Remote _ as route ->
                let child = startChild (Some route)
                if int64 child = 0L then release route |> ignore
                child
            | _ -> 0L<procidentity>
    let startBuiltin slot client =
        let app kind pages index vault = launchApp client kind pages vault index AppHost.launch
        let vault = if slot <= 3 && bindings.[slot] = 1uy then session.Vault else None
        match slot, session.Resources with
        | 1, _ -> app 2 [||] (if pickCopy then 3 else 0) vault
        | 2, _ -> app 3 [||] 1 vault
        | 3, _ -> app 0 [||] 2 vault
        | 4, _ when session.Depth > 0 -> childDesktop client
        | 5, _ -> app 2 [||] 0 None
        | 7, Some r ->
            exchange <- if r.Document.IsSome then RootEnv.exchange r.Document else None
            HvCompose.launchLinux r.Linux SystemLinux client (Option.map remote exchange) None
        | (12 | 13), Some r -> HvCompose.launchLinux r.Linux (Option.get (linuxKind slot)) client None None
        | 8, Some r ->
            let index = if r.Web.IsSome then 6 else 4
            launchApp client 0 [||] session.Vault index (fun port _ _ env -> BrowserApp.startGuest r.Gate session.Clock port env r.Browser r.Web)
        | 11, Some r when r.Web.IsSome ->
            BrowserApp.startGuest r.Gate session.Clock client None r.Browser r.Web
        | 9, Some r -> ForeignApp.launchWidget r.Gate client r.Widget
        | 10, Some r -> app 1 r.Pages 5 session.Vault
        | _ -> 0L<procidentity>
    // On failure the caller still owns the window.
    let start slot client =
        if slot < builtin.Length then startBuiltin slot client
        else
            let entry = runners.[slot - builtin.Length]
            match entry.Launch entry.Info.DefaultW entry.Info.DefaultH client with
            | AppRunner.Ok id -> id
            | AppRunner.Err e ->
                putS "[HOME] runner: "; putS e; nl ()
                0L<procidentity>
    // On false the caller still owns the port.
    let startAppliance app (client: GpuPort) =
        match ComponentApp.launch app client with
        | AppRunner.Ok id ->
            children.[applianceSlot] <- id
            putS "[HOME] launch "; putS (ComponentApp.label app); nl ()
            true
        | AppRunner.Err e ->
            putS "[HOME] unavailable "; putS (ComponentApp.label app); putS ": "; putS e; nl ()
            false
    let launchAppliance app : GpuServerPort option =
        match ComponentApp.display app with
        | ComponentApp.Dedicated (width, _, top) ->
            // Graphics and input only: WindowFactory lets rootless Android apps open
            // independent Spine windows directly on the RBT-OS desktop.
            let title = ComponentApp.label app
            let x = max 0 ((session.Width - width) / 2)
            let struct (client, server) = wireWindowFactory title x top true
            if not (gpuPortAvailable client) then
                // Neither port exists, and the one start is not used up.
                putS "[HOME] unavailable "; putS title; putS ": no window"; nl ()
                None
            elif startAppliance app client then
                // Where the window was granted, not a sign that it has drawn anything.
                putcLineAcquire ()
                putS "[HOME] dedicated window origin="; putd x; putS ","; putd top; nl ()
                putcLineRelease ()
                Some server
            else
                gpuClosePort client
                gpuCloseServerPort server
                None
        // No window is wired: a bridged VM's own windows arrive through the Wayland bridge.
        | ComponentApp.Bridge | ComponentApp.Console ->
            startAppliance app gpuNoPort |> ignore
            None
    let reapAppliance () =
        match appliance with
        | Some app when ComponentApp.retire app rtProcRetired ->
            putS "[HOME] retired "; putS (ComponentApp.label app); nl ()
        | _ -> ()
    let launchWindow slot x y =
        let title = labels.[slot]
        let kind = linuxKind slot
        let window = kind.IsNone || HvCompose.linuxUsesGpu linux
        let factory = slot >= builtin.Length && runners.[slot - builtin.Length].Info.WindowFactory
        let struct (client, server) =
            if factory then wireWindowFactory title x y window
            else wireWindow title x y window
        let id = if not window || gpuPortAvailable client then start slot client else 0L<procidentity>
        if int64 id = 0L then
            gpuClosePort client
            gpuCloseServerPorts [| server |]
            if slot = 7 then Option.iter (fun w -> stop w |> ignore) exchange
            putS "[HOME] unavailable "; putS title; nl ()
            None
        else
            children.[slot] <- id
            putS "[HOME] launch "; putS title; nl ()
            match kind with
            | Some role when window ->
                let marking = HvCompose.linuxMarking linux role
                Some (gpuMarkLinuxPort server marking.Label marking.AccentRgb)
            | Some _ -> None
            | None -> Some server
    // Every launch gets a new clipboard lane, chooser window and document route.
    // If any of them is missing, nothing starts.
    let launchExchange x y =
        let title = labels.[applianceSlot]
        let unavailable () =
            putS "[HOME] unavailable "; putS title; nl ()
            None
        let idle = pendingPicker.IsNone && (match chooser with Some worker -> retired worker | None -> true)
        if not idle || bridge = 0 || not (HvCompose.linuxAvailable linux ComponentLinux) then unavailable ()
        else
            let documents =
                match session.Vault with
                | Some provider -> byName provider "powerbox" Empty
                | None -> Error denied
            match documents with
            | Remote _ ->
                let struct (plain, plainServer) = wireWindow title x y true
                let struct (client, server) = gpuGrantPaste plain plainServer
                let struct (dialog, dialogServer) = wireWindow "Choose a document" 128 92 true
                let wired =
                    gpuPortAvailable client && gpuPortAvailable dialog &&
                    int64 server.PasteRequests <> 0L && int64 server.PasteReplies <> 0L
                let worker =
                    if wired then PowerboxWorker.launch dialog documents // consumes both, even on failure
                    else
                        gpuClosePort dialog
                        release documents |> ignore
                        None
                let id =
                    match worker with
                    | Some _ ->
                        chooser <- worker
                        HvCompose.launchLinux linux ComponentLinux client None worker // consumes client
                    | None ->
                        gpuClosePort client
                        0L<procidentity>
                if int64 id = 0L then
                    // Shutdown still awaits a stopped chooser.
                    Option.iter (fun w -> stop w |> ignore) worker
                    gpuCloseServerPorts [| server; dialogServer |]
                    unavailable ()
                else
                    children.[applianceSlot] <- id
                    pendingPicker <- Some dialogServer
                    putS "[HOME] launch "; putS title; nl ()
                    let marking = HvCompose.linuxMarking linux ComponentLinux
                    Some (gpuMarkLinuxPort server title marking.AccentRgb)
            | _ -> unavailable ()
    let launch slot x y =
        match appliance with
        | Some app when slot = applianceSlot -> launchAppliance app
        | None when slot = applianceSlot && exchangeId.IsSome -> launchExchange x y
        | _ -> launchWindow slot x y
    let showMonitor () =
        let rows = ResizeArray<string>()
        rows.Add "Back to Apps"
        for i = 1 to children.Length - 1 do
            let pages = rtProcWindowPages children.[i]
            if pages > 0 then
                let stats = rtProcScopedStats children.[i]
                rows.Add (labels.[i] + " " + string pages + "p " + string (int stats.Dispatches) + " runs")
                putS "[HOME] child "; putd i; putS " pages "; putd pages; nl ()
            elif labels.[i] <> "" then rows.Add (labels.[i] + " - stopped")
        monitor <- true
        panel <- rows.ToArray()
    let report () =
        putS "[HOME] implementation "; putd revision; nl ()
    let select row =
        Option.iter RunnerMenu.pump menu
        reapAppliance ()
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
                if live op then
                    match appliance, linuxKind op with
                    | Some app, _ when op = applianceSlot ->
                        ComponentApp.revoke app
                        putS "[HOME] stopping "; putS (ComponentApp.label app); nl ()
                    // Like a GPU guest, an exchange component ends with its own window.
                    | _, Some role when not (HvCompose.linuxUsesGpu linux) && not exchangeWayland ->
                        HvCompose.stopLinux linux role
                    | _ -> ()
                    None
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
    let wayland =
        if bridge = 0 then None
        elif exchangeWayland then
            // The component draws in the window launchExchange returned. Never watch
            // or open bridge windows here; only the chooser's window is attached.
            let attach () =
                let port = pendingPicker
                pendingPicker <- None
                port
            Some (Signaled (fun () -> pendingPicker.IsSome), attach)
        else
            hvWaylandBridgeWatch bridge
            let openWindow = DesktopHome.openWaylandWindow session.Width session.Height
            if exchangeId.IsNone then Some (Recv bridge, openWindow)
            else
                // Launches and this event share the compositor's thread, so the queue
                // needs no wake of its own. It goes first: a bridge word is taken only
                // when no chooser window waits.
                let attach () =
                    match pendingPicker with
                    | Some port ->
                        pendingPicker <- None
                        Some port
                    | None -> openWindow ()
                Some (Choose (Signaled (fun () -> pendingPicker.IsSome), Recv bridge), attach)
    let addServices =
        match menu, appliance with
        // An appliance boot admits no runner media, so its menu has no providers.
        | _, Some app ->
            Some (fun (events: ResizeArray<Event>) ->
                match ComponentApp.active app with
                | Some id -> events.Add (Wrap (Retired id, fun _ -> reapAppliance (); 1))
                | None -> ())
        | Some m, None when m.Providers.Length > 0 -> Some (fun (events: ResizeArray<Event>) -> RunnerMenu.addRequests m events)
        | _ -> None
    let mutable previousBusy = 0L
    let mutable previousTotal = 0L
    let stats () : Composit.Shell.Services.Stats =
        let mutable busy = 0L
        let mutable total = 0L
        for cpu = 0 to rtOnlineCpus - 1 do
            let counters = rtCpuSchedSnapshot cpu
            busy <- busy + int64 counters.BusyTicks
            total <- total + int64 counters.OnlineTicks
        let elapsed = total - previousTotal
        let usage = if elapsed <= 0L then 0.0 else float (busy - previousBusy) / float elapsed
        previousBusy <- busy
        previousTotal <- total
        { CpuUsage = usage; Uptime = int64 (nowMs ()) / 1000L
          MemUsed = int64 (session.PoolPages - pageFreeCount ()) * pageSizeL
          MemTotal = int64 session.PoolPages * pageSizeL }
    gpuDesktopProc session.Display session.Width session.Height uiFonts session.ThemeName
        { Server = instance; Launch = select; Current = (fun () -> panel); Wayland = wayland; AddServices = addServices
          Restyled = Some (fun spec -> appearance.Value <- spec); UiFaces = uiFaces
          Clock = session.Clock; Stats = stats; Reopen = (fun () -> monitor); Pending = -1
          Ready = (fun () ->
              demoV3HomeReady <- 1
              putS "[HOME] ready "; putd session.Width; putc 32; putd session.Height; nl ()) }
        |> ignore
    if bridge <> 0 then
        hvWaylandBridgeWatch 0
        ringFree bridge
    // Never attached, so the compositor has not closed it.
    Option.iter gpuCloseServerPort pendingPicker
    pendingPicker <- None
    CompositImage.close instance
    // Before closeLinux withdraws the installation.
    Option.iter ComponentApp.revoke appliance
    // Providers end their own instances; the wait below needs them ended.
    Option.iter RunnerMenu.close menu
    // No runner volume is leased any more.
    match closePool with
    | Some close -> close ()
    | None -> ()
    Option.iter (fun r -> HvCompose.closeLinux r.Linux) session.Resources
    for i = 1 to children.Length - 1 do
        if int64 children.[i] <> 0L then Proc.waitRetired children.[i] deadlineNever |> ignore
    reapAppliance ()
    Option.iter awaitRetirement exchange
    // The guest held the chooser's client route, which has closed with it.
    Option.iter awaitRetirement chooser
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

let start client directEditor vault gate linux browser web clock poolPages themeName =
    let id =
        if directEditor then
            spawnWithEndpointWiring "launcher" 0 (heapSize 1048576L<bytes>) 131072L<bytes>
                (fun child -> Some (gpuMovePort client child, Option.map (fun v -> remote (wireClient v child false)) vault)) direct
        else
            let media = RunnerMenu.load ()
            let pdf = hvFwcfgFile "opt/fsc/home-pdf"
            let resources =
                { Gate = gate; Linux = linux; Media = media; Browser = browser; Web = web
                  Widget = ForeignApp.widgetFiles (); Pages = if pdf = 0L then [||] else AppHost.readPages pdf
                  Document = seed "opt/fsc/home-document" }
            let image = if vault.IsSome then None else seed "opt/fsc/home" |> Option.bind Rbo.load
            let package = if vault.IsSome then noFrozenBuf else fwBootObject "opt/fsc/compositor" CompositImage.maxBytes
            let compositor = if vault.IsSome then FromProvider else BootObject package
            let deskW = 1280
            let deskH = 800
            let fontPack = Fonts.readBootPack ()
            let art =
                Array.init DesktopArt.count (fun a ->
                    let source = fwBootObject ("opt/fsc/" + DesktopArt.fileName a) DesktopArt.sourceBytes
                    if DesktopArt.valid source then source
                    else
                        bufFrozenRelease source
                        noFrozenBuf)
            let child = spawnDesktop run client deskW deskH 2 8 (Option.map remote vault) (Some resources) image compositor clock poolPages themeName fontPack art
            if fontPack <> noFrozenBuf then bufFrozenRelease fontPack
            DesktopArt.releaseAll art
            bufFrozenRelease package
            Option.iter boxRelease image
            RunnerMenu.release media
            HvCompose.closeLinux linux
            child
    if int64 id = 0L then kernelPanic "initial app unavailable"
