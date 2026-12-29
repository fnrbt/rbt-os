// Run: dotnet fsi --define:HOST_TEST --exec user/nt/test_nt_profile.fsx
//
// Drives NtProfile through a real AppRunner registry, over a real BlockPool on a
// real file. Every request reaches attach from inside a runner callback. A cold
// mount closes the file and starts again with a new catalog and a new registry.
#load "../../lib/storage/BlockClient.fs" "../../services/storage/block_lease.fs" "../../services/storage/block_pool.fs" "../packages/app_runner.fs" "NtProfile.fs"

open System
open System.IO
open BlockClient

let sectors = 33793L
let lastSector = sectors - 1L
let sectorBytes = 512
// The last sector is alone in its 4 KiB block.
let volumeBlocks = 4225
let poolVolumes = 8
// Room for five volumes and the pool's own metadata.
let poolBlocks = 24000

let equal name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let ok name (result: Result<unit, BlockError>) = equal name (Ok ()) result

let accepted name (result: AppRunner.ArResult<'T>) : 'T =
    match result with
    | AppRunner.Ok value -> value
    | AppRunner.Err e -> failwithf "%s: unexpected error: %s" name e

let mounted name (result: BlockPool.CatalogResult<'T>) : 'T =
    match result with
    | BlockPool.Ok value -> value
    | BlockPool.Err e -> failwithf "%s: unexpected error: %A" name e

let run name test =
    test ()
    printfn "%s PASS" name

// ============================================================================
// The disk image
// ============================================================================

let directory = Path.Combine (Path.GetTempPath (), "rbt-nt-profile-" + Guid.NewGuid().ToString("N"))
let image = Path.Combine (directory, "disk.img")

let mutable disk : FileStream option = None
let mutable flushes = 0
let mutable writes = 0
/// Block writes the disk still accepts before it refuses the rest. None is no limit.
let mutable writeBudget : int option = None

let unplug () =
    match disk with
    | Some stream ->
        disk <- None
        stream.Dispose ()
    | None -> ()

let plug (mode: FileMode) : FileStream =
    unplug ()
    let stream = new FileStream (image, mode, FileAccess.ReadWrite, FileShare.None)
    disk <- Some stream
    stream

let backend (stream: FileStream) : BlockLease.BlockBackend =
    let size = BlockLease.BlockSize
    let blocks = stream.Length / int64 size
    let inside block (buffer: byte[]) offset =
        block >= 0L && block < blocks && offset >= 0 && offset <= buffer.Length - size
    { TotalBlocks = blocks
      ReadBlock = fun block buffer offset ->
          inside block buffer offset
          && (stream.Position <- block * int64 size
              stream.Read (buffer, offset, size) = size)
      WriteBlock = fun block buffer offset ->
          inside block buffer offset
          && writeBudget <> Some 0
          && (writeBudget <- Option.map (fun left -> left - 1) writeBudget
              writes <- writes + 1
              stream.Position <- block * int64 size
              stream.Write (buffer, offset, size)
              true)
      Flush = fun () ->
          stream.Flush true
          flushes <- flushes + 1
          true }

/// Replace the image with an empty formatted pool.
let format (blocks: int) =
    let stream = plug FileMode.Create
    stream.SetLength (int64 blocks * int64 BlockLease.BlockSize)
    BlockPool.formatAndOpen (backend stream) poolVolumes |> mounted "format" |> ignore
    unplug ()

// ============================================================================
// Registry and launches
// ============================================================================

/// What a runner holds for one running instance.
[<NoEquality; NoComparison>]
type Session =
    { Request: AppRunner.LaunchRequest
      Device: Device
      Detach: unit -> unit }

/// The window slot carries the binding to use, so a test can offer a wrong one.
type Registry = AppRunner.Registry<NtProfile.Binding, Session>

[<NoEquality; NoComparison>]
type World =
    { Catalog: BlockPool.Catalog
      Registry: Registry }

let requirement = "NtProfileTest/1"
let noStorage = "attach refused"
let alpha = "nt.alpha"
let beta = "nt.beta"
let main = "default"
let work = "work"

let install (reg: Registry) (appId: string) =
    let runner : AppRunner.Runner<NtProfile.Binding, Session> =
        AppRunner.createRunner requirement (fun app -> AppRunner.Ok app) (fun req binding ->
            match NtProfile.attach binding req with
            | Some (device, detach) ->
                AppRunner.Ok { Request = req; Device = device; Detach = detach }
            | None -> AppRunner.Err noStorage)
    let manifest : AppRunner.AppManifest =
        { AppId = appId
          Name = "Test app"
          Requirement = requirement
          ArtifactRef = appId
          PackageVersion = None
          DeclaredCaps = [||]
          OriginAllowlist = [||]
          MinimalChrome = false }
    AppRunner.registerApp reg runner manifest |> accepted ("register " + appId) |> ignore
    for profile in [ main; work ] do
        AppRunner.createProfile reg appId profile "Test profile"
        |> accepted ("create profile " + appId + "/" + profile)
        |> ignore

/// Two apps with the same two profile ids.
let newRegistry () : Registry =
    let reg : Registry = AppRunner.createRegistry ()
    install reg alpha
    install reg beta
    reg

let coldMount () : World =
    let stream = plug FileMode.Open
    let blocks = stream.Length / int64 BlockLease.BlockSize
    { Catalog = BlockPool.mountExclusive (backend stream) blocks poolVolumes |> mounted "cold mount"
      Registry = newRegistry () }

let bind name (world: World) app profile : NtProfile.Binding =
    match NtProfile.bind sectors world.Registry world.Catalog app profile with
    | Some binding -> binding
    | None -> failwithf "%s: bind %s/%s returned None" name app profile

let launch (reg: Registry) app profile binding = AppRunner.launch reg app profile 640 480 binding

let start name (world: World) app profile binding : Session =
    launch world.Registry app profile binding |> accepted name

/// The registry must reach the runner, and attach must be what refuses.
let refused name (result: AppRunner.ArResult<Session>) =
    match result with
    | AppRunner.Ok _ -> failwithf "%s: expected attach to refuse" name
    | AppRunner.Err e -> equal name noStorage e

/// Denial may come from bind or from the first attach.
let denied name (world: World) app profile =
    match NtProfile.bind sectors world.Registry world.Catalog app profile with
    | None -> ()
    | Some binding ->
        refused name (launch world.Registry app profile binding)
        NtProfile.close binding

/// The instance exits by itself.
let finish (session: Session) =
    session.Detach ()
    session.Request.Release ()

/// One complete run of a profile.
let visit name (world: World) app profile (action: Device -> unit) =
    let binding = bind name world app profile
    let session = start name world app profile binding
    action session.Device
    finish session
    NtProfile.close binding

let volumeIds (world: World) =
    BlockPool.listEntries world.Catalog |> Array.map (fun entry -> entry.VolumeId) |> Array.sort

// ============================================================================
// Sector checks
// ============================================================================

/// Distinct, nonzero contents for each seed below 251.
let pattern (seed: int) = Array.init sectorBytes (fun i -> byte (1 + (seed * 37 + i) % 251))
let zero () : byte[] = Array.zeroCreate sectorBytes
let dirty () : byte[] = Array.create sectorBytes 0xFFuy

let write name (device: Device) sector seed = ok (name + " write") (device.Write sector (pattern seed))

let expectBytes name (device: Device) sector (expected: byte[]) =
    // Start dirty, so a read that leaves the buffer alone cannot pass as zeros.
    let actual = dirty ()
    ok (name + " read") (device.Read sector actual)
    if actual <> expected then
        let i = Seq.findIndex id (Seq.map2 (<>) actual expected)
        failwithf "%s: sector %d byte %d: expected %d, got %d" name sector i expected.[i] actual.[i]

let expect name device sector seed = expectBytes name device sector (pattern seed)
let expectZero name device sector = expectBytes name device sector (zero ())

let expectRevoked name (device: Device) sector =
    equal (name + " live") false (device.IsLive ())
    let buffer = dirty ()
    equal (name + " stale read") (Error Revoked) (device.Read sector buffer)
    equal (name + " stale read bytes") (dirty ()) buffer
    equal (name + " stale write") (Error Revoked) (device.Write sector (pattern 250))
    equal (name + " stale flush") (Error Revoked) (device.Flush ())

/// Each profile owns a distinct seed, kept in a low sector and in the last one.
let everyone = [ alpha, main, 11; alpha, work, 12; beta, main, 13; beta, work, 14 ]

let stamp name device seed =
    write name device 5L seed
    write name device lastSector (seed + 100)
    ok (name + " flush") (device.Flush ())

let expectStamp name device seed =
    expect name device 5L seed
    expect name device lastSector (seed + 100)

let expectBlank name device =
    expectZero name device 5L
    expectZero name device lastSector

/// Visit all four profiles. Those listed in blank must have no contents.
let expectEveryone name (world: World) blank =
    for app, profile, seed in everyone do
        let label = sprintf "%s %s/%s" name app profile
        visit label world app profile (fun device ->
            if List.contains (app, profile) blank then expectBlank label device
            else expectStamp label device seed)

// ============================================================================
// Cases
// ============================================================================

let translation () =
    format poolBlocks
    let seedOf sector =
        match sector with
        | 7 -> 207
        | 8 -> 208
        | _ -> 20 + sector
    let check name (device: Device) =
        for sector in 0 .. 23 do expect name device (int64 sector) (seedOf sector)
        expect name device (lastSector - 1L) 101
        expect name device lastSector 102
        // The rest of the block before the last one was never written.
        expectZero name device (lastSector - 2L)
    let world = coldMount ()
    visit "translation" world alpha main (fun device ->
        equal "capacity" sectors device.Capacity
        equal "block size" sectorBytes device.BlockSize
        equal "writable" true device.Writable
        equal "live" true (device.IsLive ())
        for sector in [ 0L; 7L; 8L; lastSector ] do expectZero "fresh" device sector

        // One sector written into an empty block leaves its neighbours empty.
        write "sector 7 alone" device 7L 1
        expectZero "before sector 7" device 6L
        expectZero "after sector 7" device 8L

        for sector in 0 .. 23 do write "fill" device (int64 sector) (20 + sector)
        // Either side of a 4 KiB edge.
        write "edge" device 7L 207
        write "edge" device 8L 208
        write "sector before last" device (lastSector - 1L) 101
        write "last sector" device lastSector 102
        check "translation" device

        // Sectors up to 33799 fit in the last block but are not part of the disk.
        for sector in [ -1L; Int64.MinValue; sectors; sectors + 6L; sectors + 7L; Int64.MaxValue ] do
            equal (sprintf "read %d" sector) (Error OutOfBounds) (device.Read sector (dirty ()))
            equal (sprintf "write %d" sector) (Error OutOfBounds) (device.Write sector (pattern 3))
        for size in [ 0; 511; 513; 4096 ] do
            equal (sprintf "read %d bytes" size) (Error InvalidArg) (device.Read 7L (Array.zeroCreate size))
            equal (sprintf "write %d bytes" size) (Error InvalidArg) (device.Write 7L (Array.create size 9uy))
        check "after rejected transfers" device

        let before = flushes
        ok "flush" (device.Flush ())
        if flushes <= before then failwith "flush: device.Flush did not reach the disk")
    visit "translation, cold" (coldMount ()) alpha main (check "translation, cold")

/// Leaves all four stamps on disk for the cases that follow.
let persistence () =
    format poolBlocks
    let world = coldMount ()
    let sessions =
        [ for app, profile, seed in everyone do
            let binding = bind "peers" world app profile
            yield binding, start "peers" world app profile binding, seed ]
    for _, session, _ in sessions do expectBlank "peers, fresh" session.Device
    for _, session, seed in sessions do stamp "peers" session.Device seed
    // Checked only after every peer has written the same sectors.
    for _, session, seed in sessions do expectStamp "peers" session.Device seed
    for binding, session, _ in sessions do
        finish session
        NtProfile.close binding
    expectEveryone "persistence, cold" (coldMount ()) []

let coldReset () =
    let world = coldMount ()
    let bindings = [ for app, profile, _ in everyone -> bind "cold reset" world app profile ]
    // Nothing has been launched from this registry.
    AppRunner.resetProfile world.Registry alpha main |> accepted "cold reset" |> ignore
    for binding in bindings do NtProfile.close binding
    expectEveryone "cold reset" world [ alpha, main ]
    expectEveryone "cold reset, cold" (coldMount ()) [ alpha, main ]

let activeReset () =
    let world = coldMount ()
    let peerBinding = bind "peer" world alpha work
    let peer = start "peer" world alpha work peerBinding
    let oldBinding = bind "old" world alpha main
    let old = start "old" world alpha main oldBinding
    stamp "old" old.Device 41

    AppRunner.resetProfile world.Registry alpha main |> accepted "active reset" |> ignore
    equal "old request" false (old.Request.IsCurrent ())
    expectRevoked "after reset" old.Device 5L
    equal "peer live" true (peer.Device.IsLive ())
    expectStamp "peer after reset" peer.Device 12

    NtProfile.close oldBinding
    let freshBinding = bind "fresh" world alpha main
    let fresh = start "fresh" world alpha main freshBinding
    expectBlank "fresh" fresh.Device
    stamp "fresh" fresh.Device 42

    // The old worker only now lets go.
    old.Detach ()
    equal "fresh live after old release" true (fresh.Device.IsLive ())
    expectStamp "fresh after old release" fresh.Device 42
    stamp "fresh after old release" fresh.Device 43
    refused "still exclusive after old release" (launch world.Registry alpha main freshBinding)
    expectRevoked "old after its release" old.Device 5L

    finish fresh
    NtProfile.close freshBinding
    finish peer
    NtProfile.close peerBinding
    let cold = coldMount ()
    visit "active reset, cold" cold alpha main (fun device -> expectStamp "active reset, cold" device 43)
    visit "peer, cold" cold alpha work (fun device -> expectStamp "peer, cold" device 12)

let volumeNamed (world: World) name =
    BlockPool.listEntries world.Catalog
    |> Array.tryFind (fun entry -> entry.Name = name)
    |> Option.map (fun entry -> entry.VolumeId)

let alphaMainVolume = "/nt/" + alpha + "/" + main

/// Neither the old device nor the old request may reach the binding again.
let expectOldDenied name binding (old: Session) =
    equal (name + ", old request") false (old.Request.IsCurrent ())
    expectRevoked name old.Device 5L
    equal (name + ", old request refused") true (Option.isNone (NtProfile.attach binding old.Request))

let sameBinding () =
    let world = coldMount ()
    let peerBinding = bind "peer" world alpha work
    let peer = start "peer" world alpha work peerBinding
    let binding = bind "same binding" world alpha main
    equal "ready once bound" true (NtProfile.ready binding)
    let mutable old = start "first" world alpha main binding
    equal "ready while leased" true (NtProfile.ready binding)
    // The second round resets the generation that the first one armed.
    for seed in [ 71; 72 ] do
        let name = sprintf "same binding %d" seed
        stamp name old.Device seed
        let volume = volumeNamed world alphaMainVolume
        equal (name + ", volume exists") true (Option.isSome volume)

        AppRunner.resetProfile world.Registry alpha main |> accepted name |> ignore
        equal (name + ", ready after reset") true (NtProfile.ready binding)
        equal (name + ", volume after reset") None (volumeNamed world alphaMainVolume)
        // Launched before anything else touches the binding.
        let fresh = start name world alpha main binding
        equal (name + ", new volume") true (volumeNamed world alphaMainVolume <> volume)
        expectBlank name fresh.Device
        stamp name fresh.Device (seed + 10)

        expectOldDenied (name + " after relaunch") binding old
        // The old worker lets go late.
        old.Detach ()
        expectOldDenied (name + " after old release") binding old
        equal (name + ", fresh live") true (fresh.Device.IsLive ())
        expectStamp name fresh.Device (seed + 10)
        old <- fresh
    expectStamp "peer after both resets" peer.Device 12
    finish old
    // With no lease left, only its own staleness can refuse an old request.
    expectOldDenied "after exit" binding old
    equal "ready after exit" true (NtProfile.ready binding)
    NtProfile.close binding
    equal "ready once closed" false (NtProfile.ready binding)
    finish peer
    NtProfile.close peerBinding
    let cold = coldMount ()
    visit "same binding, cold" cold alpha main (fun device -> expectStamp "same binding, cold" device 82)
    visit "peer, cold" cold alpha work (fun device -> expectStamp "peer, cold" device 12)

/// Let the disk fail after every possible number of writes, until a reset gets
/// through. That covers each step of the deletion.
let failedReset () =
    format poolBlocks
    let world = coldMount ()
    let binding = bind "failed reset" world alpha main
    let mutable old = start "failed reset" world alpha main binding
    let mutable keptName = 0
    let mutable lostName = 0
    let mutable budget = 0
    let mutable deleted = false
    try
        while not deleted do
            let name = sprintf "reset after %d writes" budget
            stamp name old.Device 81
            writeBudget <- Some budget
            // The registry knows nothing of the disk, so it reports success.
            AppRunner.resetProfile world.Registry alpha main |> accepted name |> ignore
            writeBudget <- Some 0
            let named = Option.isSome (volumeNamed world alphaMainVolume)
            if NtProfile.ready binding then
                equal (name + ", ready but not deleted") false named
                deleted <- true
            else
                if named then keptName <- keptName + 1 else lostName <- lostName + 1
                expectOldDenied name binding old
                refused (name + ", disk still failing") (launch world.Registry alpha main binding)
                equal (name + ", ready after failed retry") false (NtProfile.ready binding)

                // Asking must not finish the deletion, even now that it could.
                writeBudget <- None
                let before = writes, flushes, volumeIds world
                equal (name + ", ready before retry") false (NtProfile.ready binding)
                equal (name + ", side effects of ready") before (writes, flushes, volumeIds world)

                // The next launch retries, and must not find the old contents.
                old <- start (name + ", retry") world alpha main binding
                equal (name + ", ready after retry") true (NtProfile.ready binding)
                expectBlank name old.Device
                budget <- budget + 1
    finally
        writeBudget <- None
    if keptName = 0 then failwith "failed reset: never failed before the name was removed"
    if lostName = 0 then failwith "failed reset: never failed after the name was removed"
    expectOldDenied "deleted" binding old
    NtProfile.close binding
    // Mounting also fails if the pool still holds a volume without a name.
    let cold = coldMount ()
    equal "volumes after deletion, cold" [||] (volumeIds cold)
    visit "after deletion, cold" cold alpha main (expectBlank "after deletion, cold")

let exclusive () =
    let world = coldMount ()
    let binding = bind "exclusive" world beta main
    let first = start "first" world beta main binding
    refused "second writer" (launch world.Registry beta main binding)
    equal "first live after refusal" true (first.Device.IsLive ())
    expectStamp "first after refusal" first.Device 13
    stamp "first after refusal" first.Device 13
    finish first

    let second = start "second" world beta main binding
    expectRevoked "first after release" first.Device 5L
    expectStamp "second" second.Device 13
    // Releasing twice must not free the lease now held by the second launch.
    first.Detach ()
    equal "second live after repeated release" true (second.Device.IsLive ())
    refused "third writer" (launch world.Registry beta main binding)
    stamp "second" second.Device 13
    finish second
    NtProfile.close binding

let foreign () =
    let world = coldMount ()
    let other = newRegistry ()
    let generation (reg: Registry) =
        match AppRunner.getProfile reg beta main with
        | Some profile -> profile.Generation
        | None -> failwith "foreign: profile is missing"
    equal "same generation in both registries" (generation world.Registry) (generation other)

    let binding = bind "foreign" world beta main
    let refuseAll name =
        refused (name + ", foreign registry") (launch other beta main binding)
        refused (name + ", other profile") (launch world.Registry beta work binding)
        refused (name + ", other app") (launch world.Registry alpha main binding)
    refuseAll "idle"
    let session = start "rightful" world beta main binding
    refuseAll "leased"
    expectStamp "rightful" session.Device 13
    finish session
    NtProfile.close binding

let disposable () =
    let world = coldMount ()
    let before = volumeIds world
    let binding = bind "disposable" world beta main
    refused "disposable launch" (AppRunner.launchDisposable world.Registry beta main 640 480 binding)
    AppRunner.createProfileWithMode world.Registry beta "scratch" "Scratch" AppRunner.Disposable
    |> accepted "create disposable profile"
    |> ignore
    denied "disposable profile" world beta "scratch"
    equal "volumes after disposable" before (volumeIds world)
    let session = start "persistent after disposable" world beta main binding
    expectStamp "persistent after disposable" session.Device 13
    finish session
    NtProfile.close binding

let uninstall () =
    format poolBlocks
    let world = coldMount ()
    visit "survivor" world beta main (fun device -> stamp "survivor" device 13)
    let survivors = volumeIds world

    let activeBinding = bind "active" world alpha main
    let active = start "active" world alpha main activeBinding
    stamp "active" active.Device 51
    let idleBinding = bind "idle" world alpha work
    let idle = start "idle" world alpha work idleBinding
    stamp "idle" idle.Device 52
    finish idle

    AppRunner.uninstallApp world.Registry alpha |> accepted "uninstall" |> equal "profiles removed" 2
    expectRevoked "active after uninstall" active.Device 5L
    expectRevoked "idle after uninstall" idle.Device 5L
    equal "active ready after uninstall" false (NtProfile.ready activeBinding)
    equal "idle ready after uninstall" false (NtProfile.ready idleBinding)
    active.Detach ()
    NtProfile.close activeBinding
    NtProfile.close idleBinding
    equal "volumes after uninstall" survivors (volumeIds world)

    let check name (world: World) =
        for profile in [ main; work ] do visit name world alpha profile (expectBlank name)
        visit name world beta main (fun device -> expectStamp name device 13)
    install world.Registry alpha
    check "reinstalled" world
    check "reinstalled, cold" (coldMount ())

let undersized () =
    // Smaller than one volume.
    format (volumeBlocks - 1)
    let small = coldMount ()
    denied "pool below one volume" small alpha main
    equal "volumes in small pool" [||] (volumeIds small)
    // Binding needs no space. Attach does, and has no other storage to offer.
    let unbacked = bind "no capacity" small alpha main
    equal "no capacity, ready" true (NtProfile.ready unbacked)
    refused "no capacity" (launch small.Registry alpha main unbacked)
    refused "no capacity, again" (launch small.Registry alpha main unbacked)
    NtProfile.close unbacked
    equal "volumes after no capacity" [||] (volumeIds small)
    equal "volumes in small pool, cold" [||] (volumeIds (coldMount ()))

    // Room for one volume and its metadata, not for two.
    format (volumeBlocks + 125)
    let world = coldMount ()
    visit "only volume" world alpha main (fun device -> stamp "only volume" device 61)
    let before = volumeIds world
    denied "pool full" world beta main
    equal "volumes in full pool" before (volumeIds world)
    let cold = coldMount ()
    equal "volumes in full pool, cold" before (volumeIds cold)
    visit "only volume, cold" cold alpha main (fun device -> expectStamp "only volume, cold" device 61)

// ============================================================================
// Pairs: a disk and a files volume, leased together
// ============================================================================

let pairSectors = 33L
let pairLastSector = pairSectors - 1L
// The last sector is alone in its block here too.
let pairDiskBlocks = 5
let pairFilesBlocks = 4
/// Free in an empty pool of pairPoolBlocks: two superblocks, two one-block tables
/// and the two-block catalog take the rest.
let pairFreeBlocks = 58
let pairPoolBlocks = pairFreeBlocks + 6

[<NoEquality; NoComparison>]
type PairBindings =
    { DiskBinding: NtProfile.Binding
      FilesBinding: NtProfile.Binding }

[<NoEquality; NoComparison>]
type PairSession =
    { PairRequest: AppRunner.LaunchRequest
      Pair: NtProfile.Pair }

[<NoEquality; NoComparison>]
type PairWorld =
    { PairCatalog: BlockPool.Catalog
      PairRegistry: AppRunner.Registry<PairBindings, PairSession> }

let newPairRegistry () : AppRunner.Registry<PairBindings, PairSession> =
    let reg : AppRunner.Registry<PairBindings, PairSession> = AppRunner.createRegistry ()
    let runner : AppRunner.Runner<PairBindings, PairSession> =
        AppRunner.createRunner requirement (fun app -> AppRunner.Ok app) (fun req bindings ->
            match NtProfile.attachPair bindings.DiskBinding bindings.FilesBinding req with
            | Some pair -> AppRunner.Ok { PairRequest = req; Pair = pair }
            | None -> AppRunner.Err noStorage)
    let manifest : AppRunner.AppManifest =
        { AppId = alpha
          Name = "Pair app"
          Requirement = requirement
          ArtifactRef = alpha
          PackageVersion = None
          DeclaredCaps = [||]
          OriginAllowlist = [||]
          MinimalChrome = false }
    AppRunner.registerApp reg runner manifest |> accepted "register pair app" |> ignore
    AppRunner.createProfile reg alpha main "Test profile" |> accepted "create pair profile" |> ignore
    reg

let coldPairMount () : PairWorld =
    { PairCatalog = (coldMount ()).Catalog
      PairRegistry = newPairRegistry () }

let bindPair name (world: PairWorld) : PairBindings =
    match NtProfile.bind pairSectors world.PairRegistry world.PairCatalog alpha main,
          NtProfile.bindFiles pairFilesBlocks world.PairRegistry world.PairCatalog alpha main with
    | Some disk, Some files -> { DiskBinding = disk; FilesBinding = files }
    | _ -> failwithf "%s: bind returned None" name

let closePair (bindings: PairBindings) =
    NtProfile.close bindings.FilesBinding
    NtProfile.close bindings.DiskBinding

let launchPair (world: PairWorld) bindings = AppRunner.launch world.PairRegistry alpha main 640 480 bindings

let startPair name world bindings fresh : PairSession =
    let session = launchPair world bindings |> accepted name
    equal (name + ", fresh") fresh session.Pair.Fresh
    session

let refusedPair name (result: AppRunner.ArResult<PairSession>) =
    match result with
    | AppRunner.Ok _ -> failwithf "%s: expected attachPair to refuse" name
    | AppRunner.Err e -> equal name noStorage e

let finishPair (session: PairSession) =
    session.Pair.EndLease ()
    session.PairRequest.Release ()

let expectPairReady name bindings =
    equal (name + ", disk ready") true (NtProfile.ready bindings.DiskBinding)
    equal (name + ", files ready") true (NtProfile.ready bindings.FilesBinding)

/// Catalog contents, by volume and name.
let pairVolumes (world: PairWorld) =
    BlockPool.listEntries world.PairCatalog
    |> Array.map (fun entry -> entry.VolumeId, entry.Name)
    |> Array.sort

let lastFileBlock = int64 (pairFilesBlocks - 1)
let filePattern (seed: int) = Array.init BlockLease.BlockSize (fun i -> byte (1 + (seed * 37 + i) % 251))

let stampPair name (pair: NtProfile.Pair) seed =
    write name pair.Disk 5L seed
    write name pair.Disk pairLastSector (seed + 100)
    ok (name + " files write") (pair.Files.Write lastFileBlock (filePattern seed))

let expectFiles name (pair: NtProfile.Pair) (expected: byte[]) =
    let actual = Array.create BlockLease.BlockSize 0xFFuy
    ok (name + " files read") (pair.Files.Read lastFileBlock actual)
    if actual <> expected then failwithf "%s: wrong contents in the last files block" name

let expectPairStamp name (pair: NtProfile.Pair) seed =
    expect name pair.Disk 5L seed
    expect name pair.Disk pairLastSector (seed + 100)
    expectFiles name pair (filePattern seed)

let expectPairBlank name (pair: NtProfile.Pair) =
    expectZero name pair.Disk 5L
    expectZero name pair.Disk pairLastSector
    expectFiles name pair (Array.zeroCreate BlockLease.BlockSize)

let expectPairRevoked name (pair: NtProfile.Pair) =
    expectRevoked (name + ", disk") pair.Disk 5L
    expectRevoked (name + ", files") pair.Files lastFileBlock

let pairNoRoom () =
    format pairPoolBlocks
    let world = coldPairMount ()
    let reserve name blocks =
        BlockPool.provisionVolume world.PairCatalog name blocks blocks |> mounted name |> ignore
    let release name = BlockPool.uninstallVolume world.PairCatalog name |> mounted name
    // Leaves room for the disk, but one block too few for the files as well.
    reserve "filler" (pairFreeBlocks - (pairDiskBlocks + pairFilesBlocks - 1))
    let before = pairVolumes world
    let bindings = bindPair "no room" world
    for attempt in [ "no room"; "no room, again" ] do
        let written = writes
        refusedPair attempt (launchPair world bindings)
        // A disk that did not fit would have been refused without a write.
        if writes = written then failwithf "%s: the disk was never provisioned" attempt
        equal (attempt + ", volumes") before (pairVolumes world)
        expectPairReady attempt bindings
    release "filler"
    // Takes every block of the pool, so none may have leaked.
    reserve "everything" pairFreeBlocks
    release "everything"

    let first = startPair "retry" world bindings true
    first.Pair.Commit ()
    expectPairBlank "retry" first.Pair
    stampPair "retry" first.Pair 91
    finishPair first
    let volumes = pairVolumes world
    equal "volumes after commit" 2 volumes.Length
    let second = startPair "reattach" world bindings false
    expectPairStamp "reattach" second.Pair 91
    // This pair provisioned nothing, so ending it uncommitted deletes nothing.
    finishPair second
    closePair bindings

    let cold = coldPairMount ()
    equal "volumes after commit, cold" volumes (pairVolumes cold)
    let coldBindings = bindPair "reattach, cold" cold
    let third = startPair "reattach, cold" cold coldBindings false
    expectPairStamp "reattach, cold" third.Pair 91
    finishPair third
    closePair coldBindings

let pairKeepsDisk () =
    format pairPoolBlocks
    // The disk comes from an ordinary launch, before there were any files.
    let old = coldMount ()
    let binding =
        match NtProfile.bind pairSectors old.Registry old.Catalog alpha main with
        | Some binding -> binding
        | None -> failwith "existing disk: bind returned None"
    let session = start "existing disk" old alpha main binding
    write "existing disk" session.Device pairLastSector 95
    finish session
    NtProfile.close binding

    let world = coldPairMount ()
    let before = pairVolumes world
    equal "only the disk exists" [| alphaMainVolume |] (Array.map snd before)
    let bindings = bindPair "uncommitted" world
    let pair = startPair "uncommitted" world bindings true
    equal "volumes while leased" 2 (pairVolumes world).Length
    expect "uncommitted" pair.Pair.Disk pairLastSector 95
    finishPair pair
    expectPairRevoked "uncommitted" pair.Pair
    equal "volumes after rollback" before (pairVolumes world)
    expectPairReady "after rollback" bindings
    closePair bindings

    let cold = coldPairMount ()
    equal "volumes after rollback, cold" before (pairVolumes cold)
    let coldBindings = bindPair "after rollback, cold" cold
    let next = startPair "after rollback, cold" cold coldBindings true
    expect "after rollback, cold" next.Pair.Disk pairLastSector 95
    expectFiles "after rollback, cold" next.Pair (Array.zeroCreate BlockLease.BlockSize)
    finishPair next
    closePair coldBindings

/// Let the disk fail after every possible number of writes while an uncommitted
/// pair ends, until its files volume is deleted at the first attempt.
let pairFailedRollback () =
    format pairPoolBlocks
    let earlier = coldMount ()
    let binding =
        match NtProfile.bind pairSectors earlier.Registry earlier.Catalog alpha main with
        | Some binding -> binding
        | None -> failwith "failed rollback: bind returned None"
    let session = start "existing disk" earlier alpha main binding
    write "existing disk" session.Device pairLastSector 95
    finish session
    NtProfile.close binding

    let world = coldPairMount ()
    let diskOnly = pairVolumes world
    let bindings = bindPair "failed rollback" world
    let writeFiles name (pair: NtProfile.Pair) seed =
        ok (name + " files write") (pair.Files.Write lastFileBlock (filePattern seed))
    /// A new pair, which must see the old disk but none of the abandoned files.
    let startClean name =
        let session = startPair name world bindings true
        expect name session.Pair.Disk pairLastSector 95
        expectFiles name session.Pair (Array.zeroCreate BlockLease.BlockSize)
        session
    /// The old pair ends again, which must not reach the new one.
    let endStale name (old: PairSession) (current: PairSession) =
        writeFiles name current.Pair 92
        old.Pair.EndLease ()
        expectPairRevoked (name + ", stale end") old.Pair
        equal (name + ", disk live after stale end") true (current.Pair.Disk.IsLive ())
        equal (name + ", files live after stale end") true (current.Pair.Files.IsLive ())
        expect (name + ", after stale end") current.Pair.Disk pairLastSector 95
        expectFiles (name + ", after stale end") current.Pair (filePattern 92)
        expectPairReady (name + ", after stale end") bindings

    let mutable old = startClean "failed rollback"
    let mutable budget = 0
    let mutable deleted = false
    try
        while not deleted do
            let name = sprintf "rollback after %d writes" budget
            writeFiles name old.Pair 91
            writeBudget <- Some budget
            finishPair old
            writeBudget <- Some 0
            expectPairRevoked name old.Pair
            if NtProfile.ready bindings.FilesBinding then
                equal (name + ", volumes") diskOnly (pairVolumes world)
                deleted <- true
            else
                for attempt in [ "disk still failing"; "disk still failing, again" ] do
                    refusedPair (name + ", " + attempt) (launchPair world bindings)
                    equal (name + ", ready, " + attempt) false (NtProfile.ready bindings.FilesBinding)
                writeBudget <- None
                let next = startClean (name + ", restored")
                endStale name old next
                old <- next
                budget <- budget + 1
    finally
        writeBudget <- None
    if budget = 0 then failwith "failed rollback: the deletion never failed"

    let last = startClean "after failed rollbacks"
    endStale "after failed rollbacks" old last
    last.Pair.Commit ()
    finishPair last
    closePair bindings

    // Mounting also fails if the pool still holds a volume without a name.
    let cold = coldPairMount ()
    let coldBindings = bindPair "failed rollback, cold" cold
    let kept = startPair "failed rollback, cold" cold coldBindings false
    expect "failed rollback, cold" kept.Pair.Disk pairLastSector 95
    expectFiles "failed rollback, cold" kept.Pair (filePattern 92)
    finishPair kept
    closePair coldBindings

let pairStaleEnd () =
    // Rolled back or committed, the first pair has nothing more to say.
    for committed in [ false; true ] do
        let name = if committed then "stale end, committed" else "stale end, rolled back"
        format pairPoolBlocks
        let world = coldPairMount ()
        let bindings = bindPair name world
        let first = startPair name world bindings true
        if committed then first.Pair.Commit ()
        finishPair first
        let second = startPair (name + ", successor") world bindings (not committed)
        stampPair name second.Pair 96
        let volumes = pairVolumes world
        let staleEnd () =
            first.Pair.EndLease ()
            first.Pair.EndLease ()
            expectPairRevoked name first.Pair
            equal (name + ", volumes") volumes (pairVolumes world)
            expectPairReady name bindings
        staleEnd ()
        equal (name + ", successor disk live") true (second.Pair.Disk.IsLive ())
        equal (name + ", successor files live") true (second.Pair.Files.IsLive ())
        expectPairStamp name second.Pair 96
        refusedPair (name + ", still exclusive") (launchPair world bindings)
        second.Pair.Commit ()
        finishPair second
        staleEnd ()
        let third = startPair (name + ", third") world bindings false
        expectPairStamp (name + ", third") third.Pair 96
        finishPair third
        closePair bindings

let pairReset () =
    for committed in [ true; false ] do
        let name = if committed then "pair reset" else "pair reset, uncommitted"
        format pairPoolBlocks
        let world = coldPairMount ()
        let bindings = bindPair name world
        let old = startPair name world bindings true
        if committed then old.Pair.Commit ()
        stampPair name old.Pair 97
        AppRunner.resetProfile world.PairRegistry alpha main |> accepted name |> ignore
        expectPairRevoked name old.Pair
        equal (name + ", volumes") [||] (pairVolumes world)
        expectPairReady name bindings

        let fresh = startPair (name + ", relaunch") world bindings true
        expectPairBlank name fresh.Pair
        stampPair name fresh.Pair 98
        // The old launch only now lets go.
        finishPair old
        expectPairStamp (name + ", after old end") fresh.Pair 98
        fresh.Pair.Commit ()
        finishPair fresh
        closePair bindings
        equal (name + ", volumes, cold") 2 (pairVolumes (coldPairMount ())).Length

Directory.CreateDirectory directory |> ignore
try
    run "sector translation and bounds" translation
    run "persistence and independent peers" persistence
    // These start from the disk left by the case before.
    run "reset before first launch" coldReset
    run "reset while running" activeReset
    run "reset and reuse of one binding" sameBinding
    run "exclusive writer" exclusive
    run "foreign requests" foreign
    run "disposable refused" disposable
    // These format the disk again.
    run "uninstall" uninstall
    run "undersized pool" undersized
    run "reset on a failing disk" failedReset
    run "pair without room for both" pairNoRoom
    run "pair rollback keeps an existing disk" pairKeepsDisk
    run "pair rollback on a failing disk" pairFailedRollback
    run "pair ended again" pairStaleEnd
    run "pair reset" pairReset
finally
    try unplug ()
    finally Directory.Delete (directory, true)

printfn "nt profile: all PASS"
