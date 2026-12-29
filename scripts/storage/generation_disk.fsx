// Install a signed release on a blank version 2 disk (requires .NET 10 and OpenSSL 3).
// Run by installed_disk.py --signed-generation, which creates, checks and publishes the disk:
// dotnet fsi --define:RBO_HOST --define:VFS_SCOPE_HOST --define:HOST_TEST scripts/storage/generation_disk.fsx RELEASE_DIR PACKAGE_PUB BOOT_PUB DISK [CANDIDATE_DIR]
//
// CANDIDATE_DIR holds a newer release signed with the same keys. It is retained in the
// package store as the update candidate, without changing the boot records or EFI images.
//
// DISK must be a regular file of exactly the version 2 size whose boot, state, image
// and package partitions are all zero, so an installed disk is never modified. The
// keys are raw 32-byte Ed25519 public keys. After a failure, discard DISK.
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

[<Literal>]
let KeyBytes = 32

[<Literal>]
let SignatureBytes = 64

let blockSize = BlockLease.BlockSize
let sectorBytes = int64 BootState.SectorBytes

let require ok reason = if not ok then failwith reason

// ---- Input files ------------------------------------------------------------

/// A whole non-empty regular file of at most `limit` bytes. Special files report
/// zero length, so they are refused before an open that could block.
let readBounded (path: string) (limit: int) : byte[] option =
    let info = FileInfo path
    if not info.Exists || not (isNull info.LinkTarget) || info.Length < 1L || info.Length > int64 limit then None
    else
        use file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
        let bytes = Array.zeroCreate<byte> (int info.Length)
        file.ReadExactly(bytes, 0, bytes.Length)
        if file.ReadByte() = -1 then Some bytes else None // else it grew

let readKey (path: string) : byte[] =
    match readBounded path KeyBytes with
    | Some key when key.Length = KeyBytes && Array.exists (fun b -> b <> 0uy) key -> key
    | _ -> failwithf "%s: not a raw %d-byte public key" path KeyBytes

/// Release paths are plain names separated by '/', so they cannot leave the directory.
let isReleasePath (path: string) : bool =
    path.Split('/')
    |> Array.forall (fun part ->
        part <> "" && part <> "." && part <> ".."
        && part |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '.' || c = '-' || c = '_'))

let fetchFrom (release: string) (path: string) (limit: int) : byte[] option =
    let bytes = if isReleasePath path then readBounded (Path.Combine(release, path)) limit else None
    if bytes.IsNone then eprintfn "Release file %s is missing, empty, too large or not regular" path
    bytes

// ---- Signatures -------------------------------------------------------------

// SubjectPublicKeyInfo header for Ed25519 (RFC 8410), followed by the 32-byte key.
let ed25519Prefix = Convert.FromHexString "302a300506032b6570032100"

/// A verifier for one raw public key, keeping its files under `temp`.
let verifier (temp: string) (name: string) (key: byte[]) : byte[] -> byte[] -> bool =
    let file (kind: string) = Path.Combine(temp, $"{name}.{kind}")
    File.WriteAllBytes(file "der", Array.append ed25519Prefix key)
    fun message signature ->
        if signature.Length <> SignatureBytes then false
        else
            File.WriteAllBytes(file "message", message)
            File.WriteAllBytes(file "signature", signature)
            let info = ProcessStartInfo("openssl", UseShellExecute = false)
            for arg in [ "pkeyutl"; "-verify"; "-rawin"; "-pubin"; "-keyform"; "DER"; "-inkey"; file "der"
                         "-in"; file "message"; "-sigfile"; file "signature" ] do
                info.ArgumentList.Add arg
            try
                use child = Process.Start info
                child.WaitForExit()
                child.ExitCode = 0
            with error ->
                eprintfn "Cannot run openssl: %s" error.Message
                false

// ---- Disk -------------------------------------------------------------------

/// Start and length in sectors of the partitions that provisioning may open.
let extent (number: int) : (int64 * int64) option =
    match number with
    | 2 -> Some (BootState.BootStart, BootState.BootSectors)
    | 3 -> Some (BootState.ImageAStart, BootState.ImageSectors)
    | 4 -> Some (BootState.ImageBStart, BootState.ImageSectors)
    | 7 -> Some (BootState.CasStart, BootState.CasSectors)
    | _ -> None

/// Open an existing regular file of exactly the version 2 size, for this process only.
let openDisk (path: string) : FileStream =
    let bytes = BootState.CasDiskSectors * sectorBytes
    let info = FileInfo path
    // Devices report zero length here, so they are never opened.
    require (info.Exists && isNull info.LinkTarget && info.Length = bytes)
        $"{path}: not a regular file of {bytes} bytes"
    new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 0)

let requireBlank (disk: FileStream) (name: string) (start: int64, sectors: int64) =
    let chunk = Array.zeroCreate<byte> (1 <<< 20) // every partition is a whole number of MiB
    let zeros = Array.zeroCreate<byte> chunk.Length
    disk.Position <- start * sectorBytes
    for _ in 1L .. sectors * sectorBytes / int64 chunk.Length do
        disk.ReadExactly(chunk, 0, chunk.Length)
        require (MemoryExtensions.SequenceEqual(ReadOnlySpan<byte>(chunk), ReadOnlySpan<byte>(zeros)))
            $"{name} is not blank; the disk is left unchanged"

/// Partition-relative 4 KiB blocks. Each partition can be open only once at a time.
let openPartition (disk: FileStream) (opened: HashSet<int>) (number: int)
    : (BlockLease.BlockBackend * (unit -> unit)) option =
    match extent number with
    | Some (start, sectors) when opened.Add number ->
        let blocks = sectors * sectorBytes / int64 blockSize
        let mutableOpen = ref true
        let seek block =
            let ok = mutableOpen.Value && block >= 0L && block < blocks
            if ok then disk.Position <- start * sectorBytes + block * int64 blockSize
            ok
        let backend : BlockLease.BlockBackend =
            { TotalBlocks = blocks
              ReadBlock = fun block target offset ->
                  if not (seek block) then false
                  else
                      disk.ReadExactly(target, offset, blockSize)
                      true
              WriteBlock = fun block source offset ->
                  if not (seek block) then false
                  else
                      disk.Write(source, offset, blockSize)
                      true
              Flush = fun () ->
                  if not mutableOpen.Value then false
                  else
                      disk.Flush true
                      true }
        let close () =
            if mutableOpen.Value then
                mutableOpen.Value <- false
                opened.Remove number |> ignore
        Some (backend, close)
    | _ -> None

// ---- Candidate --------------------------------------------------------------

/// Retain the newer signed release that `fetchCandidate` reads as the candidate of the
/// disk just provisioned with `installed`, then check it from a fresh mount.
let retainCandidate
    (disk: FileStream)
    (opened: HashSet<int>)
    (verifyPackage: byte[] -> byte[] -> bool)
    (verifyBoot: byte[] -> byte[] -> bool)
    (fetchCandidate: string -> int -> byte[] option)
    (installed: InstalledDeployment.View)
    : int64 =
    // Only the shared package store is writable here, not the boot records or an EFI image.
    let openPartition (number: int) : (BlockLease.BlockBackend * (unit -> unit)) option =
        match openPartition disk opened number with
        | Some (backend, close) when number <> 7 ->
            let readOnly : BlockLease.BlockBackend = { backend with WriteBlock = fun _ _ _ -> false }
            Some (readOnly, close)
        | partition -> partition
    let bootRecords () : byte[] =
        let bytes = Array.zeroCreate<byte> (int (BootState.BootSectors * sectorBytes))
        disk.Position <- BootState.BootStart * sectorBytes
        disk.ReadExactly(bytes, 0, bytes.Length)
        bytes
    let withRunning (body: InstalledDeployment.Running -> 'T) : 'T =
        match InstalledDeployment.openShared openPartition Target verifyPackage verifyBoot with
        | None -> failwith "the installed generation could not be reopened"
        | Some running ->
            try
                require (running.View = installed) "the boot state changed after provisioning"
                body running
            finally
                running.Close ()

    let before = bootRecords ()
    let expected =
        match PackageRelease.authenticateBoot Target installed.HighWater verifyPackage verifyBoot fetchCandidate with
        | Some release -> release
        | None -> failwith "the candidate is not an authentic release newer than the installed one"
    withRunning (fun running ->
        require
            (InstalledDeployment.retain
                openPartition Target running.View.Slot running.Store verifyPackage verifyBoot fetchCandidate)
            "the candidate was refused or could not be retained")
    disk.Flush true
    withRunning (fun running ->
        match InstalledDeployment.openCandidate
                  openPartition Target running.View.Slot running.Store verifyPackage verifyBoot with
        | None -> failwith "the retained candidate could not be reopened"
        | Some candidate ->
            try
                // Opening it has checked both signatures, every package and the whole image.
                require (PackageRelease.generationRelease candidate = Some expected)
                    "the retained candidate is not the requested release"
            finally
                InstalledDeployment.closeGeneration candidate)
    require (opened.Count = 0) "a partition was left open"
    require (bootRecords () = before) "retaining the candidate changed the boot records"
    expected.Generation

// ---- Main -------------------------------------------------------------------

let provision (release: string) (packagePublic: string) (bootPublic: string) (diskPath: string)
              (candidate: string option) =
    let packageKey, bootKey = readKey packagePublic, readKey bootPublic
    require (packageKey <> bootKey) "the package and boot public keys must differ"
    use disk = openDisk diskPath
    requireBlank disk "RBT-STATE" (BootState.StateStart, BootState.StateSectors)
    for number in [ 2; 3; 4; 7 ] do
        requireBlank disk $"partition {number}" (extent number).Value

    let temp = Directory.CreateTempSubdirectory "rbt-generation-"
    try
        let opened = HashSet<int>()
        let verifyPackage = verifier temp.FullName "package" packageKey
        let verifyBoot = verifier temp.FullName "boot" bootKey
        let view : InstalledDeployment.View option =
            InstalledDeployment.provisionGeneration
                (openPartition disk opened) Target verifyPackage verifyBoot (fetchFrom release)
        match view with
        | None -> failwith "the release was refused or could not be installed"
        | Some view ->
            require (opened.Count = 0) "a partition was left open"
            require (view.Slot = 0 && view.Trial = 0L && view.Phase = BootState.PhaseStable
                     && view.Active > 0L && view.Active = view.HighWater) "unexpected boot state"
            disk.Flush true
            printfn "Installed generation %d in slot A" view.Active
            match candidate with
            | None -> ()
            | Some directory ->
                let number = retainCandidate disk opened verifyPackage verifyBoot (fetchFrom directory) view
                printfn "Retained generation %d as the candidate" number
    finally
        temp.Delete true

let exitCode =
    let run release packagePublic bootPublic disk candidate =
        try
            provision release packagePublic bootPublic disk candidate
            0
        with error ->
            eprintfn "Cannot provision %s: %s" disk error.Message
            1
    match fsi.CommandLineArgs with
    | [| _; release; packagePublic; bootPublic; disk |] -> run release packagePublic bootPublic disk None
    | [| _; release; packagePublic; bootPublic; disk; candidate |] ->
        run release packagePublic bootPublic disk (Some candidate)
    | _ ->
        eprintfn "Usage: dotnet fsi --define:RBO_HOST --define:VFS_SCOPE_HOST --define:HOST_TEST scripts/storage/generation_disk.fsx RELEASE_DIR PACKAGE_PUB BOOT_PUB DISK [CANDIDATE_DIR]"
        2

exit exitCode
