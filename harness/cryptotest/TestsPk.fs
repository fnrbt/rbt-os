/// Signature verification for TLS: ECDSA P-256, RSA (public op, PKCS#1 v1.5, PSS).
module CryptoTest.TestsPk

open System
open System.Numerics
open System.Security.Cryptography
open CryptoTest.Native
open CryptoTest.Tests
open CryptoTest.Wycheproof

let private hashId (name: string) =
    match name with
    | "SHA-1" -> 1 | "SHA-224" -> 2 | "SHA-256" -> 3 | "SHA-384" -> 4 | "SHA-512" -> 5
    | _ -> 0

let private digest (id: int) (msg: byte[]) =
    match id with
    | 1 -> SHA1.HashData msg
    | 2 -> Org.BouncyCastle.Security.DigestUtilities.CalculateDigest("SHA-224", msg)
    | 3 -> SHA256.HashData msg
    | 4 -> SHA384.HashData msg
    | 5 -> SHA512.HashData msg
    | _ -> failwith "hash"

let private hashName (id: int) =
    match id with
    | 1 -> HashAlgorithmName.SHA1 | 3 -> HashAlgorithmName.SHA256
    | 4 -> HashAlgorithmName.SHA384 | _ -> HashAlgorithmName.SHA512

/// Minimal big-endian encoding (no leading zero octets)
let private trim (b: byte[]) =
    let i = b |> Array.tryFindIndex (fun x -> x <> 0uy) |> Option.defaultValue (b.Length - 1)
    b.[i ..]

let private beBig (b: byte[]) = BigInteger(ReadOnlySpan b, isUnsigned = true, isBigEndian = true)

// ---------------------------------------------------------------------------
// ECDSA P-256
// ---------------------------------------------------------------------------
let ecdsaVerify (sg: byte[]) (pub: byte[]) (h: byte[]) =
    fst (withBufs [ sg; pub; h ] [] (fun b _ -> call "crypto_p256_ecdsa_verify" [ b.[0].Ptr; b.[1].Ptr; b.[2].Ptr; int64 h.Length ]))

let testEcdsa () =
    let path = "-"
    for file in [ "ecdsa_secp256r1_sha256_p1363_test.json"; "ecdsa_secp256r1_sha512_p1363_test.json" ] do
        for t in load file do
            let pk = hexOf (t.Group.GetProperty "publicKey") "uncompressed"
            let id = hashId (str t.Group "sha")
            let h = digest id (hexOf t.T "msg")
            let sg = hexOf t.T "sig"
            let r = if sg.Length = 64 && pk.Length = 65 && pk.[0] = 4uy then ecdsaVerify sg pk.[1 ..] h else 0L
            let what = sprintf "%s tc %d" file t.Id
            if t.Result = "valid" then expectInt "ECDSA P-256 verify" "Wycheproof" path what 1L r
            elif t.Result = "invalid" then expectInt "ECDSA P-256 verify" "Wycheproof" path (what + " invalid") 0L r
    // .NET differential: random keys, hashes of several lengths (truncation / short e)
    for i in 0 .. 59 do
        use k = ECDsa.Create(ECCurve.NamedCurves.nistP256)
        let p = k.ExportParameters false
        let pub = Array.append p.Q.X p.Q.Y
        let h = randBytes ([| 32; 20; 48; 64; 16; 1 |].[i % 6])
        let sg = k.SignHash h
        expectInt "ECDSA P-256 verify" "diff .NET" path "valid" 1L (ecdsaVerify sg pub h)
        let bad = Array.copy sg
        bad.[rng.Next 64] <- bad.[rng.Next 64] ^^^ (1uy <<< rng.Next 8)
        if bad <> sg then
            expectInt "ECDSA P-256 verify" "diff .NET" path "tampered sig"
                (if k.VerifyHash(h, bad) then 1L else 0L) (ecdsaVerify bad pub h)
        let h2 = Array.copy h
        h2.[0] <- h2.[0] ^^^ 0x80uy
        expectInt "ECDSA P-256 verify" "diff .NET" path "other hash" (if k.VerifyHash(h2, sg) then 1L else 0L) (ecdsaVerify sg pub h2)
    // boundary scalars: r or s = 0 or n, invalid point
    use k = ECDsa.Create(ECCurve.NamedCurves.nistP256)
    let p = k.ExportParameters false
    let pub = Array.append p.Q.X p.Q.Y
    let h = randBytes 32
    let sg = k.SignHash h
    let nBe = Rbt.Crypto.CodeGen.CryptoEc.P256_N.ToByteArray(isUnsigned = true, isBigEndian = true)
    for (what, s) in [ "r=0", Array.append (Array.zeroCreate 32) sg.[32 ..]
                       "s=0", Array.append sg.[.. 31] (Array.zeroCreate 32)
                       "r=n", Array.append nBe sg.[32 ..]
                       "s=n", Array.append sg.[.. 31] nBe ] do
        expectInt "ECDSA P-256 verify" "edge cases" path what 0L (ecdsaVerify s pub h)
    let offCurve = Array.copy pub
    offCurve.[63] <- offCurve.[63] ^^^ 1uy
    expectInt "ECDSA P-256 verify" "edge cases" path "point off curve" 0L (ecdsaVerify sg offCurve h)

// ---------------------------------------------------------------------------
// RSA
// ---------------------------------------------------------------------------
let rsaPublic (input: byte[]) (n: byte[]) (e: int64) =
    withBufs [ input; n ] [ n.Length ] (fun b o -> call "crypto_rsa_public" [ o.[0].Ptr; b.[0].Ptr; int64 input.Length; b.[1].Ptr; int64 n.Length; e ])

let pkcs1Verify (sg: byte[]) (n: byte[]) (e: int64) (h: byte[]) (alg: int) =
    fst (withBufs [ sg; n; h ] [] (fun b _ ->
        call "crypto_rsa_pkcs1_verify" [ b.[0].Ptr; int64 sg.Length; b.[1].Ptr; int64 n.Length; e; b.[2].Ptr; int64 alg ]))

let pssVerify (sg: byte[]) (n: byte[]) (e: int64) (h: byte[]) (alg: int) (mgf: int) (sLen: int) feat =
    fst (withBufs [ sg; n; h ] [] (fun b _ ->
        call "crypto_rsa_pss_verify" [ b.[0].Ptr; int64 sg.Length; b.[1].Ptr; int64 n.Length; e; b.[2].Ptr; int64 alg; int64 mgf; int64 sLen; feat ]))

let private rsaKey (g: Text.Json.JsonElement) =
    let pk = g.GetProperty "publicKey"
    let n = trim (hexOf pk "modulus")
    let e = beBig (hexOf pk "publicExponent")
    (n, int64 e)

let testRsaPublic () =
    let path = "-"
    // random odd moduli of every byte length class, BigInteger.ModPow reference
    for i in 0 .. 199 do
        let len = if i < 40 then 64 + i else [| 64; 128; 255; 256; 384; 511; 512 |].[i % 7]
        let n = randBytes len
        n.[0] <- n.[0] ||| (if i % 3 = 0 then 0x80uy else 1uy)
        n.[len - 1] <- n.[len - 1] ||| 1uy
        let nb = beBig n
        let x = BigInteger.Remainder(beBig (randBytes len), nb)
        let xb = let b = x.ToByteArray(isUnsigned = true, isBigEndian = true) in Array.append (Array.zeroCreate (len - b.Length)) b
        let e = [| 65537L; 3L; 1L; 0x7fffffffffffffffL; int64 (rng.Next()) ||| 1L |].[i % 5]
        let (r, o) = rsaPublic xb n e
        let exp = BigInteger.ModPow(x, BigInteger e, nb)
        expectInt "RSA public op" "BigInteger diff" path (sprintf "len %d ok" len) 1L r
        record "RSA public op" "BigInteger diff" path (beBig o.[0] = exp) (fun () -> sprintf "len %d e %d" len e)
    // rejected inputs
    let n = randBytes 256
    n.[0] <- 0xC1uy; n.[255] <- n.[255] ||| 1uy
    let x = Array.zeroCreate<byte> 256
    expectInt "RSA public op" "rejects" path "in = n" 0L (fst (rsaPublic n n 65537L))
    expectInt "RSA public op" "rejects" path "in > n" 0L (fst (rsaPublic (Array.create 256 0xFFuy) n 65537L))
    expectInt "RSA public op" "rejects" path "short in" 0L (fst (rsaPublic x.[1 ..] n 65537L))
    expectInt "RSA public op" "rejects" path "e = 0" 0L (fst (rsaPublic x n 0L))
    let even = Array.copy n
    even.[255] <- even.[255] &&& 0xFEuy
    expectInt "RSA public op" "rejects" path "even n" 0L (fst (rsaPublic x even 65537L))
    expectInt "RSA public op" "rejects" path "n too small" 0L (fst (rsaPublic x.[.. 62] n.[.. 62] 65537L))

let testRsaPkcs1 () =
    let path = "-"
    for file in [ "rsa_signature_2048_sha256_test.json"; "rsa_signature_3072_sha384_test.json"; "rsa_signature_4096_sha512_test.json" ] do
        for t in load file do
            let (n, e) = rsaKey t.Group
            let id = hashId (str t.Group "sha")
            let h = digest id (hexOf t.T "msg")
            let r = pkcs1Verify (hexOf t.T "sig") n e h id
            let what = sprintf "%s tc %d" file t.Id
            if t.Result = "valid" then expectInt "RSA PKCS#1 v1.5 verify" "Wycheproof" path what 1L r
            elif t.Result = "invalid" then expectInt "RSA PKCS#1 v1.5 verify" "Wycheproof" path (what + " invalid") 0L r
    for bits in [ 2048; 3072; 4096 ] do
        use k = RSA.Create bits
        let p = k.ExportParameters false
        let n = p.Modulus
        let e = int64 (beBig p.Exponent)
        for id in [ 1; 3; 4; 5 ] do
            let h = randBytes (digest id [||]).Length
            let sg = k.SignHash(h, hashName id, RSASignaturePadding.Pkcs1)
            expectInt "RSA PKCS#1 v1.5 verify" "diff .NET" path (sprintf "%d valid" bits) 1L (pkcs1Verify sg n e h id)
            let bad = Array.copy sg
            bad.[rng.Next bad.Length] <- bad.[rng.Next bad.Length] ^^^ (1uy <<< rng.Next 8)
            if bad <> sg then expectInt "RSA PKCS#1 v1.5 verify" "diff .NET" path (sprintf "%d tampered" bits) 0L (pkcs1Verify bad n e h id)
            let h2 = Array.copy h
            h2.[h2.Length - 1] <- h2.[h2.Length - 1] ^^^ 1uy
            expectInt "RSA PKCS#1 v1.5 verify" "diff .NET" path (sprintf "%d other hash" bits) 0L (pkcs1Verify sg n e h2 id)
            let other = if id = 5 then 4 else 5
            expectInt "RSA PKCS#1 v1.5 verify" "diff .NET" path (sprintf "%d other alg" bits) 0L (pkcs1Verify sg n e h other)

let testRsaPss () =
    for (path, feat) in paths () do
        for file in [ "rsa_pss_2048_sha256_mgf1_32_test.json"; "rsa_pss_2048_sha256_mgf1_0_test.json"; "rsa_pss_3072_sha256_mgf1_32_test.json"
                      "rsa_pss_4096_sha512_mgf1_32_test.json"; "rsa_pss_2048_sha1_mgf1_20_test.json"; "rsa_pss_misc_test.json" ] do
            for t in load file do
                let (n, e) = rsaKey t.Group
                let id = hashId (str t.Group "sha")
                let mgf = hashId (str t.Group "mgfSha")
                let sLen = t.Group.GetProperty("sLen").GetInt32()
                if id <> 0 && mgf <> 0 then
                    let h = digest id (hexOf t.T "msg")
                    let r = pssVerify (hexOf t.T "sig") n e h id mgf sLen feat
                    let what = sprintf "%s tc %d" file t.Id
                    if t.Result = "valid" then
                        expectInt "RSA PSS verify" "Wycheproof" path what 1L r
                        // auto-detected salt length accepts the same signature
                        expectInt "RSA PSS verify" "Wycheproof" path (what + " sLen any") 1L (pssVerify (hexOf t.T "sig") n e h id mgf -1 feat)
                    elif t.Result = "invalid" then expectInt "RSA PSS verify" "Wycheproof" path (what + " invalid") 0L r
        for bits in [ 2048; 3072; 4096 ] do
            use k = RSA.Create bits
            let p = k.ExportParameters false
            let n = p.Modulus
            let e = int64 (beBig p.Exponent)
            for id in [ 1; 3; 4; 5 ] do
                let hl = (digest id [||]).Length
                let h = randBytes hl
                let sg = k.SignHash(h, hashName id, RSASignaturePadding.Pss)   // salt = hLen, MGF1 = same hash
                let vset = "diff .NET"
                expectInt "RSA PSS verify" vset path (sprintf "%d valid" bits) 1L (pssVerify sg n e h id id hl feat)
                expectInt "RSA PSS verify" vset path (sprintf "%d valid sLen any" bits) 1L (pssVerify sg n e h id id -1 feat)
                expectInt "RSA PSS verify" vset path (sprintf "%d wrong sLen" bits) 0L (pssVerify sg n e h id id (hl - 1) feat)
                let bad = Array.copy sg
                bad.[rng.Next bad.Length] <- bad.[rng.Next bad.Length] ^^^ (1uy <<< rng.Next 8)
                if bad <> sg then expectInt "RSA PSS verify" vset path (sprintf "%d tampered" bits) 0L (pssVerify bad n e h id id hl feat)
                let h2 = Array.copy h
                h2.[0] <- h2.[0] ^^^ 1uy
                expectInt "RSA PSS verify" vset path (sprintf "%d other hash" bits) 0L (pssVerify sg n e h2 id id hl feat)
        // odd modulus sizes (emLen = k - 1 when modBits = 8k - 7; top-bit masking otherwise): BouncyCastle
        for bits in [ 2049; 3071; 2052 ] do
            let gen = Org.BouncyCastle.Crypto.Generators.RsaKeyPairGenerator()
            gen.Init(Org.BouncyCastle.Crypto.Parameters.RsaKeyGenerationParameters(Org.BouncyCastle.Math.BigInteger.ValueOf 65537L, Org.BouncyCastle.Security.SecureRandom(), bits, 40))
            let kp = gen.GenerateKeyPair()
            let pubk = kp.Public :?> Org.BouncyCastle.Crypto.Parameters.RsaKeyParameters
            let n = pubk.Modulus.ToByteArrayUnsigned()
            let e = pubk.Exponent.LongValue
            for (id, mkD) in [ 1, (fun () -> Org.BouncyCastle.Crypto.Digests.Sha1Digest() :> Org.BouncyCastle.Crypto.IDigest)
                               3, (fun () -> Org.BouncyCastle.Crypto.Digests.Sha256Digest())
                               5, (fun () -> Org.BouncyCastle.Crypto.Digests.Sha512Digest()) ] do
                let hl = (digest id [||]).Length
                let h = randBytes hl
                for sLen in [ 0; 17; hl ] do
                    let signer = Org.BouncyCastle.Crypto.Signers.PssSigner.CreateRawSigner(Org.BouncyCastle.Crypto.Engines.RsaEngine(), mkD (), mkD (), sLen, 0xBCuy)
                    signer.Init(true, kp.Private)
                    signer.BlockUpdate(h, 0, h.Length)
                    let sg0 = signer.GenerateSignature()
                    let sg = Array.append (Array.zeroCreate (n.Length - sg0.Length)) sg0
                    let vset = "diff BouncyCastle"
                    expectInt "RSA PSS verify" vset path (sprintf "%d sLen %d valid" bits sLen) 1L (pssVerify sg n e h id id sLen feat)
                    expectInt "RSA PSS verify" vset path (sprintf "%d sLen %d any" bits sLen) 1L (pssVerify sg n e h id id -1 feat)
                    let h2 = Array.copy h
                    h2.[0] <- h2.[0] ^^^ 1uy
                    expectInt "RSA PSS verify" vset path (sprintf "%d sLen %d other hash" bits sLen) 0L (pssVerify sg n e h2 id id sLen feat)
                // PKCS#1 v1.5 at the same odd sizes
                let ps = Org.BouncyCastle.Crypto.Signers.RsaDigestSigner(mkD ())
                ps.Init(true, kp.Private)
                let msg = randBytes 50
                ps.BlockUpdate(msg, 0, msg.Length)
                let sg0 = ps.GenerateSignature()
                let sg = Array.append (Array.zeroCreate (n.Length - sg0.Length)) sg0
                expectInt "RSA PKCS#1 v1.5 verify" "diff BouncyCastle" path (sprintf "%d valid" bits) 1L (pkcs1Verify sg n e (digest id msg) id)

// ---------------------------------------------------------------------------
// Bluetooth LE Secure Connections f4/f5/f6/g2/ah (Core 5.3 Vol 3 Part H)
// ---------------------------------------------------------------------------
let private bcCmac (key: byte[]) (msg: byte[]) =
    let mac = Org.BouncyCastle.Crypto.Macs.CMac(Org.BouncyCastle.Crypto.Engines.AesEngine())
    mac.Init(Org.BouncyCastle.Crypto.Parameters.KeyParameter key)
    mac.BlockUpdate(msg, 0, msg.Length)
    let o = Array.zeroCreate 16
    mac.DoFinal(o, 0) |> ignore
    o
let private refF4 u v x (z: byte) = bcCmac x (Array.concat [ u; v; [| z |] ])
let private leSalt = Convert.FromHexString "6C888391AAF5A53860370BDB5A6083BE"
let private refF5 w n1 n2 a1 a2 =
    let t = bcCmac leSalt w
    let one (c: byte) = bcCmac t (Array.concat [ [| c |]; Convert.FromHexString "62746c65"; n1; n2; a1; a2; [| 1uy; 0uy |] ])
    Array.append (one 0uy) (one 1uy)
let private refF6 w n1 n2 r io a1 a2 = bcCmac w (Array.concat [ n1; n2; r; io; a1; a2 ])
let private refG2 u v x y =
    let m = bcCmac x (Array.concat [ u; v; y ])
    (int64 m.[12] <<< 24) ||| (int64 m.[13] <<< 16) ||| (int64 m.[14] <<< 8) ||| int64 m.[15]
let private refAh (irk: byte[]) (r: byte[]) =
    use aes = Aes.Create()
    aes.Key <- irk
    (aes.EncryptEcb(Array.append (Array.zeroCreate 13) r, PaddingMode.None)).[13 ..]

let leF4 u v x (z: int) feat = snd (withBufs [ u; v; x ] [ 16 ] (fun b o -> call "crypto_le_f4" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr; b.[2].Ptr; int64 z; feat ])) |> List.head
let leF5 w n1 n2 a1 a2 feat = snd (withBufs [ w; n1; n2; a1; a2 ] [ 32 ] (fun b o -> call "crypto_le_f5" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr; b.[2].Ptr; b.[3].Ptr; b.[4].Ptr; feat ])) |> List.head
let leF6 w n1 n2 r io a1 a2 feat =
    snd (withBufs [ w; n1; n2; r; io; a1; a2 ] [ 16 ] (fun b o ->
        call "crypto_le_f6" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr; b.[2].Ptr; b.[3].Ptr; b.[4].Ptr; b.[5].Ptr; b.[6].Ptr; feat ])) |> List.head
let leG2 u v x y feat = fst (withBufs [ u; v; x; y ] [] (fun b _ -> call "crypto_le_g2" [ b.[0].Ptr; b.[1].Ptr; b.[2].Ptr; b.[3].Ptr; feat ]))
let leAh irk r feat = snd (withBufs [ irk; r ] [ 3 ] (fun b o -> call "crypto_le_ah" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr; feat ])) |> List.head

let testLeSc () =
    let h (s: string) = Convert.FromHexString s
    for (path, feat) in paths () do
        // Core 5.3 Vol 3 Part H Appendix D sample data (D.2-D.7)
        let u = h "20b003d2f297be2c5e2c83a7e9f9a5b9eff49111acf4fddbcc0301480e359de6"
        let v = h "55188b3d32f6bb9a900afcfbeed4e72a59cb9ac2f19d7cfb6b4fdd49f47fc5fd"
        let x = h "d5cb8454d177733effffb2ec712baeab"
        let y = h "a6e8e7cc25a75f6e216583f7ff3dc4cf"
        let vs = "BT Core Vol 3 Part H App. D"
        expectBytes "LE SC f4" vs path "D.2" (h "f2c916f107a9bd1cf1eda1bea974872d") (leF4 u v x 0 feat)
        let w = h "ec0234a357c8ad05341010a60a397d9b99796b13b4f866f1868d34f373bfa698"
        let a1 = h "0056123737bfce"
        let a2 = h "00a713702dcfc1"
        let f5 = leF5 w x y a1 a2 feat
        expectBytes "LE SC f5" vs path "D.3 MacKey" (h "2965f176a1084a02fd3f6a20ce636e20") f5.[.. 15]
        expectBytes "LE SC f5" vs path "D.3 LTK" (h "6986791169d7cd23980522b594750a38") f5.[16 ..]
        expectBytes "LE SC f6" vs path "D.4" (h "e3c473989cd0e8c5d26c0b09da958f61")
            (leF6 f5.[.. 15] x y (h "12a3343bb453bb5408da42d20c2d0fc8") (h "010102") a1 a2 feat)
        expectInt "LE SC g2" vs path "D.5" 0x2f9ed5baL (leG2 u v x y feat)
        expectBytes "LE SC ah" vs path "D.7" (h "0dfbaa") (leAh (h "ec0234a357c8ad05341010a60a397d9b") (h "708194") feat)
        // differential (BouncyCastle CMAC / .NET AES)
        let d = "diff BouncyCastle"
        for _ in 1 .. 50 do
            let r n = randBytes n
            let (u, v, x, y, w, n1, n2, a1, a2, rr, io) = (r 32, r 32, r 16, r 16, r 32, r 16, r 16, r 7, r 7, r 16, r 3)
            let z = rng.Next 256
            expectBytes "LE SC f4" d path "f4" (refF4 u v x (byte z)) (leF4 u v x z feat)
            expectBytes "LE SC f5" d path "f5" (refF5 w n1 n2 a1 a2) (leF5 w n1 n2 a1 a2 feat)
            expectBytes "LE SC f6" d path "f6" (refF6 x n1 n2 rr io a1 a2) (leF6 x n1 n2 rr io a1 a2 feat)
            expectInt "LE SC g2" d path "g2" (refG2 u v x y) (leG2 u v x y feat)
            let p3 = r 3
            expectBytes "LE SC ah" d path "ah" (refAh x p3) (leAh x p3 feat)

/// Linux net/bluetooth smp.c/selftest.c sample vectors (vectors/linux_bt_smp_selftest.json,
/// tools/kvec2json.py). The kernel stores values little endian (PDU order); the
/// routines take spec order, so every field is reversed (a1/a2: LE addr || type).
let testLeScLinux () =
    let doc = Text.Json.JsonDocument.Parse(IO.File.ReadAllText(IO.Path.Combine(vectorDir, "linux_bt_smp_selftest.json"))).RootElement
    let t (fn: string) = doc.GetProperty fn
    let r (e: Text.Json.JsonElement) (n: string) = Array.rev (hexOf e n)
    let vs = "Linux smp.c/selftest.c"
    for (path, feat) in paths () do
        let a = t "test_ah"
        expectBytes "LE SC ah" vs path "test_ah" (r a "exp") (leAh (r a "irk") (r a "r") feat)
        let f = t "test_f4"
        expectBytes "LE SC f4" vs path "test_f4" (r f "exp") (leF4 (r f "u") (r f "v") (r f "x") (f.GetProperty("z").GetInt32()) feat)
        let f = t "test_f5"
        let o = leF5 (r f "w") (r f "n1") (r f "n2") (r f "a1") (r f "a2") feat
        expectBytes "LE SC f5" vs path "test_f5 mackey" (r f "exp_mackey") o.[.. 15]
        expectBytes "LE SC f5" vs path "test_f5 ltk" (r f "exp_ltk") o.[16 ..]
        let f = t "test_f6"
        expectBytes "LE SC f6" vs path "test_f6" (r f "exp") (leF6 (r f "w") (r f "n1") (r f "n2") (r f "r") (r f "io_cap") (r f "a1") (r f "a2") feat)
        let g = t "test_g2"
        expectInt "LE SC g2" vs path "test_g2" (g.GetProperty("exp_val").GetInt64()) ((leG2 (r g "u") (r g "v") (r g "x") (r g "y") feat) % 1000000L)
        let h6 = t "test_h6"
        let (_, mac) = withBufs [ r h6 "w"; r h6 "key_id" ] [ 16; 1472 ] (fun b o ->
            call "crypto_aes_init" [ o.[1].Ptr; b.[0].Ptr; 16L; feat ] |> ignore
            call "crypto_aes_cmac" [ o.[1].Ptr; o.[0].Ptr; b.[1].Ptr; 4L; feat ])
        expectBytes "LE SC h6 (aes_cmac)" vs path "test_h6" (r h6 "exp") mac.[0]
    // ECDH (selftest.c test_ecdh_sample): pub = X LE || Y LE, dhkey = X LE
    let e = doc.GetProperty "ecdh"
    let pt (n: string) = let b = hexOf e n in Array.append (Array.rev b.[.. 31]) (Array.rev b.[32 ..])
    let sc (n: string) = Array.rev (hexOf e n)
    let dh priv pub =
        let (ok, o) = withBufs [ sc priv; pt pub ] [ 64 ] (fun b o -> call "crypto_p256_mul" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr ])
        (ok, o.[0].[.. 31])
    for (i, pa, pb, ka, kb, d) in [ 1, "priv_a_1", "priv_b_1", "pub_a_1", "pub_b_1", "dhkey_1"
                                    2, "priv_a_2", "priv_b_2", "pub_a_2", "pub_b_2", "dhkey_2" ] do
        let (oka, xa) = dh pa kb
        let (okb, xb) = dh pb ka
        expectInt "P-256 ECDH" vs "-" (sprintf "set %d ok" i) 2L (oka + okb)
        expectBytes "P-256 ECDH" vs "-" (sprintf "set %d a" i) (sc d) xa
        expectBytes "P-256 ECDH" vs "-" (sprintf "set %d b" i) (sc d) xb
        let (_, pubA) = withBufs [ sc pa ] [ 64 ] (fun b o -> call "crypto_p256_base_mul" [ o.[0].Ptr; b.[0].Ptr ])
        expectBytes "P-256 ECDH" vs "-" (sprintf "set %d pub" i) (pt ka) pubA.[0]
    let (ok3, x3) = dh "priv_a_3" "pub_a_3"
    expectInt "P-256 ECDH" vs "-" "set 3 ok" 1L ok3
    expectBytes "P-256 ECDH" vs "-" "set 3 (own key)" (sc "dhkey_3") x3
    // invalid peer key (point off the curve) is rejected
    let bad = pt "pub_b_1"
    bad.[63] <- bad.[63] ^^^ 1uy
    let (okBad, _) = withBufs [ sc "priv_a_1"; bad ] [ 64 ] (fun b o -> call "crypto_p256_mul" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr ])
    expectInt "P-256 ECDH" "invalid-curve defence" "-" "off-curve peer" 0L okBad
