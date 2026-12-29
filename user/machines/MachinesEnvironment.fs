module MachinesEnvironment

// The machine and the services it owns live here, not on a Machines/1 lane.
// The only durable names accepted from that lane are display names. All CAS
// roots, pin identities and data volumes derive from non-reused journal IDs.
open MachineProtocol

[<Literal>]
let private JournalPrefix = "/machines/rbt/"
[<Literal>]
let private DataPrefix = "/machines/rbt-data/"
[<Literal>]
let private DataBlocks = 1024
[<Literal>]
let private Changed = "This machine has changed. Refresh and try again."

let private digits (n: int64) =
    let mutable left = n
    let mutable s = ""
    while left > 0L do
        s <- string (char (48 + int (left % 10L))) + s
        left <- left / 10L
    if s = "" then "0" else s

let private validName (name: string) =
    let mutable ok = name.Length > 0 && name.Length <= 16
    for i = 0 to name.Length - 1 do
        let c = name.[i]
        if not ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                (c >= '0' && c <= '9') || c = '-' || c = '_') then ok <- false
    ok

type Storage = private { Name: string; Key: string; Owner: BlockLease.OwnerGrant }

let private storage name owner =
    { Name = name; Key = "rbt-" + digits (BlockLease.volumeId owner); Owner = owner }

let private session owner blocks =
    match BlockLease.delegateSession owner true with
    | BlockLease.Err _ -> None
    | BlockLease.Ok grant ->
        match BlockLease.capacity grant with
        | BlockLease.Ok n when n = blocks -> Some grant
        | _ -> None

let private removeVolume pool name =
    match BlockPool.uninstallVolume pool name with
    | BlockPool.Ok () | BlockPool.Err BlockPool.NotFound -> true
    | BlockPool.Err _ -> false

// Never use a stale selection to erase a volume which has reused the name.
let private current pool (s: Storage) =
    match BlockPool.openOwner pool (JournalPrefix + s.Name) with
    | BlockPool.Ok owner -> BlockLease.volumeId owner = BlockLease.volumeId s.Owner
    | BlockPool.Err _ -> false

let internal erase pool (s: Storage) =
    current pool s && removeVolume pool (DataPrefix + s.Key) && removeVolume pool (JournalPrefix + s.Name)

let internal provision pool name =
    if not (validName name) then Error "Use 1 to 16 letters, digits, dashes or underscores."
    else
        match BlockPool.provisionVolume pool (JournalPrefix + name) 2 2 with
        | BlockPool.Err _ -> Error "Choose an unused name and check available storage."
        | BlockPool.Ok owner ->
            let s = storage name owner
            match BlockPool.provisionVolume pool (DataPrefix + s.Key) DataBlocks DataBlocks with
            | BlockPool.Ok _ -> Ok s
            | BlockPool.Err _ ->
                removeVolume pool (JournalPrefix + name) |> ignore
                Error "Could not allocate private storage."

let internal discover pool =
    let found = ResizeArray<Storage>()
    let entries = BlockPool.listEntries pool
    for entry in entries do
        let n = JournalPrefix.Length
        if entry.Name.Length > n && entry.Name.Substring(0, n) = JournalPrefix then
            let name = entry.Name.Substring(n, entry.Name.Length - n)
            if validName name && entry.MaxBlocks = 2 then
                match BlockPool.openOwner pool entry.Name with
                | BlockPool.Ok owner -> found.Add(storage name owner)
                | BlockPool.Err _ -> ()
    found

// Open the data volume only. The journal is not in this address space.
let internal dataSession pool (s: Storage) =
    if not (current pool s) then None
    else
        match BlockPool.openOwner pool (DataPrefix + s.Key) with
        | BlockPool.Err _ -> None
        | BlockPool.Ok owner ->
            match session owner DataBlocks with
            | Some grant -> Some (struct (grant, fun () -> BlockLease.revokeSessions owner |> ignore))
            | None -> None

/// Managed runs the signed desktop as trusted code in a proc of the host kernel.
type Isolation = Userspace | FullKernel | Managed

let private mode isolation =
    match isolation with
    | Userspace -> "process"
    | FullKernel -> "VM"
    | Managed -> "desktop"

/// Why a launch must wait, or None. Each isolation has one budget, so at most one
/// run of each kind exists at a time. disk names the private disk to be used,
/// which has one user whatever its isolation. runs holds the machine and the
/// isolation of everything not yet retired. Disposable runs never share a disk.
let internal refusal (runs: struct (string * Isolation)[]) (disk: string option) isolation =
    let mutable reason: string option = None
    for i = 0 to runs.Length - 1 do
        let struct (owner, held) = runs.[i]
        match disk with
        | Some key when key = owner -> reason <- Some "Stop this machine first. Its private disk is in use."
        | _ -> ()
        if reason.IsNone && held = isolation then
            reason <- Some ("Stop the running RBT-OS " + mode held + " first.")
    reason

/// Whether a machine gets the optional Render/1 role: the root desktop holds a
/// render factory, the isolation is a nested desktop, and the signed generation
/// both supports and asks for exactly that contract. requested reads the generation
/// and is only called if the rest holds. Userspace never gets the role.
let internal grantsRender (available: bool) isolation (requested: unit -> bool) =
    available && (isolation = Managed || isolation = FullKernel) && requested ()

/// The host CPU of a guest's first vCPU, by hv_compose's rule: leave CPU 0 to the
/// VMM and devices only when all vCPUs can still run at once.
let internal guestCpu vcpus online = if vcpus < online then 1 else 0

/// Visit every run once, whatever happened to the others. visit may remove its
/// own run, and returns true if the set of event sources has changed.
let internal sweep (runs: ResizeArray<'T>) (visit: 'T -> bool) =
    let mutable changed = false
    for i = runs.Count - 1 downto 0 do
        if visit runs.[i] then changed <- true
    changed

/// The size of a machine's window on a desktop of this size, the same for both kinds
/// of nested desktop. The guest may still fall back to the legacy size.
let internal viewport width height isolation : struct (int * int) =
    if isolation = Userspace || width < 2048 || height < 720 then
        struct (ShellWire.ViewportWidth, ShellWire.ViewportHeight)
    else
        let w = min ShellWire.MaxViewportWidth (((width - 128) / 2) &&& ~~~15)
        if w = ShellWire.ViewportWidth then struct (w, ShellWire.ViewportHeight)
        else struct (w, min ShellWire.MaxViewportHeight ((height - 120) &&& ~~~7))

/// Where that window opens. A desktop that is wide enough shows the managed desktop
/// and the VM side by side.
let internal placement width height isolation =
    if isolation = Userspace || width < 2048 || height < 698 then struct (96, 64)
    else
        let struct (w, _) = viewport width height isolation
        let spare = width - 2 * w - 128
        if isolation = Managed then struct (32 + spare / 4, 90)
        else struct (w + 80 + int (3L * int64 spare / 4L), 90)

/// Complete within MachineWindows' 28-byte mark for every release and machine name.
let internal windowTitle isolation (label: string) =
    match isolation with
    | Userspace -> "RBT proc: " + label
    | FullKernel -> "RBT VM: " + label
    | Managed -> (if label.Length <= 15 then "RBT desktop: " else "Desktop: ") + label

let private action section label detail destructive fields invoke : Action =
    { Section = section; Label = label; Detail = detail; Destructive = destructive; Fields = fields; Invoke = invoke }

let private nameField : Field =
    { Key = "name"; Label = "Machine name"; Kind = Text; Value = ""; Choices = [||]; Min = 1; Max = 16 }

/// Every entry, since pins refer to them, and the actions of those now offered.
let internal launchActions pinned (offered: Isolation -> bool) (start: Isolation -> unit -> Result<string, string>) =
    let entries: Entry[] =
        [| { Id = "process"; Label = "Run userspace"; Detail = "Signed userspace under the host kernel."
             Pinnable = pinned; Open = start Userspace }
           { Id = "vm"; Label = "Run full OS"; Detail = "Boot this release's kernel in a hardware VM."
             Pinnable = pinned; Open = start FullKernel }
           { Id = "desktop"; Label = "Run desktop"; Detail = "Signed desktop in managed processes sharing the host kernel."
             Pinnable = pinned; Open = start Managed } |]
    let actions = ResizeArray<Action>()
    let offer isolation (e: Entry) =
        if offered isolation then
            actions.Add(action "Overview" e.Label e.Detail false [||] (fun _ -> e.Open ()))
    offer Userspace entries.[0]
    offer FullKernel entries.[1]
    offer Managed entries.[2]
    struct (entries, actions.ToArray ())

#if !HOST_TEST
open Units
open Base
open Ipc
open Proc

type private Machine =
    { Storage: Storage
      Journal: BlockLease.BlockBackend
      mutable Active: int64
      mutable Previous: int64
      mutable Revision: int64
      mutable HighWater: int64 }

type private Running =
    { Id: string
      Generation: int64
      Serial: int64
      Mode: Isolation
      Root: Launch.Root
      /// None for a managed desktop, whose own proc is the window's client.
      Window: WindowProvider.Server option
      Blocks: BlockProvider.Server
      Packages: GenerationRead.Server
      Step: (unit -> bool) option
      mutable ExitBy: Deadline option
      Release: unit -> unit }

type State =
    private
        { Store: Packages.PackageStore
          Pool: BlockPool.Catalog option
          Windows: SendEndpoint
          Gate: Ring3Gate
          Minter: RboMinter
          Width: int // of the root desktop
          Height: int
          /// The root desktop can serve render lanes. Only a hint, not an authority.
          Renders: bool
          Machines: ResizeArray<Machine>
          /// Every run not yet confirmed retired, at most one per isolation.
          Runs: ResizeArray<Running>
          mutable Serial: int64
          mutable Closed: bool }

let private refresh (m: Machine) =
    let struct (active, previous, revision, high) = PackageDeployment.machineIds m.Journal
    m.Active <- active
    m.Previous <- previous
    m.Revision <- revision
    m.HighWater <- high

let private attach (s: Storage) =
    match session s.Owner 2 |> Option.bind BlockProvider.ofSession with
    | None -> None
    | Some journal ->
        let m = { Storage = s; Journal = journal; Active = 0L; Previous = 0L; Revision = 0L; HighWater = 0L }
        refresh m
        Some m

let private create store pool gate windows width height renders minter : State =
    let machines = ResizeArray<Machine>()
    match pool with
    | Some catalog ->
        for s in discover catalog do
            match attach s with
            | Some m -> machines.Add m
            | None -> putS "[RBT-MACHINE] cannot open private journal\n"
    | None -> ()
    { Store = store; Pool = pool; Gate = gate; Windows = windows; Minter = minter
      Width = width; Height = height; Renders = renders
      Machines = machines; Runs = ResizeArray<Running>(); Serial = 0L; Closed = false }

// The runs of one machine or release, oldest first.
let private running (state: State) id =
    let found = ResizeArray<Running>()
    for run in state.Runs do
        if run.Id = id then found.Add run
    found.ToArray ()

let private bySerial (state: State) serial =
    let mutable found: Running option = None
    for run in state.Runs do
        if run.Serial = serial then found <- Some run
    found

let private refused (state: State) (machine: Machine option) isolation =
    let runs = Array.init state.Runs.Count (fun i -> struct (state.Runs.[i].Id, state.Runs.[i].Mode))
    refusal runs (Option.map (fun (m: Machine) -> m.Storage.Key) machine) isolation

// One budget for each isolation. Do not admit another such launch until the
// kernel, process or desktop and every delegated CPU context have actually
// retired. Its disk and generation are released then, and no other run's.
let private retire (state: State) (run: Running) =
    Launch.revoke run.Root
    if not (Launch.quiesce run.Root) then false
    else
        if (bySerial state run.Serial).IsSome then
            for i = state.Runs.Count - 1 downto 0 do
                if state.Runs.[i].Serial = run.Serial then state.Runs.RemoveAt i
            run.Release ()
            putS "[RBT-MACHINE] retired\n"
        true

let private stop (state: State) serial =
    match bySerial state serial with
    | Some run ->
        if retire state run then Ok "Stopped."
        else Ok "Stopping. Resources remain reserved until the machine exits."
    | None -> Error Changed

// A VMM or desktop proc acknowledges cancellation asynchronously. Preview
// operations must finish draining before they may promote, roll back or restart.
// On timeout keep each revoked root, generation and disk charged to its run.
let private drain (state: State) (runs: Running[]) =
    // Ask them all first, so that they end together within the one limit.
    for run in runs do Launch.revoke run.Root
    let settled () =
        let mutable ok = true
        for run in runs do
            if not (retire state run) then ok <- false
        ok
    let until = deadlineInMs 2000L<ms>
    let mutable doneStopping = settled ()
    while not doneStopping && not (deadlinePassed until) do
        delayUs 1000
        doneStopping <- settled ()
    if not doneStopping then putS "[RBT-MACHINE] retirement not confirmed\n"
    doneStopping

let private cancel (state: State) = drain state (running state "preview")

let private shutdown (state: State) =
    state.Closed <- true
    drain state (state.Runs.ToArray ()) |> ignore

let private windowOpen (run: Running) =
    match run.Window with
    | Some window -> not (WindowProvider.closed window)
    | None -> true // a managed desktop's proc ends when its window does

let private advance (run: Running) =
    match run.Step with
    | None -> false
    | Some step when windowOpen run -> step ()
    | Some _ when run.Mode = Userspace -> false
    | Some step ->
        // A native guest uses the disconnect to flush its private storage
        // and exit. Explicit stop/withdrawal never goes through this path.
        match run.ExitBy with
        | None ->
            run.ExitBy <- Some (deadlineInMs 1000L<ms>)
            step ()
        | Some limit -> not (deadlinePassed limit) && step ()

// True if the run's event sources must be collected again.
let private tick (state: State) (run: Running) =
    let openRoot = Launch.active run.Root
    if openRoot && advance run then false
    else
        // Rebuild once on revoke, so no closed endpoint remains in the source
        // set while a VMM or desktop is still draining.
        let retired = retire state run
        retired || openRoot

// The longest the owner may wait without a pending source. A process only executes
// inside its owner.
let private pause (state: State) =
    let mutable us = 10000
    for run in state.Runs do
        if Launch.active run.Root then us <- min us (if run.Mode = Userspace then 1000 else 8000)
    us

let private services (state: State) (events: ResizeArray<Event>) =
    if state.Runs.Count > 0 then
        for run in state.Runs do
            if Launch.active run.Root then
                Option.iter (fun window -> WindowProvider.addRequests window events) run.Window
                BlockProvider.addRequests run.Blocks events
                GenerationRead.addRequests run.Packages events
        // One tick for all runs, after every run's service sources, so replies and
        // new management requests take priority. It advances each run and waits
        // once: a tick per run would let the first always win.
        events.Add(Wrap(Always 0, fun _ ->
            if sweep state.Runs (tick state) then 1
            else
                // serveLoop's persistent sources are already armed on this proc, so
                // a guest present or reply ends this wait early. It consumes nothing:
                // the outer sourcesWait alternates its order, and drains the pending
                // bits within two turns. The limit still bounds guest progress and
                // sources without a bit.
                syncUntil PendingSources (deadlineInUs (int64 (pause state) * 1L<us>)) |> ignore
                0))

let private roles (ports: Launch.Port[]) = Array.map (fun (p: Launch.Port) -> p.Role) ports

let private delegated root budget (ports: Launch.Port[]) =
    let mutable ok = true
    for p in ports do
        if not (Launch.grant root p) then
            p.Withdraw ()
            ok <- false
    if ok then Launch.derive root budget (roles ports) else None

let private startProcess (state: State) root image ports =
    let domain: Launch.Budget = { Pages = 1024; Threads = 1; Children = 2 }
    let app: Launch.Budget = { Pages = 2048; Threads = 1; Children = 0 }
    match Launch.derive root domain [||] with
    | None -> None
    | Some scope ->
        match CpuDomain.offer state.Gate scope 1000000L image with
        | None -> None
        | Some cpu ->
            let all = Array.append ports [| CpuDomain.port cpu |]
            match delegated root app all with
            | None -> None
            | Some child ->
                match EnvProcess.startRouted state.Gate child image (roles all) noFrozenBuf (CpuDomain.resolve cpu) 1 with
                | None -> None
                | Some worker ->
                    Some (fun () ->
                        let live = EnvProcess.step worker
                        if live then CpuDomain.step cpu
                        live)

// Every service is required, except that a desktop can compose without rendering.
let private needsOf (ports: Launch.Port[]) : Launch.Need[] =
    Array.map (fun (p: Launch.Port) ->
        ({ Role = p.Role; Optional = (p.Role.Id = RenderGuest.role.Id) } : Launch.Need)) ports

let private withRender (ports: Launch.Port[]) (render: Launch.Port option) =
    match render with
    | Some port -> Array.append ports [| port |]
    | None -> ports

let private stepOf (worker: Launch.Instance option) =
    match worker with
    | None -> None
    | Some instance -> Some (fun () -> not (instance.Retired ()))

// The minter stays here. The desktop's proc gets its apps already sealed, and reads
// the compositor over its package connection against the ref admitted here.
let private desktop (state: State) root generation gpu width height (blocks: Launch.Port) (packages: Launch.Port)
                    (apps: GenerationLoader.App[]) (compositor: Packages.PackageRef) (render: Launch.Port option) =
    let budget: Launch.Budget =
        { Pages = GuestDesktop.managedPages width height; Threads = GuestDesktop.ManagedThreads; Children = 0 }
    let ports = withRender [| blocks; packages |] render
    match delegated root budget ports with
    | None -> None
    | Some child ->
        let items = GuestApps.sealAdmitted state.Minter generation apps
        try
            if items.Length = 0 then None
            else
                let image: GuestDesktop.ManagedImage =
                    { Display = gpu; Width = width; Height = height
                      Apps = items; Compositor = compositor
                      Storage = blocks.Channel; Generation = packages.Channel
                      Render = Option.map (fun (p: Launch.Port) -> p.Channel) render }
                let program: Launch.Program<_> = { Image = image; Needs = needsOf ports; MinimumIsolation = 0 }
                stepOf (Launch.launch (GuestDesktop.managedLauncher ()) program child)
        finally
            // The proc holds its own references, or was never started.
            GuestApps.release items

let private vm root generation width height ports (apps: GenerationLoader.App[]) (compositor: Packages.PackageRef) =
    let budget: Launch.Budget = { Pages = 278528; Threads = 1; Children = 0 }
    match delegated root budget ports with
    | None -> None
    | Some child ->
        let read = InstalledDeployment.readPayload generation
        match HvBoot.hvNativeRead read (InstalledDeployment.payloadLength generation) 1024 with
        | None -> None
        | Some boot ->
            let number = InstalledDeployment.generation generation
            let withCompositor input = HvBoot.hvNativeCompositor input number compositor.DigestHex
            let withCatalog input = HvBoot.hvNativeCatalog input number (GenerationLoader.catalogDigest apps)
            // Read only by signed guests from before the catalog.
            let withNotes input =
                match Array.tryFind (fun (app: GenerationLoader.App) -> app.Package.Name = "pkg-notes") apps with
                | Some notes -> HvBoot.hvNativeNotes input number notes.Package.DigestHex
                | None -> Some input
            let worker =
                match withCatalog boot |> Option.bind withNotes |> Option.bind withCompositor with
                | None -> None
                | Some sealedBoot ->
                    let sized = HvBoot.hvNativeViewport sealedBoot (ShellWire.encodeViewport width height)
                    let program: Launch.Program<_> = { Image = sized;Needs = needsOf ports; MinimumIsolation = 2 }
                    let cpu = guestCpu (HvBoot.hvConcurrentVcpus sized) rtOnlineCpus
                    Launch.launch (HvVmm.nativeLauncher cpu) program child
            HvBoot.hvReleaseBootMedia boot.Media
            stepOf worker

let private disk (state: State) machine =
    match machine, state.Pool with
    | Some m, Some pool -> dataSession pool m.Storage
    | Some _, None -> None
    | None, _ ->
        match BlockProvider.scratch DataBlocks with
        | Some grant when BlockProvider.initialize grant -> Some (struct (grant, ignore))
        | _ -> None

// render is the client half of a lane for this machine alone, from openMachineAt.
let private launch (state: State) id machine isolation generation gpu (render: Launch.Port option) =
    let number = InstalledDeployment.generation generation
    let struct (width, height) = viewport state.Width state.Height isolation
    let budget: Launch.Budget =
        match isolation with
        | FullKernel -> { Pages = 278528; Threads = 1; Children = 1 }
        | Userspace -> { Pages = 3072; Threads = 2; Children = 4 }
        | Managed -> { Pages = GuestDesktop.managedPages width height; Threads = GuestDesktop.ManagedThreads; Children = 1 }
    let mutable result = Error "The requested isolation or a required service is unavailable."
    let mutable retained = false
    let busy = refused state machine isolation
    if state.Closed || number <= 0L then result <- Error Changed
    elif busy.IsSome then result <- Error busy.Value
    elif isolation = Userspace && render.IsSome then () // no such grant for userspace
    else
        match disk state machine with
        | None -> result <- Error "Private storage is unavailable."
        | Some (struct (grant, releaseDisk)) ->
            // The process gets only its notes volume. A desktop mounts the disk.
            let blocks =
                if isolation = Userspace then BlockProvider.notes grant |> Option.bind BlockProvider.openPort
                else BlockProvider.openPort grant
            let packages = GenerationRead.openWithImages generation
            // A managed desktop is itself the client of its window.
            let window = if isolation = Managed then None else WindowProvider.openPort gpu
            match blocks, packages, Launch.root budget [||] with
            | Some b, Some (p, image, apps, compositor), Some root when window.IsSome || isolation = Managed ->
                let blockPort = BlockProvider.port b
                let packagePort = GenerationRead.port p
                let ports =
                    match window with
                    | Some w -> [| blockPort; packagePort; WindowProvider.port w |]
                    | None -> [| blockPort; packagePort |]
                let started =
                    match isolation, compositor with
                    | Userspace, _ -> startProcess state root image ports
                    | FullKernel, Some c when apps.Length > 0 ->
                        vm root generation width height (withRender ports render) apps c
                    | Managed, Some c when apps.Length > 0 ->
                        desktop state root generation gpu width height blockPort packagePort apps c render
                    | _ -> None
                let track step =
                    state.Serial <- state.Serial + 1L
                    let run: Running =
                        { Id = id; Generation = number; Serial = state.Serial; Mode = isolation
                          Root = root; Window = window; Blocks = b; Packages = p; Step = step; ExitBy = None
                          Release = fun () ->
                              releaseDisk ()
                              InstalledDeployment.closeGeneration generation }
                    state.Runs.Add run
                match started with
                | None ->
                    Launch.revoke root
                    // A concurrent withdrawal can fail a start after work
                    // was scheduled. Do not reuse its disk or budget yet.
                    if not (Launch.quiesce root) then
                        track None
                        retained <- true
                | Some _ ->
                    track started
                    retained <- true
                    putS "[RBT-MACHINE] started "; putS (mode isolation); putS " "; putS (digits number); nl ()
                    result <- Ok "Started RBT-OS."
            | _ -> ()
            if not retained then
                Option.iter WindowProvider.close window
                Option.iter (fun (server, _, _, _) -> GenerationRead.close server) packages
                Option.iter BlockProvider.close blocks
                releaseDisk ()
    if not retained then InstalledDeployment.closeGeneration generation
    // The launch root owns the lane only once it has been granted there. Revoke it
    // after any failure, including one before that; repeating this is harmless.
    match result with
    | Error _ -> Option.iter (fun (port: Launch.Port) -> port.Withdraw ()) render
    | Ok _ -> ()
    result

/// For any caller with a window port alone. A preview has no render role.
let launchPreview state generation gpu = launch state "preview" None FullKernel generation gpu None

// The isolation alone decides the window's authority. Managed and FullKernel run a
// signed desktop, whose compositor is the client. Userspace is an ordinary application,
// and gets neither a desktop's window nor a render lane.
let private withWindow (state: State) isolation title render generation start =
    let handed = [| false |]
    let struct (x, y) = placement state.Width state.Height isolation
    let struct (width, height) = viewport state.Width state.Height isolation
    let opened (gpu: GpuPort) (port: Launch.Port option) : Result<string, string> =
        handed.[0] <- true
        start generation gpu port
    let result =
        match isolation with
        | Userspace -> MachineWindows.openWindowAt state.Windows title x y width height (fun gpu -> opened gpu None)
        | FullKernel | Managed -> MachineWindows.openMachineAt state.Windows title x y width height render opened
    if not handed.[0] then InstalledDeployment.closeGeneration generation
    result

let openPreview environments generation =
    match environments with
    | Some state ->
        withWindow state FullKernel "RBT-OS preview" false generation (fun g gpu _ -> launchPreview state g gpu)
    | None ->
        InstalledDeployment.closeGeneration generation
        Error "No RBT-OS launch grant."

let previewActive (environments: State option) () =
    match environments with
    | Some state -> (running state "preview").Length > 0
    | None -> false

let cancelPreview environments () =
    match environments with
    | Some state -> cancel state
    | None -> true

[<Literal>]
let private Token = 0x6000000000000000L

let bindLifetime environments server =
    Option.iter (fun state -> MachineServer.onRevoke server Token (fun () -> shutdown state)) environments
let addRequests environments events = Option.iter (fun state -> services state events) environments

// Capture the exact release number in every offered operation. Reopening the
// selector must still yield that signed generation, never its successor.
type private Release =
    { Id: string
      Label: string
      Number: int64
      Open: unit -> InstalledDeployment.OsGeneration option }

let private releases (state: State) =
    let struct (running, previous, candidate) = PackageDeployment.generationIds ()
    let rows = ResizeArray<Release>()
    let add id label n acquire =
        if n > 0L then
            rows.Add { Id = id; Label = label; Number = n; Open = fun () -> acquire state.Store }
    add "previous" "Previous OS" previous PackageDeployment.previousGeneration
    add "candidate" "Retained preview" candidate PackageDeployment.candidateGeneration
    add "current" "Current OS" running PackageDeployment.runningGeneration
    rows

let private acquire (release: Release) =
    match release.Open () with
    | Some g when InstalledDeployment.generation g = release.Number -> Some g
    | Some g ->
        InstalledDeployment.closeGeneration g
        None
    | None -> None

let private useRelease (state: State) release action =
    if state.Closed then Error Changed
    else
        match acquire release with
        | None -> Error "This signed generation is unavailable. Refresh and try again."
        | Some g ->
            let result = action g
            InstalledDeployment.closeGeneration g
            result

let private drop (state: State) pool (m: Machine) =
    current pool m.Storage &&
    PackageDeployment.deleteMachine state.Store m.Storage.Key m.Journal &&
    erase pool m.Storage

let private makePrivate (state: State) release name =
    match state.Pool with
    | None -> Error "Persistent machine storage is unavailable."
    | Some pool ->
        useRelease state release (fun g ->
            match provision pool name with
            | Error e -> Error e
            | Ok s ->
                match attach s with
                | None ->
                    erase pool s |> ignore
                    Error "Could not initialize the machine's history."
                | Some m ->
                    let ready =
                        match dataSession pool s with
                        | None -> false
                        | Some (struct (data, revoke)) ->
                            let ok = BlockProvider.initialize data
                            revoke ()
                            ok
                    let created = ready && PackageDeployment.createMachine state.Store s.Key m.Journal g
                    refresh m
                    if created && m.Active = release.Number && m.Revision > 0L then
                        state.Machines.Add m
                        Ok ("Created " + name + ". Open Applications to pin a launcher.")
                    else
                        if not (drop state pool m) then
                            refresh m
                            state.Machines.Add m
                        Error "Could not retain this release and its private storage.")

let private owned (state: State) (m: Machine) revision =
    not state.Closed && m.Revision = revision &&
    (match state.Pool with
     | Some pool -> current pool m.Storage
     | None -> false)

let private editable state (m: Machine) revision =
    owned state m revision && (running state m.Storage.Key).Length = 0

let private editHistory state (m: Machine) revision change =
    if not (editable state m revision) then Error Changed
    else
        let ok = change ()
        refresh m
        if ok then Ok "Machine history changed. Private files were kept."
        else Error "Could not change this machine's OS generation."

let private delete state (m: Machine) revision =
    match state.Pool with
    | Some pool when editable state m revision ->
        if not (drop state pool m) then
            refresh m
            Error "Deletion incomplete. Retry before using this name."
        else
            for i = state.Machines.Count - 1 downto 0 do
                if state.Machines.[i].Storage.Key = m.Storage.Key then state.Machines.RemoveAt i
            Ok "Deleted the private machine."
    | _ -> Error Changed

let private historyActions state (m: Machine) (available: ResizeArray<Release>) =
    let actions = ResizeArray<Action>()
    let revision = m.Revision
    if m.Active > 0L then
        for release in available do
            if release.Number > m.HighWater then
                let title = "Use " + release.Label + " " + digits release.Number
                actions.Add(action "History" title "Change only this machine's OS. Its launch pins will expire." true [||] (fun _ ->
                    useRelease state release (fun g ->
                        editHistory state m revision (fun () ->
                            PackageDeployment.updateMachine state.Store m.Storage.Key m.Journal g))))
        if m.Previous > 0L then
            actions.Add(action "History" ("Roll back to " + digits m.Previous)
                "Keep private data and roll back only this machine. Its launch pins will expire." true [||] (fun _ ->
                    editHistory state m revision (fun () ->
                        PackageDeployment.rollbackMachine state.Store m.Storage.Key m.Journal)))
    actions.Add(action "Storage" "Delete" "Remove this machine, its private disk and history." true [||]
        (fun _ -> delete state m revision))
    actions.ToArray ()

// One for each run, by serial, so none can stop a successor.
let private stopActions state (runs: Running[]) =
    Array.map (fun (run: Running) ->
        let label = if runs.Length = 1 then "Stop" else "Stop " + mode run.Mode
        action "Overview" label "Revoke the window, disk, packages and execution budget." false [||]
            (fun _ -> stop state run.Serial)) runs

// The state of a machine with at least one run.
let private activity (runs: Running[]) =
    let mutable text = ""
    for run in runs do
        if Launch.active run.Root then
            text <- text + (if text = "" then "Running " else ", ") + mode run.Mode + " " + digits run.Generation
    if text = "" then "Stopping" else text

let private row state (release: Release) machine revision extra : Instance =
    let active = running state release.Id
    let start isolation () =
        let live =
            match machine with
            | Some m -> owned state m revision
            | None -> not state.Closed
        let busy = refused state machine isolation
        if not live then Error Changed
        elif busy.IsSome then Error busy.Value
        else
            match acquire release with
            | None -> Error "The signed release is no longer available."
            | Some g ->
                let render = grantsRender state.Renders isolation (fun () -> GenerationLoader.requestsRender g)
                withWindow state isolation (windowTitle isolation release.Label) render g
                    (launch state release.Id machine isolation)
    // A stopped machine always offers every mode, in fixed places. A running one
    // offers, after Stop, only those that could start beside it.
    let offered isolation = active.Length = 0 || (refused state machine isolation).IsNone
    let struct (entries, actions) =
        if release.Number <= 0L then struct ([||], [||])
        else launchActions machine.IsSome offered start
    let text =
        if release.Number <= 0L then "History unavailable. No replacement will be opened."
        else
            let storage =
                if machine.IsSome then "Private disk and independent OS history."
                else "Temporary disk, erased on stop."
            "Generation " + digits release.Number + ". " + storage + " No host files, network or devices."
    { Id = release.Id; Label = release.Label
      Mode = if machine.IsSome then "Private" else "Disposable"
      Generation = max 1L revision
      Mark = "RBT"
      State =
        if active.Length > 0 then activity active
        elif release.Number > 0L then "Stopped"
        else "Unavailable"
      Detail = text
      Actions =
        if active.Length > 0 then Array.append (stopActions state active) actions
        else Array.append actions extra
      Entries = entries }

let private instances (state: State) =
    let rows = ResizeArray<Instance>()
    if not state.Closed then
        let available = releases state
        for m in state.Machines do
            let s = m.Storage
            let release =
                { Id = s.Key; Label = s.Name; Number = m.Active
                  Open = fun () -> PackageDeployment.openMachineGeneration state.Store s.Key m.Journal }
            rows.Add(row state release (Some m) m.Revision (historyActions state m available))
        for run in state.Runs do
            let mutable present = false
            for release in available do
                if release.Id = run.Id then present <- true
            for m in state.Machines do
                if m.Storage.Key = run.Id then present <- true
            // One row for all runs of a release that is no longer listed.
            let runs = running state run.Id
            if not present && runs.[0].Serial = run.Serial then
                rows.Add { Id = run.Id; Generation = run.Generation; Label = "RBT-OS preview"
                           Mode = "Disposable"; State = activity runs; Mark = "RBT"
                           Detail = "Generation " + digits run.Generation + ". Temporary disk, erased on stop."
                           Actions = stopActions state runs; Entries = [||] }
        for release in available do
            rows.Add(row state release None release.Number [||])
    rows.ToArray ()

let private actions (state: State) =
    let offers = ResizeArray<Action>()
    if not state.Closed && state.Pool.IsSome then
        for release in releases state do
            let label = "New private machine: " + release.Label + " " + digits release.Number
            offers.Add(action "RBT-OS" label "Retain this OS with its own private disk and history." false [| nameField |]
                (fun values -> makePrivate state release values.[0]))
    offers.ToArray ()

/// width and height are those of the root desktop. The minter seals the apps
/// of a managed desktop, and never leaves this proc. renders says that the root desktop
/// holds a render factory, which itself never comes here.
let register store pool gate windows width height renders minter delegateMachines =
    match store with
    | Some packages when PackageDeployment.requiresGeneration () ->
        let state = create packages pool gate windows width height renders minter
        let source: Provider =
            { Label = "RBT-OS"; Actions = fun () -> actions state
              Instances = fun () -> instances state }
        // MachinePins and the non-reused volume IDs live on the same pool.
        delegateMachines Token pool.IsSome source
        Some state
    | _ -> None
#endif
