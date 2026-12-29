// Run: dotnet fsi --define:HOST_TEST --exec user/nt/test_nt_runner.fsx
//
// Drives NtRunner.openHost through a real AppRunner registry over real SparseRam
// stores. Only the worker is simulated: it runs until a test retires it.
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/SparseRam.fs" "../packages/app_runner.fs" "NtRunner.fs"

open BlockClient

let sectorBytes = SparseRam.SectorBytes

let equal name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let accepted name (result: AppRunner.ArResult<'T>) : 'T =
    match result with
    | AppRunner.Ok value -> value
    | AppRunner.Err e -> failwithf "%s: unexpected error: %s" name e

let refused name (message: string) (result: AppRunner.ArResult<'T>) =
    match result with
    | AppRunner.Ok _ -> failwithf "%s: expected refusal: %s" name message
    | AppRunner.Err e -> equal name message e

let same name (expected: obj) (actual: obj) =
    if not (obj.ReferenceEquals (expected, actual)) then failwithf "%s: different object" name

// ============================================================================
// Operations under test control
// ============================================================================

type Artifact = { Title: string }
type Window = { Label: string }
type Execution = NtRunner.Execution<Artifact, Window, Device>

type Store =
    { Device: Device
      /// The request that created it, then one for each attachment.
      Created: AppRunner.LaunchRequest
      Attached: ResizeArray<AppRunner.LaunchRequest>
      Wipe: unit -> unit
      mutable Lease: (Device * (unit -> unit)) option
      mutable Closed: bool }

type Worker =
    { Pid: int
      Execution: Execution
      Grants: string[]
      mutable StopRequested: bool
      mutable Exited: bool }

/// SpawnFails refuses only after the grants have been wired.
type LaunchMode = Starts | Refuses | Throws | SpawnFails

type Wire = (unit -> bool) -> ((unit -> unit) -> unit) -> int -> string[]

/// One attachment: the same blocks, until its own revocation.
let scope (device: Device) : Device * (unit -> unit) =
    let live = ref true
    let guard action = if live.Value then action () else Error Revoked
    { device with
        IsLive = fun () -> live.Value && device.IsLive ()
        Read = fun sector data -> guard (fun () -> device.Read sector data)
        Write = fun sector data -> guard (fun () -> device.Write sector data)
        Flush = fun () -> guard device.Flush },
    fun () -> live.Value <- false

let mutable lastPid = 100

/// One provider with its own artifact, stores and workers.
type Rig (appId: string) =
    let artifact = { Title = appId }
    let manifest = NtRunner.manifest appId "Notepad"
    let stores = ResizeArray<Store> ()
    let workers = ResizeArray<Worker> ()
    let attempts = ResizeArray<Execution> ()
    // Broken Operations contracts. Recorded, since the callers catch exceptions.
    let faults = ResizeArray<string> ()
    let mutable createFails = false
    let mutable attachFails = false
    let mutable mode = Starts
    let mutable joinRetires = false
    let mutable joins = 0
    let mutable interrupts = 0
    let mutable duringLaunch : unit -> unit = ignore
    let mutable wire : Wire option = None
    // From the latest attachment.
    let mutable grantsFor : int -> string[] = fun _ -> [||]

    let createStore (req: AppRunner.LaunchRequest) =
        if not (req.IsCurrent ()) then faults.Add "store created for a stale request"
        if createFails then None
        else
            match SparseRam.create 64L 8 with
            | None -> None
            | Some (device, wipe) ->
                let store =
                    { Device = device
                      Created = req
                      Attached = ResizeArray<AppRunner.LaunchRequest> ()
                      Wipe = wipe
                      Lease = None
                      Closed = false }
                stores.Add store
                Some store

    let attach (store: Store) (req: AppRunner.LaunchRequest) =
        if not (req.IsCurrent ()) then faults.Add "attach for a stale request"
        if not (AppRunner.sameProfileToken req.ProfileToken store.Created.ProfileToken) then
            faults.Add "attach for another generation"
        store.Attached.Add req
        if store.Closed then faults.Add "attach to a closed store"
        if Option.isSome store.Lease then faults.Add "attach to a leased store"
        if attachFails || store.Closed || Option.isSome store.Lease then None
        else
            let device, revoke = scope store.Device
            let wired, closeWiring = NtRunner.prepareWiring req wire
            grantsFor <- wired
            // As in the OS binding, interrupt and detach both end the wiring first.
            store.Lease <- Some (device, fun () -> closeWiring (); revoke ())
            Some device

    // Ends the I/O but keeps the lease, which only detach may end.
    let interrupt (store: Store) =
        interrupts <- interrupts + 1
        match store.Lease with
        | None -> faults.Add "interrupt without a lease"
        | Some (_, revoke) -> revoke ()

    let detach (store: Store) =
        match store.Lease with
        | None -> faults.Add "detach without a lease"
        | Some (grant, revoke) ->
            if workers.Exists (fun w -> not w.Exited && obj.ReferenceEquals (w.Execution.Disk, grant)) then
                faults.Add "detach under a running worker"
            revoke ()
            store.Lease <- None

    let closeStore (store: Store) =
        if store.Closed then faults.Add "store closed twice"
        if Option.isSome store.Lease then faults.Add "leased store closed"
        store.Closed <- true
        store.Wipe ()

    let launch (execution: Execution) =
        attempts.Add execution
        duringLaunch ()
        match mode with
        | Refuses -> None
        | Throws -> failwith "launch threw"
        | Starts | SpawnFails ->
            lastPid <- lastPid + 1
            let pid = lastPid
            let grants = grantsFor pid
            if mode = SpawnFails then None
            else
                let worker =
                    { Pid = pid; Execution = execution; Grants = grants; StopRequested = false; Exited = false }
                workers.Add worker
                Some worker

    let operations : NtRunner.Operations<Artifact, Window, Store, Device, Worker, int> =
        { CreateStore = createStore
          Attach = attach
          Interrupt = interrupt
          Detach = detach
          CloseStore = closeStore
          Launch = launch
          Identity = fun worker -> worker.Pid
          Alive = fun worker -> not worker.Exited
          Stop = fun worker ->
              if worker.Execution.Disk.IsLive () then faults.Add "stop before interrupt"
              worker.StopRequested <- true
          Join = fun worker ->
              joins <- joins + 1
              if not worker.StopRequested then faults.Add "join without stop"
              // The owner may serve this I/O, so waiting here could deadlock.
              if worker.Execution.Disk.IsLive () then faults.Add "join behind live I/O"
              if joinRetires then worker.Exited <- true
              worker.Exited }

    let host = NtRunner.openHost operations artifact manifest

    member _.AppId = appId
    member _.Artifact = artifact
    member _.Manifest = manifest
    member _.Runner = NtRunner.hostRunner host
    member _.Stores = stores
    member _.Workers = workers
    member _.Attempts = attempts
    member _.Faults = faults
    member _.Joins = joins
    member _.Interrupts = interrupts
    member _.CreateFails with set value = createFails <- value
    member _.AttachFails with set value = attachFails <- value
    member _.Mode with set value = mode <- value
    member _.JoinRetires with set value = joinRetires <- value
    member _.DuringLaunch with set value = duringLaunch <- value
    member _.Wire with set value = wire <- value
    member _.GrantsFor pid = grantsFor pid
    member _.Pump () = NtRunner.pumpHost host
    member _.Close () = NtRunner.closeHost host
    member _.LivePids () =
        let pids = ResizeArray<int> ()
        NtRunner.iterLive pids.Add host
        List.ofSeq pids
    member rig.Retire (worker: Worker) =
        worker.Exited <- true
        rig.Pump ()

type Registry = AppRunner.Registry<Window, int>

let install (reg: Registry) (rig: Rig) =
    AppRunner.registerApp reg rig.Runner rig.Manifest |> accepted "register" |> ignore
    AppRunner.createProfile reg rig.AppId "default" "Default" |> accepted "create profile"

let window = { Label = "window" }

let tryLaunch reg (rig: Rig) profile = AppRunner.launch reg rig.AppId profile 800 600 window
let tryDisposable reg (rig: Rig) profile = AppRunner.launchDisposable reg rig.AppId profile 800 600 window

let started name (rig: Rig) result : Worker =
    let pid = accepted name result
    let worker = rig.Workers.[rig.Workers.Count - 1]
    equal (name + " identity") worker.Pid pid
    same (name + " artifact") rig.Artifact worker.Execution.Artifact
    same (name + " window") window worker.Execution.Window
    equal (name + " current") true (worker.Execution.IsCurrent ())
    equal (name + " grant live") true (worker.Execution.Disk.IsLive ())
    worker

let start reg rig profile = tryLaunch reg rig profile |> started "launch" rig
let startDisposable reg rig profile = tryDisposable reg rig profile |> started "disposable launch" rig
let reset reg (rig: Rig) profile = AppRunner.resetProfile reg rig.AppId profile |> accepted "reset"
let uninstall reg (rig: Rig) = AppRunner.uninstallApp reg rig.AppId |> accepted "uninstall"

/// Ends launches of the current generation but keeps the generation.
let reconfigure reg (rig: Rig) profile =
    AppRunner.setProfileNetPolicy reg rig.AppId profile "off" |> accepted "reconfigure" |> ignore

// ============================================================================
// Storage as a worker sees it
// ============================================================================

let filled (value: byte) = Array.create sectorBytes value

let put (worker: Worker) sector value =
    equal "write" (Ok ()) (worker.Execution.Disk.Write sector (filled value))

let holds name (worker: Worker) sector value =
    // Start dirty, so a read that does nothing cannot pass as zeros.
    let actual = filled 0xFFuy
    equal (name + " read") (Ok ()) (worker.Execution.Disk.Read sector actual)
    equal name (filled value) actual

let denied name (execution: Execution) =
    let disk = execution.Disk
    let buffer = filled 0xEEuy
    equal (name + " current") false (execution.IsCurrent ())
    equal (name + " live") false (disk.IsLive ())
    equal (name + " read") (Error Revoked) (disk.Read 1L buffer)
    equal (name + " leaks nothing") (filled 0xEEuy) buffer
    equal (name + " write") (Error Revoked) (disk.Write 1L (filled 9uy))
    equal (name + " flush") (Error Revoked) (disk.Flush ())

/// The store itself is dead, not just the attachment.
let wiped name (store: Store) =
    equal (name + " closed") true store.Closed
    equal (name + " wiped") (Error Revoked) (store.Device.Read 1L (filled 0uy))

let kept name (store: Store) =
    equal (name + " open") false store.Closed
    equal (name + " live") true (store.Device.IsLive ())

/// Runs a test over fresh rigs, then closes them and checks that nothing remains.
let run name (test: Registry -> Rig -> Rig -> unit) =
    let reg : Registry = AppRunner.createRegistry ()
    let a = Rig "org.example.alpha"
    let b = Rig "org.example.beta"
    try
        test reg a b
        for rig in [ a; b ] do
            rig.JoinRetires <- true
            rig.Close ()
            equal "workers left after close" [] (rig.LivePids ())
            for worker in rig.Workers do equal "worker retired" true worker.Exited
            for execution in rig.Attempts do denied "after close" execution
            for store in rig.Stores do
                equal "lease left after close" true (Option.isNone store.Lease)
                wiped "after close" store
            equal "operation contracts" [] (List.ofSeq rig.Faults)
    with e -> failwithf "%s: %s" name e.Message
    printfn "%s PASS" name

// ============================================================================
// Isolation between applications and profiles
// ============================================================================

run "two apps share nothing" (fun reg a b ->
    let pa = install reg a
    let pb = install reg b
    equal "same profile id" pa.ProfileId pb.ProfileId
    equal "same label" pa.DisplayName pb.DisplayName
    equal "same generation" pa.Generation pb.Generation
    let wa = start reg a "default"
    let wb = start reg b "default"
    put wa 1L 1uy
    holds "b does not see a" wb 1L 0uy
    put wb 1L 2uy
    holds "a keeps its bytes" wa 1L 1uy
    equal "one store each" (1, 1) (a.Stores.Count, b.Stores.Count)

    let after = reset reg a "default"
    equal "a generation" (pa.Generation + 1) after.Generation
    equal "a asked to stop" true wa.StopRequested
    a.Retire wa
    denied "a after reset" wa.Execution
    wiped "a store" a.Stores.[0]
    equal "b not asked to stop" false wb.StopRequested
    equal "b current" true (wb.Execution.IsCurrent ())
    holds "b unaffected by reset" wb 1L 2uy

    let wa2 = start reg a "default"
    holds "a starts empty" wa2 1L 0uy
    put wa2 1L 3uy
    AppRunner.revokeRunner a.Runner
    equal "a stopped by runner revocation" true wa2.StopRequested
    a.Retire wa2
    denied "a after runner revocation" wa2.Execution
    refused "a cannot relaunch" "runner revoked" (tryLaunch reg a "default")
    holds "b unaffected by revocation" wb 1L 2uy
    b.Retire wb
    holds "b relaunches" (start reg b "default") 1L 2uy)

run "two profiles of one app" (fun reg a _ ->
    install reg a |> ignore
    AppRunner.createProfile reg a.AppId "work" "Work" |> accepted "second profile" |> ignore
    let first = start reg a "default"
    let second = start reg a "work"
    put first 1L 1uy
    holds "second starts empty" second 1L 0uy
    put second 1L 2uy
    equal "both live" [ first.Pid; second.Pid ] (List.sort (a.LivePids ()))
    reset reg a "default" |> ignore
    a.Retire first
    denied "first" first.Execution
    equal "second still running" false second.StopRequested
    holds "second unaffected" second 1L 2uy
    a.Retire second
    holds "second retained" (start reg a "work") 1L 2uy
    holds "first empty" (start reg a "default") 1L 0uy)

// ============================================================================
// Lifetimes
// ============================================================================

run "exit then relaunch retains private state" (fun reg a _ ->
    install reg a |> ignore
    let first = start reg a "default"
    put first 1L 7uy
    first.Exited <- true
    a.Pump ()
    denied "stale after exit" first.Execution
    equal "reaped" [] (a.LivePids ())
    kept "idle store" a.Stores.[0]
    let second = start reg a "default"
    holds "retained" second 1L 7uy
    denied "stale after restart" first.Execution
    put second 2L 8uy
    // No pump: the next launch must reap the exited worker itself.
    second.Exited <- true
    let third = start reg a "default"
    holds "retained again" third 1L 7uy
    holds "later write retained" third 2L 8uy
    denied "second stale" second.Execution
    equal "one generation, one store" 1 a.Stores.Count)

run "duplicate writer" (fun reg a _ ->
    install reg a |> ignore
    let writer = start reg a "default"
    put writer 1L 4uy
    refused "duplicate" "profile is already running" (tryLaunch reg a "default")
    equal "no second launch" 1 a.Attempts.Count
    equal "no second store" 1 a.Stores.Count
    equal "writer untouched" false writer.StopRequested
    equal "writer current" true (writer.Execution.IsCurrent ())
    holds "writer keeps access" writer 1L 4uy)

run "disposable beside private" (fun reg a _ ->
    install reg a |> ignore
    let own = start reg a "default"
    put own 1L 1uy
    let first = startDisposable reg a "default"
    let second = startDisposable reg a "default"
    holds "disposable starts empty" first 1L 0uy
    put first 1L 2uy
    holds "disposables are separate" second 1L 0uy
    holds "private does not see disposable" own 1L 1uy
    a.Retire first
    denied "disposable after exit" first.Execution
    wiped "disposable store" a.Stores.[1]
    equal "second still current" true (second.Execution.IsCurrent ())
    holds "next disposable is empty" (startDisposable reg a "default") 1L 0uy
    a.Retire own
    holds "private retained" (start reg a "default") 1L 1uy)

run "reset stops private and disposable" (fun reg a _ ->
    install reg a |> ignore
    let own = start reg a "default"
    let extra = startDisposable reg a "default"
    put own 1L 1uy
    put extra 1L 2uy
    reset reg a "default" |> ignore
    equal "both asked to stop" (true, true) (own.StopRequested, extra.StopRequested)
    own.Exited <- true
    a.Retire extra
    for store in a.Stores do wiped "reset" store)

run "idle reset wipes" (fun reg a _ ->
    install reg a |> ignore
    let first = start reg a "default"
    put first 1L 5uy
    a.Retire first
    kept "before reset" a.Stores.[0]
    reset reg a "default" |> ignore
    // Without a worker to wait for, reset itself must wipe.
    wiped "idle reset" a.Stores.[0]
    holds "after reset" (start reg a "default") 1L 0uy
    equal "fresh store" 2 a.Stores.Count)

run "idle uninstall and reinstall" (fun reg a b ->
    let before = install reg a
    install reg b |> ignore
    let first = start reg a "default"
    let other = start reg b "default"
    put first 1L 5uy
    put other 1L 6uy
    a.Retire first
    equal "profiles removed" 1 (uninstall reg a)
    wiped "uninstalled" a.Stores.[0]
    refused "uninstalled" "app not found" (tryLaunch reg a "default")
    let again = install reg a
    equal "generation not reused" true (again.Generation > before.Generation)
    holds "reinstalled empty" (start reg a "default") 1L 0uy
    denied "launch before uninstall" first.Execution
    holds "other app unaffected" other 1L 6uy)

run "running uninstall and reinstall" (fun reg a _ ->
    install reg a |> ignore
    let first = start reg a "default"
    put first 1L 5uy
    uninstall reg a |> ignore
    equal "asked to stop" true first.StopRequested
    equal "not current" false (first.Execution.IsCurrent ())
    install reg a |> ignore
    // The old worker has not retired, and must neither block nor reach the new one.
    let second = start reg a "default"
    holds "reinstalled empty" second 1L 0uy
    put second 1L 6uy
    denied "old worker while stopping" first.Execution
    kept "old store while stopping" a.Stores.[0]
    a.Retire first
    denied "old worker" first.Execution
    wiped "old store" a.Stores.[0]
    holds "new worker unaffected" second 1L 6uy)

run "same generation in another registry" (fun reg a _ ->
    let here = install reg a
    let first = start reg a "default"
    put first 1L 1uy
    a.Retire first
    // Labels and generations restart in a new registry. Storage must not follow.
    let other : Registry = AppRunner.createRegistry ()
    let there = install other a
    equal "same generation" (here.ProfileId, here.Generation) (there.ProfileId, there.Generation)
    let second = start other a "default"
    holds "other registry starts empty" second 1L 0uy
    put second 1L 2uy
    let again = start reg a "default"
    holds "own volume retained" again 1L 1uy
    reset other a "default" |> ignore
    a.Retire second
    denied "other registry" second.Execution
    equal "own worker untouched" false again.StopRequested
    holds "own volume unaffected" again 1L 1uy)

// ============================================================================
// Asynchronous shutdown
// ============================================================================

run "reset waits for the worker" (fun reg a _ ->
    install reg a |> ignore
    let first = start reg a "default"
    put first 1L 1uy
    reset reg a "default" |> ignore
    equal "reset does not wait" 0 a.Joins
    equal "asked to stop" true first.StopRequested
    equal "not current" false (first.Execution.IsCurrent ())
    for _ in 1 .. 3 do a.Pump ()
    // Pulling storage from under a running worker is a contract fault.
    kept "store of a stopping worker" a.Stores.[0]
    equal "still listed" [ first.Pid ] (a.LivePids ())
    let second = start reg a "default"
    holds "new generation is empty" second 1L 0uy
    a.Retire first
    denied "old worker" first.Execution
    wiped "old store" a.Stores.[0]
    equal "only the new worker" [ second.Pid ] (a.LivePids ())
    equal "new worker untouched" false second.StopRequested)

run "stopping ends I/O once and keeps the lease" (fun reg a _ ->
    install reg a |> ignore
    let first = start reg a "default"
    put first 1L 1uy
    equal "running" 0 a.Interrupts
    reconfigure reg a "default"
    equal "interrupted" 1 a.Interrupts
    denied "stopping worker" first.Execution
    equal "lease kept" true (Option.isSome a.Stores.[0].Lease)
    // Every later way to end the same launch finds it already interrupted.
    reset reg a "default" |> ignore
    AppRunner.revokeRunner a.Runner
    a.Close ()
    a.Pump ()
    equal "not repeated" 1 a.Interrupts
    equal "lease kept under a live worker" true (Option.isSome a.Stores.[0].Lease)
    a.Retire first
    equal "lease ended" true (Option.isNone a.Stores.[0].Lease)
    wiped "retired" a.Stores.[0])

run "natural exit needs no interrupt" (fun reg a _ ->
    install reg a |> ignore
    let first = start reg a "default"
    a.Retire first
    denied "exited" first.Execution
    equal "none" 0 a.Interrupts
    equal "not asked to stop" false first.StopRequested)

run "stores see the current request" (fun reg a _ ->
    install reg a |> ignore
    let first = start reg a "default"
    let own = a.Stores.[0]
    equal "private mode" AppRunner.PrivatePersistent own.Created.Profile.Mode
    equal "profile" (a.AppId, "default") (own.Created.Profile.AppId, own.Created.Profile.ProfileId)
    same "creating request attaches" own.Created own.Attached.[0]
    startDisposable reg a "default" |> ignore
    let extra = a.Stores.[1]
    equal "disposable mode" AppRunner.Disposable extra.Created.Profile.Mode
    same "disposable request attaches" extra.Created extra.Attached.[0]
    a.Retire first
    let second = start reg a "default"
    equal "store reused" (2, 2) (a.Stores.Count, own.Attached.Count)
    equal "earlier request ended" false (own.Attached.[0].IsCurrent ())
    equal "relaunch brings its own" true (own.Attached.[1].IsCurrent ())
    reset reg a "default" |> ignore
    a.Retire second
    start reg a "default" |> ignore
    let next = a.Stores.[2]
    equal "next generation" (own.Created.Profile.Generation + 1) next.Created.Profile.Generation
    equal "new token" false (AppRunner.sameProfileToken own.Created.ProfileToken next.Created.ProfileToken))

run "reconfiguring keeps the volume" (fun reg a _ ->
    install reg a |> ignore
    let first = start reg a "default"
    put first 1L 1uy
    reconfigure reg a "default"
    equal "asked to stop" true first.StopRequested
    refused "still stopping" "previous instance is still stopping" (tryLaunch reg a "default")
    equal "waited for it" 1 a.Joins
    equal "nothing launched" 1 a.Attempts.Count
    a.JoinRetires <- true
    let second = start reg a "default"
    holds "retained" second 1L 1uy
    denied "old worker" first.Execution
    equal "same store" 1 a.Stores.Count
    AppRunner.setProfileActive reg a.AppId "default" false |> accepted "deactivate" |> ignore
    equal "deactivation stops" true second.StopRequested
    refused "inactive" "profile is inactive" (tryLaunch reg a "default")
    a.Retire second
    kept "inactive profile" a.Stores.[0]
    AppRunner.setProfileActive reg a.AppId "default" true |> accepted "activate" |> ignore
    holds "retained when reactivated" (start reg a "default") 1L 1uy)

run "close outlasted by a worker" (fun reg a _ ->
    install reg a |> ignore
    let slow = start reg a "default"
    let quick = startDisposable reg a "default"
    quick.Exited <- true
    a.Close ()
    equal "asked to stop" true slow.StopRequested
    equal "waited for it" 1 a.Joins
    wiped "retired worker" a.Stores.[1]
    kept "store of the slow worker" a.Stores.[0]
    equal "slow worker listed" [ slow.Pid ] (a.LivePids ())
    refused "closed" "runner revoked" (tryLaunch reg a "default")
    a.Retire slow
    denied "slow worker" slow.Execution
    wiped "slow worker" a.Stores.[0])

run "reset during launch" (fun reg a _ ->
    install reg a |> ignore
    a.DuringLaunch <- fun () -> reset reg a "default" |> ignore
    refused "revoked while starting" "launch was revoked" (tryLaunch reg a "default")
    a.DuringLaunch <- ignore
    let orphan = a.Workers.[0]
    equal "interrupted once" 1 a.Interrupts
    equal "asked to stop" true orphan.StopRequested
    equal "not current" false (orphan.Execution.IsCurrent ())
    kept "until it retires" a.Stores.[0]
    let next = start reg a "default"
    a.Retire orphan
    denied "orphan" orphan.Execution
    wiped "orphan" a.Stores.[0]
    holds "next is empty" next 1L 0uy)

// ============================================================================
// Failed launches
// ============================================================================

let cannotStart = "NT application could not be started"

run "no storage" (fun reg a _ ->
    install reg a |> ignore
    a.CreateFails <- true
    refused "create" "no storage for the application volume" (tryLaunch reg a "default")
    equal "nothing launched" 0 a.Attempts.Count
    a.CreateFails <- false
    start reg a "default" |> ignore)

let failures : (string * (Rig -> unit)) list =
    [ "attach fails", fun rig -> rig.AttachFails <- true
      "launch refuses", fun rig -> rig.Mode <- Refuses
      "launch throws", fun rig -> rig.Mode <- Throws ]

let recover (rig: Rig) =
    rig.AttachFails <- false
    rig.Mode <- Starts

for name, breakRig in failures do
    run (name + " on a new store") (fun reg a _ ->
        install reg a |> ignore
        breakRig a
        refused "private" cannotStart (tryLaunch reg a "default")
        refused "disposable" cannotStart (tryDisposable reg a "default")
        equal "stores tried" 2 a.Stores.Count
        for store in a.Stores do wiped "failed launch" store
        for execution in a.Attempts do denied "failed launch" execution
        equal "no worker" [] (a.LivePids ())
        recover a
        let next = start reg a "default"
        holds "recovers empty" next 1L 0uy
        // The failed volumes must not be closed again by this.
        reset reg a "default" |> ignore
        a.Retire next)

    run (name + " on a retained store") (fun reg a _ ->
        install reg a |> ignore
        let first = start reg a "default"
        put first 1L 3uy
        a.Retire first
        breakRig a
        refused "retained" cannotStart (tryLaunch reg a "default")
        kept "after failure" a.Stores.[0]
        equal "not leased" true (Option.isNone a.Stores.[0].Lease)
        for execution in a.Attempts do denied "failed launch" execution
        recover a
        holds "contents survive" (start reg a "default") 1L 3uy
        equal "same store" 1 a.Stores.Count)

// ============================================================================
// Authority
// ============================================================================

run "forged manifests" (fun reg a b ->
    let mismatch = "manifest does not match the installed NT application"
    let forged name (manifest: AppRunner.AppManifest) =
        refused name mismatch (AppRunner.registerApp reg a.Runner manifest)
    forged "artifact" { a.Manifest with ArtifactRef = b.AppId }
    forged "app id" { a.Manifest with AppId = b.AppId }
    forged "whole manifest" b.Manifest
    forged "name" { a.Manifest with Name = "Other" }
    equal "installed media is unversioned" None a.Manifest.PackageVersion
    forged "package version" { a.Manifest with PackageVersion = Some "1.0.0" }
    forged "empty package version" { a.Manifest with PackageVersion = Some "" }
    forged "capability" { a.Manifest with DeclaredCaps = [| "Net" |] }
    forged "origin" { a.Manifest with OriginAllowlist = [| "https://example.com" |] }
    refused "requirement" "runner does not satisfy app requirement"
        (AppRunner.registerApp reg a.Runner { a.Manifest with Requirement = AppRunner.NativeRequirement })
    equal "nothing registered" 0 (AppRunner.listApps reg).Length
    equal "nothing created" (0, 0) (a.Stores.Count, a.Attempts.Count)
    install reg a |> ignore
    // started checks that the worker received the provider's own artifact.
    start reg a "default" |> ignore)

run "no ambient grants" (fun reg a b ->
    install reg a |> ignore
    install reg b |> ignore
    equal "installing creates nothing" (0, 0) (a.Stores.Count, a.Attempts.Count)
    let own = start reg a "default"
    let leases (rig: Rig) = rig.Stores |> Seq.filter (fun s -> Option.isSome s.Lease) |> Seq.length
    equal "one lease for one worker" 1 (leases a)
    equal "nothing for the idle app" (0, 0) (b.Stores.Count, b.Attempts.Count)
    refused "undeclared capability" "capability not declared by app: Net"
        (AppRunner.setProfileCaps reg a.AppId "default" [| "Net" |])
    equal "refusal leaves the launch alone" true (own.Execution.IsCurrent ())
    a.Retire own
    equal "no lease when idle" 0 (leases a)
    let extra = startDisposable reg a "default"
    equal "disposable leases only its own" 1 (leases a)
    same "worker holds that lease" (fst a.Stores.[1].Lease.Value) extra.Execution.Disk)

// ============================================================================
// Optional grants
// ============================================================================

/// One call of a wire, which registers one cleanup.
type Link =
    { Child: int
      Live: unit -> bool
      OnClose: (unit -> unit) -> unit
      mutable Cleaned: int }

/// Wires a rig to record its calls and answer with `reply`. Problems go to Faults,
/// since prepareWiring catches whatever a wire throws.
let link (rig: Rig) (reply: Link -> string[]) : ResizeArray<Link> =
    let links = ResizeArray<Link> ()
    rig.Wire <- Some (fun live onClose child ->
        let link = { Child = child; Live = live; OnClose = onClose; Cleaned = 0 }
        // The lease that this launch holds, which must outlast its cleanups.
        let disk = rig.Attempts.[rig.Attempts.Count - 1].Disk
        let store =
            rig.Stores.Find (fun s ->
                match s.Lease with
                | Some (device, _) -> obj.ReferenceEquals (device, disk)
                | None -> false)
        links.Add link
        if not (live ()) then rig.Faults.Add "wire called for an ended launch"
        onClose (fun () ->
            link.Cleaned <- link.Cleaned + 1
            if live () then rig.Faults.Add "cleanup while live"
            if Option.isNone store.Lease then rig.Faults.Add "cleanup after the lease")
        reply link)
    links

let grantAll (link: Link) = [| sprintf "grant for %d" link.Child |]

let ended name (link: Link) =
    equal (name + " live") false (link.Live ())
    equal (name + " cleanups") 1 link.Cleaned

let linked name (worker: Worker) (link: Link) =
    equal (name + " child") worker.Pid link.Child
    equal (name + " grants") (grantAll link) worker.Grants
    equal (name + " live") true (link.Live ())
    equal (name + " cleanups") 0 link.Cleaned

run "no wire and fresh runs get no grants" (fun reg a _ ->
    install reg a |> ignore
    let plain = start reg a "default"
    equal "without a wire" [||] plain.Grants
    let own = a.Stores.[0].Attached.[0]
    let links = link a grantAll
    let fresh = startDisposable reg a "default"
    equal "disposable" [||] fresh.Grants
    equal "never called" 0 links.Count
    // Neither case may hold on to the launch, let alone call anything.
    let mutable hooks = 0
    let watched (req: AppRunner.LaunchRequest) =
        { req with OnRevoke = fun cleanup -> hooks <- hooks + 1; req.OnRevoke cleanup }
    let mutable calls = 0
    let wire : Wire = fun _ _ _ -> calls <- calls + 1; [| "grant" |]
    for request, optional in [ own, None; a.Stores.[1].Attached.[0], Some wire ] do
        equal "request current" true (request.IsCurrent ())
        let grantsFor, close = NtRunner.prepareWiring (watched request) optional
        equal "no grants" [||] (grantsFor 1)
        close ()
    equal "no hooks or calls" (0, 0) (hooks, calls))

run "grants follow a private launch" (fun reg a _ ->
    install reg a |> ignore
    let links = link a grantAll
    let first = start reg a "default"
    linked "first" first links.[0]
    equal "one-shot" [||] (a.GrantsFor 1)
    equal "called once" 1 links.Count
    linked "after a second request" first links.[0]
    a.Retire first
    ended "retired" links.[0]
    let second = start reg a "default"
    linked "second" second links.[1]
    // The first launch's callbacks reach neither its successor nor a dead scope.
    let mutable late = 0
    links.[0].OnClose (fun () -> late <- late + 1)
    equal "late cleanup runs at once" 1 late
    ended "first" links.[0]
    linked "successor" second links.[1]
    reconfigure reg a "default"
    ended "revoked" links.[1]
    equal "still stopping" false second.Exited
    a.Retire second
    reset reg a "default" |> ignore
    ended "not repeated" links.[1]
    equal "late cleanup not repeated" 1 late)

run "ended launches are never wired" (fun reg a _ ->
    install reg a |> ignore
    let links = link a grantAll
    // Revoked between attachment and wiring.
    a.DuringLaunch <- fun () -> reconfigure reg a "default"
    refused "revoked" "launch was revoked" (tryLaunch reg a "default")
    a.DuringLaunch <- ignore
    equal "not called" 0 links.Count
    equal "no grants" [||] a.Workers.[0].Grants
    a.Retire a.Workers.[0]
    // Already stale when prepared, by exit and by deactivation.
    let mutable calls = 0
    let wire : Wire = fun _ _ _ -> calls <- calls + 1; [| "grant" |]
    let stale name (req: AppRunner.LaunchRequest) =
        equal (name + " stale") false (req.IsCurrent ())
        let grantsFor, close = NtRunner.prepareWiring req (Some wire)
        equal name [||] (grantsFor 1)
        close ()
    a.Wire <- None
    a.Retire (start reg a "default")
    let exited = a.Stores.[a.Stores.Count - 1]
    stale "exited" exited.Attached.[exited.Attached.Count - 1]
    let last = start reg a "default"
    AppRunner.setProfileActive reg a.AppId "default" false |> accepted "deactivate" |> ignore
    stale "inactive" exited.Attached.[exited.Attached.Count - 1]
    a.Retire last
    equal "never called" 0 calls)

run "revoked while wiring" (fun reg a _ ->
    install reg a |> ignore
    let mutable late = 0
    let links =
        link a (fun link ->
            reset reg a "default" |> ignore
            if link.Live () then a.Faults.Add "live after reset"
            if link.Cleaned <> 1 then a.Faults.Add "reset did not clean up"
            link.OnClose (fun () -> late <- late + 1)
            if late <> 1 then a.Faults.Add "late cleanup was deferred"
            grantAll link)
    refused "revoked" "launch was revoked" (tryLaunch reg a "default")
    let orphan = a.Workers.[0]
    equal "grants withheld" [||] orphan.Grants
    ended "revoked" links.[0]
    a.Retire orphan
    ended "after retirement" links.[0]
    equal "late cleanup once" 1 late)

let unavailable : (string * (Link -> string[])) list =
    [ "wire grants nothing", fun _ -> [||]
      "wire throws", fun _ -> failwith "wire threw" ]

for name, reply in unavailable do
    run name (fun reg a _ ->
        install reg a |> ignore
        let links = link a reply
        let worker = start reg a "default"
        equal "no grants" [||] worker.Grants
        ended "at once" links.[0]
        equal "launch unaffected" false worker.StopRequested
        a.Retire worker
        ended "after retirement" links.[0])

run "spawn fails after wiring" (fun reg a _ ->
    install reg a |> ignore
    let links = link a grantAll
    a.Mode <- SpawnFails
    refused "spawn" cannotStart (tryLaunch reg a "default")
    equal "called once" 1 links.Count
    ended "failed" links.[0]
    a.Mode <- Starts
    linked "next" (start reg a "default") links.[1]
    ended "failed stays ended" links.[0])

printfn "nt runner: all PASS"
