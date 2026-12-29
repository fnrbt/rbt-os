module GenerationLoader

// Admits native code from the running, signature-checked OS generation.
//
// An InstalledDeployment.OsGeneration proves that both release keys signed the
// exact manifest whose closure it leases. That proof is the only authority here:
// packages keep their UntrustedArtifact provenance, and no function accepts a
// plain closure, view or byte array for minting. Callers keep ownership of the
// generation and must close it.
//
// paintingRef is the exception: it admits art, which is data, by reference only.

/// Limit for Notes and userspace.
[<Literal>]
let private MaxAssetBytes = 2097152 // 2 MiB

[<Literal>]
let private MaxCompositorBytes = 8388608 // 8 MiB

[<Literal>]
let private MaxWorkerBytes = 8388608 // 8 MiB

/// All envelopes start with four little-endian int32 words.
[<Literal>]
let private HeaderBytes = 16

[<Literal>]
let private NotesPackage = "pkg-notes"
[<Literal>]
let private NotesAsset = "app.rbo"
[<Literal>]
let private NotesMagic = 0x31504252 // "RBP1"

[<Literal>]
let private CompositorPackage = "rbt-compositor"
[<Literal>]
let private CompositorAsset = "Composit.rbo"
[<Literal>]
let private CompositorMagic = 0x31434D52 // "RMC1"

[<Literal>]
let private UserspacePackage = "rbt-init"
[<Literal>]
let private UserspaceAsset = "init.rbu"
[<Literal>]
let private UserspaceMagic = 0x31554252 // "RBU1"
[<Literal>]
let private UserspaceVersion = 1

[<Literal>]
let private WorkerPackage = "rbt-gpu-worker"
[<Literal>]
let private WorkerAsset = "worker.elf"
[<Literal>]
let private ElfMagic = 0x464C457F // 7F "ELF"
[<Literal>]
let private ElfHeaderBytes = 64
[<Literal>]
let private ProgramHeaderBytes = 56
[<Literal>]
let private MaxProgramHeaders = 32 // as in PalHost

// Little-endian fields at byte offset `at`. The caller has checked the length.

let private int32At (bytes: byte[]) (at: int) : int =
    int bytes.[at]
    ||| (int bytes.[at + 1] <<< 8)
    ||| (int bytes.[at + 2] <<< 16)
    ||| (int bytes.[at + 3] <<< 24)

let private uint16At (bytes: byte[]) (at: int) : int = int bytes.[at] ||| (int bytes.[at + 1] <<< 8)

let private int64At (bytes: byte[]) (at: int) : int64 =
    (int64 (int32At bytes (at + 4)) <<< 32) ||| (int64 (int32At bytes at) &&& 0xFFFFFFFFL)

/// Little-endian int32 number `index`. The caller has checked the length.
let private word (bytes: byte[]) (index: int) : int = int32At bytes (4 * index)

/// RBP1 and RMC1: magic, then the main, stub and runtime lengths, which must
/// fill the file exactly. PkgAppHost and CompositImage still validate and link
/// the segments.
let private validSegments (magic: int) (bytes: byte[]) : bool =
    if bytes.Length <= HeaderBytes || word bytes 0 <> magic then false
    else
        let main = word bytes 1
        let stubs = word bytes 2
        let runtime = word bytes 3
        main > 0 && stubs > 0 && runtime > 0
        && int64 main + int64 stubs + int64 runtime = int64 (bytes.Length - HeaderBytes)

/// RBU1: magic, version, code length and entry offset, then position-independent
/// x86-64 code that fills the rest of the file. The entry must lie inside it.
let private validUserspace (bytes: byte[]) : bool =
    if bytes.Length <= HeaderBytes || word bytes 0 <> UserspaceMagic || word bytes 1 <> UserspaceVersion then false
    else
        let codeLength = word bytes 2
        let entryOffset = word bytes 3
        codeLength = bytes.Length - HeaderBytes && entryOffset >= 0 && entryOffset < codeLength

/// A static little-endian x86-64 ET_EXEC ELF64 file: no PT_INTERP or PT_DYNAMIC,
/// every program header and its file span in bounds, no PT_LOAD both writable and
/// executable, and an entry in the file-backed part of an executable one. Other
/// headers, such as PT_TLS and PT_GNU_EH_FRAME, are allowed. This does not check
/// address range, alignment or overlap: the PAL validates the image it maps.
let private validWorker (bytes: byte[]) : bool =
    if bytes.Length < ElfHeaderBytes || int32At bytes 0 <> ElfMagic then false
    elif int bytes.[4] <> 2 || int bytes.[5] <> 1 then false // 64-bit, little-endian
    elif uint16At bytes 16 <> 2 || uint16At bytes 18 <> 62 then false // ET_EXEC, EM_X86_64
    else
        let length = int64 bytes.Length
        let entry = int64At bytes 24
        let table = int64At bytes 32
        let count = uint16At bytes 56
        if uint16At bytes 54 <> ProgramHeaderBytes || count < 1 || count > MaxProgramHeaders then false
        elif table < int64 ElfHeaderBytes || table > length - int64 (count * ProgramHeaderBytes) then false
        else
            let mutable ok = true
            let mutable hasEntry = false
            let mutable i = 0
            while ok && i < count do
                let at = int table + i * ProgramHeaderBytes
                let kind = int32At bytes at
                let flags = int32At bytes (at + 4)
                let offset = int64At bytes (at + 8)
                let address = int64At bytes (at + 16)
                let fileSize = int64At bytes (at + 32)
                let memorySize = int64At bytes (at + 40)
                if kind = 2 || kind = 3 then ok <- false // PT_DYNAMIC, PT_INTERP
                elif offset < 0L || fileSize < 0L || fileSize > length || offset > length - fileSize then ok <- false
                elif kind = 1 then // PT_LOAD
                    if memorySize < fileSize || address < 0L || address > 0x7FFFFFFFFFFFFFFFL - memorySize then
                        ok <- false
                    elif (flags &&& 3) = 3 then ok <- false // PF_X and PF_W
                    elif (flags &&& 1) <> 0 && entry >= address && entry - address < fileSize then
                        hasEntry <- true
                i <- i + 1
            ok && hasEntry

/// True for `name`@`version` with no dependencies and `path` as both its only
/// entrypoint and its only asset, which has at most `maxBytes`.
let private validManifest (name: string) (version: string) (path: string) (maxBytes: int) (m: Packages.PackageManifest) : bool =
    m.Ref.Name = name
    && m.Ref.Version = version
    && m.Provenance = Packages.UntrustedArtifact
    && m.Dependencies.Length = 0
    && m.Entrypoints.Length = 1
    && m.Entrypoints.[0] = path
    && m.Assets.Length = 1
    && m.Assets.[0].Path = path
    && m.Assets.[0].Size > HeaderBytes
    && m.Assets.[0].Size <= maxBytes

let private load
    (os: InstalledDeployment.OsGeneration)
    (name: string)
    (path: string)
    (maxBytes: int)
    (valid:byte[] -> bool)
    : (Packages.PackageRef * byte[]) option =
    // Package storage and hashing can raise; that is a failure like any other.
    try
        let generation = InstalledDeployment.generation os
        if generation <= 0L then None
        else
            match InstalledDeployment.closure os with
            | None -> None
            | Some grant ->
                match Packages.resolve grant name with
                | Packages.Err _ -> None
                | Packages.Ok view ->
                    // manifest and openAsset each check the package digest.
                    match Packages.manifest view with
                    | Packages.Err _ -> None
                    | Packages.Ok m ->
                        if not (validManifest name (InstalledDeployment.digits generation) path maxBytes m) then None
                        else
                            match Packages.openAsset view path with
                            | Packages.Err _ -> None
                            | Packages.Ok bytes ->
                                if bytes.Length = m.Assets.[0].Size && valid bytes then Some (m.Ref, bytes)
                                else None
    with ex -> None

/// The generation's own pkg-notes RBP1 bundle.
let notes (os: InstalledDeployment.OsGeneration) : (Packages.PackageRef * byte[]) option =
    load os NotesPackage NotesAsset MaxAssetBytes (fun bytes -> validSegments NotesMagic bytes)

/// The generation's own rbt-compositor RMC1 image.
let compositor (os: InstalledDeployment.OsGeneration) : (Packages.PackageRef * byte[]) option =
    load os CompositorPackage CompositorAsset MaxCompositorBytes (fun bytes -> validSegments CompositorMagic bytes)

/// The generation's own rbt-init RBU1 image.
let userspace (os: InstalledDeployment.OsGeneration) : (Packages.PackageRef * byte[]) option =
    load os UserspacePackage UserspaceAsset MaxAssetBytes validUserspace

/// The generation's own rbt-gpu-worker ELF, for ring 3 only. Its one consumer is
/// the host's Render provider: never lend it to a guest or pass it to an
/// Ipc.RboMinter.
let gpuWorker (os: InstalledDeployment.OsGeneration) : (Packages.PackageRef * byte[]) option =
    load os WorkerPackage WorkerAsset MaxWorkerBytes validWorker

#if RBT || BLOB_HOST || CAPRPC_HOST // as Packages.openAssetBlob
/// 1280x800 pixels of B, G, R, A bytes, as written by scripts/mk_desktop_art.py.
[<Literal>]
let private PaintingBytes = 4096000

/// The package that holds painting `path`, or "" for any other path.
let private paintingPackage (path: string) : string =
    if path = "prism.rbta" then "rbt-art-prism"
    elif path = "sumi.rbta" then "rbt-art-sumi"
    elif path = "solstice.rbta" then "rbt-art-solstice"
    else ""

let private asciiAt (bytes: byte[]) (at: int) (count: int) : string =
    let mutable text = ""
    let mutable i = 0
    while i < count do
        text <- text + string (char (int bytes.[at + i]))
        i <- i + 1
    text

/// The ref and encoded length of package `name` in the package manifest of an open
/// generation. PackageRelease documents the format, and has already authenticated
/// and parsed these bytes.
let private signedPackage (manifest: byte[]) (name: string) : (Packages.PackageRef * int) option =
    // Skip the 12-byte magic, version, generation and target.
    let countAt = 25 + int manifest.[24]
    let count = int32At manifest countAt
    let mutable found : (Packages.PackageRef * int) option = None
    let mutable at = countAt + 4
    let mutable i = 0
    while found.IsNone && i < count do
        let nameLength = int manifest.[at]
        let versionAt = at + 1 + nameLength
        let versionLength = int manifest.[versionAt]
        let digestAt = versionAt + 1 + versionLength
        if nameLength = name.Length && asciiAt manifest (at + 1) nameLength = name then
            let package : Packages.PackageRef =
                { Name = name
                  Version = asciiAt manifest (versionAt + 1) versionLength
                  DigestHex = asciiAt manifest digestAt 64 }
            found <- Some (package, int32At manifest (digestAt + 64))
        at <- digestAt + 68
        i <- i + 1
    found

/// Encoded length of a package with one asset and no dependencies or entrypoints:
/// blob header, name, version, three counts, then the asset's path and data. A
/// package of this length that holds that asset has no room for anything else.
let private soleAssetBytes (package: Packages.PackageRef) (path: string) (size: int) : int =
    24 + 4 + package.Name.Length + 4 + package.Version.Length + 12 + 4 + path.Length + 4 + size

/// The exact ref of the generation's own painting prism.rbta, sumi.rbta or
/// solstice.rbta: plain data of 4096000 bytes, with no entrypoints or
/// dependencies. None for any other path, and for a generation without that
/// painting. Reads package metadata only, never the pixels: opening the generation
/// has already verified the whole package and that it is an UntrustedArtifact.
let paintingRef (os: InstalledDeployment.OsGeneration) (path: string) : Packages.PackageRef option =
    try
        let generation = InstalledDeployment.generation os
        let name = paintingPackage path
        if generation <= 0L || name = "" then None
        else
            match InstalledDeployment.closure os with
            | None -> None
            | Some grant ->
                match PackageRelease.generationRelease os with
                | None -> None
                | Some release ->
                    match signedPackage release.Manifest name with
                    | None -> None
                    | Some (package, length) ->
                        if package.Version <> InstalledDeployment.digits generation then None
                        elif length <> soleAssetBytes package path PaintingBytes then None
                        else
                            match Packages.resolveRef grant package with
                            | Packages.Err _ -> None
                            | Packages.Ok view ->
                                // Locates the asset without reading its data.
                                match Packages.openAssetBlob view path with
                                | Packages.Err _ -> None
                                | Packages.Ok blob ->
                                    match Blob.size blob with
                                    | Blob.Err _ -> None
                                    | Blob.Ok size -> if size = int64 PaintingBytes then Some package else None
    with ex -> None
#endif

#if RBT
/// Seal the generation's Notes bundle. The handle holds a private copy, so it
/// outlives the generation. The caller must release it.
let mintNotes (minter: Ipc.RboMinter) (os: InstalledDeployment.OsGeneration) : (Packages.PackageRef * Ipc.TrustedRbo) option =
    match notes os with
    | None -> None
    | Some (pkgRef, bytes) ->
        match Ipc.rboMintFromBytes minter bytes with
        | Some rbo -> Some (pkgRef, rbo)
        | None -> None
#endif
