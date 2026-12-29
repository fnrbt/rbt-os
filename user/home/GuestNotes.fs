module GuestApps

// Runs the signed generation's app catalog as native apps inside an RBT guest, and
// starts the generation's compositor.
//
// The package connection is only a source of bytes. What authorizes them is the
// launcher's commitment. In a VM that is the boot page, with a positive generation
// number, the digest of the compositor package and that of the app catalog, which
// pins every app by name, version and digest and covers its metadata and order. In
// a managed desktop it is what the launcher itself admitted from the signed
// generation. GenerationRead checks that received bytes hash to the digest of the
// returned ref; nothing is loaded unless that ref matches the commitment.
//
// Apps belongs to the proc that opened it and never leaves its heap. That proc
// serves addRequests in its event loop. An app's window receives only its own
// GpuPort, one ProfileStore/1 client for that app's volume and, if it is signed as
// a request and the desktop has one to give, a render delegation.

// ---- registration and windows -------------------------------------------------
//
// Generic over the window and process types, so that a host test can run it.

/// Windows of all apps together, which is what the launcher budgets for.
[<Literal>]
let MaxWindows = 3

[<Literal>]
let private Profile = "default"

/// A process that a program started. Its owner calls each callback at most once
/// after a revocation, and Retire once the process has retired.
type Started<'Pid> =
    { Pid: 'Pid
      /// Withdraw everything it was granted, so that it ends.
      Stop: unit -> unit
      /// Free what was held for it. This may follow Stop.
      Retire: unit -> unit }

/// Start borrows the window and has undone everything if it returns None.
type Program<'Window, 'Pid> =
    { App: SignedApps.App
      Start: AppRunner.LaunchRequest -> 'Window -> Started<'Pid> option }

type internal Live<'Pid> =
    { Instance: Started<'Pid>
      Release: unit -> unit }

type Launcher<'Window, 'Pid> =
    private
        { Registry: AppRunner.Registry<'Window, 'Pid>
          Runners: AppRunner.Runner<'Window, 'Pid>[]
          Retired: 'Pid -> bool
          Live: ResizeArray<Live<'Pid>>
          mutable Open: bool }

/// The signed package is the app's identity. The label is for display only, and
/// need not be a name that the registry accepts.
let internal manifest (app: SignedApps.App) : AppRunner.AppManifest =
    { AppId = app.Package.Name
      Name = app.Package.Name
      Requirement = AppRunner.NativeRequirement
      ArtifactRef = "sha256:" + app.Package.DigestHex
      PackageVersion = Some app.Package.Version
      DeclaredCaps = [||]
      OriginAllowlist = [||]
      MinimalChrome = false }

/// A runner that accepts exactly one package.
let internal runnerFor (live: ResizeArray<Live<'Pid>>) (program: Program<'Window, 'Pid>) : AppRunner.Runner<'Window, 'Pid> =
    let own = manifest program.App
    let check (asked: AppRunner.AppManifest) : AppRunner.ArResult<AppRunner.AppManifest> =
        if asked.AppId = own.AppId && asked.ArtifactRef = own.ArtifactRef then AppRunner.Ok asked
        else AppRunner.Err "runner is bound to another package"
    let start (request: AppRunner.LaunchRequest) (window: 'Window) : AppRunner.ArResult<'Pid> =
        match request.Profile.Mode with
        | AppRunner.Disposable -> AppRunner.Err "app has no disposable storage"
        | AppRunner.PrivatePersistent ->
            match program.Start request window with
            | None -> AppRunner.Err "app did not start"
            | Some started ->
                let item : Live<'Pid> = { Instance = started; Release = request.Release }
                live.Add item
                request.OnRevoke started.Stop
                AppRunner.Ok started.Pid
    AppRunner.createRunner AppRunner.NativeRequirement check start

/// Install an app with one durable profile: no capabilities and network off.
let internal register (registry: AppRunner.Registry<'Window, 'Pid>) (runner: AppRunner.Runner<'Window, 'Pid>)
                      (app: SignedApps.App) : AppRunner.ArResult<unit> =
    match AppRunner.registerApp registry runner (manifest app) with
    | AppRunner.Err e -> AppRunner.Err e
    | AppRunner.Ok _ ->
        match AppRunner.createProfileWithPolicy registry app.Package.Name Profile "Default" [||] "off" with
        | AppRunner.Ok _ -> AppRunner.Ok ()
        | AppRunner.Err e ->
            AppRunner.uninstallApp registry app.Package.Name |> ignore
            AppRunner.Err e

/// All programs, each bound to a runner of its own, or None. `retired` must stay
/// true once it is.
let createLauncher (retired: 'Pid -> bool) (programs: Program<'Window, 'Pid>[]) : Launcher<'Window, 'Pid> option =
    let registry : AppRunner.Registry<'Window, 'Pid> = AppRunner.createRegistry ()
    let live = ResizeArray<Live<'Pid>>()
    let runners = Array.map (fun (program: Program<'Window, 'Pid>) -> runnerFor live program) programs
    let mutable ok = programs.Length > 0
    for i = 0 to programs.Length - 1 do
        if ok then
            match register registry runners.[i] programs.[i].App with
            | AppRunner.Ok _ -> ()
            | AppRunner.Err _ -> ok <- false
    if ok then Some { Registry = registry; Runners = runners; Retired = retired; Live = live; Open = true }
    else
        for runner in runners do AppRunner.revokeRunner runner
        None

/// Free every instance that has retired.
let prune (launcher: Launcher<'Window, 'Pid>) : unit =
    let mutable i = launcher.Live.Count - 1
    while i >= 0 do
        let item = launcher.Live.[i]
        if launcher.Retired item.Instance.Pid then
            launcher.Live.RemoveAt i
            item.Release ()
            item.Instance.Retire ()
        i <- i - 1

/// Instances not yet retired.
let liveCount (launcher: Launcher<'Window, 'Pid>) : int =
    prune launcher
    launcher.Live.Count

/// Open one more window of the app `id`. The caller still closes `window` on Err.
let launchWindow (launcher: Launcher<'Window, 'Pid>) (id: string) (width: int) (height: int) (window: 'Window)
    : AppRunner.ArResult<'Pid> =
    if not launcher.Open then AppRunner.Err "apps are closed"
    elif liveCount launcher >= MaxWindows then AppRunner.Err "all app windows are in use"
    else AppRunner.launch launcher.Registry id Profile width height window

/// Stop every instance, then wait for each with `join`, which must not return
/// before it has retired. Idempotent.
let closeLauncher (launcher: Launcher<'Window, 'Pid>) (join: 'Pid -> unit) : unit =
    if launcher.Open then
        launcher.Open <- false
        for runner in launcher.Runners do AppRunner.revokeRunner runner
        for item in launcher.Live do join item.Instance.Pid
        prune launcher

/// A writable session on the app's own volume, which all its windows share. It is
/// created only if the catalog has no such name; one of another size is refused,
/// never resized.
let openStore (catalog: BlockPool.Catalog) (id: string) : BlockLease.SessionGrant option =
    match AppStorage.openAppVolume catalog (AppStorage.defaultName id) with
    | BlockPool.Err _ -> None
    | BlockPool.Ok owner ->
        match BlockLease.delegateSession owner true with
        | BlockLease.Err _ -> None
        | BlockLease.Ok grant ->
            match BlockLease.capacity grant with
            | BlockLease.Ok blocks when blocks = AppStorage.AppVolumeBlocks -> Some grant
            | _ -> None

#if !HOST_TEST
open Units
open Base
open Page
open Ipc
open Proc

[<Literal>]
let private CompositorPackage = "rbt-compositor"
[<Literal>]
let private DigestBytes = 32
/// The volumes are never reset here, so their store generation is constant.
[<Literal>]
let private StoreGeneration = 1

let private refuse (name: string) (reason: string) : 'T option =
    putS "[GUEST-APPS] FAIL "
    putS name
    putS ": "
    putS reason
    putS "\n"
    None

let private say (event: string) (app: SignedApps.App) (detail: string) : unit =
    putS "[GUEST-DESKTOP] "
    putS event
    putS " "
    putS app.Label
    if detail <> "" then
        putS " "
        putS detail
    putS "\n"

// ---- authentication ---------------------------------------------------------

let private hexDigit (n: int) : char =
    if n < 10 then char (48 + n) else char (87 + n)

/// A boot page digest as lowercase hex. None if it is absent: not exactly 32
/// bytes, or all zero.
let private digestHex (digest: byte[]) : string option =
    if digest.Length <> DigestBytes then None
    else
        let chars = Array.zeroCreate<char> (DigestBytes * 2)
        let mutable any = 0
        for i = 0 to DigestBytes - 1 do
            let b = int digest.[i]
            any <- any ||| b
            chars.[i * 2] <- hexDigit (b >>> 4)
            chars.[i * 2 + 1] <- hexDigit (b &&& 0xF)
        if any = 0 then None else Some (System.String(chars))

/// The digest to which this VM's boot page commits, for a signed OS generation.
let private committed (name: string) (digest: byte[]) : string option =
    match digestHex digest with
    | Some hex when RtBoot.bootNativeGeneration () > 0L -> Some hex
    | _ -> refuse name "no commitment in the boot page"

let private samePackage (a: Packages.PackageRef) (b: Packages.PackageRef) : bool =
    a.Name = b.Name && a.Version = b.Version && a.DigestHex = b.DigestHex

// ---- compositor -------------------------------------------------------------

/// Receive the compositor and start it if `accepts` its ref. GenerationRead has
/// already checked the manifest, the image format, and that the ref and private
/// bytes hash to ref.DigestHex.
let private receiveDesktop (accepts: Packages.PackageRef -> bool) (packages: Wire.Transport) : CompositImage.Instance option =
    match GenerationRead.receiveCompositor packages with
    | None -> refuse CompositorPackage "no valid bundle received"
    | Some (package, bytes) ->
        if not (accepts package) then refuse CompositorPackage "bundle does not match the commitment"
        else
            // start owns the loaded image and releases it on failure.
            match CompositImage.loadBytes bytes |> Option.bind CompositImage.start with
            | None -> refuse CompositorPackage "cannot start"
            | desktop -> desktop

/// Fetch, authenticate and start the compositor with exactly the ref `expected`,
/// which must come from the trusted launcher, never from `packages`. Blocks on
/// `packages`, which is borrowed and not used afterwards. There is no fallback
/// desktop. The instance belongs to the calling proc, which must close it with
/// CompositImage.close. None leaves nothing allocated.
let openDesktopAs (expected: Packages.PackageRef) (packages: Wire.Transport) : CompositImage.Instance option =
    receiveDesktop (fun package -> samePackage package expected) packages

/// openDesktopAs with the commitment in this VM's boot page. A package digest
/// covers the name, version and contents.
let openDesktop (packages: Wire.Transport) : CompositImage.Instance option =
    match committed CompositorPackage (RtBoot.bootNativeCompositorDigest ()) with
    | None -> None
    | Some digest ->
        receiveDesktop (fun package -> package.Name = CompositorPackage && package.DigestHex = digest) packages

// ---- sealed bundles -----------------------------------------------------------

/// An admitted app and its sealed bundle. Whoever holds the array owns one
/// reference to each bundle.
type Sealed =
    { App: SignedApps.App
      Code: TrustedRbo }

/// Drop the caller's own references.
let release (items: Sealed[]) : unit =
    for item in items do rboRelease item.Code

/// Cancel shares which the child has not taken. Harmless if there are none.
let reclaim (items: Sealed[]) (child: ProcIdentity) : unit =
    for item in items do rboReclaim item.Code child

/// Offer every bundle to a child being wired, or none of them.
let share (items: Sealed[]) (child: ProcIdentity) : bool =
    let mutable count = 0
    while count < items.Length && rboShare items.[count].Code child do
        count <- count + 1
    if count = items.Length then true
    else
        for i = 0 to count - 1 do rboReclaim items.[i].Code child
        false

/// In the child: accept every shared bundle, or keep none of them.
let take (items: Sealed[]) : bool =
    let mutable count = 0
    while count < items.Length && rboTake items.[count].Code do
        count <- count + 1
    if count = items.Length then true
    else
        for i = 0 to count - 1 do rboRelease items.[i].Code
        false

// Every app or none: a partial set would not be the signed catalog.
let private sealAll (mint: SignedApps.App -> TrustedRbo option) (apps: SignedApps.App[]) : Sealed[] =
    let held = ResizeArray<Sealed>()
    let complete =
        // Hashing and storage can raise; that is a failure like any other.
        try
            let mutable ok = true
            let mutable i = 0
            while ok && i < apps.Length do
                match mint apps.[i] with
                | Some code ->
                    let item : Sealed = { App = apps.[i]; Code = code }
                    held.Add item
                | None -> ok <- false
                i <- i + 1
            ok
        with ex -> false
    let items = held.ToArray ()
    if complete then items
    else
        release items
        [||]

/// Seal the apps that GenerationLoader admitted from an open generation. Empty on
/// any failure. The caller releases the result.
let sealAdmitted (minter: RboMinter) (generation: InstalledDeployment.OsGeneration) (apps: SignedApps.App[]) : Sealed[] =
    sealAll
        (fun (app: SignedApps.App) ->
            match GenerationLoader.mintApp minter generation app.Package.Name with
            | Some (package, code) when samePackage package app.Package -> Some code
            | Some (_, code) ->
                rboRelease code
                refuse app.Package.Name "bundle does not match the catalog"
            | None -> refuse app.Package.Name "cannot seal")
        apps

/// In a VM: fetch the catalog to which the boot page commits, then each bundle that
/// it pins, and seal them. Blocks on `packages`, which is borrowed. Empty on any
/// failure. The caller releases the result.
let receive (minter: RboMinter) (packages: Wire.Transport) : Sealed[] =
    let catalog : SignedApps.App[] option =
        match committed SignedApps.packageName (RtBoot.bootNativeCatalogDigest ()) with
        | None -> None
        | Some digest ->
            match GenerationRead.appRefs packages with
            | None -> refuse SignedApps.packageName "no valid catalog received"
            | Some apps ->
                if GenerationLoader.catalogDigest apps = digest then Some apps
                else refuse SignedApps.packageName "catalog does not match the commitment"
    match catalog with
    | None -> [||]
    | Some apps ->
        sealAll
            (fun (app: SignedApps.App) ->
                match GenerationRead.receiveApp packages app.Package.Name with
                | Some (package, bytes) when samePackage package app.Package ->
                    match rboMintFromBytes minter bytes with
                    | None -> refuse app.Package.Name "cannot seal"
                    | code -> code
                | Some _ -> refuse app.Package.Name "bundle does not match the catalog"
                | None -> refuse app.Package.Name "no valid bundle received")
            apps

// ---- the provider -------------------------------------------------------------

type private Window =
    { Client: GpuPort
      /// The compositor's end. It closes this too; tickets are generation checked,
      /// so closing one again does nothing.
      mutable Server: GpuServerPort }

type private Provider =
    { Stores: ProfileServices.Server
      Scratch: KPtr
      Render: Wire.Channel<unit> option
      mutable Faces: (byte[] * byte[]) option
      mutable Mono: byte[] option
      /// The one outstanding delegation of Render.
      mutable Delegated: RenderGuest.Delegation option }

type Apps =
    private
        { Catalog: SignedApps.App[]
          Provider: Provider
          Launcher: Launcher<Window, ProcIdentity>
          mutable Closed: bool }

/// Forget lanes whose window has gone. Lanes only ever grow otherwise.
let private dropClosedLanes (server: ProfileServices.Server) : unit =
    let mutable i = server.Lanes.Count - 1
    while i >= 0 do
        if server.Lanes.[i].Closed then server.Lanes.RemoveAt i
        i <- i - 1

/// Undo every lane added since there were `count`.
let private dropLanesFrom (server: ProfileServices.Server) (count: int) : unit =
    while server.Lanes.Count > count do
        let last = server.Lanes.Count - 1
        ProfileServices.closeLane server.Lanes.[last]
        server.Lanes.RemoveAt last

let private delegateRender (provider: Provider) : RenderGuest.Delegation option =
    match provider.Render with
    | Some parent when provider.Delegated.IsNone ->
        provider.Delegated <- RenderGuest.delegatePort parent
        provider.Delegated
    | _ -> None

/// Idempotent. The parent channel is then free for the next delegation.
let private endRender (provider: Provider) (render: RenderGuest.Delegation option) : unit =
    match render with
    | Some delegation ->
        RenderGuest.retire delegation
        provider.Delegated <- None
    | None -> ()

/// Zero on failure, with the window, image and store client released.
let private spawn (provider: Provider) (item: Sealed) (grant: BlockLease.SessionGrant)
                  (render: RenderGuest.Delegation option) (window: Window) (width: int) (height: int) : ProcIdentity =
    match PkgAppHost.loadTrusted item.Code with
    | None -> 0L<procidentity>
    | Some image ->
        // Lanes of one app serialize their transactions; other apps do not wait.
        let store = ProfileServices.mintClient provider.Stores item.App.Package.Name StoreGeneration (Some grant) None None
        if not (ProfileServices.clientAvailable store) then
            ProfileServices.closeClient store
            PkgAppHost.release image
            0L<procidentity>
        else
            let mono = if item.App.Mono then provider.Mono else None
            // On failure this closes every port and releases the image.
            let id =
                PkgAppHost.start window.Client width height image item.App.Package store provider.Faces mono
                    (Option.map RenderGuest.port render)
            // The child was granted its own reference; this drops ours.
            if id <> 0L<procidentity> then PkgAppHost.release image
            id

let private start (provider: Provider) (item: Sealed) (grant: BlockLease.SessionGrant)
                  (request: AppRunner.LaunchRequest) (window: Window) : Started<ProcIdentity> option =
    let app = item.App
    let render = if app.Render then delegateRender provider else None
    if not (gpuPortAvailable window.Client) then
        endRender provider render
        refuse app.Package.Name "no window"
    elif app.Render && render.IsNone then refuse app.Package.Name "no render delegation"
    else
        let lanes = provider.Stores.Lanes.Count
        let id =
            try spawn provider item grant render window request.WinW request.WinH
            with ex -> 0L<procidentity>
        if id = 0L<procidentity> then
            dropLanesFrom provider.Stores lanes
            endRender provider render
            refuse app.Package.Name "cannot start"
        else
            let lane = provider.Stores.Lanes.[lanes]
            if render.IsSome then window.Server <- { window.Server with RenderApp = render }
            let withdraw () =
                ProfileServices.closeLane lane
                endRender provider render
            Some { Pid = id
                   Stop = (fun () ->
                       gpuCloseServerPort window.Server
                       withdraw ())
                   Retire = (fun () ->
                       withdraw ()
                       dropClosedLanes provider.Stores
                       // The budget covers only MaxWindows stacks and heaps.
                       procReapDead ()
                       say "closed" app "") }

// ---- API --------------------------------------------------------------------

/// Open the volume of every app and register them all. `items` is borrowed, and
/// must stay held until close returns; so is `render`, the desktop's own render
/// channel. None leaves nothing allocated, except that a newly created volume
/// stays in the catalog.
let openApps (items: Sealed[]) (catalog: BlockPool.Catalog) (render: Wire.Channel<unit> option) : Apps option =
    if items.Length = 0 then None
    else
        let grants = Array.map (fun (item: Sealed) -> openStore catalog item.App.Package.Name) items
        let scratch = pageAllocK ()
        if kIsNull scratch then refuse "apps" "no scratch page"
        elif Array.exists Option.isNone grants then
            pageFreeK scratch
            refuse "apps" "volume unavailable"
        else
            let provider : Provider =
                { Stores = ProfileServices.createServer (currentProcIdentity ()); Scratch = scratch; Render = render
                  Faces = None; Mono = None; Delegated = None }
            let programs =
                Array.mapi
                    (fun i (item: Sealed) ->
                        let grant = Option.get grants.[i]
                        let program : Program<Window, ProcIdentity> =
                            { App = item.App; Start = (fun request window -> start provider item grant request window) }
                        program)
                    items
            match createLauncher rtProcRetired programs with
            | None ->
                pageFreeK scratch
                refuse "apps" "registration rejected"
            | Some launcher ->
                Some { Catalog = Array.map (fun (item: Sealed) -> item.App) items
                       Provider = provider; Launcher = launcher; Closed = false }

/// The signed metadata, in display order.
let catalog (apps: Apps) : SignedApps.App[] = apps.Catalog

/// Windows not yet retired.
let live (apps: Apps) : int = liveCount apps.Launcher

/// Typefaces for later windows, copied into each one's proc: Inter regular and
/// semibold, or None for the embedded Noto, and a code face for apps signed Mono.
let setFaces (apps: Apps) (uiFaces: (byte[] * byte[]) option) (mono: byte[] option) : unit =
    apps.Provider.Faces <- uiFaces
    apps.Provider.Mono <- mono

/// Open a window of app `index` and return the compositor's end. None leaves
/// nothing behind. Rebuild the event list afterwards in either case.
let launch (apps: Apps) (index: int) (x: int) (y: int) (width: int) (height: int) : GpuServerPort option =
    let app = apps.Catalog.[index]
    let struct (client, server) = wireWindow app.Label x y true
    // The client half goes only to the trusted package host, which runs the input
    // method. The app's own code never sees a port, nor this right.
    let window : Window = { Client = client; Server = { server with CanPresentCandidates = true } }
    match launchWindow apps.Launcher app.Package.Name width height window with
    | AppRunner.Ok _ ->
        say "launched" app app.Package.Version
        Some window.Server
    | AppRunner.Err reason ->
        gpuClosePort client
        gpuCloseServerPort window.Server
        say "unavailable" app reason
        None

/// Add the storage, render and retirement events of all windows to the owner's
/// event loop. An event yields 1 when the list must be rebuilt, else 0.
let addRequests (apps: Apps) (events: ResizeArray<Event>) : unit =
    if not apps.Closed then
        ProfileServices.addRequests apps.Provider.Stores apps.Provider.Scratch events
        Option.iter (fun delegation -> RenderGuest.addRequests delegation events) apps.Provider.Delegated
        for item in apps.Launcher.Live do
            events.Add (Wrap (Retired item.Instance.Pid, fun _ ->
                prune apps.Launcher
                1))

/// Withdraw every window, storage lane and delegation, and wait until all apps have
/// retired. Withdrawing first ends any request that an app is still waiting for.
/// Idempotent. The volumes and their contents stay.
let close (apps: Apps) : unit =
    if not apps.Closed then
        apps.Closed <- true
        closeLauncher apps.Launcher (fun id -> waitRetired id deadlineNever |> ignore)
        ProfileServices.closeAll apps.Provider.Stores
        apps.Provider.Stores.Lanes.Clear ()
        pageFreeK apps.Provider.Scratch
#endif
