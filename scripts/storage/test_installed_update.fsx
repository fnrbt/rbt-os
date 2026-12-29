// Host proof of signed A/B updates on an installed disk (needs OpenSSL 3).
// dotnet build tools/package-release
// dotnet fsi --define:RBO_HOST --define:VFS_SCOPE_HOST --define:HOST_TEST scripts/storage/test_installed_update.fsx
//
// Every file is new and lives in one private temporary directory. The "disk" is
// a sparse regular file with the fixed BootState layout.
#load "../../os/rbo.fs"
#load "../../os/managed_link.fs"
#load "../../lib/storage/VfsScope.fs"
#load "../../services/storage/block_lease.fs"
#load "../../services/storage/block_pool.fs"
#load "../../user/packages/packages.fs"
#load "../../user/home/PackageStorage.fs"
#load "../../user/packages/package_release.fs"
#load "../../lib/storage/BootState.fs"
#load "../../user/home/InstalledDeployment.fs"

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO

[<Literal>]
let Target = "desktop-dev"

let blockSize = BlockLease.BlockSize
let repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", ".."))
let temp = Directory.CreateTempSubdirectory("rbt-installed-update-").FullName
let inTemp (name: string) = Path.Combine(temp, name)
let diskPath = inTemp "disk.raw"

let require ok reason = if not ok then failwith reason
let some what = function Some x -> x | None -> failwithf "%s failed" what
let package what = function Packages.Ok x -> x | Packages.Err e -> failwithf "%s: %A" what e

let createNew (path: string) (bytes: byte[]) =
    use file = new FileStream(path, FileMode.CreateNew, FileAccess.Write)
    file.Write(bytes, 0, bytes.Length)

// ---- Processes --------------------------------------------------------------

let execute (program: string) (args: string list) : int * string * string =
    let info =
        ProcessStartInfo(
            program,
            UseShellExecute = false,
            WorkingDirectory = repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true)
    for arg in args do info.ArgumentList.Add arg
    use child = Process.Start info
    let output = child.StandardOutput.ReadToEndAsync()
    let error = child.StandardError.ReadToEnd()
    child.WaitForExit()
    child.ExitCode, output.Result, error

let succeed program args =
    let code, output, error = execute program args
    if code <> 0 then failwithf "%s %s: exit %d\n%s%s" program (List.head args) code output error
    output

/// Create an Ed25519 key pair; returns the private and public PEM paths.
let createKey (name: string) : string * string =
    let privatePem, publicPem = inTemp (name + ".pem"), inTemp (name + ".pub.pem")
    let save (path: string) (pem: string) = createNew path (Text.Encoding.ASCII.GetBytes pem)
    succeed "openssl" [ "genpkey"; "-algorithm"; "ed25519" ] |> save privatePem
    succeed "openssl" [ "pkey"; "-in"; privatePem; "-pubout" ] |> save publicPem
    privatePem, publicPem

let mutable verifications = 0

let verifyWith (publicPem: string) (message: byte[]) (signature: byte[]) : bool =
    verifications <- verifications + 1
    let messagePath = inTemp $"message.{verifications}"
    let signaturePath = inTemp $"signature.{verifications}"
    createNew messagePath message
    createNew signaturePath signature
    let code, _, _ =
        execute "openssl" [ "pkeyutl"; "-verify"; "-rawin"; "-pubin"; "-inkey"; publicPem
                            "-in"; messagePath; "-sigfile"; signaturePath ]
    code = 0

// ---- Disk -------------------------------------------------------------------

/// Cut power at the Left-th write or flush of a partition.
type Fault = { Partition: int; OnFlush: bool; mutable Left: int }

let mutable fault : Fault option = None
let mutable dead = false // power is off until the next boot
let mutable writes = 0
let mutable violations = 0
let opened = HashSet<int>()
let undo = Stack<int64 * byte[]>() // blocks as they were at the last flush

let cutsPower partition onFlush =
    match fault with
    | Some f when f.Partition = partition && f.OnFlush = onFlush ->
        f.Left <- f.Left - 1
        if f.Left = 0 then dead <- true
        dead
    | _ -> false

let openPartition (number: int) : (BlockLease.BlockBackend * (unit -> unit)) option =
    let start, sectors =
        match number with
        | 2 -> BootState.BootStart, BootState.BootSectors
        | 3 -> BootState.ImageAStart, BootState.ImageSectors
        | 4 -> BootState.ImageBStart, BootState.ImageSectors
        | 5 -> BootState.PackagesStart, BootState.PackagesSectors
        | 7 -> BootState.PackagesBStart, BootState.PackagesSectors
        | _ -> 0L, 0L
    if sectors = 0L || not (opened.Add number) then
        violations <- violations + 1 // unknown partition, or already open
        None
    else
        let disk = new FileStream(diskPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 0)
        let blocks = sectors * int64 BootState.SectorBytes / int64 blockSize
        let position block = start * int64 BootState.SectorBytes + block * int64 blockSize
        let inBounds block =
            let ok = block >= 0L && block < blocks
            if not ok then violations <- violations + 1
            ok
        let writeAt (at: int64) (bytes: byte[]) offset count =
            disk.Position <- at
            disk.Write(bytes, offset, count)
        let backend : BlockLease.BlockBackend =
            { TotalBlocks = blocks
              ReadBlock = fun block target offset ->
                  if not (inBounds block) || dead then false
                  else
                      disk.Position <- position block
                      disk.ReadExactly(target, offset, blockSize)
                      true
              WriteBlock = fun block source offset ->
                  if not (inBounds block) || dead then false
                  else
                      let before = Array.zeroCreate<byte> blockSize
                      disk.Position <- position block
                      disk.ReadExactly(before, 0, blockSize)
                      undo.Push((position block, before))
                      writes <- writes + 1
                      // An interrupted write is torn, even within a boot record.
                      let count = if cutsPower number false then 256 else blockSize
                      writeAt (position block) source offset count
                      not dead
              Flush = fun () ->
                  if dead then false
                  elif cutsPower number true then
                      // A failed flush loses everything since the last good one.
                      for at, before in undo do writeAt at before 0 blockSize
                      undo.Clear()
                      false
                  else
                      disk.Flush true
                      undo.Clear()
                      true }
        let close () =
            disk.Dispose()
            opened.Remove number |> ignore
        Some (backend, close)

let withPartition number (body: BlockLease.BlockBackend -> 'T) : 'T =
    let backend, close = openPartition number |> some $"open partition {number}"
    try body backend
    finally close ()

let writeBlocks (backend: BlockLease.BlockBackend) (first: int64) (data: byte[]) =
    for i = 0 to data.Length / blockSize - 1 do
        require (backend.WriteBlock (first + int64 i) data (i * blockSize)) "test write failed"
    require (backend.Flush ()) "test flush failed"

/// Zero-padded to whole blocks.
let padded (data: byte[]) =
    let out = Array.zeroCreate<byte> ((data.Length + blockSize - 1) / blockSize * blockSize)
    Array.blit data 0 out 0 data.Length
    out

let writeRecord (backend: BlockLease.BlockBackend) (state: BootState.State) =
    let record = BootState.encode state
    require (record.Length = BootState.SectorBytes) "invalid boot state"
    writeBlocks backend (BootState.sector state * int64 BootState.SectorBytes / int64 blockSize) (padded record)

// ---- Machine ----------------------------------------------------------------

let mutable running : InstalledDeployment.Running option = None

let shutdown () =
    match running with
    | Some r -> r.Close ()
    | None -> ()
    running <- None
    fault <- None
    dead <- false
    undo.Clear()
    require (opened.Count = 0) "a partition was left open"
    require (violations = 0) "access outside a granted partition, or a second open"

/// What the boot selector does between boots.
let selector name (step: BootState.State -> BootState.State option) =
    shutdown ()
    withPartition 2 (fun backend ->
        let read number =
            let block = Array.zeroCreate<byte> blockSize
            require (backend.ReadBlock number block 0) "cannot read boot record"
            Array.sub block 0 BootState.SectorBytes
        BootState.choose (read 0L) (read 1L) |> some "read boot state" |> step |> some name |> writeRecord backend)

// ---- Releases ---------------------------------------------------------------

type Release = { Number: int64; Dir: string; Efi: byte[]; App: byte[] }

let pattern length seed =
    Array.init length (fun i -> byte (i * 31 + (i >>> 8) * 17 + (i >>> 16) * 5 + seed))

let stableBytes = pattern 9001 99

let publish (packagePem: string) (bootPem: string) (number: int64) (efiLength: int) : Release =
    let input = Directory.CreateDirectory(inTemp $"input{number}").FullName
    let file (name: string) bytes =
        let path = Path.Combine(input, name)
        createNew path bytes
        path
    let release : Release =
        { Number = number
          Dir = inTemp $"release{number}"
          Efi = pattern efiLength (int number)
          App = pattern 5003 (100 + int number) }
    let efi = file "boot.efi" release.Efi
    let app = file "app.bin" release.App
    let stable = file "stable.bin" stableBytes
    succeed "dotnet" [ "run"; "--no-build"; "--project"; "tools/package-release"; "--"
                       "publish-boot"; release.Dir; packagePem; bootPem; Target; string number; efi
                       $"app:{number}.0:{app}"; $"stable:1.0:{stable}" ] |> ignore
    release

let requests = List<string>()

let fetchFrom (release: Release) (path: string) (limit: int) : byte[] option =
    requests.Add path
    let file = FileInfo(Path.Combine(release.Dir, path))
    if file.Exists && file.Length <= int64 limit then Some (File.ReadAllBytes file.FullName) else None

/// Serve `release` with one file changed.
let altering (path: string) (change: byte[] -> byte[]) release requested limit =
    let served = fetchFrom release requested limit
    if requested = path then Option.map change served else served

let flipLast (bytes: byte[]) =
    let out = Array.copy bytes
    out.[out.Length - 1] <- out.[out.Length - 1] ^^^ 1uy
    out

let dropLast (bytes: byte[]) = Array.sub bytes 0 (bytes.Length - 1)

// ---- Checks -----------------------------------------------------------------

let expectView name slot active trial highWater phase (actual: InstalledDeployment.View option) =
    let expected : InstalledDeployment.View =
        { Slot = slot; Active = active; Trial = trial; HighWater = highWater; Phase = phase }
    if actual <> Some expected then failwithf "%s: expected %A, got %A" name expected actual

let refsOf () = Packages.profileRefs running.Value.Store Target |> package "active packages"
let objectOf name = "objects/" + (refsOf () |> Array.find (fun r -> r.Name = name)).DigestHex

/// Close everything, reopen from the file, and check the running generation's
/// state, packages and EFI bytes (read without going through the backend).
let boots name slot trial highWater phase (release: Release) =
    shutdown ()
    let now = InstalledDeployment.openRunning openPartition Target |> some $"{name}: open running slot"
    running <- Some now
    expectView name slot release.Number trial highWater phase (Some now.View)
    let versions = refsOf () |> Array.map (fun r -> r.Name, r.Version)
    require (versions = [| "app", $"{release.Number}.0"; "stable", "1.0" |]) $"{name}: wrong package closure"
    let grant = Packages.delegateClosure now.Store Target |> package "closure grant"
    let asset pkg file =
        let view = Packages.resolve grant pkg |> package pkg
        Packages.openAsset view file |> package file
    require (asset "app" "app.bin" = release.App && asset "stable" "stable.bin" = stableBytes) $"{name}: wrong package bytes"
    let expected = padded release.Efi
    let actual = Array.zeroCreate<byte> expected.Length
    use disk = new FileStream(diskPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
    disk.Position <- (if slot = 0 then BootState.ImageAStart else BootState.ImageBStart) * int64 BootState.SectorBytes
    disk.ReadExactly(actual, 0, actual.Length)
    require (actual = expected) $"{name}: wrong EFI bytes"

/// Refused before anything is written.
let refused name (action: unit -> InstalledDeployment.View option) =
    let before = writes
    require (action () |> Option.isNone) $"{name}: accepted"
    require (writes = before) $"{name}: wrote to the disk"

let rollback () = InstalledDeployment.rollback openPartition Target running.Value.View.Slot
let confirm () = InstalledDeployment.confirm openPartition Target running.Value.View.Slot running.Value.Store

// ---- Scenario ---------------------------------------------------------------

let run () =
    let stable, pending, tried = BootState.PhaseStable, BootState.PhasePending, BootState.PhaseTried
    let mib = PackageRelease.BootChunkBytes
    let packagePem, packagePublic = createKey "package"
    let bootPem, bootPublic = createKey "boot"
    let verifyPackage, verifyBoot = verifyWith packagePublic, verifyWith bootPublic
    let r1 = publish packagePem bootPem 1L (2 * mib + 5000)
    let r2 = publish packagePem bootPem 2L (2 * mib + blockSize + 777)
    let r3 = publish packagePem bootPem 3L (mib + 1)
    let updateFrom fetch =
        let now = running.Value
        InstalledDeployment.update openPartition Target now.View.Slot now.Store verifyPackage verifyBoot fetch
    let interrupted name partition onFlush count release =
        fault <- Some { Partition = partition; OnFlush = onFlush; Left = count }
        require (updateFrom (fetchFrom release) |> Option.isNone) $"{name}: accepted"
        require dead $"{name}: fault not reached"
    /// Update without fetching the unchanged package.
    let updates name slot trial (release: Release) active =
        let unchanged = objectOf "stable"
        requests.Clear()
        updateFrom (fetchFrom release) |> expectView name slot active trial trial pending
        let objects = requests.FindAll(fun p -> p.StartsWith("objects/", StringComparison.Ordinal))
        require (objects.Count = 1 && objects.[0] <> unchanged) $"{name}: refetched an unchanged package"
        let chunks = (release.Efi.Length + mib - 1) / mib
        let fetched = requests.FindAll(fun p -> p.StartsWith("boot/", StringComparison.Ordinal))
        require (List.ofSeq fetched = [ for i in 0 .. chunks - 1 -> $"boot/{i}" ]) $"{name}: wrong EFI chunks"

    // Factory disk: authentic generation 1 in slot A.
    do
        use disk = new FileStream(diskPath, FileMode.CreateNew, FileAccess.Write)
        disk.SetLength(BootState.DiskSectors * int64 BootState.SectorBytes)
    let first =
        PackageRelease.authenticateBoot Target 0L verifyPackage verifyBoot (fetchFrom r1)
        |> some "authenticate generation 1"
    withPartition 5 (fun backend ->
        let store = Packages.createStore backend PackageStorage.MaxPackages |> package "format packages"
        require (PackageRelease.importBoot store (fetchFrom r1) first) "import generation 1")
    withPartition 3 (fun backend -> writeBlocks backend 0L (padded r1.Efi))
    let image : BootState.Image =
        { Generation = first.Generation; Length = first.Length; Digest = first.Digest; Closure = first.Closure }
    withPartition 2 (fun backend -> BootState.initial image |> some "initial state" |> writeRecord backend)
    let factory name = boots name 0 0L 1L stable r1
    factory "factory"

    // Authentication failures write nothing.
    refused "swapped key roles" (fun () ->
        let now = running.Value
        InstalledDeployment.update openPartition Target now.View.Slot now.Store verifyBoot verifyPackage (fetchFrom r2))
    for path in [ "manifest"; "manifest.sig"; "boot.manifest"; "boot.sig" ] do
        refused $"tampered {path}" (fun () -> updateFrom (altering path flipLast r2))
    refused "closure swap" (fun () -> // both halves are authentic, but not a pair
        updateFrom (fun path limit ->
            let source = if path = "manifest" || path = "manifest.sig" then r3 else r2
            fetchFrom source path limit))
    factory "after authentication failures"

    // Bad content and power cuts leave generation 1 running.
    for name, path, change in
        [ "tampered chunk", "boot/1", flipLast
          "short chunk", "boot/1", dropLast
          "short last chunk", "boot/2", dropLast ] do
        require (updateFrom (altering path change r2) |> Option.isNone) $"{name}: accepted"
        factory name
    for name, partition, onFlush, count in
        [ "package write", 7, false, 30
          "package flush", 7, true, 1
          "EFI write", 4, false, 257 // first block of the second chunk
          "EFI flush", 4, true, 1
          "record write", 2, false, 1
          // Two flushes precede reads of the records; the third commits the trial.
          "first record flush", 2, true, 1
          "second record flush", 2, true, 2
          "record commit flush", 2, true, 3 ] do
        interrupted name partition onFlush count r2
        factory name

    // Update to generation 2 in slot B.
    updates "update to 2" 0 2L r2 1L
    refused "update while pending" (fun () -> updateFrom (fetchFrom r3))
    refused "confirm before the trial" confirm
    selector "consume 2" BootState.consume
    boots "trial of 2" 1 2L 2L tried r2
    confirm () |> expectView "confirm 2" 1 2L 0L 2L stable
    boots "confirmed 2" 1 0L 2L stable r2
    refused "replay of 2" (fun () -> updateFrom (fetchFrom r2))
    refused "replay of 1" (fun () -> updateFrom (fetchFrom r1))

    // Roll back to generation 1 offline; the high-water mark stays at 2.
    requests.Clear()
    rollback () |> expectView "rollback" 1 2L 1L 2L pending
    selector "consume rollback" BootState.consume
    boots "trial of rollback" 0 1L 2L tried r1
    confirm () |> expectView "confirm rollback" 0 1L 0L 2L stable
    boots "rolled back" 0 0L 2L stable r1
    require (requests.Count = 0) "rollback used the network"
    refused "replay after rollback" (fun () -> updateFrom (fetchFrom r2))

    // A half-overwritten backup is no longer a rollback target.
    interrupted "EFI write over backup" 4 false 257 r3
    boots "after interrupted overwrite" 0 0L 2L stable r1
    refused "rollback to overwritten backup" rollback

    // Generation 3 fails its trial.
    updates "update to 3" 0 3L r3 1L
    selector "consume 3" BootState.consume
    boots "trial of 3" 1 3L 3L tried r3
    selector "reject 3" BootState.reject
    boots "rejected 3" 0 0L 3L stable r1
    refused "rollback to rejected image" rollback
    refused "replay of rejected 3" (fun () -> updateFrom (fetchFrom r3))
    shutdown ()
    printfn "Installed update: signatures, closure, chunks, power cuts, reuse, confirm, rollback, replay and reject passed"

try run ()
finally
    match running with
    | Some r -> r.Close ()
    | None -> ()
    Directory.Delete(temp, true)
