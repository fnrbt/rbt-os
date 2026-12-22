module RbtPkg.Program

open System
open System.IO
open RbtPkg.Rpk1Format
open RbtPkg.ElfAudit
open RbtPkg.WheelMapper

let private printUsage () =
    eprintfn "rbt-pkg — Content-addressed Packages/1 (.rpk1) builder & Python/.NET wheel mapper"
    eprintfn ""
    eprintfn "Usage:"
    eprintfn "  rbt-pkg pack-dir <dir> [--name <n>] [--version <v>] [--manifest <out.json>] [--index <out.rpki>] [--no-elf-audit] <out.rpk1>"
    eprintfn "  rbt-pkg pack-wheel <whl|nupkg>... [--native-so <rel=path>...] [--archive-name <name.zip>] [--name <n>] [--version <v>] [--manifest <out.json>] [--index <out.rpki>] <out.rpk1>"
    eprintfn "  rbt-pkg inspect <file.rpk1> [--name <n>] [--version <v>]"
    eprintfn "  rbt-pkg verify <file.rpk1> [--manifest <file.json>] [--index <file.rpki>] [--sha256 <hex>] [--no-elf-audit]"

let private ensureParentDir (path: string) =
    let dir = Path.GetDirectoryName(Path.GetFullPath(path))
    if not (String.IsNullOrEmpty(dir)) && not (Directory.Exists(dir)) then
        Directory.CreateDirectory(dir) |> ignore

let private writeOutputs (res: PackResult) (outRpk1: string) (manifestPath: string option) (indexPath: string option) =
    ensureParentDir outRpk1
    File.WriteAllBytes(outRpk1, res.Rpk1Bytes)
    match manifestPath with
    | Some mp ->
        ensureParentDir mp
        File.WriteAllText(mp, res.ManifestJson)
    | None -> ()
    match indexPath with
    | Some ip ->
        ensureParentDir ip
        File.WriteAllBytes(ip, res.RpkiIndexBytes)
    | None -> ()

let private requireArg (args: string[]) (idx: int) (flag: string) : Result<string, string> =
    if idx >= args.Length then
        Error (sprintf "Missing value for %s" flag)
    else
        Ok args.[idx]

let private cmdPackDir (args: string[]) : int =
    let positionals = ResizeArray<string>()
    let mutable opts = defaultPackOptions
    let mutable manifestPath: string option = None
    let mutable indexPath: string option = None
    let mutable err: string option = None
    let mutable i = 0
    while err.IsNone && i < args.Length do
        match args.[i] with
        | "--name" ->
            match requireArg args (i + 1) "--name" with
            | Ok v -> opts <- { opts with PackageName = v }; i <- i + 2
            | Error m -> err <- Some m
        | "--version" ->
            match requireArg args (i + 1) "--version" with
            | Ok v -> opts <- { opts with PackageVersion = v }; i <- i + 2
            | Error m -> err <- Some m
        | "--manifest" ->
            match requireArg args (i + 1) "--manifest" with
            | Ok v -> manifestPath <- Some v; i <- i + 2
            | Error m -> err <- Some m
        | "--index" ->
            match requireArg args (i + 1) "--index" with
            | Ok v -> indexPath <- Some v; i <- i + 2
            | Error m -> err <- Some m
        | "--no-elf-audit" ->
            opts <- { opts with AuditElfs = false }
            i <- i + 1
        | flag when flag.StartsWith("--") ->
            err <- Some (sprintf "Unknown flag: %s" flag)
        | pos ->
            positionals.Add(pos)
            i <- i + 1

    match err with
    | Some msg ->
        eprintfn "error: %s" msg
        1
    | None when positionals.Count <> 2 ->
        eprintfn "error: pack-dir expects <dir> <out.rpk1> (got %d positional args)" positionals.Count
        1
    | None ->
        let dirPath = positionals.[0]
        let outPath = positionals.[1]
        match packDirectory opts dirPath with
        | Error msg ->
            eprintfn "error: %s" msg
            1
        | Ok res ->
            writeOutputs res outPath manifestPath indexPath
            printfn "wrote %s (%d bytes, %d assets, sha256=%s, pkg-digest=%s)"
                outPath res.Rpk1Bytes.Length res.Assets.Length (sha256Hex res.Rpk1Bytes) res.PackageDigestHex
            0

let private cmdPackWheel (args: string[]) : int =
    let positionals = ResizeArray<string>()
    let overlays = ResizeArray<NativeOverlaySpec>()
    let mutable opts = defaultPackOptions
    let mutable manifestPath: string option = None
    let mutable indexPath: string option = None
    let mutable err: string option = None
    let mutable i = 0
    while err.IsNone && i < args.Length do
        match args.[i] with
        | "--native-so" ->
            match requireArg args (i + 1) "--native-so" with
            | Error m -> err <- Some m
            | Ok spec ->
                match parseNativeOverlay spec with
                | Ok ov -> overlays.Add(ov); i <- i + 2
                | Error m -> err <- Some m
        | "--archive-name" ->
            match requireArg args (i + 1) "--archive-name" with
            | Ok v -> opts <- { opts with PythonArchiveName = v }; i <- i + 2
            | Error m -> err <- Some m
        | "--dotnet-archive-name" ->
            match requireArg args (i + 1) "--dotnet-archive-name" with
            | Ok v -> opts <- { opts with DotnetArchiveName = v }; i <- i + 2
            | Error m -> err <- Some m
        | "--name" ->
            match requireArg args (i + 1) "--name" with
            | Ok v -> opts <- { opts with PackageName = v }; i <- i + 2
            | Error m -> err <- Some m
        | "--version" ->
            match requireArg args (i + 1) "--version" with
            | Ok v -> opts <- { opts with PackageVersion = v }; i <- i + 2
            | Error m -> err <- Some m
        | "--manifest" ->
            match requireArg args (i + 1) "--manifest" with
            | Ok v -> manifestPath <- Some v; i <- i + 2
            | Error m -> err <- Some m
        | "--index" ->
            match requireArg args (i + 1) "--index" with
            | Ok v -> indexPath <- Some v; i <- i + 2
            | Error m -> err <- Some m
        | flag when flag.StartsWith("--") ->
            err <- Some (sprintf "Unknown flag: %s" flag)
        | pos ->
            positionals.Add(pos)
            i <- i + 1

    match err with
    | Some msg ->
        eprintfn "error: %s" msg
        1
    | None when positionals.Count < 2 ->
        eprintfn "error: pack-wheel expects at least <whl|nupkg> <out.rpk1>"
        1
    | None ->
        let outPath = positionals.[positionals.Count - 1]
        let archives =
            positionals
            |> Seq.take (positionals.Count - 1)
            |> Seq.toArray
        match packArchives opts archives (overlays.ToArray()) with
        | Error msg ->
            eprintfn "error: %s" msg
            1
        | Ok res ->
            writeOutputs res outPath manifestPath indexPath
            printfn "wrote %s (%d bytes, %d assets, sha256=%s, pkg-digest=%s, skipped-meta=%d, skipped-native=%d)"
                outPath res.Rpk1Bytes.Length res.Assets.Length (sha256Hex res.Rpk1Bytes) res.PackageDigestHex
                res.SkippedMetadataCount res.SkippedNativeEntries.Length
            0

let private cmdInspect (args: string[]) : int =
    let positionals = ResizeArray<string>()
    let mutable pkgName = DefaultPackageName
    let mutable pkgVer = DefaultPackageVersion
    let mutable err: string option = None
    let mutable i = 0
    while err.IsNone && i < args.Length do
        match args.[i] with
        | "--name" ->
            match requireArg args (i + 1) "--name" with
            | Ok v -> pkgName <- v; i <- i + 2
            | Error m -> err <- Some m
        | "--version" ->
            match requireArg args (i + 1) "--version" with
            | Ok v -> pkgVer <- v; i <- i + 2
            | Error m -> err <- Some m
        | flag when flag.StartsWith("--") ->
            err <- Some (sprintf "Unknown flag: %s" flag)
        | pos ->
            positionals.Add(pos)
            i <- i + 1

    match err with
    | Some msg -> eprintfn "error: %s" msg; 1
    | None when positionals.Count <> 1 ->
        eprintfn "error: inspect expects <file.rpk1>"
        1
    | None ->
        let path = positionals.[0]
        if not (File.Exists(path)) then
            eprintfn "error: file not found: %s" path
            1
        else
            let raw = File.ReadAllBytes(path)
            match decodeRpk1 raw with
            | Error msg ->
                eprintfn "error: %s" msg
                1
            | Ok bundle ->
                let digestStr =
                    match computePackageDigest pkgName pkgVer bundle.Assets with
                    | Ok d -> d
                    | Error m -> sprintf "<error: %s>" m
                let idxInfo =
                    match encodeRpkiIndex bundle.Assets with
                    | Ok idxBytes -> sprintf "%d bytes, sha256=%s" idxBytes.Length (sha256Hex idxBytes)
                    | Error m -> sprintf "<error: %s>" m
                printfn "bundle:     %s" path
                printfn "size:       %d bytes" raw.Length
                printfn "sha256:     %s" (sha256Hex raw)
                printfn "pkg-digest: %s (%s %s)" digestStr pkgName pkgVer
                printfn "rpki-index: %s (lookup=0x%016x:0x%016x)" idxInfo IndexHashHi IndexHashLo
                printfn "assets:     %d" bundle.Assets.Length
                for a in bundle.Assets do
                    let d = describeAsset a
                    printfn "  - %s (%d bytes, sha256=%s, hi=0x%016x, lo=0x%016x)"
                        d.Path d.Size d.Sha256Hex d.HashHi d.HashLo
                    if isElfAssetPath d.Path then
                        match auditForPath d.Path a.Data with
                        | Ok report ->
                            let segs =
                                report.LoadSegments
                                |> Array.map (fun s -> sprintf "PT_LOAD[%d]=%s@0x%x" s.Index (formatFlags s) s.Vaddr)
                                |> String.concat ", "
                            printfn "      elf: OK (%s, phnum=%d, %s, interp=%d, rwe=%d)"
                                (formatElfType report.ElfType) report.Phnum segs report.InterpCount report.RweCount
                        | Error m ->
                            printfn "      elf: FAIL (%s)" m
                0

let private cmdVerify (args: string[]) : int =
    let positionals = ResizeArray<string>()
    let mutable manifestPath: string option = None
    let mutable indexPath: string option = None
    let mutable expectedSha: string option = None
    let mutable auditElfs = true
    let mutable err: string option = None
    let mutable i = 0
    while err.IsNone && i < args.Length do
        match args.[i] with
        | "--manifest" ->
            match requireArg args (i + 1) "--manifest" with
            | Ok v -> manifestPath <- Some v; i <- i + 2
            | Error m -> err <- Some m
        | "--index" ->
            match requireArg args (i + 1) "--index" with
            | Ok v -> indexPath <- Some v; i <- i + 2
            | Error m -> err <- Some m
        | "--sha256" ->
            match requireArg args (i + 1) "--sha256" with
            | Ok v -> expectedSha <- Some (v.ToLowerInvariant()); i <- i + 2
            | Error m -> err <- Some m
        | "--no-elf-audit" ->
            auditElfs <- false
            i <- i + 1
        | flag when flag.StartsWith("--") ->
            err <- Some (sprintf "Unknown flag: %s" flag)
        | pos ->
            positionals.Add(pos)
            i <- i + 1

    match err with
    | Some msg -> eprintfn "error: %s" msg; 1
    | None when positionals.Count <> 1 ->
        eprintfn "error: verify expects <file.rpk1>"
        1
    | None ->
        let path = positionals.[0]
        if not (File.Exists(path)) then
            eprintfn "error: file not found: %s" path
            1
        else
            let raw = File.ReadAllBytes(path)
            let actualSha = sha256Hex raw
            let shaOk =
                match expectedSha with
                | Some exp when exp <> actualSha ->
                    Error (sprintf "Bundle SHA-256 mismatch: expected %s, got %s" exp actualSha)
                | _ -> Ok ()
            let verifyRes =
                shaOk
                |> Result.bind (fun () -> decodeRpk1 raw)
                |> Result.bind (fun bundle ->
                    encodeRpkiIndex bundle.Assets
                    |> Result.bind (fun idxBytes -> verifyBundleAgainstIndex bundle idxBytes)
                    |> Result.map (fun () -> bundle))
                |> Result.bind (fun bundle ->
                    match indexPath with
                    | None -> Ok bundle
                    | Some ip ->
                        if not (File.Exists(ip)) then
                            Error (sprintf "Index file not found: %s" ip)
                        else
                            let idxRaw = File.ReadAllBytes(ip)
                            verifyBundleAgainstIndex bundle idxRaw
                            |> Result.map (fun () -> bundle))
                |> Result.bind (fun bundle ->
                    match manifestPath with
                    | None -> Ok bundle
                    | Some mp ->
                        if not (File.Exists(mp)) then
                            Error (sprintf "Manifest file not found: %s" mp)
                        else
                            let mJson = File.ReadAllText(mp)
                            verifyBundleAgainstManifest raw bundle mJson
                            |> Result.map (fun () -> bundle))
                |> Result.bind (fun bundle ->
                    if not auditElfs then Ok bundle
                    else
                        let mutable elfErr: string option = None
                        let mutable ei = 0
                        while elfErr.IsNone && ei < bundle.Assets.Length do
                            let a = bundle.Assets.[ei]
                            if isElfAssetPath a.Path then
                                match auditForPath a.Path a.Data with
                                | Error m -> elfErr <- Some (sprintf "ELF audit failed for '%s': %s" a.Path m)
                                | Ok _ -> ()
                            ei <- ei + 1
                        match elfErr with
                        | Some m -> Error m
                        | None -> Ok bundle)
            match verifyRes with
            | Error msg ->
                eprintfn "VERIFY FAIL: %s" msg
                1
            | Ok bundle ->
                printfn "VERIFY OK: %s (%d bytes, %d assets, sha256=%s)"
                    path raw.Length bundle.Assets.Length actualSha
                0

[<EntryPoint>]
let main (argv: string[]) : int =
    if argv.Length = 0 then
        printUsage ()
        1
    else
        match argv.[0] with
        | "pack-dir" -> cmdPackDir (argv.[1..])
        | "pack-wheel" -> cmdPackWheel (argv.[1..])
        | "inspect" -> cmdInspect (argv.[1..])
        | "verify" -> cmdVerify (argv.[1..])
        | "-h" | "--help" | "help" ->
            printUsage ()
            0
        | other ->
            eprintfn "error: unknown command '%s'" other
            printUsage ()
            1
