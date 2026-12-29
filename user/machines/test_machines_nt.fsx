// Run: dotnet fsi --define:HOST_TEST --exec user/machines/test_machines_nt.fsx
//
// Drives the MachineProtocol.Provider of MachinesNt over a real AppRunner registry,
// NtRunner host, NtProfile pairs and BlockPool. The disk is RAM, and only the workers
// are simulated: each runs until a test retires it. There is no branch store here: for
// that, see test_machines_nt_branches.fsx.
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/block_tree.fs" "../../lib/storage/VfsScope.fs" "../../lib/storage/CowFs.fs"
#load "../../services/storage/block_lease.fs" "../../services/storage/block_pool.fs" "../packages/app_runner.fs"
#load "../nt/NtProfile.fs" "../nt/NtFileNames.fs" "../nt/NtFileService.fs" "../nt/NtFileVolume.fs" "../nt/NtBranches.fs" "../nt/NtRunner.fs"
#load "MachineProtocol.fs" "MachinesNt.fs"

open BlockClient

let diskSectors = 33L
let fileBlocks = 4
let poolBlocks = 4096
let poolVolumes = 64

let equal name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let succeeded name (result: Result<string, string>) =
    match result with
    | Ok _ -> ()
    | Error e -> failwithf "%s: unexpected error: %s" name e

let rejected name (result: Result<string, string>) =
    match result with
    | Ok text -> failwithf "%s: expected refusal, got Ok %A" name text
    | Error e -> if e = "" then failwithf "%s: refused without a reason" name

let mounted name (result: BlockPool.CatalogResult<'T>) : 'T =
    match result with
    | BlockPool.Ok value -> value
    | BlockPool.Err e -> failwithf "%s: unexpected error: %A" name e

// ============================================================================
// Controlled workers over real storage
// ============================================================================

type Window = { Title: string }

type Grant =
    { Request: AppRunner.LaunchRequest
      Disk: Device
      Files: Device
      Live: bool ref
      Commit: unit -> unit
      End: unit -> unit }

type Store =
    { Attach: AppRunner.LaunchRequest -> Grant option
      mutable Lease: Grant option }

type Worker =
    { Pid: int
      Grant: Grant
      mutable StopRequested: bool
      mutable Exited: bool }

type Binding =
    { ProfileId: string
      DiskBinding: NtProfile.Binding
      FilesBinding: NtProfile.Binding }

/// The same device until its attachment is interrupted, as a service would end it.
let gated (live: bool ref) (device: Device) : Device =
    let guard action = if live.Value then action () else Error Revoked
    { device with
        IsLive = fun () -> live.Value && device.IsLive ()
        Read = fun block data -> guard (fun () -> device.Read block data)
        Write = fun block data -> guard (fun () -> device.Write block data)
        Flush = fun () -> guard device.Flush }

let grant (req: AppRunner.LaunchRequest) disk files commit finish : Grant =
    let live = ref true
    { Request = req
      Disk = gated live disk
      Files = gated live files
      Live = live
      Commit = commit
      End = finish }

let memory (blockSize: int) (blocks: int) : Device =
    let data = Array.init blocks (fun _ -> Array.zeroCreate<byte> blockSize)
    { Capacity = int64 blocks
      BlockSize = blockSize
      Writable = true
      IsLive = fun () -> true
      Read = fun block buffer ->
          Array.blit data.[int block] 0 buffer 0 blockSize
          Ok ()
      Write = fun block buffer ->
          Array.blit buffer 0 data.[int block] 0 blockSize
          Ok ()
      Flush = fun () -> Ok () }

let appId = "org.example.notepad"

/// One boot: a new registry, host and provider, over a catalog that may be older.
/// mediaId stands for the digest of the installed medium.
type World (pool: BlockPool.Catalog option, mediaId: string option, nonce: string option) =
    let reg : AppRunner.Registry<Window, int> = AppRunner.createRegistry ()
    let manifest = NtRunner.manifest appId "Notepad"
    let bindings = ResizeArray<Binding> ()
    let workers = ResizeArray<Worker> ()
    let stops = ResizeArray<AppRunner.ProfileToken> ()
    let pending = ResizeArray<int -> int -> Window -> AppRunner.ArResult<int>> ()
    // Broken Operations contracts. Recorded, since NtRunner catches exceptions.
    let faults = ResizeArray<string> ()
    let mutable live = true
    let mutable spawnFails = false
    let mutable spawnFailures = 0
    let mutable deferWindows = false
    let mutable joinRetires = false

    let findBinding profileId = bindings |> Seq.tryFind (fun b -> b.ProfileId = profileId)

    // As NtRunner.bindProfile and profileReady, which HOST_TEST omits.
    let bind (profileId: string) : bool =
        match pool with
        | Some catalog when Option.isNone (findBinding profileId) ->
            match NtProfile.bind diskSectors reg catalog appId profileId with
            | None -> false
            | Some disk ->
                match NtProfile.bindFiles fileBlocks reg catalog appId profileId with
                | Some files ->
                    bindings.Add { ProfileId = profileId; DiskBinding = disk; FilesBinding = files }
                    true
                | None ->
                    NtProfile.close disk
                    false
        | _ -> false

    let ready (profileId: string) : bool =
        match findBinding profileId with
        | Some b -> NtProfile.ready b.DiskBinding && NtProfile.ready b.FilesBinding
        | None -> false

    // As NtRunner.forgetRetiredProfile.
    let forget (profileId: string) : unit =
        if Option.isSome (AppRunner.getProfile reg appId profileId) then faults.Add "forget of a live profile"
        match findBinding profileId with
        | Some b ->
            bindings.RemoveAll (fun other -> other.ProfileId = profileId) |> ignore
            NtProfile.close b.FilesBinding
            NtProfile.close b.DiskBinding
        | None -> ()

    let createStore(req: AppRunner.LaunchRequest) : Store option =
        match req.Profile.Mode with
        | AppRunner.Disposable ->
            let disk = memory 512 (int diskSectors)
            let files = memory BlockLease.BlockSize fileBlocks
            Some { Attach = (fun req -> Some (grant req disk files ignore ignore)); Lease = None }
        | AppRunner.PrivatePersistent ->
            findBinding req.Profile.ProfileId
            |> Option.map (fun b ->
                { Attach = fun req ->
                      NtProfile.attachPair b.DiskBinding b.FilesBinding req
                      |> Option.map (fun pair -> grant req pair.Disk pair.Files pair.Commit pair.EndLease)
                  Lease = None })

    let attach (store: Store) (req: AppRunner.LaunchRequest) : Grant option =
        if Option.isSome store.Lease then faults.Add "attach to a leased store"
        store.Lease <- store.Attach req
        store.Lease

    let interrupt (store: Store) =
        match store.Lease with
        | Some lease -> lease.Live.Value <- false
        | None -> faults.Add "interrupt without a lease"

    let detach (store: Store) =
        match store.Lease with
        | Some lease ->
            if workers.Exists (fun w -> not w.Exited && obj.ReferenceEquals (w.Grant, lease)) then
                faults.Add "detach under a running worker"
            lease.Live.Value <- false
            store.Lease <- None
            lease.End ()
        | None -> faults.Add "detach without a lease"

    let launch (execution: NtRunner.Execution<unit, Window, Grant>) : Worker option =
        if spawnFails then
            spawnFailures <- spawnFailures + 1
            None
        else
            let worker =
                { Pid = 100 + workers.Count; Grant = execution.Disk; StopRequested = false; Exited = false }
            workers.Add worker
            execution.Disk.Commit ()
            Some worker

    let operations : NtRunner.Operations<unit, Window, Store, Grant, Worker, int> =
        { CreateStore = createStore
          Attach = attach
          Interrupt = interrupt
          Detach = detach
          CloseStore = fun store -> if Option.isSome store.Lease then faults.Add "leased store closed"
          Launch = launch
          Identity = fun worker -> worker.Pid
          Alive = fun worker -> not worker.Exited
          Stop = fun worker -> worker.StopRequested <- true
          Join = fun worker ->
              if joinRetires then worker.Exited <- true
              worker.Exited }

    let host = NtRunner.openHost operations () manifest

    let openWindow (title: string) (start: int -> int -> Window -> AppRunner.ArResult<int>) : Result<string, string> =
        if deferWindows then
            pending.Add start
            Ok "opening"
        else
            match start 640 480 { Title = title } with
            | AppRunner.Ok pid -> Ok (string pid)
            | AppRunner.Err e -> Error e

    let installed : MachinesNt.Installed =
        { Manifest = manifest
          MediaId = mediaId
          Bind = bind
          BindMachine = fun _ _ ->
              faults.Add "bound to a branch without a store"
              false
          Ready = ready
          Forget = forget
          Workers = fun token -> NtRunner.profileWorkers host token
          Stop = fun token ->
              stops.Add token
              NtRunner.stopProfile host token }

    let provider : MachineProtocol.Provider =
        match AppRunner.registerApp reg (NtRunner.hostRunner host) manifest with
        | AppRunner.Err e -> failwithf "register: %s" e
        | AppRunner.Ok _ -> MachinesNt.provide reg pool [| installed |] nonce None (fun () -> live) openWindow

    member _.Provider = provider
    member _.Workers = workers
    member _.Stops = stops
    member _.Pending = pending
    member _.SpawnFailures = spawnFailures
    member _.Live with set value = live <- value
    member _.SpawnFails with set value = spawnFails <- value
    member _.DeferWindows with set value = deferWindows <- value
    member _.ProfileCount = (AppRunner.listProfiles reg appId).Length
    member _.BindingCount = bindings.Count
    member _.Token profileId : AppRunner.ProfileToken =
        match AppRunner.profileLifetime reg appId profileId with
        | Some (_, token, _) -> token
        | None -> failwithf "no profile %s" profileId
    member _.Deactivate profileId =
        match AppRunner.setProfileActive reg appId profileId false with
        | AppRunner.Ok _ -> ()
        | AppRunner.Err e -> failwithf "deactivate: %s" e
    /// Whether the registry retired the profile.
    member _.RetireProfile (profileId, token) : bool =
        match AppRunner.retireProfile reg appId profileId token with
        | AppRunner.Ok () -> true
        | AppRunner.Err _ -> false

    // Another registry owner, acting behind the provider's back.
    member _.CreateOutside profileId =
        match AppRunner.createProfileWithMode reg appId profileId "Outside" AppRunner.Disposable with
        | AppRunner.Ok _ -> ()
        | AppRunner.Err e -> failwithf "outside create: %s" e
    member _.ResetOutside profileId =
        match AppRunner.resetProfile reg appId profileId with
        | AppRunner.Ok _ -> ()
        | AppRunner.Err e -> failwithf "outside reset: %s" e
    member _.LaunchOutside profileId =
        match AppRunner.launch reg appId profileId 640 480 { Title = "Outside" } with
        | AppRunner.Ok _ -> ()
        | AppRunner.Err e -> failwithf "outside launch: %s" e
    /// Generation and activity of a registry profile.
    member _.Profile profileId =
        AppRunner.getProfile reg appId profileId |> Option.map (fun spec -> spec.Generation, spec.Active)

    member _.Retire (worker: Worker) =
        worker.Exited <- true
        NtRunner.pumpHost host

    /// Names of all machine volumes. The provider may keep others for itself.
    member _.Volumes : string[] =
        match pool with
        | None -> [||]
        | Some catalog ->
            BlockPool.listEntries catalog
            |> Array.map (fun entry -> entry.Name)
            |> Array.filter (fun name -> name.StartsWith "/nt/" || name.StartsWith "/wf/")
            |> Array.sort

    member _.Close () =
        joinRetires <- true
        NtRunner.closeHost host
        for b in bindings do
            NtProfile.close b.FilesBinding
            NtProfile.close b.DiskBinding
        equal "operation contracts" [] (List.ofSeq faults)

// ============================================================================
// The provider as its menu sees it
// ============================================================================

let findAction label (actions: MachineProtocol.Action[]) =
    actions |> Array.tryFind (fun action -> action.Label = label)

let action label (actions: MachineProtocol.Action[]) : MachineProtocol.Action =
    match findAction label actions with
    | Some found -> found
    | None -> failwithf "no action %A in %A" label (actions |> Array.map (fun a -> a.Label))

let labels (world: World) = world.Provider.Instances () |> Array.map (fun instance -> instance.Label)

let machine (world: World) name : MachineProtocol.Instance =
    match world.Provider.Instances () |> Array.filter (fun instance -> instance.Label = name) with
    | [| found |] -> found
    | found -> failwithf "%d machines named %s in %A" found.Length name (labels world)

let entry (world: World) name : MachineProtocol.Entry =
    match (machine world name).Entries with
    | [| only |] -> only
    | entries -> failwithf "%s: expected one entry, got %d" name entries.Length

let create (world: World) kind name =
    (action kind (world.Provider.Actions ())).Invoke [| name |] |> succeeded (kind + " " + name)
    machine world name |> ignore

let invoke (world: World) name label args =
    (action label (machine world name).Actions).Invoke args |> succeeded (label + " " + name)

let has (world: World) name label = Option.isSome (findAction label (machine world name).Actions)

let launchedBy (world: World) name (start: unit -> unit) : Worker =
    let before = world.Workers.Count
    start ()
    equal (name + " workers started") (before + 1) world.Workers.Count
    world.Workers.[before]

let start (world: World) name : Worker =
    launchedBy world name (fun () -> (entry world name).Open () |> succeeded ("open " + name))

let refuseOpen (world: World) name (stale: MachineProtocol.Entry) =
    let before = world.Workers.Count
    stale.Open () |> rejected name
    equal (name + " starts nothing") before world.Workers.Count

// ============================================================================
// Storage as a worker sees it
// ============================================================================

let places (worker: Worker) =
    [ worker.Grant.Disk, 5L; worker.Grant.Disk, diskSectors - 1L; worker.Grant.Files, int64 (fileBlocks - 1) ]

/// Seed zero is blank. Every place gets different contents.
let contents (device: Device) block seed =
    Array.init device.BlockSize (fun i -> if seed = 0 then 0uy else byte (1 + (seed * 37 + int block + i) % 251))

let stamp (worker: Worker) seed =
    for device, block in places worker do
        equal "write" (Ok ()) (device.Write block (contents device block seed))

let holds name (worker: Worker) seed =
    for device, block in places worker do
        // Start dirty, so a read that does nothing cannot pass as zeros.
        let actual = Array.create device.BlockSize 0xFFuy
        equal (name + " read") (Ok ()) (device.Read block actual)
        if actual <> contents device block seed then failwithf "%s: wrong contents at %d" name block

let revoked name (worker: Worker) =
    for device, block in places worker do
        equal (name + " live") false (device.IsLive ())
        let buffer = Array.create device.BlockSize 0xEEuy
        equal (name + " read") (Error Revoked) (device.Read block buffer)
        equal (name + " leaks nothing") (Array.create device.BlockSize 0xEEuy) buffer
        equal (name + " write") (Error Revoked) (device.Write block buffer)

let volumesOf (worker: Worker) =
    let id = worker.Grant.Request.Profile.ProfileId
    [| "/nt/" + appId + "/" + id; "/wf/" + appId + "/" + id |]

// ============================================================================
// Cases
// ============================================================================

let newPrivate = "New private"
let newDisposable = "New disposable"

let newBackend () = BlockLease.createRamBackend poolBlocks
let format backend = BlockPool.formatAndOpen backend poolVolumes |> mounted "format"
let remount backend = BlockPool.mountExclusive backend (int64 poolBlocks) poolVolumes |> mounted "cold mount"

let mediumA = Some "medium-a"
let mediumB = Some "medium-b"

let usingWith pool mediaId nonce (test: World -> unit) =
    let world = World (pool, mediaId, nonce)
    test world
    world.Close ()
    for worker in world.Workers do revoked "after close" worker

let mutable boots = 0

/// The same medium at every boot, and a nonce that no other boot has.
let using pool (test: World -> unit) =
    boots <- boots + 1
    usingWith pool mediumA (Some (sprintf "boot%d" boots)) test

/// What a stored pin names. It holds no callback.
let pinOf (world: World) name =
    let found, app = machine world name, entry world name
    equal (name + " pinnable") true app.Pinnable
    found.Id, found.Generation, app.Id

/// As MachineServer resolves a stored pin: every part must match exactly.
let resolve (world: World) (id, generation, entryId) : MachineProtocol.Entry option =
    world.Provider.Instances ()
    |> Array.tryFind (fun instance -> instance.Id = id && instance.Generation = generation)
    |> Option.bind (fun instance ->
        instance.Entries |> Array.tryFind (fun app -> app.Id = entryId && app.Pinnable))

let resolves name expected world pin = equal name expected (Option.isSome (resolve world pin))

let run name (test: unit -> unit) =
    try test () with e -> failwithf "%s: %s" name e.Message
    printfn "%s PASS" name

/// Alpha and Beta both running, stamped 1 and 2.
let pair (world: World) : Worker * Worker =
    create world newPrivate "Alpha"
    create world newPrivate "Beta"
    let alpha = start world "Alpha"
    let beta = start world "Beta"
    holds "alpha starts blank" alpha 0
    stamp alpha 1
    holds "beta does not see alpha" beta 0
    stamp beta 2
    holds "alpha does not see beta" alpha 1
    alpha, beta

run "system comes first and is status only" (fun () ->
    using (Some (format (newBackend ()))) (fun world ->
        create world newPrivate "Alpha"
        let all = world.Provider.Instances ()
        equal "instances" 2 all.Length
        equal "system entries" 0 all.[0].Entries.Length
        equal "system actions" 0 all.[0].Actions.Length
        equal "user machine" "Alpha" all.[1].Label))

run "private machines of one app are isolated" (fun () ->
    using (Some (format (newBackend ()))) (fun world ->
        let alpha, beta = pair world
        equal "distinct profiles" false
            (AppRunner.sameProfileToken alpha.Grant.Request.ProfileToken beta.Grant.Request.ProfileToken)
        equal "own volumes" (Array.sort (Array.append (volumesOf alpha) (volumesOf beta))) world.Volumes))

run "stop reaches one machine only" (fun () ->
    using (Some (format (newBackend ()))) (fun world ->
        let alpha, beta = pair world
        let earlier = entry world "Alpha"
        for label in [ "Reset"; "Delete" ] do equal ("running offers " + label) false (has world "Alpha" label)
        invoke world "Alpha" "Stop" [||]
        equal "stops" 1 world.Stops.Count
        equal "exact token" true (AppRunner.sameProfileToken world.Stops.[0] alpha.Grant.Request.ProfileToken)
        equal "asked to stop" (true, false) (alpha.StopRequested, beta.StopRequested)
        revoked "stopping" alpha
        refuseOpen world "open while stopping" earlier
        for label in [ "Reset"; "Delete" ] do equal ("stopping offers " + label) false (has world "Alpha" label)
        holds "beta while alpha stops" beta 2
        world.Retire alpha
        equal "stopped offers Stop" false (has world "Alpha" "Stop")
        equal "beta offers Stop" true (has world "Beta" "Stop")
        holds "retained" (start world "Alpha") 1
        holds "beta afterwards" beta 2))

run "reset wipes one machine only" (fun () ->
    using (Some (format (newBackend ()))) (fun world ->
        let alpha, beta = pair world
        world.Retire alpha
        let stale = entry world "Alpha"
        let generation name = (machine world name).Generation
        let before = generation "Alpha", generation "Beta"
        invoke world "Alpha" "Reset" [||]
        equal "alpha generation advanced" true (generation "Alpha" > fst before)
        equal "beta generation" (snd before) (generation "Beta")
        equal "only beta's volumes" (Array.sort (volumesOf beta)) world.Volumes
        refuseOpen world "entry from before the reset" stale
        equal "beta undisturbed" false beta.StopRequested
        holds "beta after reset" beta 2
        holds "alpha after reset" (start world "Alpha") 0
        revoked "old alpha" alpha
        holds "beta after relaunch" beta 2))

run "stale window callbacks launch nothing" (fun () ->
    using (Some (format (newBackend ()))) (fun world ->
        create world newPrivate "Alpha"
        create world newPrivate "Beta"
        world.DeferWindows <- true
        let defer name =
            (entry world name).Open () |> succeeded ("defer " + name)
            world.Pending.[world.Pending.Count - 1]
        let refuse name callback =
            let before = world.Workers.Count, world.Volumes
            match callback 640 480 { Title = name } with
            | AppRunner.Ok pid -> failwithf "%s: launched %d" name pid
            | AppRunner.Err _ -> ()
            equal (name + " side effects") before (world.Workers.Count, world.Volumes)
        let beforeReset = defer "Alpha"
        let beta = defer "Beta"
        invoke world "Alpha" "Reset" [||]
        refuse "window from before the reset" beforeReset
        let beforeDelete = defer "Alpha"
        invoke world "Alpha" "Delete" [||]
        refuse "window from before the deletion" beforeDelete
        // Beta's equally old callback shows that only staleness was refused.
        let worker =
            launchedBy world "Beta" (fun () ->
                match beta 640 480 { Title = "Beta" } with
                | AppRunner.Ok _ -> ()
                | AppRunner.Err e -> failwithf "current window: %s" e)
        holds "current window" worker 0))

run "contents and deletion survive a cold mount" (fun () ->
    let backend = newBackend ()
    using (Some (format backend)) (fun world ->
        let alpha, _ = pair world
        create world newPrivate "Gamma"
        let gamma = start world "Gamma"
        stamp gamma 3
        world.Retire gamma
        let stale = entry world "Gamma"
        invoke world "Gamma" "Delete" [||]
        equal "deleted" false (Array.contains "Gamma" (labels world))
        equal "volumes left" 4 world.Volumes.Length
        refuseOpen world "deleted entry" stale
        holds "alpha after deletion" alpha 1)
    using (Some (remount backend)) (fun world ->
        equal "machines" [| "Alpha"; "Beta" |] (labels world |> Array.skip 1 |> Array.sort)
        let alpha = start world "Alpha"
        let beta = start world "Beta"
        holds "alpha, cold" alpha 1
        holds "beta, cold" beta 2
        // A new machine must not inherit an identity from an earlier boot.
        create world newPrivate "Gamma"
        holds "gamma again" (start world "Gamma") 0))

run "mark" (fun () ->
    using (Some (format (newBackend ()))) (fun world ->
        create world newPrivate "Alpha"
        create world newPrivate "Beta"
        let marked name = (machine world name).Mark.Contains "Payroll"
        equal "before" (false, false) (marked "Alpha", marked "Beta")
        invoke world "Alpha" "Mark" [| "Payroll" |]
        equal "after" (true, false) (marked "Alpha", marked "Beta")))

run "disposable machines keep nothing" (fun () ->
    let backend = newBackend ()
    using (Some (format backend)) (fun world ->
        create world newPrivate "Alpha"
        let own = start world "Alpha"
        stamp own 1
        let volumes = world.Volumes
        create world newDisposable "Scratch"
        create world newDisposable "Spare"
        let scratch = start world "Scratch"
        equal "mode" AppRunner.Disposable scratch.Grant.Request.Profile.Mode
        holds "scratch starts blank" scratch 0
        stamp scratch 4
        holds "spare does not see scratch" (start world "Spare") 0
        holds "alpha does not see scratch" own 1
        world.Retire scratch
        revoked "scratch after exit" scratch
        equal "no durable volumes" volumes world.Volumes)
    using (Some (remount backend)) (fun world ->
        equal "after cold mount" [| "Alpha" |] (labels world |> Array.skip 1)))

run "failed spawn rolls back new volumes only" (fun () ->
    using (Some (format (newBackend ()))) (fun world ->
        create world newPrivate "Alpha"
        world.SpawnFails <- true
        refuseOpen world "first spawn" (entry world "Alpha")
        // The failure must come from the worker, after its volumes were provisioned.
        equal "spawn attempted" 1 world.SpawnFailures
        equal "rolled back" [||] world.Volumes
        world.SpawnFails <- false
        let first = start world "Alpha"
        holds "recovers blank" first 0
        stamp first 1
        world.Retire first
        let volumes = world.Volumes
        world.SpawnFails <- true
        refuseOpen world "later spawn" (entry world "Alpha")
        equal "later spawn attempted" 2 world.SpawnFailures
        equal "kept" volumes world.Volumes
        world.SpawnFails <- false
        holds "contents survive" (start world "Alpha") 1))

run "no pool allows disposable machines only" (fun () ->
    using None (fun world ->
        match findAction newPrivate (world.Provider.Actions ()) with
        | Some offered -> offered.Invoke [| "Alpha" |] |> rejected "private without a pool"
        | None -> ()
        equal "not listed" false (Array.contains "Alpha" (labels world))
        create world newDisposable "Scratch"
        holds "disposable without a pool" (start world "Scratch") 0))

run "full pool denies storage" (fun () ->
    let pool = format (newBackend ())
    using (Some pool) (fun world ->
        create world newPrivate "Alpha"
        let alpha = start world "Alpha"
        stamp alpha 1
        world.Retire alpha
        let volumes = world.Volumes
        // The largest volume that still fits takes every free block.
        let fits blocks =
            match BlockPool.provisionVolume pool "filler" blocks blocks with
            | BlockPool.Ok _ -> true
            | BlockPool.Err _ -> false
        equal "filled" true (Seq.exists fits (seq { poolBlocks .. -1 .. 1 }))
        // Storage may be refused on creation or on first use, but never replaced by RAM.
        match (action newPrivate (world.Provider.Actions ())).Invoke [| "Beta" |] with
        | Error _ -> equal "refused machine is not listed" false (Array.contains "Beta" (labels world))
        | Ok _ -> refuseOpen world "open without room" (entry world "Beta")
        equal "nothing provisioned" volumes world.Volumes
        holds "existing machine still opens" (start world "Alpha") 1
        BlockPool.uninstallVolume pool "filler" |> mounted "release filler"
        if not (Array.contains "Beta" (labels world)) then create world newPrivate "Beta"
        holds "opens once there is room" (start world "Beta") 0))

run "a closed menu is stale" (fun () ->
    using (Some (format (newBackend ()))) (fun world ->
        create world newPrivate "Alpha"
        create world newPrivate "Beta"
        let beta = start world "Beta"
        stamp beta 2
        let opened = entry world "Alpha"
        let kept =
            [ for label in [ newPrivate; newDisposable ] do
                  yield (label, action label (world.Provider.Actions ()), [| "Gamma" |])
              for label, args in [ ("Mark", [| "Payroll" |]); ("Reset", [||]); ("Delete", [||]) ] do
                  yield (label, action label (machine world "Alpha").Actions, args)
              yield ("Stop", action "Stop" (machine world "Beta").Actions, [||]) ]
        let before = world.ProfileCount, world.Volumes
        world.Live <- false
        refuseOpen world "closed entry" opened
        for label, held, args in kept do held.Invoke args |> rejected ("closed " + label)
        equal "nothing changed" before (world.ProfileCount, world.Volumes)
        equal "nothing stopped" (0, false) (world.Stops.Count, beta.StopRequested)
        holds "running machine unaffected" beta 2))

run "a pin names one medium across cold mounts" (fun () ->
    let backend = newBackend ()
    let saved = ref ("", 0L, "")
    using (Some (format backend)) (fun world ->
        create world newPrivate "Alpha"
        equal "mode" "Persistent" (machine world "Alpha").Mode
        let pin = pinOf world "Alpha"
        saved.Value <- pin
        let alpha = start world "Alpha"
        stamp alpha 1
        invoke world "Alpha" "Stop" [||]
        world.Retire alpha
        resolves "after an ordinary stop" true world pin)
    let pin = saved.Value
    usingWith (Some (remount backend)) mediumB (Some "changed") (fun world ->
        resolves "changed medium" false world pin
        equal "changed medium has its own pin" false (pinOf world "Alpha" = pin)
        holds "changed medium opens directly" (start world "Alpha") 1)
    usingWith (Some (remount backend)) None (Some "unknown") (fun world ->
        resolves "unknown medium" false world pin
        equal "unknown medium pinnable" false (entry world "Alpha").Pinnable
        holds "unknown medium opens directly" (start world "Alpha") 1)
    using (Some (remount backend)) (fun world ->
        match resolve world pin with
        | None -> failwith "same medium: the pin was lost"
        | Some found ->
            let alpha = launchedBy world "pin" (fun () -> found.Open () |> succeeded "open pin")
            holds "same medium" alpha 1
            world.Retire alpha
        invoke world "Alpha" "Reset" [||]
        resolves "after a reset" false world pin))

run "disposable identities do not repeat" (fun () ->
    let saved = ref ("", 0L, "")
    using None (fun world ->
        create world newDisposable "Scratch"
        saved.Value <- pinOf world "Scratch"
        resolves "same boot" true world saved.Value
        equal "nonce stays out of the registry" "d1" (start world "Scratch").Grant.Request.Profile.ProfileId)
    using None (fun world ->
        create world newDisposable "Scratch"
        resolves "next boot" false world saved.Value
        equal "same serial" "d1" (start world "Scratch").Grant.Request.Profile.ProfileId)
    usingWith None mediumA None (fun world ->
        create world newDisposable "Scratch"
        equal "pinnable without a nonce" false (entry world "Scratch").Pinnable
        holds "opens without a nonce" (start world "Scratch") 0))

run "stop cancels windows still opening" (fun () ->
    using None (fun world ->
        create world newDisposable "Scratch"
        let pin = pinOf world "Scratch"
        let first = start world "Scratch"
        world.DeferWindows <- true
        let held = entry world "Scratch"
        held.Open () |> succeeded "defer"
        invoke world "Scratch" "Stop" [||]
        let late name =
            match world.Pending.[0] 640 480 { Title = "late" } with
            | AppRunner.Ok pid -> failwithf "%s: launched %d" name pid
            | AppRunner.Err _ -> equal name 1 world.Workers.Count
        late "while stopping"
        world.Retire first
        late "once stopped"
        world.DeferWindows <- false
        resolves "pin after stop" true world pin
        start world "Scratch" |> ignore))

run "an outside profile is never adopted or touched" (fun () ->
    using (Some (format (newBackend ()))) (fun world ->
        create world newPrivate "Alpha"
        let id = (machine world "Alpha").Id
        let generation = (machine world "Alpha").Generation
        let pin = pinOf world "Alpha"
        let held = entry world "Alpha"
        world.ResetOutside id
        equal "entries" 0 (machine world "Alpha").Entries.Length
        resolves "pin" false world pin
        refuseOpen world "held entry" held
        let outside = launchedBy world "outside" (fun () -> world.LaunchOutside id)
        stamp outside 5
        let before = world.Profile id, world.Volumes
        equal "outside worker is not ours" false (has world "Alpha" "Stop")
        (action "Reset" (machine world "Alpha").Actions).Invoke [||] |> rejected "reset"
        equal "refused reset changes nothing" generation (machine world "Alpha").Generation
        invoke world "Alpha" "Delete" [||]
        equal "deleted" false (Array.contains "Alpha" (labels world))
        equal "outside profile and volumes" before (world.Profile id, world.Volumes)
        equal "outside worker" (false, 0) (outside.StopRequested, world.Stops.Count)
        holds "outside contents" outside 5
        // An id that is already taken is refused, and its profile left as it was.
        world.CreateOutside "d1"
        let taken = world.Profile "d1"
        (action newDisposable (world.Provider.Actions ())).Invoke [| "Scratch" |] |> rejected "taken id"
        equal "taken profile" taken (world.Profile "d1")
        create world newDisposable "Scratch"))

run "deleted machines free their profile slots" (fun () ->
    using (Some (format (newBackend ()))) (fun world ->
        let before = world.ProfileCount, world.BindingCount, world.Volumes
        // More than the registry's limit of 32 profiles for one app.
        for kind in [ newPrivate; newDisposable ] do
            for _ in 1 .. 40 do
                create world kind "Alpha"
                let worker = start world "Alpha"
                holds "reused name starts blank" worker 0
                stamp worker 1
                world.Retire worker
                invoke world "Alpha" "Delete" [||]
                equal "restored" before (world.ProfileCount, world.BindingCount, world.Volumes)))

run "captures from a deleted machine do not reach its namesake" (fun () ->
    using (Some (format (newBackend ()))) (fun world ->
        for kind in [ newPrivate; newDisposable ] do
            create world kind "Alpha"
            let opened, pin = entry world "Alpha", pinOf world "Alpha"
            let held = [ for label in [ "Reset"; "Delete" ] -> label, action label (machine world "Alpha").Actions ]
            world.DeferWindows <- true
            opened.Open () |> succeeded "defer"
            let window = world.Pending.[world.Pending.Count - 1]
            world.DeferWindows <- false
            invoke world "Alpha" "Delete" [||]
            create world kind "Alpha"
            let current = machine world "Alpha"
            let before = current.Id, current.Generation, world.ProfileCount, world.Workers.Count
            refuseOpen world "stale entry" opened
            resolves "stale pin" false world pin
            for label, stale in held do stale.Invoke [||] |> rejected ("stale " + label)
            match window 640 480 { Title = "stale" } with
            | AppRunner.Ok pid -> failwithf "stale window launched %d" pid
            | AppRunner.Err _ -> ()
            let after = machine world "Alpha"
            equal "namesake untouched" before (after.Id, after.Generation, world.ProfileCount, world.Workers.Count)
            let worker = start world "Alpha"
            holds "namesake opens" worker 0
            world.Retire worker
            invoke world "Alpha" "Delete" [||]))

run "only an inactive, exact and current profile retires" (fun () ->
    using None (fun world ->
        let id = "outside"
        world.CreateOutside id
        world.CreateOutside "other"
        world.CreateOutside "default"
        let count = world.ProfileCount
        let first = world.Token id
        equal "active" false (world.RetireProfile (id, first))
        world.Deactivate id
        equal "foreign token" false (world.RetireProfile (id, world.Token "other"))
        world.ResetOutside id
        equal "stale token" false (world.RetireProfile (id, first))
        world.Deactivate "default"
        equal "default" false (world.RetireProfile ("default", world.Token "default"))
        equal "refusals remove nothing" count world.ProfileCount
        let second = world.Token id
        let generation = world.Profile id |> Option.map fst
        equal "current token" true (world.RetireProfile (id, second))
        equal "removed" (None, count - 1) (world.Profile id, world.ProfileCount)
        world.CreateOutside id
        equal "new generation" false (generation = (world.Profile id |> Option.map fst))
        world.Deactivate id
        for old in [ first; second ] do equal "old token" false (world.RetireProfile (id, old))
        equal "new token" true (world.RetireProfile (id, world.Token id))))

printfn "machines nt: all PASS"
