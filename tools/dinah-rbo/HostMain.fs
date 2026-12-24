module DinahRbo.HostMain

open System
open System.IO
open Js.Asm
open Js.Asm.AotObject
open Js.IR.CompileTarget
open Js.Native
open Dinah.Engine
open DynRbo
open Ring0Dinah

let private packBundle (outPath: string) (modules: byte[][]) =
    let dir = Path.GetDirectoryName outPath
    if not (String.IsNullOrEmpty dir) then Directory.CreateDirectory dir |> ignore
    use ms = new MemoryStream()
    use bw = new BinaryWriter(ms)
    bw.Write(System.Text.Encoding.ASCII.GetBytes("RDRB0001"))
    bw.Write(modules.Length)
    for m in modules do bw.Write(m.Length)
    for m in modules do bw.Write(m)
    File.WriteAllBytes(outPath, ms.ToArray())

let private compileFsLib (srcPath: string) (exports: string list) : AotModule =
    let opts =
        { AotFrontDoor.defaultOptions [ srcPath ] "main" with
            DynamicRbo = true
            ExtraExports = exports }
    AotFrontDoor.compile opts

let private buildRuntimeModule (allMods: AotModule list) : AotModule =
    AotFrontDoor.installPacks ()
    let defined = allMods |> Seq.collect (fun m -> m.Symbols) |> Seq.map (fun s -> s.Name) |> Set.ofSeq
    let undefs =
        allMods
        |> List.collect AotFrontDoor.undefinedSymbols
        |> List.distinct
        |> List.filter (fun s -> not (defined.Contains s) && Js.Runtime.NativeBuiltins.isDefined s)
    let forced = [ "rt_heap_window_init"; "gc_collect" ] |> List.filter Js.Runtime.NativeBuiltins.isDefined
    let roots = Set.ofList (undefs @ forced)
    let opts = AotFrontDoor.defaultOptions [] "main"
    Js.Runtime.NativeBuiltins.compileAotRoots roots "fsharp-runtime" (AotFrontDoor.aotOptions opts)

let private dumpSymbols (label: string) (m: AotModule) =
    let exps = m.Symbols |> Array.filter (fun s -> s.IsExported && s.Section = ".text") |> Array.map (fun s -> s.Name)
    printfn "  %s: text=%dB rodata=%dB data=%dB exports=%A" label m.Text.Length m.Rodata.Length m.Data.Length exps

let private fail msg =
    eprintfn "[DINAH-RBO-HOST] FAIL: %s" msg
    exit 1

[<EntryPoint>]
let main _argv =
    let repoRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", ".."))
    let toolsDir = Path.Combine(repoRoot, "tools", "dinah-rbo")
    let outDir = Path.Combine(repoRoot, ".cache", "dinah-rbo-probe")
    Directory.CreateDirectory outDir |> ignore

    printfn "[DINAH-RBO-HOST] compiling dynamic .rbo modules..."
    let stubsMod = AotFrontDoor.kernelRuntime ()
    let dinahRtMod = compileRuntimeToAotModule Target.X64
    let fsLib1Mod =
        compileFsLib (Path.Combine(toolsDir, "FSharpDinahLib.fs")) [ "fib"; "byteChecksum"; "reverseUpper"; "concatRepeat" ]
    let fsLib2Mod =
        compileFsLib (Path.Combine(toolsDir, "FSharpDinahLib2.fs")) [ "tagWrap" ]
    let probe1Src = File.ReadAllText(Path.Combine(toolsDir, "probe1.dinah"))
    let probe2Src = File.ReadAllText(Path.Combine(toolsDir, "probe2.dinah"))
    let probe1Mod = compileUnitToDynamicRbo Target.X64 "probe1.dinah" probe1Src
    let probe2Mod = compileUnitToDynamicRbo Target.X64 "probe2.dinah" probe2Src
    let runtimeMod = buildRuntimeModule [ stubsMod; dinahRtMod; fsLib1Mod; fsLib2Mod; probe1Mod; probe2Mod ]

    dumpSymbols "Stubs" stubsMod
    dumpSymbols "Runtime" runtimeMod
    dumpSymbols "DinahRuntime" dinahRtMod
    dumpSymbols "FSharpDinahLib" fsLib1Mod
    dumpSymbols "FSharpDinahLib2" fsLib2Mod
    dumpSymbols "probe1" probe1Mod
    dumpSymbols "probe2" probe2Mod

    let stubs = writeModule stubsMod
    let runtime = writeModule runtimeMod
    let dinahRt = writeModule dinahRtMod
    let fsLib1 = writeModule fsLib1Mod
    let fsLib2 = writeModule fsLib2Mod
    let probe1 = writeModule probe1Mod
    let probe2 = writeModule probe2Mod

    let bundlePath = Path.Combine(outDir, "dinah-rbo-probe.bundle")
    packBundle bundlePath [| stubs; runtime; dinahRt; fsLib1; fsLib2; probe1; probe2 |]
    printfn "[DINAH-RBO-HOST] packed %s (%d bytes)" bundlePath (FileInfo(bundlePath).Length)

    printfn "[DINAH-RBO-HOST] running on Linux x64 DynHeap + Ring0Dinah..."
    stdout.Flush()
    match openSession (128 * 1024) (256 * 1024) stubs runtime dinahRt with
    | None -> fail "openSession failed"
    | Some sess ->
        printfn "  step 1: openSession OK (heapBase=0x%X ctx=0x%X)" sess.Heap.HeapBase sess.Heap.Context
        stdout.Flush()
        let lib1Mod =
            match loadFSharpLibrary sess "FSharpDinahLib" fsLib1 with
            | Some m -> m
            | None -> fail "loadFSharpLibrary FSharpDinahLib failed"
        printfn "  step 2: loadFSharpLibrary FSharpDinahLib OK"
        stdout.Flush()
        let addrFib = findExportedTextSymbol lib1Mod "fib"
        let addrCsum = findExportedTextSymbol lib1Mod "byteChecksum"
        let addrRev = findExportedTextSymbol lib1Mod "reverseUpper"
        let addrRep = findExportedTextSymbol lib1Mod "concatRepeat"
        if addrFib = 0L || addrCsum = 0L || addrRev = 0L || addrRep = 0L then
            fail (sprintf "missing FSharpDinahLib exports fib=0x%X csum=0x%X rev=0x%X rep=0x%X" addrFib addrCsum addrRev addrRep)

        let fslibObj =
            registerHostObject sess [|
                ("fib", 1, addrFib)
                ("byteChecksum", 1, addrCsum)
                ("reverseUpper", 1, addrRev)
                ("concatRepeat", 2, addrRep)
            |]
        if fslibObj = valNull then fail "registerHostObject fslib failed"
        setRoot sess.Heap 8 fslibObj
        printfn "  step 3: registerHostObject fslib OK (ref=0x%X)" fslibObj
        stdout.Flush()

        let expected1 = "0R+HANID0R|176|466|7|35|okokok"
        let r1 =
            match loadAndRunUnit sess "probe1" probe1 [| ("fslib", fslibObj) |] with
            | Some v -> readString sess v
            | None -> fail "loadAndRunUnit probe1 failed"
        let gcsAfter1 = gcCount sess.Heap
        let struct (misses, normFills, proxyFills, slowFills) = picStats sess
        printfn "  probe1 => %s (gc=%d picMiss=%d normFills=%d proxyFills=%d slowFills=%d)" r1 gcsAfter1 misses normFills proxyFills slowFills
        if r1 <> expected1 then fail (sprintf "probe1 mismatch: expected %s got %s" expected1 r1)
        if gcsAfter1 <= 0L then fail (sprintf "expected gcCount > 0 after probe1, got %d" gcsAfter1)
        if normFills <= 0L then fail (sprintf "expected picNormalFills > 0 after probe1, got %d" normFills)

        // Dynamically load FSharpDinahLib2 AFTER probe1 ran and triggered moving GCs!
        let lib2Mod =
            match loadFSharpLibrary sess "FSharpDinahLib2" fsLib2 with
            | Some m -> m
            | None -> fail "loadFSharpLibrary FSharpDinahLib2 failed"
        let addrWrap = findExportedTextSymbol lib2Mod "tagWrap"
        if addrWrap = 0L then fail "missing FSharpDinahLib2 export tagWrap"
        let fslib2Obj = registerHostObject sess [| ("tagWrap", 2, addrWrap) |]
        if fslib2Obj = valNull then fail "registerHostObject fslib2 failed"
        // Re-read fslibObj from strong root slot 8 (GC moved it during probe1/registerHostObject).
        let fslibObjMoved = getRoot sess.Heap 8

        let expected2 = "R0:EVIL+dyn:R0"
        let r2 =
            match loadAndRunUnit sess "probe2" probe2 [| ("fslib", fslibObjMoved); ("fslib2", fslib2Obj) |] with
            | Some v -> readString sess v
            | None -> fail "loadAndRunUnit probe2 failed"
        let gcsAfter2 = gcCount sess.Heap
        printfn "  probe2 => %s (gc=%d)" r2 gcsAfter2
        if r2 <> expected2 then fail (sprintf "probe2 mismatch: expected %s got %s" expected2 r2)
        if gcsAfter2 <= gcsAfter1 then fail (sprintf "expected additional GC during probe2 (%d -> %d)" gcsAfter1 gcsAfter2)

        closeSession sess
        printfn "[DINAH-RBO-HOST] PASS"
        0
