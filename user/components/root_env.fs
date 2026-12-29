module RootEnv

open CapRpc

// Only the composer and its providers have volume connections. Each has one
// reply lane; neither file names nor VFS messages cross the application ABI.
let private mount () =
    match RootVolume.mount () with
    | Some v -> v
    | None -> failwith "root volume unavailable"

let private fork volume =
    match RootVolume.fork volume with
    | Some v -> v
    | None -> failwith "root provider connection"

let private required = function
    | Some worker -> worker
    | None -> failwith "environment provider spawn"

let private started id =
    if int64 id = 0L then kernelPanic "environment spawn"

let private buffer (data: byte[]) =
    let h = bufAllocPrivate (data.Length * 1<bytes>)
    if h <> 0 then Rt.bytesCopyIn data (bufAddrPtr h)
    h

let private grant h =
    if h = 0 then Error exhausted
    else
        let frozen = bufFreeze h
        if frozen = noFrozenBuf then
            bufRelease h
            Error exhausted
        else Bytes frozen

let private objectStore volume name initial limit =
    let mutable memory = initial
    let read _ =
        match volume with
        | Some v ->
            match RootVolume.readBuffer v name with
            | None -> Error unknown
            | Some h when bufLen h > limit -> bufRelease h; Error badType
            | Some h -> grant h
        | None ->
            match memory with Some data -> grant (buffer data) | None -> Error unknown
    let write b n =
        match volume with
        | Some v ->
            // The writer still owns the frozen grant. Only a transferable
            // DMA buffer crosses into JFS; no second managed array is needed.
            let h = bufAlloc n
            if h = 0 then false
            elif bufFrozenCopyOut b 0<bytes> (bufAddrPtr h) (n * 1<bytes>) then RootVolume.writeBuffer v name h
            else
                bufRelease h
                false
        | None ->
            match bufFrozenBytes b n with
            | Some data -> memory <- Some data; true
            | None -> false
    service "Blob/1" [|
        methodOf 2 "read" wordKind bytesKind read
        methodOf 3 "write" bytesKind wordKind (fun arg ->
            match arg with
            | Bytes b ->
                let n = bufFrozenLength b
                if n < 1 || n > limit then Error badType
                elif write b n then Word (int64 n)
                else Error closed
            | _ -> Error badType)
    |]

// The launching environment explicitly grants one fixed document. The service
// cannot reach the composer's private catalog or discover a different one.
let private exchangeHost (channel, document: byte[]) =
    bufCapStrict ()
    let doc = objectStore None "" (Some document) 65536
    serve channel (environment [| "document" |] (fun name ->
        if name = "document" then doc else Error denied))

// Without a granted document there is no exchange at all, never an empty
// document or an environment without roles. Clipboard data has no route here.
let exchange (document: byte[] option) : Worker option =
    match document with
    | None -> None
    | Some data ->
        spawn "exchange" 0 (heapSize 2097152L<bytes>) 131072L<bytes>
            (fun _ -> Some data) ignore exchangeHost

// Only the durable scratch document may also host the powerbox, whose RPC
// staging needs room beside the document itself.
let private storeHeap name allowed durable =
    heapSize (if name = "scratch" && allowed && durable then 4194304L<bytes> else 2097152L<bytes>)

let private storeHost (channel, (volume, prefix, name, role, allowed)) =
    bufCapStrict ()
    let store = objectStore volume name None (if role = "document" then AppCanvas.documentBytes else 65536)
    // A delegated document route remains checked even after resolve().
    let checkedStore =
        match volume with
        | Some v when role = "document" && name = "scratch" ->
            Capability (fun id arg ->
                if id < 2 then invoke store id arg
                else
                    match RootVolume.read v "grants" with
                    | Some token when token.Length = 2 && token.[0] = 1uy && token.[1] = 1uy -> invoke store id arg
                    | _ -> Error denied)
        | _ -> store
    if role = "browser" then
        // One replaceable download, selected by the installation. No path
        // supplied by the document is ever used as an object-store key.
        let download = objectStore volume (name + "-download") None 2097152
        serve channel (environment [| "storage"; "download" |] (function
            | "storage" -> checkedStore
            | "download" -> download
            | _ -> Error denied))
    else
        // Opt-in: documents returns a grant only for a provisioned, unrevoked
        // namespace. The grant itself never leaves this process.
        let scoped =
            match volume with
            | Some v when allowed && role = "document" && name = "scratch" -> RootVolume.documents v prefix
            | _ -> None
        let names =
            if not allowed then [||]
            elif scoped.IsSome then [| role; "PowerboxHost/1" |]
            else [| role |]
        serve channel (environment names (fun key ->
            if allowed && key = role then checkedStore
            elif key = "PowerboxHost/1" then
                match scoped with
                | Some documents -> PowerboxRpc.hostService [| ("Documents", documents) |] "F# editor"
                | None -> Error denied
            else Error denied))
        Option.iter VfsScope.revoke scoped

let private store root memory name role allowed =
    let volume = if memory || not allowed then None else Some (fork root)
    spawn "object-store" 0 (storeHeap name allowed volume.IsSome) 131072L<bytes>
        (fun _ -> Some (volume, "", name, role, allowed)) ignore storeHost |> required

// Withdraw an active powerbox opt-in. An absent or malformed token already
// grants nothing and is left exactly as found.
let private revokePowerbox volume prefix =
    match RootVolume.read volume (prefix + "powerbox") with
    | Some token when token.Length = 2 && token.[0] = 1uy && token.[1] = 1uy ->
        RootVolume.write volume (prefix + "powerbox") [| 1uy; 0uy |]
    | _ -> true

// Only provisioning gives the editor a durable document ID. Missing,
// malformed or revoked tokens never create authority during restoration.
let private restoreDocument root revoke =
    if revoke && not (RootVolume.write root "grants" [| 1uy; 0uy |]) then failwith "document revoke"
    if revoke && not (revokePowerbox root "") then failwith "powerbox revoke"
    let allowed =
        match RootVolume.read root "grants" with
        | None -> false
        | Some token -> token.Length = 2 && token.[0] = 1uy && token.[1] = 1uy
    putS (if allowed then "[ENV] document granted\n" else "[ENV] document denied\n")
    allowed

// An installation gets a fresh environment route on each open, never a
// volume handle. Reuse its private VFS connection only after the writer exits.
type private Namespace =
    { Catalog: RootVolume.Volume
      Prefix: string
      Document: RootVolume.Volume option
      Lights: RootVolume.Volume
      Image: RootVolume.Volume
      Copy: RootVolume.Volume
      Profile: RootVolume.Volume
      Pdf: RootVolume.Volume
      // Outermost scope only: the delegated source and the boot-authenticated
      // component it serves. Nested scopes always hold None.
      Powerbox: (RootVolume.DocumentSource * string) option }

// Opens the delegated documents in its own process and serves only choices
// from them. No live source means a denied object, never another folder.
let private powerboxHost (channel, (source, label)) =
    bufCapStrict ()
    let sources : (string * VfsScope.Grant)[] = RootVolume.openDocuments source
    serve channel (if sources.Length = 0 then Error denied else PowerboxRpc.hostService sources label)
    for entry in sources do VfsScope.revoke (snd entry)

let rec private serveInstallations (channel, scopes: Namespace list) =
    bufCapStrict ()
    let scope = List.head scopes
    let names = [| "scratch"; scope.Prefix + "lights"; scope.Prefix + "image"; scope.Prefix + "copy"
                   scope.Prefix + "profile"; scope.Prefix + "pdf"; scope.Prefix + "web" |]
    let volumes = [| scope.Document; Some scope.Lights; Some scope.Image; Some scope.Copy; Some scope.Profile; Some scope.Pdf
                     Some scope.Profile |]
    let mutable document = scope.Document.IsSome
    let mutable copied =
        match RootVolume.readBuffer scope.Catalog names.[3] with
        | None -> false
        | Some h -> bufRelease h; true
    // After the stores: one slot for the child, one for the powerbox.
    let powerboxSlot = names.Length + 1
    let writers : Worker option[] = Array.create (names.Length + 2) None
    let start i worker =
        match worker with
        | Some w ->
            writers.[i] <- Some w
            handoff w
        | None -> Error exhausted
    let busy i =
        match writers.[i] with
        | Some worker -> not (retired worker)
        | None -> false
    let openStore arg =
        match arg with
        | Word n when n >= 0L && n < int64 names.Length ->
            let i = int n
            if busy i || (i = 6 && busy 4) || (i = 4 && busy 6) then Error exhausted
            elif i = 3 && not copied then Error denied
            else
                let role = if i = 0 || i = 3 then "document" elif i = 6 then "browser" else "storage"
                let allowed = i <> 0 || document
                let volume = if allowed then volumes.[i] else None
                let wire _ = Some (volume, scope.Prefix, names.[i], role, allowed)
                spawn "object-store" 0 (storeHeap names.[i] allowed volume.IsSome) 131072L<bytes> wire ignore storeHost |> start i
        | _ -> Error denied
    let child _ =
        match List.tail scopes with
        | [] -> Error denied
        | _ when busy names.Length -> Error exhausted
        | remaining ->
            spawn "installations" 0 (heapSize 2097152L<bytes>) 131072L<bytes>
                (fun _ -> Some remaining) ignore serveInstallations |> start names.Length
    // The source's connection is single-client, so a new host must wait until
    // the previous one has retired.
    let powerbox _ =
        match scope.Powerbox with
        | Some (source, label) when document ->
            if busy powerboxSlot then Error exhausted
            else
                spawn "powerbox-host" 0 (heapSize 4194304L<bytes>) 131072L<bytes>
                    (fun _ -> Some (source, label)) ignore powerboxHost |> start powerboxSlot
        | _ -> Error denied
    let catalog = objectStore (Some scope.Catalog) (scope.Prefix + "installations") None 65536
    let modules = Array.create 2 None
    let resolve index =
        match modules.[index] with
        | Some image -> Some image
        | None ->
            let name = if index = 0 then "home.rbo" else "studio.rbo"
            let image = RootVolume.read scope.Catalog name |> Option.bind Rbo.load
            modules.[index] <- image
            image
    // Desktops may load the installed package, never address the staging
    // file or publish executable bytes through their writable object stores.
    let compositor arg =
        match arg with
        | Word 0L ->
            match RootVolume.readBuffer scope.Catalog "Composit.rbo" with
            | None -> Error denied
            | Some h -> grant h
        | _ -> Error denied
    let key = scope.Prefix + "desktop"
    let mutable current =
        match RootVolume.read scope.Catalog key with
        | None -> 0
        | Some data when data.Length = 1 && data.[0] <= 1uy -> int data.[0]
        | _ -> -1
    let load arg =
        match arg with
        | Text "desktop" when current >= 0 ->
            match resolve current with Some image -> Image image | None -> Error unknown
        | _ -> Error denied
    let replace arg =
        match arg with
        | Word index when index = 0L || index = 1L ->
            match resolve (int index) with
            | Some image when boxCall image 255L = Some (0x484F4D01L + index) ->
                if RootVolume.write scope.Catalog key [| byte index |] then
                    current <- int index
                    Word index
                else Error closed
            | _ -> Error unknown
        | _ -> Error denied
    let documents arg =
        match arg with
        | Word 0L -> Word ((if document then 1L else 0L) + (if copied then 2L else 0L))
        | Word 1L when document && not copied && not (busy 3) ->
            match RootVolume.readBuffer scope.Catalog names.[0] with
            | Some h when bufLen h > AppCanvas.documentBytes -> bufRelease h; Error badType
            | Some h when RootVolume.writeBuffer scope.Catalog names.[3] h -> copied <- true; Word 1L
            | _ -> Error unknown
        | Word 2L when document ->
            if not (RootVolume.write scope.Catalog "grants" [| 1uy; 0uy |]) then Error closed
            else
                // The document token alone already ends both authorities.
                document <- false
                if revokePowerbox scope.Catalog scope.Prefix then Word 2L else Error closed
        | _ -> Error denied
    let methods = [|
        methodOf 2 "open" wordKind objectKind openStore
        methodOf 3 "catalog" wordKind objectKind (fun _ -> catalog)
        methodOf 4 "child" emptyKind objectKind child
        methodOf 5 "load" textKind moduleKind load
        methodOf 6 "replace" wordKind wordKind replace
        methodOf 7 "documents" wordKind wordKind documents
        methodOf 8 "compositor" wordKind bytesKind compositor
    |]
    let offered =
        if scope.Powerbox.IsSome then Array.append methods [| methodOf 9 "powerbox" emptyKind objectKind powerbox |]
        else methods
    serve channel (service "Installations/1" offered)
    for image in modules do Option.iter boxRelease image
    for writer in writers do Option.iter awaitRetirement writer

// Shown by the chooser as the requester: 1 to 64 printable ASCII bytes, not
// starting with a space.
let private validComponent (label: string) =
    let n = int (strByteLen label)
    let mutable valid = n > 0 && n <= 64 && strByteAt label 0 <> 32
    let mutable i = 0
    while valid && i < n do
        let c = strByteAt label i
        valid <- c >= 32 && c < 127
        i <- i + 1
    valid

let private installationHost (channel, (revoke, installResource, authenticatedComponent: string option)) =
    bufCapStrict ()
    let root = mount ()
    if installResource then
        if RootVolume.installResource root CompositImage.validate then putS "[ENV] compositor installed\n"
        else putS "[ENV] compositor install refused\n"
    let document = if restoreDocument root revoke then Some (fork root) else None
    let powerbox =
        match authenticatedComponent with
        | Some label when document.IsSome && validComponent label ->
            match RootVolume.delegateDocuments root "" with
            | Some source -> Some (source, label)
            | None -> None
        | _ -> None
    // Fork once, not per launch: VFS lanes belong to the mounted volume.
    let scope prefix catalog grant delegated =
        { Catalog = catalog; Prefix = prefix; Document = grant; Lights = fork root; Image = fork root
          Copy = fork root; Profile = fork root; Pdf = fork root; Powerbox = delegated }
    serveInstallations (channel, [scope "" root document powerbox; scope "inner-" (fork root) None None
                                  scope "inner-inner-" (fork root) None None])

// The component name comes from trusted boot configuration, never from a client.
let installations revoke installResource (authenticatedComponent: string option) : Worker =
    let bytes =
        if installResource then 2L * (int64 CompositImage.maxBytes + 2097152L) * 1L<bytes>
        else 4194304L<bytes>
    spawn "installations" 0 (heapSize bytes) 131072L<bytes>
        (fun _ -> Some (revoke, installResource, authenticatedComponent)) ignore installationHost |> required

let private apps (clients, pages, memory, revoke) =
    let root = mount ()
    let allowed = memory || restoreDocument root revoke
    let providers =
        [| store root memory "image" "storage" true
           store root memory "pdf" "storage" true
           store root memory "scratch" "document" allowed
           store root memory "lights" "storage" true |]
    AppHost.start clients pages providers
    for provider in providers do awaitRetirement provider

let startApps clients pages memory revoke =
    spawnWithEndpointWiring "app-composer" 0 (heapSize 4194304L<bytes>) 131072L<bytes>
        (fun child -> Some (Array.map (fun port -> gpuMovePort port child) clients, pages, memory, revoke)) apps |> started

let private browser (gate, clock, port, memory, image) =
    if not (bufFrozenTake image) then failwith "browser media"
    let profile = store (mount ()) memory "profile" "storage" true
    BrowserApp.startWithProfile gate clock port (Some profile) image
    bufFrozenRelease image
    awaitRetirement profile

let startBrowser gate clock port memory image =
    let wire child =
        if bufFrozenShare image child then Some (gate, clock, gpuMovePort port child, memory, image)
        else None
    let abort child =
        bufFrozenReclaim image child
        endpointAbort child
    let id = spawnWithWiring "web-composer" 0 (heapSize 2097152L<bytes>) 131072L<bytes> wire browser abort
    bufFrozenRelease image
    started id

let private cell volume name maximum =
    let mutable current =
        match volume with
        | None -> 0L
        | Some v ->
            match RootVolume.read v name with
            | None -> 0L
            | Some data ->
                if data.Length <> 8 then failwith "invalid persistent cell"
                let value = Rbt.Stdlib.BitConverter.ToInt64(data, 0)
                if value < 0L || value > maximum then failwith "invalid persistent value"
                value
    let report () =
        putS (if Option.isSome volume then "[ENV] durable " else "[ENV] private ")
        putS name; putS "="; putd (int current); nl ()
    report ()
    service "Cell/1" [|
        methodOf 2 "get" wordKind wordKind (fun _ -> Word current)
        methodOf 3 "set" wordKind wordKind (fun arg ->
            match arg with
            | Word n when n >= 0L && n <= maximum ->
                let saved =
                    match volume with
                    | None -> true
                    | Some v -> RootVolume.write v name (Array.init 8 (fun i -> byte (n >>> (8 * i))))
                if not saved then Error closed
                else
                    current <- n
                    report ()
                    Word n
            | _ -> Error badType)
    |]

let private library name image =
    Box.Scalar { Name = name; Image = image; Interface = "Scalar/1"; Method = "call" }

// The overlay delegates ordinary requests, but never gives its parent route
// to the child. Both registries lend their grants; CapRpc sends a fresh ref.
let private registry renderer baseAccent overrideImage =
    let parent = Box.registry [| library "rbt.renderer" renderer; library "accent" baseAccent |]
    match overrideImage with
    | None -> parent
    | Some image ->
        let replacement = Box.registry [| library "accent" image |]
        let route op arg =
            let target = match arg with Text "accent" -> replacement | _ -> parent
            invoke target op arg
        service "Modules/1" [|
            methodOf 2 "load" textKind moduleKind (route 2)
            methodOf 3 "open" textKind objectKind (route 3)
        |]

// These two methods sleep on the surface inside a dispatch, where serveScoped
// cannot see the lease. Wait for either first; the call then finds its input or
// an expired deadline.
let private leasedWidget (lease: RecvEndpoint) surface widget =
    let epoch = nowMs ()
    let live deadline =
        let ended = Wrap (EndpointReadable lease, fun _ -> ENDPOINT_CLOSED)
        syncUntil (Choose (ended, RawSurface.inputReady surface)) deadline <> ENDPOINT_CLOSED
    Capability (fun id arg ->
        let ready =
            match arg with
            | Word _ when id = 3 -> live deadlineNever
            | Word 0L when id = 7 -> live deadlineNever
            | Word due when id = 7 && due > 0L && due < (1L <<< 35) ->
                live (deadlineInMs (due * 1L<ms> - (nowMs () - epoch)))
            | _ -> true
        if ready then invoke widget id arg else Error closed)

let private provider (channel, (port, volume, renderer, accent, replacement, lease)) =
    bufCapStrict ()
    if not (boxTake renderer && boxTake accent && (match replacement with None -> true | Some b -> boxTake b)) then
        failwith "root module grant"
    let modules = registry renderer accent replacement
    let settings = cell volume "settings" 1L
    let storage = cell volume "count" 0x3FFFFFFFFFFFFFFFL
    match RawSurface.openClient port 320 144 with
    | None -> failwith "environment surface"
    | Some surface ->
        let title = if Option.isSome volume then "Dinah + Wisp / saved" else "F# + Wisp / private"
        let checkbox = ForeignApp.checkbox title surface
        let widget = match lease with Some held -> leasedWidget held surface checkbox | None -> checkbox
        let env = environment [| "modules"; "wisp"; "settings"; "storage" |] (fun name ->
            match name with
            | "modules" -> modules
            | "wisp" -> widget
            | "settings" -> settings
            | "storage" -> storage
            | _ -> Error denied)
        match lease with
        | Some held -> serveScoped held channel env
        | None -> serve channel env
        RawSurface.retire surface
    boxRelease renderer
    boxRelease accent
    Option.iter boxRelease replacement

// With a lease, closing its sending half ends the service even after the
// client route has moved on. The receiving half moves to the provider.
let private host port volume renderer accent replacement (lease: RecvEndpoint option) =
    spawn "app-environment" 0 (heapSize 2097152L<bytes>) 131072L<bytes>
        (fun child ->
            let bound = gpuBindPort port child
            let held = Option.map (fun rx -> endpointMoveRecv rx child false) lease
            if gpuPortAvailable bound && (match held with Some rx -> rx <> 0L<recvendpoint> | None -> true) &&
               boxShare renderer child && boxShare accent child &&
               (match replacement with None -> true | Some b -> boxShare b child) then
                Some (bound, volume, renderer, accent, replacement, held)
            else None)
        (fun child ->
            boxReclaim renderer child
            boxReclaim accent child
            Option.iter (fun b -> boxReclaim b child) replacement) provider |> required

let private environmentHeap () = heapSize 1048576L<bytes>
let private environmentStack = 131072L<bytes>
let private environmentRole () : Environment.Role = { Id = 17; Version = 1; Rights = 1 }
let private environmentNeeds () : Launch.Need[] =
    let environment : Launch.Need = { Role = environmentRole (); Optional = false }
    [| environment |]

// False if the environment was withdrawn before every denial was seen. Any other
// reply that is not a denial is a fault.
let private confined env : bool =
    let mutable connected = true
    for name in [| "filesystem"; "network"; "document" |] do
        if connected then
            match byName env "resolve" (Text name) with
            | Error code when code = denied -> ()
            | Error _ when EnvApp.withdrawn env -> connected <- false
            | _ -> failwith "managed process authority"
    connected

// Losing the whole environment is cancellation, reported as false. Any other
// failure throws, and an uncaught throw is a kernel panic.
let private runNative port : bool =
    let env = ManagedLaunch.remote port
    if confined env then
        gcCollect ()
        EnvApp.run env
        not (EnvApp.withdrawn env)
    else false

let private native (boot: ManagedLaunch.Boot<unit>) =
    bufCapStrict ()
    match ManagedLaunch.accept boot (environmentNeeds ()) with
    | None -> putS "[ENV] native refused\n"
    | Some grants ->
        let finished =
            match ManagedLaunch.port grants 0 with
            | Some port -> runNative port
            | None -> false
        ManagedLaunch.finish boot grants
        putS (if finished then "[ENV] native exit\n" else "[ENV] native withdrawn\n")

// The only call that names the child's entry; see ManagedLaunch.
let private startNative watch (image: unit) (scope: Launch.Root) : Launch.Instance option =
    Launch.schedule scope (fun () ->
        ManagedLaunch.start watch "env-app" (environmentHeap ()) environmentStack image scope native)

// One page short of the cost, the real launch path must refuse before it
// spawns anything, and must leave nothing charged.
let private refusesLowBudget () : bool =
    let pages = EnvManagedMemory.requiredPages (environmentHeap ()) environmentStack - 1
    let low : Launch.Budget = { Pages = pages; Threads = 1; Children = 0 }
    match Launch.root low [||] with
    | None -> false
    | Some scope ->
        let watch = ManagedLaunch.watch ()
        let started = startNative watch () scope
        let refused =
            started.IsNone && not (ManagedLaunch.spawned watch) && (Launch.available scope).Pages = pages
        Launch.revoke scope
        refused

// The composer keeps the lease. Moving the client route to the app moves its
// lifetime too, so closing our old tickets would no longer revoke anything.
let private launchNative watch managedHost (lease: SendEndpoint) : Launch.Instance option =
    match handoff managedHost with
    | Handoff client ->
        let withdraw () =
            endpointCloseSend lease |> ignore
            endpointCloseSend client.Send |> ignore
            endpointCloseRecv client.Receive |> ignore
        let port : Launch.Port =
            { Role = environmentRole (); Channel = WireIpc.pair<unit> client.Send client.Receive; Withdraw = withdraw }
        let pages = EnvManagedMemory.requiredPages (environmentHeap ()) environmentStack
        let total : Launch.Budget = { Pages = pages; Threads = 1; Children = 1 }
        let share : Launch.Budget = { Pages = pages; Threads = 1; Children = 0 }
        match Launch.root total [| port |] with
        | None ->
            withdraw ()
            None
        | Some composer ->
            let launcher : Launch.Launcher<unit> =
                { Isolation = 0
                  Start = (fun image scope -> startNative watch image scope) }
            let program : Launch.Program<unit> =
                { Image = (); Needs = environmentNeeds (); MinimumIsolation = 0 }
            let instance =
                match Launch.derive composer share [| environmentRole () |] with
                | Some scope -> Launch.launch launcher program scope
                | None -> None
            if instance.IsNone then Launch.revoke composer
            instance
    | _ -> None

let private read root name =
    match RootVolume.read root name with
    | Some bytes when bytes.Length > 0 -> bytes
    | _ -> failwith name

let private load root name =
    match Rbo.load (read root name) with Some image -> image | None -> failwith name

let private oldClient (channel, (image, lease: RecvEndpoint)) =
    if not (boxTake image) then failwith "old image grant"
    serveScoped lease channel (Box.export "Accent/1" "get" (Box.local image))
    boxRelease image

let private pair (gate, left, right) =
    let root = mount ()
    ManagedImage.exercise (read root)
    let renderer = load root "blend.rbo"
    let accent = load root "accent1.rbo"
    let durable = host left (Some (fork root)) renderer accent None None
    let elf = buffer (read root "dinah.elf")
    let program = bufFreeze (buffer (read root "environment.dnu"))
    if elf = 0 || program = noFrozenBuf then failwith "Dinah bootstrap"
    let dinah = ForeignApp.launch gate elf program durable
    let old, next =
        match RootVolume.read root "version" with
        | None -> 2, 3
        | Some b when b.Length = 1 && b.[0] = 2uy -> 2, 3
        | Some b when b.Length = 1 && b.[0] = 3uy -> 3, 2
        | _ -> failwith "module selection"
    let selected n = load root (if n = 2 then "accent2.rbo" else "accent3.rbo")
    let prior = selected old
    let struct (_, oldLease, oldHeld) = endpointCreate 4
    if oldLease = 0L<sendendpoint> then failwith "old client lease"
    // Worker hides its identity and stop closes the route, so keep the identity
    // from wiring: retirement must be seen while the route is still open.
    let oldIdentity = Array.create 1 0L<procidentity>
    let existing =
        let worker =
            spawn "old-client" 0 (heapSize 524288L<bytes>) 65536L<bytes>
                (fun child ->
                    oldIdentity.[0] <- child
                    let moved = endpointMoveRecv oldHeld child false
                    if moved <> 0L<recvendpoint> && boxShare prior child then Some (prior, moved) else None)
                (boxReclaim prior) oldClient
        if worker.IsNone then
            endpointCloseSend oldLease |> ignore
            endpointCloseRecv oldHeld |> ignore
            boxRelease prior
        required worker
    boxRelease prior
    let failOld (reason: string) : unit =
        endpointCloseSend oldLease |> ignore
        stop existing |> ignore
        failwith reason
    let callOld () =
        match byName (remote existing) "get" (Word 0L) with
        | Word value when value = int64 old -> ()
        | _ -> failOld "old binding changed"
    callOld ()
    let replacement = selected next
    if boxCall replacement 0L <> Some (int64 next) then failwith "bad replacement"
    if not (RootVolume.write root "version" [| byte next |]) then failwith "module publish"
    let struct (_, lease, held) = endpointCreate 4
    if lease = 0L<sendendpoint> then failwith "environment lease"
    let managedHost = host right None renderer accent (Some replacement) (Some held)
    if not (refusesLowBudget ()) then failwith "environment low budget"
    let watch = ManagedLaunch.watch ()
    let child =
        match launchNative watch managedHost lease with
        | Some instance -> instance
        | None -> failwith "environment spawn"
    callOld ()
    // Resolve the method first: once the service is gone, byName would fail in
    // lookup and never try the call itself.
    let oldGet = match lookup (remote existing) "get" with Some entry -> entry.Id | None -> -1
    if oldGet < 0 then failOld "old binding lookup"
    // The service is idle with its client route open, so only the lease can end it.
    endpointCloseSend oldLease |> ignore
    if not (waitRetired oldIdentity.[0] (deadlineInMs 2000L<ms>)) then failOld "old client lease retirement"
    match invoke (remote existing) oldGet (Word 0L) with
    | Error code when code = closed -> ()
    | _ -> failOld "old client served after withdrawal"
    stop existing |> ignore
    if boxRefs renderer < 3 then failwith "module lifetime"
    putS "[ENV] shared renderer; accent "; putd old; putS " -> "; putd next; nl ()
    if not (ManagedLaunch.awaitRetired watch child) then failwith "environment retirement"
    waitRetired dinah deadlineNever |> ignore
    let limit = deadlineInMs 2000L<ms>
    for image in [| renderer; accent; replacement |] do
        if not (waitBoxRefs image 1 limit) then failwith "retained module"
        boxRelease image
        if boxRefs image <> 0 then failwith "module unload"
    putS "[ENV] clients retired; modules unloaded\n"

let startPair gate left right =
    spawnWithEndpointWiring "root-composer" 0 (heapSize 4194304L<bytes>) 131072L<bytes>
        (fun child -> Some (gate, gpuMovePort left child, gpuMovePort right child)) pair |> started

// ============================================================================
// Batch 3 (A3): Capability services for BlockLease, VfsScope, read-only
// platform grants (fonts, trustAnchors), UTC clock, and hierarchical UserProcess
// domains for browser instances (durable profile/cache or RAM private mode).
// ============================================================================

let private blockErrorCode = function
    | BlockLease.Revoked -> denied
    | BlockLease.ReadOnly -> denied
    | BlockLease.OutOfBounds -> badType
    | BlockLease.QuotaExceeded -> exhausted
    | BlockLease.PoolFull -> exhausted
    | BlockLease.NotFound -> unknown
    | BlockLease.CorruptMetadata -> closed
    | BlockLease.IoError -> closed
    | BlockLease.InvalidArg -> badType

/// Expose a delegated BlockLease.SessionGrant over CapRpc ("BlockLease/1").
/// Callers receive logical block access only; the OwnerGrant stays in Home.
let blockLeaseService (session: BlockLease.SessionGrant) : CapRpc.Value =
    let readBlock arg =
        match arg with
        | Word idx when idx >= 0L && idx <= int64 System.Int32.MaxValue ->
            let tmp = Array.zeroCreate<byte> BlockLease.BlockSize
            match BlockLease.readBlock session (int idx) tmp 0 with
            | BlockLease.Ok () -> grant (buffer tmp)
            | BlockLease.Err e -> Error (blockErrorCode e)
        | _ -> Error badType
    let writeBlock arg =
        match arg with
        | Bytes b ->
            let n = bufFrozenLength b
            if n <> 4 + BlockLease.BlockSize then Error badType
            else
                match bufFrozenBytes b n with
                | None -> Error closed
                | Some payload ->
                    let idx =
                        (int payload.[0]) ||| (int payload.[1] <<< 8) |||
                        (int payload.[2] <<< 16) ||| (int payload.[3] <<< 24)
                    match BlockLease.writeBlock session idx payload 4 with
                    | BlockLease.Ok () -> Word (int64 BlockLease.BlockSize)
                    | BlockLease.Err e -> Error (blockErrorCode e)
        | _ -> Error badType
    let capacity _ =
        match BlockLease.capacity session with
        | BlockLease.Ok n -> Word (int64 n)
        | BlockLease.Err e -> Error (blockErrorCode e)
    let flush _ =
        match BlockLease.flush session with
        | BlockLease.Ok () -> Word 1L
        | BlockLease.Err e -> Error (blockErrorCode e)
    let grow arg =
        match arg with
        | Word newBlocks when newBlocks >= 0L && newBlocks <= int64 System.Int32.MaxValue ->
            match BlockLease.grow session (int newBlocks) with
            | BlockLease.Ok () -> Word newBlocks
            | BlockLease.Err e -> Error (blockErrorCode e)
        | _ -> Error badType
    let discard arg =
        match arg with
        | Word packed when packed >= 0L ->
            let startBlock = int (packed &&& 0xFFFFFFFFL)
            let count = int (packed >>> 32)
            match BlockLease.discard session startBlock count with
            | BlockLease.Ok () -> Word (int64 count)
            | BlockLease.Err e -> Error (blockErrorCode e)
        | _ -> Error badType
    service "BlockLease/1" [|
        methodOf 2 "capacity" wordKind wordKind capacity
        methodOf 3 "readBlock" wordKind bytesKind readBlock
        methodOf 4 "writeBlock" bytesKind wordKind writeBlock
        methodOf 5 "flush" wordKind wordKind flush
        methodOf 6 "grow" wordKind wordKind grow
        methodOf 7 "discard" wordKind wordKind discard
    |]

/// Expose a capability-scoped VfsScope.Grant over CapRpc ("VfsScope/1").
let vfsScopeService (scope: VfsScope.Grant) : CapRpc.Value =
    let mapErr = function
        | VfsScope.Revoked | VfsScope.Denied -> denied
        | VfsScope.NotFound -> unknown
        | VfsScope.QuotaExceeded | VfsScope.EntryLimitExceeded -> exhausted
        | VfsScope.InvalidPath | VfsScope.AlreadyExists
        | VfsScope.IsDirectory | VfsScope.NotDirectory
        | VfsScope.NotEmpty | VfsScope.BackendError
        | VfsScope.Unsupported | VfsScope.InvalidRange
        | VfsScope.Changed | VfsScope.Conflict -> badType
        | VfsScope.Uncertain | VfsScope.Closed -> closed
    let stat arg =
        match arg with
        | Text path ->
            match VfsScope.stat scope path with
            | VfsScope.Ok st -> Word st.Size
            | VfsScope.Err e -> Error (mapErr e)
        | _ -> Error badType
    let readFile arg =
        match arg with
        | Text path ->
            match VfsScope.read scope path with
            | VfsScope.Ok data -> grant (buffer data)
            | VfsScope.Err e -> Error (mapErr e)
        | _ -> Error badType
    let mkdir arg =
        match arg with
        | Text path ->
            match VfsScope.mkdir scope path with
            | VfsScope.Ok () -> Word 1L
            | VfsScope.Err e -> Error (mapErr e)
        | _ -> Error badType
    let deletePath arg =
        match arg with
        | Text path ->
            match VfsScope.delete scope path with
            | VfsScope.Ok () -> Word 1L
            | VfsScope.Err e -> Error (mapErr e)
        | _ -> Error badType
    service "VfsScope/1" [|
        methodOf 2 "stat" textKind wordKind stat
        methodOf 3 "read" textKind bytesKind readFile
        methodOf 4 "mkdir" textKind wordKind mkdir
        methodOf 5 "delete" textKind wordKind deletePath
    |]

/// Expose an immutable read-only byte grant (e.g. CA trust anchors, font pack).
let readOnlyBlobService (data: byte[]) : CapRpc.Value =
    let read _ = grant (buffer data)
    let size _ = Word (int64 data.Length)
    service "ReadOnlyBlob/1" [|
        methodOf 2 "read" wordKind bytesKind read
        methodOf 3 "size" wordKind wordKind size
    |]

/// Expose a read-only UTC clock grant ("Clock/1") for X.509 expiry and cookies.
let clockService (nowMsFn: unit -> int64) : CapRpc.Value =
    service "Clock/1" [|
        methodOf 2 "nowMs" wordKind wordKind (fun _ -> Word (nowMsFn ()))
    |]

/// Derive a per-instance ring-3 user process Domain from Home's root domain.
/// Browser instances get CanSpawn only (no nested derive, no handover), so
/// revoking the browser instance transitively kills every tab Document VM.
let browserUserProcessDomain (rootDomain: UserProcess.Domain) (memPages: int) (maxTabs: int) : Result<UserProcess.Domain, UserProcess.UserProcessError> =
    let rights : UserProcess.DomainRights =
        { CanDerive = false; CanSpawn = true; CanHandover = false }
    UserProcess.derive rootDomain memPages maxTabs rights

/// Per-instance browser capability bundle composed by Home.
/// Private instances pass None for durable owners and get ephemeral RAM leases.
type BrowserInstanceCaps =
    { UserProcessDomain: UserProcess.Domain
      ProfileSession: BlockLease.SessionGrant option
      CacheSession: BlockLease.SessionGrant option
      Env: CapRpc.Value
      Revoke: unit -> unit }

let provisionBrowserCaps
    (rootDomain: UserProcess.Domain)
    (userProcessPages: int)
    (maxTabs: int)
    (profileOwner: BlockLease.OwnerGrant option)
    (cacheOwner: BlockLease.OwnerGrant option)
    (downloadGrant: VfsScope.Grant option)
    (fontsPack: byte[])
    (trustAnchorsPem: byte[])
    (nowMsFn: unit -> int64)
    : BrowserInstanceCaps option =
    match browserUserProcessDomain rootDomain userProcessPages maxTabs with
    | Result.Error _ -> None
    | Result.Ok domain ->
        let profileSession =
            match profileOwner with
            | Some owner ->
                match BlockLease.delegateSession owner true with
                | BlockLease.Ok s -> Some s
                | BlockLease.Err _ -> None
            | None ->
                // Ephemeral RAM-backed block lease for private/scratch browser.
                match BlockLease.format (BlockLease.createRamBackend 256) 1 with
                | BlockLease.Ok pool ->
                    match BlockLease.createVolume pool 16 256 with
                    | BlockLease.Ok owner ->
                        match BlockLease.delegateSession owner true with
                        | BlockLease.Ok s -> Some s
                        | BlockLease.Err _ -> None
                    | BlockLease.Err _ -> None
                | BlockLease.Err _ -> None
        let cacheSession =
            match cacheOwner with
            | Some owner ->
                match BlockLease.delegateSession owner true with
                | BlockLease.Ok s -> Some s
                | BlockLease.Err _ -> None
            | None -> None
        let names = [| "profile"; "cache"; "download"; "fonts"; "trustAnchors"; "clock" |]
        let fontsSvc = readOnlyBlobService fontsPack
        let trustSvc = readOnlyBlobService trustAnchorsPem
        let clockSvc = clockService nowMsFn
        let profileSvc = match profileSession with Some s -> blockLeaseService s | None -> Error denied
        let cacheSvc = match cacheSession with Some s -> blockLeaseService s | None -> Error denied
        let dlSvc = match downloadGrant with Some g -> vfsScopeService g | None -> Error denied
        let env =
            environment names (function
                | "profile" -> profileSvc
                | "cache" -> cacheSvc
                | "download" -> dlSvc
                | "fonts" -> fontsSvc
                | "trustAnchors" -> trustSvc
                | "clock" -> clockSvc
                | _ -> Error denied)
        let revoke () =
            UserProcess.revokeDomain domain
            Option.iter (fun owner -> BlockLease.revokeSessions owner |> ignore) profileOwner
            Option.iter (fun owner -> BlockLease.revokeSessions owner |> ignore) cacheOwner
            Option.iter VfsScope.revoke downloadGrant
        Some { UserProcessDomain = domain
               ProfileSession = profileSession
               CacheSession = cacheSession
               Env = env
               Revoke = revoke }

// ============================================================================
// Batch 6 (O6-1): Capability services for Packages/1 (closure-scoped read-only
// package resolution) and PackageStoreAdmin/1 (installer-only GC & revoke).
// ============================================================================

let private packageErrorCode = function
    | Packages.Denied | Packages.Revoked | Packages.UntrustedForNative -> denied
    | Packages.NotFound -> unknown
    | Packages.QuotaExceeded -> exhausted
    | Packages.CorruptStore | Packages.Lease _ -> closed
    | Packages.AlreadyExists | Packages.InvalidName | Packages.InvalidAsset -> badType

/// Expose a read-only Packages.ClosureGrant over CapRpc ("Packages/1").
/// Callers may only resolve packages inside the granted closure; revoked or
/// out-of-closure requests strictly return Error denied.
let packagesClosureService (minter: RboMinter) (closure: Packages.ClosureGrant) : CapRpc.Value =
    let viewService (view: Packages.PackageView) : CapRpc.Value =
        let manifestSize _ =
            match Packages.manifest view with
            | Packages.Ok m ->
                let mutable total = 0L
                let mutable i = 0
                while i < m.Assets.Length do
                    total <- total + int64 m.Assets.[i].Size
                    i <- i + 1
                Word total
            | Packages.Err e -> Error (packageErrorCode e)
        let listCount _ =
            match Packages.listAssets view with
            | Packages.Ok assets -> Word (int64 assets.Length)
            | Packages.Err e -> Error (packageErrorCode e)
        let openAsset arg =
            match arg with
            | Text path ->
                match Packages.openAsset view path with
                | Packages.Ok data -> grant (buffer data)
                | Packages.Err e -> Error (packageErrorCode e)
            | _ -> Error badType
        let requireTrustedRbo arg =
            match arg with
            | Text path ->
                match Packages.requireTrustedRboHandle minter view path with
                | Packages.Ok rbo -> TrustedCode rbo
                | Packages.Err e -> Error (packageErrorCode e)
            | _ -> Error badType
        service "PackageView/1" [|
            methodOf 2 "manifestSize" wordKind wordKind manifestSize
            methodOf 3 "listCount" wordKind wordKind listCount
            methodOf 4 "openAsset" textKind bytesKind openAsset
            methodOf 5 "requireTrustedRbo" textKind trustedCodeKind requireTrustedRbo
        |]
    let resolve arg =
        match arg with
        | Text pkgName ->
            match Packages.resolve closure pkgName with
            | Packages.Ok view -> viewService view
            | Packages.Err e -> Error (packageErrorCode e)
        | _ -> Error badType
    service "Packages/1" [|
        methodOf 2 "resolve" textKind objectKind resolve
    |]

/// Expose installer-only package store administration ("PackageStoreAdmin/1").
/// NEVER pass this capability to normal apps.
let packageAdminService (store: Packages.PackageStore) : CapRpc.Value =
    let gcUnreferenced arg =
        match arg with
        | Word 0L ->
            match Packages.gcUnreferenced store with
            | Packages.Ok reclaimed -> Word (int64 reclaimed)
            | Packages.Err e -> Error (packageErrorCode e)
        | _ -> Error badType
    let revokeProfile arg =
        match arg with
        | Text profileId ->
            Packages.revokeProfileGrants store profileId
            Word 1L
        | _ -> Error badType
    service "PackageStoreAdmin/1" [|
        methodOf 2 "gcUnreferenced" wordKind wordKind gcUnreferenced
        methodOf 3 "revokeProfile" textKind wordKind revokeProfile
    |]

/// Wrap an existing CapRpc Environment/1 capability so "packages" resolves to
/// the granted read-only Packages/1 closure and all other names delegate cleanly.
let withPackagesGrant (minter: RboMinter) (env: CapRpc.Value) (closure: Packages.ClosureGrant) : CapRpc.Value =
    let pkgsSvc = packagesClosureService minter closure
    let mutable count = 0
    let mutable hasPackages = false
    let mutable scanning = true
    while scanning do
        match invoke env 2 (Word (int64 count)) with
        | Text name ->
            if name = "packages" then hasPackages <- true
            count <- count + 1
        | _ -> scanning <- false
    let total = if hasPackages then count else count + 1
    let names = Array.zeroCreate<string> total
    let mutable i = 0
    while i < count do
        match invoke env 2 (Word (int64 i)) with
        | Text name -> names.[i] <- name
        | _ -> names.[i] <- ""
        i <- i + 1
    if not hasPackages then
        names.[count] <- "packages"
    environment names (fun name ->
        if name = "packages" then pkgsSvc
        else invoke env 3 (Text name))
