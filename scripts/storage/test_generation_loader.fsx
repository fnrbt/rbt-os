// Host proof that only a doubly signed OS generation with explicit entrypoints
// yields loadable code, that a v2 generation runs only the apps in its signed
// catalog, and that paintings and font packs are admitted only as exact, plain
// data (needs OpenSSL 3). v2 generations may carry any package
// version; v1 generations only their own number.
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
#load "../../user/packages/SignedApps.fs"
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
                       "-o"; host; "--nologo"; "-v:q"; "-m:1"; "--disable-build-servers" ] |> ignore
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
let appImage guest seed = envelope "RBP1" [ guest; 300; 700 ] (pattern (guest + 1000) seed)
let notesImage seed = appImage 5000 seed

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

let artPackage art = "rbt-art-" + art

let imagePackages = [ "pkg-notes"; "rbt-compositor"; "rbt-init"; "rbt-gpu-worker" ]
let dataPackages = "rbt-fonts" :: List.map artPackage artNames

/// An RBTF pack of 25 + `size` bytes: one face with a one-letter family and `size`
/// >= 12 bytes that start like a TrueType file.
let fontPack (size: int) (seed: int) : byte[] =
    let face = pattern size seed
    Array.blit [| 0uy; 1uy; 0uy; 0uy |] 0 face 0 4
    let header = Array.zeroCreate<byte> 13
    put header 2 2 400L // weight
    put header 4 2 1L // family length
    put header 8 4 (int64 size)
    header.[12] <- byte 'a'
    envelope "RBTF" [ 1; 1 ] (Array.append header face)

type Style =
    /// The images through their dedicated options, art and fonts.
    | Full
    /// As Full, but with the images as ordinary packages of the same name,
    /// version, path and bytes.
    | Plain
    /// --legacy-boot: a v1 envelope, and neither a GPU worker, art nor fonts.
    | Legacy

/// Worker, Art and Fonts are empty for a release from before those packages existed.
/// Versions holds the explicit package versions.
type Release =
    { Number: int64; Dir: string; Style: Style; Versions: (string * string) list; Efi: byte[]
      Notes: byte[]; Compositor: byte[]; Userspace: byte[]
      Worker: byte[]; Art: (string * byte[]) list; Fonts: byte[] }

/// The usual contents of a release, with every package version tied to its number.
/// Generation 2 has a compositor and a worker over 2 MiB, which only their
/// options can publish.
let contents (name: string) (number: int64) (style: Style) : Release =
    { Number = number
      Dir = inTemp name
      Style = style
      Versions =
        if style = Legacy then []
        else imagePackages @ dataPackages |> List.map (fun package -> package, string number)
      Efi = pattern 5000 (200 + int number)
      Notes = notesImage (int number)
      Compositor = compositorImage (if number = 2L then 2200000 else 4000) (50 + int number)
      Userspace = userspaceImage (100 + int number)
      Worker = if style = Legacy then [||] else workerImage (if number = 2L then 2300000 else 6000) (150 + int number)
      Art =
        if style = Legacy then []
        else artNames |> List.mapi (fun i art -> art, painting (10 * int number + i))
      Fonts = if style = Legacy then [||] else fontPack (300 + int number) (170 + int number) }

/// The version that package `name`, made from the file `bytes`, must have.
let versionOf (release: Release) (name: string) (bytes: byte[]) : string =
    if release.Style = Legacy then string release.Number
    else
        match List.tryFind (fun (other, _) -> other = name) release.Versions with
        | Some (_, version) -> version
        | None -> Convert.ToHexString(Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant().Substring(0, 24)

let publishContents (cli: string) (packagePem: string) (bootPem: string) (release: Release) : unit =
    let number = release.Number
    let input = Directory.CreateDirectory(release.Dir + "-input").FullName
    let file (fileName: string) bytes =
        let path = Path.Combine(input, fileName)
        createNew path bytes
        path
    let efi = file "boot.efi" release.Efi
    let notes = file "app.rbo" release.Notes
    let compositor = file "Composit.rbo" release.Compositor
    let userspace = file "init.rbu" release.Userspace
    let entrypoints = [ "--notes-rbo"; notes; "--compositor"; compositor; "--userspace"; userspace ]
    let code =
        match release.Style with
        | Full -> entrypoints @ [ "--gpu-worker"; file "worker.elf" release.Worker ]
        | Legacy -> "--legacy-boot" :: entrypoints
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
    let fonts = if release.Fonts.Length = 0 then [] else [ "--desktop-fonts"; file "fonts.rbtf" release.Fonts ]
    let versions =
        release.Versions
        // The images of a Plain release have their versions in their own arguments.
        |> List.filter (fun (name, _) -> release.Style <> Plain || not (List.contains name imagePackages))
        |> List.collect (fun (name, version) -> [ "--package-version"; $"{name}:{version}" ])
    let ordinary = file "stable.bin" (pattern 900 99)
    succeed "dotnet" ([ cli; "publish-boot"; release.Dir; packagePem; bootPem; Target; string number; efi ]
                      @ versions @ code @ art @ fonts @ [ $"stable:1.0:{ordinary}" ]) |> ignore
    // An 81-byte v1 envelope, or v2 with 64 more bytes for each EFI chunk.
    let signed = File.ReadAllBytes(Path.Combine(release.Dir, "boot.manifest"))
    let chunks = (release.Efi.Length + PackageRelease.BootChunkBytes - 1) / PackageRelease.BootChunkBytes
    let version, length = if release.Style = Legacy then 1uy, 81 else 2uy, 81 + 64 * chunks
    require (signed.Length = length && signed.[9] = version) $"{release.Dir}: wrong boot envelope"

let publish (cli: string) (packagePem: string) (bootPem: string) (name: string) (number: int64) (style: Style) : Release =
    let release = contents name number style
    publishContents cli packagePem bootPem release
    release

let fetchDir (dir: string) (path: string) (limit: int) : byte[] option =
    let file = FileInfo(Path.Combine(dir, path))
    if file.Exists && file.Length <= int64 limit then Some (File.ReadAllBytes file.FullName) else None

let fetchFrom (release: Release) (path: string) (limit: int) : byte[] option = fetchDir release.Dir path limit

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

/// The ref and encoded object of each part, by name.
let buildParts (parts: Part list) : Collections.Generic.Dictionary<string, Packages.PackageRef * byte[]> =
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
    built

let entryOf (pkg: Packages.PackageRef) (label: string) (width: int) (height: int) (mono: bool) : SignedApps.App =
    { Package = pkg; Label = label; Width = width; Height = height; Mono = mono; Render = false }

/// The catalog package holding `bytes`, whatever they are, with the right version.
let rawCatalog (bytes: byte[]) : Part =
    part "rbt-apps" ((Packages.sha256Hex bytes).Substring(0, 24)) [ "apps.bin", bytes ]

let catalogPart (apps: SignedApps.App list) : Part =
    SignedApps.encode (Array.ofList apps) |> some "encode catalog" |> rawCatalog

/// `parts` with a catalog that lists the packages `ids` in that order.
let withCatalog (ids: string list) (parts: Part list) : Part list =
    let built = buildParts parts
    parts @ [ catalogPart [ for id in ids -> entryOf (fst built.[id]) ("App " + id) 400 300 false ] ]

/// Sign `parts`, whatever they hold, as release `number`, with a v2 envelope if
/// `isIndexed` and otherwise v1. Returns its fetch function.
let assemble (packagePem: string) (bootPem: string) (isIndexed: bool) (number: int64) (parts: Part list) : string -> int -> byte[] option =
    let packages =
        Array.ofSeq (buildParts parts).Values
        |> Array.sortWith (fun (a: Packages.PackageRef, _) (b: Packages.PackageRef, _) -> String.CompareOrdinal(a.Name, b.Name))
    let lengths = packages |> Array.map (fun (_, blob) -> blob.Length)
    let manifest = PackageRelease.encode Target number (Array.map fst packages) lengths |> some "encode manifest"
    let efi = pattern 5000 (int number)
    let digest = Security.Cryptography.SHA256.HashData(efi: byte[])
    let boot =
        if isIndexed then
            let entry = PackageRelease.chunkCommitment efi |> some "commit to EFI chunk"
            PackageRelease.encodeBootIndexed manifest efi.Length digest [| entry |] |> some "encode indexed boot"
        else PackageRelease.encodeBoot manifest efi.Length digest |> some "encode boot"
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
let expectPackage what os (version: string) (name: string) (path: string) (bytes: byte[]) (entrypoints: string[]) =
    let view = viewOf what os name
    let manifest = Packages.manifest view |> package $"{what}: manifest of {name}"
    require (manifest.Ref.Name = name && manifest.Ref.Version = version) $"{what}: wrong ref of {name}"
    require (manifest.Entrypoints = entrypoints) $"{what}: wrong entrypoints of {name}"
    require (manifest.Provenance = Packages.UntrustedArtifact) $"{what}: {name} gained provenance"
    require (Packages.openAsset view path |> package path = bytes) $"{what}: wrong bytes of {name}"
    match Packages.requireTrustedRbo view path with
    | Packages.Err Packages.UntrustedForNative -> ()
    | other -> failwithf "%s: requireTrustedRbo on %s: %A" what name other
    manifest.Ref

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

/// The loader admits exactly this release's font pack, which is plain data.
let expectFonts what (os: InstalledDeployment.OsGeneration) (release: Release) =
    let found = GenerationLoader.fontPackRef os
    if release.Fonts.Length = 0 then require found.IsNone $"{what}: absent fonts admitted"
    else
        let version = versionOf release "rbt-fonts" release.Fonts
        let installed = expectPackage what os version "rbt-fonts" "fonts.rbtf" release.Fonts [||]
        require (found = Some installed) $"{what}: wrong ref of the font pack"

/// The loader admits exactly this release's paintings.
let expectArt what (os: InstalledDeployment.OsGeneration) (release: Release) =
    if release.Art.IsEmpty then expectNoArt what os
    for art, pixels in release.Art do
        let pkg = paintingRef what os (art + ".rbta") |> some $"{what}: authorize {art}"
        let version = versionOf release (artPackage art) pixels
        require (pkg.Name = artPackage art && pkg.Version = version) $"{what}: wrong ref of {art}"
        let grant = InstalledDeployment.closure os |> some $"{what}: closure"
        Packages.resolveRef grant pkg |> package $"{what}: resolve {art}" |> ignore
    for path in [ ""; "prism"; "Prism.rbta"; "/prism.rbta"; "art-credits.txt"; "rbt-art-prism"; "stable.bin"; "worker.elf" ] do
        require (paintingRef what os path |> Option.isNone) $"{what}: painting {path} admitted"

/// Also compare the installed paintings in full. They are plain data.
let expectArtBytes what os (release: Release) =
    expectArt what os release
    for art, pixels in release.Art do
        let path = art + ".rbta"
        let version = versionOf release (artPackage art) pixels
        let installed = expectPackage what os version (artPackage art) path pixels [||]
        require (paintingRef what os path = Some installed) $"{what}: wrong digest of {art}"

/// The loader admits exactly `expected`, with these bundles, as apps. A catalog
/// package exists if `hasCatalog`.
let expectApps what (os: InstalledDeployment.OsGeneration) (hasCatalog: bool) (expected: (SignedApps.App * byte[]) list) =
    let entries = expected |> List.map fst |> Array.ofList
    require (GenerationLoader.appNames os = Array.map (fun (e: SignedApps.App) -> e.Package.Name) entries) $"{what}: wrong app names"
    let wantsRender = hasCatalog && Array.exists (fun (e: SignedApps.App) -> e.Render) entries
    require (GenerationLoader.requestsRender os = wantsRender) $"{what}: wrong render request"
    let catalog, admitted = GenerationLoader.admittedApps os |> some $"{what}: admit apps"
    require (admitted = entries) $"{what}: wrong apps: %A{admitted}"
    for entry, bytes in expected do
        let name = entry.Package.Name
        let loadedRef, loaded = GenerationLoader.app os name |> some $"{what}: load app {name}"
        require (loadedRef = entry.Package && loaded = bytes) $"{what}: wrong app {name}"
        let installed = expectPackage what os entry.Package.Version name "app.rbo" bytes [| "app.rbo" |]
        require (installed = entry.Package) $"{what}: wrong ref of {name}"
    if hasCatalog then
        let bytes = SignedApps.encode entries |> some $"{what}: encode catalog"
        let digest = GenerationLoader.catalogDigest admitted
        require (digest = Packages.sha256Hex bytes) $"{what}: wrong catalog digest"
        let installed = expectPackage what os (digest.Substring(0, 24)) "rbt-apps" "apps.bin" bytes [||]
        require (catalog = Some installed) $"{what}: wrong ref of the catalog"
    else require catalog.IsNone $"{what}: unexpected catalog"
    // Everything else in the generation, and names of nothing at all.
    for name in [ "stable"; "rbt-apps"; "rbt-init"; "rbt-compositor"; "rbt-gpu-worker"; "rbt-fonts"; "nothing"; "" ] do
        require (GenerationLoader.app os name |> Option.isNone) $"{what}: {name} admitted as an app"

let expectNoApps what (os: InstalledDeployment.OsGeneration) =
    require (GenerationLoader.appNames os = [||]) $"{what}: has app names"
    require (GenerationLoader.admittedApps os |> Option.isNone) $"{what}: apps admitted"
    require (GenerationLoader.notes os |> Option.isNone) $"{what}: notes admitted"
    require (not (GenerationLoader.requestsRender os)) $"{what}: requests rendering"

/// The loader admits exactly this release's images, paintings and font pack.
let expectLoads what (os: InstalledDeployment.OsGeneration) (release: Release) =
    require (InstalledDeployment.generation os = release.Number) $"{what}: wrong generation"
    require (PackageRelease.indexedGeneration os = (release.Style <> Legacy)) $"{what}: wrong envelope version"
    let check name path bytes (load: InstalledDeployment.OsGeneration -> (Packages.PackageRef * byte[]) option) =
        let loadedRef, loaded = load os |> some $"{what}: load {name}"
        require (loaded = bytes) $"{what}: loaded wrong bytes of {name}"
        // Checked after loading: loading must not elevate the package.
        let installed = expectPackage what os (versionOf release name bytes) name path bytes [| path |]
        require (loadedRef = installed) $"{what}: loaded wrong ref of {name}"
    check "pkg-notes" "app.rbo" release.Notes GenerationLoader.notes
    let notes = GenerationLoader.notes os |> some $"{what}: notes" |> fst
    expectApps what os (release.Style <> Legacy) [ entryOf notes "Notes" 540 380 false, release.Notes ]
    check "rbt-compositor" "Composit.rbo" release.Compositor GenerationLoader.compositor
    check "rbt-init" "init.rbu" release.Userspace GenerationLoader.userspace
    if release.Worker.Length > 0 then check "rbt-gpu-worker" "worker.elf" release.Worker GenerationLoader.gpuWorker
    else require (GenerationLoader.gpuWorker os |> Option.isNone) $"{what}: absent worker admitted"
    expectArt what os release
    expectFonts what os release

let expectNoCode what (os: InstalledDeployment.OsGeneration) =
    expectNoApps what os
    require (GenerationLoader.compositor os |> Option.isNone) $"{what}: compositor admitted"
    require (GenerationLoader.userspace os |> Option.isNone) $"{what}: userspace admitted"
    require (GenerationLoader.gpuWorker os |> Option.isNone) $"{what}: worker admitted"

let expectDenied what os =
    expectNoCode what os
    expectNoArt what os
    require (GenerationLoader.fontPackRef os |> Option.isNone) $"{what}: fonts admitted"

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
    require ({ plain with Dir = r1.Dir; Style = Full } = r1) "plain release has different bytes"

    // The codec covers every field and the order, and accepts nothing else.
    do
        let ref' name version digit : Packages.PackageRef =
            { Name = name; Version = version; DigestHex = String(digit, 64) }
        let one = entryOf (ref' "one" "1.0" 'a') "One" 240 180 true
        let two = entryOf (ref' "2_two-B" "v+2" 'b') "Two & more" 1280 800 false
        let expectedBytes =
            Array.concat
                [ "RBA1"B; [| 1uy |]
                  [| 3uy |]; "one"B; [| 3uy |]; "1.0"B; Array.create 64 (byte 'a'); [| 3uy |]; "One"B
                  [| 240uy; 0uy; 180uy; 0uy; 1uy |] ]
        require (SignedApps.encode [| one |] = Some expectedBytes) "wrong catalog encoding"
        // The last byte holds both flags and nothing else.
        let withFlags (flags: int) =
            Array.append (Array.sub expectedBytes 0 (expectedBytes.Length - 1)) [| byte flags |]
        for flags, mono, render in [ 0, false, false; 1, true, false; 2, false, true; 3, true, true ] do
            let apps = [| { one with Mono = mono; Render = render } |]
            require (SignedApps.encode apps = Some (withFlags flags)) $"flags {flags}: wrong encoding"
            require (SignedApps.decode (withFlags flags) = Some apps) $"flags {flags}: wrong decoding"
        for flags in 4 .. 255 do
            require (SignedApps.decode (withFlags flags)).IsNone $"flags {flags}: decoded"
        let widest i =
            entryOf (ref' (String(char (int 'a' + i), 56)) (String('9', 32)) 'c') (String('~', 32)) 1280 800 true
        let smallest = entryOf (ref' "a" "1" 'd') " " 240 180 false
        let sizeOf apps = (SignedApps.encode apps |> some "encode bounds").Length
        require (sizeOf [| smallest |] = SignedApps.minCatalogBytes) "wrong minimum catalog size"
        require (sizeOf (Array.init 6 widest) = SignedApps.maxCatalogBytes) "wrong maximum catalog size"
        for apps in [ [| one |]; [| one; two |]; [| two; one |]; Array.init 6 widest; [| smallest |] ] do
            let bytes = SignedApps.encode apps |> some "encode apps"
            require (SignedApps.decode bytes = Some apps) "catalog does not round-trip"
            require (SignedApps.digest apps = Packages.sha256Hex bytes) "wrong digest"
            for cut in 0 .. bytes.Length - 1 do
                require (SignedApps.decode (Array.sub bytes 0 cut)).IsNone $"catalog cut to {cut} bytes decoded"
            require (SignedApps.decode (Array.append bytes [| 0uy |])).IsNone "trailing byte decoded"
        let variants =
            [ [| one; two |]; [| two; one |]; [| one |]
              [| { one with Package = ref' "won" "1.0" 'a' }; two |]
              [| { one with Package = ref' "one" "1.1" 'a' }; two |]
              [| { one with Package = ref' "one" "1.0" 'e' }; two |]
              [| { one with Label = "Won" }; two |]
              [| { one with Width = 241 }; two |]
              [| { one with Height = 181 }; two |]
              [| { one with Mono = false }; two |]
              [| { one with Render = true }; two |]
              [| one; { two with Render = true } |] ]
        require ((variants |> List.map SignedApps.digest |> List.distinct).Length = variants.Length) "digest misses a field"
        let named name = [| { one with Package = ref' name "1.0" 'a' } |]
        for what, apps in
            [ "no apps", [||]
              "seven apps", Array.init 7 widest
              "duplicate", [| one; { two with Package = ref' "one" "2" 'b' } |]
              "empty id", named ""
              "long id", named (String('a', 57))
              "reserved id", named "rbt-one"
              "leading dash", named "-one"
              "leading underscore", named "_one"
              "dot in id", named "o.ne"
              "non-ASCII id", named "on\u00e9"
              "bad version", [| { one with Package = ref' "one" "" 'a' } |]
              "bad digest", [| { one with Package = ref' "one" "1.0" 'A' } |]
              "empty label", [| { one with Label = "" } |]
              "long label", [| { one with Label = String('a', 33) } |]
              "colon in label", [| { one with Label = "a:b" } |]
              "control character", [| { one with Label = "a\n" } |]
              "narrow", [| { one with Width = 239 } |]
              "wide", [| { one with Width = 1281 } |]
              "low", [| { one with Height = 179 } |]
              "high", [| { one with Height = 801 } |] ] do
            require (SignedApps.encode apps).IsNone $"{what}: encoded"
            require (SignedApps.digest apps = "" && SignedApps.version apps = "") $"{what}: has a digest"

    // Several apps from the CLI, in the order given, next to an ordinary package.
    do
        let input = Directory.CreateDirectory(inTemp "apps-input").FullName
        let file (name: string) (bytes: byte[]) =
            let path = Path.Combine(input, name)
            createNew path bytes
            path
        let efi, ordinary = file "boot.efi" (pattern 5000 7), file "app.rbo" (appImage 4000 70)
        let zeta, alpha, notes = appImage 3000 71, appImage 2300000 72, notesImage 73
        let publishApps (name: string) (number: int64) (zetaLabel: string) (zetaFont: string) : string =
            let dir = inTemp name
            let zetaFile, alphaFile, notesFile =
                file $"zeta:{number}.rbo" zeta, file $"alpha{number}.rbo" alpha, file $"notes{number}.rbo" notes
            succeed "dotnet" [ cli; "publish-boot"; dir; packagePem; bootPem; Target; string number; efi
                               "--package-version"; "zeta:2.1-rc"
                               "--app"; $"zeta:{zetaLabel}:320:240:{zetaFont}:{zetaFile}"
                               "--notes-rbo"; notesFile
                               $"unlisted:1.0:{ordinary}"
                               "--app"; $"Alpha_2:Alpha & co:1280:800:sans+render:{alphaFile}" ] |> ignore
            dir
        let expectedApps zetaLabel zetaRender : (SignedApps.App * byte[]) list =
            let listed name version label width height mono render (bytes: byte[]) =
                let digest = Packages.singleEntrypointDigest name version "app.rbo" bytes
                let entry = entryOf { Name = name; Version = version; DigestHex = digest } label width height mono
                { entry with Render = render }, bytes
            let content (bytes: byte[]) = (Packages.sha256Hex bytes).Substring(0, 24)
            [ listed "zeta" "2.1-rc" zetaLabel 320 240 true zetaRender zeta
              listed "Alpha_2" (content alpha) "Alpha & co" 1280 800 false true alpha
              listed "pkg-notes" (content notes) "Notes" 540 380 false false notes ]
        let check what os label render =
            expectApps what os true (expectedApps label render)
            require (GenerationLoader.app os "unlisted" |> Option.isNone) $"{what}: ordinary package admitted"
            require (GenerationLoader.notes os = GenerationLoader.app os "pkg-notes") $"{what}: wrong notes"
        let store = newStore ()
        let retainDir highWater dir =
            PackageRelease.retainGeneration store Key Target highWater verifyPackage verifyBoot (fetchDir dir)
        let openApps what =
            PackageRelease.openGeneration store Key Target verifyPackage verifyBoot |> some $"{what}: open"
        require (retainDir 0L (publishApps "apps1" 1L "Zeta" "mono")) "retain first apps"
        let first = openApps "first apps"
        check "first apps" first "Zeta" false
        let catalogOf os = GenerationLoader.admittedApps os |> some "catalog" |> fst
        let before = catalogOf first
        // Another label changes only the catalog. The old lease keeps its own.
        require (retainDir 1L (publishApps "apps2" 2L "Zeta 2" "mono")) "retain second apps"
        let second = openApps "second apps"
        check "second apps" second "Zeta 2" false
        check "superseded first apps" first "Zeta" false
        require (catalogOf second <> before) "catalog ref ignores a label"
        // So does a render request, which admits nothing more.
        require (retainDir 2L (publishApps "apps3" 3L "Zeta 2" "mono+render")) "retain third apps"
        let third = openApps "third apps"
        check "third apps" third "Zeta 2" true
        require (catalogOf third <> catalogOf second) "catalog ref ignores a render request"
        for os in [ first; second; third ] do
            InstalledDeployment.closeGeneration os
            expectNoApps "closed apps" os
            for name in [ "zeta"; "Alpha_2"; "pkg-notes" ] do
                require (GenerationLoader.app os name |> Option.isNone) $"closed generation: {name} admitted"

    // Bad versions and apps are refused before anything is written.
    do
        let dir = inTemp "refused"
        let efi, notes, data = inTemp "refused.efi", inTemp "refused.rbo", inTemp "refused.bin"
        createNew efi (pattern 5000 1)
        createNew notes r1.Notes
        createNew data (pattern 900 99)
        let app (id: string) = [ "--app"; $"{id}:Label:400:300:mono:{notes}" ]
        let appWith (fields: string) = [ "--app"; $"one:{fields}:{notes}" ]
        for what, message, extra in
            [ "duplicate override", "only once for pkg-notes",
              [ "--package-version"; "pkg-notes:1"; "--package-version"; "pkg-notes:2" ]
              "no operand", "requires a NAME:VERSION", [ "--package-version" ]
              "no version", "expected NAME:VERSION", [ "--package-version"; "pkg-notes" ]
              "empty version", "invalid package", [ "--package-version"; "pkg-notes:" ]
              "slash in version", "invalid package", [ "--package-version"; "pkg-notes:1/2" ]
              "long version", "invalid package", [ "--package-version"; "pkg-notes:" + String('1', 33) ]
              "unknown package", "no option given here", [ "--package-version"; "nothing:1" ]
              "package of an absent option", "no option given here", [ "--package-version"; "rbt-gpu-worker:1" ]
              "positional package", "no option given here", [ "--package-version"; "stable:2" ]
              "override with v1", "cannot be used with", [ "--package-version"; "pkg-notes:1"; "--legacy-boot" ]
              "v1 with override", "cannot be used with", [ "--legacy-boot"; "--package-version"; "pkg-notes:1" ]
              "repeated v1", "only once", [ "--legacy-boot"; "--legacy-boot" ]
              "app with v1", "cannot be used with", app "one" @ [ "--legacy-boot" ]
              "v1 with app", "cannot be used with", "--legacy-boot" :: app "one"
              "no app operand", "requires a ID:LABEL", [ "--app" ]
              "joined app operand", "use --app", [ "--app=one" ]
              "duplicate app", "duplicate app ID", app "one" @ app "one"
              "app as Notes", "duplicate app ID", app "pkg-notes"
              "app as ordinary package", "duplicate package name", app "stable"
              "seven apps with Notes", "at most 6 apps", List.collect app [ "a"; "b"; "c"; "d"; "e"; "f" ]
              "reserved app", "reserved app ID", app "rbt-init"
              "dot in app ID", "reserved app ID", app "o.ne"
              "empty app ID", "reserved app ID", app ""
              "empty label", "invalid app label", appWith ":400:300:mono"
              "long label", "invalid app label", appWith (String('a', 33) + ":400:300:mono")
              "narrow app", "invalid app size", appWith "One:239:300:mono"
              "high app", "invalid app size", appWith "One:400:801:mono"
              "signed size", "invalid app size", appWith "One:+400:300:mono"
              "other font", "must be mono or sans", appWith "One:400:300:serif"
              "render without a font", "must be mono or sans", appWith "One:400:300:+render"
              "render as a font", "must be mono or sans", appWith "One:400:300:render"
              "repeated render", "must be mono or sans", appWith "One:400:300:mono+render+render"
              "unknown request", "must be mono or sans", appWith "One:400:300:sans+gpu"
              "render in another case", "must be mono or sans", appWith "One:400:300:sans+Render"
              "no app file", "expected ID:LABEL", [ "--app"; "one:One:400:300:mono:" ]
              "too few fields", "expected ID:LABEL", [ "--app"; $"one:400:300:mono:{notes}" ]
              "app of another format", "not a well-formed RBP1", [ "--app"; $"one:One:400:300:mono:{data}" ]
              "override of an absent app", "no option given here", app "one" @ [ "--package-version"; "two:1" ]
              "override of the catalog", "no option given here", app "one" @ [ "--package-version"; "rbt-apps:1" ]
              "spoofed catalog", "reserved for the app catalog", [ $"rbt-apps:1:{data}" ] ] do
            let code, output, error =
                execute "dotnet" ([ cli; "publish-boot"; dir; packagePem; bootPem; Target; "1"; efi
                                    "--notes-rbo"; notes; $"stable:1.0:{data}" ] @ extra)
            require (code = 1 && error.Contains(message, StringComparison.Ordinal)) $"{what}: exit {code}\n{output}{error}"
            require (not (Directory.Exists dir)) $"{what}: wrote files"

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
        expectPackage "plain" os "1" "pkg-notes" "app.rbo" plain.Notes [||] |> ignore
        expectPackage "plain" os "1" "rbt-compositor" "Composit.rbo" plain.Compositor [||] |> ignore
        expectPackage "plain" os "1" "rbt-init" "init.rbu" plain.Userspace [||] |> ignore
        expectPackage "plain" os "1" "rbt-gpu-worker" "worker.elf" plain.Worker [||] |> ignore
        expectNoCode "plain" os
        expectArt "plain" os plain // paintings and fonts need no entrypoint
        expectFonts "plain" os plain
        InstalledDeployment.closeGeneration os

    // Default and semantic versions: a package that does not change keeps its exact
    // ref across an OS update and is not fetched again; one that does change gets
    // another version.
    do
        let mib = PackageRelease.BootChunkBytes
        let s1 =
            { contents "stable1" 1L Full with
                Versions = [ "pkg-notes", "1.4.0-rc.1+b7" ]
                Efi = pattern (2 * mib + 5000) 1 } // two equal chunks and a shorter one
        let s2 =
            { contents "stable2" 2L Full with
                Versions = []
                Efi = Array.concat [ pattern mib 2; pattern mib 3; pattern 5000 4 ]
                Worker = s1.Worker
                Fonts = s1.Fonts
                Art = s1.Art |> List.map (fun (art, pixels) -> art, (if art = "solstice" then painting 29 else pixels)) }
        for release in [ s1; s2 ] do publishContents cli packagePem bootPem release
        let refsOf what (os: InstalledDeployment.OsGeneration) : (string * Packages.PackageRef) list =
            [ "worker", GenerationLoader.gpuWorker os |> Option.map fst
              "fonts", GenerationLoader.fontPackRef os
              "prism", GenerationLoader.paintingRef os "prism.rbta"
              "sumi", GenerationLoader.paintingRef os "sumi.rbta"
              "solstice", GenerationLoader.paintingRef os "solstice.rbta"
              "notes", GenerationLoader.notes os |> Option.map fst
              "compositor", GenerationLoader.compositor os |> Option.map fst
              "userspace", GenerationLoader.userspace os |> Option.map fst ]
            |> List.map (fun (name, found) -> name, some $"{what}: {name}" found)
        let store = newStore ()
        require (retain store 0L s1) "retain first stable release"
        let first = tryOpen store |> some "open first stable release"
        expectLoads "first stable" first s1
        expectArtBytes "first stable" first s1
        let before = refsOf "first stable" first
        let fetched = Collections.Generic.HashSet<string>()
        let fetch (path: string) (limit: int) =
            fetched.Add path |> ignore
            fetchFrom s2 path limit
        require (PackageRelease.retainGeneration store Key Target 1L verifyPackage verifyBoot fetch) "retain second stable release"
        let second = tryOpen store |> some "open second stable release"
        expectLoads "second stable" second s2
        expectArtBytes "second stable" second s2
        expectLoads "superseded first stable" first s1
        for (name, was), (_, now) in List.zip before (refsOf "second stable" second) do
            let isKept = List.contains name [ "worker"; "fonts"; "prism"; "sumi" ]
            require ((was = now) = isKept) $"stable {name}: wrong ref after an OS update"
            require ((was.Version = now.Version) = isKept) $"stable {name}: wrong version after an OS update"
            require (fetched.Contains("objects/" + now.DigestHex) <> isKept) $"stable {name}: wrong download"
        InstalledDeployment.closeGeneration first
        InstalledDeployment.closeGeneration second
        expectDenied "closed second stable" second

    // A v1 release from before the worker and art still loads, and gains neither
    // from its successor.
    do
        let store = newStore ()
        require (retain store 0L legacy) "retain legacy release"
        let old = tryOpen store |> some "open legacy release"
        expectLoads "legacy" old legacy
        require (retain store 1L r2) "replace legacy release"
        expectLoads "superseded legacy" old legacy
        selected "after legacy" store r2
        InstalledDeployment.closeGeneration old

    let retainParts store isIndexed highWater number parts =
        PackageRelease.retainGeneration store Key Target highWater verifyPackage verifyBoot
            (assemble packagePem bootPem isIndexed number parts)
    let stable = part "stable" "1.0" [ "stable.bin", pattern 900 99 ]
    /// Install `parts` as generation 1 of a new store, and check it.
    let withEnvelope (isIndexed: bool) what (parts: Part list) (check: InstalledDeployment.OsGeneration -> unit) =
        let store = newStore ()
        require (retainParts store isIndexed 0L 1L (stable :: parts)) $"{what}: retain"
        let os = tryOpen store |> some $"{what}: open"
        require (PackageRelease.indexedGeneration os = isIndexed) $"{what}: wrong envelope version"
        check os
        InstalledDeployment.closeGeneration os
    let withParts what parts check = withEnvelope false what parts check
    let envelopes = [ "v1", false; "v2", true ]

    // A successor without a worker or art does not fall back to the old ones.
    do
        let store = newStore ()
        require (retain store 0L r1) "retain before bare release"
        require (retainParts store true 1L 3L [ stable ]) "retain bare release"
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
          "other path", { worker with Files = [ "Worker.elf", image ]; Runs = [ "Worker.elf" ] }
          "no entrypoint", { worker with Runs = [] }
          "dependency", { worker with Needs = [ "stable" ] }
          "second asset", { worker with Files = [ "worker.elf", image; "extra", [| 1uy |] ] }
          "oversized", workerOf (workerImage (8 * 1024 * 1024 + 1) 8)
          "compositor image", workerOf (compositorImage 4000 9)
          "userspace image", workerOf (userspaceImage 9)
          "truncated header", workerOf (Array.sub image 0 63)
          "truncated segment", workerOf (Array.sub image 0 5999) ] do
        for version, isIndexed in envelopes do
            let what = $"{version} worker, {what}"
            withEnvelope isIndexed what [ wrong ] (expectNoCode what)

    // Only v2 admits a version other than the generation number.
    let fonts = part "rbt-fonts" "1" [ "fonts.rbtf", fontPack 12 5 ]
    let otherVersions =
        [ { worker with PartVersion = "2" }
          { part "pkg-notes" "1.2.0-beta+7" [ "app.rbo", notesImage 9 ] with Runs = [ "app.rbo" ] }
          { part "rbt-compositor" "01" [ "Composit.rbo", compositorImage 4000 9 ] with Runs = [ "Composit.rbo" ] }
          { part "rbt-init" "1.0" [ "init.rbu", userspaceImage 9 ] with Runs = [ "init.rbu" ] }
          { fonts with PartVersion = String('f', 32) } ]
    withEnvelope false "v1, other versions" otherVersions (expectDenied "v1, other versions")
    withEnvelope true "v2, other versions" (withCatalog [ "pkg-notes" ] otherVersions) (fun os ->
        let refs =
            [ GenerationLoader.gpuWorker os |> Option.map fst
              GenerationLoader.notes os |> Option.map fst
              GenerationLoader.compositor os |> Option.map fst
              GenerationLoader.userspace os |> Option.map fst
              GenerationLoader.fontPackRef os ]
        for p, found in List.zip otherVersions refs do
            let pkg = found |> some $"v2: load {p.Package} {p.PartVersion}"
            require (pkg.Name = p.Package && pkg.Version = p.PartVersion) $"v2: wrong ref of {p.Package}")

    // Correctly signed apps. Only a valid catalog authorizes them in v2, and only
    // pkg-notes with the generation's number is one in v1.
    let bundle name version seed = { part name version [ "app.rbo", appImage 2000 seed ] with Runs = [ "app.rbo" ] }
    let one, two, notes = bundle "one" "3.0" 21, bundle "two" "0.1" 22, bundle "pkg-notes" "1" 23
    let appParts = [ stable; one; two; notes ]
    let builtApps = buildParts appParts
    let refOf name = fst builtApps.[name]
    // Requests rendering, so that the invalid and v1 catalogs below do too.
    let listedOne = { entryOf (refOf "one") "One" 400 300 true with Render = true }
    let listedTwo = entryOf (refOf "two") "Two" 640 480 false
    let bytesOf (p: Part) = snd p.Files.Head
    /// withEnvelope adds stable itself.
    let withApps isIndexed what (catalog: Part list) check =
        withEnvelope isIndexed what ([ one; two; notes ] @ catalog) check
    let goodCatalog = catalogPart [ listedTwo; listedOne ]
    withApps true "partial catalog" [ goodCatalog ] (fun os ->
        expectApps "partial catalog" os true [ listedTwo, bytesOf two; listedOne, bytesOf one ]
        require (GenerationLoader.app os "pkg-notes" |> Option.isNone) "unlisted executable Notes admitted"
        require (GenerationLoader.notes os |> Option.isNone) "unlisted executable Notes loaded")
    withApps true "no catalog" [] (fun os ->
        expectNoApps "no catalog" os
        require (GenerationLoader.app os "one" |> Option.isNone) "app admitted without a catalog")
    withApps false "v1 with a catalog" [ goodCatalog ] (fun os ->
        expectApps "v1 with a catalog" os false [ entryOf (refOf "pkg-notes") "Notes" 540 380 false, bytesOf notes ]
        for name in [ "one"; "two" ] do
            require (GenerationLoader.app os name |> Option.isNone) $"v1: {name} admitted")

    let goodBytes = bytesOf goodCatalog
    /// The encoding of one app, without the header.
    let encodedEntry app = SignedApps.encode [| app |] |> some "encode entry" |> Array.skip 5
    let entryOne = encodedEntry listedOne
    let rawEntries (count: byte) (entries: byte[] list) = Array.concat ([ "RBA1"B; [| count |] ] @ entries) |> rawCatalog
    /// A catalog of `one` alone with one field of its entry overwritten.
    let patched at width value =
        let entry = Array.copy entryOne
        put entry at width value
        rawEntries 1uy [ entry ]
    let fromEnd count = entryOne.Length - count // width, height and flags take 5 bytes
    for what, wrong in
        [ "duplicate ids", rawEntries 2uy [ entryOne; entryOne ]
          "no apps", rawEntries 0uy [ entryOne ]
          "too many counted", rawEntries 2uy [ entryOne ]
          "too few counted", rawEntries 1uy [ entryOne; encodedEntry listedTwo ]
          "bad magic", rawCatalog (Array.append "RBA2"B (Array.skip 4 goodBytes))
          "truncated", rawCatalog (Array.sub goodBytes 0 (goodBytes.Length - 1))
          "trailing byte", rawCatalog (Array.append goodBytes [| 0uy |])
          "bad id", patched 1 1 (int64 '-')
          "narrow", patched (fromEnd 5) 2 239L
          "high", patched (fromEnd 3) 2 801L
          "unknown flag", patched (fromEnd 1) 1 4L
          "unknown flag beside known ones", patched (fromEnd 1) 1 7L
          "colon in label", patched (fromEnd 6) 1 (int64 ':')
          "other version", { goodCatalog with PartVersion = "1" }
          "entrypoint", { goodCatalog with Runs = [ "apps.bin" ] }
          "dependency", { goodCatalog with Needs = [ "stable" ] }
          "second asset", { goodCatalog with Files = [ "apps.bin", goodBytes; "extra", [| 1uy |] ] }
          "other path", { goodCatalog with Files = [ "Apps.bin", goodBytes ] }
          "other package", { goodCatalog with Package = "rbt-app" }
          "stale version", catalogPart [ listedOne; { listedTwo with Package = { refOf "two" with Version = "0.2" } } ]
          "stale digest", catalogPart [ listedOne; { listedTwo with Package = { refOf "two" with DigestHex = (refOf "one").DigestHex } } ]
          "missing package", catalogPart [ listedOne; { listedTwo with Package = { refOf "two" with Name = "three" } } ] ] do
        let what = $"catalog, {what}"
        withApps true what [ wrong ] (fun os ->
            expectNoApps what os
            for name in [ "one"; "two"; "pkg-notes" ] do
                require (GenerationLoader.app os name |> Option.isNone) $"{what}: {name} admitted")

    // Listed by exact ref, but not an app package. The others still load, but no
    // list of admitted apps matches the catalog.
    for what, wrong in
        [ "ordinary", { two with Runs = [] }
          "dependency", { two with Needs = [ "stable" ] }
          "second asset", { two with Files = two.Files @ [ "extra", [| 1uy |] ] }
          "other path", { two with Files = [ "App.rbo", bytesOf two ]; Runs = [ "App.rbo" ] }
          "compositor image", { two with Files = [ "app.rbo", compositorImage 4000 9 ] }
          "truncated", { two with Files = [ "app.rbo", Array.sub (bytesOf two) 0 2000 ] }
          "oversized", { two with Files = [ "app.rbo", appImage (8 * 1024 * 1024 - 1015) 9 ] } ] do
        let what = $"listed app, {what}"
        let parts = withCatalog [ "one"; "two" ] [ stable; one; wrong ] |> List.filter (fun p -> p.Package <> "stable")
        withEnvelope true what parts (fun os ->
            require (GenerationLoader.app os "two" |> Option.isNone) $"{what}: admitted"
            require (GenerationLoader.app os "one" |> Option.isSome) $"{what}: other app denied"
            require (GenerationLoader.admittedApps os |> Option.isNone) $"{what}: list admitted")
    do
        // Only metadata counts: the listed package has no entrypoint, so it cannot load.
        let data = { two with Runs = [] }
        let entry = { entryOf (fst (buildParts [ data ]).["two"]) "Two" 640 480 false with Render = true }
        withEnvelope true "render request of a data package" [ data; catalogPart [ entry ] ] (fun os ->
            require (GenerationLoader.admittedApps os).IsNone "data package admitted as an app"
            require (GenerationLoader.requestsRender os) "render request depends on the bundle")
    do
        let largest = { two with Files = [ "app.rbo", appImage (8 * 1024 * 1024 - 1016) 9 ] }
        withEnvelope true "largest app" (withCatalog [ "two" ] [ largest ]) (fun os ->
            let _, loaded = GenerationLoader.app os "two" |> some "largest app"
            require (loaded = bytesOf largest) "largest app: wrong bytes")

    // Correctly signed, but not exactly the font pack.
    for version, isIndexed in envelopes do
        withEnvelope isIndexed $"{version} fonts" [ fonts ] (fun os ->
            require (GenerationLoader.fontPackRef os |> Option.isSome) $"{version}: smallest font pack denied")
        for what, wrong in
            [ "other package", { fonts with Package = "rbt-font" }
              "other path", { fonts with Files = [ "Fonts.rbtf", fontPack 12 5 ] }
              "entrypoint", { fonts with Runs = [ "fonts.rbtf" ] }
              "dependency", { fonts with Needs = [ "stable" ] }
              "second asset", { fonts with Files = [ "fonts.rbtf", fontPack 12 5; "extra", [| 1uy |] ] }
              "too small", { fonts with Files = [ "fonts.rbtf", Array.sub (fontPack 12 5) 0 36 ] }
              "oversized", { fonts with Files = [ "fonts.rbtf", fontPack (1572864 - 24) 5 ] } ] do
            let what = $"{version} fonts, {what}"
            withEnvelope isIndexed what [ wrong ] (expectDenied what)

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
    let revised = [ { art "prism" with PartVersion = "2" } ]
    withEnvelope false "v1 art, other version" revised (expectNoArt "v1 art, other version")
    withEnvelope true "v2 art, other version" revised (fun os ->
        let pkg = paintingRef "v2 art, other version" os "prism.rbta" |> some "v2 art, other version"
        require (pkg.Version = "2") "v2 art: wrong version")
    for what, wrong in
        [ "entrypoint and dependency",
          [ { art "sumi" with Runs = [ "sumi.rbta" ] }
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
        for version, isIndexed in envelopes do
            let what = $"{version} art, {what}"
            withEnvelope isIndexed what wrong (expectNoArt what)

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
    printfn "Generation loader: entrypoints, apps, worker, art, fonts, versions, keys, replay, replacement, close and provenance passed"

try run ()
finally Directory.Delete(temp, true)
