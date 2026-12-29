// Host proof of signed OS generations in one shared package store: retain,
// preview, exact offline promotion, rollback and crash recovery (needs OpenSSL 3).
// dotnet fsi --define:RBO_HOST --define:VFS_SCOPE_HOST --define:HOST_TEST scripts/storage/test_os_generation.fsx
//
// The "disk" is sparse memory with the production partition sizes. Keys are
// ephemeral and live, with the signed messages, in a private temporary directory.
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
let temp = Directory.CreateTempSubdirectory("rbt-os-generation-").FullName

let require ok reason = if not ok then failwith reason
let some what = function Some x -> x | None -> failwithf "%s failed" what
let package what = function Packages.Ok x -> x | Packages.Err e -> failwithf "%s: %A" what e

// ---- Keys -------------------------------------------------------------------

let mutable files = 0

let newFile (bytes: byte[]) : string =
    files <- files + 1
    let path = Path.Combine(temp, string files)
    File.WriteAllBytes(path, bytes)
    path

let openssl (args: string list) : bool =
    let info = ProcessStartInfo("openssl", UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true)
    for arg in args do info.ArgumentList.Add arg
    use child = Process.Start info
    let output = child.StandardOutput.ReadToEndAsync()
    child.StandardError.ReadToEnd() |> ignore
    child.WaitForExit()
    output.Wait()
    child.ExitCode = 0

type Key = { Private: string; Public: string }

let createKey () : Key =
    let key = { Private = newFile [||]; Public = newFile [||] }
    require (openssl [ "genpkey"; "-algorithm"; "ed25519"; "-out"; key.Private ]) "create key"
    require (openssl [ "pkey"; "-in"; key.Private; "-pubout"; "-out"; key.Public ]) "export public key"
    key

let sign (key: Key) (message: byte[]) : byte[] =
    let signature = newFile [||]
    require (openssl [ "pkeyutl"; "-sign"; "-rawin"; "-inkey"; key.Private; "-in"; newFile message; "-out"; signature ]) "sign"
    File.ReadAllBytes signature

/// Exact (key, message, signature) triples OpenSSL has accepted. Refusals are never cached.
let authentic = HashSet<string * string * string>()

let verifyWith (key: Key) (message: byte[]) (signature: byte[]) : bool =
    let triple = key.Public, Convert.ToHexString message, Convert.ToHexString signature
    if authentic.Contains triple then true
    else
        let ok =
            openssl [ "pkeyutl"; "-verify"; "-rawin"; "-pubin"; "-inkey"; key.Public
                      "-in"; newFile message; "-sigfile"; newFile signature ]
        if ok then authentic.Add triple |> ignore
        ok

// ---- Disk -------------------------------------------------------------------

/// Cut power at the Left-th write or flush of a partition.
type Fault = { Partition: int; OnFlush: bool; mutable Left: int }

type Pages = Dictionary<int64, byte[]> // absent = zero; stored pages are never mutated

let mutable disk : Pages[] = Array.init 8 (fun _ -> Pages())
let mutable fault : Fault option = None
let mutable dead = false // power is off until the next boot
let mutable violations = 0
let writes = Array.zeroCreate<int> 8 // per partition
let flushes = Array.zeroCreate<int> 8
let opened = HashSet<int>()
let undo = Stack<int * int64 * byte[]>() // pages as they were at the last flush

let blocksOf = function
    | 2 -> 256L
    | 3 | 4 -> 65536L
    | 7 -> 393216L
    | _ -> 0L

let pageAt partition block =
    match disk.[partition].TryGetValue block with
    | true, page -> page
    | _ -> Array.zeroCreate<byte> blockSize

let setPage partition block (page: byte[]) =
    if Array.forall (fun b -> b = 0uy) page then disk.[partition].Remove block |> ignore
    else disk.[partition].[block] <- page

let cutsPower partition onFlush =
    match fault with
    | Some f when f.Partition = partition && f.OnFlush = onFlush ->
        f.Left <- f.Left - 1
        if f.Left = 0 then dead <- true
        dead
    | _ -> false

let openPartition (number: int) : (BlockLease.BlockBackend * (unit -> unit)) option =
    let blocks = blocksOf number
    if blocks = 0L || not (opened.Add number) then
        violations <- violations + 1 // unknown partition, or already open
        None
    else
        let usable block =
            let inBounds = block >= 0L && block < blocks
            if not inBounds || not (opened.Contains number) then violations <- violations + 1
            inBounds && not dead
        let backend : BlockLease.BlockBackend =
            { TotalBlocks = blocks
              ReadBlock = fun block target offset ->
                  if not (usable block) then false
                  else
                      Array.blit (pageAt number block) 0 target offset blockSize
                      true
              WriteBlock = fun block source offset ->
                  if not (usable block) then false
                  else
                      let before = pageAt number block
                      let page = Array.sub source offset blockSize
                      undo.Push((number, block, before))
                      writes.[number] <- writes.[number] + 1
                      // An interrupted write is torn, even within a boot record.
                      if cutsPower number false then Array.blit before 256 page 256 (blockSize - 256)
                      setPage number block page
                      not dead
              Flush = fun () ->
                  if dead then false
                  else
                      flushes.[number] <- flushes.[number] + 1
                      // A failed flush loses everything since the last good one.
                      if cutsPower number true then
                          for partition, block, before in undo do setPage partition block before
                      undo.Clear()
                      not dead }
        Some (backend, fun () -> opened.Remove number |> ignore)

// ---- Releases ---------------------------------------------------------------

type Release = { Number: int64; Efi: byte[]; App: byte[]; Manifest: byte[]; Files: Map<string, byte[]> }

let pattern length seed = Array.init length (fun i -> byte (i * 31 + (i >>> 8) * 17 + (i >>> 16) * 5 + seed))
let stableBytes = pattern 9001 99

/// Sign `manifest` and its boot envelope, whether or not the manifest is well formed.
let seal (packageKey: Key) (bootKey: Key) (manifest: byte[]) (release: Release) : Release =
    let digest = Security.Cryptography.SHA256.HashData release.Efi
    let envelope = PackageRelease.encodeBoot manifest release.Efi.Length digest |> some "encode boot envelope"
    let signedFiles =
        [ "manifest", manifest
          "manifest.sig", sign packageKey manifest
          "boot.manifest", envelope
          "boot.sig", sign bootKey envelope ]
    { release with
        Manifest = manifest
        Files = (release.Files, signedFiles) ||> List.fold (fun all (path, bytes) -> all.Add(path, bytes)) }

let publish packageKey bootKey (number: int64) (efiLength: int) : Release =
    let store = Packages.createStore (BlockLease.createRamBackend 1024) 8 |> package "create publisher store"
    let stage name version file bytes =
        let staging =
            Packages.beginStage store name version Packages.UntrustedArtifact [||] [| file |] |> package "begin stage"
        Packages.addAsset staging file bytes |> package "add asset"
        let ref = Packages.commitStage staging |> package "commit stage"
        ref, (Packages.exportBlob store ref |> package "export blob")
    let app = pattern 5003 (100 + int number)
    let packages = [| stage "app" $"{number}.0" "app.bin" app; stage "stable" "1.0" "stable.bin" stableBytes |]
    let manifest =
        PackageRelease.encode Target number (Array.map fst packages) (packages |> Array.map (fun (_, blob) -> blob.Length))
        |> some "encode manifest"
    let efi = pattern efiLength (int number)
    let objects = [ for (ref: Packages.PackageRef), blob in packages -> "objects/" + ref.DigestHex, blob ]
    let chunks = efi |> Array.chunkBySize PackageRelease.BootChunkBytes |> Array.mapi (fun i chunk -> $"boot/{i}", chunk)
    seal packageKey bootKey manifest
        { Number = number; Efi = efi; App = app; Manifest = manifest; Files = Map.ofList (objects @ List.ofArray chunks) }

let fetchFrom (release: Release) (path: string) (limit: int) : byte[] option =
    match release.Files.TryFind path with
    | Some bytes when bytes.Length <= limit -> Some (Array.copy bytes)
    | _ -> None

let altering path (change: byte[] -> byte[]) (release: Release) =
    { release with Files = release.Files.Add(path, change release.Files.[path]) }

let flipLast (bytes: byte[]) = Array.mapi (fun i b -> if i = bytes.Length - 1 then b ^^^ 1uy else b) bytes
let dropLast (bytes: byte[]) = Array.sub bytes 0 (bytes.Length - 1)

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
    require (violations = 0) "access outside a granted partition, after close, or a second open"

let copyDisk (from: Pages[]) = from |> Array.map (fun pages -> Pages(pages :> IDictionary<int64, byte[]>))

let snapshot () =
    shutdown ()
    copyDisk disk

let restore saved =
    shutdown ()
    disk <- copyDisk saved

/// What the boot selector does between boots.
let selector name (step: BootState.State -> BootState.State option) =
    shutdown ()
    let record block = Array.sub (pageAt 2 block) 0 BootState.SectorBytes
    let next = BootState.choose (record 0L) (record 1L) |> some "read boot state" |> step |> some name
    let page = Array.zeroCreate<byte> blockSize
    Array.blit (BootState.encode next) 0 page 0 BootState.SectorBytes
    setPage 2 (BootState.sector next * int64 BootState.SectorBytes / int64 blockSize) page

// ---- Checks -----------------------------------------------------------------

let expectView name slot active trial highWater phase (actual: InstalledDeployment.View option) =
    let expected : InstalledDeployment.View =
        { Slot = slot; Active = active; Trial = trial; HighWater = highWater; Phase = phase }
    if actual <> Some expected then failwithf "%s: expected %A, got %A" name expected actual

/// Refused before anything is written.
let refused name (accepted: unit -> bool) =
    let before = Array.sum writes
    require (not (accepted ())) $"{name}: accepted"
    require (Array.sum writes = before) $"{name}: wrote to the disk"

/// Preview work may write the package store, but no boot record or EFI slot.
let preview name (action: unit -> 'T) : 'T =
    let bootWrites () = writes.[2] + writes.[3] + writes.[4]
    let before = bootWrites ()
    let result = action ()
    require (bootWrites () = before) $"{name}: wrote boot records or an EFI slot"
    result

/// The generation's identity, exact EFI payload and exact package closure.
let checkGeneration name (release: Release) (g: InstalledDeployment.OsGeneration) =
    require (InstalledDeployment.generation g = release.Number) $"{name}: wrong generation"
    require (InstalledDeployment.payloadLength g = release.Efi.Length) $"{name}: wrong payload length"
    let read at count = InstalledDeployment.readPayload g at count |> some $"{name}: read payload"
    let length = release.Efi.Length
    let head = min 4099 length
    // Changing a returned copy, from storage or from the cache, affects no later read.
    for _ in 1 .. 2 do
        let copy = read 0 head
        require (copy = Array.sub release.Efi 0 head) $"{name}: wrong partial payload"
        for i in 0 .. head - 1 do copy.[i] <- copy.[i] ^^^ 0xFFuy
    let pieces = // unaligned after the first, so reads cross blocks and chunks
        [| yield read 0 head
           for at in head .. PackageRelease.BootChunkBytes .. length - 1 do
               yield read at (min PackageRelease.BootChunkBytes (length - at)) |]
    require (Array.concat pieces = release.Efi) $"{name}: wrong payload"
    let whole = min PackageRelease.BootChunkBytes length
    require (read 0 whole = Array.sub release.Efi 0 whole) $"{name}: wrong aligned chunk"
    require (InstalledDeployment.readPayload g -1 1 |> Option.isNone) $"{name}: negative payload offset accepted"
    let grant = InstalledDeployment.closure g |> some $"{name}: closure"
    let asset pkg file =
        let view = Packages.resolve grant pkg |> package $"{name}: {pkg}"
        Packages.openAsset view file |> package $"{name}: {file}"
    require (asset "app" "app.bin" = release.App && asset "stable" "stable.bin" = stableBytes) $"{name}: wrong package bytes"
    match Packages.resolve grant "absent" with
    | Packages.Err Packages.Denied -> ()
    | _ -> failwithf "%s: closure is not exact" name

let withGeneration name (g: InstalledDeployment.OsGeneration option) (body: InstalledDeployment.OsGeneration -> 'T) : 'T =
    let g = some $"{name}: open generation" g
    try body g
    finally InstalledDeployment.closeGeneration g

// ---- Scenario ---------------------------------------------------------------

let run () =
    let stable, pending, tried = BootState.PhaseStable, BootState.PhasePending, BootState.PhaseTried
    let packageKey, bootKey, rogueKey = createKey (), createKey (), createKey ()
    let verifyPackage, verifyBoot = verifyWith packageKey, verifyWith bootKey
    let r1 = publish packageKey bootKey 1L 9000
    let r2 = publish packageKey bootKey 2L 5000
    let r3 = publish packageKey bootKey 3L (PackageRelease.BootChunkBytes + 777)
    let r4 = publish packageKey bootKey 4L 10001

    /// Apply an API to the running slot and store.
    let here api =
        let now = running.Value
        api openPartition Target now.View.Slot now.Store verifyPackage verifyBoot
    let current () = here InstalledDeployment.openCurrent
    let previous () = here InstalledDeployment.openPrevious
    let candidate () = here InstalledDeployment.openCandidate
    let retain release = here InstalledDeployment.retain (fetchFrom release)
    let promote g = here InstalledDeployment.promote g
    let rollback () = here InstalledDeployment.rollbackShared
    let confirm () = here InstalledDeployment.confirmShared
    let holds name release opener =
        preview name (fun () -> withGeneration name (opener ()) (checkGeneration name release))

    /// Reboot; check the boot state, the EFI slot and the running generation.
    let boots name slot trial highWater phase (release: Release) =
        shutdown ()
        let now = InstalledDeployment.openShared openPartition Target verifyPackage verifyBoot |> some $"{name}: open shared"
        running <- Some now
        expectView name slot release.Number trial highWater phase (Some now.View)
        let blocks = (release.Efi.Length + blockSize - 1) / blockSize
        let efi = Array.concat [ for i in 0 .. blocks - 1 -> pageAt (3 + slot) (int64 i) ]
        require (Array.sub efi 0 release.Efi.Length = release.Efi) $"{name}: wrong EFI bytes"
        holds name release current

    // Provision generation 1 on a blank disk.
    let provision release =
        InstalledDeployment.provisionGeneration openPartition Target verifyPackage verifyBoot (fetchFrom release)
    let wrongPackageSigner = seal rogueKey bootKey r2.Manifest r2
    let wrongBootSigner = seal packageKey rogueKey r2.Manifest r2
    refused "provision from a wrong signer" (fun () -> (provision wrongPackageSigner).IsSome)
    provision r1 |> expectView "provision" 0 1L 0L 1L stable
    boots "provisioned" 0 0L 1L stable r1
    require (previous () |> Option.isNone) "a new disk has a previous generation"
    require (candidate () |> Option.isNone) "a new disk has a candidate"

    // Unauthentic or malformed releases write nothing.
    for name, release in
        [ "wrong package signer", wrongPackageSigner
          "wrong boot signer", wrongBootSigner
          "swapped signers", seal bootKey packageKey r2.Manifest r2
          "malformed signed manifest", seal packageKey bootKey (Array.append r2.Manifest [| 0uy |]) r2
          "forged package signature", altering "manifest.sig" (fun _ -> pattern 64 7) r2
          "forged boot signature", altering "boot.sig" (fun _ -> pattern 64 7) r2
          "short signature", altering "boot.sig" dropLast r2
          "tampered manifest", altering "manifest" flipLast r2
          "tampered envelope", altering "boot.manifest" flipLast r2
          "mixed releases", { r2 with Files = r2.Files.Add("manifest", r3.Files.["manifest"]).Add("manifest.sig", r3.Files.["manifest.sig"]) } ] do
        refused name (fun () -> retain release)

    // Authentic releases with bad content never become a candidate.
    let appObject = r2.Files |> Map.findKey (fun path _ -> path.StartsWith "objects/" && not (r1.Files.ContainsKey path))
    for name, path, change in
        [ "tampered payload", "boot/0", flipLast
          "short payload", "boot/0", dropLast
          "tampered package", appObject, flipLast ] do
        require (not (preview name (fun () -> retain (altering path change r2)))) $"{name}: accepted"
        require (candidate () |> Option.isNone) $"{name}: became a candidate"
        boots name 0 0L 1L stable r1

    // Cut power early, midway and late in a retain. A candidate is all or nothing.
    let blank = snapshot ()
    boots "before retain" 0 0L 1L stable r1
    let writesBefore, flushesBefore = writes.[7], flushes.[7]
    require (retain r2) "measure retain"
    let writeCount, flushCount = writes.[7] - writesBefore, flushes.[7] - flushesBefore
    for onFlush, count in [ false, writeCount; true, flushCount ] do
        for left in List.distinct [ 1; (count + 1) / 2; count ] do
            let name = $"retain cut (flush={onFlush}, {left}/{count})"
            restore blank
            boots name 0 0L 1L stable r1
            fault <- Some { Partition = 7; OnFlush = onFlush; Left = left }
            let accepted = preview name (fun () -> retain r2)
            require dead $"{name}: fault not reached"
            boots name 0 0L 1L stable r1
            match candidate () with
            | Some g -> withGeneration name (Some g) (checkGeneration name r2)
            | None ->
                require (not accepted) $"{name}: lost an accepted candidate"
                require (retain r2) $"{name}: retry failed"
                holds name r2 candidate

    // A machine pins the host's generations, then keeps a history of its own. The
    // host never promotes, and its boot records and EFI slots are never written.
    restore blank
    let journal = BlockLease.createRamBackend 2 // outlives host reboots
    let machine () =
        InstalledDeployment.openMachine journal "vm" Target running.Value.Store verifyPackage verifyBoot
        |> some "open machine"
    let active () = InstalledDeployment.openMachineGeneration (machine ())
    let update g = InstalledDeployment.updateMachine (machine ()) g
    let expectIds name ids =
        let actual = InstalledDeployment.machineIds journal
        if actual <> ids then failwithf "%s: expected IDs %A, got %A" name ids actual
    let gc name = Packages.gcUnreferenced running.Value.Store |> package name
    preview "machine history" (fun () ->
        boots "machine host" 0 0L 1L stable r1
        withGeneration "create machine" (current ()) (fun g1 ->
            InstalledDeployment.createMachine (machine ()) g1 |> expectView "create machine" 0 1L 0L 1L stable
            refused "create a machine twice" (fun () -> (InstalledDeployment.createMachine (machine ()) g1).IsSome))
        holds "machine on 1" r1 active
        expectIds "machine on 1" (struct (1L, 0L, 2L, 1L))

        require (retain r2) "retain 2 for the machine"
        let revoked = candidate () |> some "open candidate 2"
        InstalledDeployment.closeGeneration revoked
        refused "update to a revoked handle" (fun () -> (update revoked).IsSome)
        expectIds "after a revoked handle" (struct (1L, 0L, 2L, 1L))
        withGeneration "update machine" (candidate ()) update |> expectView "update machine" 1 2L 0L 2L stable
        withGeneration "stale update" (current ()) (fun g1 ->
            refused "machine replay of 1" (fun () -> (update g1).IsSome))
        expectIds "machine on 2" (struct (2L, 1L, 5L, 2L))

        // Both survive a remount, each with its own selection.
        boots "host beside machine" 0 0L 1L stable r1
        holds "reopened machine" r2 active
        expectIds "reopened machine" (struct (2L, 1L, 5L, 2L))

        // Once the host replaces its candidate, only the machine holds 2.
        require (retain r3) "retain 3 beside the machine"
        withGeneration "roll back machine" (active ()) (fun g2 ->
            InstalledDeployment.rollbackMachine (machine ()) |> expectView "roll back machine" 0 1L 0L 2L stable
            refused "machine replay of 2" (fun () -> (update g2).IsSome))
        holds "rolled back machine" r1 active
        expectIds "rolled back machine" (struct (1L, 2L, 8L, 2L))
        gc "gc with a private previous" |> ignore
        boots "host after machine gc" 0 0L 1L stable r1
        InstalledDeployment.rollbackMachine (machine ()) |> expectView "return to private 2" 1 2L 0L 2L stable
        holds "private 2 after gc" r2 active
        expectIds "private 2 after gc" (struct (2L, 1L, 11L, 2L))

        // An open generation outlives its machine, but only until it is closed.
        let remove name = require (InstalledDeployment.deleteMachine (machine ())) $"{name}: failed"
        withGeneration "delete machine" (active ()) (fun g2 ->
            remove "delete machine"
            checkGeneration "open beyond deletion" r2 g2)
        require (gc "gc after machine deletion" > 0) "a deleted machine still holds its packages"
        remove "repeat delete"
        expectIds "deleted machine" (struct (0L, 0L, 0L, 0L))
        require (active () |> Option.isNone) "a deleted machine has a generation"
        refused "roll back a deleted machine" (fun () -> (InstalledDeployment.rollbackMachine (machine ())).IsSome)
        for i in 0 .. 2 do
            match Packages.rootRefs running.Value.Store $"vm.g{i}" with
            | Packages.Err Packages.NotFound -> ()
            | _ -> failwithf "deleted machine: root %d remains" i
        boots "host after machine deletion" 0 0L 1L stable r1
        holds "candidate after machine deletion" r3 candidate)

    // Retain 2, preview it, then replace it with 3.
    restore blank
    boots "retain" 0 0L 1L stable r1
    require (preview "retain 2" (fun () -> retain r2)) "retain 2 failed"
    let staleGrant =
        withGeneration "preview 2" (candidate ()) (fun g2 ->
            checkGeneration "preview 2" r2 g2
            require (preview "retain 3" (fun () -> retain r3)) "retain 3 failed"
            refused "promote a replaced candidate" (fun () -> (promote g2).IsSome)
            // The stale preview stays pinned, even against garbage collection.
            Packages.gcUnreferenced running.Value.Store |> package "gc with a pinned preview" |> ignore
            checkGeneration "pinned stale preview" r2 g2
            InstalledDeployment.closure g2 |> some "stale closure")
    Packages.gcUnreferenced running.Value.Store |> package "gc after close" |> ignore
    match Packages.resolve staleGrant "app" with
    | Packages.Err _ -> ()
    | Packages.Ok _ -> failwith "a closed preview still holds its packages"
    holds "current after gc" r1 current
    holds "candidate after gc" r3 candidate
    let closed = candidate () |> some "open candidate 3"
    // Cache the chunk that is read again after closing.
    require (InstalledDeployment.readPayload closed 0 1 = Some [| r3.Efi.[0] |]) "read candidate 3 before closing"
    InstalledDeployment.closeGeneration closed
    require (InstalledDeployment.closure closed |> Option.isNone) "closed generation has a closure"
    require (InstalledDeployment.readPayload closed 0 1 |> Option.isNone) "closed generation has a payload"
    refused "promote a closed candidate" (fun () -> (promote closed).IsSome)

    // Promote 3 after a reboot. No API used from here to the replays takes a fetch.
    boots "before promotion" 0 0L 1L stable r1
    withGeneration "promote 3" (candidate ()) (fun g ->
        checkGeneration "promote 3" r3 g
        promote g |> expectView "promote 3" 0 1L 3L 3L pending
        refused "promote while pending" (fun () -> (promote g).IsSome))
    refused "confirm before the trial" (fun () -> (confirm ()).IsSome)
    selector "consume 3" BootState.consume
    boots "trial of 3" 1 3L 3L tried r3
    confirm () |> expectView "confirm 3" 1 3L 0L 3L stable
    boots "confirmed 3" 1 0L 3L stable r3
    holds "previous 1" r1 previous
    for stale in [ r3; r2; r1 ] do
        refused $"replay of {stale.Number}" (fun () -> retain stale)

    // Retaining 4 keeps the previous generation.
    require (preview "retain 4" (fun () -> retain r4)) "retain 4 failed"
    holds "previous beside a candidate" r1 previous
    holds "current beside a candidate" r3 current

    let trial4 name =
        withGeneration name (candidate ()) promote |> expectView name 1 3L 4L 4L pending
        selector name BootState.consume
        boots name 0 4L 4L tried r4

    // Cut power at every boot-record and inactive-EFI write and flush of the
    // promotion. Both the rollback and a retry must then work offline.
    let ready = snapshot ()
    for partition, onFlush in [ 2, false; 2, true; 3, false; 3, true ] do
        let mutable left = 1
        let mutable reached = true
        while reached do
            let name = $"promotion cut (partition {partition}, flush={onFlush}, {left})"
            restore ready
            boots name 1 0L 3L stable r3
            fault <- Some { Partition = partition; OnFlush = onFlush; Left = left }
            let result = withGeneration name (candidate ()) promote
            reached <- dead
            if not reached then
                require (left > 1) $"{name}: fault not reached"
                expectView name 1 3L 4L 4L pending result
            else
                require result.IsNone $"{name}: accepted"
                boots name 1 0L 3L stable r3
                holds name r1 previous
                holds name r4 candidate
                let crashed = snapshot ()
                boots name 1 0L 3L stable r3
                rollback () |> expectView name 1 3L 1L 3L pending
                selector name BootState.consume
                boots name 0 1L 3L tried r1
                restore crashed
                boots name 1 0L 3L stable r3
                trial4 name
            left <- left + 1

    // Complete a rollback: the high-water mark stays, and 3 becomes the previous.
    restore ready
    boots "before rollback" 1 0L 3L stable r3
    rollback () |> expectView "rollback" 1 3L 1L 3L pending
    selector "consume rollback" BootState.consume
    boots "trial of rollback" 0 1L 3L tried r1
    confirm () |> expectView "confirm rollback" 0 1L 0L 3L stable
    boots "rolled back" 0 0L 3L stable r1
    holds "previous after rollback" r3 previous
    refused "replay after rollback" (fun () -> retain r3)

    // A rejected trial falls back to 3 and cannot be replayed.
    restore ready
    boots "before trial of 4" 1 0L 3L stable r3
    trial4 "trial of 4"
    selector "reject 4" BootState.reject
    boots "rejected 4" 1 0L 4L stable r3
    refused "replay of rejected 4" (fun () -> retain r4)
    shutdown ()
    printfn "OS generations: signatures, preview, pins, offline promotion, power cuts, rollback, replay, reject and machine history passed"

try run ()
finally Directory.Delete(temp, true)
