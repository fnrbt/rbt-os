#load "../os/rbo.fs"
#load "../os/managed_link.fs"
#load "../lib/storage/VfsScope.fs"
#load "../services/storage/block_lease.fs"
#load "../services/storage/block_pool.fs"
#load "../user/packages/packages.fs"
#load "../harness/probes/pkg_loader_probe.fs"

open System
open System.Text
open PkgLoaderProbe

let mutable passed = 0
let mutable failed = 0

let check (label: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" label

let ascii (s: string) = Encoding.ASCII.GetBytes s

printfn "=== 1. PkgLoaderProbe.runAll() (same path as KVM bootProbe) ==="
let summary = runAll ()
passed <- passed + summary.Passed
failed <- failed + summary.Failed
check "runAll zero failures" (summary.Failed = 0)
check "runAll ran >= 13 checks" (summary.Passed >= 13)

printfn "=== 2. Additional adversarial adapter & ZIP/PE/BEAM/JVM checks ==="
// ZIP parser rejects truncated input, missing EOCD, traversal, leading slash, backslash, and non-STORE compression.
check "zip empty rejected"
    (match parseZipStore [||] with LoadErr (BadFormat _) -> true | _ -> false)

let travZip = buildZipStore [| "a/../../etc/passwd", ascii "x" |]
check "zip dotdot traversal rejected"
    (match parseZipStore travZip with LoadErr (TraversalRejected _) -> true | _ -> false)

let absZip = buildZipStore [| "/etc/shadow", ascii "x" |]
check "zip leading slash rejected"
    (match parseZipStore absZip with LoadErr (TraversalRejected _) -> true | _ -> false)

let bsZip = buildZipStore [| "pkg\\evil.py", ascii "x" |]
check "zip backslash rejected"
    (match parseZipStore bsZip with LoadErr (TraversalRejected _) -> true | _ -> false)

// Patch compression method in both local header (+8) and central directory (+10) to DEFLATE (8).
let deflateZip = buildZipStore [| "ok.py", ascii "x" |]
deflateZip.[8] <- 8uy
let mutable cdIdx = -1
for i = 0 to deflateZip.Length - 4 do
    if deflateZip.[i] = 0x50uy && deflateZip.[i+1] = 0x4Buy && deflateZip.[i+2] = 0x01uy && deflateZip.[i+3] = 0x02uy then
        cdIdx <- i
check "located ZIP CD header" (cdIdx >= 0)
if cdIdx >= 0 then deflateZip.[cdIdx + 10] <- 8uy
check "zip non-STORE method rejected"
    (match parseZipStore deflateZip with LoadErr (BadFormat _) -> true | _ -> false)

// Extra Packages/1 multi-language edge cases:
let ram = BlockLease.createRamBackend 128
match Packages.createStore ram 8 with
| Packages.Err _ -> check "edge createStore" false
| Packages.Ok store ->
    let goodWhlNoPure =
        buildZipStore
            [| "x/__init__.py", ascii "X = 1\n"
               "x-1.0.dist-info/WHEEL", ascii "Wheel-Version: 1.0\nRoot-Is-Purelib: false\n" |]
    let whlNoMeta = buildZipStore [| "x/__init__.py", ascii "X = 1\n" |]
    let jarNoManifest = buildZipStore [| "demo/A.class", makeSyntheticJvmClass 65 1uy |]
    let jarBadMagic =
        buildZipStore
            [| "META-INF/MANIFEST.MF", ascii "Manifest-Version: 1.0\n"
               "demo/Bad.class", ascii "NOT_A_CLASS_FILE_AT_ALL" |]
    let jarBadVer =
        buildZipStore
            [| "META-INF/MANIFEST.MF", ascii "Manifest-Version: 1.0\n"
               "demo/Old.class", makeSyntheticJvmClass 99 1uy |]
    let badTpaTrav = ascii "Evil=../outside.dll\n"
    let badTpaSo = ascii "Evil=lib/native.so\n"
    let badTpaLine = ascii "no-equals-sign\n"

    match Packages.beginStage store "edge-pkg" "1.0.0" Packages.UntrustedArtifact [||] [||] with
    | Packages.Err _ -> check "edge beginStage" false
    | Packages.Ok st ->
        ignore (Packages.addAsset st "nonpure.whl" goodWhlNoPure)
        ignore (Packages.addAsset st "nometa.whl" whlNoMeta)
        ignore (Packages.addAsset st "nomanifest.jar" jarNoManifest)
        ignore (Packages.addAsset st "badmagic.jar" jarBadMagic)
        ignore (Packages.addAsset st "badver.jar" jarBadVer)
        ignore (Packages.addAsset st "bad-trav.tpa" badTpaTrav)
        ignore (Packages.addAsset st "bad-so.tpa" badTpaSo)
        ignore (Packages.addAsset st "bad-line.tpa" badTpaLine)
        ignore (Packages.addAsset st "trunc.beam" (ascii "FOR1\x00\x00\x00\x04BEAM"))
        ignore (Packages.addAsset st "bad-pe.tpa" (ascii "Bad=lib/bad.dll\n"))
        ignore (Packages.addAsset st "lib/bad.dll" (ascii "NOT-A-PE-DLL"))
        match Packages.commitStage st with
        | Packages.Err _ -> check "edge commitStage" false
        | Packages.Ok r ->
            ignore (Packages.bindProfile store "edge" [| r |])
            match Packages.delegateClosure store "edge" with
            | Packages.Err _ -> check "edge delegateClosure" false
            | Packages.Ok g ->
                match Packages.resolve g "edge-pkg" with
                | Packages.Err _ -> check "edge resolve" false
                | Packages.Ok v ->
                    check "py rejects Root-Is-Purelib: false"
                        (match openPyPureWheel v "nonpure.whl" true with LoadErr (NativeCodeRejected _) -> true | _ -> false)
                    check "py rejects missing WHEEL metadata"
                        (match openPyPureWheel v "nometa.whl" true with LoadErr MissingManifest -> true | _ -> false)
                    check "jvm rejects missing MANIFEST.MF"
                        (match openJvmJar v "nomanifest.jar" true with LoadErr MissingManifest -> true | _ -> false)
                    match openJvmJar v "badmagic.jar" true with
                    | LoadErr _ -> check "jvm open badmagic" false
                    | LoadOk ldr ->
                        check "jvm rejects non-CAFEBABE class"
                            (match jvmLoadClass ldr "demo.Bad" with LoadErr (BadFormat _) -> true | _ -> false)
                        releaseJvmJar ldr
                    match openJvmJar v "badver.jar" true with
                    | LoadErr _ -> check "jvm open badver" false
                    | LoadOk ldr ->
                        check "jvm rejects out-of-range class major version"
                            (match jvmLoadClass ldr "demo.Old" with LoadErr (BadFormat _) -> true | _ -> false)
                        releaseJvmJar ldr
                    check "dotnet rejects tpa traversal"
                        (match loadDotNetTpaClosure v "bad-trav.tpa" with LoadErr (TraversalRejected _) -> true | _ -> false)
                    check "dotnet rejects tpa .so entry"
                        (match loadDotNetTpaClosure v "bad-so.tpa" with LoadErr (NativeCodeRejected _) -> true | _ -> false)
                    check "dotnet rejects malformed tpa line"
                        (match loadDotNetTpaClosure v "bad-line.tpa" with LoadErr (BadFormat _) -> true | _ -> false)
                    check "dotnet rejects non-PE dll"
                        (match loadDotNetTpaClosure v "bad-pe.tpa" with LoadErr (BadFormat _) -> true | _ -> false)
                    check "erlang rejects truncated beam"
                        (match loadBeamModule v "trunc" "trunc.beam" with LoadErr (BadFormat _) -> true | _ -> false)

printfn "=== 3. bootProbe() smoke check ==="
bootProbe ()

printfn "PkgLoader tests: %d passed, %d failed" passed failed
if failed > 0 then exit 1
