module RbtPkg.WheelMapper

open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Text.Json
open RbtPkg.Rpk1Format
open RbtPkg.ElfAudit

// ============================================================================
// Python .whl and .NET .nupkg mapper to rbt-os Packages/1 RPK1 bundles.
//
// Matches the runtime bundle layout used by os/pal_probe.fs (maxRpkAssets=64):
//   - Pure-Python wheel contents -> deterministic python312.zip asset
//   - .NET .nupkg managed payloads -> deterministic assemblies.zip asset
//   - Overlaid --native-so <relpath=host.so> -> audited top-level ELF assets
//   - Emits deterministic Packages/1 manifest JSON + RPKI index bytes
// ============================================================================

let private fixedZipTimestamp = DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero)

[<Literal>]
let DefaultPythonArchiveName = "python312.zip"

[<Literal>]
let DefaultDotnetArchiveName = "assemblies.zip"

type NativeOverlaySpec = {
    RelPath: string
    HostPath: string
}

type PackOptions = {
    PackageName: string
    PackageVersion: string
    PythonArchiveName: string
    DotnetArchiveName: string
    AuditElfs: bool
}

let defaultPackOptions : PackOptions = {
    PackageName = DefaultPackageName
    PackageVersion = DefaultPackageVersion
    PythonArchiveName = DefaultPythonArchiveName
    DotnetArchiveName = DefaultDotnetArchiveName
    AuditElfs = true
}

type ElfAuditSummary = {
    ElfType: string
    Machine: uint16
    Phnum: int
    LoadCount: int
    HasDynamic: bool
    InterpCount: int
    RweCount: int
    ExecStack: bool
    WxOk: bool
}

type PackResult = {
    PackageName: string
    PackageVersion: string
    PackageDigestHex: string
    Rpk1Bytes: byte[]
    RpkiIndexBytes: byte[]
    Assets: RpkAsset[]
    ElfAudits: Map<string, ElfAuditReport>
    Sources: string[]
    SkippedMetadataCount: int
    SkippedNativeEntries: string[]
    ManifestJson: string
}

let private toSummary (r: ElfAuditReport) : ElfAuditSummary =
    {
        ElfType = formatElfType r.ElfType
        Machine = r.Machine
        Phnum = r.Phnum
        LoadCount = r.LoadSegments.Length
        HasDynamic = r.HasDynamic
        InterpCount = r.InterpCount
        RweCount = r.RweCount
        ExecStack = r.ExecStack
        WxOk = (r.RweCount = 0 && r.InterpCount = 0 && not r.ExecStack)
    }

let private validateZipEntryPath (rawName: string) : Result<string, string> =
    if String.IsNullOrEmpty(rawName) then
        Error "ZIP entry has empty path"
    elif rawName.Contains('\\') then
        Error (sprintf "ZIP entry contains backslash (forbidden): '%s'" rawName)
    elif rawName.StartsWith("/") then
        Error (sprintf "ZIP entry has leading '/' (zip-slip): '%s'" rawName)
    else
        let parts = rawName.Split('/')
        let mutable bad = false
        for p in parts do
            if p = "" || p = "." || p = ".." then
                bad <- true
        if bad then
            Error (sprintf "ZIP entry contains forbidden segment ('.', '..', or empty): '%s'" rawName)
        else
            Ok rawName

let private isPycachePath (path: string) : bool =
    let parts = path.Split('/')
    let mutable found = false
    for p in parts do
        if p = "__pycache__" then
            found <- true
    found

let private isHostNativeExt (path: string) : bool =
    let lower = path.ToLowerInvariant()
    lower.EndsWith(".so")
    || lower.Contains(".so.")
    || lower.EndsWith(".pyd")
    || lower.EndsWith(".dylib")

type private WheelEntryClass =
    | SkipMetadata
    | SkipNative of string
    | Include of string

/// Classify and normalize a Python .whl entry per PEP 427.
let private classifyWheelEntry (rawName: string) : Result<WheelEntryClass, string> =
    if rawName.EndsWith("/") then
        Ok SkipMetadata
    else
        match validateZipEntryPath rawName with
        | Error m -> Error m
        | Ok path ->
            let slashIdx = path.IndexOf('/')
            let topDir = if slashIdx >= 0 then path.Substring(0, slashIdx) else ""
            let lowerTop = topDir.ToLowerInvariant()
            let lowerPath = path.ToLowerInvariant()
            if lowerTop.EndsWith(".dist-info") || lowerTop.EndsWith(".egg-info") then
                Ok SkipMetadata
            elif lowerTop.EndsWith(".data") then
                // PEP 427: remap *.data/purelib/* and *.data/platlib/* to root; skip other data subdirs.
                let rest = if slashIdx >= 0 then path.Substring(slashIdx + 1) else ""
                if rest.StartsWith("purelib/") then
                    let mapped = rest.Substring("purelib/".Length)
                    if isPycachePath mapped || mapped.ToLowerInvariant().EndsWith(".pyc") || mapped.ToLowerInvariant().EndsWith(".pyo") then
                        Ok SkipMetadata
                    elif isHostNativeExt mapped then
                        Ok (SkipNative mapped)
                    else
                        Ok (Include mapped)
                elif rest.StartsWith("platlib/") then
                    let mapped = rest.Substring("platlib/".Length)
                    if isPycachePath mapped || mapped.ToLowerInvariant().EndsWith(".pyc") || mapped.ToLowerInvariant().EndsWith(".pyo") then
                        Ok SkipMetadata
                    elif isHostNativeExt mapped then
                        Ok (SkipNative mapped)
                    else
                        Ok (Include mapped)
                else
                    Ok SkipMetadata
            elif isPycachePath path || lowerPath.EndsWith(".pyc") || lowerPath.EndsWith(".pyo") then
                Ok SkipMetadata
            elif isHostNativeExt path then
                Ok (SkipNative path)
            else
                Ok (Include path)

/// Classify a .NET .nupkg entry, filtering out OPC and NuGet metadata/signatures.
let private classifyNupkgEntry (rawName: string) : Result<WheelEntryClass, string> =
    if rawName.EndsWith("/") then
        Ok SkipMetadata
    else
        match validateZipEntryPath rawName with
        | Error m -> Error m
        | Ok path ->
            let slashIdx = path.IndexOf('/')
            let topDir = if slashIdx >= 0 then path.Substring(0, slashIdx) else ""
            let lowerTop = topDir.ToLowerInvariant()
            let lowerPath = path.ToLowerInvariant()
            if lowerTop = "_rels" || lowerTop = "package" then
                Ok SkipMetadata
            elif lowerPath = "[content_types].xml"
                 || lowerPath = ".signature.p7s"
                 || (slashIdx < 0 && lowerPath.EndsWith(".nuspec")) then
                Ok SkipMetadata
            else
                Ok (Include path)

let private readAllEntryBytes (entry: ZipArchiveEntry) : byte[] =
    use src = entry.Open()
    use ms = new MemoryStream()
    src.CopyTo(ms)
    ms.ToArray()

/// Build a deterministic ZIP archive with sorted ASCII paths and fixed DOS timestamp.
let buildDeterministicZip (entries: (string * byte[])[]) : byte[] =
    let sorted = Array.copy entries
    Array.Sort(sorted, fun (a, _) (b, _) -> compareAscii a b)
    use ms = new MemoryStream()
    do
        use zip = new ZipArchive(ms, ZipArchiveMode.Create, true)
        for (path, data) in sorted do
            let e = zip.CreateEntry(path, CompressionLevel.Optimal)
            e.LastWriteTime <- fixedZipTimestamp
            e.ExternalAttributes <- 0o100644 <<< 16
            use dst = e.Open()
            if data.Length > 0 then
                dst.Write(data, 0, data.Length)
    ms.ToArray()

/// Parse a '--native-so <relpath=host.so>' CLI specification.
let parseNativeOverlay (spec: string) : Result<NativeOverlaySpec, string> =
    if String.IsNullOrWhiteSpace(spec) then
        Error "Empty --native-so specification (expected <relpath=host.so>)"
    else
        let eqIdx = spec.IndexOf('=')
        if eqIdx <= 0 || eqIdx = spec.Length - 1 then
            Error (sprintf "Invalid --native-so specification '%s' (expected <relpath=host.so>)" spec)
        else
            let rel = spec.Substring(0, eqIdx).Trim()
            let host = spec.Substring(eqIdx + 1).Trim()
            match validateAssetPath rel with
            | Error m -> Error (sprintf "Invalid overlay relative path '%s': %s" rel m)
            | Ok () ->
                if host.Length = 0 then
                    Error (sprintf "Empty host file path in --native-so '%s'" spec)
                else
                    Ok { RelPath = rel; HostPath = host }

/// Serialize a deterministic Packages/1 manifest JSON describing the bundle,
/// index, digest, assets, sources, and any skipped native wheel entries.
let formatManifestJson
    (pkgName: string)
    (pkgVersion: string)
    (pkgDigestHex: string)
    (rpkBytes: byte[])
    (rpkiBytes: byte[])
    (assets: RpkAsset[])
    (elfAudits: Map<string, ElfAuditReport>)
    (sources: string[])
    (skippedMetaCount: int)
    (skippedNative: string[])
    : string =
    use ms = new MemoryStream()
    do
        let writerOpts = JsonWriterOptions(Indented = true)
        use w = new Utf8JsonWriter(ms, writerOpts)
        w.WriteStartObject()
        w.WriteString("schema", "rbt-os.packages/1")
        w.WriteString("format", Rpk1MagicStr)

        w.WriteStartObject("package")
        w.WriteString("name", pkgName)
        w.WriteString("version", pkgVersion)
        w.WriteString("provenance", "UntrustedArtifact")
        w.WriteString("digestHex", pkgDigestHex)
        w.WriteEndObject()

        w.WriteStartObject("index")
        w.WriteString("magic", RpkiMagicStr)
        w.WriteString("hashHiHex", sprintf "0x%016x" IndexHashHi)
        w.WriteString("hashLoHex", sprintf "0x%016x" IndexHashLo)
        w.WriteNumber("byteSize", rpkiBytes.Length)
        w.WriteString("sha256", sha256Hex rpkiBytes)
        w.WriteEndObject()

        w.WriteStartObject("bundle")
        w.WriteNumber("byteSize", rpkBytes.Length)
        w.WriteString("sha256", sha256Hex rpkBytes)
        w.WriteNumber("assetCount", assets.Length)
        w.WriteEndObject()

        w.WriteStartArray("assets")
        for a in assets do
            let d = describeAsset a
            w.WriteStartObject()
            w.WriteString("path", d.Path)
            w.WriteNumber("size", d.Size)
            w.WriteString("sha256", d.Sha256Hex)
            w.WriteString("hashHiHex", sprintf "0x%016x" d.HashHi)
            w.WriteString("hashLoHex", sprintf "0x%016x" d.HashLo)
            match Map.tryFind d.Path elfAudits with
            | Some report ->
                let s = toSummary report
                w.WriteStartObject("elfAudit")
                w.WriteString("elfType", s.ElfType)
                w.WriteNumber("machine", int s.Machine)
                w.WriteNumber("phnum", s.Phnum)
                w.WriteNumber("loadCount", s.LoadCount)
                w.WriteBoolean("hasDynamic", s.HasDynamic)
                w.WriteNumber("interpCount", s.InterpCount)
                w.WriteNumber("rweCount", s.RweCount)
                w.WriteBoolean("execStack", s.ExecStack)
                w.WriteBoolean("wxOk", s.WxOk)
                w.WriteEndObject()
            | None -> ()
            w.WriteEndObject()
        w.WriteEndArray()

        let sortedSources = Array.copy sources
        Array.Sort(sortedSources, compareAscii)
        w.WriteStartArray("sources")
        for src in sortedSources do
            w.WriteStringValue(src)
        w.WriteEndArray()

        w.WriteNumber("skippedMetadataCount", skippedMetaCount)

        let sortedSkipped = Array.copy skippedNative
        Array.Sort(sortedSkipped, compareAscii)
        w.WriteStartArray("skippedNativeEntries")
        for s in sortedSkipped do
            w.WriteStringValue(s)
        w.WriteEndArray()

        w.WriteEndObject()
    System.Text.Encoding.UTF8.GetString(ms.ToArray())

/// Audit ELF assets (optional) and finalize an RPK1 bundle + RPKI index + manifest JSON.
let finalizeBundle
    (opts: PackOptions)
    (rawAssets: RpkAsset[])
    (sources: string[])
    (skippedMetaCount: int)
    (skippedNative: string[])
    : Result<PackResult, string> =
    match normalizeAssets rawAssets with
    | Error m -> Error m
    | Ok sorted ->
        let mutable audits = Map.empty<string, ElfAuditReport>
        let mutable err: string option = None
        let mutable i = 0
        while err.IsNone && i < sorted.Length do
            let a = sorted.[i]
            if opts.AuditElfs && isElfAssetPath a.Path then
                match auditForPath a.Path a.Data with
                | Error m -> err <- Some (sprintf "ELF audit failed for '%s': %s" a.Path m)
                | Ok report -> audits <- Map.add a.Path report audits
            i <- i + 1
        match err with
        | Some msg -> Error msg
        | None ->
            match encodeRpk1 sorted, encodeRpkiIndex sorted, computePackageDigest opts.PackageName opts.PackageVersion sorted with
            | Error m, _, _ -> Error m
            | _, Error m, _ -> Error m
            | _, _, Error m -> Error m
            | Ok rpkBytes, Ok rpkiBytes, Ok digestHex ->
                let manifest =
                    formatManifestJson
                        opts.PackageName
                        opts.PackageVersion
                        digestHex
                        rpkBytes
                        rpkiBytes
                        sorted
                        audits
                        sources
                        skippedMetaCount
                        skippedNative
                Ok {
                    PackageName = opts.PackageName
                    PackageVersion = opts.PackageVersion
                    PackageDigestHex = digestHex
                    Rpk1Bytes = rpkBytes
                    RpkiIndexBytes = rpkiBytes
                    Assets = sorted
                    ElfAudits = audits
                    Sources = sources
                    SkippedMetadataCount = skippedMetaCount
                    SkippedNativeEntries = skippedNative
                    ManifestJson = manifest
                }

/// Recursively pack a directory into a deterministic RPK1 bundle.
let packDirectory (opts: PackOptions) (dirPath: string) : Result<PackResult, string> =
    if not (Directory.Exists(dirPath)) then
        Error (sprintf "Directory not found: '%s'" dirPath)
    else
        let rootFull = Path.GetFullPath(dirPath)
        let files = Directory.GetFiles(rootFull, "*", SearchOption.AllDirectories)
        if files.Length = 0 then
            Error (sprintf "Directory is empty: '%s'" dirPath)
        else
            let assets = ResizeArray<RpkAsset>()
            for f in files do
                let rel = Path.GetRelativePath(rootFull, f).Replace('\\', '/')
                let data = File.ReadAllBytes(f)
                assets.Add { Path = rel; Data = data }
            let srcName = Path.GetFileName(rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            finalizeBundle opts (assets.ToArray()) [| srcName |] 0 [||]

let private bytesEqual (a: byte[]) (b: byte[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable same = true
        let mutable i = 0
        while same && i < a.Length do
            if a.[i] <> b.[i] then same <- false
            i <- i + 1
        same

let private addArchiveEntry (dict: Dictionary<string, byte[]>) (sourceLabel: string) (relPath: string) (data: byte[]) : Result<unit, string> =
    match dict.TryGetValue(relPath) with
    | true, existing ->
        if bytesEqual existing data then
            Ok ()
        else
            Error (sprintf "Conflicting duplicate entry '%s' while reading '%s'" relPath sourceLabel)
    | false, _ ->
        dict.[relPath] <- data
        Ok ()

/// Pack one or more Python .whl and/or .NET .nupkg ZIP archives, overlaying
/// audited native .so/.elf extensions.
let packArchives
    (opts: PackOptions)
    (archivePaths: string[])
    (overlays: NativeOverlaySpec[])
    : Result<PackResult, string> =
    let pyEntries = Dictionary<string, byte[]>(StringComparer.Ordinal)
    let dotnetEntries = Dictionary<string, byte[]>(StringComparer.Ordinal)
    let skippedNative = HashSet<string>(StringComparer.Ordinal)
    let sources = ResizeArray<string>()
    let mutable skippedMeta = 0
    let mutable err: string option = None

    if not (isNull archivePaths) then
        let mutable ai = 0
        while err.IsNone && ai < archivePaths.Length do
            let archPath = archivePaths.[ai]
            if not (File.Exists(archPath)) then
                err <- Some (sprintf "Archive not found: '%s'" archPath)
            else
                let lower = archPath.ToLowerInvariant()
                let isWheel = lower.EndsWith(".whl")
                let isNupkg = lower.EndsWith(".nupkg")
                if not isWheel && not isNupkg then
                    err <- Some (sprintf "Unsupported archive extension (expected .whl or .nupkg): '%s'" archPath)
                else
                    let baseName = Path.GetFileName(archPath)
                    sources.Add(baseName)
                    try
                        use zip = ZipFile.OpenRead(archPath)
                        let mutable ei = 0
                        while err.IsNone && ei < zip.Entries.Count do
                            let entry = zip.Entries.[ei]
                            let clsRes =
                                if isWheel then classifyWheelEntry entry.FullName
                                else classifyNupkgEntry entry.FullName
                            match clsRes with
                            | Error m -> err <- Some (sprintf "In '%s': %s" baseName m)
                            | Ok SkipMetadata ->
                                if not (entry.FullName.EndsWith("/")) then
                                    skippedMeta <- skippedMeta + 1
                            | Ok (SkipNative nativePath) ->
                                skippedNative.Add(nativePath) |> ignore
                            | Ok (Include relPath) ->
                                let data = readAllEntryBytes entry
                                let target = if isWheel then pyEntries else dotnetEntries
                                match addArchiveEntry target baseName relPath data with
                                | Error m -> err <- Some m
                                | Ok () -> ()
                            ei <- ei + 1
                    with ex ->
                        err <- Some (sprintf "Failed to read archive '%s': %s" baseName ex.Message)
            ai <- ai + 1

    let assets = ResizeArray<RpkAsset>()

    if err.IsNone && pyEntries.Count > 0 then
        let pairs =
            pyEntries
            |> Seq.map (fun kv -> kv.Key, kv.Value)
            |> Seq.toArray
        let pyZip = buildDeterministicZip pairs
        assets.Add { Path = opts.PythonArchiveName; Data = pyZip }

    if err.IsNone && dotnetEntries.Count > 0 then
        let pairs =
            dotnetEntries
            |> Seq.map (fun kv -> kv.Key, kv.Value)
            |> Seq.toArray
        let dnZip = buildDeterministicZip pairs
        assets.Add { Path = opts.DotnetArchiveName; Data = dnZip }

    if err.IsNone && not (isNull overlays) then
        let seenOverlays = HashSet<string>(StringComparer.Ordinal)
        let mutable oi = 0
        while err.IsNone && oi < overlays.Length do
            let ov = overlays.[oi]
            match validateAssetPath ov.RelPath with
            | Error m -> err <- Some (sprintf "Invalid overlay path '%s': %s" ov.RelPath m)
            | Ok () ->
                if not (seenOverlays.Add(ov.RelPath)) then
                    err <- Some (sprintf "Duplicate --native-so overlay path '%s'" ov.RelPath)
                elif not (File.Exists(ov.HostPath)) then
                    err <- Some (sprintf "Overlay file not found: '%s'" ov.HostPath)
                else
                    let data = File.ReadAllBytes(ov.HostPath)
                    // Always audit overlaid native binaries regardless of AuditElfs flag.
                    match auditForPath ov.RelPath data with
                    | Error m -> err <- Some (sprintf "Native overlay '%s' failed ELF audit: %s" ov.RelPath m)
                    | Ok _ ->
                        sources.Add(Path.GetFileName(ov.HostPath))
                        assets.Add { Path = ov.RelPath; Data = data }
            oi <- oi + 1

    match err with
    | Some msg -> Error msg
    | None when assets.Count = 0 ->
        Error "No assets produced (provide at least one non-empty .whl/.nupkg or --native-so overlay)"
    | None ->
        let skippedArr =
            skippedNative
            |> Seq.toArray
        Array.Sort(skippedArr, compareAscii)
        finalizeBundle opts (assets.ToArray()) (sources.ToArray()) skippedMeta skippedArr

/// Strictly verify an RPK1 bundle against a Packages/1 manifest JSON.
let verifyBundleAgainstManifest (rpkBytes: byte[]) (bundle: RpkBundle) (manifestJson: string) : Result<unit, string> =
    try
        use doc = JsonDocument.Parse(manifestJson)
        let root = doc.RootElement
        let pkg = root.GetProperty("package")
        let pkgName = pkg.GetProperty("name").GetString()
        let pkgVer = pkg.GetProperty("version").GetString()
        let expectedDigest = pkg.GetProperty("digestHex").GetString().ToLowerInvariant()

        let bEl = root.GetProperty("bundle")
        let expectedSize = bEl.GetProperty("byteSize").GetInt64()
        let expectedBundleSha = bEl.GetProperty("sha256").GetString().ToLowerInvariant()
        let expectedCount = bEl.GetProperty("assetCount").GetInt32()

        let idxEl = root.GetProperty("index")
        let expectedIdxSha = idxEl.GetProperty("sha256").GetString().ToLowerInvariant()

        let actualSize = int64 rpkBytes.Length
        let actualBundleSha = sha256Hex rpkBytes

        if actualSize <> expectedSize then
            Error (sprintf "Bundle byteSize mismatch: expected %d, got %d" expectedSize actualSize)
        elif actualBundleSha <> expectedBundleSha then
            Error (sprintf "Bundle SHA-256 mismatch: expected %s, got %s" expectedBundleSha actualBundleSha)
        elif bundle.Assets.Length <> expectedCount then
            Error (sprintf "Bundle assetCount mismatch: expected %d, got %d" expectedCount bundle.Assets.Length)
        else
            match computePackageDigest pkgName pkgVer bundle.Assets with
            | Error m -> Error m
            | Ok actualDigest when actualDigest <> expectedDigest ->
                Error (sprintf "Package digestHex mismatch: expected %s, got %s" expectedDigest actualDigest)
            | Ok _ ->
                match encodeRpkiIndex bundle.Assets with
                | Error m -> Error m
                | Ok rpkiBytes ->
                    let actualIdxSha = sha256Hex rpkiBytes
                    if actualIdxSha <> expectedIdxSha then
                        Error (sprintf "RPKI index SHA-256 mismatch: expected %s, got %s" expectedIdxSha actualIdxSha)
                    else
                        let assetsEl = root.GetProperty("assets")
                        if assetsEl.GetArrayLength() <> bundle.Assets.Length then
                            Error (sprintf "Manifest assets array length mismatch: expected %d, got %d" bundle.Assets.Length (assetsEl.GetArrayLength()))
                        else
                            let mutable err: string option = None
                            let mutable i = 0
                            while err.IsNone && i < bundle.Assets.Length do
                                let a = bundle.Assets.[i]
                                let d = describeAsset a
                                let m = assetsEl.[i]
                                let mPath = m.GetProperty("path").GetString()
                                let mSize = m.GetProperty("size").GetInt64()
                                let mSha = m.GetProperty("sha256").GetString().ToLowerInvariant()
                                if d.Path <> mPath then
                                    err <- Some (sprintf "Asset[%d] path mismatch: expected '%s', got '%s'" i mPath d.Path)
                                elif d.Size <> mSize then
                                    err <- Some (sprintf "Asset '%s' size mismatch: expected %d, got %d" d.Path mSize d.Size)
                                elif d.Sha256Hex <> mSha then
                                    err <- Some (sprintf "Asset '%s' SHA-256 mismatch: expected %s, got %s" d.Path mSha d.Sha256Hex)
                                i <- i + 1
                            match err with
                            | Some msg -> Error msg
                            | None -> Ok ()
    with ex ->
        Error (sprintf "Invalid manifest JSON: %s" ex.Message)
