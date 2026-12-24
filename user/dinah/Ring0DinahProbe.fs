module Ring0DinahProbe

// ============================================================================
// Bare-metal ring-0 probe for dynamic RBTAOTM1 (.rbo) loading + ring-0 Dinah
// execution + zero-copy F# shared-heap interop on a live moving-GC semispace.
//
// Reads the "RDRB0001" bundle from fw_cfg `opt/fsc/dinah-rbo-probe` containing:
//   [0] Stubs.rbo
//   [1] Runtime.rbo
//   [2] DinahRuntime.rbo
//   [3] FSharpDinahLib.rbo   (--dynamic-rbo --export fib, byteChecksum, reverseUpper, concatRepeat)
//   [4] FSharpDinahLib2.rbo  (--dynamic-rbo --export tagWrap; loaded AFTER probe1 + GCs)
//   [5] probe1.rbo           (Dinah unit: require fslib)
//   [6] probe2.rbo           (Dinah unit: require fslib, fslib2)
// ============================================================================

open Rbo
open DynRbo
open Ring0Dinah

let private bundleMagicOk (b: byte[]) : bool =
    b.Length >= 12 &&
    b.[0] = byte 'R' && b.[1] = byte 'D' && b.[2] = byte 'R' && b.[3] = byte 'B' &&
    b.[4] = byte '0' && b.[5] = byte '0' && b.[6] = byte '0' && b.[7] = byte '1'

let private unpackBundle (b: byte[]) : byte[][] option =
    if not (bundleMagicOk b) then None
    else
        let count = wordAt b 8
        let headerBytes = 12 + count * 4
        if count <> 7 || b.Length < headerBytes then None
        else
            let lens = Array.zeroCreate<int> count
            let mutable total = int64 headerBytes
            let mutable ok = true
            for i = 0 to count - 1 do
                let n = wordAt b (12 + i * 4)
                if n <= 0 || n > maxModuleBytes then ok <- false
                lens.[i] <- n
                total <- total + int64 n
            if not ok || total <> int64 b.Length then None
            else
                let out = Array.create count [||]
                let mutable pos = headerBytes
                for i = 0 to count - 1 do
                    let n = lens.[i]
                    let slice = Array.zeroCreate<byte> n
                    for j = 0 to n - 1 do slice.[j] <- b.[pos + j]
                    out.[i] <- slice
                    pos <- pos + n
                Some out

let private fail (msg: string) =
    putS "[DINAH-RBO] FAIL: "
    putS msg
    nl ()

let bootProbe () : unit =
    putS "[DINAH-RBO] reading opt/fsc/dinah-rbo-probe...\n"
    let fb = fwBootObject "opt/fsc/dinah-rbo-probe" 4194304
    if fb = noFrozenBuf then
        fail "fw_cfg opt/fsc/dinah-rbo-probe missing"
    else
        let len = bufFrozenLength fb
        let rawOpt = if len > 0 then bufFrozenBytes fb len else None
        bufFrozenRelease fb
        match rawOpt with
        | None -> fail "failed to read bundle bytes"
        | Some raw ->
            match unpackBundle raw with
            | None -> fail "invalid RDRB0001 bundle"
            | Some mods ->
                let stubs = mods.[0]
                let runtime = mods.[1]
                let dinahRt = mods.[2]
                let fsLib1 = mods.[3]
                let fsLib2 = mods.[4]
                let probe1 = mods.[5]
                let probe2 = mods.[6]
                match openSession (128 * 1024) (256 * 1024) stubs runtime dinahRt with
                | None -> fail "openSession failed"
                | Some sess ->
                    match loadFSharpLibrary sess "FSharpDinahLib" fsLib1 with
                    | None ->
                        closeSession sess
                        fail "loadFSharpLibrary FSharpDinahLib failed"
                    | Some lib1Mod ->
                        let addrFib = findExportedTextSymbol lib1Mod "fib"
                        let addrCsum = findExportedTextSymbol lib1Mod "byteChecksum"
                        let addrRev = findExportedTextSymbol lib1Mod "reverseUpper"
                        let addrRep = findExportedTextSymbol lib1Mod "concatRepeat"
                        if addrFib = 0L || addrCsum = 0L || addrRev = 0L || addrRep = 0L then
                            closeSession sess
                            fail "missing FSharpDinahLib exports"
                        else
                            let fslibObj =
                                registerHostObject sess [|
                                    ("fib", 1, addrFib)
                                    ("byteChecksum", 1, addrCsum)
                                    ("reverseUpper", 1, addrRev)
                                    ("concatRepeat", 2, addrRep)
                                |]
                            if fslibObj = valNull then
                                closeSession sess
                                fail "registerHostObject fslib failed"
                            else
                                setRoot sess.Heap 8 fslibObj
                                let expected1 = "0R+HANID0R|176|466|7|35|okokok"
                                match loadAndRunUnit sess "probe1" probe1 [| ("fslib", fslibObj) |] with
                                | None ->
                                    closeSession sess
                                    fail "loadAndRunUnit probe1 failed"
                                | Some v1 ->
                                    let r1 = readString sess v1
                                    let gcsAfter1 = gcCount sess.Heap
                                    let struct (misses, normFills, proxyFills, slowFills) = picStats sess
                                    putS "[DINAH-RBO] probe1="
                                    putS r1
                                    putS " gc="
                                    putd (int gcsAfter1)
                                    putS " picMiss="
                                    putd (int misses)
                                    putS " normFills="
                                    putd (int normFills)
                                    putS " proxyFills="
                                    putd (int proxyFills)
                                    putS " slowFills="
                                    putd (int slowFills)
                                    nl ()
                                    if r1 <> expected1 then
                                        closeSession sess
                                        fail "probe1 result mismatch"
                                    elif gcsAfter1 <= 0L then
                                        closeSession sess
                                        fail "expected moving GC during probe1"
                                    elif normFills <= 0L then
                                        closeSession sess
                                        fail "expected PIC fills during probe1"
                                    else
                                        // Dynamically load FSharpDinahLib2 AFTER probe1 + GCs.
                                        match loadFSharpLibrary sess "FSharpDinahLib2" fsLib2 with
                                        | None ->
                                            closeSession sess
                                            fail "loadFSharpLibrary FSharpDinahLib2 failed"
                                        | Some lib2Mod ->
                                            let addrWrap = findExportedTextSymbol lib2Mod "tagWrap"
                                            if addrWrap = 0L then
                                                closeSession sess
                                                fail "missing FSharpDinahLib2 export tagWrap"
                                            else
                                                let fslib2Obj = registerHostObject sess [| ("tagWrap", 2, addrWrap) |]
                                                if fslib2Obj = valNull then
                                                    closeSession sess
                                                    fail "registerHostObject fslib2 failed"
                                                else
                                                    let fslibObjMoved = getRoot sess.Heap 8
                                                    let expected2 = "R0:EVIL+dyn:R0"
                                                    match loadAndRunUnit sess "probe2" probe2 [| ("fslib", fslibObjMoved); ("fslib2", fslib2Obj) |] with
                                                    | None ->
                                                        closeSession sess
                                                        fail "loadAndRunUnit probe2 failed"
                                                    | Some v2 ->
                                                        let r2 = readString sess v2
                                                        let gcsAfter2 = gcCount sess.Heap
                                                        putS "[DINAH-RBO] probe2="
                                                        putS r2
                                                        putS " gc="
                                                        putd (int gcsAfter2)
                                                        nl ()
                                                        closeSession sess
                                                        if r2 <> expected2 then
                                                            fail "probe2 result mismatch"
                                                        elif gcsAfter2 <= gcsAfter1 then
                                                            fail "expected additional moving GC during probe2"
                                                        else
                                                            putS "[DINAH-RBO] ring-0 dynamic RBO + zero-copy F# interop PASS\n"
