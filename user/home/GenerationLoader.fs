module GenerationLoader

// Admits native code from the running, signature-checked OS generation.
//
// An InstalledDeployment.OsGeneration proves that both release keys signed the
// exact manifest whose closure it leases. That proof is the only authority here:
// packages keep their UntrustedArtifact provenance, and no function accepts a
// plain closure, view or byte array for minting. Callers keep ownership of the
// generation and must close it.
//
// A v2 generation may carry any valid package version: its signed manifest pins
// each package by name, version and digest, so unchanged packages stay the same
// across OS updates. In a v1 generation every package admitted here must have the
// generation number as its version.
//
// Apps run only if they are authorized one by one. In a v2 generation that takes
// an entry in its SignedApps catalog, which pins the exact package; without a
// valid catalog there are no apps. A v1 generation has no catalog, and its only
// app is pkg-notes.
//
// paintingRef and fontPackRef are the exceptions: they admit art and typefaces,
// which are data, by reference only.

/// Limit for userspace, and for the Notes of a v1 generation.
[<Literal>]
let private MaxAssetBytes = 2097152 // 2 MiB

[<Literal>]
let private MaxCompositorBytes = 8388608 // 8 MiB

[<Literal>]
let private MaxGpuRboBytes = 12582912 // 12 MiB

/// All envelopes start with four little-endian int32 words.
[<Literal>]
let private HeaderBytes = 16

[<Literal>]
let private NotesPackage = "pkg-notes"
[<Literal>]
let private AppMagic = 0x31504252 // "RBP1"

type App = SignedApps.App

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
let private GpuRboPackage = "rbt-gpu"
[<Literal>]
let private GpuRboAsset = "Rbt.Gpu.rbo"
[<Literal>]
let private RboMagic0 = 0x41544252 // "RBTA" (RBTAOTM1)
[<Literal>]
let private RboMagic1 = 0x314D544F // "OTM1"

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

/// A pure-code RBTAOTM1 (.rbo) shared-.text GPU module. Pure code confers no
/// authority; capabilities come strictly from kernel-enforced endpoints and IOMMU.
let private validGpuRbo (bytes: byte[]) : bool =
    bytes.Length > HeaderBytes
    && word bytes 0 = RboMagic0
    && word bytes 1 = RboMagic1

/// The version rule for a package that the open generation `os` has signed.
let private admitsVersion (os: InstalledDeployment.OsGeneration) (version: string) : bool =
    if PackageRelease.indexedGeneration os then true
    else version = InstalledDeployment.digits (InstalledDeployment.generation os)

/// True for package `name` with no dependencies and `path` as both its only
/// entrypoint and its only asset, which has at most `maxBytes`.
let private validManifest (name: string) (path: string) (maxBytes: int) (m: Packages.PackageManifest) : bool =
    m.Ref.Name = name
    && m.Provenance = Packages.UntrustedArtifact
    && m.Dependencies.Length = 0
    && m.Entrypoints.Length = 1
    && m.Entrypoints.[0] = path
    && m.Assets.Length = 1
    && m.Assets.[0].Path = path
    && m.Assets.[0].Size > HeaderBytes
    && m.Assets.[0].Size <= maxBytes

/// Run `action` with the closure of an open generation.
let private withClosure (os: InstalledDeployment.OsGeneration) (action: Packages.ClosureGrant -> 'T option) : 'T option =
    // Package storage and hashing can raise; that is a failure like any other.
    try
        if InstalledDeployment.generation os <= 0L then None
        else
            match InstalledDeployment.closure os with
            | None -> None
            | Some grant -> action grant
    with ex -> None

let private loadView
    (os: InstalledDeployment.OsGeneration)
    (view: Packages.PackageView)
    (name: string)
    (path: string)
    (maxBytes: int)
    (valid: byte[] -> bool)
    : (Packages.PackageRef * byte[]) option =
    // manifest and openAsset each check the package digest.
    match Packages.manifest view with
    | Packages.Err _ -> None
    | Packages.Ok m ->
        if not (admitsVersion os m.Ref.Version) || not (validManifest name path maxBytes m) then None
        else
            match Packages.openAsset view path with
            | Packages.Err _ -> None
            | Packages.Ok bytes ->
                if bytes.Length = m.Assets.[0].Size && valid bytes then Some (m.Ref, bytes)
                else None

let private load
    (os: InstalledDeployment.OsGeneration)
    (name: string)
    (path: string)
    (maxBytes: int)
    (valid: byte[] -> bool)
    : (Packages.PackageRef * byte[]) option =
    withClosure os (fun grant ->
        match Packages.resolve grant name with
        | Packages.Err _ -> None
        | Packages.Ok view -> loadView os view name path maxBytes valid)

// ---- Apps -------------------------------------------------------------------

/// The manifest of the catalog: plain data, with nothing that could be run.
let private validCatalogManifest (m: Packages.PackageManifest) : bool =
    m.Ref.Name = SignedApps.packageName
    && m.Provenance = Packages.UntrustedArtifact
    && m.Dependencies.Length = 0
    && m.Entrypoints.Length = 0
    && m.Assets.Length = 1
    && m.Assets.[0].Path = SignedApps.assetName
    && m.Assets.[0].Size <= SignedApps.maxCatalogBytes

/// Whether the closure has every listed package, by exact ref.
let private hasAll (grant: Packages.ClosureGrant) (apps: App[]) : bool =
    let mutable ok = true
    let mutable i = 0
    while ok && i < apps.Length do
        match Packages.resolveRef grant apps.[i].Package with
        | Packages.Ok _ -> ()
        | Packages.Err _ -> ok <- false
        i <- i + 1
    ok

/// The catalog of a v2 generation and the ref of its package. None if it is
/// absent, malformed, or lists a package that the generation does not have.
let private signedCatalog (grant: Packages.ClosureGrant) : (Packages.PackageRef * App[]) option =
    match Packages.resolve grant SignedApps.packageName with
    | Packages.Err _ -> None
    | Packages.Ok view ->
        match Packages.manifest view with
        | Packages.Err _ -> None
        | Packages.Ok m ->
            if not (validCatalogManifest m) then None
            else
                match Packages.openAsset view SignedApps.assetName with
                | Packages.Err _ -> None
                | Packages.Ok bytes ->
                    match SignedApps.decode bytes with
                    | None -> None
                    | Some apps ->
                        if m.Ref.Version = SignedApps.version apps && hasAll grant apps then Some (m.Ref, apps)
                        else None

/// The bundle of an app that the catalog lists.
let private loadListed
    (os: InstalledDeployment.OsGeneration)
    (grant: Packages.ClosureGrant)
    (entry: App)
    : (Packages.PackageRef * byte[]) option =
    match Packages.resolveRef grant entry.Package with
    | Packages.Err _ -> None
    | Packages.Ok view ->
        loadView os view entry.Package.Name SignedApps.appAsset SignedApps.maxAppBytes (fun bytes -> validSegments AppMagic bytes)

/// The pkg-notes bundle of a v1 generation.
let private legacyNotes (os: InstalledDeployment.OsGeneration) : (Packages.PackageRef * byte[]) option =
    load os NotesPackage SignedApps.appAsset MaxAssetBytes (fun bytes -> validSegments AppMagic bytes)

/// Lowercase hex SHA-256 of the canonical catalog of `apps`, or "" if they are not
/// a valid catalog, as when there are none.
let catalogDigest (apps: App[]) : string = SignedApps.digest apps

/// The names of the authorized apps, in display order. For a v2 generation only
/// the catalog and its refs are checked, not the bundles.
let appNames (os: InstalledDeployment.OsGeneration) : string[] =
    if not (PackageRelease.indexedGeneration os) then
        match legacyNotes os with
        | None -> [||]
        | Some _ -> [| NotesPackage |]
    else
        match withClosure os signedCatalog with
        | None -> [||]
        | Some (_, apps) -> Array.map (fun (entry: App) -> entry.Package.Name) apps

/// Whether the signed catalog of an open v2 generation requests rendering (+render)
/// for any app. The request is an authenticated requirement: the generation needs
/// native Render/1 support from its boot and for its apps. It is not authorization,
/// and grants nothing. Only the catalog and its refs are checked, not the bundles,
/// worker or compositor. False if the catalog is absent or not valid, for a v1
/// generation, and for a closed one.
let requestsRender (generation: InstalledDeployment.OsGeneration) : bool =
    if not (PackageRelease.indexedGeneration generation) then false
    else
        match withClosure generation signedCatalog with
        | None -> false
        | Some (_, apps) ->
            let mutable found = false
            let mutable i = 0
            while not found && i < apps.Length do
                if apps.[i].Render then found <- true
                i <- i + 1
            found

/// The RBP1 bundle of the authorized app `name`. None for any other package of the
/// generation, whatever it holds.
let app (os: InstalledDeployment.OsGeneration) (name: string) : (Packages.PackageRef * byte[]) option =
    if not (PackageRelease.indexedGeneration os) then
        if name = NotesPackage then legacyNotes os else None
    else
        withClosure os (fun grant ->
            match signedCatalog grant with
            | None -> None
            | Some (_, apps) ->
                let mutable found = -1
                let mutable i = 0
                while found < 0 && i < apps.Length do
                    if apps.[i].Package.Name = name then found <- i
                    i <- i + 1
                if found < 0 then None else loadListed os grant apps.[found])

/// Every authorized app, in display order, and the ref of the catalog package. All
/// bundles are checked, one at a time, and none is kept. None if there are no
/// apps or any of them is not valid: a partial list would not match the catalog's
/// digest. A v1 generation has no catalog; its Notes get the usual metadata.
let admittedApps (os: InstalledDeployment.OsGeneration) : (Packages.PackageRef option * App[]) option =
    if not (PackageRelease.indexedGeneration os) then
        match legacyNotes os with
        | None -> None
        | Some (package, _) ->
            let entry : App = { Package = package; Label = "Notes"; Width = 540; Height = 380; Mono = false; Render = false }
            Some (None, [| entry |])
    else
        withClosure os (fun grant ->
            match signedCatalog grant with
            | None -> None
            | Some (catalog, apps) ->
                let mutable ok = true
                let mutable i = 0
                while ok && i < apps.Length do
                    match loadListed os grant apps.[i] with
                    | Some _ -> ()
                    | None -> ok <- false
                    i <- i + 1
                if ok then Some (Some catalog, apps) else None)

/// The generation's own pkg-notes RBP1 bundle, if it is an authorized app.
let notes (os: InstalledDeployment.OsGeneration) : (Packages.PackageRef * byte[]) option = app os NotesPackage

// ---- System images ----------------------------------------------------------

/// The generation's own rbt-compositor RMC1 image.
let compositor (os: InstalledDeployment.OsGeneration) : (Packages.PackageRef * byte[]) option =
    load os CompositorPackage CompositorAsset MaxCompositorBytes (fun bytes -> validSegments CompositorMagic bytes)

/// The generation's own rbt-init RBU1 image.
let userspace (os: InstalledDeployment.OsGeneration) : (Packages.PackageRef * byte[]) option =
    load os UserspacePackage UserspaceAsset MaxAssetBytes validUserspace

/// The generation's optional pure-code rbt-gpu (Rbt.Gpu.rbo) shared-.text module.
/// Pure code confers no authority.
let gpuRbo (os: InstalledDeployment.OsGeneration) : (Packages.PackageRef * byte[]) option =
    load os GpuRboPackage GpuRboAsset MaxGpuRboBytes validGpuRbo

#if RBT || BLOB_HOST || CAPRPC_HOST // as Packages.openAssetBlob
/// 1280x800 pixels of B, G, R, A bytes, as written by scripts/mk_desktop_art.py.
[<Literal>]
let private PaintingBytes = 4096000

[<Literal>]
let private FontPackage = "rbt-fonts"
[<Literal>]
let private FontAsset = "fonts.rbtf"
/// The smallest RBTF pack: its header and one face, with a one-letter family.
[<Literal>]
let private MinFontPackBytes = 37
[<Literal>]
let private MaxFontPackBytes = 1572864 // 1.5 MiB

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

/// The exact ref of the generation's own data package `name`: the one asset
/// `path`, of `minBytes` to `maxBytes`, with no entrypoints or dependencies. None
/// if `name` is "" or the generation has no such package. Reads package metadata
/// only, never the asset: opening the generation has already verified the whole
/// package and that it is an UntrustedArtifact.
let private dataRef
    (os: InstalledDeployment.OsGeneration)
    (name: string)
    (path: string)
    (minBytes: int)
    (maxBytes: int)
    : Packages.PackageRef option =
    try
        if InstalledDeployment.generation os <= 0L || name = "" then None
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
                        // The size of the asset if the package holds nothing else.
                        let expected = length - soleAssetBytes package path 0
                        if not (admitsVersion os package.Version) then None
                        elif expected < minBytes || expected > maxBytes then None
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
                                    | Blob.Ok size -> if size = int64 expected then Some package else None
    with ex -> None

/// The generation's own painting prism.rbta, sumi.rbta or solstice.rbta: plain
/// data of exactly 4096000 bytes. None for any other path, and for a generation
/// without that painting.
let paintingRef (os: InstalledDeployment.OsGeneration) (path: string) : Packages.PackageRef option =
    dataRef os (paintingPackage path) path PaintingBytes PaintingBytes

/// The generation's own fonts.rbtf: plain data of at most 1.5 MiB, whose format is
/// left to Fonts.openCatalog. None for a generation without it.
let fontPackRef (os: InstalledDeployment.OsGeneration) : Packages.PackageRef option =
    dataRef os FontPackage FontAsset MinFontPackBytes MaxFontPackBytes
#endif

#if RBT
/// Seal the bundle of the authorized app `name`. The handle holds a private copy,
/// so it outlives the generation. The caller must release it.
let mintApp (minter: Ipc.RboMinter) (os: InstalledDeployment.OsGeneration) (name: string) : (Packages.PackageRef * Ipc.TrustedRbo) option =
    match app os name with
    | None -> None
    | Some (pkgRef, bytes) ->
        match Ipc.rboMintFromBytes minter bytes with
        | Some rbo -> Some (pkgRef, rbo)
        | None -> None

/// mintApp for pkg-notes.
let mintNotes (minter: Ipc.RboMinter) (os: InstalledDeployment.OsGeneration) : (Packages.PackageRef * Ipc.TrustedRbo) option =
    mintApp minter os NotesPackage
#endif
