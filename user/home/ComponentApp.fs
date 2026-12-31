module ComponentApp

// The fixed apps that a boot-provisioned component VM can hold, as an AppRunner/1 app.
// The host installation chooses the component and its hardware; nothing here comes from
// the guest. The app has no capabilities and no network. Its windows arrive separately,
// from the marked Wayland bridge of its VM, unless the profile has a dedicated window:
// then each launch is passed one graphics port and nothing else.
//
// The VM is disposable and is never started twice, so an App starts at most once.
// Kernel-free and generic over the window and process types, so that a host test can
// run it.

[<Literal>]
let private Requirement = "LinuxComponent/1"

[<Literal>]
let private DefaultProfile = "default"

/// What the host granted. All of it must match a known profile exactly.
type Installation =
    { ComponentId: string
      Accelerated: bool
      HasDisk: bool }

/// How the component's output reaches the desktop.
type Display =
    /// Through the shared Wayland bridge. A launch gets no port.
    | Bridge
    /// In one window wired for the launch, centered, with its top edge at `top`.
    | Dedicated of width: int * height: int * top: int
    /// On the serial log only. A launch gets no port.
    | Console

type private Target =
    { Label: string
      /// The app_id of the one app to display. The guest's surfaces claim it untrusted,
      /// so it is a display filter and never authority. Empty if nothing is displayed.
      Presentation: string
      Display: Display }

type internal Live<'Pid> =
    { Pid: 'Pid
      Release: unit -> unit }

type internal State<'Pid> =
    { mutable Used: bool
      mutable Live: Live<'Pid> option }

type App<'Window, 'Pid> =
    private
        { Id: string
          Target: Target
          Registry: AppRunner.Registry<'Window, 'Pid>
          Runner: AppRunner.Runner<'Window, 'Pid>
          State: State<'Pid> }

/// Android always runs from its one disk. Showcase landscape display 960x600.
let private android (installed: Installation) (label: string) (presentation: string) : Target option =
    if not installed.HasDisk then None
    else
        let display = if installed.Accelerated then Dedicated (960, 600, 112) else Bridge
        Some { Label = label; Presentation = presentation; Display = display }

/// The only profiles there are. A known ID on other hardware is refused, never adapted.
let private targetOf (installed: Installation) : Target option =
    match installed.ComponentId with
    | "android-calculator" -> android installed "Waydroid Android 13" "waydroid.com.android.calculator2"
    | "android-abi" -> android installed "Android ABI" "waydroid.org.rbt.abi"
    | "mesa-probe" ->
        if installed.Accelerated && not installed.HasDisk then
            Some { Label = "Mesa Probe"; Presentation = ""; Display = Console }
        else None
    | _ -> None

let internal manifest (componentId: string) (label: string) : AppRunner.AppManifest =
    { AppId = componentId
      Name = label
      Requirement = Requirement
      ArtifactRef = "component:" + componentId
      PackageVersion = None
      DeclaredCaps = [||]
      OriginAllowlist = [||]
      MinimalChrome = false }

let private sameApp (own: AppRunner.AppManifest) (asked: AppRunner.AppManifest) : bool =
    asked.AppId = own.AppId
    && asked.Name = own.Name
    && asked.Requirement = own.Requirement
    && asked.ArtifactRef = own.ArtifactRef
    && asked.PackageVersion.IsNone
    && asked.DeclaredCaps.Length = 0
    && asked.OriginAllowlist.Length = 0
    && asked.MinimalChrome = own.MinimalChrome

let private isolated (profile: AppRunner.ProfileSpec) : bool =
    match profile.Mode with
    | AppRunner.PrivatePersistent -> false
    | AppRunner.Disposable -> profile.GrantedCaps.Length = 0 && profile.NetPolicy = "off"

/// A runner for exactly one app. `start` gets the window of the launch and returns None
/// if nothing was started; `stop` cancels what it started.
let internal runnerFor (state: State<'Pid>) (own: AppRunner.AppManifest)
                       (start: 'Window -> 'Pid option) (stop: unit -> unit) : AppRunner.Runner<'Window, 'Pid> =
    let check (asked: AppRunner.AppManifest) : AppRunner.ArResult<AppRunner.AppManifest> =
        if sameApp own asked then AppRunner.Ok asked
        else AppRunner.Err "runner is bound to another component"
    let run (request: AppRunner.LaunchRequest) (window: 'Window) : AppRunner.ArResult<'Pid> =
        if not (sameApp own request.App) then AppRunner.Err "runner is bound to another component"
        elif not (isolated request.Profile) then AppRunner.Err "component requires a disposable profile without grants"
        elif not (request.IsCurrent ()) then AppRunner.Err "launch request is no longer current"
        elif state.Used then AppRunner.Err "already used; a component starts once per boot"
        else
            // Before the attempt: a failed start uses up the component as well.
            state.Used <- true
            match start window with
            | None -> AppRunner.Err "component did not start; it cannot be retried in this boot"
            | Some pid ->
                state.Live <- Some { Pid = pid; Release = request.Release }
                request.OnRevoke stop
                AppRunner.Ok pid
    AppRunner.createRunner Requirement check run

/// Register the component that the host installed, with one disposable profile that
/// has no capabilities and network off. Starts nothing; a launch passes `start` the
/// component's presentation and the window of that launch.
let create (installed: Installation) (start: string -> 'Window -> 'Pid option) (stop: unit -> unit)
           : AppRunner.ArResult<App<'Window, 'Pid>> =
    match targetOf installed with
    | None -> AppRunner.Err "unknown component, or not its exact disk and graphics"
    | Some target ->
        let componentId = installed.ComponentId
        let own = manifest componentId target.Label
        let state : State<'Pid> = { Used = false; Live = None }
        let runner = runnerFor state own (fun (window: 'Window) -> start target.Presentation window) stop
        let registry : AppRunner.Registry<'Window, 'Pid> = AppRunner.createRegistry ()
        match AppRunner.registerApp registry runner own with
        | AppRunner.Err e -> AppRunner.Err e
        | AppRunner.Ok _ ->
            match AppRunner.createProfileWithMode registry componentId DefaultProfile "Default" AppRunner.Disposable with
            | AppRunner.Err e -> AppRunner.Err e
            | AppRunner.Ok _ ->
                AppRunner.Ok { Id = componentId; Target = target; Registry = registry; Runner = runner; State = state }

let label (app: App<'Window, 'Pid>) : string = app.Target.Label

let display (app: App<'Window, 'Pid>) : Display = app.Target.Display

/// The process, until `retire` has seen it end.
let active (app: App<'Window, 'Pid>) : 'Pid option =
    match app.State.Live with
    | Some live -> Some live.Pid
    | None -> None

/// Pass a wired window only if `display` is Dedicated, else the caller's empty port.
/// On Err the caller still owns closing it.
let launch (app: App<'Window, 'Pid>) (window: 'Window) : AppRunner.ArResult<'Pid> =
    match app.Target.Display with
    | Dedicated (width, height, _) -> AppRunner.launch app.Registry app.Id DefaultProfile width height window
    // AppRunner requires a size; without a window it means nothing.
    | Bridge | Console -> AppRunner.launch app.Registry app.Id DefaultProfile 1 1 window

/// Permanent and idempotent. Cancels a running component once; wait for its process
/// separately.
let revoke (app: App<'Window, 'Pid>) : unit = AppRunner.revokeRunner app.Runner

/// Free the lease of a process that has ended, without cancelling it. True if there
/// was one. `retired` must stay true once it is.
let retire (app: App<'Window, 'Pid>) (retired: 'Pid -> bool) : bool =
    match app.State.Live with
    | Some live when retired live.Pid ->
        app.State.Live <- None
        live.Release ()
        true
    | _ -> false
