module PackageReleaseCli

// Host CLI for signed package releases. Formats, hashing and storage belong to
// Packages and PackageRelease; this file supplies files, HTTP and OpenSSL.

open System
open System.Buffers.Binary
open System.Diagnostics
open System.Globalization
open System.IO
open System.Net.Http
open System.Security.Cryptography
open System.Threading

let private usage = """Usage:
  package-release publish DIR PRIVATE.pem TARGET GENERATION NAME:VERSION:FILE [NAME:VERSION:FILE ...]
  package-release publish-boot DIR PACKAGE_PRIVATE.pem BOOT_PRIVATE.pem desktop-dev GENERATION EFI [--legacy-boot] [--package-version NAME:VERSION ...] [--app ID:LABEL:WIDTH:HEIGHT:mono|sans[+render]:FILE ...] [--notes-rbo FILE] [--compositor FILE] [--gpu-worker FILE] [--userspace FILE] [--desktop-art DIR] [--desktop-fonts FILE] [NAME:VERSION:FILE ...]
  package-release pull IMAGE PUBLIC.pem TARGET BASE_URL
  package-release status IMAGE TARGET
  package-release rollback IMAGE TARGET

publish       Package each FILE and write a signed release to DIR.
publish-boot  Also publish EFI (at most 256 MiB), bound to the release by a
              second signature. The two keys must be different. At least one
              package is required. The boot envelope is version 2, which also
              signs an index of the EFI's 1 MiB chunks. The options may be given
              anywhere after EFI. A package made by one of them has as its version
              the first 24 hex digits of its file's SHA-256, so it stays the same
              package in every release until the file changes.
  --package-version NAME:VERSION
              Give package NAME, which another option makes, this version
              instead. Accepted once for each such package. The version of a
              NAME:VERSION:FILE package is always the one in its argument.
  --legacy-boot
              Write a version 1 boot envelope, without an index, and give every
              package made by an option the version GENERATION, for systems that
              accept nothing else. Not allowed with --package-version or --app.
  --app ID:LABEL:WIDTH:HEIGHT:mono|sans[+render]:FILE
              Authorize FILE, an RBP1 app bundle of at most 8 MiB, as executable:
              package it as ID, with the single asset and entrypoint app.rbo, and
              list it in the signed app catalog, the package rbt-apps. FILE is
              everything after the fifth colon. ID is 1 to 56 letters, digits, '-'
              and '_', starting with a letter or digit and not with rbt-. LABEL is
              1 to 32 printable ASCII characters. WIDTH is 240 to 1280 and HEIGHT
              180 to 800. +render after the font signs a request for GPU
              rendering, which by itself grants nothing. May be repeated; the
              catalog keeps the order given and holds at most 6 apps.
  --notes-rbo FILE
              Likewise authorize FILE, of at most 2 MiB, as pkg-notes, listed last
              in the catalog as Notes:540:380:sans. With --legacy-boot there is no
              catalog.
  --compositor FILE
              Likewise authorize FILE, an RMC1 compositor image, as
              rbt-compositor, with the single asset and entrypoint
              Composit.rbo.
  --gpu-worker FILE
              Likewise authorize FILE, a static x86-64 ELF64 executable, as
              rbt-gpu-worker, with the single asset and entrypoint worker.elf.
  --userspace FILE
              Likewise authorize FILE, an RBU1 userspace image, as rbt-init,
              with the single asset and entrypoint init.rbu.
              Both signatures cover the exact bytes given to these options, so
              give them only code you trust to run. Each but --app is accepted
              once.
              NAME:VERSION:FILE packages are never executable, whatever their
              name or contents.
  --desktop-art DIR
              Package prism.rbta, sumi.rbta and solstice.rbta from DIR as
              rbt-art-prism, rbt-art-sumi and rbt-art-solstice, none of them
              executable. All three are required, each 1280x800 opaque BGRA
              pixels (4096000 bytes). Other files in DIR are ignored. Accepted
              once.
  --desktop-fonts FILE
              Package FILE, an RBTF version 1 font pack of at most 1.5 MiB from
              scripts/mk_font_pack.py --desktop, as rbt-fonts, with the single
              asset fonts.rbtf. It is not executable. Accepted once.
pull          Verify and activate a release; creates a 512 MiB sparse IMAGE if absent.
status        Print the generation high-water mark and active packages.
rollback      Reactivate the previous release locally.

GENERATION is a positive integer that must increase with every release.
Keys are Ed25519 PEM files. Requires OpenSSL 3 on PATH:
  openssl genpkey -algorithm ed25519 -out PRIVATE.pem
  openssl pkey -in PRIVATE.pem -pubout -out PUBLIC.pem"""

let private expect (action: string) (result: Packages.PackageResult<'T>) : 'T =
    match result with
    | Packages.Ok value -> value
    | Packages.Err e -> failwithf "%s: %A" action e

/// Read a whole stream, or None if it exceeds `maxBytes`. A known length is
/// checked before reading and filled into one exact array.
let private readBounded (stream: Stream) (length: int64 option) (maxBytes: int) (token: CancellationToken) : byte[] option =
    match length with
    | Some n when n > int64 maxBytes -> None
    | Some n ->
        let bytes = Array.zeroCreate<byte> (int n)
        stream.ReadExactlyAsync(bytes, 0, bytes.Length, token).AsTask().GetAwaiter().GetResult()
        Some bytes
    | None ->
        use received = new MemoryStream()
        let chunk = Array.zeroCreate<byte> 65536
        let read () = stream.ReadAsync(chunk, 0, chunk.Length, token).GetAwaiter().GetResult()
        let mutable fits = true
        let mutable count = read ()
        while fits && count > 0 do
            if received.Length + int64 count > int64 maxBytes then fits <- false
            else
                received.Write(chunk, 0, count)
                count <- read ()
        if fits then Some(received.ToArray()) else None

// ---- OpenSSL ----------------------------------------------------------------

/// Run an action with a private (0700) temporary directory.
let private withTempDir (action: string -> 'T) : 'T =
    let temp = Directory.CreateTempSubdirectory "package-release-"
    try action temp.FullName
    finally temp.Delete true

/// Returns the exit code and stderr.
let private openssl (args: string list) : int * string =
    let info =
        ProcessStartInfo(
            "openssl",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true)
    for arg in args do info.ArgumentList.Add arg
    use child = Process.Start info
    let stdout = child.StandardOutput.ReadToEndAsync()
    let stderr = child.StandardError.ReadToEnd()
    child.WaitForExit()
    stdout.Wait()
    child.ExitCode, stderr.Trim()

// SubjectPublicKeyInfo header for Ed25519 (RFC 8410), followed by the 32-byte key.
let private ed25519Prefix = Convert.FromHexString "302a300506032b6570032100"

/// Write the key's public half to DIR as DER, rejecting anything but Ed25519.
let private exportPublicKey (dir: string) (isPublic: bool) (pem: string) : string =
    if not (File.Exists pem) then failwithf "key file not found: %s" pem
    let der = Path.Combine(dir, "public.der")
    let input = [ "pkey"; "-inform"; "PEM"; "-in"; Path.GetFullPath pem ]
    let kind = if isPublic then [ "-pubin" ] else []
    let code, error = openssl (input @ kind @ [ "-pubout"; "-outform"; "DER"; "-out"; der ])
    if code <> 0 then failwithf "cannot read key %s: %s" pem error
    let bytes = File.ReadAllBytes der
    if bytes.Length <> ed25519Prefix.Length + 32
       || Array.take ed25519Prefix.Length bytes <> ed25519Prefix then
        failwithf "not an Ed25519 key: %s" pem
    der

let private verify (dir: string) (publicDer: string) (message: byte[]) (signature: byte[]) : bool =
    let messagePath = Path.Combine(dir, "message")
    let signaturePath = Path.Combine(dir, "signature")
    File.WriteAllBytes(messagePath, message)
    File.WriteAllBytes(signaturePath, signature)
    let code, _ =
        openssl [ "pkeyutl"; "-verify"; "-rawin"; "-pubin"; "-keyform"; "DER"; "-inkey"; publicDer
                  "-in"; messagePath; "-sigfile"; signaturePath ]
    signature.Length = 64 && code = 0

let private sign (privatePem: string) (message: byte[]) : byte[] =
    withTempDir (fun dir ->
        let publicDer = exportPublicKey dir false privatePem
        let messagePath = Path.Combine(dir, "to-sign")
        let signaturePath = Path.Combine(dir, "signed")
        File.WriteAllBytes(messagePath, message)
        let code, error =
            openssl [ "pkeyutl"; "-sign"; "-rawin"; "-keyform"; "PEM"; "-inkey"; Path.GetFullPath privatePem
                      "-in"; messagePath; "-out"; signaturePath ]
        if code <> 0 then failwithf "signing failed: %s" error
        let signature = File.ReadAllBytes signaturePath
        if not (verify dir publicDer message signature) then failwith "new signature does not verify"
        signature)

// ---- Publish ----------------------------------------------------------------

type private Artifact =
    { Name: string
      Version: string
      FilePath: string
      FileName: string
      /// Contents that were already read and checked. None to read FilePath.
      Checked: byte[] option
      /// Whether FileName is the package's entrypoint. Only for an explicitly
      /// authorized image.
      Executable: bool
      /// Largest encoded object to publish.
      MaxObjectBytes: int }

let private parseArtifact (maxObjectBytes: int) (spec: string) : Artifact =
    match spec.Split(':', 3) with
    | [| name; version; path |] when path <> "" ->
        { Name = name
          Version = version
          FilePath = path
          FileName = Path.GetFileName path
          Checked = None
          Executable = false
          MaxObjectBytes = maxObjectBytes }
    | _ -> failwithf "expected NAME:VERSION:FILE, got %s" spec

// Mirrors the private object limit in PackageRelease.
let private MaxObjectBytes = 64 * 1024 * 1024

/// Read a build artifact, checking its raw length first.
let private readArtifact (maxBytes: int) (name: string) (path: string) : byte[] =
    use file = File.OpenRead path
    // Pipes cannot seek; devices and other special files report zero length.
    if not file.CanSeek || file.Length = 0L then
        failwithf "package %s: not a non-empty regular file: %s" name path
    match readBounded file (Some file.Length) maxBytes CancellationToken.None with
    | Some data -> data
    | None -> failwithf "package %s: file exceeds %d bytes: %s" name maxBytes path

/// Write durably beside the destination, then rename into place.
let private writeAtomic (path: string) (bytes: byte[]) (overwrite: bool) =
    let temp = $"{path}.{Guid.NewGuid():N}.tmp"
    try
        do
            use file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write)
            file.Write(bytes, 0, bytes.Length)
            file.Flush true
        File.Move(temp, path, overwrite)
    finally
        File.Delete temp

let private publishObject (path: string) (blob: byte[]) =
    let written =
        if File.Exists path then false
        else
            try
                writeAtomic path blob false
                true
            with :? IOException when File.Exists path -> false // another publisher won
    if not written && File.ReadAllBytes path <> blob then failwithf "existing object differs: %s" path

/// Enough RAM blocks for one blob plus pool tables, catalog and indexes.
let private scratchBlocks (dataLength: int) : int =
    let blob = dataLength / BlockLease.BlockSize + 2
    blob + blob / 256 + 65

/// Encode one artifact through its own scratch store.
let private packArtifact (a: Artifact) : Packages.PackageRef * byte[] =
    let data =
        match a.Checked with
        | Some data -> data
        | None -> readArtifact MaxObjectBytes a.Name a.FilePath
    let entrypoints = if a.Executable then [| a.FileName |] else [||]
    let backend = BlockLease.createRamBackend (scratchBlocks data.Length)
    let store = Packages.createStore backend 1 |> expect "create scratch store"
    let staging =
        Packages.beginStage store a.Name a.Version Packages.UntrustedArtifact [||] entrypoints
        |> expect $"stage {a.Name}"
    Packages.addAsset staging a.FileName data |> expect $"add {a.FileName}"
    let pkg = Packages.commitStage staging |> expect $"commit {a.Name}"
    pkg, (Packages.exportBlob store pkg |> expect $"export {a.Name}")

/// Publish one artifact's object, keeping only its ref and encoded length.
let private publishArtifact (objects: string) (a: Artifact) : Packages.PackageRef * int =
    let pkg, blob = packArtifact a
    if blob.Length > a.MaxObjectBytes then
        failwithf "package %s: encoded object exceeds %d bytes" a.Name a.MaxObjectBytes
    publishObject (Path.Combine(objects, pkg.DigestHex)) blob
    pkg, blob.Length

type private SignedRelease = { Generation: int64; Packages: int; Manifest: byte[]; Signature: byte[] }

let private parseGeneration (text: string) : int64 =
    match Int64.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture) with
    | true, value when value > 0L -> value
    | _ -> failwith "GENERATION must be a positive integer"

/// Publish the package objects and sign their manifest without writing it. Once the
/// artifacts are published, `catalogOf` may make one more from their refs.
let private prepareRelease
    (dir: string) (privatePem: string) (target: string) (generation: int64)
    (artifacts: Artifact list) (catalogOf: Packages.PackageRef[] -> Artifact option) : SignedRelease =
    let artifacts =
        artifacts
        |> List.toArray
        |> Array.sortWith (fun a b -> String.CompareOrdinal(a.Name, b.Name))
    for a, b in Array.pairwise artifacts do
        if a.Name = b.Name then failwithf "duplicate package name: %s" a.Name

    // A later failure leaves only unreachable immutable objects: the manifest
    // is written last.
    let objects = Path.Combine(dir, "objects")
    Directory.CreateDirectory objects |> ignore
    let published = artifacts |> Array.map (publishArtifact objects)
    let catalog = published |> Array.map fst |> catalogOf |> Option.map (publishArtifact objects)
    let refs, lengths =
        Array.append published (Option.toArray catalog)
        |> Array.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a.Name, b.Name))
        |> Array.unzip
    let manifest =
        match PackageRelease.encode target generation refs lengths with
        | Some bytes -> bytes
        | None -> failwith "release rejected: invalid TARGET, or a package exceeds the release limits"
    { Generation = generation
      Packages = refs.Length
      Manifest = manifest
      Signature = sign privatePem manifest }

let private writeRelease (dir: string) (release: SignedRelease) =
    writeAtomic (Path.Combine(dir, "manifest.sig")) release.Signature true
    writeAtomic (Path.Combine(dir, "manifest")) release.Manifest true

let private publish (dir: string) (privatePem: string) (target: string) (generationText: string) (specs: string list) =
    let generation = parseGeneration generationText
    let release = prepareRelease dir privatePem target generation (List.map (parseArtifact MaxObjectBytes) specs) (fun _ -> None)
    writeRelease dir release
    printfn "published generation=%d packages=%d" release.Generation release.Packages

// ---- Publish boot -----------------------------------------------------------

let private BootTarget = "desktop-dev"

// Mirrors the private guest bound in PackageRelease.
let private MaxBootPackages = 128

// Raw and encoded limit of every boot package but an --app, an authorized
// compositor or GPU worker, and the desktop art.
let private MaxBootObjectBytes = 2 * 1024 * 1024

// Mirrors the raw limit in GenerationLoader. The encoded limit is the guest's
// own, PackageRelease.MaxBootObjectBytes.
let private MaxCompositorBytes = 8 * 1024 * 1024

// Raw limit; the encoded one is again PackageRelease.MaxBootObjectBytes.
let private MaxGpuWorkerBytes = 8 * 1024 * 1024

/// The outer checks of PkgAppHost.plan (RBP1) and CompositImage.plan (RMC1): the
/// magic, then three positive segment lengths that exactly cover the rest of the file.
let private isSegmented (magic: int) (bytes: byte[]) : bool =
    let word = Rbo.wordAt bytes
    bytes.Length >= 16
    && word 0 = magic
    && word 4 > 0 && word 8 > 0 && word 12 > 0
    && int64 (word 4) + int64 (word 8) + int64 (word 12) = int64 bytes.Length - 16L

/// The RBU1 checks of GenerationLoader: the magic, version 1, a positive code
/// length that exactly covers the rest of the file, and an entry offset in it.
let private isUserspaceImage (bytes: byte[]) : bool =
    let word = Rbo.wordAt bytes
    bytes.Length > 16
    && word 0 = 0x31554252 // "RBU1"
    && word 4 = 1
    && word 8 = bytes.Length - 16
    && word 12 >= 0 && word 12 < word 8

/// A static ELF64 little-endian x86-64 ET_EXEC. As in RbtPkg.ElfAudit, but for
/// every program header: file ranges are in bounds and none is both writable and
/// executable. PT_DYNAMIC and PT_INTERP are refused, and the entry must be in the
/// file-backed part of an executable PT_LOAD.
let private isStaticElf (bytes: byte[]) : bool =
    let u16 (at: int) = BinaryPrimitives.ReadUInt16LittleEndian(ReadOnlySpan<byte>(bytes, at, 2))
    let u32 (at: int) = BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan<byte>(bytes, at, 4))
    let u64 (at: int) = BinaryPrimitives.ReadUInt64LittleEndian(ReadOnlySpan<byte>(bytes, at, 8))
    let inFile (offset: uint64) (size: uint64) =
        let length = uint64 bytes.Length
        offset <= length && size <= length - offset
    let isHeaderValid =
        bytes.Length >= 64
        && u32 0 = 0x464C457Fu // 7F "ELF"
        && bytes.[4] = 2uy && bytes.[5] = 1uy && bytes.[6] = 1uy // 64-bit, little-endian, version 1
        && u16 16 = 2us && u16 18 = 62us && u32 20 = 1u // ET_EXEC, EM_X86_64, version 1
        && u16 54 = 56us && u16 56 >= 1us && u16 56 <= 128us
        && u64 32 >= 64UL && inFile (u64 32) (uint64 (u16 56) * 56UL)
    if not isHeaderValid then false
    else
        let entry = u64 24
        let headers = List.init (int (u16 56)) (fun i -> int (u64 32) + i * 56)
        let isLoad (at: int) = (u32 at = 1u)
        let isAllowed (at: int) =
            let address, fileSize, memorySize = u64 (at + 16), u64 (at + 32), u64 (at + 40)
            u32 at <> 2u && u32 at <> 3u // PT_DYNAMIC, PT_INTERP
            && (u32 (at + 4) &&& 3u) <> 3u // PF_W and PF_X
            && inFile (u64 (at + 8)) fileSize
            && (not (isLoad at) || (fileSize <= memorySize && memorySize <= UInt64.MaxValue - address))
        let holdsEntry (at: int) =
            let address = u64 (at + 16)
            isLoad at && (u32 (at + 4) &&& 1u) <> 0u
            && entry >= address && entry - address < u64 (at + 32)
        List.forall isAllowed headers && List.exists holdsEntry headers

/// An option that authorizes its FILE to run, as the one asset and entrypoint
/// of a reserved package.
type private ExecutableKind =
    { Flag: string
      Package: string
      Entrypoint: string
      Format: string
      MaxFileBytes: int
      MaxObjectBytes: int
      IsValid: byte[] -> bool }

let private NotesFlag = "--notes-rbo"

/// The only ways to publish an executable package, apart from --app.
let private executableKinds : ExecutableKind list =
    [ { Flag = NotesFlag
        Package = "pkg-notes"
        Entrypoint = "app.rbo"
        Format = "RBP1 bundle"
        MaxFileBytes = MaxBootObjectBytes
        MaxObjectBytes = MaxBootObjectBytes
        IsValid = isSegmented 0x31504252 } // "RBP1"
      { Flag = "--compositor"
        Package = "rbt-compositor"
        Entrypoint = "Composit.rbo"
        Format = "RMC1 image"
        MaxFileBytes = MaxCompositorBytes
        MaxObjectBytes = PackageRelease.MaxBootObjectBytes
        IsValid = isSegmented 0x31434D52 } // "RMC1"
      { Flag = "--gpu-worker"
        Package = "rbt-gpu-worker"
        Entrypoint = "worker.elf"
        Format = "ELF64 static x86-64 executable"
        MaxFileBytes = MaxGpuWorkerBytes
        MaxObjectBytes = PackageRelease.MaxBootObjectBytes
        IsValid = isStaticElf }
      { Flag = "--userspace"
        Package = "rbt-init"
        Entrypoint = "init.rbu"
        Format = "RBU1 image"
        MaxFileBytes = MaxBootObjectBytes
        MaxObjectBytes = MaxBootObjectBytes
        IsValid = isUserspaceImage } ]

let private AppFlag = "--app"

/// An app to authorize and list in the catalog.
type private AppSpec =
    { Id: string
      Label: string
      Width: int
      Height: int
      Mono: bool
      /// A signed request for GPU rendering, not a grant.
      Render: bool
      Path: string }

let private appKind (id: string) : ExecutableKind =
    { Flag = AppFlag
      Package = id
      Entrypoint = SignedApps.appAsset
      Format = "RBP1 bundle"
      MaxFileBytes = SignedApps.maxAppBytes
      MaxObjectBytes = PackageRelease.MaxBootObjectBytes
      IsValid = isSegmented 0x31504252 } // "RBP1"

/// The catalog entry of --notes-rbo, whose file executableKinds handles.
let private notesSpec (path: string) : AppSpec =
    { Id = "pkg-notes"; Label = "Notes"; Width = 540; Height = 380; Mono = false; Render = false; Path = path }

let private AppOperand = "ID:LABEL:WIDTH:HEIGHT:mono|sans[+render]:FILE"

let private parseApp (text: string) : AppSpec =
    match text.Split(':', 6) with
    | [| id; label; widthText; heightText; font; path |] when path <> "" ->
        let pixels (value: string) : int =
            match Int32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, count -> count
            | _ -> failwithf "invalid app size: %s" text
        let width, height = pixels widthText, pixels heightText
        if not (SignedApps.isValidId id) then failwithf "invalid or reserved app ID: %s" text
        if not (SignedApps.isValidLabel label) then failwithf "invalid app label: %s" text
        if not (SignedApps.isValidSize width height) then failwithf "invalid app size: %s" text
        let mono, render =
            match font with
            | "sans" -> false, false
            | "mono" -> true, false
            | "sans+render" -> false, true
            | "mono+render" -> true, true
            | _ -> failwithf "app font must be mono or sans, optionally with +render: %s" text
        { Id = id; Label = label; Width = width; Height = height; Mono = mono; Render = render; Path = path }
    | _ -> failwithf "expected %s, got %s" AppOperand text

/// The catalog package that lists `apps` in order, given the refs of all other
/// packages of the release. None without apps.
let private catalogArtifact (apps: AppSpec list) (refs: Packages.PackageRef[]) : Artifact option =
    let entry (spec: AppSpec) : SignedApps.App =
        { Package = refs |> Array.find (fun package -> package.Name = spec.Id)
          Label = spec.Label
          Width = spec.Width
          Height = spec.Height
          Mono = spec.Mono
          Render = spec.Render }
    if apps.IsEmpty then None
    else
        let entries = apps |> List.map entry |> List.toArray
        match SignedApps.encode entries with
        | None -> failwith "app catalog rejected"
        | Some data ->
            let catalog : Artifact =
                { Name = SignedApps.packageName
                  Version = SignedApps.version entries
                  FilePath = SignedApps.assetName
                  FileName = SignedApps.assetName
                  Checked = Some data
                  Executable = false
                  MaxObjectBytes = MaxBootObjectBytes }
            Some catalog

let private DesktopArtFlag = "--desktop-art"

/// The packages of --desktop-art and their single assets.
let private desktopArt : (string * string) list =
    [ ("rbt-art-prism", "prism.rbta")
      ("rbt-art-sumi", "sumi.rbta")
      ("rbt-art-solstice", "solstice.rbta") ]

let private DesktopArtBytes = 1280 * 800 * 4

// Encoded limit: the pixels plus packaging.
let private MaxDesktopArtObjectBytes = 4 * 1024 * 1024

let private DesktopFontsFlag = "--desktop-fonts"

// Mirrors the raw limit in GenerationLoader. The encoded one is MaxBootObjectBytes.
let private MaxDesktopFontsBytes = 3 * 512 * 1024

/// An RBTF version 1 pack, as Fonts.openCatalog reads it, but also exactly as long
/// as its faces, each a TrueType or PCF file, and without two faces of the same
/// family, weight and slant, of which a guest would never select the second.
let private isFontPack (bytes: byte[]) : bool =
    let u16 (at: int) = int (BinaryPrimitives.ReadUInt16LittleEndian(ReadOnlySpan<byte>(bytes, at, 2)))
    let u32 (at: int) = BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan<byte>(bytes, at, 4))
    let isFontMagic (at: int) =
        match u32 at with
        | 0x00000100u // TrueType, big-endian 0x00010000
        | 0x65757274u // "true"
        | 0x70636601u -> true // PCF
        | _ -> false
    let lower (b: byte) = if b >= 65uy && b <= 90uy then b + 32uy else b
    let rec faces (left: int) (at: int) (seen: Set<string>) =
        if left = 0 then at = bytes.Length
        elif bytes.Length - at < 12 then false
        else
            let generic, italic, weight = bytes.[at], bytes.[at + 1], u16 (at + 2)
            let familyLength, dataLength = u16 (at + 4), u32 (at + 8)
            let family = at + 12
            if generic > 3uy || italic > 1uy || weight < 1 || weight > 1000 || u16 (at + 6) <> 0
               || familyLength < 1 || familyLength > 256 || familyLength > bytes.Length - family then false
            else
                let data = family + familyLength
                if dataLength < 12u || dataLength > 2097152u || int dataLength > bytes.Length - data
                   || not (isFontMagic data) then false
                else
                    let name : byte[] = Array.sub bytes family familyLength |> Array.map lower
                    let key = $"{Convert.ToHexString name}:{weight}:{italic}"
                    not (seen.Contains key) && faces (left - 1) (data + int dataLength) (seen.Add key)
    bytes.Length >= 12
    && u32 0 = 0x46544252u // "RBTF"
    && u32 4 = 1u
    && u32 8 >= 1u && u32 8 <= 64u
    && faces (int (u32 8)) 12 Set.empty

let private FontsPackage = "rbt-fonts"

let private LegacyBootFlag = "--legacy-boot"
let private PackageVersionFlag = "--package-version"

/// The arguments of publish-boot after EFI. Options are those that make packages,
/// as flag and path, except --app. Apps are the operands of --app in order, with
/// distinct ids. Overrides are the --package-version operands, as name and
/// version; their names are distinct.
type private BootArgs =
    { Options: (string * string) list
      Apps: AppSpec list
      Overrides: (string * string) list
      IsLegacy: bool
      Specs: string list }

/// Parse NAME:VERSION. Only its form is checked, not whether NAME is published.
let private parseOverride (text: string) : string * string =
    match text.Split(':', 2) with
    | [| name; version |] ->
        let package : Packages.PackageRef = { Name = name; Version = version; DigestHex = String('0', 64) }
        if not (Packages.isValidRef package) then failwithf "invalid package name or version: %s" text
        name, version
    | _ -> failwithf "expected NAME:VERSION, got %s" text

let private parseBootArgs (args: string list) : BootArgs =
    let flags =
        [ PackageVersionFlag; AppFlag; DesktopArtFlag; DesktopFontsFlag ]
        @ (executableKinds |> List.map (fun kind -> kind.Flag))
    let operand flag =
        if flag = DesktopArtFlag then "DIR"
        elif flag = PackageVersionFlag then "NAME:VERSION"
        elif flag = AppFlag then AppOperand
        else "FILE"
    let has (key: string) (pairs: (string * string) list) = pairs |> List.exists (fun (other, _) -> other = key)
    let rec loop (parsed: BootArgs) (rest: string list) : BootArgs =
        match rest with
        | [] ->
            { parsed with
                Options = List.rev parsed.Options
                Apps = List.rev parsed.Apps
                Specs = List.rev parsed.Specs }
        | flag :: tail when flag = LegacyBootFlag ->
            if parsed.IsLegacy then failwithf "%s may be given only once" flag
            loop { parsed with IsLegacy = true } tail
        | flag :: tail when List.contains flag flags ->
            if has flag parsed.Options then failwithf "%s may be given only once" flag
            match tail with
            | value :: tail when value <> "" && value.[0] <> '-' ->
                if flag = PackageVersionFlag then
                    let name, version = parseOverride value
                    if has name parsed.Overrides then failwithf "%s may be given only once for %s" flag name
                    loop { parsed with Overrides = (name, version) :: parsed.Overrides } tail
                elif flag = AppFlag then
                    let app = parseApp value
                    if parsed.Apps |> List.exists (fun other -> other.Id = app.Id) then
                        failwithf "duplicate app ID: %s" app.Id
                    loop { parsed with Apps = app :: parsed.Apps } tail
                else loop { parsed with Options = (flag, value) :: parsed.Options } tail
            | _ -> failwithf "%s requires a %s" flag (operand flag)
        | arg :: tail ->
            for flag in flags do
                if arg.StartsWith(flag + "=", StringComparison.Ordinal) then
                    failwithf "use %s %s, not %s" flag (operand flag) arg
            loop { parsed with Specs = arg :: parsed.Specs } tail
    let parsed = loop { Options = []; Apps = []; Overrides = []; IsLegacy = false; Specs = [] } args
    if parsed.IsLegacy && not parsed.Overrides.IsEmpty then
        failwithf "%s cannot be used with %s" PackageVersionFlag LegacyBootFlag
    if parsed.IsLegacy && not parsed.Apps.IsEmpty then
        failwithf "%s cannot be used with %s" AppFlag LegacyBootFlag
    parsed

/// The names of the packages that an option makes.
let private optionPackages (flag: string) : string list =
    if flag = DesktopArtFlag then List.map fst desktopArt
    elif flag = DesktopFontsFlag then [ FontsPackage ]
    else executableKinds |> List.filter (fun kind -> kind.Flag = flag) |> List.map (fun kind -> kind.Package)

/// The default version of a package made by an option: 24 lowercase hex digits of
/// the SHA-256 of its file alone, so that it changes with the file and with
/// nothing else.
let private contentVersion (data: byte[]) : string =
    Convert.ToHexString(SHA256.HashData(data), 0, 12).ToLowerInvariant()

// Below, `versionOf name data` is the version of package `name` holding `data`.

/// Read an authorized file once, so that the bytes checked are the bytes signed.
let private executableArtifact (versionOf: string -> byte[] -> string) (kind: ExecutableKind) (path: string) : Artifact =
    let data = readArtifact kind.MaxFileBytes kind.Package path
    if not (kind.IsValid data) then
        failwithf "package %s: not a well-formed %s: %s" kind.Package kind.Format path
    { Name = kind.Package
      Version = versionOf kind.Package data
      FilePath = path
      FileName = kind.Entrypoint
      Checked = Some data
      Executable = true
      MaxObjectBytes = kind.MaxObjectBytes }

/// Read one --desktop-art file by name, without listing `dir`. Its package is an
/// ordinary one but for its size.
let private artArtifact (versionOf: string -> byte[] -> string) (dir: string) (name: string, fileName: string) : Artifact =
    let path = Path.Combine(dir, fileName)
    let data = readArtifact DesktopArtBytes name path
    let isOpaque () = seq { 3 .. 4 .. data.Length - 1 } |> Seq.forall (fun i -> data.[i] = 255uy)
    if data.Length <> DesktopArtBytes || not (isOpaque ()) then
        failwithf "package %s: not 1280x800 opaque BGRA pixels: %s" name path
    { Name = name
      Version = versionOf name data
      FilePath = path
      FileName = fileName
      Checked = Some data
      Executable = false
      MaxObjectBytes = MaxDesktopArtObjectBytes }

/// Read the --desktop-fonts file once. Its package is an ordinary one.
let private fontsArtifact (versionOf: string -> byte[] -> string) (path: string) : Artifact =
    let name = FontsPackage
    let data = readArtifact MaxDesktopFontsBytes name path
    if not (isFontPack data) then
        failwithf "package %s: not a well-formed RBTF font pack: %s" name path
    { Name = name
      Version = versionOf name data
      FilePath = path
      FileName = "fonts.rbtf"
      Checked = Some data
      Executable = false
      MaxObjectBytes = MaxBootObjectBytes }

let private publicKeyBytes (privatePem: string) : byte[] =
    withTempDir (fun dir -> File.ReadAllBytes(exportPublicKey dir false privatePem))

/// Write boot/0, boot/1, ... holding one chunk in memory. Returns the EFI's SHA-256
/// and, if `isIndexed`, the commitment to each chunk in order.
let private writeBootChunks (dir: string) (efi: FileStream) (length: int) (isIndexed: bool) : byte[] * byte[][] =
    let chunks = Path.Combine(dir, "boot")
    Directory.CreateDirectory chunks |> ignore
    use hash = IncrementalHash.CreateHash HashAlgorithmName.SHA256
    let full = Array.zeroCreate<byte> (min length PackageRelease.BootChunkBytes)
    let commitments = ResizeArray<byte[]>()
    let mutable written = 0
    let mutable index = 0
    while written < length do
        let size = min full.Length (length - written)
        let chunk = if size = full.Length then full else Array.zeroCreate<byte> size
        efi.ReadExactly(chunk, 0, size)
        hash.AppendData(chunk, 0, size)
        if isIndexed then
            match PackageRelease.chunkCommitment chunk with
            | Some entry -> commitments.Add entry
            | None -> failwithf "cannot index EFI chunk %d" index
        writeAtomic (Path.Combine(chunks, string index)) chunk true
        written <- written + size
        index <- index + 1
    if efi.ReadByte() >= 0 then failwith "EFI file grew while it was being published"
    hash.GetHashAndReset(), commitments.ToArray()

let private publishBoot
    (dir: string) (packagePem: string) (bootPem: string) (target: string)
    (generationText: string) (efiPath: string) (args: string list) =
    // Reject bad arguments before writing anything.
    if target <> BootTarget then failwithf "boot releases require target %s" BootTarget
    let parsed = parseBootArgs args
    let find (key: string) (pairs: (string * string) list) : string option =
        pairs |> List.tryPick (fun (other, value) -> if other = key then Some value else None)
    let pathOf flag = find flag parsed.Options
    // The apps of the catalog, in order. A version 1 release has no catalog.
    let listed =
        if parsed.IsLegacy then []
        else parsed.Apps @ (pathOf NotesFlag |> Option.map notesSpec |> Option.toList)
    if listed.Length > SignedApps.maxApps then
        failwithf "boot releases allow at most %d apps, got %d" SignedApps.maxApps listed.Length
    for id, uses in listed |> List.countBy (fun app -> app.Id) do
        if uses > 1 then failwithf "duplicate app ID: %s" id
    let made =
        (parsed.Options |> List.collect (fun (flag, _) -> optionPackages flag))
        @ (parsed.Apps |> List.map (fun app -> app.Id))
    let plain = List.map (parseArtifact MaxBootObjectBytes) parsed.Specs
    if not parsed.IsLegacy && plain |> List.exists (fun a -> a.Name = SignedApps.packageName) then
        failwithf "package name %s is reserved for the app catalog" SignedApps.packageName
    for name, _ in parsed.Overrides do
        if not (List.contains name made) then
            failwithf "%s %s: no option given here makes that package" PackageVersionFlag name
    let count = plain.Length + made.Length + (if listed.IsEmpty then 0 else 1)
    if count = 0 then failwith "boot releases require at least one package"
    if count > MaxBootPackages then
        failwithf "boot releases allow at most %d packages, got %d" MaxBootPackages count
    if publicKeyBytes packagePem = publicKeyBytes bootPem then
        failwith "the package key and the boot key must be different"
    use efi = File.OpenRead efiPath
    if not efi.CanSeek || efi.Length < 1L then failwithf "not a non-empty regular file: %s" efiPath
    if efi.Length > int64 PackageRelease.MaxBootBytes then
        failwithf "EFI file exceeds %d bytes: %s" PackageRelease.MaxBootBytes efiPath
    let length = int efi.Length

    let generation = parseGeneration generationText
    let versionOf (name: string) (data: byte[]) : string =
        if parsed.IsLegacy then string generation
        else
            match find name parsed.Overrides with
            | Some version -> version
            | None -> contentVersion data
    let apps = parsed.Apps |> List.map (fun app -> executableArtifact versionOf (appKind app.Id) app.Path)
    let executables =
        executableKinds
        |> List.choose (fun kind -> pathOf kind.Flag |> Option.map (executableArtifact versionOf kind))
    let art =
        match pathOf DesktopArtFlag with
        | Some artDir -> List.map (artArtifact versionOf artDir) desktopArt
        | None -> []
    let fonts = pathOf DesktopFontsFlag |> Option.map (fontsArtifact versionOf) |> Option.toList

    let artifacts = apps @ executables @ art @ fonts @ plain
    let release = prepareRelease dir packagePem target generation artifacts (catalogArtifact listed)
    let digest, commitments = writeBootChunks dir efi length (not parsed.IsLegacy)
    let encoded =
        if parsed.IsLegacy then PackageRelease.encodeBoot release.Manifest length digest
        else PackageRelease.encodeBootIndexed release.Manifest length digest commitments
    let envelope =
        match encoded with
        | Some bytes -> bytes
        | None -> failwith "boot release rejected"
    let signature = sign bootPem envelope

    // Until every file is replaced, readers see a mismatch and reject the release.
    writeAtomic (Path.Combine(dir, "boot.sig")) signature true
    writeAtomic (Path.Combine(dir, "boot.manifest")) envelope true
    writeRelease dir release
    printfn "published boot generation=%d packages=%d efiBytes=%d" release.Generation release.Packages length

// ---- Store image ------------------------------------------------------------

let private ImageBytes = 512L * 1024L * 1024L
let private ImageMaxPackages = 1024

let private imageBackend (disk: FileStream) : BlockLease.BlockBackend =
    let blockSize = int64 BlockLease.BlockSize
    if disk.Length % blockSize <> 0L then failwith "image size is not a multiple of the block size"
    let total = disk.Length / blockSize
    let attempt block (io: unit -> unit) =
        if block < 0L || block >= total then false
        else
            try
                disk.Position <- block * blockSize
                io ()
                true
            with :? IOException -> false
    { TotalBlocks = total
      ReadBlock = fun block dst off -> attempt block (fun () -> disk.ReadExactly(dst, off, BlockLease.BlockSize))
      WriteBlock = fun block src off -> attempt block (fun () -> disk.Write(src, off, BlockLease.BlockSize))
      Flush = fun () ->
          try
              disk.Flush true
              true
          with :? IOException -> false }

/// Unbuffered and exclusively locked against other .NET openers.
let private openDisk (path: string) (mode: FileMode) (access: FileAccess) =
    new FileStream(path, mode, access, FileShare.None, 0)

/// Format under a temporary name so IMAGE only ever appears complete, and an
/// existing IMAGE is never replaced.
let private createImage (image: string) =
    let temp = $"{image}.{Guid.NewGuid():N}.tmp"
    try
        do
            use disk = openDisk temp FileMode.CreateNew FileAccess.ReadWrite
            disk.SetLength ImageBytes
            Packages.createStore (imageBackend disk) ImageMaxPackages |> expect "format image" |> ignore
        File.Move(temp, image, false)
    finally
        File.Delete temp

let private withStore (image: string) (access: FileAccess) (action: Packages.PackageStore -> 'T) : 'T =
    use disk = openDisk image FileMode.Open access
    Packages.mountStore (imageBackend disk) |> expect "mount image" |> action

// ---- Pull -------------------------------------------------------------------

let private connectTimeout = TimeSpan.FromSeconds 15.0
let private requestTimeout = TimeSpan.FromMinutes 5.0 // headers and body

let private parseBaseUrl (text: string) : Uri =
    match Uri.TryCreate(text.TrimEnd('/') + "/", UriKind.Absolute) with
    | true, uri when (uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps)
                     && uri.UserInfo = "" && uri.Query = "" && uri.Fragment = "" -> uri
    | _ -> failwith "BASE_URL must be http(s) without credentials, query or fragment"

let private isReleasePath (path: string) =
    let prefix = "objects/"
    path = "manifest"
    || path = "manifest.sig"
    || (path.Length = prefix.Length + 64
        && path.StartsWith(prefix, StringComparison.Ordinal)
        && path |> Seq.skip prefix.Length |> Seq.forall Char.IsAsciiHexDigitLower)

/// Download at most `maxBytes`; the reason for a failure goes to stderr.
let private fetch (client: HttpClient) (baseUrl: Uri) (path: string) (maxBytes: int) : byte[] option =
    try
        if not (isReleasePath path) then failwith "unexpected release path"
        use timeout = new CancellationTokenSource(requestTimeout)
        use request = new HttpRequestMessage(HttpMethod.Get, Uri(baseUrl, path))
        use response = client.Send(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
        if int response.StatusCode <> 200 then failwithf "HTTP %d" (int response.StatusCode)
        let length = Option.ofNullable response.Content.Headers.ContentLength
        use body = response.Content.ReadAsStream timeout.Token
        let received = readBounded body length maxBytes timeout.Token
        if received.IsNone then failwithf "larger than %d bytes" maxBytes
        received
    with
    | :? OperationCanceledException ->
        eprintfn "fetch %s: timed out" path
        None
    | e ->
        eprintfn "fetch %s: %s" path e.Message
        None

let private pull (image: string) (publicPem: string) (target: string) (url: string) =
    withTempDir (fun dir ->
        // Reject bad arguments before creating an image.
        let baseUrl = parseBaseUrl url
        let publicDer = exportPublicKey dir true publicPem
        use handler = new SocketsHttpHandler(AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = connectTimeout)
        use client = new HttpClient(handler, Timeout = Timeout.InfiniteTimeSpan)
        if not (File.Exists image) then createImage image
        withStore image FileAccess.ReadWrite (fun store ->
            match PackageRelease.pull store target (verify dir publicDer) (fetch client baseUrl) with
            | PackageRelease.Rejected e -> failwithf "release rejected: %A" e
            | PackageRelease.Applied s ->
                printfn "generation=%d downloaded=%d reused=%d objectBytes=%d manifestBytes=%d"
                    s.Generation s.Downloaded s.Reused s.ObjectBytes s.ManifestBytes))

// ---- Local commands ---------------------------------------------------------

let private status (image: string) (target: string) =
    withStore image FileAccess.Read (fun store ->
        let highWater = Packages.releaseHighWater store target |> expect "read high-water mark"
        let refs = Packages.profileRefs store target |> expect "read active packages"
        printfn "highwater=%d" highWater
        for r in refs do printfn "%s:%s:%s" r.Name r.Version r.DigestHex)

let private rollback (image: string) (target: string) =
    withStore image FileAccess.ReadWrite (fun store ->
        Packages.rollbackRelease store target |> expect "rollback"
        printfn "rolled back %s" target)

[<EntryPoint>]
let main argv =
    try
        match List.ofArray argv with
        | "publish" :: dir :: key :: target :: generation :: (_ :: _ as specs) ->
            publish dir key target generation specs
            0
        | "publish-boot" :: dir :: packageKey :: bootKey :: target :: generation :: efi :: (_ :: _ as rest) ->
            publishBoot dir packageKey bootKey target generation efi rest
            0
        | [ "pull"; image; key; target; url ] ->
            pull image key target url
            0
        | [ "status"; image; target ] ->
            status image target
            0
        | [ "rollback"; image; target ] ->
            rollback image target
            0
        | [ "help" ] | [ "-h" ] | [ "--help" ] ->
            printfn "%s" usage
            0
        | _ ->
            eprintfn "%s" usage
            2
    with e ->
        eprintfn "error: %s" e.Message
        1
