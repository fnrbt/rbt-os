module RbtPkg.Tests.Program

open System
open System.Buffers.Binary
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open System.Text
open System.Text.Json
open RbtPkg.Rpk1Format
open RbtPkg.ElfAudit
open RbtPkg.WheelMapper

let mutable private passed = 0
let mutable private failed = 0

let private runTest (name: string) (fn: unit -> unit) =
    try
        fn ()
        passed <- passed + 1
        printfn "  [PASS] %s" name
    with ex ->
        failed <- failed + 1
        eprintfn "  [FAIL] %s: %s" name ex.Message

let private assertTrue (cond: bool) (msg: string) =
    if not cond then failwith msg

let private assertEq<'T when 'T : equality> (expected: 'T) (actual: 'T) (msg: string) =
    if expected <> actual then
        failwith (sprintf "%s (expected=%A, actual=%A)" msg expected actual)

let private assertOk<'T> (res: Result<'T, string>) (msg: string) : 'T =
    match res with
    | Ok v -> v
    | Error e -> failwith (sprintf "%s (unexpected Error: %s)" msg e)

let private assertErr<'T> (res: Result<'T, string>) (msg: string) : string =
    match res with
    | Ok v -> failwith (sprintf "%s (expected Error, got Ok %A)" msg v)
    | Error e -> e

let private withTempDir (fn: string -> unit) =
    let dir = Path.Combine(Path.GetTempPath(), "rbt-pkg-test-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(dir) |> ignore
    try
        fn dir
    finally
        if Directory.Exists(dir) then
            Directory.Delete(dir, true)

/// Synthesize a minimal, structurally valid ELF64 little-endian EM_X86_64 image
/// with caller-specified program headers.
let private makeSyntheticElf64 (eType: uint16) (phdrs: (uint32 * uint32) list) : byte[] =
    let ehdrSize = 64
    let phdrSize = 56
    let phnum = phdrs.Length
    let codeOff = ehdrSize + phnum * phdrSize
    let codeLen = 64
    let total = codeOff + codeLen
    let buf = Array.zeroCreate<byte> total
    // e_ident
    buf.[0] <- 0x7Fuy
    buf.[1] <- byte 'E'
    buf.[2] <- byte 'L'
    buf.[3] <- byte 'F'
    buf.[4] <- 2uy // ELFCLASS64
    buf.[5] <- 1uy // ELFDATA2LSB
    buf.[6] <- 1uy // EV_CURRENT
    // e_type, e_machine, e_version
    BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(16, 2), eType)
    BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(18, 2), EmX86_64)
    BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), 1u)
    // e_entry
    BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(24, 8), 0x1000UL)
    // e_phoff
    BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(32, 8), uint64 ehdrSize)
    // e_ehsize, e_phentsize, e_phnum
    BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(52, 2), uint16 ehdrSize)
    BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(54, 2), uint16 phdrSize)
    BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(56, 2), uint16 phnum)
    // program headers
    phdrs
    |> List.iteri (fun idx (pType, pFlags) ->
        let off = ehdrSize + idx * phdrSize
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off, 4), pType)
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + 4, 4), pFlags)
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 8, 8), uint64 codeOff)
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 16, 8), 0x1000UL * uint64 (idx + 1))
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 24, 8), 0x1000UL * uint64 (idx + 1))
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 32, 8), uint64 codeLen)
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 40, 8), uint64 codeLen)
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 48, 8), 0x1000UL))
    // Put a harmless ret instruction in the payload
    buf.[codeOff] <- 0xC3uy
    buf

let private writeZipArchive (path: string) (entries: (string * byte[]) list) =
    if File.Exists(path) then File.Delete(path)
    use fs = File.Create(path)
    use zip = new ZipArchive(fs, ZipArchiveMode.Create)
    for (name, data) in entries do
        let e = zip.CreateEntry(name, CompressionLevel.Optimal)
        use s = e.Open()
        if data.Length > 0 then
            s.Write(data, 0, data.Length)

let private listZipEntries (zipBytes: byte[]) : Set<string> =
    use ms = new MemoryStream(zipBytes)
    use zip = new ZipArchive(ms, ZipArchiveMode.Read)
    zip.Entries |> Seq.map (fun e -> e.FullName) |> Set.ofSeq

let private readZipEntry (zipBytes: byte[]) (name: string) : byte[] =
    use ms = new MemoryStream(zipBytes)
    use zip = new ZipArchive(ms, ZipArchiveMode.Read)
    let e = zip.GetEntry(name)
    assertTrue (not (isNull e)) (sprintf "Expected ZIP entry '%s' not found" name)
    use s = e.Open()
    use out = new MemoryStream()
    s.CopyTo(out)
    out.ToArray()

let private testPackDirDeterminism () =
    withTempDir (fun tmp ->
        let dirA = Path.Combine(tmp, "a")
        let dirB = Path.Combine(tmp, "b")
        Directory.CreateDirectory(Path.Combine(dirA, "sub")) |> ignore
        Directory.CreateDirectory(Path.Combine(dirB, "sub")) |> ignore

        // Write files in opposite orders across dirA and dirB.
        File.WriteAllText(Path.Combine(dirA, "z.txt"), "zeta")
        File.WriteAllText(Path.Combine(dirA, "a.txt"), "alpha")
        File.WriteAllBytes(Path.Combine(dirA, "sub", "bin.dat"), [| 1uy; 2uy; 3uy; 4uy |])

        File.WriteAllBytes(Path.Combine(dirB, "sub", "bin.dat"), [| 1uy; 2uy; 3uy; 4uy |])
        File.WriteAllText(Path.Combine(dirB, "a.txt"), "alpha")
        File.WriteAllText(Path.Combine(dirB, "z.txt"), "zeta")

        let opts = { defaultPackOptions with PackageName = "det-pkg"; PackageVersion = "2.1.0" }
        let resA = assertOk (packDirectory opts dirA) "packDirectory A"
        let resB = assertOk (packDirectory opts dirB) "packDirectory B"

        assertEq resA.Rpk1Bytes resB.Rpk1Bytes "RPK1 bytes must be deterministic"
        assertEq resA.RpkiIndexBytes resB.RpkiIndexBytes "RPKI index bytes must be deterministic"
        assertEq resA.PackageDigestHex resB.PackageDigestHex "Packages/1 digest must be deterministic"

        // Verify canonical ASCII sort order: a.txt < sub/bin.dat < z.txt
        let decoded = assertOk (decodeRpk1 resA.Rpk1Bytes) "decodeRpk1"
        let paths = decoded.Assets |> Array.map (fun a -> a.Path)
        assertEq [| "a.txt"; "sub/bin.dat"; "z.txt" |] paths "assets must be sorted canonically"

        // Verify RPK1 wire magic & count
        assertEq "RPK1" (Encoding.ASCII.GetString(resA.Rpk1Bytes, 0, 4)) "RPK1 magic"
        assertEq 3u (BinaryPrimitives.ReadUInt32LittleEndian(resA.Rpk1Bytes.AsSpan(4, 4))) "RPK1 asset count"

        // Verify RPKI wire magic, reserved hash constants, and entry fields
        assertEq 0x52504B3149445831UL IndexHashHi "IndexHashHi must match rbt_musl_crt0.c"
        assertEq 1UL IndexHashLo "IndexHashLo must match rbt_musl_crt0.c"
        assertEq "RPKI" (Encoding.ASCII.GetString(resA.RpkiIndexBytes, 0, 4)) "RPKI magic"
        assertOk (verifyBundleAgainstIndex decoded resA.RpkiIndexBytes) "verifyBundleAgainstIndex"
        assertOk (verifyBundleAgainstManifest resA.Rpk1Bytes decoded resA.ManifestJson) "verifyBundleAgainstManifest")

let private testRpkiHashParityWithPalProbe () =
    // Exact check that (hashHi, hashLo) matches os/pal_probe.fs:
    //   let digest = Packages.sha256Hex data
    //   parseHexI64 digest 0, parseHexI64 digest 16
    let payload = Encoding.ASCII.GetBytes("hello from packages-1")
    let hex = sha256Hex payload
    let expectedHi = Convert.ToUInt64(hex.Substring(0, 16), 16)
    let expectedLo = Convert.ToUInt64(hex.Substring(16, 16), 16)
    let (actualHi, actualLo) = sha256ToHashPair payload
    assertEq expectedHi actualHi "hashHi must match pal_probe.fs parseHexI64(digest, 0)"
    assertEq expectedLo actualLo "hashLo must match pal_probe.fs parseHexI64(digest, 16)"

    let rpki = assertOk (encodeRpkiIndex [| { Path = "hello.txt"; Data = payload } |]) "encodeRpkiIndex"
    // Check wire layout: "RPKI"(4) + count(4) + pathLen(4) + "hello.txt"(9) + hi(8 LE) + lo(8 LE) + size(8 LE)
    assertEq (4 + 4 + 4 + 9 + 24) rpki.Length "RPKI exact byte size"
    assertEq expectedHi (BinaryPrimitives.ReadUInt64LittleEndian(rpki.AsSpan(21, 8))) "RPKI wire hashHi LE"
    assertEq expectedLo (BinaryPrimitives.ReadUInt64LittleEndian(rpki.AsSpan(29, 8))) "RPKI wire hashLo LE"
    assertEq (int64 payload.Length) (BinaryPrimitives.ReadInt64LittleEndian(rpki.AsSpan(37, 8))) "RPKI wire size LE"

let private testPackageDigestParityWithOsPackages () =
    // Independently compute RBTPKG1 SHA-256 exactly as user/packages/packages.fs:computePackageDigest
    let assets = [|
        { Path = "b.txt"; Data = Encoding.ASCII.GetBytes("world") }
        { Path = "a.txt"; Data = Encoding.ASCII.GetBytes("hello") }
    |]
    let got = assertOk (computePackageDigest "pal-runtime" "1.0.0" assets) "computePackageDigest"
    use ms = new MemoryStream()
    let writeU32 (v: uint32) =
        let tmp = Array.zeroCreate<byte> 4
        BinaryPrimitives.WriteUInt32LittleEndian(tmp.AsSpan(), v)
        ms.Write(tmp, 0, 4)
    let writeStr (s: string) =
        writeU32 (uint32 s.Length)
        let b = Encoding.ASCII.GetBytes(s)
        ms.Write(b, 0, b.Length)
    writeStr "RBTPKG1"
    writeStr "pal-runtime"
    writeStr "1.0.0"
    writeU32 0u
    writeU32 0u
    writeU32 2u
    // sorted: a.txt then b.txt
    writeStr "a.txt"; writeU32 5u; ms.Write(Encoding.ASCII.GetBytes("hello"), 0, 5)
    writeStr "b.txt"; writeU32 5u; ms.Write(Encoding.ASCII.GetBytes("world"), 0, 5)
    let expected = Convert.ToHexStringLower(SHA256.HashData(ms.ToArray()))
    assertEq expected got "Packages/1 digest must match user/packages/packages.fs byte-for-byte"

let private testWheelPackingWithNativeSoOverlay () =
    withTempDir (fun tmp ->
        let whlPath = Path.Combine(tmp, "demo-1.0.0-py3-none-any.whl")
        let goodSoPath = Path.Combine(tmp, "_speedups.so")
        let goodSoBytes =
            makeSyntheticElf64 EtDyn [
                (1u, 5u) // PT_LOAD RX
                (1u, 6u) // PT_LOAD RW
                (2u, 6u) // PT_DYNAMIC RW
            ]
        File.WriteAllBytes(goodSoPath, goodSoBytes)

        writeZipArchive whlPath [
            ("demo/__init__.py", Encoding.UTF8.GetBytes("VALUE = 42\n"))
            ("demo/helper.py", Encoding.UTF8.GetBytes("def f(): return 1\n"))
            ("demo/__pycache__/helper.cpython-312.pyc", [| 0xDEuy; 0xADuy; 0xBEuy; 0xEFuy |])
            ("demo/_speedups.cpython-312-x86_64-linux-gnu.so", [| 0x7Fuy; 0x45uy; 0x4Cuy; 0x46uy |])
            ("demo-1.0.0.dist-info/METADATA", Encoding.UTF8.GetBytes("Name: demo\nVersion: 1.0.0\n"))
            ("demo-1.0.0.dist-info/RECORD", Encoding.UTF8.GetBytes("demo/__init__.py,,\n"))
            ("demo-1.0.0.dist-info/WHEEL", Encoding.UTF8.GetBytes("Wheel-Version: 1.0\n"))
            ("demo-1.0.0.data/purelib/demo_extra.py", Encoding.UTF8.GetBytes("EXTRA = True\n"))
            ("demo-1.0.0.data/scripts/demo-cli", Encoding.UTF8.GetBytes("#!/bin/sh\n"))
        ]

        let ov = assertOk (parseNativeOverlay (sprintf "demo/_speedups.so=%s" goodSoPath)) "parseNativeOverlay"
        let opts = { defaultPackOptions with PackageName = "demo"; PackageVersion = "1.0.0" }
        let res1 = assertOk (packArchives opts [| whlPath |] [| ov |]) "packArchives #1"
        let res2 = assertOk (packArchives opts [| whlPath |] [| ov |]) "packArchives #2"

        assertEq res1.Rpk1Bytes res2.Rpk1Bytes "wheel packing must be byte-deterministic"
        assertEq res1.ManifestJson res2.ManifestJson "manifest JSON must be deterministic"

        let decoded = assertOk (decodeRpk1 res1.Rpk1Bytes) "decodeRpk1 wheel bundle"
        assertEq 2 decoded.Assets.Length "expected demo/_speedups.so and python312.zip"
        assertEq [| "demo/_speedups.so"; "python312.zip" |] (decoded.Assets |> Array.map (fun a -> a.Path)) "asset paths"

        // Check overlay bytes match verbatim
        assertEq goodSoBytes decoded.Assets.[0].Data "overlaid .so bytes preserved"

        // Check python312.zip contains only filtered pure-python entries + remapped purelib
        let entries = listZipEntries decoded.Assets.[1].Data
        assertEq (Set.ofList [ "demo/__init__.py"; "demo/helper.py"; "demo_extra.py" ]) entries "filtered wheel entries"
        assertEq "VALUE = 42\n" (Encoding.UTF8.GetString(readZipEntry decoded.Assets.[1].Data "demo/__init__.py")) "demo/__init__.py content"

        // Check skipped metadata & native tracking
        assertEq 5 res1.SkippedMetadataCount "expected 5 skipped metadata entries (METADATA, RECORD, WHEEL, pycache .pyc, data/scripts)"
        assertEq [| "demo/_speedups.cpython-312-x86_64-linux-gnu.so" |] res1.SkippedNativeEntries "skipped host .so recorded"

        // Verify manifest JSON schema & integrity
        assertOk (verifyBundleAgainstManifest res1.Rpk1Bytes decoded res1.ManifestJson) "verify manifest"
        use doc = JsonDocument.Parse(res1.ManifestJson)
        assertEq "rbt-os.packages/1" (doc.RootElement.GetProperty("schema").GetString()) "manifest schema"
        assertTrue (res1.ElfAudits.ContainsKey("demo/_speedups.so")) "overlay must have ElfAudit record"
        assertEq 0 res1.ElfAudits.["demo/_speedups.so"].RweCount "overlay zero RWE"
        assertEq 0 res1.ElfAudits.["demo/_speedups.so"].InterpCount "overlay zero PT_INTERP")

let private testNupkgPacking () =
    withTempDir (fun tmp ->
        let nupkgPath = Path.Combine(tmp, "Demo.Lib.1.2.3.nupkg")
        writeZipArchive nupkgPath [
            ("[Content_Types].xml", Encoding.UTF8.GetBytes("<Types/>"))
            ("_rels/.rels", Encoding.UTF8.GetBytes("<Relationships/>"))
            ("package/services/metadata/core-properties/meta.psmdcp", Encoding.UTF8.GetBytes("<coreProperties/>"))
            ("Demo.Lib.nuspec", Encoding.UTF8.GetBytes("<package/>"))
            (".signature.p7s", [| 1uy; 2uy; 3uy |])
            ("lib/net10.0/Demo.Lib.dll", [| 0x4Duy; 0x5Auy; 0x90uy; 0x00uy |])
            ("lib/net10.0/Demo.Lib.xml", Encoding.UTF8.GetBytes("<doc/>"))
        ]
        let opts = { defaultPackOptions with PackageName = "demo-lib"; PackageVersion = "1.2.3" }
        let res = assertOk (packArchives opts [| nupkgPath |] [||]) "packArchives nupkg"
        let decoded = assertOk (decodeRpk1 res.Rpk1Bytes) "decodeRpk1 nupkg"
        assertEq 1 decoded.Assets.Length "expected assemblies.zip"
        assertEq "assemblies.zip" decoded.Assets.[0].Path "assemblies.zip path"
        let entries = listZipEntries decoded.Assets.[0].Data
        assertEq (Set.ofList [ "lib/net10.0/Demo.Lib.dll"; "lib/net10.0/Demo.Lib.xml" ]) entries "filtered nupkg entries"
        assertEq 5 res.SkippedMetadataCount "expected 5 skipped OPC/NuGet metadata entries"
        assertOk (verifyBundleAgainstManifest res.Rpk1Bytes decoded res.ManifestJson) "verify nupkg manifest")

let private testElfAuditRejectsViolations () =
    // 1. RWE PT_LOAD must be rejected (both directly and as --native-so overlay)
    withTempDir (fun tmp ->
        let whlPath = Path.Combine(tmp, "tiny-1.0.0-py3-none-any.whl")
        writeZipArchive whlPath [ ("tiny/__init__.py", Encoding.UTF8.GetBytes("x = 1\n")) ]

        let rweSoPath = Path.Combine(tmp, "evil_rwe.so")
        let rweSo = makeSyntheticElf64 EtDyn [ (1u, 7u) ] // PT_LOAD PF_R|PF_W|PF_X
        File.WriteAllBytes(rweSoPath, rweSo)

        let msg1 = assertErr (auditSharedObject rweSo) "RWE ELF must fail auditSharedObject"
        assertTrue (msg1.Contains("W^X") || msg1.Contains("RWE")) (sprintf "unexpected RWE error: %s" msg1)

        let ov = assertOk (parseNativeOverlay (sprintf "tiny/evil.so=%s" rweSoPath)) "parse overlay"
        let msg2 = assertErr (packArchives defaultPackOptions [| whlPath |] [| ov |]) "RWE overlay must fail packArchives"
        assertTrue (msg2.Contains("W^X") || msg2.Contains("RWE")) (sprintf "unexpected overlay RWE error: %s" msg2)

        // 2. PT_INTERP must be rejected
        let interpSo = makeSyntheticElf64 EtDyn [ (1u, 5u); (3u, 4u) ] // PT_LOAD RX + PT_INTERP
        let msg3 = assertErr (auditSharedObject interpSo) "PT_INTERP must fail auditSharedObject"
        assertTrue (msg3.Contains("PT_INTERP")) (sprintf "unexpected PT_INTERP error: %s" msg3)

        // 3. Executable PT_GNU_STACK must be rejected
        let execStackSo = makeSyntheticElf64 EtDyn [ (1u, 5u); (0x6474E551u, 7u) ] // PT_GNU_STACK RWE
        let msg4 = assertErr (auditSharedObject execStackSo) "exec PT_GNU_STACK must fail"
        assertTrue (msg4.Contains("PT_GNU_STACK")) (sprintf "unexpected PT_GNU_STACK error: %s" msg4)

        // 4. ET_EXEC rejected for .so, accepted for .elf
        let execBin = makeSyntheticElf64 EtExec [ (1u, 5u); (1u, 6u) ]
        let _ = assertErr (auditForPath "mod.so" execBin) "ET_EXEC must be rejected for .so"
        let _ = assertOk (auditForPath "app.elf" execBin) "ET_EXEC must be accepted for .elf"

        // 5. Truncated / bad magic rejected
        let _ = assertErr (auditSharedObject [| 1uy; 2uy; 3uy |]) "truncated ELF must fail"
        let _ = assertErr (auditSharedObject (Array.zeroCreate<byte> 128)) "zeroed ELF must fail"
        ())

let private testBitFlipCorruptionDetection () =
    let assets = [|
        { Path = "alpha.txt"; Data = Encoding.UTF8.GetBytes("immutable payload alpha") }
        { Path = "beta.bin"; Data = Array.init 1024 (fun i -> byte (i % 251)) }
    |]
    let rpk = assertOk (encodeRpk1 assets) "encodeRpk1"
    let rpki = assertOk (encodeRpkiIndex assets) "encodeRpkiIndex"
    let decoded = assertOk (decodeRpk1 rpk) "decodeRpk1"
    let digest = assertOk (computePackageDigest "corrupt-test" "1.0.0" assets) "digest"
    let manifest = formatManifestJson "corrupt-test" "1.0.0" digest rpk rpki decoded.Assets Map.empty [| "mem" |] 0 [||]

    assertOk (verifyBundleAgainstIndex decoded rpki) "clean index verify"
    assertOk (verifyBundleAgainstManifest rpk decoded manifest) "clean manifest verify"

    // Bit flip in magic byte
    let badMagic = Array.copy rpk
    badMagic.[0] <- badMagic.[0] ^^^ 0x01uy
    let _ = assertErr (decodeRpk1 badMagic) "magic bit flip must fail decodeRpk1"

    // Bit flip in payload byte of beta.bin
    let badPayload = Array.copy rpk
    let flipIdx = badPayload.Length - 17
    badPayload.[flipIdx] <- badPayload.[flipIdx] ^^^ 0x01uy
    let decodedBad = assertOk (decodeRpk1 badPayload) "structural decode still passes on payload bit flip"
    let idxErr = assertErr (verifyBundleAgainstIndex decodedBad rpki) "payload bit flip must fail RPKI SHA-256 verify"
    assertTrue (idxErr.Contains("SHA-256")) (sprintf "expected SHA-256 mismatch, got: %s" idxErr)
    let manErr = assertErr (verifyBundleAgainstManifest badPayload decodedBad manifest) "payload bit flip must fail manifest verify"
    assertTrue (manErr.Contains("SHA-256")) (sprintf "expected SHA-256 mismatch, got: %s" manErr)

    // Trailing byte must be rejected
    let withTrailer = Array.append rpk [| 0uy |]
    let trErr = assertErr (decodeRpk1 withTrailer) "trailing byte must fail decodeRpk1"
    assertTrue (trErr.Contains("trailing")) (sprintf "expected trailing error, got: %s" trErr)

    // Path traversal / invalid path rejections
    for badPath in [ "../escape"; "/abs/path"; "a//b"; "a\\b"; "dir/"; String('a', 256) ] do
        let _ = assertErr (validateAssetPath badPath) (sprintf "bad path '%s' must be rejected" badPath)
        ()

let private testRealDjangoPillowBundle () =
    let bundlePath = "/home/dave/Dev/rbt-os/.cache/cpython-dyn/django-pillow.rpk1"
    if not (File.Exists(bundlePath)) then
        printfn "  [SKIP] real django-pillow.rpk1 not present at %s" bundlePath
    else
        let raw = File.ReadAllBytes(bundlePath)
        let bundle = assertOk (decodeRpk1 raw) "decodeRpk1 django-pillow.rpk1"
        assertTrue (bundle.Assets.Length >= 3) (sprintf "expected >=3 assets, got %d" bundle.Assets.Length)

        // Build and verify RPKI index
        let rpki = assertOk (encodeRpkiIndex bundle.Assets) "encodeRpkiIndex django-pillow"
        assertOk (verifyBundleAgainstIndex bundle rpki) "verifyBundleAgainstIndex django-pillow"

        // Audit all real embedded .so assets with ElfAudit
        let mutable soCount = 0
        let mutable zipCount = 0
        for a in bundle.Assets do
            if isElfAssetPath a.Path then
                let report = assertOk (auditForPath a.Path a.Data) (sprintf "ElfAudit real asset %s" a.Path)
                assertEq EtDyn report.ElfType (sprintf "%s must be ET_DYN" a.Path)
                assertEq EmX86_64 report.Machine (sprintf "%s must be EM_X86_64" a.Path)
                assertEq 0 report.RweCount (sprintf "%s must have 0 RWE segments" a.Path)
                assertEq 0 report.InterpCount (sprintf "%s must have 0 PT_INTERP segments" a.Path)
                assertTrue (not report.ExecStack) (sprintf "%s must not have executable stack" a.Path)
                soCount <- soCount + 1
            elif a.Path.EndsWith(".zip") then
                use ms = new MemoryStream(a.Data)
                use zip = new ZipArchive(ms, ZipArchiveMode.Read)
                assertTrue (zip.Entries.Count > 10) (sprintf "%s should contain stdlib/packages entries" a.Path)
                zipCount <- zipCount + 1
        assertTrue (soCount >= 2) (sprintf "expected >=2 real .so assets audited, got %d" soCount)
        assertTrue (zipCount >= 1) (sprintf "expected >=1 .zip asset verified, got %d" zipCount)

        // Round-trip encode -> decode preserves every asset byte-for-byte
        let reencoded = assertOk (encodeRpk1 bundle.Assets) "reencode django-pillow assets"
        let redecoded = assertOk (decodeRpk1 reencoded) "redecode django-pillow assets"
        assertEq bundle.Assets.Length redecoded.Assets.Length "round-trip asset count"
        for a in bundle.Assets do
            let matchAsset = redecoded.Assets |> Array.find (fun x -> x.Path = a.Path)
            assertEq (sha256Hex a.Data) (sha256Hex matchAsset.Data) (sprintf "round-trip sha256 for %s" a.Path)

        // Bit flip detection on a copy of the real bundle
        let flipped = Array.copy raw
        flipped.[flipped.Length - 100] <- flipped.[flipped.Length - 100] ^^^ 0x80uy
        let flippedBundle = assertOk (decodeRpk1 flipped) "decode flipped real bundle"
        let _ = assertErr (verifyBundleAgainstIndex flippedBundle rpki) "flipped real bundle must fail RPKI verification"
        ()

let private testCliEndToEnd () =
    withTempDir (fun tmp ->
        let whl = Path.Combine(tmp, "pkg-0.1.0-py3-none-any.whl")
        let soFile = Path.Combine(tmp, "native.so")
        let outRpk = Path.Combine(tmp, "out", "bundle.rpk1")
        let outMan = Path.Combine(tmp, "out", "bundle.manifest.json")
        let outIdx = Path.Combine(tmp, "out", "bundle.rpki")
        let flippedRpk = Path.Combine(tmp, "out", "flipped.rpk1")

        writeZipArchive whl [
            ("pkg/__init__.py", Encoding.UTF8.GetBytes("ok = True\n"))
            ("pkg-0.1.0.dist-info/METADATA", Encoding.UTF8.GetBytes("Name: pkg\n"))
        ]
        File.WriteAllBytes(soFile, makeSyntheticElf64 EtDyn [ (1u, 5u); (1u, 6u) ])

        let rc1 =
            RbtPkg.Program.main [|
                "pack-wheel"
                whl
                "--native-so"; sprintf "pkg/native.so=%s" soFile
                "--name"; "cli-test"
                "--version"; "0.1.0"
                "--manifest"; outMan
                "--index"; outIdx
                outRpk
            |]
        assertEq 0 rc1 "CLI pack-wheel exit code"
        assertTrue (File.Exists(outRpk) && File.Exists(outMan) && File.Exists(outIdx)) "CLI outputs created"

        let rc2 = RbtPkg.Program.main [| "inspect"; outRpk |]
        assertEq 0 rc2 "CLI inspect exit code"

        let rc3 = RbtPkg.Program.main [| "verify"; outRpk; "--manifest"; outMan; "--index"; outIdx |]
        assertEq 0 rc3 "CLI verify exit code"

        // Flip 1 byte in bundle payload -> CLI verify must fail!
        let badBytes = File.ReadAllBytes(outRpk)
        badBytes.[badBytes.Length - 1] <- badBytes.[badBytes.Length - 1] ^^^ 0x01uy
        File.WriteAllBytes(flippedRpk, badBytes)

        let rc4 = RbtPkg.Program.main [| "verify"; flippedRpk; "--manifest"; outMan |]
        assertTrue (rc4 <> 0) "CLI verify --manifest must reject bit-flipped bundle"

        let rc5 = RbtPkg.Program.main [| "verify"; flippedRpk; "--index"; outIdx |]
        assertTrue (rc5 <> 0) "CLI verify --index must reject bit-flipped bundle")

[<EntryPoint>]
let main _ =
    printfn "Running rbt-pkg test suite..."
    runTest "pack-dir determinism & canonical sorting" testPackDirDeterminism
    runTest "RPKI hashHi/hashLo parity with os/pal_probe.fs" testRpkiHashParityWithPalProbe
    runTest "Packages/1 RBTPKG1 digest parity with user/packages/packages.fs" testPackageDigestParityWithOsPackages
    runTest "wheel (.whl) packing + native .so overlay + metadata filtering" testWheelPackingWithNativeSoOverlay
    runTest ".NET (.nupkg) packing + metadata filtering" testNupkgPacking
    runTest "ElfAudit rejects RWE, PT_INTERP, exec PT_GNU_STACK, ET_EXEC-as-so" testElfAuditRejectsViolations
    runTest "bit-flip SHA-256 & structural corruption detection" testBitFlipCorruptionDetection
    runTest "real django-pillow.rpk1 bundle verification & ELF audit" testRealDjangoPillowBundle
    runTest "CLI end-to-end pack-wheel / inspect / verify" testCliEndToEnd

    printfn "Result: %d passed, %d failed" passed failed
    if failed > 0 then 1 else 0
