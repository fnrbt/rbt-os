/// ChaCha20 / Poly1305 / AEAD tests.
module CryptoTest.TestsChacha

open System
open System.Security.Cryptography
open CryptoTest.Native
open CryptoTest.Ref
open CryptoTest.Tests
open CryptoTest.Wycheproof
open Org.BouncyCastle.Crypto

let chachaRef (key: byte[]) (nonce: byte[]) (counter: int) (data: byte[]) =
    let e = Engines.ChaCha7539Engine()
    e.Init(true, Parameters.ParametersWithIV(Parameters.KeyParameter(key), nonce))
    // skip `counter` blocks
    let skip = Array.zeroCreate (64 * counter)
    e.ProcessBytes(skip, 0, skip.Length, Array.zeroCreate skip.Length, 0)
    let out = Array.zeroCreate data.Length
    e.ProcessBytes(data, 0, data.Length, out, 0)
    out

let polyRef (key: byte[]) (msg: byte[]) =
    let p = Macs.Poly1305()
    p.Init(Parameters.KeyParameter(key))
    p.BlockUpdate(msg, 0, msg.Length)
    let o = Array.zeroCreate 16
    p.DoFinal(o, 0) |> ignore
    o

let chacha (key: byte[]) (nonce: byte[]) (counter: int) (data: byte[]) =
    let (_, o) = withBufs [ key; nonce; data ] [ max 1 data.Length ] (fun i o ->
        call "crypto_chacha20" [ i.[0].Ptr; i.[1].Ptr; int64 counter; i.[2].Ptr; o.[0].Ptr; int64 data.Length ])
    o.[0].[0 .. data.Length - 1]

let poly (key: byte[]) (msg: byte[]) =
    let (_, o) = withBufs [ key; msg ] [ 16 ] (fun i o -> call "crypto_poly1305" [ o.[0].Ptr; i.[0].Ptr; i.[1].Ptr; int64 msg.Length ])
    o.[0]

let aead (key: byte[]) (nonce: byte[]) (aad: byte[]) (data: byte[]) (tag: byte[]) (dec: bool) =
    let (r, o) = withBufs [ key; nonce; aad; data; tag ] [ max 1 data.Length; 16 ] (fun i o ->
        call (if dec then "crypto_chacha20_poly1305_decrypt" else "crypto_chacha20_poly1305_encrypt")
            [ i.[0].Ptr; i.[1].Ptr; i.[2].Ptr; int64 aad.Length; i.[3].Ptr; o.[0].Ptr; int64 data.Length; (if dec then i.[4].Ptr else o.[1].Ptr) ])
    (r, o.[0].[0 .. data.Length - 1], o.[1])

let testChacha () =
    let path = "sse2"
    let sun = ascii "Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it."
    let key = Array.init 32 byte
    expectBytes "ChaCha20" "RFC 8439" path "2.4.2"
        (hex "6e2e359a2568f98041ba0728dd0d6981e97e7aec1d4360c20a27afccfd9fae0bf91b65c5524733ab8f593dabcd62b3571639d624e65152ab8f530c359f0861d807ca0dbf500d6a6156a38e088a22b65e52bc514d16ccf806818ce91ab77937365af90bbf74a35be6b40b8eedf2785e42874d")
        (chacha key (hex "000000000000004a00000000") 1 sun)
    expectBytes "Poly1305" "RFC 8439" path "2.5.2" (hex "a8061dc1305136c6c22b8baf0c0127a9")
        (poly (hex "85d6be7857556d337f4452fe42d506a80103808afb0db2fd4abff6af4149f51b") (ascii "Cryptographic Forum Research Group"))
    let k2 = Array.init 32 (fun i -> byte (0x80 + i))
    let (r, c, t) = aead k2 (hex "070000004041424344454647") (hex "50515253c0c1c2c3c4c5c6c7") sun [||] false
    expectBytes "ChaCha20-Poly1305" "RFC 8439" path "2.8.2 ct"
        (hex "d31a8d34648e60db7b86afbc53ef7ec2a4aded51296e08fea9e2b5a736ee62d63dbea45e8ca9671282fafb69da92728b1a71de0a9e060b2905d6a5b67ecd3b3692ddbd7f2d778b8c9803aee328091b58fab324e4fad675945585808b4831d7bc3ff4def08e4b7a9de576d26586cec64b6116") c
    expectBytes "ChaCha20-Poly1305" "RFC 8439" path "2.8.2 tag" (hex "1ae10b594f09e26a7e902ecbd0600691") t
    expectInt "ChaCha20-Poly1305" "RFC 8439" path "ret" 1L r
    // Poly1305 edge cases (RFC 8439 A.3 style: h near p, wraparound)
    let ff = Array.create 16 0xffuy
    for (k, msg) in [ Array.append [| 2uy |] (Array.zeroCreate 31), ff
                      Array.append (Array.append [| 2uy |] (Array.zeroCreate 15)) ff, Array.append [| 2uy |] (Array.zeroCreate 15)
                      Array.append [| 1uy |] (Array.zeroCreate 31), Array.concat [ ff; Array.append [| 0xfbuy |] (Array.create 15 0xfeuy); Array.create 16 1uy ]
                      Array.append [| 1uy |] (Array.zeroCreate 31), Array.concat [ Array.create 16 0xffuy; Array.create 16 0xffuy; Array.zeroCreate 16 ] ] do
        expectBytes "Poly1305" "RFC 8439 A.3 edge" path "edge" (polyRef k msg) (poly k msg)
    for _ in 1 .. 300 do
        let k = randBytes 32
        let n = randBytes 12
        let ctr = rng.Next 5
        let d = randBytes (rng.Next 600)
        expectBytes "ChaCha20" "diff BouncyCastle" path (sprintf "len %d" d.Length) (chachaRef k n ctr d) (chacha k n ctr d)
        // r with all bits set where allowed (stress carries)
        let pk = if rng.Next 3 = 0 then Array.create 32 0xffuy else randBytes 32
        let m = if rng.Next 3 = 0 then Array.create (rng.Next 300) 0xffuy else randBytes (rng.Next 300)
        expectBytes "Poly1305" "diff BouncyCastle" path (sprintf "len %d" m.Length) (polyRef pk m) (poly pk m)
        let aad = randBytes (rng.Next 50)
        use refA = new ChaCha20Poly1305(k)
        let ec = Array.zeroCreate d.Length
        let et = Array.zeroCreate 16
        refA.Encrypt(n, d, ec, et, aad)
        let (r, c, t) = aead k n aad d [||] false
        expectBytes "ChaCha20-Poly1305" "diff .NET" path "ct" ec c
        expectBytes "ChaCha20-Poly1305" "diff .NET" path "tag" et t
        let (r2, p2, _) = aead k n aad c t true
        expectBytes "ChaCha20-Poly1305" "diff .NET" path "dec" d p2
        expectInt "ChaCha20-Poly1305" "diff .NET" path "dec ok" 1L r2
        let bad = Array.copy t
        bad.[rng.Next 16] <- bad.[rng.Next 16] ^^^ 0x40uy
        if bad <> t then
            let (r3, p3, _) = aead k n aad c bad true
            expectInt "ChaCha20-Poly1305" "tamper rejects" path "bad" 0L r3
            record "ChaCha20-Poly1305" "tamper rejects" path (p3 |> Array.forall ((=) 0uy)) (fun () -> "not wiped")
    for t in load "chacha20_poly1305_test.json" do
        let key = hexOf t.T "key"
        let iv = hexOf t.T "iv"
        let aad = hexOf t.T "aad"
        let msg = hexOf t.T "msg"
        let ct = hexOf t.T "ct"
        let tag = hexOf t.T "tag"
        if iv.Length <> 12 || key.Length <> 32 then
            record "ChaCha20-Poly1305" "Wycheproof" path (t.Result = "invalid") (fun () -> sprintf "tc %d: unsupported iv/key size marked valid" t.Id)
        else
            let (r, p, _) = aead key iv aad ct tag true
            if t.Result = "invalid" then expectInt "ChaCha20-Poly1305" "Wycheproof" path (sprintf "tc %d invalid" t.Id) 0L r
            else
                expectInt "ChaCha20-Poly1305" "Wycheproof" path (sprintf "tc %d" t.Id) 1L r
                expectBytes "ChaCha20-Poly1305" "Wycheproof" path (sprintf "tc %d pt" t.Id) msg p
                let (_, c, tg) = aead key iv aad msg [||] false
                expectBytes "ChaCha20-Poly1305" "Wycheproof" path (sprintf "tc %d ct" t.Id) ct c
                expectBytes "ChaCha20-Poly1305" "Wycheproof" path (sprintf "tc %d tag" t.Id) tag tg
