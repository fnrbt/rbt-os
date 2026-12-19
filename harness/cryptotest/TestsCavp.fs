/// Exact-vector suites from the published files: NIST CAVP SHAVS (ShortMsg +
/// Monte, byte-oriented) and AESAVS KAT (ECB/CBC GFSbox, KeySbox, VarKey,
/// VarTxt) in vectors/cavp/*.rsp, and RFC 9380 J.1.1 (P256_XMD:SHA-256_SSWU_RO_)
/// in vectors/rfc9380_p256_sswu_ro.json.
module CryptoTest.TestsCavp

open System
open System.IO
open CryptoTest.Native
open CryptoTest.Tests
open CryptoTest.Wycheproof

/// .rsp -> [(section, [(key, value)])]: one record per blank-line separated block
let rsp (file: string) =
    let mutable section = ""
    let recs = Collections.Generic.List<string * (string * string) list>()
    let cur = Collections.Generic.List<string * string>()
    let flush () =
        if cur.Count > 0 then
            recs.Add((section, List.ofSeq cur))
            cur.Clear()
    for raw in File.ReadAllLines(Path.Combine(vectorDir, "cavp", file)) do
        let l = raw.Trim()
        if l = "" then flush ()
        elif l.StartsWith "#" then ()
        elif l.StartsWith "[" then
            flush ()
            section <- l.Trim('[', ']')
        else
            match l.IndexOf '=' with
            | -1 -> ()
            | i -> cur.Add((l.[.. i - 1].Trim(), l.[i + 1 ..].Trim()))
    flush ()
    List.ofSeq recs

let private get (kv: (string * string) list) (k: string) = kv |> List.find (fun (a, _) -> a = k) |> snd
let private has (kv: (string * string) list) (k: string) = kv |> List.exists (fun (a, _) -> a = k)

let private shaAlgs = [ 1, "SHA1"; 2, "SHA224"; 3, "SHA256"; 4, "SHA384"; 5, "SHA512" ]

let testCavpSha () =
    for (path, feat) in paths () do
        for (alg, name) in shaAlgs do
            for (_, kv) in rsp (name + "ShortMsg.rsp") do
                if has kv "Len" then
                    let len = int (get kv "Len")
                    let msg = if len = 0 then [||] else Convert.FromHexString(get kv "Msg")
                    expectBytes name "CAVP SHAVS ShortMsg" path (sprintf "Len %d" len) (Convert.FromHexString(get kv "MD")) (hashOne alg feat msg)
            // Monte Carlo (SHAVS 6.4): 100 checkpoints x 1000 chained hashes
            let recs = rsp (name + "Monte.rsp")
            let mutable seed = recs |> List.pick (fun (_, kv) -> if has kv "Seed" then Some (Convert.FromHexString(get kv "Seed")) else None)
            for (_, kv) in recs do
                if has kv "COUNT" then
                    let mutable md = [| seed; seed; seed |]
                    for _ in 3 .. 1002 do
                        let m = Array.concat [ md.[0]; md.[1]; md.[2] ]
                        md <- [| md.[1]; md.[2]; hashOne alg feat m |]
                    seed <- md.[2]
                    expectBytes name "CAVP SHAVS Monte" path ("COUNT " + get kv "COUNT") (Convert.FromHexString(get kv "MD")) seed

let testCavpAes () =
    for (path, feat) in TestsAes.aesPaths () do
        for mode in [ "ECB"; "CBC" ] do
            for kind in [ "GFSbox"; "KeySbox"; "VarKey"; "VarTxt" ] do
                for bits in [ 128; 192; 256 ] do
                    let file = sprintf "%s%s%d.rsp" mode kind bits
                    for (section, kv) in rsp file do
                        if has kv "KEY" then
                            let key = Convert.FromHexString(get kv "KEY")
                            let pt = Convert.FromHexString(get kv "PLAINTEXT")
                            let ct = Convert.FromHexString(get kv "CIPHERTEXT")
                            let dec = section = "DECRYPT"
                            let inp, exp = if dec then ct, pt else pt, ct
                            let got =
                                if mode = "ECB" then TestsAes.ecb key feat inp dec
                                else
                                    let iv = Convert.FromHexString(get kv "IV")
                                    snd (TestsAes.withCtx key feat (fun ctx ->
                                        let (_, o) = withBufs [ iv; inp ] [ inp.Length ] (fun i o ->
                                            call (if dec then "crypto_aes_cbc_decrypt" else "crypto_aes_cbc_encrypt")
                                                [ ctx; i.[0].Ptr; i.[1].Ptr; o.[0].Ptr; int64 (inp.Length / 16); feat ])
                                        o.[0]))
                            expectBytes (sprintf "AES-%d-%s" bits mode) "CAVP AESAVS KAT" path (sprintf "%s %s COUNT %s" file section (get kv "COUNT")) exp got

let testRfc9380 () =
    let doc = Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(vectorDir, "rfc9380_p256_sswu_ro.json"))).RootElement
    let path = "-"
    for c in doc.GetProperty("cases").EnumerateArray() do
        let h (n: string) = Convert.FromHexString(c.GetProperty(n).GetString())
        let msg = c.GetProperty("msg").GetString()
        let what = sprintf "msg %s" (if msg.Length > 12 then msg.[.. 11] + ".." else sprintf "\"%s\"" msg)
        let map (u: byte[]) =
            let (r, o) = withBufs [ u ] [ 64 ] (fun b o -> call "crypto_p256_sswu" [ o.[0].Ptr; b.[0].Ptr ])
            o.[0]
        let q0 = map (h "u0")
        let q1 = map (h "u1")
        expectBytes "P-256 SSWU" "RFC 9380 J.1.1" path (what + " Q0") (Array.append (h "Q0_x") (h "Q0_y")) q0
        expectBytes "P-256 SSWU" "RFC 9380 J.1.1" path (what + " Q1") (Array.append (h "Q1_x") (h "Q1_y")) q1
        let (ok, p) = withBufs [ q0; q1 ] [ 64 ] (fun b o -> call "crypto_p256_add" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr ])
        expectInt "P-256 SSWU" "RFC 9380 J.1.1" path (what + " add ok") 1L ok
        expectBytes "P-256 SSWU" "RFC 9380 J.1.1" path (what + " P = Q0 + Q1") (Array.append (h "P_x") (h "P_y")) p.[0]
