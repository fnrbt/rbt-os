/// Montgomery engine and curve tests.
module CryptoTest.TestsEc

open System
open System.Numerics
open CryptoTest.Native
open CryptoTest.Ref
open CryptoTest.Tests
open CryptoTest.Wycheproof
open Rbt.Crypto.CodeGen.CryptoEc

let big (b: byte[]) = BigInteger(ReadOnlySpan b, isUnsigned = true, isBigEndian = false)
let randBig (m: BigInteger) = bmod (big (randBytes 40)) m

let moduli = [ "P-256 p", P256_P; "P-256 n", P256_N; "2^255-19", P25519; "Ed25519 L", ED_L ]

let testMont () =
    for (name, md) in moduli do
        let desc = descriptor md
        let rinv = BigInteger.ModPow(R256, md - BigInteger(2), md)  // m prime
        let edge = [ BigInteger.Zero; BigInteger.One; md - BigInteger.One; md - BigInteger(2) ]
        for i in 0 .. 400 do
            let x = if i < 16 then edge.[i % 4] else randBig md
            let y = if i < 16 then edge.[i / 4] else randBig md
            let run rn (ins: byte[] list) =
                let (_, o) = withBufs (ins @ [ desc ]) [ 32 ] (fun b o ->
                    match ins.Length with
                    | 2 -> call rn [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr; b.[2].Ptr ]
                    | _ -> call rn [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr ])
                big o.[0]
            let ok n exp got = record "Montgomery engine" "BigInteger diff" name (exp = got) (fun () -> sprintf "%s x=%A y=%A exp %A got %A" n x y exp got)
            ok "mul" (bmod (x * y * rinv) md) (run "mm_mul" [ leBytes x; leBytes y ])
            ok "add" (bmod (x + y) md) (run "mm_add" [ leBytes x; leBytes y ])
            ok "sub" (bmod (x - y) md) (run "mm_sub" [ leBytes x; leBytes y ])
            let w = big (randBytes 32)
            let (_, o) = withBufs [ leBytes w; desc ] [ 32 ] (fun b o -> call "mm_reduce" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr ])
            ok "reduce" (bmod w md) (big o.[0])
            let ww = randBytes 64
            let (_, o) = withBufs [ ww; desc ] [ 32 ] (fun b o -> call "mm_reduce_wide" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr ])
            ok "reduce_wide" (bmod (big ww) md) (big o.[0])
            if i % 20 = 0 then
                let e = randBytes 32
                let (_, o) = withBufs [ leBytes (toMont md x); e; desc ] [ 32 ] (fun b o -> call "mm_pow" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr; 256L; b.[2].Ptr ])
                ok "pow" (toMont md (BigInteger.ModPow(x, big e, md))) (big o.[0])

let x25519 (k: byte[]) (u: byte[]) =
    let (r, o) = withBufs [ k; u ] [ 32 ] (fun b o -> call "crypto_x25519" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr ])
    (r, o.[0])

let testX25519 () =
    let path = "mulx-free"
    let check n (exp: string) (got: byte[]) = expectBytes "X25519" "RFC 7748" path n (hex exp) got
    check "5.2 #1" "c3da55379de9c6908e94ea4df28d084f32eccf03491c71f754b4075577a28552"
        (snd (x25519 (hex "a546e36bf0527c9d3b16154b82465edd62144c0ac1fc5a18506a2244ba449ac4") (hex "e6db6867583030db3594c1a424b15f7c726624ec26b3353b10a903a6d0ab1c4c")))
    check "5.2 #2" "95cbde9476e8907d7aade45cb4b873f88b595a68799fa152e6f8f7647aac7957"
        (snd (x25519 (hex "4b66e9d4d1b4673c5ad22691957d6af5c11b6421e0ea01d42ca4169e7918ba0d") (hex "e5210f12786811d3f4b7959d0538ae2c31dbe7106fc03c3efc4cd549c715a493")))
    // iterated: k = u = 9
    let mutable k = Array.append [| 9uy |] (Array.zeroCreate 31)
    let mutable u = Array.copy k
    for i in 1 .. 1000 do
        let (_, r) = x25519 k u
        u <- k; k <- r
        if i = 1 then check "5.2 iter 1" "422c8e7a6227d7bca1350b3e2bb7279f7897b87bb6854b783c60e80311ae3079" k
    check "5.2 iter 1000" "684cf59ba83309552800ef566f2f4d3c1c3887c49360e3875f2eb94d99532c51" k
    // 6.1 DH
    let aPriv = hex "77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a"
    let bPriv = hex "5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb"
    let (_, aPub) = withBufs [ aPriv ] [ 32 ] (fun b o -> call "crypto_x25519_base" [ o.[0].Ptr; b.[0].Ptr ])
    expectBytes "X25519" "RFC 7748" path "6.1 A pub" (hex "8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a") aPub.[0]
    let (_, bPub) = withBufs [ bPriv ] [ 32 ] (fun b o -> call "crypto_x25519_base" [ o.[0].Ptr; b.[0].Ptr ])
    expectBytes "X25519" "RFC 7748" path "6.1 B pub" (hex "de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f") bPub.[0]
    let (r1, s1) = x25519 aPriv bPub.[0]
    expectBytes "X25519" "RFC 7748" path "6.1 K" (hex "4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742") s1
    expectInt "X25519" "RFC 7748" path "6.1 ret" 1L r1
    // BouncyCastle diff
    for _ in 1 .. 200 do
        let sk = randBytes 32
        let pk = randBytes 32
        let exp = Array.zeroCreate 32
        Org.BouncyCastle.Math.EC.Rfc7748.X25519.ScalarMult(sk, 0, pk, 0, exp, 0)
        expectBytes "X25519" "diff BouncyCastle" path "rand" exp (snd (x25519 sk pk))
    for t in load "x25519_test.json" do
        let pub = hexOf t.T "public"
        let priv = hexOf t.T "private"
        let sh = hexOf t.T "shared"
        let (r, got) = x25519 priv pub
        let zero = sh |> Array.forall ((=) 0uy)
        expectBytes "X25519" "Wycheproof" path (sprintf "tc %d" t.Id) sh got
        expectInt "X25519" "Wycheproof" path (sprintf "tc %d ret" t.Id) (if zero then 0L else 1L) r

// ---------------------------------------------------------------------------
// P-256
// ---------------------------------------------------------------------------
let bc256 = Org.BouncyCastle.Asn1.X9.ECNamedCurveTable.GetByName "P-256"
let be32b (v: BigInteger) = let b = v.ToByteArray(isUnsigned = true, isBigEndian = true) in Array.append (Array.zeroCreate (32 - b.Length)) b
let bcPoint (k: BigInteger) =
    let p = bc256.G.Multiply(Org.BouncyCastle.Math.BigInteger(1, be32b k)).Normalize()
    if p.IsInfinity then Array.zeroCreate 64
    else Array.append (p.AffineXCoord.GetEncoded()) (p.AffineYCoord.GetEncoded())
let bcDecode (pt: byte[]) = bc256.Curve.DecodePoint(Array.append [| 4uy |] pt)
let bcEnc (p: Org.BouncyCastle.Math.EC.ECPoint) =
    let p = p.Normalize()
    if p.IsInfinity then Array.zeroCreate 64 else Array.append (p.AffineXCoord.GetEncoded()) (p.AffineYCoord.GetEncoded())

let p256Mul (k: byte[]) (pt: byte[]) =
    let (r, o) = withBufs [ k; pt ] [ 64 ] (fun b o -> call "crypto_p256_mul" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr ])
    (r, o.[0])
let p256Base (k: byte[]) =
    let (r, o) = withBufs [ k ] [ 64 ] (fun b o -> call "crypto_p256_base_mul" [ o.[0].Ptr; b.[0].Ptr ])
    (r, o.[0])
let p256AddC (x: byte[]) (y: byte[]) =
    let (r, o) = withBufs [ x; y ] [ 64 ] (fun b o -> call "crypto_p256_add" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr ])
    (r, o.[0])

let spkiPrefix = hex "3059301306072a8648ce3d020106082a8648ce3d030107034200"

let testP256 () =
    let path = "generic"
    let g = Array.append (be32b P256_GX) (be32b P256_GY)
    let n = P256_N
    for (name, k) in [ "1", BigInteger.One; "2", BigInteger(2); "3", BigInteger(3); "n-1", n - BigInteger.One; "n-2", n - BigInteger(2); "2^255", BigInteger.One <<< 255 ] do
        let (r, got) = p256Base (be32b k)
        expectBytes "P-256" "base mul edge" path name (bcPoint k) got
        expectInt "P-256" "base mul edge" path (name + " ret") 1L r
    for (name, k) in [ "0", BigInteger.Zero; "n", n ] do
        let (r, got) = p256Base (be32b k)
        expectInt "P-256" "base mul edge" path (name + " -> infinity") 0L r
        record "P-256" "base mul edge" path (got |> Array.forall ((=) 0uy)) (fun () -> "out not zeroed")
    for _ in 1 .. 100 do
        let k = randBytes 32
        let (_, got) = p256Base k
        expectBytes "P-256" "diff BouncyCastle" path "k*G" (bcPoint (BigInteger(ReadOnlySpan k, true, true))) got
        let q = bcPoint (randBig n)
        let k2 = randBytes 32
        let (r2, got2) = p256Mul k2 q
        expectBytes "P-256" "diff BouncyCastle" path "k*Q" (bcEnc ((bcDecode q).Multiply(Org.BouncyCastle.Math.BigInteger(1, k2)))) got2
        expectInt "P-256" "diff BouncyCastle" path "k*Q ret" 1L r2
        let q2 = bcPoint (randBig n)
        let (_, s) = p256AddC q q2
        expectBytes "P-256" "diff BouncyCastle" path "P+Q" (bcEnc ((bcDecode q).Add(bcDecode q2))) s
        let (_, d) = p256AddC q q
        expectBytes "P-256" "diff BouncyCastle" path "P+P" (bcEnc ((bcDecode q).Twice())) d
        let neg = bcEnc ((bcDecode q).Negate())
        let (rz, _) = p256AddC q neg
        expectInt "P-256" "diff BouncyCastle" path "P+(-P) -> infinity" 0L rz
        // invalid point (y+1)
        let bad = Array.copy q
        bad.[63] <- bad.[63] ^^^ 1uy
        let (rb, ob) = p256Mul k2 bad
        expectInt "P-256" "invalid point rejected" path "off-curve" 0L rb
        record "P-256" "invalid point rejected" path (ob |> Array.forall ((=) 0uy)) (fun () -> "out not zeroed")
    // x >= p rejected even if (x - p) would be on the curve
    let pBe = be32b P256_P
    let (rp, _) = p256Mul (be32b BigInteger.One) (Array.append pBe (Array.zeroCreate 32))
    expectInt "P-256" "invalid point rejected" path "x = p" 0L rp
    // Wycheproof ECDH (uncompressed SPKI with the named curve only)
    for t in load "ecdh_secp256r1_test.json" do
        let pub = hexOf t.T "public"
        let priv = hexOf t.T "private"
        let sh = hexOf t.T "shared"
        let std = pub.Length = 91 && pub.[0 .. spkiPrefix.Length - 1] = spkiPrefix && pub.[26] = 4uy
        if std then
            let pt = pub.[27 ..]
            let pv = BigInteger(ReadOnlySpan priv, true, true)
            let (r, got) = p256Mul (be32b pv) pt
            if t.Result = "invalid" then expectInt "P-256 ECDH" "Wycheproof" path (sprintf "tc %d invalid" t.Id) 0L r
            elif t.Result = "acceptable" then
                record "P-256 ECDH" "Wycheproof" path (r = 0L || got.[0 .. 31] = sh) (fun () -> sprintf "tc %d acceptable" t.Id)
            else
                expectInt "P-256 ECDH" "Wycheproof" path (sprintf "tc %d" t.Id) 1L r
                expectBytes "P-256 ECDH" "Wycheproof" path (sprintf "tc %d shared" t.Id) sh got.[0 .. 31]

// RFC 9380 simplified SWU reference (P-256, Z = -10)
let sswuRef (u: BigInteger) =
    let P = P256_P
    let md v = bmod v P
    let inv0 v = BigInteger.ModPow(md v, P - BigInteger(2), P)
    let A = P - BigInteger(3)
    let B = P256_B
    let Z = P - BigInteger(10)
    let tv1 = md (Z * u * u)
    let tv2 = md (tv1 * tv1 + tv1)
    let x1 =
        if tv2.IsZero then md (B * inv0 (Z * A))
        else md (md (-B * inv0 A) * (BigInteger.One + inv0 tv2))
    let g x = md (x * x * x + A * x + B)
    let isSq (v: BigInteger) = v.IsZero || BigInteger.ModPow(v, (P - BigInteger.One) / BigInteger(2), P).IsOne
    let (x, gx) = if isSq (g x1) then (x1, g x1) else (let x2 = md (tv1 * x1) in (x2, g x2))
    let y = BigInteger.ModPow(gx, (P + BigInteger.One) / BigInteger(4), P)
    let y = if (u.IsEven) <> (y.IsEven) then md (-y) else y
    Array.append (be32b x) (be32b y)

let testP256Sae () =
    let path = "generic"
    let P = P256_P
    let n = P256_N
    let onCurve (pt: byte[]) =
        let x = BigInteger(ReadOnlySpan pt.[0 .. 31], true, true)
        let y = BigInteger(ReadOnlySpan pt.[32 ..], true, true)
        bmod (y * y - (x * x * x - BigInteger(3) * x + P256_B)) P = BigInteger.Zero
    for i in 0 .. 300 do
        let u = if i = 0 then BigInteger.Zero elif i = 1 then P - BigInteger.One else randBig P
        let (_, o) = withBufs [ be32b u ] [ 64 ] (fun b o -> call "crypto_p256_sswu" [ o.[0].Ptr; b.[0].Ptr ])
        expectBytes "P-256 SSWU" "RFC 9380 reference" path (sprintf "u %d" i) (sswuRef u) o.[0]
        record "P-256 SSWU" "on curve" path (onCurve o.[0]) (fun () -> "off curve")
        // y_from_x
        let x = if i < 2 then u else randBig (if i % 7 = 0 then R256 else P)
        let par = rng.Next 2
        let (r, o2) = withBufs [ be32b x ] [ 64 ] (fun b o -> call "crypto_p256_y_from_x" [ o.[0].Ptr; b.[0].Ptr; int64 par ])
        let rhs = bmod (x * x * x - BigInteger(3) * x + P256_B) P
        let expOk = x < P && (rhs.IsZero || BigInteger.ModPow(rhs, (P - BigInteger.One) / BigInteger(2), P).IsOne)
        expectInt "P-256 y_from_x" "BigInteger reference" path "ok" (if expOk then 1L else 0L) r
        if expOk then
            let y = BigInteger.ModPow(rhs, (P + BigInteger.One) / BigInteger(4), P)
            let y = if int (y % BigInteger(2)) <> par then bmod (-y) P else y
            expectBytes "P-256 y_from_x" "BigInteger reference" path "y" (be32b y) o2.[0].[32 ..]
        // reduce
        let len = rng.Next(1, 65)
        let w = randBytes len
        let wv = BigInteger(ReadOnlySpan w, true, true)
        for which in 0 .. 2 do
            if which < 2 || len <= 32 then
                let (_, o3) = withBufs [ w ] [ 32 ] (fun b o -> call "crypto_p256_reduce" [ o.[0].Ptr; b.[0].Ptr; int64 len; int64 which ])
                let e = match which with 0 -> bmod wv P | 1 -> bmod wv n | _ -> bmod wv (n - BigInteger.One) + BigInteger.One
                expectBytes "P-256 reduce" "BigInteger reference" path (sprintf "which %d len %d" which len) (be32b e) o3.[0]
        let sa = randBig R256
        let sb = randBig R256
        let (_, o4) = withBufs [ be32b sa; be32b sb ] [ 32 ] (fun b o -> call "crypto_p256_scalar_add" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr ])
        expectBytes "P-256 scalar add" "BigInteger reference" path "add" (be32b (bmod (sa + sb) n)) o4.[0]
    for (v, e) in [ BigInteger.Zero, 0L; BigInteger.One, 0L; BigInteger(2), 1L; n - BigInteger.One, 1L; n, 0L; n + BigInteger.One, 0L; R256 - BigInteger.One, 0L ] do
        let (r, _) = withBufs [ be32b v ] [] (fun b _ -> call "crypto_p256_scalar_check" [ b.[0].Ptr ])
        expectInt "P-256 scalar check" "edges" path (string v) e r
    for _ in 1 .. 20 do
        let q = bcPoint (randBig n)
        let (_, o) = withBufs [ q ] [ 64 ] (fun b o -> call "crypto_p256_neg" [ o.[0].Ptr; b.[0].Ptr ])
        expectBytes "P-256 neg" "diff BouncyCastle" path "neg" (bcEnc ((bcDecode q).Negate())) o.[0]

// IEEE 802.11-2020 Annex J.10 (via hostapd's sae_tests)
let testSae () =
    for (path, feat) in paths () do
        let addr1 = hex "4d3f2fffe387"
        let addr2 = hex "a5d8aa958e3c"
        let pw = ascii "mekmitasdigoat"
        let (found, pwe) = withBufs [ pw; addr1; addr2 ] [ 64 ] (fun b o ->
            call "crypto_sae_pwe_hnp" [ o.[0].Ptr; b.[0].Ptr; int64 pw.Length; b.[1].Ptr; b.[2].Ptr; feat ])
        expectInt "SAE (group 19)" "802.11-2020 J.10" path "H&P found" 1L found
        let pwe = pwe.[0]
        let rand = hex "992465fd3daa3c60aa6565b7f62a2a7f2e12dd12f198faf4fbed89d7ff1ace94"
        let mask = hex "9507a90f777a044d6a0830b91ea3d5dd70bece44e1acffb86983b5e1bf9fb322"
        let localCommit = hex ("13002e2c0f0db52440ad146d967114ce005ce1eab0aa2c2e5c2871b774f6c2575c65d5ad9e00829707aa36ba8b859738fc961d08243505f47c035376d7ac4bc8d7b95083bf43827d0fc31ed778dd3671fd21a46d1091d64b6f9a1e1272621325dbe1")
        let peerCommit = hex ("1300591b96f3397fb945100848e7b550543b6720d88337ee93fc49fd6df7e08b5223e71b9bb048d3873f20556953a96c91536fd8ee6ca9b4a68a148b056a909be03e83ae208f60f8ef5537858074db0668703239986299" + "9b511e0a1552a5fea317c2")
        let (_, sc) = withBufs [ rand; mask ] [ 32 ] (fun b o -> call "crypto_p256_scalar_add" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr ])
        let (_, me) = withBufs [ mask; pwe ] [ 64 ] (fun b o -> call "crypto_p256_mul" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr ])
        let (_, el) = withBufs [ me.[0] ] [ 64 ] (fun b o -> call "crypto_p256_neg" [ o.[0].Ptr; b.[0].Ptr ])
        expectBytes "SAE (group 19)" "802.11-2020 J.10" path "local commit" localCommit (Array.concat [ [| 0x13uy; 0uy |]; sc.[0]; el.[0] ])
        let peerScalar = peerCommit.[2 .. 33]
        let peerElement = peerCommit.[34 ..]
        let (okS, _) = withBufs [ peerScalar ] [] (fun b _ -> call "crypto_p256_scalar_check" [ b.[0].Ptr ])
        expectInt "SAE (group 19)" "802.11-2020 J.10" path "peer scalar range" 1L okS
        // K = rand * (peerScalar * PWE + peerElement)
        let (_, t1) = withBufs [ peerScalar; pwe ] [ 64 ] (fun b o -> call "crypto_p256_mul" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr ])
        let (_, t2) = withBufs [ t1.[0]; peerElement ] [ 64 ] (fun b o -> call "crypto_p256_add" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr ])
        let (okK, kk) = withBufs [ rand; t2.[0] ] [ 64 ] (fun b o -> call "crypto_p256_mul" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr ])
        expectInt "SAE (group 19)" "802.11-2020 J.10" path "K valid" 1L okK
        let k = kk.[0].[0 .. 31]
        let (_, ks) = withBufs [ Array.zeroCreate 32; k ] [ 32 ] (fun b o -> call "crypto_hmac" [ 3L; o.[0].Ptr; b.[0].Ptr; 32L; b.[1].Ptr; 32L; feat ])
        let (_, ssum) = withBufs [ sc.[0]; peerScalar ] [ 32 ] (fun b o -> call "crypto_p256_scalar_add" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr ])
        let label = ascii "SAE KCK and PMK"
        let (_, kp) = withBufs [ ks.[0]; label; ssum.[0] ] [ 64 ] (fun b o ->
            call "crypto_wlan_kdf" [ 3L; o.[0].Ptr; 512L; b.[0].Ptr; 32L; b.[1].Ptr; int64 label.Length; b.[2].Ptr; 32L; feat ])
        expectBytes "SAE (group 19)" "802.11-2020 J.10" path "KCK" (hex "1e733f6d9bd53256287304338831b09a39406d121017073a5c30db36f36cb81a") kp.[0].[0 .. 31]
        expectBytes "SAE (group 19)" "802.11-2020 J.10" path "PMK" (hex "4e4dfab1a2dd8ac1a91790f953faaa452ae5c6873ab75b63605ba663f8a7fe59") kp.[0].[32 ..]
        expectBytes "SAE (group 19)" "802.11-2020 J.10" path "PMKID" (hex "8747a600eea3f9f22475df58ca1e5498") ssum.[0].[0 .. 15]
        // H2E
        let ssid = ascii "byteme"
        let pwid = ascii "psk4internet"
        let (okPt, pt) = withBufs [ ssid; pw; pwid ] [ 64 ] (fun b o ->
            call "crypto_sae_pt" [ o.[0].Ptr; b.[0].Ptr; int64 ssid.Length; b.[1].Ptr; int64 pw.Length; b.[2].Ptr; int64 pwid.Length; feat ])
        expectInt "SAE (group 19)" "802.11-2020 J.10" path "PT ok" 1L okPt
        let (okPwe, pwe2) = withBufs [ pt.[0]; hex "00095b66ec1e"; hex "000b6bd90246" ] [ 64 ] (fun b o ->
            call "crypto_sae_pwe_h2e" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr; b.[2].Ptr; feat ])
        expectInt "SAE (group 19)" "802.11-2020 J.10" path "H2E PWE ok" 1L okPwe
        expectBytes "SAE (group 19)" "802.11-2020 J.10" path "H2E PWE"
            (hex "c93049b9e64000f848201649e999f2b5c22dea69b5632c9df4d633b8aa1f6c1e73634e94b53d82e7383a8d258199d9dc1a5ee8269d060382ccbf33e614ff59a0") pwe2.[0]

let edPub (sk: byte[]) feat =
    let (_, o) = withBufs [ sk ] [ 32 ] (fun b o -> call "crypto_ed25519_pubkey" [ o.[0].Ptr; b.[0].Ptr; feat ])
    o.[0]
let edSign (sk: byte[]) (msg: byte[]) feat =
    let (_, o) = withBufs [ sk; msg ] [ 64 ] (fun b o -> call "crypto_ed25519_sign" [ o.[0].Ptr; b.[0].Ptr; b.[1].Ptr; int64 msg.Length; feat ])
    o.[0]
let edVerify (sg: byte[]) (pk: byte[]) (msg: byte[]) feat =
    fst (withBufs [ sg; pk; msg ] [] (fun b _ -> call "crypto_ed25519_verify" [ b.[0].Ptr; b.[1].Ptr; b.[2].Ptr; int64 msg.Length; feat ]))

let testEd25519 () =
    for (path, feat) in paths () do
        // RFC 8032 7.1 TEST 1-3
        for (sk, pk, msg, sg) in
            [ "9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60", "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a", "",
              "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b"
              "4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb", "3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c", "72",
              "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00"
              "c5aa8df43f9f837bedb7442f31dcb7b166d38535076f094b85ce3a2e0b4458f7", "fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025", "af82",
              "6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a" ] do
            let skb = hex sk
            let m = hex msg
            expectBytes "Ed25519" "RFC 8032 7.1" path "pub" (hex pk) (edPub skb feat)
            expectBytes "Ed25519" "RFC 8032 7.1" path "sig" (hex sg) (edSign skb m feat)
            expectInt "Ed25519" "RFC 8032 7.1" path "verify" 1L (edVerify (hex sg) (hex pk) m feat)
        for _ in 1 .. 40 do
            let sk = randBytes 32
            let m = randBytes (rng.Next 300)
            let bsk = Org.BouncyCastle.Crypto.Parameters.Ed25519PrivateKeyParameters(sk, 0)
            let pk = bsk.GeneratePublicKey().GetEncoded()
            let signer = Org.BouncyCastle.Crypto.Signers.Ed25519Signer()
            signer.Init(true, bsk)
            signer.BlockUpdate(m, 0, m.Length)
            let sg = signer.GenerateSignature()
            expectBytes "Ed25519" "diff BouncyCastle" path "pub" pk (edPub sk feat)
            expectBytes "Ed25519" "diff BouncyCastle" path "sig" sg (edSign sk m feat)
            expectInt "Ed25519" "diff BouncyCastle" path "verify" 1L (edVerify sg pk m feat)
            let bad = Array.copy sg
            bad.[rng.Next 64] <- bad.[rng.Next 64] ^^^ (1uy <<< rng.Next 8)
            if bad <> sg then expectInt "Ed25519" "tamper rejects" path "bad sig" 0L (edVerify bad pk m feat)
        for t in load "ed25519_test.json" do
            let pk = hexOf (t.Group.GetProperty "publicKey") "pk"
            let m = hexOf t.T "msg"
            let sg = hexOf t.T "sig"
            let r = if sg.Length = 64 && pk.Length = 32 then edVerify sg pk m feat else 0L
            if t.Result = "valid" then expectInt "Ed25519" "Wycheproof" path (sprintf "tc %d" t.Id) 1L r
            elif t.Result = "invalid" then expectInt "Ed25519" "Wycheproof" path (sprintf "tc %d invalid" t.Id) 0L r
