// Host proof that a component app starts only a known component, at most once, without
// any authority, and is cancelled exactly once or released after a natural exit.
// dotnet fsi --exec user/home/test_component_app.fsx
//
// Registration, launching and leases are the production code. Only the VM behind the
// start and stop callbacks is replaced.
#load "../packages/app_runner.fs"
#load "ComponentApp.fs"

let mutable checks = 0
let require what ok =
    if not ok then failwithf "FAIL: %s" what
    checks <- checks + 1

let refused result = match result with AppRunner.Err _ -> true | AppRunner.Ok _ -> false
let accepted what result =
    match result with
    | AppRunner.Ok value ->
        checks <- checks + 1
        value
    | AppRunner.Err e -> failwithf "FAIL: %s: %s" what e

/// Records what reaches the VM. It ends only when the test says so.
type Vm(starts: bool) =
    /// The presentation of every start, latest first.
    member val Presentations : string list = [] with get, set
    member val Stops = 0 with get, set
    member val Ended = false with get, set
    member vm.Starts = vm.Presentations.Length
    member vm.Start (presentation: string) =
        vm.Presentations <- presentation :: vm.Presentations
        if starts then Some (100 + vm.Starts) else None
    member vm.Stop () = vm.Stops <- vm.Stops + 1
    member vm.Retired (_: int) = vm.Ended

let create id (vm: Vm) = ComponentApp.create id vm.Start vm.Stop
let calculator = "android-calculator"

// ---- component choice ---------------------------------------------------------

let unused = Vm true
for id in [ ""; "dev-work"; "android"; "android-calc"; "Android-Calculator"; "android-calculator "
            "android-calculator2"; "Android Calculator"; "android_abi"; "system"; "ephemeral" ] do
    require (sprintf "component %A is refused" id) (refused (create id unused))
require "a refused component reaches no VM" (unused.Starts = 0 && unused.Stops = 0)

for id, presentation in
    [ calculator, "waydroid.com.android.calculator2"
      "android-abi", "waydroid.org.rbt.abi" ] do
    let vm = Vm true
    let app = accepted (id + " create") (create id vm)
    require (id + " registration starts nothing") (vm.Starts = 0 && vm.Stops = 0)
    accepted (id + " launch") (ComponentApp.launch app) |> ignore
    require (id + " starts with its own presentation") (vm.Presentations = [ presentation ])
    require (id + " second launch is refused") (refused (ComponentApp.launch app))
    require (id + " refusal forwards no presentation") (vm.Presentations = [ presentation ])
    ComponentApp.revoke app
    require (id + " revocation reaches its stop callback") (vm.Stops = 1)

// ---- natural exit, and one start only -------------------------------------------

let natural = Vm true
let first = accepted "natural create" (create calculator natural)
require "nothing is active before a launch" (ComponentApp.active first = None)
require "nothing to retire before a launch" (not (ComponentApp.retire first natural.Retired))
let pid = accepted "first launch" (ComponentApp.launch first)
require "launch reports the started process" (pid = 101 && ComponentApp.active first = Some pid)
require "a second launch while live is refused" (refused (ComponentApp.launch first))
require "a refused launch does not disturb the live one" (natural.Stops = 0 && ComponentApp.active first = Some pid)
require "a live process is not retired" (not (ComponentApp.retire first natural.Retired))
natural.Ended <- true
require "an ended process is retired" (ComponentApp.retire first natural.Retired)
require "it is retired once" (not (ComponentApp.retire first natural.Retired))
require "nothing is active afterwards" (ComponentApp.active first = None)
require "no launch after a natural exit" (refused (ComponentApp.launch first))
ComponentApp.revoke first
require "a natural exit is never cancelled" (natural.Stops = 0)
require "started once in all" (natural.Starts = 1)

// ---- cancellation ---------------------------------------------------------------

let cancelled = Vm true
let second = accepted "cancel create" (create "android-abi" cancelled)
accepted "cancel launch" (ComponentApp.launch second) |> ignore
ComponentApp.revoke second
require "revocation cancels" (cancelled.Stops = 1)
ComponentApp.revoke second
require "a repeated revocation cancels nothing" (cancelled.Stops = 1)
require "the process is active until it retires" (ComponentApp.active second = Some 101)
require "no launch while it stops" (refused (ComponentApp.launch second))
cancelled.Ended <- true
require "a cancelled process is retired" (ComponentApp.retire second cancelled.Retired)
ComponentApp.revoke second
require "no launch after cancellation" (refused (ComponentApp.launch second))
require "one start and one stop in all" (cancelled.Starts = 1 && cancelled.Stops = 1)

let never = Vm true
let third = accepted "unlaunched create" (create calculator never)
ComponentApp.revoke third
require "no launch once revoked" (refused (ComponentApp.launch third))
require "revoking an unlaunched app reaches no VM" (never.Starts = 0 && never.Stops = 0)

// ---- a failed start uses up the disk ----------------------------------------------

let broken = Vm false
let fourth = accepted "failing create" (create calculator broken)
require "a failed start is reported" (refused (ComponentApp.launch fourth))
require "it is never retried" (refused (ComponentApp.launch fourth) && broken.Starts = 1)
ComponentApp.revoke fourth
require "there is nothing to cancel or retire"
    (broken.Stops = 0 && ComponentApp.active fourth = None && not (ComponentApp.retire fourth broken.Retired))

// ---- no privilege escalation --------------------------------------------------------
//
// The same runner in a registry that a hostile owner controls.

let own = ComponentApp.manifest calculator "Test component"
let guarded = Vm true
// Private because State is internal to ComponentApp.
let private state : ComponentApp.State<int> = { Used = false; Live = None }
let runner = ComponentApp.runnerFor state own (fun () -> guarded.Start "test") guarded.Stop
let registry : AppRunner.Registry<ComponentApp.NoWindow, int> = AppRunner.createRegistry ()
let start profile = AppRunner.launch registry calculator profile 1 1 ComponentApp.NoWindow

for what, altered in
    [ "another component", { own with AppId = "android-abi" }
      "another name", { own with Name = "System Linux" }
      "another artifact", { own with ArtifactRef = "component:android-abi" }
      "another runner", { own with Requirement = AppRunner.NativeRequirement }
      "a version", { own with PackageVersion = Some "1" }
      "a capability", { own with DeclaredCaps = [| "Net" |] }
      "an origin", { own with OriginAllowlist = [| "https://example.com" |] }
      "minimal chrome", { own with MinimalChrome = true } ] do
    require (what + " is refused") (refused (AppRunner.registerApp registry runner altered))
require "nothing was registered" ((AppRunner.listApps registry).Length = 0)

accepted "own manifest" (AppRunner.registerApp registry runner own) |> ignore
accepted "persistent profile" (AppRunner.createProfile registry calculator "kept" "Kept") |> ignore
let profile = accepted "disposable profile" (AppRunner.createProfileWithMode registry calculator "default" "Default" AppRunner.Disposable)
require "the profile has no grants" (profile.GrantedCaps.Length = 0 && profile.NetPolicy = "off")
for cap in [ "Net"; "Ring3"; "AppManager/1"; "BlockLease" ] do
    require (cap + " cannot be granted") (refused (AppRunner.setProfileCaps registry calculator "default" [| cap |]))
require "persistent storage is refused" (refused (start "kept"))
require "refusals start nothing and use nothing" (guarded.Starts = 0 && not state.Used)

// A network policy without a Net grant is inert, so the launch is still isolated.
accepted "net policy" (AppRunner.setProfileNetPolicy registry calculator "default" "full") |> ignore
accepted "isolated launch" (start "default") |> ignore
require "the isolated launch started" (guarded.Starts = 1 && guarded.Stops = 0)
accepted "reset" (AppRunner.resetProfile registry calculator "default") |> ignore
require "a reset cancels once" (guarded.Stops = 1)
AppRunner.revokeRunner runner
require "a later revocation does not cancel again" (guarded.Stops = 1)

// Revoked from inside the start callback: the launch fails and the VM is cancelled.
let racing = Vm true
let private raceState : ComponentApp.State<int> = { Used = false; Live = None }
let raceRegistry : AppRunner.Registry<ComponentApp.NoWindow, int> = AppRunner.createRegistry ()
let raceStart () =
    AppRunner.resetProfile raceRegistry calculator "default" |> ignore
    racing.Start "test"
let raceRunner = ComponentApp.runnerFor raceState own raceStart racing.Stop
accepted "race register" (AppRunner.registerApp raceRegistry raceRunner own) |> ignore
accepted "race profile" (AppRunner.createProfileWithMode raceRegistry calculator "default" "Default" AppRunner.Disposable) |> ignore
require "a launch revoked while starting fails"
    (refused (AppRunner.launch raceRegistry calculator "default" 1 1 ComponentApp.NoWindow))
require "and cancels what it started once" (racing.Starts = 1 && racing.Stops = 1)

printfn "test_component_app: %d checks passed" checks
