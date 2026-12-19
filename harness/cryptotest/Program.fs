module CryptoTest.Program

open System
open CryptoTest.Tests

let private runSuites (argv: string[]) =
    let only = if argv.Length > 0 then Set.ofArray argv else Set.empty
    verbose <- Environment.GetEnvironmentVariable "CT_VERBOSE" = "1"
    printfn "crypto routines: %d bytes; host features 0x%x" Native.codeSize hostFeat
    let suites = [
        "misc", testMisc
        "hash", testHash
        "hmac", testHmac
        "hkdf", testHkdf
        "pbkdf2", testPbkdf2
        "wlan", testWlan
        "sbox", TestsAes.testSboxCircuit
        "ctp", TestsAes.testCtPieces
        "aes", TestsAes.testAesBlock
        "modes", TestsAes.testModes
        "gcm", TestsAes.testGcm
        "ccm", TestsAes.testCcm
        "xts", TestsAes.testXts
        "cmac", TestsAes.testCmac
        "kw", TestsAes.testKeyWrap
        "chacha", TestsChacha.testChacha
        "mm", TestsEc.testMont
        "x25519", TestsEc.testX25519
        "p256", TestsEc.testP256
        "p256sae", TestsEc.testP256Sae
        "sae", TestsEc.testSae
        "ed25519", TestsEc.testEd25519
        "ecdsa", TestsPk.testEcdsa
        "rsapub", TestsPk.testRsaPublic
        "pkcs1", TestsPk.testRsaPkcs1
        "pss", TestsPk.testRsaPss
        "lesc", TestsPk.testLeSc
        "lesclinux", TestsPk.testLeScLinux
        "cavpsha", TestsCavp.testCavpSha
        "cavpaes", TestsCavp.testCavpAes
        "rfc9380", TestsCavp.testRfc9380
        "timing", TestsTiming.testTiming
    ]
    // "timing" is advisory (noise-sensitive on a loaded host): only when named
    for (n, f) in suites do
        if (only.IsEmpty && n <> "timing") || only.Contains n then
            let sw = Diagnostics.Stopwatch.StartNew()
            try f () with e -> record n "exception" "-" false (fun () -> e.ToString())
            eprintfn "suite %s: %.1f s" n sw.Elapsed.TotalSeconds
    printfn "%-26s %-30s %-6s %6s %6s" "primitive" "vector set" "path" "pass" "fail"
    let mutable fails = 0
    for kv in results |> Seq.sortBy (fun kv -> kv.Key) do
        let (p, v, path) = kv.Key
        printfn "%-26s %-30s %-6s %6d %6d" p v path kv.Value.Pass kv.Value.Fail
        fails <- fails + kv.Value.Fail
    printfn "TOTAL failures: %d" fails
    if fails = 0 then 0 else 1

[<EntryPoint>]
let main argv =
    match argv with
    | [| "host" |] -> TestsHost.run false
    | [| "host-gc" |] -> TestsHost.run true
    | _ -> runSuites argv
