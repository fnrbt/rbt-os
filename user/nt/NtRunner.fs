module NtRunner

// Runs one installed NT application for AppRunner/1. A provider is bound to one
// manifest and one immutable artifact, and is owned by one process: call every
// function here, and every callback registered here, from that process only.
//
// A profile generation owns one private volume. A launch leases that volume
// exclusively and holds it until its worker has retired. Stopping is
// asynchronous, so a revoked launch keeps its lease until pump sees it retire.
// Its I/O ends at once, though: this process may be what serves that I/O, and
// must never wait for a worker which is itself waiting for a read.
//
// The lifecycle is generic over its operations. Only the binding at the end of
// the file names OS services; HOST_TEST omits just that.

[<Literal>]
let Requirement = "nt.pe"

[<Literal>]
let private NetPolicyOff = "off"

/// Execution mode for launched NT applications.
/// DirectInProcess (default) launches native Win64 apps as first-class RBT-OS
/// Ring-3 processes using the pure-F# in-process NT personality (`rbt_nt.dll` +
/// mapped 35-page `rbt_ring` capability lanes + direct `Rbt.Gpu.rbo`) with ZERO
/// `0x70` supervision traps. LegacyReactOsSupervised is an explicit cold fallback.
type LaunchMode =
    | DirectInProcess
    | LegacyReactOsSupervised

let defaultLaunchMode : LaunchMode = DirectInProcess

/// Explicit deny-by-default capability lane policy for DirectInProcess hosts.
[<NoEquality; NoComparison>]
type DirectPolicy =
    { Mode: LaunchMode
      AllowCapabilities: bool
      AllowNetworking: bool
      RingLaneCount: int }

let private legacyPolicy : DirectPolicy =
    { Mode = LegacyReactOsSupervised
      AllowCapabilities = false
      AllowNetworking = false
      RingLaneCount = 0 }

let directDesktopPolicy : DirectPolicy =
    { Mode = DirectInProcess
      AllowCapabilities = true
      AllowNetworking = true
      RingLaneCount = 7 }

/// Everything one launch may use. A new value is made for each launch.
[<NoEquality; NoComparison>]
type Execution<'Artifact, 'Window, 'Grant> =
    { Artifact: 'Artifact
      Window: 'Window
      Disk: 'Grant
      /// False permanently once this launch is revoked.
      IsCurrent: unit -> bool }

/// Operations report failure by value. A failed Launch must leave nothing running
/// and leaves the window to the caller.
[<NoEquality; NoComparison>]
type Operations<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid> =
    { /// The store for the profile generation, or disposable run, being launched.
      CreateStore: AppRunner.LaunchRequest -> 'Store option
      /// Lease the store to one launch, given that launch's own request.
      Attach: 'Store -> AppRunner.LaunchRequest -> 'Grant option
      /// Fail the lease's outstanding and later I/O without waiting. The lease
      /// itself stays until Detach. Called before Stop; must be idempotent.
      Interrupt: 'Store -> unit
      /// End the lease, interrupted or not. Never called under a live worker.
      Detach: 'Store -> unit
      /// This generation or run is over. Called once, never while attached.
      CloseStore: 'Store -> unit
      Launch: Execution<'Artifact, 'Window, 'Grant> -> 'App option
      Identity: 'App -> 'Pid
      /// False only once the worker can no longer use its grant.
      Alive: 'App -> bool
      /// Request a stop without waiting.
      Stop: 'App -> unit
      /// Bounded wait for retirement after Stop. True if retired.
      Join: 'App -> bool }

[<NoEquality; NoComparison>]
type private Volume<'Store, 'App> =
    { ProfileId: string
      Generation: int
      /// Labels and generations repeat across registries; the token does not.
      Token: AppRunner.ProfileToken
      Disposable: bool
      Store: 'Store
      mutable Current: Launch<'Store, 'App> option
      /// Has backed a successful launch, so later failures must not discard it.
      mutable Kept: bool
      /// No further launches; close once the current one has retired.
      mutable Ended: bool
      mutable Closed: bool }

and [<NoEquality; NoComparison>] private Launch<'Store, 'App> =
    { Volume: Volume<'Store, 'App>
      Request: AppRunner.LaunchRequest
      /// None before the worker starts and after it is reaped.
      mutable App: 'App option
      mutable Revoked: bool }

[<NoEquality; NoComparison>]
type private Core<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid> =
    { Ops: Operations<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>
      Policy: DirectPolicy
      Media: 'Artifact
      Bound: AppRunner.AppManifest
      Volumes: ResizeArray<Volume<'Store, 'App>>
      Launches: ResizeArray<Launch<'Store, 'App>>
      // Only pump removes list entries, and never inside another walk.
      mutable Walking: bool
      mutable Starting: bool
      mutable Closed: bool }

[<NoEquality; NoComparison>]
type Host<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid> =
    private
        { Core: Core<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>
          Runner: AppRunner.Runner<'Window, 'Pid> }

/// Installed media comes from outside the package store, so it has no version.
let manifest (appId: string) (label: string) : AppRunner.AppManifest =
    { AppId = appId
      Name = label
      Requirement = Requirement
      ArtifactRef = appId
      PackageVersion = None
      DeclaredCaps = [||]
      OriginAllowlist = [||]
      MinimalChrome = false }

// ============================================================================
// Retirement
// ============================================================================

let private settle (core: Core<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>) (volume: Volume<'Store, 'App>) : unit =
    if Option.isNone volume.Current && not volume.Closed && (volume.Ended || core.Closed) then
        volume.Ended <- true
        volume.Closed <- true
        core.Ops.CloseStore volume.Store

/// Ends the storage lease of a retired worker. Harmless to repeat.
let private reap (core: Core<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>) (launch: Launch<'Store, 'App>) : unit =
    let retired =
        match launch.App with
        | Some app -> not (core.Ops.Alive app)
        | None -> false
    // Alive may have re-entered and reaped this launch already.
    if retired && Option.isSome launch.App then
        let volume = launch.Volume
        launch.App <- None
        core.Ops.Detach volume.Store
        volume.Current <- None
        if volume.Disposable then volume.Ended <- true
        if not launch.Revoked then launch.Request.Release ()
        settle core volume

// I/O first: a worker blocked on a read could not act on the stop.
let private stopWorker (core: Core<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>) (volume: Volume<'Store, 'App>) (app: 'App) : unit =
    core.Ops.Interrupt volume.Store
    core.Ops.Stop app

// Captures its own launch, so a late call cannot reach a later one.
let private revokeLaunch (core: Core<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>) (launch: Launch<'Store, 'App>) : unit =
    if not launch.Revoked then
        launch.Revoked <- true
        match launch.App with
        | Some app -> stopWorker core launch.Volume app
        | None -> ()
    reap core launch

/// Stop at the owner's request instead of AppRunner's, so end the request here. That
/// drops its cleanups unrun: Interrupt and Detach do the same work.
let private stopLaunch (core: Core<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>) (launch: Launch<'Store, 'App>) : unit =
    if not launch.Revoked then
        launch.Revoked <- true
        match launch.App with
        | Some app -> stopWorker core launch.Volume app
        | None -> ()
        launch.Request.Release ()
    reap core launch

let private endVolume (core: Core<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>) (volume: Volume<'Store, 'App>) : unit =
    volume.Ended <- true
    match volume.Current with
    | Some launch -> revokeLaunch core launch
    | None -> ()
    settle core volume

let private pumpCore (core: Core<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>) : unit =
    if not core.Walking then
        core.Walking <- true
        let mutable i = core.Launches.Count - 1
        while i >= 0 do
            let launch = core.Launches.[i]
            reap core launch
            if Option.isNone launch.App then core.Launches.RemoveAt i
            i <- i - 1
        i <- core.Volumes.Count - 1
        while i >= 0 do
            let volume = core.Volumes.[i]
            settle core volume
            if volume.Closed then core.Volumes.RemoveAt i
            i <- i - 1
        core.Walking <- false

/// Stops and joins every worker of a closed core, then frees what has retired.
/// Reaps directly, so it is complete even when called from inside a pump.
let private drainCore (core: Core<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>) : unit =
    // Hold off removal so that no walk skips an entry.
    let walking = core.Walking
    core.Walking <- true
    // Stop them all before waiting for any.
    let mutable i = 0
    while i < core.Launches.Count do
        revokeLaunch core core.Launches.[i]
        i <- i + 1
    i <- 0
    while i < core.Launches.Count do
        let launch = core.Launches.[i]
        match launch.App with
        | Some app -> core.Ops.Join app |> ignore
        | None -> ()
        reap core launch
        i <- i + 1
    i <- 0
    while i < core.Volumes.Count do
        settle core core.Volumes.[i]
        i <- i + 1
    core.Walking <- walking
    pumpCore core

// ============================================================================
// Launch
// ============================================================================

let private accepts (bound: AppRunner.AppManifest) (app: AppRunner.AppManifest) : bool =
    app.AppId = bound.AppId
    && app.Name = bound.Name
    && app.Requirement = bound.Requirement
    && app.ArtifactRef = bound.ArtifactRef
    // Bound media is unversioned, so a request claiming a version is not for it.
    && Option.isNone bound.PackageVersion
    && Option.isNone app.PackageVersion
    && app.MinimalChrome = bound.MinimalChrome
    && app.DeclaredCaps.Length = 0
    && app.OriginAllowlist.Length = 0

let private validate (bound: AppRunner.AppManifest) (app: AppRunner.AppManifest) : AppRunner.ArResult<AppRunner.AppManifest> =
    if bound.AppId = "" || bound.ArtifactRef = "" || bound.Requirement <> Requirement then
        AppRunner.Err "invalid NT application binding"
    elif not (accepts bound app) then
        AppRunner.Err "manifest does not match the installed NT application"
    else AppRunner.Ok app

let private findVolume (core: Core<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>) (req: AppRunner.LaunchRequest) : Volume<'Store, 'App> option =
    let mutable found = None
    let mutable i = 0
    while Option.isNone found && i < core.Volumes.Count do
        let volume = core.Volumes.[i]
        if not volume.Ended && not volume.Disposable
           && volume.ProfileId = req.Profile.ProfileId
           && AppRunner.sameProfileToken volume.Token req.ProfileToken then
            found <- Some volume
        i <- i + 1
    found

let private createVolume
    (core: Core<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>)
    (req: AppRunner.LaunchRequest)
    (disposable: bool)
    : AppRunner.ArResult<Volume<'Store, 'App>> =
    match core.Ops.CreateStore req with
    | None -> AppRunner.Err "no storage for the application volume"
    | Some store ->
        let volume : Volume<'Store, 'App> =
            { ProfileId = req.Profile.ProfileId
              Generation = req.Profile.Generation
              Token = req.ProfileToken
              Disposable = disposable
              Store = store
              Current = None
              Kept = false
              Ended = false
              Closed = false }
        core.Volumes.Add volume
        // A disposable volume never outlives its launch, whose own revocation
        // covers a reset. A hook would only accumulate one entry per launch.
        if not disposable then req.OnProfileRevoke (fun () -> endVolume core volume)
        if volume.Ended then AppRunner.Err "profile was reset during launch"
        else AppRunner.Ok volume

let private acquireVolume
    (core: Core<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>)
    (req: AppRunner.LaunchRequest)
    : AppRunner.ArResult<Volume<'Store, 'App>> =
    match req.Profile.Mode with
    | AppRunner.Disposable -> createVolume core req true
    | AppRunner.PrivatePersistent ->
        match findVolume core req with
        | None -> createVolume core req false
        | Some volume when volume.Generation <> req.Profile.Generation ->
            AppRunner.Err "profile generation does not match its volume"
        | Some volume ->
            match volume.Current with
            | None -> AppRunner.Ok volume
            | Some launch when not launch.Revoked -> AppRunner.Err "profile is already running"
            | Some launch ->
                // Reconfiguring a profile stops its launch. Let that finish.
                match launch.App with
                | Some app -> core.Ops.Join app |> ignore
                | None -> ()
                reap core launch
                if Option.isSome volume.Current || volume.Ended then
                    AppRunner.Err "previous instance is still stopping"
                else AppRunner.Ok volume

let private runLaunch
    (core: Core<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>)
    (req: AppRunner.LaunchRequest)
    (window: 'Window)
    (volume: Volume<'Store, 'App>)
    : AppRunner.ArResult<'Pid> =
    let launch : Launch<'Store, 'App> =
        { Volume = volume; Request = req; App = None; Revoked = false }
    let isCurrent () =
        not launch.Revoked && not volume.Ended && not core.Closed && req.IsCurrent ()
    // Revocable before it holds anything.
    volume.Current <- Some launch
    req.OnRevoke (fun () -> revokeLaunch core launch)
    let mutable attached = false
    let started =
        try
            if not (isCurrent ()) then None
            else
                match core.Ops.Attach volume.Store req with
                | None -> None
                | Some grant ->
                    attached <- true
                    if not (isCurrent ()) then None
                    else
                        let execution : Execution<'Artifact, 'Window, 'Grant> =
                            { Artifact = core.Media
                              Window = window
                              Disk = grant
                              IsCurrent = isCurrent }
                        core.Ops.Launch execution
        with _ -> None
    match started with
    | None ->
        launch.Revoked <- true
        if attached then core.Ops.Detach volume.Store
        volume.Current <- None
        if not volume.Kept then volume.Ended <- true
        AppRunner.Err "NT application could not be started"
    | Some app ->
        launch.App <- Some app
        core.Launches.Add launch
        if isCurrent () then
            volume.Kept <- true
            AppRunner.Ok (core.Ops.Identity app)
        else
            // Revoked while starting, when there was no worker to stop yet.
            launch.Revoked <- true
            if not volume.Kept then volume.Ended <- true
            stopWorker core volume app
            AppRunner.Err "launch was revoked"

let private startCore
    (core: Core<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>)
    (req: AppRunner.LaunchRequest)
    (window: 'Window)
    : AppRunner.ArResult<'Pid> =
    if core.Closed then AppRunner.Err "NT application provider is closed"
    elif core.Starting || core.Walking then AppRunner.Err "NT application provider is busy"
    elif not (accepts core.Bound req.App) || req.Profile.AppId <> core.Bound.AppId then
        AppRunner.Err "launch does not match the installed NT application"
    elif not req.Profile.Active then AppRunner.Err "profile is inactive"
    // Legacy supervised mode cannot deliver capabilities or direct networking;
    // DirectInProcess mode delivers explicit capability `rbt_ring` lanes only
    // when permitted by `core.Policy`.
    elif not core.Policy.AllowCapabilities && req.Profile.GrantedCaps.Length <> 0 then
        AppRunner.Err "NT applications do not support capabilities"
    elif not core.Policy.AllowNetworking && req.Profile.NetPolicy <> NetPolicyOff then
        AppRunner.Err "NT applications do not support networking"
    else
        core.Starting <- true
        pumpCore core
        let result =
            try
                if not (req.IsCurrent ()) then AppRunner.Err "launch was revoked"
                else
                    match acquireVolume core req with
                    | AppRunner.Err e -> AppRunner.Err e
                    | AppRunner.Ok volume -> runLaunch core req window volume
            with _ -> AppRunner.Err "NT application launch failed"
        core.Starting <- false
        match result with
        // Closed from inside this launch, before the close could see its worker.
        | _ when core.Closed -> drainCore core
        // A worker that has already exited waits for the next pump: releasing the
        // request here would end it before AppRunner has the identity.
        | AppRunner.Ok _ -> ()
        | AppRunner.Err _ -> pumpCore core
        result

// ============================================================================
// Generic provider
// ============================================================================

let openHostWithPolicy
    (policy: DirectPolicy)
    (ops: Operations<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>)
    (artifact: 'Artifact)
    (app: AppRunner.AppManifest)
    : Host<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid> =
    let core : Core<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid> =
        { Ops = ops
          Policy = policy
          Media = artifact
          Bound = app
          Volumes = ResizeArray<Volume<'Store, 'App>>()
          Launches = ResizeArray<Launch<'Store, 'App>>()
          Walking = false
          Starting = false
          Closed = false }
    { Core = core
      Runner = AppRunner.createRunner Requirement (validate app) (startCore core) }

let openHost
    (ops: Operations<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>)
    (artifact: 'Artifact)
    (app: AppRunner.AppManifest)
    : Host<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid> =
    openHostWithPolicy legacyPolicy ops artifact app

/// Open a first-class DirectInProcess NT host with mapped 35-page `rbt_ring`
/// capability lanes (zero `0x70` supervision traps, zero `0x67`/`0x1006c` traps).
let openDirectHost
    (ops: Operations<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>)
    (artifact: 'Artifact)
    (app: AppRunner.AppManifest)
    : Host<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid> =
    openHostWithPolicy directDesktopPolicy ops artifact app

let hostLaunchMode (host: Host<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>) : LaunchMode =
    host.Core.Policy.Mode

let hostRunner (host: Host<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>) : AppRunner.Runner<'Window, 'Pid> =
    host.Runner

/// Reap retired workers and free the volumes they were holding.
let pumpHost (host: Host<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>) : unit =
    pumpCore host.Core

/// Visit each unreaped worker, including those still stopping.
let iterLive (visit: 'Pid -> unit) (host: Host<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>) : unit =
    let core = host.Core
    let mutable i = 0
    while i < core.Launches.Count do
        match core.Launches.[i].App with
        | Some app -> visit (core.Ops.Identity app)
        | None -> ()
        i <- i + 1

/// Running and stopping workers of one profile generation, private and disposable.
/// Pumps first, so retired workers are not counted unless called inside a pump.
let profileWorkers (host: Host<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>) (token: AppRunner.ProfileToken) : struct (int * int) =
    let core = host.Core
    pumpCore core
    let mutable running = 0
    let mutable stopping = 0
    let mutable i = 0
    while i < core.Launches.Count do
        let launch = core.Launches.[i]
        if Option.isSome launch.App && AppRunner.sameProfileToken launch.Volume.Token token then
            if launch.Revoked then stopping <- stopping + 1
            else running <- running + 1
        i <- i + 1
    struct (running, stopping)

/// Ask every worker of one profile generation to stop, without waiting. Ends its I/O
/// and its AppRunner lease at once. The storage lease lasts until a pump sees the
/// worker retire. A private profile keeps its volume and can launch again; a
/// disposable run's volume ends with its worker, as always. Repeating it is harmless.
let stopProfile (host: Host<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>) (token: AppRunner.ProfileToken) : unit =
    let core = host.Core
    // Hold off removal, as callbacks may pump. The next pump removes what has retired.
    let walking = core.Walking
    core.Walking <- true
    let mutable i = 0
    // By volume, to include a launch that is still starting.
    while i < core.Volumes.Count do
        let volume = core.Volumes.[i]
        if AppRunner.sameProfileToken volume.Token token then
            match volume.Current with
            | Some launch -> stopLaunch core launch
            | None -> ()
        i <- i + 1
    core.Walking <- walking

/// Permanent. Stops every worker, waits a bounded time for each and frees all
/// storage. A volume whose worker outlasts the wait stays attached; a later pump
/// or close frees it.
let closeHost (host: Host<'Artifact, 'Window, 'Store, 'Grant, 'App, 'Pid>) : unit =
    host.Core.Closed <- true
    AppRunner.revokeRunner host.Runner
    drainCore host.Core

// ============================================================================
// Optional grants
// ============================================================================

[<NoEquality; NoComparison>]
type private WiringScope =
    { Cleanups: ResizeArray<unit -> unit>
      mutable Open: bool
      mutable Used: bool }

/// Scope an optional wire to one private launch. The first result yields the grants
/// for a reserved child, calling wire at most once and only while the launch is
/// current. The second ends the scope: repeat it freely, but call it before the
/// launch's lease ends. Revocation ends the scope too.
///
/// wire gets a predicate that is false once the scope has ended, a way to register
/// cleanups, and the child its grants must already be moved to. Cleanups run once
/// each, in order, after the predicate turns false; at once if it already has. They
/// must not throw. No grants means the authority is unavailable, which ends the
/// scope but not the launch.
let prepareWiring
    (req: AppRunner.LaunchRequest)
    (wire: ((unit -> bool) -> ((unit -> unit) -> unit) -> 'Pid -> 'Grant[]) option)
    : ('Pid -> 'Grant[]) * (unit -> unit) =
    match wire, req.Profile.Mode with
    | Some connect, AppRunner.PrivatePersistent ->
        let scope : WiringScope =
            { Cleanups = ResizeArray<unit -> unit>(); Open = true; Used = false }
        let isLive () = scope.Open && req.IsCurrent ()
        let onClose (cleanup: unit -> unit) : unit =
            if scope.Open then scope.Cleanups.Add cleanup else cleanup ()
        let close () : unit =
            if scope.Open then
                // From here on nothing is added, so the walk is safe to re-enter.
                scope.Open <- false
                for i = 0 to scope.Cleanups.Count - 1 do
                    scope.Cleanups.[i] ()
                scope.Cleanups.Clear ()
        // Runs at once if the launch has already ended.
        req.OnRevoke close
        let grantsFor (child: 'Pid) : 'Grant[] =
            if scope.Used || not (isLive ()) then [||]
            else
                scope.Used <- true
                // The spawn that calls this cannot unwind, so a throw must end here.
                let grants = try connect isLive onClose child with _ -> [||]
                if grants.Length > 0 && isLive () then grants
                else
                    close ()
                    [||]
        grantsFor, close
    | _ -> (fun _ -> [||]), (fun () -> ())

#if !HOST_TEST
// ============================================================================
// OS binding
// ============================================================================

// Private files per profile or disposable run: 12 MiB of 4 KiB blocks. With their
// disks of 4225 blocks, the catalog's eight apps then fit in a new 256 MiB pool. This
// is only the size given to new volumes; clients learn it from the volume.
[<Literal>]
let private FileVolumeBlocks = 3072

[<Literal>]
let private FileBlockBytes = 4096

[<Literal>]
let private FileChunkBlocks = 32

/// Chooses additional grants for one private launch, as prepareWiring describes. It
/// runs in the provider's owner; the worker receives only the grants it returns.
type LaunchWire = (unit -> bool) -> ((unit -> unit) -> unit) -> ProcIdentity -> Usermode.UmLaunchGrant[]

/// What one launch gets: its disk, and a port to the private files. The file
/// volume itself stays in this process, and no worker or guest gets its blocks.
[<NoEquality; NoComparison>]
type LaunchGrant =
    { DiskGrant: HvDiskGrant
      FileGrant: NtFileWire.Grant
      /// Additional grants for the reserved worker. Call it after all other wiring.
      GrantsFor: ProcIdentity -> Usermode.UmLaunchGrant[]
      /// Called here once the worker exists. Until then, ending the lease deletes
      /// any durable volume that was provisioned for this launch.
      Commit: unit -> unit }

/// Where the launches of a bound profile get their storage.
[<NoEquality; NoComparison>]
type private ProfileStorage =
    /// The profile's own volumes, for private launches only.
    | ProfilePair of disk: NtProfile.Binding * files: NtProfile.Binding
    /// A branch leased anew for each launch, private or disposable, given the size of
    /// the disk in sectors. The callback checks the request's profile generation, and
    /// clones the branch for a disposable run.
    | MachineBranch of acquire: (AppRunner.LaunchRequest -> int64 -> Result<NtBranches.Lease, string>)

[<NoEquality; NoComparison>]
type private ProfileBinding =
    { BoundProfile: string
      Storage: ProfileStorage }

/// What a provider was created over, with the durable state later bound to it.
/// Bindings outlive every volume, so a reset or failed launch never closes one.
[<NoEquality; NoComparison>]
type Installation =
    private
        { Media: FrozenBuf
          Bindings: ResizeArray<ProfileBinding> }

[<NoEquality; NoComparison>]
type private DurableLease =
    { Service: HvDiskService
      FileService: NtFileWire.Service
      /// Ends the additional grants. Always called before EndStorage.
      CloseWiring: unit -> unit
      /// Ends the storage lease under both services, which are unbound first. Called
      /// once. Rolls back a profile pair whose launch was never committed. A branch
      /// lease lasts until the file service has retired as well: see BranchHold.
      EndStorage: unit -> unit
      /// False once unbound. The leases themselves last until the worker retires.
      mutable Serving: bool }

/// What still needs a branch lease, which is released once nothing does. A file service
/// unbound inside a file request retires only when that request ends, perhaps after the
/// runner has detached, and its clients need the lease until then.
[<NoEquality; NoComparison>]
type private BranchHold =
    { /// The file service, from when it is offered the lease until it retires.
      mutable FilesHold: bool
      /// The disk service and the worker, until the runner detaches.
      mutable RunnerHolds: bool
      mutable Released: bool }

[<NoEquality; NoComparison>]
type private DurableVolume =
    { Source: ProfileBinding
      mutable Lease: DurableLease option }

/// Sparse RAM for the files of one disposable run, in IPC buffers. The client
/// decides how much is written, and could otherwise exhaust the owner's fixed
/// heap, which is fatal. A failed buffer allocation only fails the write.
[<NoEquality; NoComparison>]
type private FileRam =
    { /// Buffer handles, zero until the first write to the chunk.
      Chunks: int[]
      mutable Live: bool }

[<NoEquality; NoComparison>]
type private VolatileVolume =
    { Disk: HvRamStore
      FileRam: FileRam
      /// The one attempt to format the files has been made.
      mutable Formatted: bool
      /// None unless attached and not interrupted.
      mutable FilePort: NtFileWire.Service option }

/// A disposable run's disk is served from RAM by its own worker process, and its
/// files from RAM by the provider's owner. The owner serves both for a private
/// profile, from its durable bindings, and for every launch of a machine profile.
[<NoEquality; NoComparison>]
type VolumeStore =
    private
    | VolatileStore of VolatileVolume
    | DurableStore of DurableVolume

type Provider = Host<Installation, GpuPort, VolumeStore, LaunchGrant, UmApplication, ProcIdentity>

let private createFileRam () : FileRam =
    { Chunks = Array.zeroCreate<int> (FileVolumeBlocks / FileChunkBlocks)
      Live = true }

/// Memory of a block, or null if its chunk was never written.
let private fileRamBlock (ram: FileRam) (block: int) : KPtr =
    let chunk = ram.Chunks.[block / FileChunkBlocks]
    let start = if chunk = 0 then kptrNull else bufAddrPtr chunk
    if kIsNull start then kptrNull
    else kAdd start ((block % FileChunkBlocks) * FileBlockBytes * 1<bytes>)

let private addFileChunk (ram: FileRam) (block: int) : bool =
    let bytes = FileChunkBlocks * FileBlockBytes
    let chunk = bufAllocTry bytes
    let start = if chunk = 0 then kptrNull else bufAddrPtr chunk
    if kIsNull start then
        if chunk <> 0 then bufRelease chunk
        false
    else
        kZero start (bytes * 1<bytes>)
        ram.Chunks.[block / FileChunkBlocks] <- chunk
        true

let private fileRamDevice (ram: FileRam) : BlockClient.Device =
    let check (block: int64) (data: byte[]) : BlockClient.BlockError option =
        if not ram.Live then Some BlockClient.Revoked
        elif isNull data || data.Length <> FileBlockBytes then Some BlockClient.InvalidArg
        elif block < 0L || block >= int64 FileVolumeBlocks then Some BlockClient.OutOfBounds
        else None
    { Capacity = int64 FileVolumeBlocks
      BlockSize = FileBlockBytes
      Writable = true
      IsLive = fun () -> ram.Live
      Read = fun block data ->
          match check block data with
          | Some error -> Error error
          | None ->
              let at = fileRamBlock ram (int block)
              if kIsNull at then
                  for i = 0 to data.Length - 1 do data.[i] <- 0uy
              else
                  for i = 0 to data.Length - 1 do data.[i] <- byte (kRd8 at (i * 1<bytes>))
              Ok ()
      Write = fun block data ->
          match check block data with
          | Some error -> Error error
          | None ->
              let number = int block
              if kIsNull (fileRamBlock ram number) && not (addFileChunk ram number) then
                  Error BlockClient.IoError
              else
                  kCopyArrayBytes (fileRamBlock ram number) data 0 data.Length
                  Ok ()
      Flush = fun () -> if ram.Live then Ok () else Error BlockClient.Revoked }

/// Revoke, then wipe and free. Later calls find the device already dead.
let private closeFileRam (ram: FileRam) : unit =
    if ram.Live then
        ram.Live <- false
        for i = 0 to ram.Chunks.Length - 1 do
            let chunk = ram.Chunks.[i]
            if chunk <> 0 then
                ram.Chunks.[i] <- 0
                let start = bufAddrPtr chunk
                if not (kIsNull start) then kZero start (FileChunkBlocks * FileBlockBytes * 1<bytes>)
                bufRelease chunk

let private findBinding (bindings: ResizeArray<ProfileBinding>) (profileId: string) : ProfileBinding option =
    let mutable found = None
    let mutable i = 0
    while Option.isNone found && i < bindings.Count do
        if bindings.[i].BoundProfile = profileId then found <- Some bindings.[i]
        i <- i + 1
    found

let private createStore (bindings: ResizeArray<ProfileBinding>) (req: AppRunner.LaunchRequest) : VolumeStore option =
    let binding = findBinding bindings req.Profile.ProfileId
    let isMachine =
        match binding with
        | Some source ->
            match source.Storage with
            | MachineBranch _ -> true
            | ProfilePair _ -> false
        | None -> false
    match req.Profile.Mode with
    // A disposable machine run needs a clone of its branch, never blank RAM.
    | AppRunner.Disposable when not isMachine ->
        let sectors = Usermode.umApplicationSectors
        match hvRamCreate sectors (int ((sectors + 7L) / 8L)) with
        | Some disk ->
            Some (VolatileStore { Disk = disk; FileRam = createFileRam (); Formatted = false; FilePort = None })
        | None -> None
    | _ ->
        // Never RAM instead: the user would lose what the profile promised to keep.
        match binding with
        | Some source -> Some (DurableStore { Source = source; Lease = None })
        | None ->
            putS "[NT] profile has no durable storage: "; putS req.Profile.ProfileId; nl ()
            None

let private interruptVolatile (volume: VolatileVolume) : unit =
    match volume.FilePort with
    | Some service ->
        volume.FilePort <- None
        NtFileWire.unbind service
    | None -> ()

let private detachVolatile (volume: VolatileVolume) : unit =
    interruptVolatile volume
    hvRamDetach volume.Disk

let private closeVolatile (volume: VolatileVolume) : unit =
    interruptVolatile volume
    closeFileRam volume.FileRam
    hvRamClose volume.Disk

let private attachVolatile (wallClock: int64) (volume: VolatileVolume) : LaunchGrant option =
    if Option.isSome volume.FilePort then None
    else
        match hvRamAttach volume.Disk with
        | None -> None
        | Some disk ->
            let fresh = not volume.Formatted
            volume.Formatted <- true
            match NtFileVolume.bind wallClock (fileRamDevice volume.FileRam) fresh with
            | None ->
                hvRamDetach volume.Disk
                None
            | Some (service, files) ->
                volume.FilePort <- Some service
                Some { DiskGrant = disk; FileGrant = files
                       GrantsFor = (fun _ -> [||]); Commit = fun () -> () }

/// Serve storage already leased to this launch. Takes over endStorage: failure here
/// calls it, after unbinding, and otherwise detachDurable does.
let private serveLeased
    (wire: LaunchWire option)
    (volume: DurableVolume)
    (req: AppRunner.LaunchRequest)
    (device: BlockClient.Device)
    (bindFiles: unit -> (NtFileWire.Service * NtFileWire.Grant) option)
    (endStorage: unit -> unit)
    (commit: unit -> unit)
    : LaunchGrant option =
    match hvDiskBind device with
    | None ->
        endStorage ()
        None
    | Some (service, disk) ->
        match bindFiles () with
        | None ->
            putS "[NT] cannot mount private files: "; putS req.Profile.ProfileId; nl ()
            hvDiskUnbind service
            endStorage ()
            None
        | Some (fileService, files) ->
            let (grantsFor, closeWiring) = prepareWiring req wire
            volume.Lease <-
                Some { Service = service; FileService = fileService
                       CloseWiring = closeWiring
                       EndStorage = endStorage; Serving = true }
            Some { DiskGrant = disk; FileGrant = files
                   GrantsFor = grantsFor; Commit = commit }

let private attachDurable
    (wallClock: int64)
    (wire: LaunchWire option)
    (volume: DurableVolume)
    (req: AppRunner.LaunchRequest)
    : LaunchGrant option =
    if Option.isSome volume.Lease then None
    else
        match volume.Source.Storage with
        | ProfilePair (diskBinding, filesBinding) ->
            // Only the launch that provisioned the files may format them. If it then
            // fails, here or before its worker exists, ending the pair deletes what it
            // provisioned, so that the next launch can start afresh.
            match NtProfile.attachPair diskBinding filesBinding req with
            | None -> None
            | Some pair ->
                serveLeased wire volume req pair.Disk
                    (fun () -> NtFileVolume.bind wallClock pair.Files pair.Fresh)
                    pair.EndLease pair.Commit
        | MachineBranch acquire ->
            match acquire req Usermode.umApplicationSectors with
            | Error reason ->
                putS "[NT] cannot lease machine branch: "; putS req.Profile.ProfileId
                putS ": "; putS reason; nl ()
                None
            | Ok lease ->
                let hold : BranchHold = { FilesHold = false; RunnerHolds = true; Released = false }
                let releaseUnheld () : unit =
                    if not hold.FilesHold && not hold.RunnerHolds && not hold.Released then
                        hold.Released <- true
                        lease.Release ()
                let filesRetired () : unit =
                    hold.FilesHold <- false
                    releaseUnheld ()
                let runnerDetached () : unit =
                    hold.RunnerHolds <- false
                    releaseUnheld ()
                let bindFiles () : (NtFileWire.Service * NtFileWire.Grant) option =
                    // Set first: bindMachine calls filesRetired even if it fails. If the
                    // disk cannot be bound this never runs, and only the runner holds.
                    hold.FilesHold <- true
                    NtFileVolume.bindMachine wallClock lease.Volume req.App.AppId lease.Live filesRetired
                // No wire: a machine gets its disk and files, whatever its profile.
                serveLeased None volume req lease.Disk bindFiles runnerDetached (fun () -> ())

let private interruptDurable (volume: DurableVolume) : unit =
    match volume.Lease with
    | Some lease when lease.Serving ->
        lease.Serving <- false
        lease.CloseWiring ()
        hvDiskUnbind lease.Service
        NtFileWire.unbind lease.FileService
    | _ -> ()

let private detachDurable (volume: DurableVolume) : unit =
    interruptDurable volume
    match volume.Lease with
    | Some lease ->
        volume.Lease <- None
        lease.EndStorage ()
    | None -> ()

let private osOperations
    (gate: Ring3Gate)
    (wallClock: int64)
    (wireFor: AppRunner.LaunchRequest -> LaunchWire option)
    (bindings: ResizeArray<ProfileBinding>)
    : Operations<Installation, GpuPort, VolumeStore, LaunchGrant, UmApplication, ProcIdentity> =
    { CreateStore = fun req -> createStore bindings req
      Attach = fun store req ->
          match store with
          | VolatileStore volume -> attachVolatile wallClock volume
          | DurableStore volume -> attachDurable wallClock (wireFor req) volume req
      Interrupt = fun store ->
          match store with
          // Another process serves its disk, so only its files can block on us.
          | VolatileStore volume -> interruptVolatile volume
          | DurableStore volume -> interruptDurable volume
      Detach = fun store ->
          match store with
          | VolatileStore volume -> detachVolatile volume
          | DurableStore volume -> detachDurable volume
      CloseStore = fun store ->
          match store with
          | VolatileStore volume -> closeVolatile volume
          // The provider owns the bindings, which may serve the next generation.
          | DurableStore _ -> ()
      Launch = fun execution ->
          // No ambient delegation: the worker gets its window, disk, file port and
          // what the owner's wire granted this launch, nothing else.
          let grant = execution.Disk
          let started =
              Usermode.umLaunchApplication gate execution.Artifact.Media execution.Window (Some grant.DiskGrant)
                  grant.FileGrant grant.GrantsFor
          if Option.isSome started then grant.Commit ()
          started
      Identity = fun app -> Usermode.umApplicationIdentity app
      Alive = fun app -> Usermode.umApplicationAlive app
      Stop = fun app -> Usermode.umApplicationStop app
      Join = fun app -> waitRetired (Usermode.umApplicationIdentity app) (deadlineInMs 5000L<ms>) }

/// Borrows media, which must stay valid until close has freed every worker.
/// Until bindProfile or bindMachine succeeds for a profile, only disposable launches
/// of it work.
/// wallClock is Unix time at boot in milliseconds, for file times.
/// wire may give private launches additional grants; None gives none. Disposable
/// launches and machine profiles never call it.
/// Create a first-class DirectInProcess NT provider (pure-F# in-process NT
/// personality + mapped 35-page `rbt_ring` capability lanes, zero `0x70`
/// supervision traps).
let createDirect
    (gate: Ring3Gate)
    (wallClock: int64)
    (media: FrozenBuf)
    (manifest: AppRunner.AppManifest)
    (wire: LaunchWire option)
    : Provider =
    let bindings = ResizeArray<ProfileBinding>()
    openDirectHost (osOperations gate wallClock (fun _ -> wire) bindings) { Media = media; Bindings = bindings } manifest

/// Explicit cold fallback for legacy ReactOS-hosted `0x70` supervised mode.
let createLegacySupervised
    (gate: Ring3Gate)
    (wallClock: int64)
    (media: FrozenBuf)
    (manifest: AppRunner.AppManifest)
    (wire: LaunchWire option)
    : Provider =
    let bindings = ResizeArray<ProfileBinding>()
    openHost (osOperations gate wallClock (fun _ -> wire) bindings) { Media = media; Bindings = bindings } manifest

/// Default provider constructor (preserves existing signature; delegates to
/// legacy supervised policy unless `createDirect` is selected by the caller).
let create
    (gate: Ring3Gate)
    (wallClock: int64)
    (media: FrozenBuf)
    (manifest: AppRunner.AppManifest)
    (wire: LaunchWire option)
    : Provider =
    createLegacySupervised gate wallClock media manifest wire

/// Bind a 35-page `rbt_ring` directly into a launched NT process's page table
/// for `lane` (1=NtSession/CSR, 2=Prism, 3=Vfs, 4=Net, 5=Audio, 6=Gpu, 7=Resources).
let mapLaunchRing (root: KPtr) (lane: int) : (RingLink.End * RingLink.End) option =
    NtInProcPersonality.bindLaneRingLink root lane

/// As create, but only private launches of wiredProfile may use wire. Every other
/// profile of the app launches with no additional grants.
let createForProfile
    (gate: Ring3Gate)
    (wallClock: int64)
    (media: FrozenBuf)
    (manifest: AppRunner.AppManifest)
    (wiredProfile: string)
    (wire: LaunchWire option)
    : Provider =
    let bindings = ResizeArray<ProfileBinding>()
    let wireFor (req: AppRunner.LaunchRequest) : LaunchWire option =
        if req.Profile.ProfileId = wiredProfile then wire else None
    openHost (osOperations gate wallClock wireFor bindings) { Media = media; Bindings = bindings } manifest

let runner (provider: Provider) : AppRunner.Runner<GpuPort, ProcIdentity> = hostRunner provider

/// SHA-256 of the exact installed media, as 64 lowercase hex digits. Reads all of it,
/// so call it once per installation, to bind durable identities, not on a refresh.
/// None if the provider is closed or any of the media cannot be read or hashed.
let mediaDigest (provider: Provider) : string option =
    let media = provider.Core.Media.Media
    let length = if provider.Core.Closed then -1 else bufFrozenLength media
    if length < 0 then None
    else
        let digestBytes = 32
        let scratchBytes = 4096
        let features = cryptoFeatures ()
        // Hash context, then the digest at 224 (CRYPTO_HASH_CTX), then scratch at 4096.
        let buffer = cryptoCtxNew 8192
        if bufRaw buffer = 0 then None
        else
            try
                let context = bufAddrK buffer
                if kIsNull context || cryptoHashInitK context CRYPTO_SHA256 <> digestBytes then None
                else
                    let output = kAdd context 224<bytes>
                    let scratch = kAdd context 4096<bytes>
                    let mutable offset = 0
                    let mutable ok = true
                    while ok && offset < length do
                        let count = min scratchBytes (length - offset)
                        ok <- bufFrozenCopyOut media (offset * 1<bytes>) scratch (count * 1<bytes>)
                        if ok then
                            // The update has no status: its result means nothing.
                            cryptoHashUpdateK context scratch count features |> ignore
                            offset <- offset + count
                    if not ok || cryptoHashFinalK context output features <> digestBytes then None
                    else
                        let hexDigit (n: int) : char = if n < 10 then char (48 + n) else char (87 + n)
                        let chars = Array.zeroCreate<char> (digestBytes * 2)
                        for i = 0 to digestBytes - 1 do
                            let value = kRd8 output (i * 1<bytes>)
                            chars.[i * 2] <- hexDigit (value >>> 4)
                            chars.[i * 2 + 1] <- hexDigit (value &&& 0xF)
                        Some (System.String(chars))
            finally
                cryptoCtxFree buffer

/// Give one profile of this provider's app its durable disk and files, or neither.
/// Failure deletes no existing volume. Call it after the app is registered and the
/// profile created, before the first private launch.
/// False if the provider is closed, the app is not its own, the profile is
/// already bound, or the storage is unavailable. The pool must stay open until
/// close returns, and must itself be durable: that cannot be checked here.
let bindProfile
    (provider: Provider)
    (reg: AppRunner.Registry<GpuPort, ProcIdentity>)
    (pool: BlockPool.Catalog)
    (appId: string)
    (profileId: string)
    : bool =
    let core = provider.Core
    let bindings = core.Media.Bindings
    if core.Closed || appId <> core.Bound.AppId || Option.isSome (findBinding bindings profileId) then false
    else
        match NtProfile.bind Usermode.umApplicationSectors reg pool appId profileId with
        | None -> false
        | Some disk ->
            match NtProfile.bindFiles FileVolumeBlocks reg pool appId profileId with
            | Some files ->
                bindings.Add { BoundProfile = profileId; Storage = ProfilePair (disk, files) }
                true
            | None ->
                NtProfile.close disk
                false

/// Serve every launch of one profile of this provider's app, private or disposable,
/// from a branch that acquire leases to it. Creates no volume. Call it after the
/// profile is created, before its first launch.
/// acquire gets the launch and the disk size in sectors. It must check that the
/// request's profile generation is the branch's, and lease a private clone to a
/// disposable run. An Error fails the launch: it never falls back to RAM. Each lease is
/// released once, after its disk is unbound, its file service has retired and its worker,
/// if any, has too. A file call in progress can put that off until after the launch.
/// Such launches get no additional grants, even from the provider's wire.
/// False if the provider is closed, the app is not its own, or the profile has no
/// name or is already bound, by either function. Nothing is ever replaced.
let bindMachine
    (provider: Provider)
    (appId: string)
    (profileId: string)
    (acquire: AppRunner.LaunchRequest -> int64 -> Result<NtBranches.Lease, string>)
    : bool =
    let core = provider.Core
    let bindings = core.Media.Bindings
    if core.Closed || appId <> core.Bound.AppId || profileId = ""
       || Option.isSome (findBinding bindings profileId) then false
    else
        bindings.Add { BoundProfile = profileId; Storage = MachineBranch acquire }
        true

let private closeBinding (binding: ProfileBinding) : unit =
    match binding.Storage with
    | ProfilePair (disk, files) ->
        NtProfile.close files
        NtProfile.close disk
    // Holds nothing between launches. The branches belong to their owner.
    | MachineBranch _ -> ()

/// Drop the bindings of a profile that AppRunner.retireProfile has just removed from
/// reg, the registry it was bound with. Never call it for a reset. Does nothing for
/// "default", while the app still has a profile by that id, or while any volume of it
/// is live; it can then be called again. Closing retries a deletion that failed
/// during retirement, for the last time.
let forgetRetiredProfile
    (provider: Provider)
    (reg: AppRunner.Registry<GpuPort, ProcIdentity>)
    (profileId: string)
    : unit =
    let core = provider.Core
    if profileId <> "default" then
        pumpHost provider
        let mutable live = false
        for i = 0 to core.Volumes.Count - 1 do
            let volume = core.Volumes.[i]
            if volume.ProfileId = profileId && not volume.Closed then live <- true
        if not live && Option.isNone (AppRunner.getProfile reg core.Bound.AppId profileId) then
            let bindings = core.Media.Bindings
            let mutable i = bindings.Count - 1
            while i >= 0 do
                let binding = bindings.[i]
                if binding.BoundProfile = profileId then
                    bindings.RemoveAt i
                    closeBinding binding
                i <- i - 1

/// Whether a profile's durable storage is ready for a launch. Check it after a
/// reset, which can fail to delete the old contents. False if never bound here. For a
/// machine profile it says only that it is bound: its branch may still be unavailable.
let profileReady (provider: Provider) (profileId: string) : bool =
    match findBinding provider.Core.Media.Bindings profileId with
    | Some binding ->
        match binding.Storage with
        | ProfilePair (disk, files) -> NtProfile.ready disk && NtProfile.ready files
        | MachineBranch _ -> true
    | None -> false

/// Once closed and with no volume left to use them. Removal makes it once each.
let private closeBindings (provider: Provider) : unit =
    let core = provider.Core
    if core.Closed && core.Volumes.Count = 0 then
        let bindings = core.Media.Bindings
        while bindings.Count > 0 do
            let last = bindings.Count - 1
            let binding = bindings.[last]
            bindings.RemoveAt last
            closeBinding binding

let pump (provider: Provider) : unit =
    pumpHost provider
    closeBindings provider

/// Returns only once every worker has retired and all storage is freed: the owner
/// may exit next and never pump again. Join stays bounded for relaunches, so any
/// worker that outlasts it is waited for here, before its volume is detached.
/// That wait cannot depend on this process: closeHost has ended all I/O it serves.
let close (provider: Provider) : unit =
    closeHost provider
    iterLive (fun id -> waitRetired id deadlineNever |> ignore) provider
    closeHost provider
    closeBindings provider

/// Serves durable disks and all private files, and wakes the owner when a worker
/// retires. Rebuild the list after each wake that returns 1. An owner that does not
/// wait on these events leaves launches blocked on their first request.
let addRequests (provider: Provider) (events: ResizeArray<Event>) : unit =
    let retired (_: int) : int =
        pump provider
        1
    iterLive (fun id -> events.Add (Wrap (Retired id, retired))) provider
    let volumes = provider.Core.Volumes
    for i = 0 to volumes.Count - 1 do
        match volumes.[i].Store with
        | DurableStore volume ->
            match volume.Lease with
            | Some lease when lease.Serving ->
                events.Add (hvDiskServiceEvent lease.Service)
                events.Add (NtFileWire.serviceEvent lease.FileService)
            | _ -> ()
        | VolatileStore volume ->
            match volume.FilePort with
            | Some service -> events.Add (NtFileWire.serviceEvent service)
            | None -> ()
#endif
