// Host proof that only a doubly signed OS generation with explicit entrypoints
// yields loadable code, and that paintings are admitted only as exact, plain data
// (needs OpenSSL 3).
// dotnet fsi --define:RBO_HOST --define:VFS_SCOPE_HOST --define:BLOB_HOST --define:HOST_TEST scripts/storage/test_generation_loader.fsx
//
// Releases come from the real CLI, built here from the current sources, with
// throwaway keys. Correctly signed releases that the CLI would refuse to publish
// are assembled here from the same library. Every file is new and lives in one private temporary
// directory; package stores are in RAM.
#load "../../os/rbo.fs"
#load "../../os/managed_link.fs"
#load "../../lib/storage/VfsScope.fs"
#load "../../services/storage/block_lease.fs"
#load "../../services/storage/block_pool.fs"
#load "../../services/storage/blob.fs"
#load "../../user/packages/packages.fs"
#load "../../user/home/PackageStorage.fs"
#load "../../user/packages/package_release.fs"
#load "../../lib/storage/BootState.fs"
#load "../../user/home/InstalledDeployment.fs"
#load "../../user/home/GenerationLoader.fs"

open System
open System.Diagnostics
open System.IO

[<Literal>]
let Target = "desktop-dev"

[<Literal>]
let Key = "os-generation"

let repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", ".."))
let temp = Directory.CreateTempSubdirectory("rbt-generation-loader-").FullName
let inTemp (name: string) = Path.Combine(temp, name)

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

/// Build the CLI outside the checkout, so that a stale build there is never used.
/// Build nodes must not outlive the build: they could hold its output pipes open.
let buildCli () : string =
    let host = inTemp "host"
    succeed "dotnet" [ "build"; "tools/package-release/package-release.fsproj"; "--artifacts-path"; inTemp "build"
                       "-o"; host; "--nologo"; "-v:q"; "-nodeReuse:false" ] |> ignore
    Path.Combine(host, "package-release.dll")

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

let mutable signatures = 0

let signWith (privatePem: string) (message: byte[]) : byte[] =
    signatures <- signatures + 1
    let messagePath = inTemp $"to-sign.{signatures}"
    let signaturePath = inTemp $"signed.{signatures}"
    createNew messagePath message
    succeed "openssl" [ "pkeyutl"; "-sign"; "-rawin"; "-inkey"; privatePem; "-in"; messagePath; "-out"; signaturePath ]
    |> ignore
    File.ReadAllBytes signaturePath

// ---- Releases ---------------------------------------------------------------

let pattern length seed = Array.init length (fun i -> byte (i * 31 + (i >>> 8) * 17 + seed))

/// A four-byte magic and little-endian int32 words, followed by the body.
let envelope (magic: string) (words: int list) (body: byte[]) : byte[] =
    let littleEndian (value: int) = Array.init 4 (fun i -> byte (value >>> (8 * i)))
    Array.concat [ Text.Encoding.ASCII.GetBytes magic; words |> List.map littleEndian |> Array.concat; body ]

/// RBP1: guest, stubs and runtime lengths, then those segments.
let notesImage seed = envelope "RBP1" [ 5000; 300; 700 ] (pattern 6000 seed)

/// RMC1: desktop, stubs and runtime lengths, then those segments.
let compositorImage desktop seed = envelope "RMC1" [ desktop; 200; 800 ] (pattern (desktop + 1000) seed)

/// RBU1: version, code length and entry offset, then the code.
let userspaceImage seed = envelope "RBU1" [ 1; 4500; 16 ] (pattern 4500 seed)

/// Overwrite a little-endian field of `width` bytes.
let put (bytes: byte[]) (at: int) (width: int) (value: int64) =
    for i in 0 .. width - 1 do bytes.[at + i] <- byte (value >>> (8 * i))

/// Offset of program header `index` in a workerImage.
let programHeader index = 64 + 56 * index

/// A static ELF64 of `size` > 4128 bytes with RX and RW PT_LOADs, PT_TLS and
/// PT_GNU_EH_FRAME.
let workerImage (size: int) (seed: int) : byte[] =
    let image = pattern size seed
    Array.fill image 0 (programHeader 4) 0uy
    Array.blit [| 0x7Fuy; byte 'E'; byte 'L'; byte 'F'; 2uy; 1uy; 1uy |] 0 image 0 7
    put image 16 2 2L // ET_EXEC
    put image 18 2 62L // EM_X86_64
    put image 20 4 1L
    put image 24 8 0x8000010200L // entry
    put image 32 8 64L // program header table
    put image 52 2 64L
    put image 54 2 56L
    put image 56 2 4L
    let header index (kind: int64) (flags: int64) (offset: int) (fileSize: int) (memorySize: int) (align: int64) =
        let at = programHeader index
        let address = 0x8000010000L + int64 offset
        put image at 4 kind
        put image (at + 4) 4 flags
        [ int64 offset; address; address; int64 fileSize; int64 memorySize; align ]
        |> List.iteri (fun i value -> put image (at + 8 + 8 * i) 8 value)
    header 0 1L 5L 0 4096 4096 4096L // PT_LOAD, RX
    header 1 1L 6L 4096 (size - 4096) (size + 4096) 4096L // PT_LOAD, RW, with .bss
    header 2 7L 4L 4096 16 32 8L // PT_TLS
    header 3 0x6474E550L 4L 4112 16 16 4L // PT_GNU_EH_FRAME
    image

let artNames = [ "prism"; "sumi"; "solstice" ]

/// 1280x800 opaque BGRA pixels.
let painting seed =
    Array.init 4096000 (fun i -> if i % 4 = 3 then 255uy else byte (i * 7 + (i >>> 12) * 13 + seed))

/// Worker and Art are empty for a release from before those packages existed.
type Release =
    { Number: int64; Dir: string; Notes: byte[]; Compositor: byte[]; Userspace: byte[]
      Worker: byte[]; Art: (string * byte[]) list }

type Style =
    /// The images through their dedicated options, and art.
    | Full
    /// As Full, but with the images as ordinary packages of the same name,
    /// version, path and bytes.
    | Plain
    /// Entrypoints, but neither a GPU worker nor art.
    | Legacy

/// Generation 2 has a compositor and a worker over 2 MiB, which only their
/// options can publish.
let publish (cli: string) (packagePem: string) (bootPem: string) (name: string) (number: int64) (style: Style) : Release =
    let input = Directory.CreateDirectory(inTemp $"{name}-input").FullName
    let file (fileName: string) bytes =
        let path = Path.Combine(input, fileName)
        createNew path bytes
        path
    let release : Release =
        { Number = number
          Dir = inTemp name
          Notes = notesImage (int number)
          Compositor = compositorImage (if number = 2L then 2200000 else 4000) (50 + int number)
          Userspace = userspaceImage (100 + int number)
          Worker = if style = Legacy then [||] else workerImage (if number = 2L then 2300000 else 6000) (150 + int number)
          Art =
            if style = Legacy then []
            else artNames |> List.mapi (fun i art -> art, painting (10 * int number + i)) }
    let efi = file "boot.efi" (pattern 5000 (200 + int number))
    let notes = file "app.rbo" release.Notes
    let compositor = file "Composit.rbo" release.Compositor
    let userspace = file "init.rbu" release.Userspace
    let entrypoints = [ "--notes-rbo"; notes; "--compositor"; compositor; "--userspace"; userspace ]
    let code =
        match style with
        | Full -> entrypoints @ [ "--gpu-worker"; file "worker.elf" release.Worker ]
        | Legacy -> entrypoints
        | Plain ->
            let worker = file "worker.elf" release.Worker
            [ $"pkg-notes:{number}:{notes}"
              $"rbt-compositor:{number}:{compositor}"
              $"rbt-init:{number}:{userspace}"
              $"rbt-gpu-worker:{number}:{worker}" ]
    let art =
        if release.Art.IsEmpty then []
        else
            let dir = Directory.CreateDirectory(Path.Combine(input, "art")).FullName
            for art, pixels in release.Art do createNew (Path.Combine(dir, art + ".rbta")) pixels
            [ "--desktop-art"; dir ]
    let ordinary = file "stable.bin" (pattern 900 99)
    succeed "dotnet" ([ cli; "publish-boot"; release.Dir; packagePem; bootPem; Target; string number; efi ]
                      @ code @ art @ [ $"stable:1.0:{ordinary}" ]) |> ignore
    release

let fetchFrom (release: Release) (path: string) (limit: int) : byte[] option =
    let file = FileInfo(Path.Combine(release.Dir, path))
    if file.Exists && file.Length <= int64 limit then Some (File.ReadAllBytes file.FullName) else None

let mutable blockReads = 0

/// A 64 MiB store: room for two generations with 12.3 MB of art each. RAM is used
/// only for blocks written. Counts block reads.
let newStore () =
    let ram = BlockLease.createRamBackend 16384
    let counted : BlockLease.BlockBackend =
        { ram with
            ReadBlock = fun block target offset ->
                blockReads <- blockReads + 1
                ram.ReadBlock block target offset }
    Packages.createStore counted 32 |> package "create store"

/// A package of an assembled release. Needs names earlier parts to depend on.
type Part =
    { Package: string; PartVersion: string; Files: (string * byte[]) list
      Runs: string list; Needs: string list }

let part name version files : Part = { Package = name; PartVersion = version; Files = files; Runs = []; Needs = [] }

/// Sign `parts`, whatever they hold, as release `number`. Returns its fetch function.
let assemble (packagePem: string) (bootPem: string) (number: int64) (parts: Part list) : string -> int -> byte[] option =
    let scratch = newStore ()
    let built = Collections.Generic.Dictionary<string, Packages.PackageRef * byte[]>()
    for p in parts do
        let needs = [| for name in p.Needs -> fst built.[name] |]
        let staging =
            Packages.beginStage scratch p.Package p.PartVersion Packages.UntrustedArtifact needs (Array.ofList p.Runs)
            |> package $"stage {p.Package}"
        for path, bytes in p.Files do Packages.addAsset staging path bytes |> package $"add {path}"
        let pkg = Packages.commitStage staging |> package $"commit {p.Package}"
        built.[p.Package] <- (pkg, Packages.exportBlob scratch pkg |> package $"export {p.Package}")
    let packages =
        Array.ofSeq built.Values
        |> Array.sortWith (fun (a: Packages.PackageRef, _) (b: Packages.PackageRef, _) -> String.CompareOrdinal(a.Name, b.Name))
    let lengths = packages |> Array.map (fun (_, blob) -> blob.Length)
    let manifest = PackageRelease.encode Target number (Array.map fst packages) lengths |> some "encode manifest"
    let efi = pattern 5000 (int number)
    let digest = Security.Cryptography.SHA256.HashData(efi: byte[])
    let boot = PackageRelease.encodeBoot manifest efi.Length digest |> some "encode boot"
    let files = Collections.Generic.Dictionary<string, byte[]>()
    files.["manifest"] <- manifest
    files.["manifest.sig"] <- signWith packagePem manifest
    files.["boot.manifest"] <- boot
    files.["boot.sig"] <- signWith bootPem boot
    files.["boot/0"] <- efi
    for pkg, blob in packages do files.["objects/" + pkg.DigestHex] <- blob
    fun path limit ->
        match files.TryGetValue path with
        | true, bytes when bytes.Length <= limit -> Some bytes
        | _ -> None

// ---- Checks -----------------------------------------------------------------

/// A package of a live generation, read without going through the loader.
let viewOf what (os: InstalledDeployment.OsGeneration) (name: string) : Packages.PackageView =
    let grant = InstalledDeployment.closure os |> some $"{what}: closure"
    Packages.resolve grant name |> package $"{what}: resolve {name}"

/// The package is installed with exactly these bytes and entrypoints, and has
/// gained no native-code provenance.
let expectPackage what os (number: int64) (name: string) (path: string) (bytes: byte[]) (entrypoints: string[]) =
    let view = viewOf what os name
    let manifest = Packages.manifest view |> package $"{what}: manifest of {name}"
    require (manifest.Ref.Name = name && manifest.Ref.Version = string number) $"{what}: wrong ref of {name}"
    require (manifest.Entrypoints = entrypoints) $"{what}: wrong entrypoints of {name}"
    require (manifest.Provenance = Packages.UntrustedArtifact) $"{what}: {name} gained provenance"
    require (Packages.openAsset view path |> package path = bytes) $"{what}: wrong bytes of {name}"
    match Packages.requireTrustedRbo view path with
    | Packages.Err Packages.UntrustedForNative -> ()
    | other -> failwithf "%s: requireTrustedRbo on %s: %A" what name other
    manifest.Ref

let artPackage art = "rbt-art-" + art

/// Ask for a painting's ref. That must not read the painting, which alone fills
/// 1000 blocks.
let paintingRef what (os: InstalledDeployment.OsGeneration) (path: string) : Packages.PackageRef option =
    let before = blockReads
    let found = GenerationLoader.paintingRef os path
    let reads = blockReads - before
    require (reads < 64) $"{what}: {reads} blocks read to authorize {path}"
    found

let expectNoArt what os =
    for art in artNames do
        require (paintingRef what os (art + ".rbta") |> Option.isNone) $"{what}: {art} admitted"

/// The loader admits exactly this release's paintings.
let expectArt what (os: InstalledDeployment.OsGeneration) (release: Release) =
    if release.Art.IsEmpty then expectNoArt what os
    for art, _ in release.Art do
        let pkg = paintingRef what os (art + ".rbta") |> some $"{what}: authorize {art}"
        require (pkg.Name = artPackage art && pkg.Version = string release.Number) $"{what}: wrong ref of {art}"
        let grant = InstalledDeployment.closure os |> some $"{what}: closure"
        Packages.resolveRef grant pkg |> package $"{what}: resolve {art}" |> ignore
    for path in [ ""; "prism"; "Prism.rbta"; "/prism.rbta"; "art-credits.txt"; "rbt-art-prism"; "stable.bin"; "worker.elf" ] do
        require (paintingRef what os path |> Option.isNone) $"{what}: painting {path} admitted"

/// Also compare the installed paintings in full. They are plain data.
let expectArtBytes what os (release: Release) =
    expectArt what os release
    for art, pixels in release.Art do
        let path = art + ".rbta"
        let installed = expectPackage what os release.Number (artPackage art) path pixels [||]
        require (paintingRef what os path = Some installed) $"{what}: wrong digest of {art}"

/// The loader admits exactly this release's images and paintings.
let expectLoads what (os: InstalledDeployment.OsGeneration) (release: Release) =
    require (InstalledDeployment.generation os = release.Number) $"{what}: wrong generation"
    let check name path bytes (load: InstalledDeployment.OsGeneration -> (Packages.PackageRef * byte[]) option) =
        let loadedRef, loaded = load os |> some $"{what}: load {name}"
        require (loaded = bytes) $"{what}: loaded wrong bytes of {name}"
        // Checked after loading: loading must not elevate the package.
        let installed = expectPackage what os release.Number name path bytes [| path |]
        require (loadedRef = installed) $"{what}: loaded wrong ref of {name}"
    check "pkg-notes" "app.rbo" release.Notes GenerationLoader.notes
    check "rbt-compositor" "Composit.rbo" release.Compositor GenerationLoader.compositor
    check "rbt-init" "init.rbu" release.Userspace GenerationLoader.userspace
    if release.Worker.Length > 0 then check "rbt-gpu-worker" "worker.elf" release.Worker GenerationLoader.gpuWorker
    else require (GenerationLoader.gpuWorker os |> Option.isNone) $"{what}: absent worker admitted"
    expectArt what os release

let expectNoCode what (os: InstalledDeployment.OsGeneration) =
    require (GenerationLoader.notes os |> Option.isNone) $"{what}: notes admitted"
    require (GenerationLoader.compositor os |> Option.isNone) $"{what}: compositor admitted"
    require (GenerationLoader.userspace os |> Option.isNone) $"{what}: userspace admitted"
    require (GenerationLoader.gpuWorker os |> Option.isNone) $"{what}: worker admitted"

let expectDenied what os =
    expectNoCode what os
    expectNoArt what os

// ---- Scenario ---------------------------------------------------------------

let run () =
    let packagePem, packagePublic = createKey "package"
    let bootPem, bootPublic = createKey "boot"
    let _, strangerPublic = createKey "stranger"
    let verifyPackage, verifyBoot = verifyWith packagePublic, verifyWith bootPublic
    let verifyStranger = verifyWith strangerPublic
    let wrongKeys =
        [ "swapped keys", verifyBoot, verifyPackage
          "wrong package key", verifyStranger, verifyBoot
          "wrong boot key", verifyPackage, verifyStranger ]

    let cli = buildCli ()
    let r1 = publish cli packagePem bootPem "release1" 1L Full
    let r2 = publish cli packagePem bootPem "release2" 2L Full
    let plain = publish cli packagePem bootPem "plain1" 1L Plain
    let legacy = publish cli packagePem bootPem "legacy1" 1L Legacy
    require (r2.Compositor.Length > 2 * 1024 * 1024) "generation 2 compositor is not over 2 MiB"
    require (r2.Worker.Length > 2 * 1024 * 1024) "generation 2 worker is not over 2 MiB"
    require ({ plain with Dir = r1.Dir } = r1) "plain release has different bytes"

    let retain store highWater release =
        PackageRelease.retainGeneration store Key Target highWater verifyPackage verifyBoot (fetchFrom release)
    let tryOpen store = PackageRelease.openGeneration store Key Target verifyPackage verifyBoot
    /// Open the selection afresh, check it, and close it again.
    let selected what store release =
        let os = tryOpen store |> some $"{what}: open"
        expectLoads what os release
        InstalledDeployment.closeGeneration os

    // Correctly signed packages with the right name, version, path and bytes
    // are still data unless the release declares them as entrypoints.
    do
        let store = newStore ()
        require (retain store 0L plain) "retain plain release"
        let os = tryOpen store |> some "open plain release"
        expectPackage "plain" os 1L "pkg-notes" "app.rbo" plain.Notes [||] |> ignore
        expectPackage "plain" os 1L "rbt-compositor" "Composit.rbo" plain.Compositor [||] |> ignore
        expectPackage "plain" os 1L "rbt-init" "init.rbu" plain.Userspace [||] |> ignore
        expectPackage "plain" os 1L "rbt-gpu-worker" "worker.elf" plain.Worker [||] |> ignore
        expectNoCode "plain" os
        expectArt "plain" os plain // paintings need no entrypoint
        InstalledDeployment.closeGeneration os

    // A release from before the worker and art still loads, and gains neither from
    // its successor.
    do
        let store = newStore ()
        require (retain store 0L legacy) "retain legacy release"
        let old = tryOpen store |> some "open legacy release"
        expectLoads "legacy" old legacy
        require (retain store 1L r2) "replace legacy release"
        expectLoads "superseded legacy" old legacy
        selected "after legacy" store r2
        InstalledDeployment.closeGeneration old

    let retainParts store highWater number parts =
        PackageRelease.retainGeneration store Key Target highWater verifyPackage verifyBoot
            (assemble packagePem bootPem number parts)
    let stable = part "stable" "1.0" [ "stable.bin", pattern 900 99 ]
    /// Install `parts` as generation 1 of a new store, and check it.
    let withParts what (parts: Part list) (check: InstalledDeployment.OsGeneration -> unit) =
        let store = newStore ()
        require (retainParts store 0L 1L (stable :: parts)) $"{what}: retain"
        let os = tryOpen store |> some $"{what}: open"
        check os
        InstalledDeployment.closeGeneration os

    // A successor without a worker or art does not fall back to the old ones.
    do
        let store = newStore ()
        require (retain store 0L r1) "retain before bare release"
        require (retainParts store 1L 3L [ stable ]) "retain bare release"
        let bare = tryOpen store |> some "open bare release"
        expectDenied "bare" bare
        InstalledDeployment.closeGeneration bare

    // Correctly signed, but not exactly the worker package.
    let image = workerImage 6000 7
    let worker = { part "rbt-gpu-worker" "1" [ "worker.elf", image ] with Runs = [ "worker.elf" ] }
    let workerOf bytes = { worker with Files = [ "worker.elf", bytes ] }
    for what, bytes in [ "small worker", image; "largest worker", workerImage (8 * 1024 * 1024) 8 ] do
        withParts what [ workerOf bytes ] (fun os ->
            let _, loaded = GenerationLoader.gpuWorker os |> some what
            require (loaded = bytes) $"{what}: wrong bytes")
    for what, wrong in
        [ "other package", { worker with Package = "rbt-worker" }
          "compositor role", { worker with Package = "rbt-compositor"; Files = [ "Composit.rbo", image ]; Runs = [ "Composit.rbo" ] }
          "other version", { worker with PartVersion = "2" }
          "other path", { worker with Files = [ "Worker.elf", image ]; Runs = [ "Worker.elf" ] }
          "no entrypoint", { worker with Runs = [] }
          "dependency", { worker with Needs = [ "stable" ] }
          "second asset", { worker with Files = [ "worker.elf", image; "extra", [| 1uy |] ] }
          "oversized", workerOf (workerImage (8 * 1024 * 1024 + 1) 8)
          "compositor image", workerOf (compositorImage 4000 9)
          "userspace image", workerOf (userspaceImage 9)
          "truncated header", workerOf (Array.sub image 0 63)
          "truncated segment", workerOf (Array.sub image 0 5999) ] do
        withParts $"worker, {what}" [ wrong ] (expectNoCode $"worker, {what}")

    // The right package, but not a static W^X executable.
    let text, data, tls = programHeader 0, programHeader 1, programHeader 2
    for what, at, width, value in
        [ "magic", 0, 1, 0L
          "32-bit", 4, 1, 1L
          "big-endian", 5, 1, 2L
          "ET_DYN", 16, 2, 3L
          "other machine", 18, 2, 183L
          "entry in data", 24, 8, 0x8000011000L
          "entry nowhere", 24, 8, 0L
          "table at end", 32, 8, 6000L
          "table past end", 32, 8, 5777L
          "negative table", 32, 8, -1L
          "header size", 54, 2, 64L
          "no headers", 56, 2, 0L
          "too many headers", 56, 2, 33L
          "PT_DYNAMIC", tls, 4, 2L
          "PT_INTERP", tls, 4, 3L
          "writable text", text + 4, 4, 7L
          "no executable segment", text + 4, 4, 4L
          "segment past end", data + 8, 8, 4097L
          "negative offset", data + 8, 8, -1L
          "negative file size", data + 32, 8, -1L
          "huge file size", data + 32, 8, Int64.MaxValue
          "memory below file size", data + 40, 8, 100L
          "memory wraps", data + 40, 8, Int64.MaxValue
          "TLS past end", tls + 8, 8, 5999L ] do
        let broken = Array.copy image
        put broken at width value
        withParts $"worker, {what}" [ workerOf broken ] (expectNoCode $"worker, {what}")

    // Correctly signed, but not exactly the paintings.
    let pixels = painting 3
    let art name = part (artPackage name) "1" [ name + ".rbta", pixels ]
    withParts "assembled art" (List.map art artNames) (fun os ->
        for name in artNames do
            require (paintingRef "assembled art" os (name + ".rbta") |> Option.isSome) $"assembled {name} denied")
    for what, wrong in
        [ "version, entrypoint and dependency",
          [ { art "prism" with PartVersion = "2" }
            { art "sumi" with Runs = [ "sumi.rbta" ] }
            { art "solstice" with Needs = [ "stable" ] } ]
          "second asset, size and path",
          [ { art "prism" with Files = [ "prism.rbta", pixels; "extra", [| 1uy |] ] }
            { art "sumi" with Files = [ "sumi.rbta", Array.sub pixels 0 4095996 ] }
            { art "solstice" with Files = [ "Solstice.rbta", pixels ] } ]
          // Each has exactly the encoded length of a real painting.
          "same length",
          [ { art "prism" with Files = [ "prism.rbta", Array.sub pixels 0 (4096000 - 14) ]; Runs = [ "prism.rbta" ] }
            { art "sumi" with Files = [ "sumi.rbta", Array.sub pixels 0 (4096000 - 10); "z", [| 1uy |] ] }
            { art "solstice" with Files = [ "sunshine.rbta", pixels ] } ] ] do
        withParts $"art, {what}" wrong (expectNoArt $"art, {what}")

    // Mismatched keys retain nothing.
    let store = newStore ()
    require (tryOpen store |> Option.isNone) "opened a generation from an empty store"
    for name, asPackage, asBoot in wrongKeys do
        require (not (PackageRelease.retainGeneration store Key Target 0L asPackage asBoot (fetchFrom r1))) $"{name}: retained"
        require (tryOpen store |> Option.isNone) $"{name}: left a selection"

    // Explicit entrypoints load.
    require (retain store 0L r1) "retain generation 1"
    let first = tryOpen store |> some "open generation 1"
    expectLoads "generation 1" first r1
    expectArtBytes "generation 1" first r1

    // Neither mismatched keys nor a replay disturb the selection.
    for name, asPackage, asBoot in wrongKeys do
        require (PackageRelease.openGeneration store Key Target asPackage asBoot |> Option.isNone) $"{name}: opened"
        require (not (PackageRelease.retainGeneration store Key Target 1L asPackage asBoot (fetchFrom r2))) $"{name}: replaced"
        selected $"after {name}" store r1
    require (not (retain store 1L r1)) "replay of generation 1 accepted"
    selected "after replay of 1" store r1

    // A lease opened before a replacement keeps its own generation. It is opened
    // here because closing the leases above may have revoked `first`.
    InstalledDeployment.closeGeneration first
    let superseded = tryOpen store |> some "reopen generation 1"
    require (retain store 1L r2) "retain generation 2"
    expectLoads "superseded generation 1" superseded r1
    let current = tryOpen store |> some "open generation 2"
    expectLoads "generation 2" current r2
    expectArtBytes "generation 2" current r2
    expectArtBytes "superseded generation 1" superseded r1
    expectLoads "superseded generation 1, with 2 open" superseded r1
    for release in [ r1; r2 ] do
        require (not (retain store 2L release)) $"replay of generation {release.Number} over 2 accepted"
        expectLoads "generation 2 after replay" current r2

    // A closed lease is dead, and does not take the selection with it.
    let closed what os =
        InstalledDeployment.closeGeneration os
        expectDenied what os
        match InstalledDeployment.closure os with
        | None -> ()
        | Some grant ->
            match Packages.resolve grant "pkg-notes" with
            | Packages.Err _ -> ()
            | Packages.Ok _ -> failwithf "%s: closure is still live" what
    closed "closed generation 1" superseded
    closed "closed generation 2" current
    selected "reopened after close" store r2
    expectDenied "closed generation 2 after reopen" current
    printfn "Generation loader: entrypoints, worker, art, keys, replay, replacement, close and provenance passed"

try run ()
finally Directory.Delete(temp, true)
