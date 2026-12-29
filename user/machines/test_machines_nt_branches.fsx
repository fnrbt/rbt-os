// Run: dotnet fsi --define:HOST_TEST --exec user/machines/test_machines_nt_branches.fsx
//
// Drives snapshots, branches and trial runs through the MachineProtocol.Provider of
// MachinesNt, over a real AppRunner registry, NtRunner hosts, NtBranches, CowFs and
// BlockPool. The disk is RAM and can lose power or refuse writes. Only the workers are
// simulated: each runs until a test retires it.
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/block_tree.fs" "../../lib/storage/VfsScope.fs" "../../lib/storage/CowFs.fs"
#load "../../services/storage/block_lease.fs" "../../services/storage/block_pool.fs" "../packages/app_runner.fs"
#load "../nt/NtProfile.fs" "../nt/NtFileNames.fs" "../nt/NtFileService.fs" "../nt/NtFileVolume.fs" "../nt/NtBranches.fs" "../nt/NtRunner.fs"
#load "MachineProtocol.fs" "MachinesNt.fs"

open System.Collections.Generic
open BlockClient

let sectors = 4096L
let legacyFileBlocks = 4
let storeBlocks = 1024
let poolBlocks = 4096
let poolVolumes = 32
let storeKey = "/machines/cow"

let notepad = "org.example.notepad"
let paint = "org.example.paint"
let appNames = [| notepad, "Notepad"; paint, "Paint" |]

let equal name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let good name (result: Result<'a, string>) : 'a =
    match result with
    | Ok value -> value
    | Error e -> failwithf "%s: unexpected error: %s" name e

let rejected name (result: Result<string, string>) =
    match result with
    | Ok text -> failwithf "%s: expected refusal, got Ok %A" name text
    | Error e -> if e = "" then failwithf "%s: refused without a reason" name

let pooled name (result: BlockPool.CatalogResult<'a>) : 'a =
    match result with
    | BlockPool.Ok value -> value
    | BlockPool.Err e -> failwithf "%s: unexpected error: %A" name e

// ============================================================================
// A disk that can fail
// ============================================================================

type Disk (initial: Dictionary<int64, byte[]>) =
    // Copies share their arrays, which are therefore replaced and never changed.
    let blocks = Dictionary<int64, byte[]>(initial)
    let mutable writes = 0
    let mutable budget = -1
    let mutable lands = false
    let mutable metaFaults = 0

    /// The block holds a copy of the metadata of a machine: "NTMC".
    let isMeta (data: byte[]) (at: int) =
        let copy p = data.[at + p] = 0x4Euy && data.[at + p + 1] = 0x54uy && data.[at + p + 2] = 0x4Duy && data.[at + p + 3] = 0x43uy
        copy 0 || copy 2048

    let store block (data: byte[]) at = blocks.[block] <- Array.sub data at BlockLease.BlockSize

    let backend : BlockLease.BlockBackend =
        { TotalBlocks = int64 poolBlocks
          ReadBlock = fun block data at ->
              match blocks.TryGetValue block with
              | true, found -> Array.blit found 0 data at BlockLease.BlockSize
              | _ -> Array.fill data at BlockLease.BlockSize 0uy
              true
          WriteBlock = fun block data at ->
              if budget = 0 then
                  if lands then store block data at
                  lands <- false
                  false
              elif metaFaults > 0 && isMeta data at then
                  metaFaults <- metaFaults - 1
                  if lands then store block data at
                  false
              else
                  if budget > 0 then budget <- budget - 1
                  writes <- writes + 1
                  store block data at
                  true
          Flush = fun () -> budget <> 0 }

    new () = Disk (Dictionary<int64, byte[]>())

    member _.Backend = backend
    member _.Copy () = Disk (blocks)
    member _.Writes = writes
    /// Writes that succeed before the power fails, or -1.
    member _.Budget with set value = budget <- value
    /// The first write to fail reaches the disk all the same.
    member _.Lands with set value = lands <- value
    /// How many of the next metadata writes fail. Everything else goes on.
    member _.MetaFaults with get () = metaFaults and set value = metaFaults <- value
    member _.MetaBlocks = [| for item in blocks do if isMeta item.Value 0 then yield item.Key |]
    member _.Damage (block: int64) (at: int) =
        let data = Array.copy blocks.[block]
        data.[at] <- data.[at] ^^^ 0xFFuy
        blocks.[block] <- data

let format (disk: Disk) = BlockPool.formatAndOpen disk.Backend poolVolumes |> pooled "format"
/// Not the exclusive mount: losing power while the pool itself creates or deletes a
/// volume can leave one without a name, which that mount refuses.
let mount (disk: Disk) = BlockPool.mountAndOpen disk.Backend |> pooled "mount"

// ============================================================================
// Controlled workers over real storage
// ============================================================================

type Window = { Title: string }

type Grant =
    { Request: AppRunner.LaunchRequest
      Disk: Device
      /// The app's view of its machine. None for storage outside the branch store.
      View: CowFs.Volume option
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
    | Pair of NtProfile.Binding * NtProfile.Binding
    | Machine of (AppRunner.LaunchRequest -> int64 -> Result<NtBranches.Lease, string>)

let memory (blockSize: int) (blocks: int64) : Device =
    let data = Dictionary<int64, byte[]> ()
    { Capacity = blocks
      BlockSize = blockSize
      Writable = true
      IsLive = fun () -> true
      Read = fun block buffer ->
          match data.TryGetValue block with
          | true, found -> Array.blit found 0 buffer 0 blockSize
          | _ -> Array.fill buffer 0 blockSize 0uy
          Ok ()
      Write = fun block buffer ->
          data.[block] <- Array.copy buffer
          Ok ()
      Flush = fun () -> Ok () }

/// One boot: a new registry, hosts and provider, over a catalog that may be older.
/// Without branches, the provider makes machines as it did before there was a store.
type World (pool: BlockPool.Catalog, branched: bool, storeFails: bool) =
    let reg : AppRunner.Registry<Window, int> = AppRunner.createRegistry ()
    let bindings = Dictionary<string * string, Binding> ()
    let workers = ResizeArray<Worker> ()
    let pending = ResizeArray<int -> int -> Window -> AppRunner.ArResult<int>> ()
    // Broken Operations contracts. Recorded, since NtRunner catches exceptions.
    let faults = ResizeArray<string> ()
    let mutable live = true
    let mutable spawnFails = false
    let mutable deferWindows = false
    let mutable joinRetires = false
    let mutable opens = 0
    let mutable opened : NtBranches.Store option = None

    let branches =
        MachinesNt.branches (fun () ->
            opens <- opens + 1
            if storeFails then Error "injected fault"
            else
                match NtBranches.openStore pool storeBlocks with
                | Ok store ->
                    opened <- Some store
                    Ok store
                | Error e -> Error e)

    let bound appId profileId =
        match bindings.TryGetValue ((appId, profileId)) with
        | true, found -> Some found
        | _ -> None

    // As NtRunner.bindProfile and bindMachine, which HOST_TEST omits.
    let bind appId profileId : bool =
        if Option.isSome (bound appId profileId) then false
        else
            match NtProfile.bind sectors reg pool appId profileId, NtProfile.bindFiles legacyFileBlocks reg pool appId profileId with
            | Some disk, Some files ->
                bindings.[(appId, profileId)] <- Pair (disk, files)
                true
            | _ -> false

    let bindMachine appId profileId acquire : bool =
        if Option.isSome (bound appId profileId) then false
        else
            bindings.[(appId, profileId)] <- Machine acquire
            true

    let ready appId profileId : bool =
        match bound appId profileId with
        | Some (Pair (disk, files)) -> NtProfile.ready disk && NtProfile.ready files
        | Some (Machine _) -> true
        | None -> false

    let closeBinding binding =
        match binding with
        | Pair (disk, files) ->
            NtProfile.close files
            NtProfile.close disk
        | Machine _ -> ()

    // As NtRunner.forgetRetiredProfile.
    let forget appId profileId : unit =
        if Option.isSome (AppRunner.getProfile reg appId profileId) then faults.Add "forget of a live profile"
        match bound appId profileId with
        | Some binding ->
            bindings.Remove ((appId, profileId)) |> ignore
            closeBinding binding
        | None -> ()

    // The routing of NtRunner: a bound machine serves both modes, and RAM never
    // replaces storage that a private launch was promised.
    let createStore (req: AppRunner.LaunchRequest) : Store option =
        match bound req.App.AppId req.Profile.ProfileId, req.Profile.Mode with
        | Some (Machine acquire), _ ->
            Some
                { Lease = None
                  Attach = fun req ->
                      match acquire req sectors with
                      | Error _ -> None
                      | Ok lease ->
                          Some { Request = req; Disk = lease.Disk; View = Some lease.View; Commit = ignore; End = lease.Release } }
        | _, AppRunner.Disposable ->
            let disk = memory 512 sectors
            Some { Lease = None
                   Attach = fun req -> Some { Request = req; Disk = disk; View = None; Commit = ignore; End = ignore } }
        | Some (Pair (disk, files)), AppRunner.PrivatePersistent ->
            Some
                { Lease = None
                  Attach = fun req ->
                      NtProfile.attachPair disk files req
                      |> Option.map (fun pair ->
                          { Request = req; Disk = pair.Disk; View = None; Commit = pair.Commit; End = pair.EndLease }) }
        | None, AppRunner.PrivatePersistent -> None

    let attach (store: Store) (req: AppRunner.LaunchRequest) : Grant option =
        if Option.isSome store.Lease then faults.Add "attach to a leased store"
        store.Lease <- store.Attach req
        store.Lease

    let detach (store: Store) =
        match store.Lease with
        | Some lease ->
            if workers.Exists (fun w -> not w.Exited && obj.ReferenceEquals (w.Grant, lease)) then
                faults.Add "detach under a running worker"
            store.Lease <- None
            lease.End ()
        | None -> faults.Add "detach without a lease"

    let operations : NtRunner.Operations<unit, Window, Store, Grant, Worker, int> =
        { CreateStore = createStore
          Attach = attach
          Interrupt = ignore
          Detach = detach
          CloseStore = fun store -> if Option.isSome store.Lease then faults.Add "leased store closed"
          Launch = fun execution ->
              if spawnFails then None
              else
                  let worker = { Pid = 100 + workers.Count; Grant = execution.Disk; StopRequested = false; Exited = false }
                  workers.Add worker
                  execution.Disk.Commit ()
                  Some worker
          Identity = fun worker -> worker.Pid
          Alive = fun worker -> not worker.Exited
          Stop = fun worker -> worker.StopRequested <- true
          Join = fun worker ->
              if joinRetires then worker.Exited <- true
              worker.Exited }

    let hosts = appNames |> Array.map (fun (appId, name) -> NtRunner.openHost operations () (NtRunner.manifest appId name))

    let openWindow (title: string) (start: int -> int -> Window -> AppRunner.ArResult<int>) : Result<string, string> =
        if deferWindows then
            pending.Add start
            Ok "opening"
        else
            match start 640 480 { Title = title } with
            | AppRunner.Ok pid -> Ok (string pid)
            | AppRunner.Err e -> Error e

    let install i (appId, name) : MachinesNt.Installed =
        let manifest = NtRunner.manifest appId name
        match AppRunner.registerApp reg (NtRunner.hostRunner hosts.[i]) manifest with
        | AppRunner.Err e -> failwithf "register: %s" e
        | AppRunner.Ok _ -> ()
        { Manifest = manifest
          MediaId = Some ("medium-" + name)
          Bind = bind appId
          BindMachine = bindMachine appId
          Ready = ready appId
          Forget = forget appId
          Workers = fun token -> NtRunner.profileWorkers hosts.[i] token
          Stop = fun token -> NtRunner.stopProfile hosts.[i] token }

    let provider : MachineProtocol.Provider =
        MachinesNt.provide reg (Some pool) (Array.mapi install appNames) (Some "boot")
            (if branched then Some branches else None) (fun () -> live) openWindow

    let profileOk what (result: AppRunner.ArResult<'a>) =
        match result with
        | AppRunner.Ok _ -> ()
        | AppRunner.Err e -> failwithf "%s: %s" what e

    member _.Provider = provider
    member _.Workers = workers
    member _.Pending = pending
    member _.Opens = opens
    member _.Live with set value = live <- value
    member _.SpawnFails with set value = spawnFails <- value
    member _.DeferWindows with set value = deferWindows <- value

    /// Every root, true for a writable one.
    member _.Roots : (string * bool)[] =
        match opened with
        | Some store -> NtBranches.list store |> good "list" |> Array.sort
        | None -> [||]
    member _.AddRoot name =
        match opened with
        | Some store -> NtBranches.create store name |> good "add root"
        | None -> failwith "the store is not open"

    /// Pool volumes under a prefix.
    member _.Volumes (prefix: string) =
        BlockPool.listEntries pool
        |> Array.map (fun entry -> entry.Name)
        |> Array.filter (fun name -> name.StartsWith prefix)
        |> Array.sort

    member _.Profile appId profileId = AppRunner.getProfile reg appId profileId
    member _.Deactivate appId profileId = AppRunner.setProfileActive reg appId profileId false |> profileOk "deactivate"
    // Another registry owner, acting behind the provider's back.
    member _.ResetOutside appId profileId = AppRunner.resetProfile reg appId profileId |> profileOk "outside reset"
    member _.LaunchOutside appId profileId = AppRunner.launch reg appId profileId 640 480 { Title = "Outside" }
    member _.TryOutside appId profileId = AppRunner.launchDisposable reg appId profileId 640 480 { Title = "Outside" }

    member _.Retire (worker: Worker) =
        worker.Exited <- true
        for host in hosts do NtRunner.pumpHost host

    member _.Close () =
        joinRetires <- true
        for host in hosts do NtRunner.closeHost host
        MachinesNt.closeBranches branches
        MachinesNt.closeBranches branches
        for binding in bindings.Values do closeBinding binding
        equal "operation contracts" [] (List.ofSeq faults)

// ============================================================================
// The provider as its menu sees it
// ============================================================================

let names (world: World) = world.Provider.Instances () |> Array.skip 1 |> Array.map (fun instance -> instance.Label)

let machine (world: World) name : MachineProtocol.Instance =
    match world.Provider.Instances () |> Array.filter (fun instance -> instance.Label = name) with
    | [| found |] -> found
    | found -> failwithf "%d machines named %s" found.Length name

let findAction label (actions: MachineProtocol.Action[]) = actions |> Array.tryFind (fun action -> action.Label = label)

let action (world: World) name label : MachineProtocol.Action =
    let actions = (machine world name).Actions
    match findAction label actions with
    | Some found -> found
    | None -> failwithf "%s: no action %A in %A" name label (actions |> Array.map (fun a -> a.Label))

let has world name label = Option.isSome (findAction label (machine world name).Actions)

let findEntry (world: World) name label =
    (machine world name).Entries |> Array.tryFind (fun entry -> entry.Label = label)

let entry world name label : MachineProtocol.Entry =
    match findEntry world name label with
    | Some found -> found
    | None -> failwithf "%s: no entry %s" name label

let tryCreate (world: World) name =
    match findAction "New private" (world.Provider.Actions ()) with
    | Some found -> found.Invoke [| name |]
    | None -> Error "not offered"

let create world name = tryCreate world name |> good ("create " + name) |> ignore
let invoke world name label args = (action world name label).Invoke args |> good (label + " " + name) |> ignore

let openEntry (world: World) name (found: MachineProtocol.Entry) : Worker =
    let before = world.Workers.Count
    found.Open () |> good ("open " + name) |> ignore
    equal (name + " workers started") (before + 1) world.Workers.Count
    world.Workers.[before]

let start world name label = openEntry world (name + "/" + label) (entry world name label)

let refuseOpen (world: World) name (found: MachineProtocol.Entry) =
    let before = world.Workers.Count, world.Roots
    found.Open () |> rejected name
    equal (name + " leaves nothing") before (world.Workers.Count, world.Roots)

/// What a stored pin names, and how MachineServer finds it again.
let pinOf world name label =
    let found, app = machine world name, entry world name label
    equal (name + " pinnable") true app.Pinnable
    found.Id, found.Generation, app.Id

let resolves (world: World) (id, generation, entryId) =
    world.Provider.Instances ()
    |> Array.exists (fun instance ->
        instance.Id = id && instance.Generation = generation
        && instance.Entries |> Array.exists (fun app -> app.Id = entryId && app.Pinnable))

let controls = [ "Snapshot"; "Rollback"; "Branch"; "Branch snapshot"; "Delete snapshot" ]
let argsOf label = if label = "Branch" || label = "Branch snapshot" then [| "Copy" |] else [||]

// ============================================================================
// Storage as a worker sees it
// ============================================================================

/// Seed zero is blank.
let sectorOf (block: int64) seed = Array.init 512 (fun i -> if seed = 0 then 0uy else byte (1 + (seed * 37 + int block + i) % 251))
let noteOf seed = Array.init 5000 (fun i -> byte (1 + (seed * 41 + i) % 253))
let places = [ 5L; sectors - 1L ]
let notePath (worker: Worker) = [| "note-" + worker.Grant.Request.App.AppId |]

let stamp (worker: Worker) seed =
    for block in places do equal "write" (Ok ()) (worker.Grant.Disk.Write block (sectorOf block seed))
    match worker.Grant.View with
    | None -> ()
    | Some view ->
        match CowFs.writeFile view (notePath worker) (noteOf seed) with
        | VfsScope.Ok () -> ()
        | VfsScope.Err e -> failwithf "write note: %A" e

/// The one seed whose contents fill the app's disk and file.
let seedOf name (worker: Worker) : int =
    let matches seed =
        places |> List.forall (fun block ->
            // Start dirty, so a read that does nothing cannot pass as zeros.
            let data = Array.create 512 0xFFuy
            equal (name + " read") (Ok ()) (worker.Grant.Disk.Read block data)
            data = sectorOf block seed)
        && (match worker.Grant.View with
            | None -> true
            | Some view ->
                match CowFs.readFile view (notePath worker) with
                | VfsScope.Ok data -> seed <> 0 && data = noteOf seed
                | VfsScope.Err VfsScope.NotFound -> seed = 0
                | VfsScope.Err e -> failwithf "%s: read note: %A" name e)
    match List.tryFind matches [ 0 .. 9 ] with
    | Some seed -> seed
    | None -> failwithf "%s: contents are mixed or unknown" name

let holds name worker seed = equal (name + " contents") seed (seedOf name worker)

let revoked name (worker: Worker) =
    equal (name + " live") false (worker.Grant.Disk.IsLive ())
    equal (name + " write") (Error Revoked) (worker.Grant.Disk.Write 5L (sectorOf 5L 9))

/// Run an app of a machine once, to read or change what it keeps.
let visit (world: World) name label (action: Worker -> 'a) : 'a =
    let worker = start world name label
    let result = action worker
    world.Retire worker
    result

let keeps world name label seed = visit world name label (fun worker -> holds (name + "/" + label) worker seed)
let put world name label seed = visit world name label (fun worker -> stamp worker seed)

/// Every root belongs to a listed machine: one each, and one for each snapshot. Only
/// for worlds without older machines.
let accounted what (world: World) =
    let expected =
        world.Provider.Instances ()
        |> Array.filter (fun instance -> instance.Mode = "Persistent")
        |> Array.sumBy (fun instance -> if Option.isSome (findAction "Delete snapshot" instance.Actions) then 2 else 1)
    if world.Roots.Length <> expected then failwithf "%s: %d roots are named, but there are %A" what expected world.Roots

// ============================================================================
// Cases
// ============================================================================

let run name (test: unit -> unit) =
    try test () with e -> failwithf "%s: %s" name e.Message
    printfn "%s PASS" name

let withWorld pool branched storeFails (test: World -> unit) =
    let world = World (pool, branched, storeFails)
    test world
    world.Close ()
    for worker in world.Workers do
        if Option.isSome worker.Grant.View then revoked "after close" worker

let using pool test = withWorld pool true false test
let fresh test = using (format (Disk ())) test

/// Alpha holds 2 in both apps, and its snapshot 1.
let prepare (world: World) =
    create world "Alpha"
    for app in [ "Notepad"; "Paint" ] do put world "Alpha" app 1
    invoke world "Alpha" "Snapshot" [||]
    for app in [ "Notepad"; "Paint" ] do put world "Alpha" app 2

run "the store is created on first need, and opened once" (fun () ->
    let disk = Disk ()
    using (format disk) (fun world ->
        world.Provider.Instances () |> ignore
        (findAction "New disposable" (world.Provider.Actions ())).Value.Invoke [| "Scratch" |] |> good "disposable" |> ignore
        equal "no Try in a disposable machine" 2 (machine world "Scratch").Entries.Length
        for label in controls do equal ("disposable offers " + label) false (has world "Scratch" label)
        equal "not opened" (0, [||]) (world.Opens, world.Volumes storeKey)
        create world "Alpha"
        create world "Beta"
        equal "opened" (1, [| storeKey |]) (world.Opens, world.Volumes storeKey)
        put world "Alpha" "Notepad" 1
        keeps world "Beta" "Notepad" 0
        equal "no volumes of their own" [||] (Array.append (world.Volumes "/nt/") (world.Volumes "/wf/"))
        accounted "two machines" world)
    using (mount disk) (fun world ->
        equal "opened at boot" 1 world.Opens
        equal "machines" [| "Alpha"; "Beta" |] (Array.sort (names world))
        keeps world "Alpha" "Notepad" 1
        keeps world "Beta" "Notepad" 0))

run "a rollback returns every app and revokes the generation" (fun () ->
    fresh (fun world ->
        create world "Alpha"
        equal "first controls" [ true; false; true; false; false ] (controls |> List.map (has world "Alpha"))
        // Both apps use the machine at once, and neither may be cut off by a control.
        let first, second = start world "Alpha" "Notepad", start world "Alpha" "Paint"
        stamp first 1
        stamp second 3
        for label in controls do equal ("running offers " + label) false (has world "Alpha" label)
        world.Retire first
        equal "one still runs" false (has world "Alpha" "Snapshot")
        world.Retire second
        invoke world "Alpha" "Snapshot" [||]
        put world "Alpha" "Notepad" 2
        put world "Alpha" "Paint" 4

        let id, generation, _ as pin = pinOf world "Alpha" "Notepad"
        let held, heldTry = entry world "Alpha" "Notepad", entry world "Alpha" "Try Paint"
        let before = world.Roots
        invoke world "Alpha" "Rollback" [||]
        let after = machine world "Alpha"
        equal "same machine" id after.Id
        equal "generation advanced" true (after.Generation > generation)
        equal "old pin" false (resolves world pin)
        refuseOpen world "old entry" held
        refuseOpen world "old trial" heldTry
        keeps world "Alpha" "Notepad" 1
        keeps world "Alpha" "Paint" 3
        equal "the root was replaced" 1 (Array.except before world.Roots).Length
        equal "the snapshot is the same" 1 (Array.filter (fun (_, writable) -> not writable) (Array.filter (fun r -> Array.contains r before) world.Roots)).Length
        accounted "after a rollback" world

        // The snapshot is still there, and unchanged by what ran since.
        put world "Alpha" "Notepad" 5
        invoke world "Alpha" "Rollback" [||]
        keeps world "Alpha" "Notepad" 1))

run "a new snapshot replaces the old one but not the pins" (fun () ->
    fresh (fun world ->
        create world "Alpha"
        put world "Alpha" "Notepad" 1
        let pin = pinOf world "Alpha" "Notepad"
        let unaware = action world "Alpha" "Snapshot"
        equal "nothing to destroy" false unaware.Destructive
        invoke world "Alpha" "Snapshot" [||]
        equal "replaces" true (action world "Alpha" "Snapshot").Destructive
        unaware.Invoke [||] |> rejected "snapshot chosen before there was one"
        put world "Alpha" "Notepad" 2
        let held = [ for label in "Reset" :: "Delete" :: controls -> label, action world "Alpha" label ]
        invoke world "Alpha" "Snapshot" [||]
        let before = world.Roots
        for label, stale in held do stale.Invoke (argsOf label) |> rejected ("stale " + label)
        equal "nothing changed" (before, [| "Alpha" |]) (world.Roots, names world)
        equal "pin kept" true (resolves world pin)
        accounted "one snapshot" world
        put world "Alpha" "Notepad" 3
        invoke world "Alpha" "Rollback" [||]
        keeps world "Alpha" "Notepad" 2
        invoke world "Alpha" "Delete snapshot" [||]
        for label in [ "Rollback"; "Branch snapshot"; "Delete snapshot" ] do equal label false (has world "Alpha" label)
        keeps world "Alpha" "Notepad" 2
        equal "one root" 1 world.Roots.Length))

run "branches are machines of their own" (fun () ->
    let disk = Disk ()
    using (format disk) (fun world ->
        prepare world
        invoke world "Alpha" "Mark" [| "Payroll" |]
        for bad in [ "Alpha"; ""; "a/b"; " x" ] do
            (action world "Alpha" "Branch").Invoke [| bad |] |> rejected (sprintf "branch named %A" bad)
        invoke world "Alpha" "Branch" [| "Now" |]
        invoke world "Alpha" "Branch snapshot" [| "Then" |]
        equal "marks" [| "Payroll"; "Payroll" |] [| (machine world "Now").Mark; (machine world "Then").Mark |]
        equal "a branch has no snapshot" false (has world "Now" "Rollback")
        equal "own ids" 3 (names world |> Array.map (fun name -> (machine world name).Id) |> Array.distinct).Length
        // All three run at once.
        let running = [ for name, seed in [ "Alpha", 2; "Now", 2; "Then", 1 ] -> start world name "Paint", seed ]
        for worker, seed in running do holds "branch" worker seed
        running |> List.iteri (fun i (worker, _) -> stamp worker (5 + i))
        running |> List.iteri (fun i (worker, _) -> holds "own changes" worker (5 + i))
        for worker, _ in running do world.Retire worker
        invoke world "Alpha" "Delete" [||]
        accounted "source deleted" world)
    using (mount disk) (fun world ->
        equal "machines" [| "Now"; "Then" |] (Array.sort (names world))
        keeps world "Now" "Paint" 6
        keeps world "Then" "Paint" 7
        keeps world "Now" "Notepad" 2
        keeps world "Then" "Notepad" 1))

run "a branch gets no more than its source" (fun () ->
    fresh (fun world ->
        create world "Alpha"
        world.Deactivate notepad (machine world "Alpha").Id
        invoke world "Alpha" "Branch" [| "Copy" |]
        let profile app = (world.Profile app (machine world "Copy").Id).Value
        equal "activity" (false, true) ((profile notepad).Active, (profile paint).Active)
        for app in [ notepad; paint ] do
            equal "capabilities and network" ([||], "off") ((profile app).GrantedCaps, (profile app).NetPolicy)
        refuseOpen world "inactive app" (entry world "Copy" "Notepad")
        refuseOpen world "inactive app's trial" (entry world "Copy" "Try Notepad")
        keeps world "Copy" "Paint" 0))

run "a trial starts from the machine and keeps nothing" (fun () ->
    fresh (fun world ->
        create world "Alpha"
        put world "Alpha" "Notepad" 1
        let before = world.Roots
        equal "pinnable" false (entry world "Alpha" "Try Notepad").Pinnable
        let first = start world "Alpha" "Try Notepad"
        equal "mode" AppRunner.Disposable first.Grant.Request.Profile.Mode
        holds "trial" first 1
        stamp first 2
        let second = start world "Alpha" "Try Notepad"
        holds "another trial" second 1
        equal "a copy each" (before.Length + 2) world.Roots.Length
        for label in "Reset" :: "Delete" :: controls do equal ("trial runs, offers " + label) false (has world "Alpha" label)

        // The machine itself can still be used, but not copied meanwhile.
        let held = entry world "Alpha" "Try Paint"
        let own = start world "Alpha" "Notepad"
        holds "machine" own 1
        stamp own 3
        equal "trial offered while in use" None (findEntry world "Alpha" "Try Paint" |> Option.map (fun e -> e.Id))
        refuseOpen world "trial of a machine in use" held
        refuseOpen world "second own instance" (entry world "Alpha" "Notepad")
        world.Retire first
        world.Retire second
        equal "copies deleted" before world.Roots
        revoked "ended trial" first
        world.Retire own

        // Stop reaches trials too, and the copy goes once the worker has retired.
        let third = start world "Alpha" "Try Notepad"
        holds "latest contents" third 3
        invoke world "Alpha" "Stop" [||]
        equal "asked to stop" true third.StopRequested
        revoked "stopping trial" third
        equal "stopping offers Snapshot" false (has world "Alpha" "Snapshot")
        world.Retire third
        equal "stopped trial" before world.Roots
        keeps world "Alpha" "Notepad" 3

        world.SpawnFails <- true
        refuseOpen world "failed trial" (entry world "Alpha" "Try Notepad")
        refuseOpen world "failed launch" (entry world "Alpha" "Notepad")
        world.SpawnFails <- false
        keeps world "Alpha" "Notepad" 3))

run "held controls are refused while busy, stopping or closed" (fun () ->
    fresh (fun world ->
        prepare world
        let held = [ for label in "Reset" :: "Delete" :: controls -> label, action world "Alpha" label ]
        let before = world.Roots, names world
        let refuse what =
            for label, stale in held do stale.Invoke (argsOf label) |> rejected (what + " " + label)
            equal (what + " changes nothing") before (world.Roots, names world)
        let worker = start world "Alpha" "Paint"
        refuse "running"
        invoke world "Alpha" "Stop" [||]
        refuse "stopping"
        world.Retire worker
        // A closed menu lists nothing, so look again once it is back.
        world.Live <- false
        for label, stale in held do stale.Invoke (argsOf label) |> rejected ("closed " + label)
        world.Live <- true
        equal "closed changes nothing" before (world.Roots, names world)
        keeps world "Alpha" "Paint" 2))

run "delayed windows are checked again" (fun () ->
    fresh (fun world ->
        prepare world
        world.DeferWindows <- true
        let defer label =
            (entry world "Alpha" label).Open () |> good "defer" |> ignore
            world.Pending.[world.Pending.Count - 1]
        let refuse what (window: int -> int -> Window -> AppRunner.ArResult<int>) =
            let before = world.Workers.Count, world.Roots
            match window 640 480 { Title = what } with
            | AppRunner.Ok pid -> failwithf "%s: launched %d" what pid
            | AppRunner.Err _ -> equal (what + " leaves nothing") before (world.Workers.Count, world.Roots)
        let own, trial = defer "Notepad", defer "Try Notepad"
        world.DeferWindows <- false
        let busy = start world "Alpha" "Paint"
        refuse "trial of a machine in use" trial
        world.Retire busy
        invoke world "Alpha" "Rollback" [||]
        refuse "own app after a rollback" own
        refuse "trial after a rollback" trial))

run "a replaced profile gets no root" (fun () ->
    fresh (fun world ->
        prepare world
        let id = (machine world "Alpha").Id
        let held = [ for label in controls -> label, action world "Alpha" label ]
        let before = world.Roots
        world.ResetOutside notepad id
        for label in controls do equal ("offers " + label) false (has world "Alpha" label)
        for label, stale in held do stale.Invoke (argsOf label) |> rejected ("replaced " + label)
        for launch in [ world.LaunchOutside; world.TryOutside ] do
            match launch notepad id with
            | AppRunner.Ok pid -> failwithf "outside launch %d got the machine" pid
            | AppRunner.Err _ -> ()
        equal "roots" before world.Roots
        keeps world "Alpha" "Paint" 2
        invoke world "Alpha" "Delete" [||]
        equal "deleted" ([||], [||]) (names world, world.Roots)))

run "reset and delete leave no roots" (fun () ->
    fresh (fun world ->
        prepare world
        let pin = pinOf world "Alpha" "Notepad"
        invoke world "Alpha" "Reset" [||]
        equal "old pin" false (resolves world pin)
        equal "one new root" 1 world.Roots.Length
        equal "no snapshot" false (has world "Alpha" "Rollback")
        for app in [ "Notepad"; "Paint" ] do keeps world "Alpha" app 0
        for _ in 1 .. 3 do
            invoke world "Alpha" "Branch" [| "Copy" |]
            put world "Copy" "Notepad" 4
            invoke world "Copy" "Snapshot" [||]
            invoke world "Copy" "Delete" [||]
            equal "copy gone" ([| "Alpha" |], 1) (names world, world.Roots.Length)
        invoke world "Alpha" "Delete" [||]
        equal "all gone" ([||], [||], [||]) (names world, world.Roots, world.Volumes "/machines/nt/")))

run "an older machine moves to the store when it is reset" (fun () ->
    let disk = Disk ()
    withWorld (format disk) false false (fun world ->
        for name in [ "Alpha"; "Beta" ] do
            create world name
            put world name "Notepad" 1)
    let volumes (world: World) = (world.Volumes "/nt/").Length, (world.Volumes "/wf/").Length
    withWorld (mount disk) true true (fun world ->
        // No store can be made: a reset still works, where the machine is.
        invoke world "Beta" "Reset" [||]
        keeps world "Beta" "Notepad" 0
        for label in controls do equal ("not moved, offers " + label) false (has world "Beta" label)
        put world "Beta" "Notepad" 2)
    using (mount disk) (fun world ->
        equal "store untouched" (0, [||]) (world.Opens, world.Volumes storeKey)
        keeps world "Alpha" "Notepad" 1
        equal "old volumes" (2, 2) (volumes world)
        equal "no trial" None (findEntry world "Alpha" "Try Notepad" |> Option.map (fun e -> e.Id))
        for label in controls do equal ("older machine offers " + label) false (has world "Alpha" label)
        let pin = pinOf world "Alpha" "Notepad"
        world.Deactivate paint (machine world "Alpha").Id
        invoke world "Alpha" "Reset" [||]
        equal "old pin" false (resolves world pin)
        equal "only Beta's volumes" (1, 1) (volumes world)
        equal "still inactive" false (world.Profile paint (machine world "Alpha").Id).Value.Active
        keeps world "Alpha" "Notepad" 0
        put world "Alpha" "Notepad" 3
        invoke world "Alpha" "Snapshot" [||]
        keeps world "Beta" "Notepad" 2)
    using (mount disk) (fun world ->
        keeps world "Alpha" "Notepad" 3
        equal "snapshot kept" true (has world "Alpha" "Rollback")
        equal "Beta stays as it was" false (has world "Beta" "Snapshot")))

run "without the store nothing starts afresh" (fun () ->
    let disk = Disk ()
    using (format disk) prepare
    withWorld (mount disk) true true (fun world ->
        equal "state" "Storage unavailable" (machine world "Alpha").State
        for label in "Reset" :: "Delete" :: controls do equal ("offers " + label) false (has world "Alpha" label)
        equal "no trial" None (findEntry world "Alpha" "Try Notepad" |> Option.map (fun e -> e.Id))
        refuseOpen world "unavailable" (entry world "Alpha" "Notepad")
        tryCreate world "Beta" |> rejected "new machine"
        equal "nothing made" ([| "Alpha" |], 1) (names world, (world.Volumes "/machines/nt/").Length))
    using (mount disk) (fun world ->
        keeps world "Alpha" "Notepad" 2
        invoke world "Alpha" "Rollback" [||]
        keeps world "Alpha" "Notepad" 1))

run "a restart deletes only roots that nothing owns" (fun () ->
    let disk = Disk ()
    using (format disk) prepare
    // The power fails during a trial. The world is dropped as it is.
    let world = World (mount disk, true, false)
    let trial = start world "Alpha" "Try Notepad"
    stamp trial 8
    world.AddRoot "m999-1"
    world.AddRoot "someone-else"
    let id = (machine world "Alpha").Id
    using (mount disk) (fun world ->
        let left = world.Roots |> Array.map fst
        equal "roots left" 3 left.Length
        equal "not ours" true (Array.contains "someone-else" left)
        equal "Alpha's" 2 (left |> Array.filter (fun name -> name.StartsWith (id + "-"))).Length
        keeps world "Alpha" "Notepad" 2
        invoke world "Alpha" "Rollback" [||]
        keeps world "Alpha" "Notepad" 1))

run "either metadata copy is enough" (fun () ->
    let disk = Disk ()
    using (format disk) prepare
    for copy in [ 0; 2048 ] do
        let damaged = disk.Copy ()
        match damaged.MetaBlocks with
        | [| block |] -> damaged.Damage block (copy + 20)
        | found -> failwithf "%d metadata blocks" found.Length
        for boot in 1 .. 2 do
            using (mount damaged) (fun world ->
                accounted (sprintf "copy %d, boot %d" copy boot) world
                keeps world "Alpha" "Notepad" 2)
        using (mount damaged) (fun world ->
            invoke world "Alpha" "Rollback" [||]
            keeps world "Alpha" "Notepad" 1)
    // With both damaged, the machine is not guessed at, and its roots are left alone.
    let damaged = disk.Copy ()
    for copy in [ 0; 2048 ] do damaged.Damage damaged.MetaBlocks.[0] (copy + 20)
    using (mount damaged) (fun world ->
        create world "Beta"
        equal "machines" [| "Beta" |] (names world)
        equal "roots" 3 world.Roots.Length))

run "a refused metadata write changes nothing" (fun () ->
    let disk = Disk ()
    using (format disk) prepare
    // One fault loses the new state. Two also keep the old one from being put back,
    // so the disk may hold either until a later write succeeds.
    for label in [ "Snapshot"; "Rollback"; "Delete snapshot"; "Reset"; "Delete" ] do
        for faults in [ 1; 2 ] do
            for lands in [ false; true ] do
                let what = sprintf "%s, %d faults, lands %b" label faults lands
                let again = disk.Copy ()
                using (mount again) (fun world ->
                    let pin = pinOf world "Alpha" "Notepad"
                    let change = action world "Alpha" label
                    again.Lands <- lands
                    again.MetaFaults <- faults
                    change.Invoke [||] |> rejected what
                    equal (what + ": faults used") 0 again.MetaFaults
                    again.Lands <- false
                    equal (what + ": pin") true (resolves world pin)
                    // Opening the app first settles what the disk holds.
                    for app in [ "Notepad"; "Paint" ] do keeps world "Alpha" app 2
                    accounted what world)
                using (mount again) (fun world ->
                    accounted (what + ", restarted") world
                    keeps world "Alpha" "Notepad" 2
                    invoke world "Alpha" "Rollback" [||]
                    keeps world "Alpha" "Notepad" 1))

// ---- Power loss at every write ----

/// What a machine holds, and what its snapshot does. Reading the latter rolls it back.
let observe world name : (int * int option) option =
    if not (Array.contains name (names world)) then None
    else
        equal (name + " state") "Stopped" (machine world name).State
        let seed () =
            let both = [ for app in [ "Notepad"; "Paint" ] -> visit world name app (seedOf app) ]
            equal (name + " apps agree") both.[0] both.[1]
            both.[0]
        let now = seed ()
        if has world name "Rollback" then
            invoke world name "Rollback" [||]
            Some (now, Some (seed ()))
        else Some (now, None)

let powerLoss label args (allowed: ((int * int option) option * (int * int option) option) list) =
    run (sprintf "power loss during %s" label) (fun () ->
        let disk = Disk ()
        using (format disk) prepare
        let attempt (copy: Disk) budget lands : Result<string, string> * int =
            let world = World (mount copy, true, false)
            let change = action world "Alpha" label
            let before = copy.Writes
            copy.Lands <- lands
            copy.Budget <- budget
            let result = change.Invoke args
            result, copy.Writes - before
        let check what (copy: Disk) =
            // The world that lost its power is never closed.
            copy.Budget <- -1
            copy.Lands <- false
            using (mount copy) (fun world ->
                accounted what world
                let found = observe world "Alpha", observe world "Copy"
                if not (List.contains found allowed) then failwithf "%s: found %A" what found
                // Whatever was left, the machines still work.
                create world "Next"
                keeps world "Next" "Notepad" 0)
        let whole = disk.Copy ()
        let result, writes = attempt whole (-1) false
        result |> good label |> ignore
        check "completed" whole
        // Every run has a disk of its own.
        [| for budget in 0 .. writes - 1 do
               for lands in [ false; true ] do
                   yield budget, lands |]
        |> Array.Parallel.iter (fun (budget, lands) ->
            let what = sprintf "after %d of %d writes, lands %b" budget writes lands
            try
                let copy = disk.Copy ()
                attempt copy budget lands |> ignore
                check what copy
            with e -> failwithf "%s: %s" what e.Message))

let old = Some (2, Some 1)
powerLoss "Snapshot" [||] [ old, None; Some (2, Some 2), None ]
powerLoss "Rollback" [||] [ old, None; Some (1, Some 1), None ]
powerLoss "Delete snapshot" [||] [ old, None; Some (2, None), None ]
powerLoss "Branch" [| "Copy" |] [ old, None; old, Some (2, None) ]
powerLoss "Branch snapshot" [| "Copy" |] [ old, None; old, Some (1, None) ]
powerLoss "Reset" [||] [ old, None; Some (0, None), None ]
powerLoss "Delete" [||] [ old, None; None, None ]

printfn "machines nt branches: all PASS"
