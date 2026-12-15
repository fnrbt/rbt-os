/// Test framework + hash family tests.
module CryptoTest.Tests

open System
open CryptoTest.Native
open CryptoTest.Ref

// ---------------------------------------------------------------------------
// Result matrix: (primitive, vector set, path) -> pass/fail
// ---------------------------------------------------------------------------

type Cell = { mutable Pass: int; mutable Fail: int; mutable FirstFail: string }
let results = Collections.Generic.Dictionary<string * string * string, Cell>()
let mutable verbose = false

let record (prim: string) (vset: string) (path: string) (ok: bool) (msg: unit -> string) =
    let key = (prim, vset, path)
    let c =
        match results.TryGetValue key with
        | true, c -> c
        | _ ->
            let c = { Pass = 0; Fail = 0; FirstFail = "" }
            results.[key] <- c
            c
    if ok then c.Pass <- c.Pass + 1
    else
        c.Fail <- c.Fail + 1
        if c.FirstFail = "" then c.FirstFail <- msg ()
        if verbose || c.Fail <= 3 then eprintfn "FAIL %s / %s / %s: %s" prim vset path (msg ())

let expectBytes prim vset path (what: string) (exp: byte[]) (got: byte[]) =
    record prim vset path (exp = got) (fun () -> sprintf "%s: expected %s got %s" what (toHex exp) (toHex got))

let expectInt prim vset path (what: string) (exp: int64) (got: int64) =
    record prim vset path (exp = got) (fun () -> sprintf "%s: expected %d got %d" what exp got)

/// Host features and the paths under test: soft (0) and every accelerated combination available
let hostFeat = call "crypto_cpu_features" []
let paths () : (string * int64) list =
    [ yield ("soft", 0L)
      if hostFeat &&& 7L <> 0L then yield ("hw", hostFeat) ]

let rng = Random(12345)
let randBytes (n: int) = let b = Array.zeroCreate n in rng.NextBytes b; b

/// Run a routine with input buffers (byte arrays) and output buffers (lengths);
/// pointer args are given via the `args` builder. Checks guards.
let withBufs (inputs: byte[] list) (outLens: int list) (f: Buf list -> Buf list -> int64) : int64 * byte[] list =
    let ins = inputs |> List.map (fun d -> buf d (rng.Next 16))
    let outs = outLens |> List.map (fun n -> new Buf(n, rng.Next 16))
    let r = f ins outs
    for b in ins @ outs do b.Check()
    let res = outs |> List.map (fun b -> b.Read())
    for b in ins @ outs do (b :> IDisposable).Dispose()
    (r, res)

// ---------------------------------------------------------------------------
// Hash
// ---------------------------------------------------------------------------

let hashOne alg feat (data: byte[]) =
    let (_, outs) = withBufs [ data ] [ 64 ] (fun i o -> call "crypto_hash" [ int64 alg; o.[0].Ptr; i.[0].Ptr; int64 data.Length; feat ])
    outs.[0].[0 .. digestLen alg - 1]

let hashStream alg feat (data: byte[]) =
    // random chunking through init/update/final
    let (_, outs) =
        withBufs [ data ] [ 224; 64 ] (fun i o ->
            call "crypto_hash_init" [ o.[0].Ptr; int64 alg ] |> ignore
            let mutable pos = 0
            while pos < data.Length do
                let n = min (data.Length - pos) (rng.Next 200)
                call "crypto_hash_update" [ o.[0].Ptr; i.[0].Ptr + int64 pos; int64 n; feat ] |> ignore
                pos <- pos + n
            call "crypto_hash_final" [ o.[0].Ptr; o.[1].Ptr; feat ])
    outs.[1].[0 .. digestLen alg - 1]

let testHash () =
    let kats = [
        1, "", "da39a3ee5e6b4b0d3255bfef95601890afd80709"
        1, "abc", "a9993e364706816aba3e25717850c26c9cd0d89d"
        1, "abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq", "84983e441c3bd26ebaae4aa1f95129e5e54670f1"
        2, "abc", "23097d223405d8228642a477bda255b32aadbce4bda0b3f7e36c9da7"
        3, "abc", "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
        3, "", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
        3, "abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq", "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1"
        4, "abc", "cb00753f45a35e8bb5a03d699ac65007272c32ab0eded1631a8b605a43ff5bed8086072ba1e7cc2358baeca134c825a7"
        5, "abc", "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f"
        5, "abcdefghbcdefghicdefghijdefghijkefghijklfghijklmghijklmnhijklmnoijklmnopjklmnopqklmnopqrlmnopqrsmnopqrstnopqrstu",
           "8e959b75dae313da8cf4f72814fc143f8f7779c6eb9f7fa17299aeadb6889018501d289e4900f7e4331b99dec4b5433ac7d329eeb6dd26545e96e55b874be909"
    ]
    for (path, feat) in paths () do
        for (alg, msg, exp) in kats do
            expectBytes (algName alg) "FIPS 180-4 examples" path msg (hex exp) (hashOne alg feat (ascii msg))
        // one million 'a'
        let million = Array.create 1000000 (byte 'a')
        for alg in 1 .. 5 do
            expectBytes (algName alg) "FIPS 180-4 examples" path "1M a" (hash alg million) (hashOne alg feat million)
        // differential: every length 0..300 (covers the CAVP ShortMsg shape), random lengths up to 5000, random chunking
        for alg in 1 .. 5 do
            for len in 0 .. 300 do
                let d = randBytes len
                expectBytes (algName alg) "diff .NET (len 0..300)" path (sprintf "len %d" len) (hash alg d) (hashOne alg feat d)
            for _ in 1 .. 100 do
                let d = randBytes (rng.Next 5000)
                expectBytes (algName alg) "diff .NET (streaming)" path (sprintf "len %d" d.Length) (hash alg d) (hashStream alg feat d)

let testHmac () =
    // RFC 4231 test cases 1-4, 6, 7 (5 is truncation) and RFC 2202 (SHA-1) inputs; expected from the RFC where noted
    let k20 = Array.create 20 0x0buy
    let cases = [
        k20, ascii "Hi There"
        ascii "Jefe", ascii "what do ya want for nothing?"
        Array.create 20 0xaauy, Array.create 50 0xdduy
        hex "0102030405060708090a0b0c0d0e0f10111213141516171819", Array.create 50 0xcduy
        Array.create 131 0xaauy, ascii "Test Using Larger Than Block-Size Key - Hash Key First"
        Array.create 131 0xaauy, ascii "This is a test using a larger than block-size key and a larger than block-size data. The key needs to be hashed before being used by the HMAC algorithm."
    ]
    let rfcFixed = [
        3, 0, "b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7"
        5, 0, "87aa7cdea5ef619d4ff0b4241a1d6cb02379f4e2ce4ec2787ad0b30545e17cdedaa833b7d6b8a702038b274eaea3f4e4be9d914eeb61f1702e696c203a126854"
        1, 0, "b617318655057264e28bc0b6fb378c8ef146be00"
        3, 5, "9b09ffa71b942fcb27635fbcd5b0e944bfdc63644f0713938a7f51535c3a35e2"
    ]
    for (path, feat) in paths () do
        let run alg (key: byte[]) (msg: byte[]) =
            let (r, outs) = withBufs [ key; msg ] [ 64 ] (fun i o ->
                call "crypto_hmac" [ int64 alg; o.[0].Ptr; i.[0].Ptr; int64 key.Length; i.[1].Ptr; int64 msg.Length; feat ])
            (r, outs.[0].[0 .. digestLen alg - 1])
        for (alg, ci, exp) in rfcFixed do
            let (k, msg) = cases.[ci]
            expectBytes ("HMAC-" + algName alg) "RFC 4231/2202" path (sprintf "case %d" ci) (hex exp) (snd (run alg k msg))
        for alg in 1 .. 5 do
            for (k, msg) in cases do
                let (r, got) = run alg k msg
                expectBytes ("HMAC-" + algName alg) "RFC 4231/2202" path "case" (hmac alg k msg) got
                expectInt ("HMAC-" + algName alg) "RFC 4231/2202" path "ret" (int64 (digestLen alg)) r
            for _ in 1 .. 150 do
                let k = randBytes (rng.Next 300)
                let msg = randBytes (rng.Next 1000)
                expectBytes ("HMAC-" + algName alg) "diff .NET random" path "rand" (hmac alg k msg) (snd (run alg k msg))
            // streaming
            for _ in 1 .. 30 do
                let k = randBytes (rng.Next 200)
                let msg = randBytes (rng.Next 1000)
                let (_, outs) = withBufs [ k; msg ] [ 448; 64 ] (fun i o ->
                    call "crypto_hmac_init" [ o.[0].Ptr; int64 alg; i.[0].Ptr; int64 k.Length; feat ] |> ignore
                    let mutable pos = 0
                    while pos < msg.Length do
                        let n = min (msg.Length - pos) (rng.Next 150)
                        call "crypto_hmac_update" [ o.[0].Ptr; i.[1].Ptr + int64 pos; int64 n; feat ] |> ignore
                        pos <- pos + n
                    call "crypto_hmac_final" [ o.[0].Ptr; o.[1].Ptr; feat ])
                expectBytes ("HMAC-" + algName alg) "diff .NET streaming" path "stream" (hmac alg k msg) outs.[1].[0 .. digestLen alg - 1]

let testHkdf () =
    for (path, feat) in paths () do
        let extract alg (salt: byte[]) (ikm: byte[]) =
            let (_, o) = withBufs [ salt; ikm ] [ 64 ] (fun i o ->
                call "crypto_hkdf_extract" [ int64 alg; o.[0].Ptr; i.[0].Ptr; int64 salt.Length; i.[1].Ptr; int64 ikm.Length; feat ])
            o.[0].[0 .. digestLen alg - 1]
        let expand alg (prk: byte[]) (info: byte[]) (len: int) =
            let (r, o) = withBufs [ prk; info ] [ max len 1 ] (fun i o ->
                call "crypto_hkdf_expand" [ int64 alg; o.[0].Ptr; int64 len; i.[0].Ptr; int64 prk.Length; i.[1].Ptr; int64 info.Length; feat ])
            (r, o.[0].[0 .. len - 1])
        // RFC 5869 A.1, A.2, A.3 (SHA-256) and A.4 (SHA-1)
        let ikm1 = Array.create 22 0x0buy
        let salt1 = hex "000102030405060708090a0b0c"
        let info1 = hex "f0f1f2f3f4f5f6f7f8f9"
        let prk1 = extract 3 salt1 ikm1
        expectBytes "HKDF-SHA-256" "RFC 5869" path "A.1 PRK" (hex "077709362c2e32df0ddc3f0dc47bba6390b6c73bb50f9c3122ec844ad7c2b3e5") prk1
        expectBytes "HKDF-SHA-256" "RFC 5869" path "A.1 OKM" (hex "3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865") (snd (expand 3 prk1 info1 42))
        let ikm2 = Array.init 80 byte
        let salt2 = Array.init 80 (fun i -> byte (0x60 + i))
        let info2 = Array.init 80 (fun i -> byte (0xb0 + i))
        let prk2 = extract 3 salt2 ikm2
        expectBytes "HKDF-SHA-256" "RFC 5869" path "A.2 OKM"
            (hex "b11e398dc80327a1c8e7f78c596a49344f012eda2d4efad8a050cc4c19afa97c59045a99cac7827271cb41c65e590e09da3275600c2f09b8367793a9aca3db71cc30c58179ec3e87c14c01d5c1f3434f1d87")
            (snd (expand 3 prk2 info2 82))
        let prk3 = extract 3 [||] ikm1
        expectBytes "HKDF-SHA-256" "RFC 5869" path "A.3 OKM"
            (hex "8da4e775a563c18f715f802a063c5a31b8a11f5c5ee1879ec3454e5f3c738d2d9d201395faa4b61a96c8") (snd (expand 3 prk3 [||] 42))
        let ikm4 = Array.create 11 0x0buy
        let prk4 = extract 1 salt1 ikm4
        expectBytes "HKDF-SHA-1" "RFC 5869" path "A.4 OKM"
            (hex "085a01ea1b10f36933068b56efa5ad81a4f14b822f5b091568a9cdd4f155fda2c22e422478d305f3f896") (snd (expand 1 prk4 info1 42))
        // differential + limit
        for alg in 1 .. 5 do
            for _ in 1 .. 60 do
                let ikm = randBytes (rng.Next 100)
                let salt = randBytes (rng.Next 100)
                let info = randBytes (rng.Next 100)
                let len = rng.Next(0, 255 * digestLen alg + 1)
                let prk = extract alg salt ikm
                expectBytes ("HKDF-" + algName alg) "diff .NET" path "prk" (hkdfExtract alg salt ikm) prk
                let (r, okm) = expand alg prk info len
                expectBytes ("HKDF-" + algName alg) "diff .NET" path (sprintf "okm %d" len) (hkdfExpand alg prk len info) okm
                expectInt ("HKDF-" + algName alg) "diff .NET" path "ret" (int64 len) r
            let (r, _) = expand alg (randBytes 32) [||] (255 * digestLen alg + 1)
            expectInt ("HKDF-" + algName alg) "limit" path "too long -> 0" 0L r

let pbkdf2Run alg feat (pass: byte[]) (salt: byte[]) iters len =
    let (r, o) = withBufs [ pass; salt ] [ len ] (fun i o ->
        call "crypto_pbkdf2" [ int64 alg; o.[0].Ptr; int64 len; i.[0].Ptr; int64 pass.Length; i.[1].Ptr; int64 salt.Length; int64 iters; feat ])
    (r, o.[0])

let testPbkdf2 () =
    for (path, feat) in paths () do
        let kat = [
            "password", "salt", 1, 20, "0c60c80f961f0e71f3a9b524af6012062fe037a6"
            "password", "salt", 2, 20, "ea6c014dc72d6f8ccd1ed92ace1d41f0d8de8957"
            "password", "salt", 4096, 20, "4b007901b765489abead49d926f721d065a429c1"
            "passwordPASSWORDpassword", "saltSALTsaltSALTsaltSALTsaltSALTsalt", 4096, 25, "3d2eec4fe41c849b80c8d83662c0e44a8b291a964cf2f07038"
        ]
        for (p, s, c, l, exp) in kat do
            expectBytes "PBKDF2-HMAC-SHA-1" "RFC 6070" path (sprintf "%s/%s/%d" p s c) (hex exp) (snd (pbkdf2Run 1 feat (ascii p) (ascii s) c l))
        // RFC 6070 case with embedded NUL
        expectBytes "PBKDF2-HMAC-SHA-1" "RFC 6070" path "pass\\0word" (hex "56fa6aa75548099dcc37d7f03425e0c3")
            (snd (pbkdf2Run 1 feat (hex "7061737300776f7264") (hex "7361006c74") 4096 16))
        // IEEE 802.11-2020 J.4 (passphrase -> PSK, 4096 iterations, 32 bytes)
        let wpa = [
            "password", "IEEE", "f42c6fc52df0ebef9ebb4b90b38a5f902e83fe1b135a70e23aed762e9710a12e"
            "ThisIsAPassword", "ThisIsASSID", "0dc0d6eb90555ed6419756b9a15ec3e3209b63df707dd508d14581f8982721af"
        ]
        for (p, s, exp) in wpa do
            let got = snd (pbkdf2Run 1 feat (ascii p) (ascii s) 4096 32)
            expectBytes "PBKDF2-HMAC-SHA-1" "IEEE 802.11 J.4 (PSK)" path p (System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(ascii p, ascii s, 4096, System.Security.Cryptography.HashAlgorithmName.SHA1, 32)) got
            record "PBKDF2-HMAC-SHA-1" "IEEE 802.11 J.4 (PSK) literal" path (hex exp = got) (fun () -> sprintf "%s: literal %s got %s" p exp (toHex got))
        for alg in 1 .. 5 do
            for _ in 1 .. 25 do
                let pass = randBytes (rng.Next 200)
                let salt = randBytes (rng.Next 100)
                let it = rng.Next(1, 40)
                let len = rng.Next(1, 200)
                let (r, got) = pbkdf2Run alg feat pass salt it len
                expectBytes ("PBKDF2-HMAC-" + algName alg) "diff .NET" path (sprintf "it %d len %d" it len) (pbkdf2 alg pass salt it len) got
                expectInt ("PBKDF2-HMAC-" + algName alg) "diff .NET" path "ret" (int64 len) r
        let (r, _) = pbkdf2Run 1 feat [| 1uy |] [| 1uy |] 0 20
        expectInt "PBKDF2-HMAC-SHA-1" "limit" path "iters 0 -> 0" 0L r

let testWlan () =
    for (path, feat) in paths () do
        let prf (key: byte[]) (label: byte[]) (data: byte[]) len =
            let (r, o) = withBufs [ key; label; data ] [ len ] (fun i o ->
                call "crypto_wlan_prf" [ o.[0].Ptr; int64 len; i.[0].Ptr; int64 key.Length; i.[1].Ptr; int64 label.Length; i.[2].Ptr; int64 data.Length; feat ])
            (r, o.[0])
        // IEEE 802.11 J.3.2 PRF test vectors (from 802.11i)
        let (r, got) = prf (Array.create 20 0x0buy) (ascii "prefix") (ascii "Hi There") 64
        expectBytes "802.11 PRF (SHA-1)" "IEEE 802.11 J.3" path "case 1"
            (hex "bcd4c650b30b9684951829e0d75f9d54b862175ed9f00606e17d8da35402ffee75df78c3d31e0f889f012120c0862beb67753e7439ae242edb8373698356cf5a") got
        expectInt "802.11 PRF (SHA-1)" "IEEE 802.11 J.3" path "ret" 64L r
        for (k, l, d, n) in [ ascii "Jefe", ascii "prefix-2", ascii "what do ya want for nothing?", 64
                              Array.create 80 0xaauy, ascii "prefix-3", ascii "Test Using Larger Than Block-Size Key - Hash Key First", 64 ] do
            expectBytes "802.11 PRF (SHA-1)" "IEEE 802.11 J.3" path "case" (wlanPrf k l d n) (snd (prf k l d n))
        for _ in 1 .. 200 do
            let k = randBytes (rng.Next(1, 70))
            let l = randBytes (rng.Next 40)
            let d = randBytes (rng.Next 120)
            let n = rng.Next(1, 100)
            expectBytes "802.11 PRF (SHA-1)" "diff spec ref" path (sprintf "len %d" n) (wlanPrf k l d n) (snd (prf k l d n))
        let kdf alg (key: byte[]) (label: byte[]) (ctx: byte[]) bits =
            let nb = (bits + 7) / 8
            let (r, o) = withBufs [ key; label; ctx ] [ max nb 1 ] (fun i o ->
                call "crypto_wlan_kdf" [ int64 alg; o.[0].Ptr; int64 bits; i.[0].Ptr; int64 key.Length; i.[1].Ptr; int64 label.Length; i.[2].Ptr; int64 ctx.Length; feat ])
            (r, o.[0].[0 .. nb - 1])
        for alg in [ 3; 4; 5 ] do
            for _ in 1 .. 150 do
                let k = randBytes (rng.Next(1, 70))
                let l = randBytes (rng.Next 40)
                let c = randBytes (rng.Next 120)
                let bits = if rng.Next 4 = 0 then rng.Next(1, 1200) else 8 * rng.Next(1, 150)
                let (r, got) = kdf alg k l c bits
                expectBytes ("802.11 KDF-" + algName alg) "diff spec ref" path (sprintf "bits %d" bits) (wlanKdf alg k l c bits) got
                expectInt ("802.11 KDF-" + algName alg) "diff spec ref" path "ret" (int64 ((bits + 7) / 8)) r

let testMisc () =
    for len in [ 0; 1; 7; 16; 33; 100 ] do
        let a = randBytes len
        let (r, _) = withBufs [ a; Array.copy a ] [] (fun i _ -> call "crypto_ct_eq" [ i.[0].Ptr; i.[1].Ptr; int64 len ])
        expectInt "ct_eq" "self" "-" "equal" 1L r
        if len > 0 then
            for pos in [ 0; len - 1; len / 2 ] do
                for bit in [ 0; 7 ] do
                    let b = Array.copy a
                    b.[pos] <- b.[pos] ^^^ byte (1 <<< bit)
                    let (r, _) = withBufs [ a; b ] [] (fun i _ -> call "crypto_ct_eq" [ i.[0].Ptr; i.[1].Ptr; int64 len ])
                    expectInt "ct_eq" "self" "-" "differ" 0L r
    if hostFeat &&& 8L <> 0L then
        for useSeed in [ 0L; 1L ] do
            if useSeed = 0L || hostFeat &&& 16L <> 0L then
                let (r, o) = withBufs [] [ 37 ] (fun _ o -> call "crypto_rand_fill" [ o.[0].Ptr; 37L; useSeed ])
                expectInt "rand_fill" "smoke" (if useSeed = 0L then "rdrand" else "rdseed") "ret" 1L r
                record "rand_fill" "smoke" (if useSeed = 0L then "rdrand" else "rdseed") (o.[0] |> Array.exists (fun b -> b <> 0xA5uy)) (fun () -> "untouched")
